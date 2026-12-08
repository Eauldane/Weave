using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeCopyHooks : IDisposable
{
    private delegate ulong CopyCall(CharacterSetupContainer* target, Character* source, uint flags);
    private delegate nint SetupCall(byte* npcType, nint opaque, byte* setupData);
    private delegate int ConstructCall(nint scheduler);
    private readonly NativeActorRouting actors;
    private readonly ActorCopySetup setup = new();
    private Hook<CopyCall>? copy;
    private Hook<SetupCall>? prepare;
    private Hook<ConstructCall>? construct;
    internal NativeCopyHooks(IGameInteropProvider interop, NativeActorRouting actors)
    {
        this.actors = actors;
        try
        {
            copy = interop.HookFromSignature<CopyCall>(NativeCopySignatures.CopyFromCharacter, Copy);
            prepare = interop.HookFromSignature<SetupCall>(NativeCopySignatures.SetupPlayerNpc, Prepare);
            construct = interop.HookFromSignature<ConstructCall>(NativeCopySignatures.ConstructCutsceneCharacter, Construct);
            copy.Enable(); prepare.Enable(); construct.Enable();
        }
        catch { Dispose(); throw; }
    }
    private ulong Copy(CharacterSetupContainer* container, Character* source, uint flags)
    {
        var target = (nint)NativeCopyMemory.Target(container);
        actors.RecordCopy(target, (nint)source);
        using var scope = actors.EnterActor(target);
        var result = copy!.OriginalDisposeSafe(container, source, flags);
        actors.RecordCopy(target, (nint)source); return result;
    }
    private nint Prepare(byte* npcType, nint opaque, byte* setupData)
        => setup.Setup(NativeCopyMemory.CopiesPlayer(npcType, setupData), () => prepare!.OriginalDisposeSafe(npcType, opaque, setupData));
    private int Construct(nint scheduler)
    {
        var source = setup.Consume(scheduler) ? actors.LocalAddress : 0;
        using var scope = source != 0 ? actors.EnterActor(source) : null;
        var index = construct!.OriginalDisposeSafe(scheduler);
        if (source != 0) actors.RecordConstructed(index, source);
        return index;
    }
    public void Dispose() { construct?.Dispose(); prepare?.Dispose(); copy?.Dispose(); construct = null; prepare = null; copy = null; }
}
