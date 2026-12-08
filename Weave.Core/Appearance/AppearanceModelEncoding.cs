using System.Buffers.Binary;
using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class AppearanceModelEncoding
{
    public const int WeaponCount = 2;
    public const int ArmorCount = 10;
    public const int SlotCount = WeaponCount + ArmorCount;
    public const int BonusCount = 2;
    public const int NativeWordBytes = sizeof(ulong);
    public const int NonhumanByteCount = ArmorCount * NativeWordBytes;
    public static ImmutableArray<ulong> Slots(ImmutableArray<ulong> weapons, ImmutableArray<ulong> armor)
    {
        if (weapons.Length != WeaponCount || armor.Length != ArmorCount) throw new InvalidDataException("Native equipment arrays are incomplete.");
        return weapons.AddRange(armor);
    }
    public static byte[] ArmorBytes(ImmutableArray<ulong> slots)
    {
        if (slots.Length != SlotCount) throw new InvalidDataException("Equipment snapshot is incomplete.");
        var bytes = new byte[NonhumanByteCount];
        for (var index = 0; index < ArmorCount; index++) BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(index * NativeWordBytes), slots[index + WeaponCount]);
        return bytes;
    }
    public static ImmutableArray<ulong> ArmorWords(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != NonhumanByteCount) throw new NotSupportedException("This equipment format cannot be converted to native armor.");
        var words = ImmutableArray.CreateBuilder<ulong>(ArmorCount);
        for (var index = 0; index < ArmorCount; index++) words.Add(BinaryPrimitives.ReadUInt64LittleEndian(bytes[(index * NativeWordBytes)..]));
        return words.MoveToImmutable();
    }
    public static EquipmentSlot Armor(byte slot, ReadOnlySpan<byte> native, bool crest, bool apply = false)
    {
        if (slot < WeaponCount || slot >= SlotCount || native.Length < NativeWordBytes) throw new InvalidDataException("Invalid native equipment slot.");
        var equipType = (byte)Math.Min(slot - 1, 9);
        var word = BinaryPrimitives.ReadUInt64LittleEndian(native);
        var item = ItemIdentity.CustomModel((ushort)word, 0, (byte)(word >> EquipmentPlan.ArmorVariantShift), equipType);
        return new(slot, item, (byte)(word >> EquipmentPlan.ArmorStainShift), (byte)(word >> (EquipmentPlan.ArmorStainShift + 8)), (byte)((crest ? 4 : 0) | (apply ? 11 : 0)));
    }
    public static EquipmentSlot Armor(byte slot, ulong native, bool crest, bool apply = false)
    {
        Span<byte> bytes = stackalloc byte[NativeWordBytes]; BinaryPrimitives.WriteUInt64LittleEndian(bytes, native);
        return Armor(slot, bytes, crest, apply);
    }

    public static EquipmentSlot Weapon(byte slot, ReadOnlySpan<byte> native, bool crest, bool apply = false)
    {
        if (slot >= WeaponCount || native.Length < NativeWordBytes) throw new InvalidDataException("Invalid native weapon slot.");
        var word = BinaryPrimitives.ReadUInt64LittleEndian(native);
        var variant = (ushort)(word >> EquipmentPlan.WeaponVariantShift);
        if (variant > byte.MaxValue) throw new InvalidDataException("Native weapon variant exceeds profile 1.");
        var equipType = checked((byte)GameProfile1.Enums["FullEquipType"][slot == 0 ? "UnknownMainhand" : "UnknownOffhand"]);
        var item = ItemIdentity.CustomModel(BinaryPrimitives.ReadUInt16LittleEndian(native), BinaryPrimitives.ReadUInt16LittleEndian(native[2..]), (byte)variant, equipType);
        return new(slot, item, (byte)(word >> EquipmentPlan.WeaponStainShift), (byte)(word >> (EquipmentPlan.WeaponStainShift + 8)), (byte)((crest ? 4 : 0) | (apply ? 11 : 0)));
    }

    public static EquipmentBody Nonhuman(ReadOnlySpan<byte> native)
    {
        if (native.Length != NonhumanByteCount) throw new InvalidDataException("Native equipment array must contain ten eight-byte entries.");
        return new([], [], native.ToArray().ToImmutableArray());
    }
}
