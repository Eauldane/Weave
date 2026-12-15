using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public readonly record struct ItemModel(ushort Primary, ushort Secondary, byte Variant);
public interface IItemModelSource
{
    bool TryGetItem(uint rowId, byte slot, out ItemModel model);
    bool TryGetGlasses(ushort rowId, out ItemModel model);
}
public sealed record EquipmentSnapshot(ImmutableArray<ulong> Slots, ImmutableArray<ulong> Bonus, ushort Crests,
    ulong BaseMainhand, ulong BaseOffhand, bool InGPose);
public readonly record struct EquipmentChange(byte Slot, bool Bonus, ulong Before, ulong Value, ulong Mask)
{
    public ulong Merge(ulong current) => (current & ~Mask) | (Value & Mask);
}
public readonly record struct CrestChange(byte Slot, bool Before, bool Value);
public sealed record EquipmentPlan(ImmutableArray<EquipmentChange> Changes, ImmutableArray<CrestChange> Crests)
{
    public const ulong ArmorItemMask = 0xFFFFFF;
    public const ulong ArmorStainMask = 0xFFFF000000;
    public const ulong WeaponItemMask = 0xFFFFFFFFFFFF;
    public const ulong WeaponStainMask = 0xFFFF000000000000;
    public const int ArmorVariantShift = 16;
    public const int WeaponVariantShift = 32;
    public const int ArmorStainShift = 24;
    public const int WeaponStainShift = 48;
    public static ImmutableArray<EquipmentChange> ClothingRepairs(EquipmentBody selection, EquipmentSnapshot desired, EquipmentSnapshot drawn, bool retried)
    {
        ImmutableArray<EquipmentChange>.Builder? changes = null;
        foreach (var slot in selection.Slots)
        {
            if (!slot.ApplyItem || slot.Slot is < 3 or > 6) continue;
            var before = drawn.Slots[slot.Slot];
            var expected = desired.Slots[slot.Slot];
            if (((before ^ expected) & ArmorItemMask) == 0 || (ushort)before == 0 && (ushort)expected == 0) continue;
            if (retried)
                throw new InvalidOperationException($"Equipment slot {slot.Slot} still differs after retry. Requested {expected & ArmorItemMask:X6}, drew {before & ArmorItemMask:X6}.");
            var mask = ArmorItemMask | (slot.ApplyStains ? ArmorStainMask : 0);
            (changes ??= ImmutableArray.CreateBuilder<EquipmentChange>()).Add(new(slot.Slot, false, before, expected, mask));
        }
        return changes?.ToImmutable() ?? [];
    }

    public static ulong ItemBits(ItemModel item, bool weapon) => (ulong)item.Primary | (weapon ? (ulong)item.Secondary << 16 : 0)
        | (ulong)item.Variant << (weapon ? WeaponVariantShift : ArmorVariantShift);
    public static ImmutableArray<EquipmentChange> RestoreBonus(ImmutableArray<ulong> current, ImmutableArray<ulong> desired, IEnumerable<BonusSlot>? selected = null,
        ImmutableArray<ushort> expectedIds = default, ImmutableArray<ushort> currentIds = default)
    {
        if (desired.Length > AppearanceModelEncoding.BonusCount || current.Length < desired.Length
            || !expectedIds.IsDefault && (expectedIds.Length < desired.Length || currentIds.IsDefault || currentIds.Length < desired.Length))
            throw new InvalidDataException("Bonus snapshot is incomplete.");
        var owned = selected?.Where(slot => slot.Apply).Select(slot => slot.Slot).ToHashSet() ?? [];
        return desired.Select((value, slot) => new EquipmentChange(checked((byte)slot), true, current[slot], value, ArmorItemMask))
            .Where(change => !owned.Contains(change.Slot) && (expectedIds.IsDefault || expectedIds[change.Slot] == currentIds[change.Slot]))
            .Select(change => change with { Value = change.Merge(change.Before) }).ToImmutableArray();
    }
    public static EquipmentPlan Create(EquipmentBody body, EquipmentSnapshot current, IItemModelSource source, ReadOnlySpan<byte> customize = default)
    {
        if (body.NonhumanEquipment is not null) throw new NotSupportedException("Nonhuman equipment requires an actor rebuild.");
        if (current.Slots.Length != AppearanceModelEncoding.SlotCount || current.Bonus.Length < 1) throw new InvalidDataException("Equipment snapshot is incomplete.");
        var changes = new Dictionary<byte, EquipmentChange>(); var crests = ImmutableArray.CreateBuilder<CrestChange>();
        foreach (var slot in body.Slots)
        {
            var before = current.Slots[slot.Slot]; var value = before; ulong mask = 0;
            if (slot.ApplyItem)
            {
                var item = Resolve(slot.Slot, slot.ItemId, source);
                mask = slot.Slot < 2 ? WeaponItemMask : ArmorItemMask;
                var data = ItemBits(item, slot.Slot < AppearanceModelEncoding.WeaponCount);
                value = StarterGear.Resolve(slot.Slot, (value & ~mask) | data, customize);
            }
            if (slot.ApplyStains)
            {
                var stainMask = slot.Slot < 2 ? WeaponStainMask : ArmorStainMask;
                var stains = ((ulong)slot.Stain1 | (ulong)slot.Stain2 << 8) << (slot.Slot < 2 ? WeaponStainShift : ArmorStainShift);
                value = (value & ~stainMask) | stains; mask |= stainMask;
            }
            if (slot.Slot == 1 && (ushort)value == 0 && mask != 0) { value &= ~WeaponStainMask; mask |= WeaponStainMask; }
            if (mask != 0) changes.Add(slot.Slot, new(slot.Slot, false, before, value, mask));
            if (slot.ApplyCrest)
            {
                if (slot.Slot is < 1 or > 6) throw new NotSupportedException("Crests are unavailable for this slot.");
                crests.Add(new(slot.Slot, (current.Crests & (1 << slot.Slot)) != 0, slot.Crest));
            }
        }
        bool CanApplyWeapon(EquipmentChange change)
        {
            var primary = (ushort)change.Value;
            if ((change.Mask & WeaponItemMask) == 0 || primary == 0 || current.InGPose) return true;
            var desired = WeaponModels.Identify(primary);
            var gameMain = WeaponModels.Identify((ushort)current.BaseMainhand);
            var actualMain = WeaponModels.Identify((ushort)(changes.TryGetValue(0, out var finalMain) ? finalMain.Value : current.Slots[0]));
            if (actualMain == 0) actualMain = gameMain;
            var expected = change.Slot == 0 ? gameMain : gameMain == actualMain ? WeaponModels.Identify((ushort)current.BaseOffhand) : WeaponModels.Offhand(actualMain);
            if (change.Slot == 1 && expected == 0 && gameMain == actualMain) expected = WeaponModels.Offhand(gameMain);
            return desired != 0 && expected != 0 && WeaponModels.Compatible(desired, expected);
        }
        if (changes.TryGetValue(0, out var mainChange) && !CanApplyWeapon(mainChange)) changes.Remove(0);
        if (changes.TryGetValue(1, out var offChange) && !CanApplyWeapon(offChange)) changes.Remove(1);
        if (changes.TryGetValue(0, out var main) && (main.Mask & WeaponItemMask) != 0 && WeaponModels.Identify((ushort)main.Value) != 0 && WeaponModels.Offhand(WeaponModels.Identify((ushort)main.Value)) == 0 && !changes.ContainsKey(1))
            changes.Add(1, new(1, false, current.Slots[1], 0, ulong.MaxValue));
        var result = changes.Values.OrderBy(c => c.Slot).ToImmutableArray().ToBuilder();
        foreach (var bonus in body.Bonus.Where(b => b.Apply))
        {
            if (bonus.Slot >= AppearanceModelEncoding.BonusCount || bonus.Slot >= current.Bonus.Length) throw new InvalidDataException("Bonus snapshot is incomplete.");
            var identity = ItemIdentity.Decode(bonus.ItemId); ItemModel item;
            if (identity.Kind == ItemIdentityKind.CustomBonus && identity.BonusSlot == 1 << bonus.Slot) item = new(identity.PrimaryModel, 0, identity.Variant);
            else if (identity.Kind == ItemIdentityKind.BonusItem && source.TryGetGlasses((ushort)identity.RowId, out var glasses)) item = glasses;
            else if (bonus.ItemId == 0) item = default;
            else throw new InvalidDataException("Unknown bonus item or slot.");
            var data = ItemBits(item, false);
            result.Add(new(bonus.Slot, true, current.Bonus[bonus.Slot], (current.Bonus[bonus.Slot] & ~ArmorItemMask) | data, ArmorItemMask));
        }
        return new(result.ToImmutable(), crests.ToImmutable());
    }

    public static ItemModel Resolve(byte slot, ulong identity, IItemModelSource source)
    {
        var item = ItemIdentity.Decode(identity);
        if (item.Kind == ItemIdentityKind.CustomModel)
        {
            if (slot >= 2 && (item.SecondaryModel != 0 || item.EquipType != Math.Min(slot - 1, 9))) throw new InvalidDataException("Custom model does not match the equipment slot.");
            if (slot < 2 && (item.EquipType is >= 1 and <= 9 || item.EquipType == GameProfile1.Enums["FullEquipType"]["Glasses"]))
                throw new InvalidDataException("Custom armor cannot be used in a weapon slot.");
            if (slot == 0 && item.EquipType == GameProfile1.Enums["FullEquipType"]["UnknownOffhand"] || slot == 1 && item.EquipType == GameProfile1.Enums["FullEquipType"]["UnknownMainhand"])
                throw new InvalidDataException("Custom weapon does not match the weapon slot.");
            return new(item.PrimaryModel, item.SecondaryModel, item.Variant);
        }
        if (item.Kind != ItemIdentityKind.Item) throw new InvalidDataException("Bonus item cannot be used in an equipment slot.");
        if (item.RowId == 0 || item.RowId == ItemIdentity.Nothing(GameEquipmentRows.SourceSlot(slot))) return default;
        if (item.RowId == ItemIdentity.Smallclothes(GameEquipmentRows.SourceSlot(slot)) && slot >= 2) return new(9903, 0, 1);
        var typeSentinel = uint.MaxValue - item.RowId;
        if (typeSentinel >= 384 && typeSentinel <= 639)
        {
            var type = (byte)(typeSentinel - 384);
            if (GameProfile1.IsDefined("FullEquipType", type) && (slot < 2 || type == Math.Min(slot - 1, 9))) return default;
        }
        if (source.TryGetItem(item.RowId, slot, out var resolved)) return resolved;
        throw new InvalidDataException("Item is unavailable for this equipment slot.");
    }
}

public sealed class NativeFieldUndo
{
    private readonly Dictionary<(int Target, ulong Mask), (ulong Original, ulong Written)> fields = [];
    public IEnumerable<int> Targets => fields.Keys.Select(k => k.Target).Distinct().ToArray();
    public void Record(int target, ulong mask, ulong before, ulong written)
    {
        if (mask == 0) return;
        var key = (target, mask); before &= mask; written &= mask;
        if (fields.TryGetValue(key, out var previous) && before != previous.Written) fields.Remove(key);
        if (before == written) return;
        var original = fields.TryGetValue(key, out previous) ? previous.Original : before;
        fields[key] = (original, written);
    }
    public ulong Restore(int target, ulong current)
    {
        var value = current;
        foreach (var (key, field) in fields)
            if (key.Target == target && (current & key.Mask) == field.Written) value = (value & ~key.Mask) | field.Original;
        return value;
    }
    public void Forget(int target)
    {
        foreach (var key in fields.Keys.Where(k => k.Target == target).ToArray()) fields.Remove(key);
    }
}
