using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeVfxHooks : IDisposable
{
    private delegate nint CharacterVfx(byte* path, NativeVfxOwner* parameters, byte first, byte second, float speed, int variant);
    private delegate nint AreaVfx(uint id, float* position, nint caster, float first, float second, byte flags);
    private delegate nint ListenerSound(nint sound, nint unused, float time);
    private readonly NativeActorRouting actors;
    private readonly ResourceRequestRouter router;
    private readonly ResourceDocumentContexts documents;
    private readonly IFramework framework;
    private readonly delegate* unmanaged<nint> singleton;
    private readonly object gate = new();
    private int activeCalls;
    private bool disposed, polling;
    private Hook<CharacterVfx>? character;
    private Hook<AreaVfx>? area;
    private Hook<ListenerSound>? sound;
    private Hook<NativeCreateVfxDocument>? document;
    private Hook<NativeInitializeVfxDocument>? initialize;
    private Hook<NativeCleanupVfxDocument>? cleanup;

    private readonly ref struct Call
    {
        private readonly NativeVfxHooks owner;
        internal Call(NativeVfxHooks owner) { this.owner = owner; lock (owner.gate) owner.activeCalls++; }
        public void Dispose() { lock (owner.gate) owner.activeCalls--; }
    }

    internal NativeVfxHooks(IGameInteropProvider interop, ISigScanner scanner, NativeActorRouting actors, ResourceRequestRouter router, IFramework framework)
    {
        this.actors = actors; this.router = router; this.framework = framework; documents = new(router);
        try
        {
            singleton = (delegate* unmanaged<nint>)scanner.ScanText(NativeAnimationSignatures.ApricotSingleton);
            character = interop.HookFromSignature<CharacterVfx>(NativeAnimationSignatures.CharacterVfx, Character);
            area = interop.HookFromSignature<AreaVfx>(NativeAnimationSignatures.AreaVfx, Area);
            sound = interop.HookFromSignature<ListenerSound>(NativeAnimationSignatures.ListenerSound, Sound);
            document = interop.HookFromSignature<NativeCreateVfxDocument>(NativeAnimationSignatures.CreateVfxDocument, (singleton, owner, path, data, length, resource, outputSize)
                => Create(singleton, owner, path, data, length, resource, outputSize));
            initialize = interop.HookFromSignature<NativeInitializeVfxDocument>(NativeAnimationSignatures.InitializeVfxDocument, Initialize);
            cleanup = interop.HookFromSignature<NativeCleanupVfxDocument>(NativeAnimationSignatures.CleanupVfxDocument, Cleanup);
            cleanup.Enable(); initialize.Enable(); document.Enable(); sound.Enable(); area.Enable(); character.Enable();
        }
        catch { Dispose(); throw; }
    }
    private nint Character(byte* path, NativeVfxOwner* parameters, byte first, byte second, float speed, int variant)
    {
        using var call = new Call(this);
        using var scope = actors.EnterActor(actors.VfxOwner(parameters));
        return character!.OriginalDisposeSafe(path, parameters, first, second, speed, variant);
    }
    private nint Area(uint id, float* position, nint caster, float first, float second, byte flags)
    {
        using var call = new Call(this);
        using var scope = actors.EnterActor(caster);
        return area!.OriginalDisposeSafe(id, position, caster, first, second, flags);
    }
    private nint Sound(nint address, nint unused, float time)
    {
        using var call = new Call(this);
        var listener = NativeVfxMemory.SoundListener(address);
        using var scope = listener == 0 ? null : actors.EnterListener(listener);
        using var documentScope = scope is null ? documents.Enter(NativeVfxMemory.SoundDocument(address)) : null;
        return sound!.OriginalDisposeSafe(address, unused, time);
    }
    private nint Create(nint singleton, nint owner, byte* path, byte* data, uint length, nint resource, uint* outputSize)
    {
        using var call = new Call(this);
        return NativeVfxDocument.Create(router, singleton, owner, path, data, length, resource, outputSize, document!.OriginalDisposeSafe);
    }
    private byte Initialize(nint target, nint parser, nint owner, byte* data, uint length, nint resource)
    {
        using var call = new Call(this);
        return NativeVfxDocument.Initialize(router, documents, target, parser, owner, data, length, resource, initialize!.OriginalDisposeSafe);
    }
    private void Cleanup(nint target)
    {
        using var call = new Call(this);
        NativeVfxDocument.Cleanup(documents, target, cleanup!.OriginalDisposeSafe);
    }
    internal void ObserveResource(nint resource)
    {
        using var call = new Call(this);
        if (disposed) return;
        NativeVfxResourceRecovery.Recover(router, documents, (ResourceHandle*)resource, singleton());
    }
    internal bool TryStop()
    {
        lock (gate)
        {
            if (disposed) return true;
            if (activeCalls != 0) return false;
            if (polling) { framework.Update -= PollStop; polling = false; }
            character?.Dispose(); area?.Dispose(); sound?.Dispose(); document?.Dispose(); initialize?.Dispose(); cleanup?.Dispose();
            documents.StopObserving(); disposed = true; return true;
        }
    }
    private void PollStop(IFramework update) => TryStop();
    public void Dispose()
    {
        if (TryStop()) return;
        lock (gate)
        {
            if (polling || disposed) return;
            polling = true; framework.Update += PollStop;
        }
    }
}
