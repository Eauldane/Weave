using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace Weave;

internal static unsafe class NativeAnimationMemory
{
    internal static int TimelineIndex(nint timeline)
    {
        if (timeline == 0) return -1;
        var table = *(nint**)timeline;
        return table == null || table[29] == 0 ? -1 : ((delegate* unmanaged<nint, int>)table[29])(timeline);
    }
    internal static nint ActionOwner(TimelineContainer* container) => container == null ? 0 : (nint)container->OwnerObject;
    internal static nint SoundOwner(VfxContainer* container) => container == null ? 0 : (nint)container->OwnerObject;
    internal static nint MountOwner(MountContainer* container) => container == null ? 0 : (nint)container->OwnerObject;
    internal static int ScheduleIndex(nint scheduler, delegate* unmanaged<nint, nint> timeline)
        => scheduler == 0 ? -1 : TimelineIndex(timeline(scheduler));
    internal static nint PapOwner(nint state, GameObjectManager.ObjectArrays* objects)
    {
        if (state == 0) return 0;
        var reference = *(byte**)(state + 0x50);
        if (reference == null || reference[0x10] != 0) return 0;
        var packed = *(ulong*)(reference + 8);
        if ((packed & 1) == 0) return (packed & 4) == 0 ? 0 : (nint)NativeActorMemory.AtIndex(objects, unchecked((int)(packed >> 3)));
        var owner = (nint)(packed & ~7UL);
        if (owner == 0) return 0;
        var table = *(nint**)owner;
        return table == null || table[17] == 0 ? 0 : ((delegate* unmanaged<nint, nint>)table[17])(owner);
    }
}
