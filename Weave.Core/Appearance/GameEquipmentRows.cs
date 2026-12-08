namespace Weave.Appearance.Core;

public static class GameEquipmentRows
{
    private static readonly uint[] SourceSlots = [1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 12];
    public static byte SourceSlot(byte slot) => checked((byte)SourceSlots[slot]);
    public static bool TryResolve(uint category, ulong main, ulong sub, byte slot, out ItemModel model)
    {
        model = default;
        var normalized = category switch { 13 => 1u, 14 => 12u, 15 or 16 or 19 or 20 or 21 or 22 or 23 => 4u, 18 => 7u, _ => category };
        if (slot == 1 && normalized == 1)
        {
            if (sub == 0) return false;
            if (WeaponModels.Identify((ushort)main) == 10 && sub < 0x100000000)
            {
                model = new(checked((ushort)((main & 0xFFFF) + 50)), (ushort)(main >> 16), checked((byte)(main >> 32))); return true;
            }
            model = Weapon(sub); return true;
        }
        if (slot == 4 && normalized == 1 && WeaponModels.Identify((ushort)main) == 10 && sub is > 0 and < 0x100000000)
        { model = Armor(sub); return true; }
        if (slot >= AppearanceModelEncoding.SlotCount || normalized != SourceSlot(slot) || main == 0) return false;
        model = slot < 2 ? Weapon(main) : Armor(main); return true;
    }
    public static ItemModel Armor(ulong raw) => new((ushort)raw, 0, checked((byte)(raw >> 16)));
    public static ItemModel Weapon(ulong raw) => new((ushort)raw, (ushort)(raw >> 16), checked((byte)(raw >> 32)));
}
