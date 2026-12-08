using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace Weave;

internal static unsafe class NativeRedrawMemory
{
    internal static bool Supported(GameObject* actor)
        => *(nint**)actor != null
            && (*(nint**)actor)[12] != 0 && (*(nint**)actor)[13] != 0 && (*(nint**)actor)[33] != 0;
    internal static bool Eligible(GameObject* actor) => ((byte)actor->TargetableStatus & 0x40) != 0;
    internal static bool Hidden(GameObject* actor) => ((ulong)actor->RenderFlags & 2) != 0;
    internal static void SetHidden(GameObject* actor, bool hidden)
        => actor->RenderFlags = (VisibilityFlags)(hidden ? (ulong)actor->RenderFlags | 2UL : (ulong)actor->RenderFlags & ~2UL);
    internal static bool Ready(GameObject* actor)
        => actor->DrawObject != null && ((delegate* unmanaged<GameObject*, byte>)(*(nint**)actor)[33])(actor) != 0;
    internal static bool Fishing(Character* actor)
        => (byte)actor->Mode == 6 && actor->Timeline.TimelineSequencer.TimelineIds[0] is 278 or 283 or 284 or 287 or 3149 or 3155 or 3159;
    internal static void Disable(GameObject* actor) => ((delegate* unmanaged<GameObject*, void>)(*(nint**)actor)[13])(actor);
    internal static void Enable(GameObject* actor) => ((delegate* unmanaged<GameObject*, void>)(*(nint**)actor)[12])(actor);
}
