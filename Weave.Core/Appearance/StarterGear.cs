namespace Weave.Appearance.Core;

internal static class StarterGear
{
    private static ReadOnlySpan<uint> ModelsByRaceAndSex =>
    [
        0x020054, 0x020055,
        0x020056, 0x020057,
        0x02005C, 0x02005D,
        0x020058, 0x020059,
        0x02005A, 0x02005B,
        0x020101, 0x020102,
        0x010255, 0x01033D,
        0x0102E8, 0x010245,
    ];

    internal static ulong Resolve(uint slot, ulong equipment, ReadOnlySpan<byte> customize)
    {
        if (slot is < 3 or > 6 || customize.Length <= HumanCustomizationLayout.GenderField) return equipment;

        var race = customize[HumanCustomizationLayout.RaceField];
        var sex = customize[HumanCustomizationLayout.GenderField];
        var models = ModelsByRaceAndSex;
        if (race < 1 || race > models.Length / 2 || sex > 1) return equipment;
        if (!models.Contains((uint)(equipment & EquipmentPlan.ArmorItemMask))) return equipment;

        return (equipment & ~EquipmentPlan.ArmorItemMask) | models[(race - 1) * 2 + sex];
    }
}
