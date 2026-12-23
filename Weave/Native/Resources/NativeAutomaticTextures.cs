using System.Diagnostics;
using CommonSync.Contracts;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Microsoft.Win32.SafeHandles;
using Vortice.DXGI;
using Weave.Core;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace Weave;

public sealed partial class NativeResourceService
{
    internal volatile TextureLodPolicy TexturePolicy = new();
    internal bool AutomaticTexturesBusy => automaticTextures.Count != 0 || textureAdapter != null || automaticHook;
    internal string TextureStatus { get; private set; } = "Off";
    internal sealed class TextureCounters
    {
        internal int Eligible, Synced, Shared, HeldFull, Reduced, SyncedReduced, Opening, PendingDown, PendingUp, Waiting, Distant;
        internal long Saved, Retiring, Incoming, Retained, Headroom = -1;
        internal long Down, Up, Async, Sync, Failed, Skipped, BudgetWaits, PeakIncoming, PeakRetiring;
        internal double ScanMs, WorstScanMs, DownMs, UpMs;
        internal long? Baseline;
        internal long Usage, PeakUsage;
    }
    internal TextureCounters TextureStats { get; } = new();
    internal void ResetTextureStats()
    {
        var stats = TextureStats;
        stats.Down = stats.Up = stats.Async = stats.Sync = stats.Failed = stats.Skipped = stats.BudgetWaits = 0;
        stats.PeakIncoming = stats.Incoming;
        stats.PeakRetiring = stats.Retiring;
        stats.Baseline = null;
        stats.WorstScanMs = stats.DownMs = stats.UpMs = 0;
    }

    private sealed class TrackedTexture(nint handle, ActorResourceActor actor, nint draw, NativeFileRoute route,
        TextureChain full, byte[] header)
    {
        internal readonly nint Handle = handle;
        internal readonly ActorResourceActor Actor = actor;
        internal readonly nint Draw = draw;
        internal readonly NativeFileRoute Route = route;
        internal readonly TextureChain Full = full;
        internal readonly byte[] Header = header, RequestBytes = System.Text.Encoding.UTF8.GetBytes(route.RequestPath);
        internal readonly long Bytes = full.BytesBefore(full.Mips), Saving = full.BytesBefore(2);
        internal readonly TextureLodPolicy.Demand Demand = new();
        internal ActorResourceActor? LastUser;
        internal Task<SafeFileHandle>? Opening;
        internal NativeTextureTrial.Session? Session;
        internal long Retry, Started, Ready;
        internal int Async, Sync;
        internal bool Returning, OwnerSeen;
        internal bool Synced => Route.SharedIdentity != null;
        internal bool Seen => LastUser != null;
        internal long Small => Bytes - Saving;
        internal Task<SafeFileHandle> Open(Bc7Cache colours)
        {
            var path = colours.PathFor(Handle) ?? Route.Target;
            var expected = Header;
            return Task.Run(() => TexturePreviewSource.Open(path, expected, allow2K: true));
        }
    }

    private readonly Dictionary<nint, TrackedTexture> automaticTextures = [];
    private readonly List<TrackedTexture> candidates = [];
    private readonly List<nint> expiredTextures = [];
    private readonly TextureLodBudget textureBudget = new();
    private IDXGIAdapter3? textureAdapter;
    private long nextTextureScan;
    private bool automaticFailed, automaticHook;

    private bool CanScanTextures => client.IsLoggedIn && !client.IsGPosing && TextureLevel == 0
        && !conditions[ConditionFlag.BetweenAreas] && !conditions[ConditionFlag.BetweenAreas51]
        && !conditions[ConditionFlag.OccupiedInCutSceneEvent] && !conditions[ConditionFlag.WatchingCutscene78];
    
    private unsafe bool ObserveTextures(TextureLodPolicy policy)
    {
        var manager = CameraManager.Instance();
        if (manager == null || (uint)manager->CameraIndex >= manager->Cameras.Length || manager->CurrentCamera == null)
            return false;
        var camera = manager->CurrentCamera->Position;
        foreach (var actor in actors.CurrentActors)
        {
            if (!actors.IsCurrent(actor)) continue;
            var obj = (GameObject*)actor.Identity.Address;
            var draw = (CharacterBase*)obj->DrawObject;
            if (draw == null || draw->GetObjectType() != ObjectType.CharacterBase
                || draw->GetModelType() != CharacterBase.ModelType.Human || draw->Models == null) continue;
            var protect = obj->ObjectKind != ObjectKind.Pc || actor.Identity.Index is < 0 or >= 200
                || (actor.Identity.Index == 0 && policy.KeepSelf)
                || redraw.Phase(actor) is { } phase && phase != ActorRedrawPhase.Finished;
            var pos = obj->Position;
            var x = camera.X - pos.X;
            var y = camera.Y - pos.Y;
            var z = camera.Z - pos.Z;
            var distance = MathF.Sqrt(x * x + y * y + z * z);
            for (var slot = 0; slot < draw->SlotCount; slot++)
            {
                var model = draw->Models[slot];
                if (model == null || model->Materials == null) continue;
                foreach (var entry in model->MaterialsSpan)
                {
                    if (entry.Value == null) continue;
                    var material = entry.Value->MaterialResourceHandle;
                    if (material == null || material->Textures == null) continue;
                    foreach (var binding in material->TexturesSpan)
                    {
                        var texture = binding.TextureResourceHandle;
                        if (texture == null) continue;
                        var key = (nint)texture;
                        automaticTextures.TryGetValue(key, out var item);
                        if (item?.LastUser == actor) continue;
                        if (item?.Session == null && (item == null || !item.OwnerSeen))
                        {
                            var resource = (ResourceHandle*)texture;
                            if (resource->LoadState != 7 || resource->ReadState != 2 || texture->ChangeLod
                                || resource->Type.Category != ResourceHandleType.HandleCategory.Chara
                                || resource->UserData is not (0 or 255)
                                || Math.Max(texture->Header.Width, texture->Header.Height) < 2048) continue;
                            ReadOnlySpan<byte> name = resource->FileName.AsSpan();
                            if (!name.StartsWith("|weave-asset-"u8) && !name.StartsWith("|weave_"u8)) continue;
                            var header = NativeTextureTrial.Header(texture);
                            if (item != null)
                            {
                                if (!header.SequenceEqual(item.Header)
                                    || !name.SequenceEqual(item.RequestBytes)) continue;
                            }
                            else
                            {
                                if (!TexturePreviewSource.TryDescribe(header, out var chain, allow2K: true)
                                    || NativeTextureTrial.Allocation(texture) != chain) continue;
                                var request = NativeResourceName.Read(resource);
                                var snapshot = actors.Registry.Select(actor, router.Active).Snapshot;
                                if (!router.TryRead(request, out var route, snapshot) && !router.TryRead(request, out route)) continue;
                                if (route.Kind != LocalRedirectKind.SourceFile
                                    || route.ContextOnly) continue;
                                item = new(key, actor, (nint)draw, route, chain, header.ToArray());
                                item.Demand.BeginScan();
                                automaticTextures.Add(key, item);
                                textureAdapter ??= TextureBenchmarkTrace.Adapter((nint)texture->Texture->D3D11Texture2D);
                            }
                        }
                        if (item.Actor == actor && item.Draw == (nint)draw) item.OwnerSeen = true;
                        item.LastUser = actor;
                        item.Demand.Observe(distance, protect);
                    }
                }
            }
        }
        return true;
    }

    private void PollAutomaticTextures(long now, bool shutdown)
    {
        var stats = TextureStats;
        stats.PendingDown = stats.PendingUp = stats.Reduced = stats.SyncedReduced = 0;
        stats.Saved = stats.Incoming = stats.Retained = 0;
        foreach (var item in automaticTextures.Values)
        {
            if (item.Session is not { } session) continue;
            var reads = Volatile.Read(ref session.AsyncReads);
            var sync = Volatile.Read(ref session.SyncReads);
            stats.Async += reads - item.Async;
            stats.Sync += sync - item.Sync;
            item.Async = reads;
            item.Sync = sync;
            if (item.Ready == 0 || item.Returning || shutdown)
            {
                if (textureTrial!.Poll(session, hooks!, item.Returning || shutdown, shutdown, out _, out var error))
                {
                    item.Session = null;
                    stats.Async += session.AsyncReads - reads;
                    stats.Sync += session.SyncReads - sync;
                    item.Async = item.Sync = 0;
                    if (error == null && item.Ready != 0)
                    {
                        stats.Up++;
                        stats.UpMs += now - item.Started;
                        textureBudget.Retire(now, item.Small);
                    }
                    else if (error != null && !shutdown)
                    {
                        stats.Failed++;
                        log.Warning("Automatic texture LOD: {Error}", error);
                    }
                    item.Returning = false;
                    item.Ready = 0;
                    item.Retry = now + (error == null ? 1500 : 30000);
                    continue;
                }
                if (session.Reduced && item.Ready == 0)
                {
                    item.Ready = now;
                    stats.Down++;
                    stats.DownMs += now - item.Started;
                    textureBudget.Retire(now, item.Bytes);
                }
                if (session.Restoring) item.Returning = true;
            }
            stats.Retained += item.Bytes;
            if (item.Ready != 0)
            {
                stats.Reduced++;
                if (item.Synced) stats.SyncedReduced++;
                if (now - item.Ready >= TextureLodBudget.ReleaseDelay) stats.Saved += item.Saving;
            }
            if (item.Returning)
            {
                stats.PendingUp++;
                stats.Incoming += item.Bytes;
            }
            else if (item.Ready == 0)
            {
                stats.PendingDown++;
                stats.Incoming += item.Small;
            }
        }
        stats.Retiring = textureBudget.Retiring;
        stats.PeakRetiring = Math.Max(stats.PeakRetiring, stats.Retiring);
    }

    private void ScheduleRestores(long now, bool stopping)
    {
        var stats = TextureStats;
        TrackedTexture? nearest = null;
        stats.Waiting = 0;
        foreach (var item in automaticTextures.Values)
        {
            if (item.Session == null || item.Returning || (!stopping && !item.Demand.WantsFull)) continue;
            stats.Waiting++;
            if (item.Ready == 0 || (!disposed && now - item.Ready < TextureLodBudget.ReleaseDelay)) continue;
            if (nearest == null || item.Demand.Nearest < nearest.Demand.Nearest) nearest = item;
        }
        if (nearest == null) return;
        var active = stats.PendingDown + stats.PendingUp;
        var drain = (stopping || !nearest.Seen) && active == 0 && (disposed || stats.Headroom < 0);
        if (!drain && !textureBudget.CanStart(now, true, nearest.Bytes, stats.Headroom, stats.Incoming, active))
        {
            stats.BudgetWaits++;
            return;
        }
        nearest.Returning = true;
        nearest.Started = now;
        textureBudget.StartedUpgrade(now);
        stats.PendingUp++;
        stats.Waiting--;
        stats.Incoming += nearest.Bytes;
    }

    private void StartReduction(TrackedTexture item, long now)
    {
        var opening = item.Opening!;
        item.Opening = null;
        SafeFileHandle? file = null;
        IDisposable? usage = null;
        try
        {
            file = opening.GetAwaiter().GetResult();
            if (!actors.IsCurrent(item.Actor) || !item.OwnerSeen || !router.Lifetimes.CanRead(item.Route.Revision)) return;
            var snapshot = actors.Registry.Select(item.Actor, router.Active).Snapshot;
            if (snapshot == null || !router.TryRead(item.Route.RequestPath, out var current, snapshot)
                || current.Revision != snapshot.Revision || current.Target != item.Route.Target)
            {
                item.Retry = now + 1500;
                return;
            }
            usage = router.Lifetimes.BeginUsage(item.Route.Revision);
            if (usage == null) return;
            textureTrial ??= new(scanner);
            if (!automaticHook)
            {
                hooks!.EnableTextureTrial(interop, textureTrial.Update);
                automaticHook = true;
            }
            var session = new NativeTextureTrial.Session(item.Handle, file, usage, item.Full) { Automatic = true };
            if (!textureTrial.Start(session, item.Header, hooks!, item.Route.RequestPath)) return;
            item.Session = session;
            item.Started = now;
            TextureStats.PendingDown++;
            TextureStats.Incoming += item.Small;
            TextureStats.Retained += item.Bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TextureStats.Skipped++;
            item.Retry = now + 30000;
        }
        catch (InvalidOperationException ex) when (automaticHook)
        {
            if (TextureStats.Failed++ == 0) log.Warning(ex, "Texture changed before automatic LOD selection.");
            item.Retry = now + 30000;
        }
        finally
        {
            if (item.Session == null)
            {
                usage?.Dispose();
                file?.Dispose();
            }
        }
    }

    private static void DiscardFile(TrackedTexture item)
    {
        if (item.Opening is not { IsCompleted: true } file) return;
        if (file.IsCompletedSuccessfully) file.Result.Dispose();
        else _ = file.Exception;
        item.Opening = null;
    }

    private void ScheduleReductions(long now)
    {
        var stats = TextureStats;
        candidates.Sort(static (a, b) =>
        {
            var order = (a.Opening == null).CompareTo(b.Opening == null);
            return order != 0 ? order : b.Demand.Nearest.CompareTo(a.Demand.Nearest);
        });
        long openingBytes = 0;
        foreach (var item in candidates)
            if (item.Opening != null) openingBytes += item.Bytes;
        foreach (var item in candidates)
        {
            if (item.Opening is { IsCompleted: false }) continue;
            if (item.Opening != null)
            {
                stats.Opening--;
                openingBytes -= item.Bytes;
            }
            if (stats.PendingUp != 0 || stats.Waiting != 0 || stats.Opening + stats.PendingDown >= 3
                || stats.Reduced + stats.Opening + stats.PendingDown >= TextureLodBudget.MaxSources
                || stats.Retained + openingBytes + item.Bytes > TextureLodBudget.MaxRetained
                || !textureBudget.CanStart(now, false, item.Small, stats.Headroom, stats.Incoming, stats.PendingDown))
            {
                if (item.Opening != null) DiscardFile(item);
                stats.BudgetWaits++;
                break;
            }
            if (item.Opening == null)
            {
                item.Opening = item.Open(Colours);
                openingBytes += item.Bytes;
                stats.Opening++;
            }
            else
            {
                StartReduction(item, now);
                if (item.Session != null) stats.Distant--;
            }
        }
    }

    private void ScanTextures(TextureLodPolicy policy, long now, bool stopping)
    {
        var stats = TextureStats;
        stats.Eligible = stats.Synced = stats.Shared = stats.HeldFull = stats.Opening = 0;
        candidates.Clear();
        expiredTextures.Clear();
        foreach (var item in automaticTextures.Values)
        {
            item.Demand.BeginScan();
            item.LastUser = null;
            item.OwnerSeen = false;
        }
        var observed = !stopping && CanScanTextures && ObserveTextures(policy);
        foreach (var item in automaticTextures.Values)
        {
            item.Demand.Resolve(policy, now);
            if (item.Seen)
            {
                stats.Eligible++;
                if (item.Synced) stats.Synced++;
                if (item.Demand.Shared) stats.Shared++;
                if (item.Demand.Shared && item.Demand.WantsFull) stats.HeldFull++;
            }
            if (item.Session != null) continue;
            if (item.OwnerSeen && now >= item.Retry && item.Demand.CanReduce && observed)
                candidates.Add(item);
            else DiscardFile(item);
            if (item.Opening != null) stats.Opening++;
            if (!item.OwnerSeen && item.Opening == null) expiredTextures.Add(item.Handle);
        }
        foreach (var handle in expiredTextures) automaticTextures.Remove(handle);
        stats.Distant = candidates.Count;
        TextureStatus = stopping ? "Restoring full resolution..." : !observed
            ? TextureLevel != 0 ? "Requires game texture LOD 0." : "Waiting for a world camera."
            : $"{stats.Eligible} eligible textures · {stats.Reduced} at quarter resolution";
    }

    private void UpdateAutomaticTextures()
    {
        var policy = TexturePolicy;
        var now = Environment.TickCount64;
        var stats = TextureStats;
        var stopping = disposed || !policy.Enabled || automaticFailed;
        try
        {
            textureBudget.Advance(now);
            PollAutomaticTextures(now, framework.IsFrameworkUnloading);
            var scan = now >= nextTextureScan || stopping;
            var start = Stopwatch.GetTimestamp();
            if (scan)
            {
                nextTextureScan = now + 100;
                ScanTextures(policy, now, stopping);
            }
            if (textureAdapter != null && !automaticFailed && !framework.IsFrameworkUnloading && (scan || stats.Incoming > 0))
            {
                var info = textureAdapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                stats.Usage = (long)info.CurrentUsage;
                stats.Headroom = Math.Max(0, (long)info.Budget - stats.Usage);
                if (stats.Baseline == null)
                {
                    stats.Baseline = stats.Usage;
                    stats.PeakUsage = stats.Usage;
                }
                stats.PeakUsage = Math.Max(stats.PeakUsage, stats.Usage);
            }
            ScheduleRestores(now, stopping);
            if (scan && !stopping && candidates.Count > 0) ScheduleReductions(now);
            stats.PeakIncoming = Math.Max(stats.PeakIncoming, stats.Incoming);
            if (scan)
            {
                stats.ScanMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                stats.WorstScanMs = Math.Max(stats.WorstScanMs, stats.ScanMs);
            }
            if (automaticTextures.Count != 0) return;
            if (automaticHook)
            {
                hooks!.DisableTextureTrial();
                automaticHook = false;
            }
            textureAdapter?.Dispose();
            textureAdapter = null;
            stats.Headroom = -1;
            if (stopping)
            {
                stats.Retiring = 0;
                TextureStatus = automaticFailed ? "Texture LODs unavailable. See the Dalamud log." : "Off";
            }
        }
        catch (Exception ex)
        {
            if (!automaticFailed) log.Warning(ex, "Stopping automatic texture LODs.");
            automaticFailed = true;
            stats.Failed++;
            stats.Headroom = -1;
            TextureStatus = "Texture LODs unavailable. See the Dalamud log.";
        }
    }
}
