using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace Weave;

internal static unsafe class NativeCopyMemory
{
    internal static Character* Target(CharacterSetupContainer* container) => container == null ? null : container->OwnerObject;
    internal static bool CopiesPlayer(byte* npcType, byte* setupData) => npcType != null && setupData != null && *npcType == 8 && setupData[0xB] != 0;
    internal static GameObject* Constructed(GameObjectManager.ObjectArrays* objects, int index)
        => index is >= 0 and < 240 ? NativeActorMemory.AtIndex(objects, index + 200) : null;
}
