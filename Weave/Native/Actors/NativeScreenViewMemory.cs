using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace Weave;

internal static unsafe class NativeScreenViewMemory
{
    internal static bool Matches(CharaView* view, Character* actor)
        => view != null && actor != null && view->State == 6 && view->ClientObjectIndex < 8
            && view->ClientObjectId == view->ClientObjectIndex + 40 && actor->ObjectIndex == view->ClientObjectId + 400;

    internal static void Refresh(CharaView* view, Character* actor, Action rebuild)
    {
        if (!Matches(view, actor)) throw new InvalidOperationException("Screen view is not ready for this actor.");
        try { rebuild(); }
        finally { view->State = 3; }
    }
}
