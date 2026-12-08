using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeActorRuleMemory
{
    internal static ActorRuleContext Read(Character* character, bool gpose, Character* owner = null, bool human = true)
    {
        var native = (GameObject*)character; var customize = (byte*)&character->DrawData.CustomizeData;
        return new ActorRuleContext(native->NameString, character->HomeWorld, character->CharacterData.ClassJob,
            native->ObjectIndex == 0 && native->ObjectKind == ObjectKind.Pc, native->ObjectKind == ObjectKind.Pc,
            native->ObjectKind is ObjectKind.Mount or ObjectKind.Companion or ObjectKind.Ornament || native->OwnerId is not (0 or 0xE0000000 or uint.MaxValue),
            gpose && native->ObjectIndex is >= 201 and < 243, native->ObjectIndex is >= 440 and < 448,
            human ? customize[HumanCustomizationLayout.NativeByte(HumanCustomizationLayout.GenderField)] : (byte)0,
            human ? customize[HumanCustomizationLayout.NativeByte(HumanCustomizationLayout.RaceField)] : (byte)0)
        {
            Clan = human ? customize[HumanCustomizationLayout.NativeByte(HumanCustomizationLayout.ClanField)] : (byte)0,
            BodyType = human ? customize[HumanCustomizationLayout.NativeByte(HumanCustomizationLayout.BodyTypeField)] : (byte)0,
            Face = human ? customize[5] : (byte)0,
            Kind = (byte)native->ObjectKind,
            DataId = native->ObjectKind switch
            {
                ObjectKind.BattleNpc => native->BaseId == 952 ? 780u : character->NameId,
                ObjectKind.Mount when owner != null => owner->Mount.MountId,
                ObjectKind.Ornament when owner != null => owner->OrnamentData.OrnamentId,
                _ => native->BaseId,
            },
            Index = native->ObjectIndex, Retainer = native->ObjectKind == ObjectKind.Retainer ? RetainerKind.Bell : RetainerKind.Any,
            OwnerName = owner == null ? null : ((GameObject*)owner)->NameString,
            OwnerWorld = owner == null ? (ushort)0 : owner->HomeWorld,
        };
    }
}
