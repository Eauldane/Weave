using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace Weave;

internal readonly unsafe struct NativeClipQueries(
    delegate* unmanaged<nint, byte> canUseSource,
    delegate* unmanaged<nint, int, int> sourceIndex,
    delegate* unmanaged<nint, nint> target)
{
    internal nint Owner(nint clip, GameObjectManager.ObjectArrays* objects)
    {
        if (clip == 0) return 0;
        var indirection = *(nint*)(clip + 0x28);
        if (indirection != 0 && canUseSource(indirection) != 0)
        {
            var index = sourceIndex(indirection, 0);
            if (objects != null && index >= 0 && index < objects->IndexSorted.Length) return (nint)NativeActorMemory.AtIndex(objects, index);
        }
        return target(clip);
    }
}
