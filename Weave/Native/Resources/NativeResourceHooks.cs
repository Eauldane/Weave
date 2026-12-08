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
    private delegate nint DestroyResource(ResourceHandle* handle);
    private delegate nint CreateFile(char* name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    private readonly ResourceRequestRouter router;
    private readonly IPluginLog log;
    private readonly NativeActorRouting actors;
    private readonly Action<nint> acquired;
    private readonly ActorResourceCapture capture;
    private Hook<GetSync>? getSync;
    private Hook<GetAsync>? getAsync;
    private Hook<Increment>? increment;
    private Hook<DestroyResource>? destroyResource;
    private Hook<NativeFileReader>? readSqPack;
    private Hook<CreateFile>? createFile;
    private readonly NativeFileReader readFile;
    private readonly ConcurrentDictionary<(string Path, uint Type), byte> localFiles = [];
    private readonly ConcurrentDictionary<ulong, uint> localChecksums = [];

    public NativeResourceHooks(IGameInteropProvider interop, ISigScanner scanner, ResourceRequestRouter router, IPluginLog log, NativeActorRouting actors, Action<nint> acquired, ActorResourceCapture capture)
    {
        this.router = router; this.log = log; this.actors = actors; this.acquired = acquired; this.capture = capture;
        try
        {
            readFile = Marshal.GetDelegateForFunctionPointer<NativeFileReader>(scanner.ScanText(NativeResourceSignatures.ReadFile));
            getSync = interop.HookFromSignature<GetSync>(NativeResourceSignatures.GetSync, GetSyncDetour);
            getAsync = interop.HookFromSignature<GetAsync>(NativeResourceSignatures.GetAsync, GetAsyncDetour);
            increment = interop.HookFromSignature<Increment>(NativeResourceSignatures.IncRef, IncrementDetour);
            destroyResource = interop.HookFromSignature<DestroyResource>(NativeResourceSignatures.DestroyResource, DestroyResourceDetour);
            readSqPack = interop.HookFromSignature<NativeFileReader>(NativeResourceSignatures.ReadSqPack, ReadSqPackDetour);
            createFile = interop.HookFromImport<CreateFile>(null, "KERNEL32.dll", "CreateFileW", 0, CreateFileDetour);
            CreateSubtypeHooks(interop, scanner);
            foreach (var snapshot in router.CachedSnapshots)
                foreach (var file in snapshot.Files)
                {
                    var type = Path.GetExtension(file.Key) switch { ".mdl" => Mdl, ".tex" => Tex, ".scd" => Scd, _ => 0U };
                    if (type != 0 && file.Value.Kind == LocalRedirectKind.SourceFile) TrackLocal(file.Value, type);
                }
            destroyResource.Enable(); createFile.Enable(); readSqPack.Enable(); EnableSubtypeHooks(); increment.Enable(); getSync.Enable(); getAsync.Enable();
        }
        catch { Dispose(); throw; }
    }

    private NativeFileRoute? PrepareRequest(byte* path, uint type)
    {
        if (path == null) return null;
        try
        {
            var requested = Marshal.PtrToStringUTF8((nint)path);
            if (requested is null) return null;
            if (router.TryRead(requested, out var existing))
            {
                if (existing.Kind == LocalRedirectKind.SourceFile) TrackLocal(existing, type);
                return null;
            }
            var resolved = router.Resolve(requested, type);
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
        using var scope = router.SuppressResolution();
        return increment!.OriginalDisposeSafe(handle);
    }
    private ResourceHandle* GetSyncDetour(nint manager, uint* category, uint* type, uint* hash, byte* path, void* parameters, byte* file, uint line)
    {
        var requested = path == null ? null : Marshal.PtrToStringUTF8((nint)path);
        using var scope = router.EnterRequest(requested, type == null ? 0 : *type, category == null ? null : *category, actors.IsCurrent);
        var route = type == null ? null : PrepareRequest(path, *type);
        var revision = route?.Revision ?? (requested is not null && router.TryRead(requested, out var existing) ? existing.Revision : 0);
        using var lifetime = revision == 0 ? null : router.Lifetimes.BeginAcquisition(revision);
        if (revision != 0 && lifetime is null) return null;
        ResourceHandle* result;
        if (route is null) result = getSync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, file, line);
        else
        {
            var bytes = Encoding.UTF8.GetBytes(route.RequestPath + '\0'); var replacementHash = Hash(route.RequestPath, parameters);
            fixed (byte* replacement = bytes) result = getSync!.OriginalDisposeSafe(manager, category, type, &replacementHash, replacement, parameters, file, line);
        }
        lifetime?.Observe((nint)result); ObserveCapture(result, requested, route); ObserveAcquired(result); return result;
    }
    private ResourceHandle* GetAsyncDetour(nint manager, uint* category, uint* type, uint* hash, byte* path, void* parameters, byte locked, byte* file, uint line)
    {
        var requested = path == null ? null : Marshal.PtrToStringUTF8((nint)path);
        using var scope = router.EnterRequest(requested, type == null ? 0 : *type, category == null ? null : *category, actors.IsCurrent);
        var route = type == null ? null : PrepareRequest(path, *type);
        var revision = route?.Revision ?? (requested is not null && router.TryRead(requested, out var existing) ? existing.Revision : 0);
        using var lifetime = revision == 0 ? null : router.Lifetimes.BeginAcquisition(revision);
        if (revision != 0 && lifetime is null) return null;
        ResourceHandle* result;
        if (route is null) result = getAsync!.OriginalDisposeSafe(manager, category, type, hash, path, parameters, locked, file, line);
        else
        {
            var bytes = Encoding.UTF8.GetBytes(route.RequestPath + '\0'); var replacementHash = Hash(route.RequestPath, parameters);
            fixed (byte* replacement = bytes) result = getAsync!.OriginalDisposeSafe(manager, category, type, &replacementHash, replacement, parameters, locked, file, line);
        }
        lifetime?.Observe((nint)result); ObserveCapture(result, requested, route); ObserveAcquired(result); return result;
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
        using var lifetime = router.Lifetimes.BeginDestruction((nint)handle);
        capture.ForgetHandle((nint)handle);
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
        if (descriptor == null || descriptor->ResourceHandle == null) return readSqPack!.OriginalDisposeSafe(reader, descriptor, priority, sync);
        NativeFileRoute route = null!; bool owned;
        try
        {
            owned = router.TryRead(NativeResourceName.Read(descriptor->ResourceHandle), out route);
        }
        catch (Exception exception) { log.Error(exception, "Could not read a Weave resource path."); owned = false; }
        if (!owned) return readSqPack!.OriginalDisposeSafe(reader, descriptor, priority, sync);
        if (!router.Lifetimes.CanRead(route.Revision)) return 0;
        using var scope = router.EnterRead(route.RequestPath, (nint)descriptor->ResourceHandle, descriptor->ResourceHandle->FileType);
        var local = route.Kind == LocalRedirectKind.SourceFile;
        return NativeFileReadScope.Execute(reader, descriptor, priority, sync, route.Target, local, local ? readFile : readSqPack!.OriginalDisposeSafe);
    }
    private nint CreateFileDetour(char* name, uint access, uint share, nint security, uint creation, uint flags, nint template)
    {
        if (name == null || name[0] != '\u3F57' || !NativePathToken.TryRead(new ReadOnlySpan<char>(name, NativePathToken.Chars), out var pointer, out var length))
            return createFile!.OriginalDisposeSafe(name, access, share, security, creation, flags, template);
        var path = NativePathToken.WindowsPath(Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)pointer, length)));
        fixed (char* wide = path) return createFile!.OriginalDisposeSafe(wide, access, share, security, creation, flags, template);
    }
    public void Dispose()
    {
        getSync?.Dispose(); getAsync?.Dispose(); increment?.Dispose(); DisposeSubtypeHooks(); readSqPack?.Dispose(); createFile?.Dispose(); destroyResource?.Dispose();
    }
}
