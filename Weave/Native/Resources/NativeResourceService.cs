using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Diagnostics;
using CommonSync.Contracts;
using Dalamud.Plugin.Services;
using Weave.Core;

namespace Weave;

public sealed partial class NativeResourceService : IDisposable
{
    internal static readonly TimeSpan UnloadVisualTimeout = TimeSpan.FromSeconds(3);
    private readonly IGameInteropProvider interop;
    private readonly ISigScanner scanner;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Func<string, byte[]?> readGameFile;
    private readonly ResourceSnapshotStorage snapshotStorage;
    private readonly ResourceSnapshotRetirement snapshotRetirement;
    private readonly ResourceCacheRecovery cacheRecovery;
    private readonly TimelineCacheJournal timelineJournal;
    private readonly NativeAnimationHistory animationHistory;
    private readonly ConcurrentDictionary<long, string> cacheRecords = [];
    private bool recoveredMetadata;
    private readonly ResourceRequestRouter router = new();
    private readonly ConcurrentDictionary<ActorResourceActor, byte> capturedChanges = [];
    private readonly ActorResourceCapture capture;
    private readonly NativeActorRouting actors;
    private readonly NativeActorRedrawService redraw;
    private readonly ResourceLeaseBook leases;
    private readonly IClientState client;
    private readonly ICondition conditions;
    private readonly ConcurrentDictionary<long, string> generatedSnapshots = [];
    private readonly Dictionary<long, NativeFileSnapshot> localSnapshots = [];
    private NativeResourceHooks? hooks;
    internal NativeLodPrototype Lods { get; }
    internal Bc7Cache Colours { get; }
    private NativeMetadataHooks? metadataHooks;
    private NativeModelMetadataHooks? modelHooks;
    private NativeSubresourceHooks? subresourceHooks;
    private NativeActorHooks? actorHooks;
    private NativeCopyHooks? copyHooks;
    private NativeAnimationHooks? animationHooks;
    private NativeVfxHooks? vfxHooks;
    private NativeDeformerHooks? deformerHooks;
    private NativeShaderResources? shaderResources;
    private NativeShaderHooks? shaderHooks;
    private NativeMeshHook? meshHook;
    private NativePapHooks? papHooks;
    private NativePathHooks? pathHooks;
    private NativeScreenViews? screenViews;
    private bool disposed;
    private readonly TaskCompletionSource assignmentsCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action? pollStop;
    internal Action<string>? UnloadDelayed { private get; set; }
    public Task AssignmentsCleared => assignmentsCleared.Task;
    public Task Stopped => stopped.Task;
    public void PollStop()
    {
        if (framework.IsFrameworkUnloading) screenViews?.CancelPending();
        redraw.PollStop(); pollStop?.Invoke();
    }
    public NativeFileSnapshot? Active => router.Active;
    public NativeResourceService(IGameInteropProvider interop, ISigScanner scanner, IFramework framework, IPluginLog log,
        Func<string, byte[]?> readGameFile, string generatedDirectory, IObjectTable objects, ICondition conditions, IClientState client, ITargetManager targets,
        IEnumerable<KeyValuePair<string, uint>> actionTimelines, IReadOnlySet<uint> humanModels, IReadOnlySet<uint> mannequinIds)
    {
        this.interop = interop; this.scanner = scanner; this.framework = framework; this.log = log;
        Lods = new(Path.GetDirectoryName(generatedDirectory)!, log);
        Colours = new(Path.GetDirectoryName(generatedDirectory)!, SnowcloakModelReader.Open,
            (bytes, token) => Bc7Encoder.Encode(bytes, 0, token), error => log.Warning(error, "Could not prepare a local BC7 texture."));
        capture = new(actor => capturedChanges.TryAdd(actor, 0));
        this.readGameFile = readGameFile; snapshotStorage = new(generatedDirectory); snapshotRetirement = new(router, CleanupSnapshot); this.client = client; this.conditions = conditions;
        actors = new(objects, framework, router, scanner, client, humanModels, mannequinIds);
        using var process = Process.GetCurrentProcess(); cacheRecovery = new(generatedDirectory, $"{process.Id}:{process.StartTime.ToUniversalTime().Ticks}");
        router.TimelineCache.Configure(actionTimelines);
        foreach (var state in cacheRecovery.LoadTimelines((path, error) => log.Warning(error, "Could not recover timeline cache {Path}.", path))) router.TimelineCache.Restore(state);
        var timelineOwner = Guid.NewGuid(); timelineJournal = new(router.TimelineCache, state => cacheRecovery.SaveTimeline(timelineOwner, state), error => log.Warning(error, "Could not save timeline cache state."));
        var recoveredCount = 0;
        foreach (var file in cacheRecovery.Load((path, error) => log.Warning(error, "Could not recover resource cache {Path}.", path)))
        {
            try
            {
                var snapshot = router.RestoreCache(file.Entry.Snapshot); cacheRecords[snapshot.Revision] = file.Path;
                if (file.Entry.Directory is { } owned) generatedSnapshots[snapshot.Revision] = owned;
                recoveredMetadata |= snapshot.Metadata?.Count > 0; recoveredCount++;
            }
            catch (Exception exception) { log.Warning(exception, "Could not restore resource cache {Path}.", file.Path); }
        }
        leases = new(actors.Registry);
        redraw = new(framework, objects, actors, conditions, client, targets, RefreshScreen, log);
        animationHistory = new(Path.Combine(Path.GetDirectoryName(generatedDirectory)!, "animation-history"), actors, router, framework, log);
        framework.Update += ReclaimLocalSnapshots;
        animationTargets = targets;
        framework.Update += UpdateDistantAnimations;
        actors.Observed = ObserveAssignment;
        actors.OwnershipChanged = actor => assignmentChanges[actor] = 0;
        var restoredTimelines = router.TimelineCache.Capture();
        _ = framework.RunOnFrameworkThread(() =>
        {
            if (disposed) return;
            try
            {
                var configuration = scanner.GetStaticAddressFromSig(NativeResourceSignatures.LodConfig);
                unsafe { Lods.Distances.Initialize(interop, actors.Registry, (byte**)configuration); }
            }
            catch (Exception exception) { log.Warning(exception, "Could not initialize character LOD distances."); }
            if (recoveredCount == 0 && restoredTimelines.Keys.IsEmpty && restoredTimelines.Ids.IsEmpty) return;
            try { Initialize(null); }
            catch (Exception exception) { log.Error(exception, "Could not initialize recovered resource hooks."); }
        });
    }
    public event Action<ActorResourceActor>? LocalChanged;
    public event Action<ActorResourceIdentity, ActorResourceIdentity>? CharacterCopied { add => actors.Copied += value; remove => actors.Copied -= value; }
    public ImmutableArray<Weave.Appearance.Core.AppearanceCopyPair> AppearanceCopies()
        => actors.CopyLinks().Where(link => actors.IsCurrent(link.Copy) && actors.IsCurrent(link.Source))
            .Select(link => new Weave.Appearance.Core.AppearanceCopyPair(
                new(link.Copy.Identity.Index, link.Copy.Identity.ObjectId, link.Copy.Identity.Address, link.Copy.Identity.EntityId),
                new(link.Source.Identity.Index, link.Source.Identity.ObjectId, link.Source.Identity.Address, link.Source.Identity.EntityId))).ToImmutableArray();
    public ImmutableArray<NativeResourceActor> Actors() { ObjectDisposedException.ThrowIf(disposed, this); Initialize(router.Active); return actors.Actors(); }
    public NativeResourceActor? FindActor(ushort index) { CheckFramework(); Initialize(router.Active); return actors.AtIndex(index); }
    public bool IsCurrent(NativeResourceActor actor) => !disposed && actors.IsCurrent(actor.Actor);
    public string? ActorCollection(NativeResourceActor actor) => actors.Registry.Select(actor.Actor, router.Active).Snapshot?.Name;
    public bool HasTemporaryResources(NativeResourceActor actor) => actors.Registry.HasTemporaryAssignment(actor.Actor);
    public ActorRedrawPhase? RedrawPhase(NativeResourceActor actor) => redraw.Phase(actor.Actor);
    public ActorRedrawResult? RedrawResult(NativeResourceActor actor) => redraw.Result(actor.Actor);
    public async Task<ActorRedrawResult> RequestRedraw(NativeResourceActor actor, CancellationToken token)
    {
        var ticket = await framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this); Initialize(router.Active); return redraw.Request(actor.Actor, token);
        });
        return await ticket.Completion;
    }
    internal async Task<ActorRedrawResult[]> RequestRedrawAll(CancellationToken token)
    {
        var tickets = await framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested(); CheckFramework(); Initialize(router.Active);
            return redraw.RequestAll(token);
        });
        return await Task.WhenAll(tickets.Select(ticket => ticket.Completion));
    }
    internal NativeMeshHook MeshHook()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return meshHook ??= new(interop, Lods);
    }

    internal void StopProfiling()
    {
        if (meshHook == null) return;
        meshHook.Sample = null;
        if (meshHook.Resources != null) return;
        meshHook.Dispose();
        meshHook = null;
    }

    internal ShaderOverrides ShaderSlots => router.ShaderSlots;
    internal void SampleShaders(ShaderTimings? sample)
    {
        if (shaderResources != null) shaderResources.Sample = sample;
    }
    internal byte? TextureLevel => hooks?.TextureLevel;
    internal NativeLodPreview PreviewLod(byte level) => Lods.Distances.Preview(level);

    private void Initialize(NativeFileSnapshot? snapshot)
    {
        hooks ??= new(interop, scanner, router, log, actors, resource => vfxHooks?.ObserveResource(resource), capture, Lods, Colours);
        subresourceHooks ??= new(interop, router);
        pathHooks ??= new(interop, scanner, actors, router);
        actorHooks ??= new(interop, pathHooks.HumanTable, actors);
        copyHooks ??= new(interop, actors);
        shaderResources ??= new(scanner, router);
        deformerHooks ??= new(interop, scanner, pathHooks.HumanTable, actors, router, shaderResources);
        if (shaderResources.Enabled(ShaderOverrides.MeshPass)) MeshHook().Resources = shaderResources;
        shaderHooks ??= new(interop, scanner, pathHooks.HumanTable, shaderResources);
        animationHooks ??= new(interop, scanner, actors, conditions, router.TimelineCache, framework);
        vfxHooks ??= new(interop, scanner, actors, router, framework);
        papHooks ??= new(interop, scanner, router, actors, framework, log, capture, hooks.ObservePendingRead);
        modelHooks ??= new(interop, router, actors);
        if (snapshot?.Metadata?.Count > 0 || recoveredMetadata) metadataHooks ??= new(interop, router);
    }
    public Task RebuildScreenActor(Weave.Appearance.NativeActor actor, Action rebuild, CancellationToken token)
    {
        var target = actors.AtIndex(checked((ushort)actor.Index));
        if (target is null || target.Actor.Identity.Address != actor.Address || target.Actor.Identity.EntityId != actor.EntityId)
            throw new InvalidOperationException("Screen actor is no longer available.");
        return RefreshScreen(target.Actor, rebuild, token, null);
    }
    private Task RefreshScreen(ActorResourceActor actor, Action rebuild, CancellationToken token, Func<bool>? current)
    {
        if (screenViews is null) Initialize(router.Active);
        screenViews ??= new(interop, scanner, actors, framework, log);
        return screenViews.Request(actor, rebuild, token, current);
    }
    public Task ApplyFiles(Guid collection, string name, ImmutableArray<LocalRedirect> files, CancellationToken token)
        => ApplyCollection(collection, name, new(files, new([]), []), token);
    public async Task ApplyCollection(Guid collection, string name, EffectiveCollection resolved, CancellationToken token)
    {
        var prepared = await Task.Run(() => PrepareCollection(collection, name, resolved, token), token);
        try
        {
            await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
                Initialize(prepared.Snapshot);
                var before = CaptureActorSelections();
                router.Publish(prepared.Snapshot);
                localSnapshots[prepared.Snapshot.Revision] = prepared.Snapshot;
                ReclaimLocalSnapshots(framework);
                NotifyLocalChanged();
                QueueChangedActors(before);
            });
        }
        catch { _ = RetireSnapshot(prepared.Snapshot.Revision); throw; }
    }
    public async Task ApplyActor(NativeResourceActor actor, Guid collection, string name, EffectiveCollection resolved, CancellationToken token)
    {
        var prepared = await Task.Run(() => PrepareCollection(collection, name, resolved, token), token);
        try
        {
            await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
                if (!actors.IsCurrent(actor.Actor)) throw new InvalidOperationException("Actor is no longer available.");
                Initialize(prepared.Snapshot); actors.Registry.Assign(actor.Actor, prepared.Snapshot);
                localSnapshots[prepared.Snapshot.Revision] = prepared.Snapshot;
                ReclaimLocalSnapshots(framework);
                NotifyLocalChanged(actor.Actor);
            });
        }
        catch { _ = RetireSnapshot(prepared.Snapshot.Revision); throw; }
    }
    public Task ClearActor(NativeResourceActor actor, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
        if (!actors.IsCurrent(actor.Actor)) throw new InvalidOperationException("Actor is no longer available.");
        actors.Registry.Unassign(actor.Actor);
        ReclaimLocalSnapshots(framework);
        NotifyLocalChanged(actor.Actor);
    });
    private (NativeFileSnapshot Snapshot, string? Directory) PrepareCollection(Guid collection, string name, EffectiveCollection resolved,
        CancellationToken token, ImmutableArray<ResolvedFile> syncedFiles = default)
    {
        token.ThrowIfCancellationRequested(); var compiled = CollectionAssetCompiler.Compile(resolved, readGameFile, token);
        var prepared = snapshotStorage.Prepare(resolved, compiled, token);
        NativeFileSnapshot? snapshot = null;
        try
        {
            snapshot = router.Prepare(collection, name, prepared.Files, syncedFiles, token, Colours.Enabled) with { Metadata = compiled.Plan, LogicalFiles = resolved.Files, LogicalMetadata = resolved.Metadata };
            if (!syncedFiles.IsDefaultOrEmpty && Colours.Enabled)
                foreach (var route in snapshot.Files.Values) Colours.Prepare(route);
            if (prepared.Directory is not null) generatedSnapshots[snapshot.Revision] = prepared.Directory;
            if (!syncedFiles.IsDefaultOrEmpty && Lods.Enabled)
            {
                foreach (var file in snapshot.Files.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.Target.EndsWith(".mdl", StringComparison.Ordinal) && file.SharedIdentity != null)
                        Lods.Cache.Prepare(snapshot.Revision, file.Target);
                }
            }
            cacheRecords[snapshot.Revision] = cacheRecovery.Save(router.ExportCache(snapshot), prepared.Directory);
            return (snapshot, prepared.Directory);
        }
        catch { if (snapshot is not null) _ = RetireSnapshot(snapshot.Revision); else if (prepared.Directory is not null) DeletePreparedDirectory(prepared.Directory); throw; }
    }
    private void CleanupSnapshot(long revision)
    {
        Lods.Cache.Release(revision);
        if (generatedSnapshots.TryGetValue(revision, out var directory)) DeletePreparedDirectory(directory);
        if (cacheRecords.TryGetValue(revision, out var record)) { cacheRecovery.Delete(record); cacheRecords.TryRemove(revision, out _); }
    }
    private async Task RetireSnapshot(long revision)
    {
        try
        {
            var result = await snapshotRetirement.Retire(revision).ConfigureAwait(false);
            if (!result.Retired) log.Warning("Resource generation {Revision} retained its files: {Reason}", revision, result.Error ?? "Native retirement was not observed.");
        }
        catch (Exception exception) { log.Warning(exception, "Could not reclaim resource generation {Revision}.", revision); }
    }
    public Task Clear(CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
        var before = CaptureActorSelections(); router.Clear(); ReclaimLocalSnapshots(framework); NotifyLocalChanged(); QueueChangedActors(before);
    });
    private void ReclaimLocalSnapshots(IFramework update)
    {
        if (disposed) return;
        if (textureScan is { IsCompleted: true }) textureScan = null;
        UpdateTexturePreview();
        UpdateLodRedraws();
        foreach (var (actor, _) in capturedChanges)
            if (capturedChanges.TryRemove(actor, out _) && actors.IsCurrent(actor)) NotifyLocalChanged(actor);
        if (localSnapshots.Count == 0) return;
        var referenced = actors.Registry.AssignedSnapshots.Select(s => s.Revision).ToHashSet();
        foreach (var snapshot in assignmentSnapshots) referenced.Add(snapshot.Revision);
        FlushAssignmentChanges();
        if (router.Active is { } active) referenced.Add(active.Revision);
        foreach (var revision in localSnapshots.Keys.Where(r => !referenced.Contains(r)).ToArray())
            if (localSnapshots.Remove(revision)) _ = RetireSnapshot(revision);
    }
    private void NotifyLocalChanged(ActorResourceActor? changed = null)
    {
        try
        {
            var affected = changed is null ? actors.Actors().Select(a => a.Actor).Where(actors.Registry.UsesDefault) : actors.Registry.Dependents(changed, includeLocalOnly: true).Prepend(changed);
            foreach (var actor in affected)
                if (actors.IsCurrent(actor) && !actors.Registry.HasTemporaryAssignment(actor)) LocalChanged?.Invoke(actor);
        }
        catch (Exception exception) { log.Error(exception, "Could not publish a local resource change."); }
    }
    public void Dispose() => Dispose(Task.CompletedTask);
    public void Dispose(Task appearanceStopped)
    {
        if (disposed) return; disposed = true; framework.Update -= ReclaimLocalSnapshots;
        framework.Update -= UpdateDistantAnimations;
        actors.Observed = null; actors.OwnershipChanged = null; actors.Copied = null;
        void Stop()
        {
            AnimationLods?.Dispose();
            AnimationLods = null;
            PreviewQuarter = false;
            BenchmarkRequested = false;
            lodChecks.Clear();
            Lods.Enabled = false;
            Colours.Enabled = false;
            conversionStop.Cancel();
            Lods.Distances.Dispose();
            var affected = hooks is null || framework.IsFrameworkUnloading ? [] : CaptureActorSelections().Where(pair => pair.Value is not null).Select(pair => pair.Key).ToArray();
            var started = Stopwatch.GetTimestamp();
            var phase = "restoring actor appearance";
            string? reportedPhase = null;
            void ReportUnload(IFramework _)
            {
                if (phase == "restoring actor appearance" && appearanceStopped.IsCompleted) phase = "restoring actor draw state";
                if (framework.IsFrameworkUnloading || reportedPhase == phase || Stopwatch.GetElapsedTime(started) < UnloadVisualTimeout) return;
                var (activeCalls, pendingReads) = hooks?.FileReadStatus() ?? default;
                log.Warning("Weave is still unloading: {Phase}. Active file callbacks: {Active}. Queued reads: {Queued}.", phase, activeCalls, pendingReads);
                if (reportedPhase is null)
                {
                    try { UnloadDelayed?.Invoke(phase); }
                    catch (Exception exception) { log.Debug(exception, "Could not show the Weave unload notification."); }
                }
                reportedPhase = phase;
            }
            framework.Update += ReportUnload;
            hooks?.StopRedirecting(); papHooks?.StopRedirecting();
            router.Clear(); router.SetInterface(null);
            foreach (var lease in leases.Leases) leases.BeginRelease(lease.Owner);
            lock (assignmentGate) { actors.Registry.ClearAssignments(); assignmentSnapshots = []; }
            assignmentsCleared.TrySetResult();
            foreach (var snapshot in leases.Leases.SelectMany(l => l.PreparedSnapshots)) _ = RetireSnapshot(snapshot.Revision);
            foreach (var revision in localSnapshots.Keys) _ = RetireSnapshot(revision);
            localSnapshots.Clear();
            redraw.Stop(results =>
            {
                foreach (var result in results.Where(result => !framework.IsFrameworkUnloading && result.Outcome is not (ActorRedrawOutcome.Ready or ActorRedrawOutcome.ActorAbsent)))
                    log.Warning("Resource restoration during unload finished with {Outcome}: {Error}", result.Outcome, result.Error ?? string.Empty);
                void Finish(IFramework update)
                {
                    if (!appearanceStopped.IsCompleted) return;
                    phase = "restoring the texture preview";
                    UpdateTexturePreview();
                    if (TexturePreviewBusy || AutomaticTexturesBusy) return;
                    phase = "waiting for animation and effect callbacks";
                    if (papHooks?.TryStop() == false || animationHooks?.TryStop() == false || vfxHooks?.TryStop() == false) return;
                    phase = "waiting for native file reads";
                    if (hooks?.TryDrainFileReads(framework.IsFrameworkUnloading) == false) return;
                    framework.Update -= ReportUnload;
                    UnloadDelayed = null;
                    framework.Update -= Finish; pollStop = null;
                    try { screenViews?.Dispose(); copyHooks?.Dispose(); modelHooks?.Dispose(); metadataHooks?.Dispose(); shaderHooks?.Dispose(); meshHook?.Dispose(); deformerHooks?.Dispose(); vfxHooks?.Dispose(); animationHooks?.Dispose(); actorHooks?.Dispose(); pathHooks?.Dispose(); subresourceHooks?.Dispose(); hooks?.Dispose(); }
                    finally
                    {
                        var history = animationHistory.DisposeAsync();
                        router.Lifetimes.Stop(); actors.Dispose(); _ = StopJournals(history);
                    }
                }
                pollStop = () => Finish(framework);
                framework.Update += Finish;
                Finish(framework);
            }, affected, appearanceStopped, UnloadVisualTimeout);
        }
        if (framework.IsInFrameworkUpdateThread) Stop(); else _ = framework.RunOnFrameworkThread(Stop);
    }
    private async Task StopJournals(ValueTask history)
    {
        try { await history.ConfigureAwait(false); }
        catch (Exception error) { log.Warning(error, "Could not finish saving animation history."); }
        try
        {
            if (lodValidation != null)
            {
                try { await lodValidation.Files.ConfigureAwait(false); }
                catch (Exception error) { log.Warning(error, "Could not finish the pending LOD file check."); }
            }
            if (textureScan != null)
            {
                try { await textureScan.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception error) { log.Warning(error, "Stopped BC7 scan during unload."); }
            }
            if (conversion != null)
            {
                try { await conversion.ConfigureAwait(false); }
                catch (Exception error) { log.Warning(error, "Stopped BC7 conversion during unload."); }
            }
            conversionStop.Dispose();
            await Colours.DisposeAsync().ConfigureAwait(false);
            await Lods.Cleanup().ConfigureAwait(false);
            await timelineJournal.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) { log.Warning(exception, "Could not finish saving timeline cache state."); }
        finally { stopped.TrySetResult(); }
    }
}
