using System.Collections.Immutable;
using System.Numerics;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class MaterialColorTable
{
    public const int Width = 8;
    public const int Height = 32;
    public const int RowHalves = 32;
    public const int TableHalves = RowHalves * Height;
    public const int RowBytes = RowHalves * 2;
    public const int TableBytes = TableHalves * 2;
    private static readonly int[] Fields = [0, 1, 2, 4, 5, 6, 8, 9, 10, 7, 3, 16, 18, 12, 13, 14, 11, 19, 21];

    public static void Validate(MaterialsBody materials)
    {
        _ = CanonicalCodec.EncodeBody(materials);
        foreach (var row in materials.Rows.Where(r => (r.Flags & 1) != 0))
        {
            if (row.Material >= 10) throw new NotSupportedException("Material index is unavailable.");
            if ((row.Flags & 2) != 0) continue;

            var valueIndex = 0;
            for (var field = 0; field < Fields.Length; field++)
            {
                if ((row.ValueMask & (1u << field)) != 0)
                    _ = EncodeField(field, row.Values[valueIndex++]);
            }
            if (row.SphereMapIndex is { } sphere) _ = Encode(sphere);
        }
    }

    public static ushort[] Apply(ReadOnlySpan<ushort> current, ReadOnlySpan<ushort> game, IEnumerable<MaterialRow> rows, byte mode)
    {
        if (current.Length != TableHalves || mode > 1) throw new InvalidDataException("Color table format is unavailable.");
        var next = current.ToArray();
        foreach (var row in rows)
        {
            if ((row.Flags & 1) == 0) continue;
            if (row.Row >= Height || row.Values.Length != BitOperations.PopCount(row.ValueMask) || row.ValueMask >> 19 != 0)
                throw new InvalidDataException("Material row is invalid.");
            var offset = row.Row * RowHalves;
            if ((row.Flags & 2) != 0)
            {
                if (game.Length != TableHalves) throw new InvalidDataException("Game color table is unavailable.");
                game.Slice(offset, RowHalves).CopyTo(next.AsSpan(offset, RowHalves));
                continue;
            }
            var valueIndex = 0;
            for (var i = 0; i < Fields.Length; i++)
            {
                if ((row.ValueMask & (1u << i)) == 0) continue;
                var value = row.Values[valueIndex++];
                if (!float.IsFinite(value)) throw new InvalidDataException("Material value is not finite.");
                if (!Supported(i, mode)) continue;
                next[offset + Fields[i]] = EncodeField(i, value);
            }
            if (mode == 1 && row.SphereMapIndex is { } sphere) next[offset + 27] = Encode(sphere);
        }
        return next;
    }

    public static MaterialRow Capture(ReadOnlySpan<ushort> table, byte drawObject, byte slot, byte material, byte row, byte mode)
    {
        if (table.Length != TableHalves || row >= Height || mode > 1) throw new InvalidDataException("Color table format is unavailable.");
        var values = ImmutableArray.CreateBuilder<float>(); uint mask = 0;
        for (var i = 0; i < Fields.Length; i++)
        {
            if (!Supported(i, mode)) continue;
            var value = (float)BitConverter.UInt16BitsToHalf(table[row * RowHalves + Fields[i]]);
            if (!float.IsFinite(value)) continue;
            mask |= 1u << i; values.Add(i < 9 ? MathF.CopySign(MathF.Sqrt(MathF.Abs(value)), value) : value);
        }
        var sphere = (float)BitConverter.UInt16BitsToHalf(table[row * RowHalves + 27]);
        ushort? index = mode == 1 && float.IsFinite(sphere) && sphere is >= 0 and < ushort.MaxValue ? (ushort)sphere : null;
        return new(drawObject, slot, material, row, 0, mode, mask, values.ToImmutable(), index);
    }

    public static MaterialRow Merge(MaterialRow before, MaterialRow patch)
    {
        if (before.Address != patch.Address || before.Mode != patch.Mode) return patch;
        var merged = before; var offset = 0;
        for (var i = 0; i < 19; i++)
            if ((patch.ValueMask & (1u << i)) != 0) merged = WithValue(merged, i, patch.Values[offset++]);
        return merged with { Flags = patch.Flags, SphereMapIndex = patch.SphereMapIndex ?? before.SphereMapIndex };
    }

    public static MaterialRow WithValue(MaterialRow row, int field, float? value)
    {
        if (field is < 0 or >= 19 || value is { } number && !float.IsFinite(number)) throw new ArgumentOutOfRangeException(nameof(field));
        var values = new List<float>(); var offset = 0;
        for (var i = 0; i < 19; i++)
        {
            var previous = (row.ValueMask & (1u << i)) != 0 ? row.Values[offset++] : (float?)null;
            if (i == field) previous = value;
            if (previous is { } present) values.Add(present);
        }
        return row with { ValueMask = value.HasValue ? row.ValueMask | (1u << field) : row.ValueMask & ~(1u << field), Values = values.ToImmutableArray() };
    }

    public static ushort[] ReadPitched(ReadOnlySpan<byte> data, int rowPitch)
    {
        if (rowPitch < RowBytes || data.Length < checked((Height - 1) * rowPitch + RowBytes)) throw new InvalidDataException("Color table pitch is invalid.");
        var table = new ushort[TableHalves];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < RowHalves; x++) table[y * RowHalves + x] = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(y * rowPitch + x * 2, 2));
        return table;
    }

    private static bool Supported(int field, byte mode) => field < 9 || (mode == 0 ? field is 9 or 10 : field >= 11);
    private static ushort EncodeField(int field, float value) => Encode(field < 9 ? MathF.CopySign(value * value, value) : value);

    private static ushort Encode(float value)
    {
        var native = (Half)value;
        if (!Half.IsFinite(native)) throw new InvalidDataException("Material value exceeds the native half-float range.");
        return BitConverter.HalfToUInt16Bits(native);
    }
}
