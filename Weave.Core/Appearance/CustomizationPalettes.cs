using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Weave.Appearance.Core;

public static class CustomizationPalettes
{
    public readonly record struct Colour(byte Value, uint Rgba);

    public static ImmutableArray<Colour> Read(ReadOnlySpan<byte> data, int field, byte clan, byte gender)
    {
        const int parameters = 0, display = 0x2400, races = 0x4800, raceStride = 0x1400;
        var offset = field switch
        {
            9 or 22 => display,
            11 => display + 0x400,
            20 => display + 0xC00,
            29 => parameters + 0x800,
            35 => parameters + 0xA00,
            8 or 10 when clan is >= 1 and <= 16 && gender <= 1 => races + ((clan - 1) * 2 + gender) * raceStride + (field == 8 ? 0xC00 : 0x1000),
            _ => -1,
        };
        if (offset < 0) return [];
        var split = field is 29 or 35;
        var second = offset + 0x800;
        if (data.Length < (split ? second + 96 * 4 : offset + 192 * 4)) return [];
        var result = ImmutableArray.CreateBuilder<Colour>(192);
        for (var i = 0; i < 192; i++)
        {
            var value = split && i >= 96 ? i + 32 : i;
            var position = split && i >= 96 ? second + (i - 96) * 4 : offset + i * 4;
            result.Add(new((byte)value, BinaryPrimitives.ReadUInt32LittleEndian(data[position..])));
        }
        return result.MoveToImmutable();
    }
}
