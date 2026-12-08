using System.Buffers.Binary;

namespace Weave.Core.Import;

public static class LegacyAssetRepair
{
    public static bool Texture(Stream stream)
    {
        RequireStream(stream);
        Span<byte> header = stackalloc byte[80]; Read(stream, 0, header);
        var format = U32(header, 4); var family = format >> 12;
        var bits = 1 << (int)((format >> 4) & 15);
        var compressed = family is 3 or 6;
        if (compressed ? bits is not (4 or 8) : family is not (1 or 2 or 4 or 5 or 7 or 8) || bits is < 8 or > 128) return false;
        var shape = U32(header, 0) & 0x13C00000;
        if (shape is not (0x400000 or 0x800000 or 0x1000000 or 0x2000000 or 0x10000000)) return false;
        var width = (int)U16(header, 8); var height = (int)U16(header, 10); var depth = (int)U16(header, 12);
        if (shape == 0x2000000 && depth != 1) return false;
        if (width == 0 || height == 0 || shape == 0x1000000 && depth == 0 || shape == 0x10000000 && header[15] == 0)
            throw new InvalidDataException("Invalid texture dimensions.");
        var layers = shape == 0x2000000 ? 6 : shape == 0x10000000 ? header[15] : 1;
        depth = shape == 0x1000000 ? depth : 1;
        if (shape == 0x400000) height = 1;
        Span<long> sizes = stackalloc long[13]; var maximum = 0;
        while (maximum < 13)
        {
            var plane = compressed ? (long)((width + 3) / 4) * ((height + 3) / 4) * bits * 2 : (long)width * height * bits / 8;
            sizes[maximum++] = checked(plane * depth * layers);
            if (width == 1 && height == 1 && depth == 1) break;
            width = Math.Max(1, width / 2); height = Math.Max(1, height / 2); depth = Math.Max(1, depth / 2);
        }
        var declared = header[14] & 0x7F; var valid = declared > 0 && declared <= maximum; long previousEnd = 80;
        if (valid)
        {
            for (var i = 0; i < declared; i++)
            {
                var offset = U32(header, 28 + i * 4);
                if (offset < previousEnd || sizes[i] > stream.Length - offset) { valid = false; break; }
                previousEnd = offset + sizes[i];
            }
        }
        if (valid)
        {
            var changed = false;
            for (var i = 0; i < 3; i++)
                if (U32(header, 16 + i * 4) >= declared) { Put32(header, 16 + i * 4, (uint)(declared - 1)); changed = true; }
            if (changed) { stream.Position = 0; stream.Write(header); }
            return changed;
        }
        Span<uint> packed = stackalloc uint[13]; Span<uint> aligned = stackalloc uint[13];
        var plain = MipLayout(sizes[..maximum], stream.Length, 1, packed);
        var padded = MipLayout(sizes[..maximum], stream.Length, 4, aligned);
        var usePadding = padded.End == stream.Length && plain.End != stream.Length;
        var (count, end) = usePadding ? padded : plain; var offsets = usePadding ? aligned : packed;
        if (count == 0) throw new InvalidDataException("Texture data does not contain its first mip level.");
        for (var i = 0; i < count; i++) Put32(header, 28 + i * 4, offsets[i]);
        header[14] = (byte)((header[14] & 0x80) | count);
        for (var i = count; i < 13; i++) Put32(header, 28 + i * 4, 0);
        for (var i = 0; i < 3; i++) Put32(header, 16 + i * 4, Math.Min(U32(header, 16 + i * 4), (uint)(count - 1)));
        stream.Position = 0; stream.Write(header); stream.SetLength(end); return true;
    }

    private static (int Count, long End) MipLayout(ReadOnlySpan<long> sizes, long length, int alignment, Span<uint> offsets)
    {
        var count = 0; long end = 80;
        for (; count < sizes.Length && sizes[count] <= length - end; count++)
        {
            offsets[count] = checked((uint)end);
            end = Math.Min(length, checked(end + (sizes[count] + alignment - 1) / alignment * alignment));
        }
        return (count, end);
    }

    public static bool ModelLods(Stream stream)
    {
        RequireStream(stream);
        Span<byte> header = stackalloc byte[68]; Read(stream, 0, header);
        var version = U32(header, 0);
        if (version is not (5 or 6 or 0x01000005 or 0x01000006)) return false;
        var runtimeStart = checked(68L + U32(header, 4)); var runtimeEnd = checked(runtimeStart + U32(header, 8));
        if (runtimeStart > stream.Length - 8 || runtimeEnd > stream.Length || runtimeEnd < runtimeStart + 8)
            throw new InvalidDataException("Invalid model runtime region.");
        Span<byte> strings = stackalloc byte[8]; Read(stream, runtimeStart, strings);
        var modelHeader = checked(runtimeStart + 8 + U32(strings, 4));
        if (modelHeader > runtimeEnd - 23) throw new InvalidDataException("Invalid model string table.");
        stream.Position = modelHeader + 22; var innerCount = stream.ReadByte(); var present = 0;
        for (var i = 0; i < 3; i++)
        {
            var vertexSize = U32(header, 40 + i * 4); var indexSize = U32(header, 52 + i * 4);
            if (vertexSize == 0 && indexSize == 0) break;
            var vertex = U32(header, 16 + i * 4); var index = U32(header, 28 + i * 4);
            if (vertexSize == 0 || indexSize == 0 || vertex < runtimeEnd || index < runtimeEnd || vertexSize > stream.Length - vertex || indexSize > stream.Length - index)
                throw new InvalidDataException("Invalid model geometry region.");
            present++;
        }
        if (present == 0) return false;
        var outerCount = header[64];
        if (outerCount == innerCount && outerCount > 0 && outerCount <= present) return false;
        var count = Math.Min(present, outerCount is > 0 and <= 3 ? outerCount : present);
        count = Math.Min(count, innerCount is > 0 and <= 3 ? innerCount : present);
        stream.Position = 64; stream.WriteByte((byte)count);
        stream.Position = modelHeader + 22; stream.WriteByte((byte)count); return true;
    }

    private static void RequireStream(Stream stream)
    {
        if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek) throw new ArgumentException("Asset repair requires a readable, writable, seekable stream.");
    }
    private static void Read(Stream stream, long offset, Span<byte> destination)
    {
        if (offset < 0 || offset > stream.Length - destination.Length) throw new InvalidDataException("Asset header is truncated.");
        stream.Position = offset; stream.ReadExactly(destination);
    }
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static void Put32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);
}
