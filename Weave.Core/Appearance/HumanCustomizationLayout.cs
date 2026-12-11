using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class HumanCustomizationLayout
{
    public const int FieldCount = 36;
    public const int NativeByteCount = 26;
    public const int RawRepresentationLength = NativeByteCount;
    public const int RaceField = 0;
    public const int GenderField = 1;
    public const int BodyTypeField = 2;
    public const int ClanField = 4;
    private static readonly int[] NativeBytes = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 12, 12, 12, 12, 12, 12, 12, 13, 14, 15, 16, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 24, 25];
    public static int NativeByte(int field) => NativeBytes[field];

    public static byte[] Merge(ReadOnlySpan<byte> current, ReadOnlySpan<byte> desired, ulong applyMask)
    {
        var merged = HumanCustomization.Merge(current, desired, applyMask);
        var raceSelected = (applyMask & (1UL << RaceField)) != 0;
        var clanSelected = (applyMask & (1UL << ClanField)) != 0;
        if (!raceSelected && !clanSelected) return merged;
        var clan = merged[NativeByte(ClanField)];
        if (clan is < 1 or > 16) throw new NotSupportedException("Human clan is unavailable.");
        var race = (byte)((clan + 1) / 2);
        if (raceSelected && merged[NativeByte(RaceField)] != race)
            throw new NotSupportedException("Human race and clan do not match.");
        merged[NativeByte(RaceField)] = race;
        return merged;
    }

    public static bool SameBody(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        => left[NativeByte(RaceField)] == right[NativeByte(RaceField)]
            && left[NativeByte(GenderField)] == right[NativeByte(GenderField)]
            && left[NativeByte(BodyTypeField)] == right[NativeByte(BodyTypeField)]
            && left[NativeByte(ClanField)] == right[NativeByte(ClanField)];
}
