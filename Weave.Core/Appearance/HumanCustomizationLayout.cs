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

    public static bool SameBody(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        => left[NativeByte(RaceField)] == right[NativeByte(RaceField)]
            && left[NativeByte(GenderField)] == right[NativeByte(GenderField)]
            && left[NativeByte(BodyTypeField)] == right[NativeByte(BodyTypeField)]
            && left[NativeByte(ClanField)] == right[NativeByte(ClanField)];
}
