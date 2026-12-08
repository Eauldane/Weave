using FFXIVClientStructs.FFXIV.Client.Game.Object;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeActorMemory
{
    internal static GameObject* AtIndex(GameObjectManager.ObjectArrays* table, int index)
    {
        if (table == null || index < 0 || index >= table->IndexSorted.Length) return null;
        var actor = table->IndexSorted[index].Value;
        return actor != null && actor->ObjectIndex == index ? actor : null;
    }
    internal static bool Matches(GameObjectManager.ObjectArrays* table, ActorResourceIdentity identity)
    {
        if (table == null || identity.Index < 0 || identity.Index >= table->IndexSorted.Length) return false;
        var actor = table->IndexSorted[identity.Index].Value;
        return actor != null && (nint)actor == identity.Address && actor->ObjectIndex == identity.Index && actor->EntityId == identity.EntityId;
    }
    internal static void BindTree(ActorResourceRegistry registry, ActorResourceActor actor, SceneObject* root)
    {
        if (root == null) return;
        var seen = new HashSet<nint>(); var pending = new Stack<nint>(); pending.Push((nint)root);
        while (pending.TryPop(out var pointer))
        {
            if (!seen.Add(pointer)) continue;
            var current = (SceneObject*)pointer;
            if (current != root)
            {
                if (current->NextSiblingObject != null) pending.Push((nint)current->NextSiblingObject);
                if (current->PreviousSiblingObject != null) pending.Push((nint)current->PreviousSiblingObject);
                if (registry.FindModel(pointer) is { } existing && existing != actor) continue;
            }
            registry.BindModel(pointer, actor);
            if (current->ChildObject != null) pending.Push((nint)current->ChildObject);
        }
    }
}
