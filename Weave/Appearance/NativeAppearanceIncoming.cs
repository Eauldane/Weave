using Weave.Appearance.Core;
using CommonSync.Contracts;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Weave.Appearance;

internal unsafe delegate ulong NativeIncomingEquipment(nint model, uint slot, ulong* data);
internal unsafe delegate byte NativeIncomingCustomize(nint model, byte* data, byte skipEquipment);
internal delegate void NativeIncomingHeadgear(nint drawData, uint id, byte hide);
internal delegate void NativeIncomingToggle(nint drawData, byte value);
internal delegate byte NativeIncomingVisor(nint human, ushort modelId, byte value);
internal delegate void NativeIncomingCrest(nint model, uint slot, byte visible);
internal unsafe delegate void NativeIncomingCrestPacket(nint drawData, byte* data);

internal static unsafe class NativeAppearanceIncoming
{
    internal static bool IsGameCustomization(AppearanceIncomingPlan plan, ReadOnlySpan<byte> game, ReadOnlySpan<byte> incoming)
    {
        if (game.SequenceEqual(incoming)) return true;
        Span<byte> selected = stackalloc byte[HumanCustomizationLayout.NativeByteCount];
        game.CopyTo(selected);
        plan.Customize(selected);
        return selected.SequenceEqual(incoming);
    }

    internal static bool IsGameArmor(uint slot, ulong incoming, ulong game, ulong selected, ulong offhand)
    {
        const ulong itemAndStains = EquipmentPlan.ArmorItemMask | EquipmentPlan.ArmorStainMask;
        var value = incoming & itemAndStains;
        if (value == (game & itemAndStains) || value == (selected & itemAndStains)) return true;
        if (slot == 0 && (value == 0 || (value & EquipmentPlan.ArmorItemMask) == (1UL | (255UL << EquipmentPlan.ArmorVariantShift)))) return true;
        return slot == 2 && (byte)(offhand >> EquipmentPlan.WeaponVariantShift) == 0
            && (ushort)(offhand >> 16) != 0 && (ushort)offhand == (ushort)value;
    }
    internal static void CrestModel(AppearanceIncomingPlan plan, nint model, uint slot, byte visible, bool weapon, NativeIncomingCrest original)
    {
        if (weapon ? slot == 0 : slot < 5) visible = plan.CrestValue(weapon ? 1 : slot + 2, visible);
        original(model, slot, visible);
    }
    internal static bool Crests(AppearanceIncomingPlan plan, DrawDataContainer* drawData, byte flags, NativeIncomingToggle original)
    {
        original((nint)drawData, flags); return RetainCrests(plan, drawData, original);
    }
    internal static bool CrestPacket(AppearanceIncomingPlan plan, DrawDataContainer* drawData, byte* data, NativeIncomingCrestPacket original, NativeIncomingToggle setter)
    {
        original((nint)drawData, data); return RetainCrests(plan, drawData, setter);
    }
    private static bool RetainCrests(AppearanceIncomingPlan plan, DrawDataContainer* drawData, NativeIncomingToggle setter)
    {
        if (drawData == null || !plan.HasCrests) return false;
        var baseline = drawData->FreeCompanyCrestBitfield; var desired = plan.CrestFlags(baseline);
        if (desired == baseline) return false;
        try { setter((nint)drawData, desired); return true; }
        finally { drawData->FreeCompanyCrestBitfield = (byte)((drawData->FreeCompanyCrestBitfield & ~plan.CrestMask) | (baseline & plan.CrestMask)); }
    }
    internal static bool Headgear(AppearanceIncomingPlan plan, DrawDataContainer* drawData, uint id, byte hide, NativeIncomingHeadgear original)
    {
        original((nint)drawData, id, hide);
        if (drawData == null || id != 0 || !plan.HasVisibility(2)) return false;
        var desired = plan.VisibilityValue(2, hide, true); if (desired == hide) return false;
        var gameFlag = drawData->Flags1 & 1; var head = drawData->EquipmentModelIds[0];
        try
        {
            if (head.Id == 0) { drawData->EquipmentModelIds[0].Id = 1; drawData->EquipmentModelIds[0].Variant = byte.MaxValue; }
            original((nint)drawData, id, desired); return true;
        }
        finally { drawData->Flags1 = (byte)((drawData->Flags1 & ~1) | gameFlag); drawData->EquipmentModelIds[0] = head; }
    }
    internal static bool Toggle(AppearanceIncomingPlan plan, DrawDataContainer* drawData, byte bit, byte value, NativeIncomingToggle original)
    {
        original((nint)drawData, value);
        if (drawData == null || !plan.HasVisibility(bit)) return false;
        var desired = plan.VisibilityValue(bit, value, bit != 4); if (desired == value) return false;
        var flagMask = bit switch { 8 => 1, 4 => 16, 16 => 32, _ => 0 };
        if (flagMask == 0) return false;
        var gameFlag = drawData->Flags2 & flagMask;
        try { original((nint)drawData, desired); return true; }
        finally { drawData->Flags2 = (byte)((drawData->Flags2 & ~flagMask) | gameFlag); }
    }
    internal static byte Visor(AppearanceIncomingPlan plan, Human* human, ushort modelId, byte value, NativeIncomingVisor original)
    {
        if (human != null && plan.HasVisibility(4)) { value = plan.VisibilityValue(4, value); human->VisorToggled = value != 0; }
        return original((nint)human, modelId, value);
    }
    internal static bool Weapon(AppearanceIncomingPlan plan, DrawDataContainer* drawData, DrawDataContainer.WeaponSlot slot, WeaponModelId weapon, byte redraw, byte second, byte skipGameObject, byte fourth, bool alternate,
        bool inGPose, ulong drawnMainhand, DrawDataContainer.Delegates.LoadWeapon original)
    {
        original(drawData, slot, weapon, redraw, second, skipGameObject, fourth, alternate);
        if (drawData == null || !plan.HasWeapon((uint)slot)) return false;
        var context = new AppearanceWeaponContext(drawData->WeaponData[0].ModelId.Value, drawData->WeaponData[1].ModelId.Value, drawnMainhand, inGPose);
        var desired = plan.Weapon((uint)slot, weapon.Value, context);
        if (desired == weapon.Value) return false;
        original(drawData, slot, new WeaponModelId { Value = desired }, 1, second, 1, fourth, alternate); return true;
    }
    internal static ulong Equipment(AppearanceIncomingPlan plan, nint model, uint slot, ulong* data, bool bonus, NativeIncomingEquipment original, bool hatHidden = false, ulong gameHead = 0)
    {
        if (data == null || !plan.HasEquipment(slot, bonus)) return original(model, slot, data);
        var value = plan.Equipment(slot, bonus, *data, hatHidden, gameHead); return original(model, slot, &value);
    }
    internal static byte Customize(AppearanceIncomingPlan plan, nint model, byte* data, byte skipEquipment, NativeIncomingCustomize original)
    {
        if (data == null || !plan.HasCustomization) return original(model, data, skipEquipment);
        var length = skipEquipment == 0 ? sizeof(Human.DrawData) : HumanCustomizationLayout.NativeByteCount;
        var copy = stackalloc byte[sizeof(Human.DrawData)]; new Span<byte>(copy, sizeof(Human.DrawData)).Clear();
        new ReadOnlySpan<byte>(data, length).CopyTo(new Span<byte>(copy, length)); plan.Customize(new Span<byte>(copy, HumanCustomizationLayout.NativeByteCount));
        return original(model, copy, skipEquipment);
    }
}
