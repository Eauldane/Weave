using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace Weave.Appearance;

internal static unsafe class NativeAppearanceMemory
{
    internal static bool Eligible(Character* actor) => ((byte)actor->TargetableStatus & 0x40) != 0;
    internal static bool Fishing(Character* actor) => (byte)actor->Mode == 6 && actor->Timeline.TimelineSequencer.TimelineIds[0] is 278 or 283 or 284 or 287 or 3149 or 3155 or 3159;
    internal static bool Matches(GameObjectManager.ObjectArrays* table, AppearanceActorIdentity identity)
    {
        if (table == null || identity.Index < 0 || identity.Index >= table->IndexSorted.Length) return false;
        var current = table->IndexSorted[identity.Index].Value;
        return current != null && (nint)current == identity.Address && current->ObjectIndex == identity.Index && current->EntityId == identity.EntityId;
    }
    internal static bool Ready(Character* actor)
        => actor->DrawObject != null && (*(nint**)actor)[33] != 0 && ((delegate* unmanaged<Character*, byte>)(*(nint**)actor)[33])(actor) != 0;
}
internal sealed unsafe class NativeRebuildTarget(Character* character) : IActorRebuildTarget
{
    public bool HasModel => character->DrawObject != null;
    public ActorRebuildInputs Read() => new(character->ModelContainer.ModelCharaId, character->ModelContainer.ModelCharaId_2,
        new ReadOnlySpan<byte>(&character->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount).ToArray().ToImmutableArray(),
        character->DrawData.EquipmentModelIds[..AppearanceModelEncoding.ArmorCount].ToArray().Select(m => m.Value).ToImmutableArray(),
        character->DrawData.WeaponData[..AppearanceModelEncoding.WeaponCount].ToArray().Select(w => w.ModelId.Value).ToImmutableArray(), character->DrawData.GlassesIds[0],
        character->DrawData.Flags1, character->DrawData.Flags2, character->DrawData.FreeCompanyCrestBitfield) { Glasses2 = character->DrawData.GlassesIds[1] };
    public void Write(ActorRebuildInputs inputs)
    {
        if (inputs.Customize.Length != HumanCustomizationLayout.NativeByteCount || inputs.Armor.Length != AppearanceModelEncoding.ArmorCount || inputs.Weapons.Length != AppearanceModelEncoding.WeaponCount)
            throw new InvalidDataException("Native rebuild input is incomplete.");
        character->ModelContainer.ModelCharaId = inputs.ModelId; character->ModelContainer.ModelCharaId_2 = inputs.ModelOverride;
        inputs.Customize.AsSpan().CopyTo(new Span<byte>(&character->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount));
        for (var i = 0; i < AppearanceModelEncoding.ArmorCount; i++) character->DrawData.EquipmentModelIds[i].Value = inputs.Armor[i];
        for (var i = 0; i < AppearanceModelEncoding.WeaponCount; i++) character->DrawData.WeaponData[i].ModelId.Value = inputs.Weapons[i];
        character->DrawData.GlassesIds[0] = inputs.Glasses; character->DrawData.Flags1 = inputs.Flags1; character->DrawData.Flags2 = inputs.Flags2;
        character->DrawData.GlassesIds[1] = inputs.Glasses2;
        character->DrawData.FreeCompanyCrestBitfield = inputs.Crests;
    }
    public void Disable() => ((delegate* unmanaged<Character*, void>)(*(nint**)character)[13])(character);
    public void Enable() => ((delegate* unmanaged<Character*, void>)(*(nint**)character)[12])(character);
}
