using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Weave;

internal delegate void NativeMountAnimation(nint model, uint first, byte second, uint third);
internal delegate void NativeParasolAnimation(nint model, int value);
internal delegate void NativeDismountAnimation(nint container, nint data);
internal delegate void NativeScheduleClipUpdate(nint scheduler);

internal static unsafe class NativeTransientAnimation
{
    internal static void Mount(nint model, uint first, byte second, uint third, NativeMountAnimation original, Func<nint, IDisposable?> enterModel)
    {
        using var scope = enterModel(model); original(model, first, second, third);
    }
    internal static void Parasol(nint model, int value, NativeParasolAnimation original, Func<nint, IDisposable?> enterModel)
    {
        using var scope = enterModel(model); original(model, value);
    }
    internal static void Dismount(nint container, nint data, NativeDismountAnimation original, Func<nint, IDisposable?> enterActor)
    {
        var owner = NativeAnimationMemory.MountOwner((MountContainer*)container);
        using var scope = owner == 0 ? null : enterActor(owner); original(container, data);
    }
    internal static void Schedule(nint scheduler, nint owner, NativeScheduleClipUpdate original, Func<nint, IDisposable?> enterActor)
    {
        using var scope = owner == 0 ? null : enterActor(owner); original(scheduler);
    }
}
