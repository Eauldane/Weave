using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using CommonSync.Contracts;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.File;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe partial class NativeResourceHooks : IDisposable
{
    private delegate ResourceHandle* GetSync(nint manager, uint* category, uint* type, uint* hash, byte* path, void* parameters, byte* file, uint line);
    private delegate ResourceHandle* GetAsync(nint manager, uint* category, uint* type, uint* hash, byte* path, void* parameters, byte locked, byte* file, uint line);
    private delegate ResourceHandle* Increment(ResourceHandle* handle);
    private delegate byte Decrement(ResourceHandle* handle);
    private delegate nint DestroyResource(ResourceHandle* handle);
    private delegate nint CreateFile(char* name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    private readonly ResourceRequestRouter router;
    private readonly IPluginLog log;
    private readonly NativeActorRouting actors;
    private readonly Action<nint> acquired;
    private readonly ActorResourceCapture capture;
    private readonly NativeLodPrototype lods;
    private readonly Bc7Cache colours;
    private readonly ConcurrentDictionary<nint, NativeTextureTrial.Session> textureTrials = new();
    internal NativeTextureTrial.Session? TextureTrial { get; private set; }

    internal void TrackTrial(NativeTextureTrial.Session session)
    {
        textureTrials[session.Handle] = session;
        if (!session.Automatic) TextureTrial = session;
    }

    internal void ForgetTrial(NativeTextureTrial.Session session)
    {
        textureTrials.TryRemove(session.Handle, out _);
        if (TextureTrial == session) TextureTrial = null;
    }

    private NativeTextureTrial.Session? FindTrial(nint handle) => textureTrials.GetValueOrDefault(handle);
    private delegate byte UpdateTextureLod(ResourceHandle* resource, ulong time);
    private Hook<UpdateTextureLod>? updateTextureLod;

    internal void EnableTextureTrial(IGameInteropProvider interop, nint address)
    {
        updateTextureLod ??= interop.HookFromAddress<UpdateTextureLod>(address, UpdateTextureLodDetour);
        if (!updateTextureLod.IsEnabled) updateTextureLod.Enable();
    }

    private byte UpdateTextureLodDetour(ResourceHandle* resource, ulong time)
    {
        if (FindTrial((nint)resource) is not { } session)
            return updateTextureLod!.OriginalDisposeSafe(resource, time);
        if (resource->UserData != 0)
        {
            if (session.Automatic && !session.Restoring && resource->UserData == 2) return 0;
            return updateTextureLod!.OriginalDisposeSafe(resource, time);
        }

        // The native copy path can publish an uninitialised immutable texture, Use
        // manager's queued reread result (1) for this handle in both directions
        var levels = (byte*)resource + 0x6C;
        if (session.Requested || session.Restoring || resource->FileHandleIndex.Flags != 0) return 0;
        session.Requested = true;
        levels[2] = levels[3] = 0;
        levels[0] = levels[1] = 2;
        *(uint*)(levels + 4) = (uint)(time / 1000);
        return 1;
    }

    internal void DisableTextureTrial() => updateTextureLod?.Disable();
    private Hook<GetSync>? getSync;
    private Hook<GetAsync>? getAsync;
    private Hook<Increment>? increment;
    private Hook<Decrement>? decrement;
    private Hook<DestroyResource>? destroyResource;
    private Hook<NativeFileReader>? readSqPack;
    private Hook<CreateFile>? createFile;
    private readonly NativeFileReader readFile;
    private readonly ConcurrentDictionary<(string Path, uint Type), byte> localFiles = [];
    private readonly ConcurrentDictionary<ulong, uint> localChecksums = [];
    private readonly object fileGate = new();
    private readonly HashSet<nint> pendingReads = [];
    private int activeFileCalls;
    private bool stopRedirects;
    private bool fileAdmissionClosed;
    private int reportedZeroReferenceDecrement;

    public NativeResourceHooks(IGameInteropProvider interop, ISigScanner scanner, ResourceRequestRouter router, IPluginLog log, NativeActorRouting actors, Action<nint> acquired, ActorResourceCapture capture, NativeLodPrototype lods, Bc7Cache colours)
    {
        this.colours = colours;
        this.lods = lods;
        this.router = router; this.log = log; this.actors = actors; this.acquired = acquired; this.capture = capture;
        try
        {
            readFile = Marshal.GetDelegateForFunctionPointer<NativeFileReader>(scanner.ScanText(NativeResourceSignatures.ReadFile));
            getSync = interop.HookFromSignature<GetSync>(NativeResourceSignatures.GetSync, GetSyncDetour);
            getAsync = interop.HookFromSignature<GetAsync>(NativeResourceSignatures.GetAsync, GetAsyncDetour);
            increment = interop.HookFromSignature<Increment>(NativeResourceSignatures.IncRef, IncrementDetour);
            decrement = interop.HookFromAddress<Decrement>((nint)ResourceHandle.MemberFunctionPointers.DecRef, DecrementDetour);
            destroyResource = interop.HookFromSignature<DestroyResource>(NativeResourceSignatures.DestroyResource, DestroyResourceDetour);
            readSqPack = interop.HookFromSignature<NativeFileReader>(NativeResourceSignatures.ReadSqPack, ReadSqPackDetour);
            createFile = interop.HookFromImport<CreateFile>(null, "KERNEL32.dll", "CreateFileW", 0, CreateFileDetour);
            CreateSubtypeHooks(interop, scanner);
            lods.Initialize(interop);
            foreach (var snapshot in router.CachedSnapshots)
                foreach (var file in snapshot.Files)
                {
                    var type = Path.GetExtension(file.Key) switch { ".mdl" => Mdl, ".tex" => Tex, ".scd" => Scd, _ => 0U };
                    if (type != 0 && file.Value.Kind == LocalRedirectKind.SourceFile) TrackLocal(file.Value, type);
                }
            destroyResource.Enable(); createFile.Enable(); readSqPack.Enable(); EnableSubtypeHooks(); increment.Enable(); decrement.Enable(); getSync.Enable(); getAsync.Enable();
        }
        catch { Dispose(); throw; }
    }

    private NativeFileRoute? PrepareRequest(string? requested, uint type)
    {
        if (requested is null) return null;
        try
        {
            if (router.TryRead(requested, out var existing))
            {
                if (existing.Kind == LocalRedirectKind.SourceFile) TrackLocal(existing, type);
                return null;
            }
            if (Volatile.Read(ref stopRedirects)) return null;
            var resolved = router.Resolve(requested, type);
            if (type == 0x706170 && resolved is not null) resolved = router.Compact(resolved);
            if (resolved?.Kind == LocalRedirectKind.SourceFile) TrackLocal(resolved, type);
            return resolved;
        }
        catch (Exception exception) { log.Error(exception, "Could not resolve a Weave resource request."); return null; }
    }
    private static uint Hash(string path, void* parameters) => parameters == null ? NativeResourceHash.Request(path)
        : NativeResourceHash.Request(path, *(uint*)((byte*)parameters + 16), *(uint*)((byte*)parameters + 20));
    private ResourceHandle* IncrementDetour(ResourceHandle* handle)
    {
        if (handle->RefCount != 0) return increment!.OriginalDisposeSafe(handle);
        if (Volatile.Read(ref stopRedirects) && !router.Lifetimes.IsObserved((nint)handle))
            return increment!.OriginalDisposeSafe(handle);
        using var call = EnterFileCall();
        if (!call.Admitted) return increment!.OriginalDisposeSafe(handle);
        using var scope = router.SuppressResolution();
        var result = increment!.OriginalDisposeSafe(handle);
        if (router.Lifetimes.IsObserved((nint)handle)) ObservePendingRead((nint)result);
        return result;
    }

    private byte DecrementDetour(ResourceHandle* handle)
    {
        if (handle == null || Volatile.Read(ref handle->RefCount) != 0)
            return decrement!.OriginalDisposeSafe(handle);

        if (Interlocked.Exchange(ref reportedZeroReferenceDecrement, 1) == 0)
        {
            try
            {
                log.Warning("Skipped a resource release at zero references for handle {Handle:X}.", (nint)handle);
            }
            catch
            {
                // Release guard independent of loigging
            }
        }

        return 1;
    }

    private ResourceHandle* GetSyncDetour(nint manager, uint* category, uint* type, uint* hash, byte* path, void* parameters, byte* file, uint line)
    {
        var requested = path == null ? null : Marshal.PtrToStringUTF8((nint)path);
        if (PassThroughDuringUnload(requested))
            return getSync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, file, line);
        using var call = EnterFileCall();
        if (!call.Admitted) return getSync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, file, line);
        using var scope = router.EnterRequest(requested, type == null ? 0 : *type, category == null ? null : *category, actors.IsCurrent);
        var route = type == null ? null : PrepareRequest(requested, *type);
        var tracked = route ?? (requested is not null && router.TryRead(requested, out var existing) ? existing : null);
        using var lifetime = tracked is null ? null : router.Lifetimes.BeginAcquisition(tracked.Revision, tracked.SharedIdentity);
        if (tracked is not null && lifetime is null) return null;
        ResourceHandle* result;
        if (route is null) result = getSync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, file, line);
        else
        {
            var bytes = Encoding.UTF8.GetBytes(route.RequestPath + '\0'); var replacementHash = Hash(route.RequestPath, parameters);
            fixed (byte* replacement = bytes) result = getSync!.OriginalDisposeSafe(manager, category, type, &replacementHash, replacement, parameters, file, line);
        }
        lifetime?.Observe((nint)result);
        if (tracked is not null) ObservePendingRead((nint)result);
        ObserveCapture(result, requested, route); ObserveAcquired(result); return result;
    }
    private ResourceHandle* GetAsyncDetour(nint manager, uint* category, uint* type, uint* hash, byte* path, void* parameters, byte locked, byte* file, uint line)
    {
        var requested = path == null ? null : Marshal.PtrToStringUTF8((nint)path);
        if (PassThroughDuringUnload(requested))
            return getAsync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, locked, file, line);
        using var call = EnterFileCall();
        if (!call.Admitted) return getAsync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, locked, file, line);
        using var scope = router.EnterRequest(requested, type == null ? 0 : *type, category == null ? null : *category, actors.IsCurrent);
        var route = type == null ? null : PrepareRequest(requested, *type);
        var tracked = route ?? (requested is not null && router.TryRead(requested, out var existing) ? existing : null);
        using var lifetime = tracked is null ? null : router.Lifetimes.BeginAcquisition(tracked.Revision, tracked.SharedIdentity);
        if (tracked is not null && lifetime is null) return null;
        ResourceHandle* result;
        if (route is null) result = getAsync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, locked, file, line);
        else
        {
            var bytes = Encoding.UTF8.GetBytes(route.RequestPath + '\0'); var replacementHash = Hash(route.RequestPath, parameters);
            fixed (byte* replacement = bytes) result = getAsync!.OriginalDisposeSafe(manager, category, type, &replacementHash, replacement, parameters, locked, file, line);
        }
        lifetime?.Observe((nint)result);
        if (tracked is not null) ObservePendingRead((nint)result);
        ObserveCapture(result, requested, route); ObserveAcquired(result); return result;
    }

    private void ObserveCapture(ResourceHandle* resource, string? requested, NativeFileRoute? route)
    {
        if (resource == null || requested is null || router.Current is not { } snapshot) return;
        var type = resource->FileType;
        var transient = type is 0x746D62 or 0x706170 or 0x61766678 or 0x61746578 or 0x706264 or Scd;
        var container = router.CurrentContainer;
        if (!transient && container == 0) return;
        if (route is null && !router.TryRead(requested, out route)) return;
        try { capture.Observe(router.CurrentActor, snapshot, requested, route, (nint)resource, container, transient, type == 0x61766678); }
        catch (Exception exception) { log.Error(exception, "Could not capture an actor resource request."); }
    }
    private void ObserveAcquired(ResourceHandle* resource)
    {
        if (resource == null || resource->FileType != 0x61766678) return;
        try { acquired((nint)resource); }
        catch (Exception exception) { log.Error(exception, "Could not recover a cached Weave VFX document."); }
    }
    private nint DestroyResourceDetour(ResourceHandle* handle)
    {
        lock (fileGate) pendingReads.Remove((nint)handle);
        using var lifetime = router.Lifetimes.BeginDestruction((nint)handle);
        capture.ForgetHandle((nint)handle);
        if (handle->FileType == Mdl) lods.Forget((nint)handle);
        if (handle->FileType == Tex)
        {
            colours.Forget((nint)handle);
            lods.TextureTrace?.Forget((nint)handle);
        }
        var result = destroyResource!.OriginalDisposeSafe(handle); lifetime?.Complete(); return result;
    }
    private void TrackLocal(NativeFileRoute route, uint type)
    {
        localFiles.TryAdd((route.Target, type), 0); localFiles.TryAdd((route.RequestPath, type), 0);
        if (type is not Mdl and not Tex and not Scd) return;
        localChecksums.TryAdd(NativeResourceHash.FileState(route.Target), type); localChecksums.TryAdd(NativeResourceHash.FileState(route.RequestPath), type);
    }
    private bool IsLocal(ResourceHandle* handle) => handle != null && localFiles.ContainsKey((ResourceRequestRouter.Normalize(NativeResourceName.Read(handle)), handle->FileType));

    private byte ReadSqPackDetour(nint reader, FileDescriptor* descriptor, int priority, byte sync)
    {
        if (descriptor == null || descriptor->ResourceHandle == null)
            return readSqPack!.OriginalDisposeSafe(reader, descriptor, priority, sync);
        NativeFileRoute route = null!; bool owned;
        try
        {
            owned = router.TryRead(NativeResourceName.Read(descriptor->ResourceHandle), out route);
        }
        catch (Exception exception) { log.Error(exception, "Could not read a Weave resource path."); owned = false; }
        if (!owned) return readSqPack!.OriginalDisposeSafe(reader, descriptor, priority, sync);
        using var call = EnterFileCall();
        if (!call.Admitted) return readSqPack!.OriginalDisposeSafe(reader, descriptor, priority, sync);
        using var scope = router.TryEnterRead(ref route, (nint)descriptor->ResourceHandle, descriptor->ResourceHandle->FileType);
        if (scope is null) return 0;
        ObservePendingRead((nint)descriptor->ResourceHandle);
        var local = route.Kind == LocalRedirectKind.SourceFile;
        if (local && descriptor->ResourceHandle->FileType == Mdl)
            return lods.Read(reader, descriptor, priority, sync, route, readFile);
        if (local && descriptor->ResourceHandle->OtherState == 1
            && FindTrial((nint)descriptor->ResourceHandle) is { } preview && preview.TryBorrow())
        {
            try
            {
                preview.ReadStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (sync == 0) Interlocked.Increment(ref preview.AsyncReads);
                else Interlocked.Increment(ref preview.SyncReads);
                return NativeFileReadScope.Execute(reader, descriptor, priority, sync, route.Target, true, readFile,
                    trace: route.SharedIdentity != null ? lods.TextureTrace : null, borrowedFile: preview.File.DangerousGetHandle());
            }
            finally
            {
                preview.ReadEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                preview.ReturnFile();
            }
        }
        var trace = local && descriptor->ResourceHandle->FileType == Tex && route.SharedIdentity != null
            && descriptor->ResourceHandle->OtherState == 1 ? lods.TextureTrace : null;
        if (local && route.ColourAsset && descriptor->ResourceHandle->FileType == Tex)
        {
            var handle = descriptor->ResourceHandle;
            var reread = handle->OtherState == 1;
            var path = colours.Select(route, (nint)handle, reread);
            if (reread && path == null
                && TexturePreviewSource.TryDescribe(NativeTextureTrial.Header((TextureResourceHandle*)handle), out var chain, true)
                && chain.Format == 0x6432)
            {
                try
                {
                    using var file = TexturePreviewSource.Open(route.Target, NativeTextureTrial.Header((TextureResourceHandle*)handle), true);
                    return NativeFileReadScope.Execute(reader, descriptor, priority, sync, route.Target, true, readFile,
                        trace: trace, borrowedFile: file.DangerousGetHandle());
                }
                catch (Exception error) { log.Warning(error, "Could not reopen the original texture for an LOD change."); return 0; }
            }
            return NativeFileReadScope.Execute(reader, descriptor, priority, sync, route.Target, true, readFile, path, trace);
        }
        return NativeFileReadScope.Execute(reader, descriptor, priority, sync, route.Target, local,
            local ? readFile : readSqPack!.OriginalDisposeSafe, trace: trace);
    }
    private nint CreateFileDetour(char* name, uint access, uint share, nint security, uint creation, uint flags, nint template)
    {
        if (name == null || name[0] != '\u3F57' || !NativePathToken.TryRead(new ReadOnlySpan<char>(name, NativePathToken.Chars), out var pointer, out var length))
            return createFile!.OriginalDisposeSafe(name, access, share, security, creation, flags, template);
        var path = NativePathToken.WindowsPath(Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)pointer, length)));
        fixed (char* wide = path) return createFile!.OriginalDisposeSafe(wide, access, share, security, creation, flags, template);
    }

    internal void ObservePendingRead(nint handle)
    {
        if (handle == 0) return;
        lock (fileGate)
        {
            if (!fileAdmissionClosed && IsPendingRead(handle)) pendingReads.Add(handle);
        }
    }

    private static bool IsPendingRead(nint address)
    {
        const byte readFinished = 2, readCached = 3, readClosed = 4, loadSucceeded = 7, lastLoadFailure = 13;
        var resource = (ResourceHandle*)address;
        var state = Volatile.Read(ref resource->ReadState);
        var load = Volatile.Read(ref resource->LoadState);
        return state != readClosed && (state is not (readFinished or readCached) || load is < loadSucceeded or > lastLoadFailure);
    }

    private FileCall EnterFileCall()
    {
        lock (fileGate)
        {
            if (fileAdmissionClosed) return default;
            activeFileCalls++;
            return new(this);
        }
    }

    private readonly ref struct FileCall(NativeResourceHooks owner)
    {
        internal bool Admitted => owner is not null;
        public void Dispose()
        {
            if (owner is not null)
                lock (owner.fileGate) owner.activeFileCalls--;
        }
    }

    internal void StopRedirecting() => Volatile.Write(ref stopRedirects, true);

    private bool PassThroughDuringUnload(string? path)
        => Volatile.Read(ref stopRedirects) && (path is null || !router.TryRead(path, out _));

    internal (int ActiveCalls, int PendingReads) FileReadStatus()
    {
        lock (fileGate) return (activeFileCalls, pendingReads.Count);
    }

    internal bool TryDrainFileReads(bool frameworkUnloading)
    {
        StopRedirecting();
        lock (fileGate)
        {
            if (activeFileCalls != 0) return false;
            if (!frameworkUnloading)
            {
                pendingReads.RemoveWhere(handle => !IsPendingRead(handle));
                if (pendingReads.Count != 0) return false;
            }
            fileAdmissionClosed = true;
        }
        readSqPack?.Disable();
        return true;
    }

    public void Dispose()
    {
        updateTextureLod?.Dispose();
        lods.Stop();
        getSync?.Dispose(); getAsync?.Dispose(); decrement?.Dispose(); increment?.Dispose(); DisposeSubtypeHooks(); readSqPack?.Dispose(); createFile?.Dispose(); destroyResource?.Dispose();
    }
}
