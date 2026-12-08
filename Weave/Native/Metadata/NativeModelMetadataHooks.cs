using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeModelMetadataHooks : IDisposable
{
    private delegate void UpdateAttributes(Human* human);
    private readonly Hook<UpdateAttributes> update;
    private readonly ResourceRequestRouter router;
    private readonly NativeActorRouting actors;

    public NativeModelMetadataHooks(IGameInteropProvider interop, ResourceRequestRouter router, NativeActorRouting actors)
    {
        this.router = router;
        this.actors = actors;
        update = interop.HookFromSignature<UpdateAttributes>(NativeMetadataSignatures.Attributes, Detour);
        try { update.Enable(); } catch { update.Dispose(); throw; }
    }
    private void Detour(Human* human)
    {
        using var scope = actors.EnterModel((nint)human);
        update.OriginalDisposeSafe(human);
        var snapshot = router.Current;
        if (snapshot is null || human->Models == null) return;
        var plan = snapshot.Metadata?.ShapeAttributes ?? ShapeAttributePlan.Empty;
        NativeModelMetadata.Apply(human, NativeModelMetadata.Capture(human), plan);
    }
    public void Dispose() => update.Dispose();
}
