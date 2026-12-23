using System.Collections.Concurrent;
using System.Text.Json;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.System.File;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed class NativeLodPrototype
{
    private sealed class Load(nint handle, nint descriptor, SharedLodModel model, bool preview, string? synced, bool original)
    {
        internal readonly string? Synced = synced;
        internal readonly bool Original = original;
        internal readonly bool Preview = preview;
        internal readonly nint Handle = handle, Descriptor = descriptor;
        internal readonly SharedLodModel Model = model;
        internal int Calls, Reuses;
    }

    private unsafe delegate nint LoadVertex(ResourceHandle* handle, FileDescriptor* descriptor, uint offset, uint size, byte lod);
    [ThreadStatic] private static Load? current;
    private Hook<LoadVertex>? vertex;
    private readonly Task preparation;
    private readonly IPluginLog log;
    private sealed record PreviewModel(string Source, string Sha256);
    private volatile PreviewModel? preview;
    private readonly ConcurrentDictionary<nint, SharedLodModel> shared = new();
    private NativeLodMemory? memory;
    internal NativeLodDistances Distances { get; }
    internal volatile RenderSample? Sample;
    internal volatile TextureTrace? TextureTrace;
    internal SharedLodCache Cache { get; }
    internal LodMemory? Memory => memory?.Snapshot();
    internal bool IsShared(nint handle) => shared.ContainsKey(handle);
    internal SharedLodModel? SharedModel(nint handle) => shared.TryGetValue(handle, out var model) ? model : null;
    internal bool CanRedraw => available && Enabled;
    internal int Redraws { get; set; }
    internal int SharedResources => shared.Count;
    private volatile bool available;
    internal sealed class LoadedModel(nint handle) { internal readonly nint Handle = handle; }
    private LoadedModel? observed;
    internal nint Observed => Volatile.Read(ref observed)?.Handle ?? 0;
    internal LoadedModel? CurrentLoad => Volatile.Read(ref observed);
    private readonly long[] draws = new long[3];
    internal bool Enabled { get => Cache.Enabled; set => Cache.Enabled = value; }
    private volatile string? failure;
    internal string Status => failure ??
        $"{Cache.Pending:N0} pending, {Cache.Count:N0} ready, {SharedResources:N0} loaded.";

    internal NativeLodPrototype(string directory, IPluginLog log)
    {
        this.log = log;
        Distances = new(this, log);
        Cache = new(directory, error => log.Warning(error, "Could not prepare or retire model LODs."));
        var path = Path.Combine(directory, "lod-test.json");
        var local = File.Exists(path);
        preparation = local ? Task.Run(() => Prepare(path)) : Task.CompletedTask;
    }

    private void Prepare(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 8 * 1024 * 1024) throw new InvalidDataException("Index recipe too large.");
            var model = JsonSerializer.Deserialize<PreviewModel>(input) ?? throw new InvalidDataException();
            if (!Path.IsPathFullyQualified(model.Source)) return;
            preview = model with { Source = ResourceRequestRouter.Normalize(model.Source) };
            Cache.Prepare(0, preview.Source);
        }
        catch (Exception error)
        {
            log.Warning(error, "Could not prepare the local LOD preview model.");
        }
    }

    internal unsafe void Initialize(IGameInteropProvider interop)
    {
        try
        {
            vertex = interop.HookFromSignature<LoadVertex>(NativeResourceSignatures.LoadMdlVertex, Vertex);
            vertex.Enable();
            available = true;
        }
        catch (Exception error)
        {
            log.Warning(error, "The model vertex loader is unavailable. Using original models.");
            failure = "Vertex sharing unavailable on this game version.";
            return;
        }
        try { memory = new(interop, this, log); }
        catch (Exception error) { log.Warning(error, "LOD memory tracking unavailable."); }
    }

    internal unsafe byte Read(nint reader, FileDescriptor* descriptor, int priority, byte sync, NativeFileRoute route, NativeFileReader read)
    {
        var path = route.Target;
        var handle = descriptor->ResourceHandle;
        if (!Enabled || !available || handle->Type.Value != (uint)ResourceHandleType.HandleCategory.Chara)
            return NativeFileReadScope.Execute(reader, descriptor, priority, sync, path, true, read);
        StagedLod? staged;
        try { staged = Cache.ForRead(route.Revision, path); }
        catch (Exception error)
        {
            log.Warning(error, "Could not check the LOD source. Using the original model.");
            staged = null;
        }
        var synced = route.SharedIdentity != null ? path : null;
        if (staged == null && synced == null) return NativeFileReadScope.Execute(reader, descriptor, priority, sync, path, true, read);
        var previous = current;
        var local = preview;
        var load = new Load((nint)handle, (nint)descriptor, staged?.Model ?? default,
            staged != null && path == local?.Source && staged.Sha256.Equals(local.Sha256, StringComparison.OrdinalIgnoreCase),
            synced, staged == null);
        current = load;
        try { return NativeFileReadScope.Execute(reader, descriptor, priority, sync, path, true, read, staged?.Path); }
        finally
        {
            current = previous;
            if (!load.Original && (load.Calls != 1 || load.Reuses != 2))
            {
                available = false;
                failure = "Unexpected vertex load sequence. Model simplification disabled.";
                log.Warning("LOD sharing stopped. Vertex calls {Calls}, reused slots {Reuses}.", load.Calls, load.Reuses);
            }
        }
    }

    private unsafe nint Vertex(ResourceHandle* handle, FileDescriptor* descriptor, uint offset, uint size, byte lod)
    {
        var load = current;
        if (load == null || load.Original || (nint)handle != load.Handle || (nint)descriptor != load.Descriptor)
            return vertex!.OriginalDisposeSafe(handle, descriptor, offset, size, lod);

        if (offset != load.Model.VertexOffset || size != load.Model.VertexBytes || lod != load.Calls + load.Reuses) return 0;
        if (lod == 0)
        {
            load.Calls++;
            return vertex!.OriginalDisposeSafe(handle, descriptor, offset, size, lod);
        }
        if (lod > 2) return 0;
        var buffer = *(ReferencedClassBase**)((byte*)handle + 0x198);
        if (buffer == null || buffer->RefCount == 0 || *(uint*)((byte*)buffer + 0x38) != size || *(nint*)((byte*)buffer + 0x40) == 0) return 0;
        try { buffer->IncRef(); } 
        catch (Exception error)
        {
            log.Warning(error, "Could not retain the shared vertex buffer.");
            return 0;
        }
        load.Reuses++;
        return (nint)buffer;
    }

    internal unsafe void Loaded(ResourceHandle* handle, FileDescriptor* descriptor, byte result)
    {
        var load = current;
        if (load == null || load.Handle != (nint)handle || load.Descriptor != (nint)descriptor) return;
        if (load.Original)
        {
            if (result == 1 && load.Synced != null)
            {
                try { Cache.RecordSyncedLoad(load.Synced, false); }
                catch (Exception error) { log.Warning(error, "Could not record an original model load."); }
            }
            return;
        }
        var slots = (nint*)((byte*)handle + 0x198);
        if (result != 1 || slots[0] == 0 || slots[0] != slots[1] || slots[0] != slots[2] || load.Calls != 1 || load.Reuses != 2)
        {
            available = false;
            failure = "Shared model load failed. Model simplification disabled.";
            log.Warning("Shared LOD model load failed. Result {Result}.", result);
            return;
        }
        try
        {
            shared[(nint)handle] = load.Model;
            if (load.Synced != null) Cache.RecordSyncedLoad(load.Synced, true);
            if (load.Preview) Volatile.Write(ref observed, new LoadedModel((nint)handle));
            log.Debug("Shared LOD loaded. Preview {Preview}, vertex bytes {Bytes}, references {Refs}.",
                load.Preview, load.Model.VertexBytes, ((ReferencedClassBase*)slots[0])->RefCount);
        }
        catch (Exception error) { log.Warning(error, "Could not register the shared LOD model."); }
    }

    internal void Forget(nint handle)
    {
        shared.TryRemove(handle, out _);
        var active = CurrentLoad;
        if (active?.Handle == handle) Interlocked.CompareExchange(ref observed, null, active);
    }

    internal void SamplePreview(nint handle, uint level)
    {
        if (level < 3 && handle == Observed) Interlocked.Increment(ref draws[level]);
    }

    internal long Draws(int level) => Volatile.Read(ref draws[level]);
    internal void Reset()
    {
        Distances.Reset();
        for (var i = 0; i < 3; i++) Interlocked.Exchange(ref draws[i], 0);
    }

    internal void Stop()
    {
        available = false;
        memory?.Dispose();
        vertex?.Dispose();
    }

    internal async Task Cleanup()
    {
        await preparation.ConfigureAwait(false);
        await Task.Run(Cache.Dispose).ConfigureAwait(false);
    }
}
