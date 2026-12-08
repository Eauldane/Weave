using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeOwnedActorMemory
{
    private static bool IsCharacter(GameObject* actor)
        => actor != null && *(nint**)actor != null && (*(nint**)actor)[62] != 0 && ((delegate* unmanaged<GameObject*, byte>)(*(nint**)actor)[62])(actor) != 0;
    internal static bool Identity(GameObject* actor, GameObjectManager.ObjectArrays* objects, out ActorResourceIdentity identity)
    {
        identity = default;
        if (actor == null || NativeActorMemory.AtIndex(objects, actor->ObjectIndex) != actor || !IsCharacter(actor) || (*(nint**)actor)[1] == 0) return false;
        var id = ((delegate* unmanaged<GameObject*, ulong>)(*(nint**)actor)[1])(actor);
        identity = new(actor->ObjectIndex, id, (nint)actor, actor->EntityId); return true;
    }
    internal static GameObject* Owner(GameObject* actor, GameObjectManager.ObjectArrays* objects, bool allowHostile = false)
    {
        if (actor == null || objects == null || actor->ObjectIndex >= objects->IndexSorted.Length) return null;
        var indexed = objects->IndexSorted[actor->ObjectIndex].Value;
        if (indexed != null && indexed != actor) return null;
        if (actor->ObjectKind is not (ObjectKind.Mount or ObjectKind.Companion or ObjectKind.Ornament or ObjectKind.BattleNpc)
            || !IsCharacter(actor) || !allowHostile && ((Character*)actor)->CharacterData.IsHostile) return null;
        if (actor->ObjectKind is ObjectKind.Mount or ObjectKind.Companion or ObjectKind.Ornament)
        {
            var parent = NativeActorMemory.AtIndex(objects, actor->ObjectIndex - 1);
            return IsCharacter(parent) ? parent : null;
        }
        if (actor->OwnerId is 0 or 0xE0000000 or uint.MaxValue) return null;
        for (var index = 0; index < objects->IndexSorted.Length; index++)
        {
            var parent = NativeActorMemory.AtIndex(objects, index);
            if (parent != actor && parent != null && parent->EntityId == actor->OwnerId && IsCharacter(parent)) return parent;
        }
        return null;
    }
}
