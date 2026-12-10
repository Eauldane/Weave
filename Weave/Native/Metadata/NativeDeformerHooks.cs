using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeDeformerHooks : IDisposable
{
    private const string Path = "chara/xls/boneDeformer/human.pbd";
    private const uint Pbd = 0x706264;
    private const byte LoadSucceeded = 7;
    private delegate nint Create(CharacterBase* model, uint slot);
    private delegate void Setup(CharacterBase* model, uint slot);
    private readonly NativeActorRouting actors;
    private readonly ResourceRequestRouter router;
    private readonly NativeShaderResources shaders;
    private readonly nint* manager, utility;
    private readonly NativeResourceLoad load;
    private readonly NativeResourceRelease release;
    private Hook<Create>? create;
    private Hook<Setup>? setup;

    internal NativeDeformerHooks(IGameInteropProvider interop, ISigScanner scanner, nint humanTable, NativeActorRouting actors, ResourceRequestRouter router, NativeShaderResources shaders)
    {
        this.actors = actors; this.router = router; this.shaders = shaders;
        manager = (nint*)scanner.GetStaticAddressFromSig(NativeSharedResourceSignatures.ResourceManager);
        utility = (nint*)scanner.GetStaticAddressFromSig(NativeSharedResourceSignatures.CharacterUtility);
        load = Marshal.GetDelegateForFunctionPointer<NativeResourceLoad>(scanner.ScanText(NativeResourceSignatures.GetSync));
        release = Marshal.GetDelegateForFunctionPointer<NativeResourceRelease>(scanner.ScanText(NativeSharedResourceSignatures.Release));
        try
        {
            create = interop.HookFromAddress<Create>(((nint*)humanTable)[101], CreateDeformer);
            setup = interop.HookFromAddress<Setup>(((nint*)humanTable)[58], SetupSlot);
            create.Enable(); setup.Enable();
        }
        catch { Dispose(); throw; }
    }
    private NativeResourceSwap? Replace()
    {
        var current = (CharacterUtility*)*utility;
        if (current == null || router.Resolve(Path, Pbd) is null) return null;
        return NativeResourceSwap.Enter((nint*)&current->HumanBoneDeformerResourceHandle, LoadDeformer, handle => release(handle, 0, 0));
    }

    private nint LoadDeformer()
    {
        var handle = NativeResourceCall.Load(load, *manager, (uint)ResourceCategory.Chara, Pbd, Path);
        if (handle == 0 || ((ResourceHandle*)handle)->LoadState == LoadSucceeded) return handle;
        release(handle, 0, 0);
        return 0;
    }
    internal IDisposable? PinSkeletonResources(ActorResourceActor actor, NativeFileSnapshot snapshot)
    {
        using var owner = actors.Enter(new(snapshot, actor));
        SkeletonResources? pinned = null;
        try
        {
            foreach (var (path, route) in snapshot.Files)
            {
                if (!path.StartsWith("chara/", StringComparison.Ordinal) || route.ContextOnly) continue;
                var type = System.IO.Path.GetExtension(path) switch
                {
                    ".sklb" => 0x736B6C62u,
                    ".phyb" => 0x70687962u,
                    ".pbd" => Pbd,
                    _ => 0u,
                };
                if (type == 0) continue;
                pinned ??= new(release);
                var handle = NativeResourceCall.Load(load, *manager, (uint)ResourceCategory.Chara, type, route.RequestPath);
                if (handle != 0) pinned.Handles.Add(handle);
                if (handle == 0 || ((ResourceHandle*)handle)->LoadState != LoadSucceeded)
                    throw new InvalidDataException($"Could not load {path} before rebuilding the actor.");
            }
            return pinned;
        }
        catch { pinned?.Dispose(); throw; }
    }
    private sealed class SkeletonResources(NativeResourceRelease release) : IDisposable
    {
        internal readonly List<nint> Handles = [];
        public void Dispose()
        {
            for (var index = Handles.Count - 1; index >= 0; index--) release(Handles[index], 0, 0);
            Handles.Clear();
        }
    }
    private nint CreateDeformer(CharacterBase* model, uint slot)
    {
        using var owner = actors.EnterModel((nint)model); using var resource = Replace();
        return create!.OriginalDisposeSafe(model, slot);
    }
    private void SetupSlot(CharacterBase* model, uint slot)
    {
        using var owner = actors.EnterModel((nint)model); using var resource = Replace();
        using var shader = shaders.ForSlot(model, slot);
        setup!.OriginalDisposeSafe(model, slot);
    }
    public void Dispose() { setup?.Dispose(); create?.Dispose(); }
}
