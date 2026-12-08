using System.Buffers.Binary;
using System.Numerics;

namespace Weave.Core.Import;

public static class LegacyModelConverter
{
    public static bool Convert(Stream stream)
    {
        if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek) throw new ArgumentException("Model conversion requires a readable, writable, seekable stream.");
        Span<byte> version = stackalloc byte[4]; stream.Position = 0;
        if (stream.Length < 4) throw new InvalidDataException("Model header is truncated.");
        stream.ReadExactly(version);
        if (BinaryPrimitives.ReadUInt32LittleEndian(version) is not (5 or 0x01000005)) return false;
        if (stream.Length > int.MaxValue) throw new InvalidDataException("Model is too large.");
        var source = new byte[(int)stream.Length]; stream.Position = 0; stream.ReadExactly(source);
        byte[] converted;
        try { converted = Convert(source); }
        catch (OverflowException error) { throw new InvalidDataException("Invalid model range.", error); }
        stream.Position = 0; stream.Write(converted); stream.SetLength(converted.Length); return true;
    }

    private static byte[] Convert(byte[] source)
    {
        var data = new ModelData(source); data.Range(0, 68);
        var stack = data.Int(4); var runtime = data.Int(8); var runtimeStart = checked(68 + stack); var runtimeEnd = checked(runtimeStart + runtime);
        data.Range(runtimeStart, runtime); data.Range(runtimeStart, 8);
        var header = checked(runtimeStart + 8 + data.Int(runtimeStart + 4)); data.Range(header, 56, runtimeEnd);
        var meshCount = data.U16(header + 4); var boneCount = data.U16(header + 12); var tableCount = data.U16(header + 14);
        var lods = checked(header + 56 + data.U16(header + 24) * 32); data.Range(lods, 180, runtimeEnd);
        var meshes = checked(lods + 180 + ((source[header + 27] & 16) != 0 ? 120 : 0));
        data.Range(meshes, meshCount * 36, runtimeEnd);
        var tables = checked(meshes + meshCount * 36 + data.U16(header + 6) * 4 + source[header + 26] * 20
            + data.U16(header + 8) * 16 + data.U16(header + 38) * 12 + data.U16(header + 10) * 4 + boneCount * 4);
        data.Range(tables, tableCount * 132, runtimeEnd);
        var bones = new ushort[tableCount][]; var total = 0;
        for (var i = 0; i < tableCount; i++)
        {
            var start = tables + i * 132; var count = data.Int(start + 128);
            if (count > 64) throw new InvalidDataException("Invalid legacy bone table.");
            bones[i] = new ushort[count];
            for (var j = 0; j < count; j++) bones[i][j] = data.U16(start + j * 2);
            total = checked(total + ((count + 1) & ~1));
        }
        if (total > ushort.MaxValue) throw new InvalidDataException("Converted bone tables are too large.");
        var tableBytes = checked(tableCount * 4 + total * 2);
        var oldTableEnd = checked(tables + tableCount * 132);
        var map = checked(oldTableEnd + data.U16(header + 16) * 16 + data.U16(header + 18) * 12 + data.U16(header + 20) * 4);
        data.Range(map, 4, runtimeEnd);
        var padding = checked(map + 4 + data.Int(map)); data.Range(padding, 1, runtimeEnd);
        var boxes = checked(padding + 1 + source[padding]); data.Range(boxes, 128 + boneCount * 32, runtimeEnd);
        var tableDelta = tableBytes - tableCount * 132;
        var newPadding = (8 - ((padding + tableDelta + 1) & 7)) & 7;
        var delta = tableDelta + newPadding - source[padding];
        var result = new byte[checked(source.Length + delta)];
        source.AsSpan(0, tables).CopyTo(result);
        var write = tables + tableCount * 4;
        for (var i = 0; i < tableCount; i++)
        {
            var relative = (write - (tables + i * 4)) / 4;
            if (relative > ushort.MaxValue) throw new InvalidDataException("Converted bone table offset is too large.");
            Put16(result, tables + i * 4, (ushort)relative); Put16(result, tables + i * 4 + 2, (ushort)bones[i].Length);
            foreach (var bone in bones[i]) { Put16(result, write, bone); write += 2; }
            if ((bones[i].Length & 1) != 0) write += 2;
        }
        source.AsSpan(oldTableEnd, padding - oldTableEnd).CopyTo(result.AsSpan(tables + tableBytes));
        result[padding + tableDelta] = (byte)newPadding;
        source.AsSpan(boxes).CopyTo(result.AsSpan(boxes + delta));
        Put32(result, 0, 0x01000006); Put32(result, 8, checked((uint)(runtime + delta))); Put16(result, header + 44, (ushort)total);
        for (var i = 0; i < 3; i++)
        {
            Relocate(data, result, 16 + i * 4, runtimeEnd, delta); Relocate(data, result, 28 + i * 4, runtimeEnd, delta);
            Relocate(data, result, lods + i * 60 + 52, runtimeEnd, delta); Relocate(data, result, lods + i * 60 + 56, runtimeEnd, delta);
        }
        if (source[64] != 0) RebuildBounds(data, result, boxes + delta, lods, meshes, meshCount, bones, boneCount, stack, runtimeEnd);
        return result;
    }

    private static void Relocate(ModelData source, byte[] result, int offset, int runtimeEnd, int delta)
    {
        var address = source.U32(offset);
        if (address >= runtimeEnd) Put32(result, offset, checked((uint)(address + delta)));
    }

    private static void RebuildBounds(ModelData source, byte[] result, int boxes, int lods, int meshes, int meshCount, ushort[][] tables, int boneCount, int stack, int runtimeEnd)
    {
        var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
        var boneMin = Enumerable.Repeat(min, boneCount).ToArray(); var boneMax = Enumerable.Repeat(max, boneCount).ToArray();
        var meshStart = source.U16(lods); var meshEnd = checked(meshStart + source.U16(lods + 2));
        var vertexStart = source.Int(16); var vertexSize = source.Int(40);
        var declaredMeshes = source.U16(12);
        if (meshEnd > meshCount || meshEnd > declaredMeshes || declaredMeshes * 136 > stack) throw new InvalidDataException("Invalid model vertex declarations.");
        for (var i = meshStart; i < meshEnd; i++)
        {
            var mesh = meshes + i * 36; source.Range(mesh, 36, runtimeEnd);
            var count = source.U16(mesh); if (count == 0) continue;
            source.Range(vertexStart, vertexSize);
            if (vertexStart < runtimeEnd) throw new InvalidDataException("Invalid model vertex region.");
            var position = Attribute(source, mesh, i, 0); var weights = Attribute(source, mesh, i, 1, optional: true); var indices = Attribute(source, mesh, i, 2, optional: true);
            var tableIndex = source.U16(mesh + 14); var table = tableIndex < tables.Length ? tables[tableIndex] : [];
            for (var j = 0; j < count; j++)
            {
                var p = Value(source, position, j, vertexStart, vertexSize); var point = new Vector3(p.X, p.Y, p.Z);
                min = Vector3.Min(min, point); max = Vector3.Max(max, point);
                if (weights is null || indices is null) continue;
                var weight = Value(source, weights, j, vertexStart, vertexSize); var index = Value(source, indices, j, vertexStart, vertexSize);
                for (var k = 0; k < 4; k++)
                {
                    if (!(weight[k] > 0) || index[k] < 0 || index[k] >= table.Length) continue;
                    var bone = table[(int)index[k]]; if (bone >= boneCount) continue;
                    boneMin[bone] = Vector3.Min(boneMin[bone], point); boneMax[bone] = Vector3.Max(boneMax[bone], point);
                }
            }
        }
        result.AsSpan(boxes, 128).Clear();
        if (min != new Vector3(float.PositiveInfinity) && max != new Vector3(float.NegativeInfinity))
        {
            Box(result, boxes, Vector3.Min(min, Vector3.Zero), Vector3.Max(max, Vector3.Zero)); Box(result, boxes + 32, min, max);
        }
        for (var i = 0; i < boneCount; i++)
            if (boneMin[i] != new Vector3(float.PositiveInfinity)) Box(result, boxes + 128 + i * 32, boneMin[i], boneMax[i]);
    }

    private sealed record VertexAttribute(int Offset, int Stride, byte Type);

    private static VertexAttribute? Attribute(ModelData source, int mesh, int meshIndex, byte usage, bool optional = false)
    {
        var declaration = 68 + meshIndex * 136;
        for (var i = 0; i < 17; i++)
        {
            var at = declaration + i * 8; var stream = source.Bytes[at];
            if (stream == 255) break;
            if (source.Bytes[at + 3] != usage || source.Bytes[at + 4] != 0) continue;
            if (stream >= (source.Bytes[mesh + 35] & 3) || stream >= 3) throw new InvalidDataException("Invalid model vertex stream.");
            return new(checked(source.Int(mesh + 20 + stream * 4) + source.Bytes[at + 1]), source.Bytes[mesh + 32 + stream], source.Bytes[at + 2]);
        }
        if (optional) return null;
        throw new InvalidDataException("Model vertex position is absent.");
    }

    private static Vector4 Value(ModelData source, VertexAttribute? attribute, int vertex, int vertexStart, int vertexSize)
    {
        var a = attribute!;
        var size = a.Type switch { 0 => 4, 1 => 8, 2 => 12, 3 => 16, 5 or 6 or 8 or 9 or 13 or 16 => 4, 7 or 10 or 14 or 17 => 8, _ => throw new InvalidDataException("Unsupported model vertex type.") };
        var offset = checked(a.Offset + vertex * a.Stride);
        if (a.Stride == 0 || offset < 0 || size > vertexSize - offset) throw new InvalidDataException("Invalid model vertex attribute.");
        var bytes = source.Bytes.AsSpan(vertexStart + offset, size); var value = new Vector4(float.NaN);
        var width = a.Type switch { <= 3 => 4, 5 or 8 => 1, _ => 2 };
        for (var i = 0; i < size / width; i++)
        {
            var data = bytes[(i * width)..];
            value[i] = a.Type switch
            {
                <= 3 => BinaryPrimitives.ReadSingleLittleEndian(data), 5 or 8 => data[0],
                6 or 7 => BinaryPrimitives.ReadInt16LittleEndian(data), 13 or 14 => (float)BinaryPrimitives.ReadHalfLittleEndian(data),
                _ => BinaryPrimitives.ReadUInt16LittleEndian(data),
            };
        }
        return value;
    }

    private static void Box(byte[] result, int at, Vector3 min, Vector3 max)
    {
        var values = new[] { min.X, min.Y, min.Z, 1f, max.X, max.Y, max.Z, 1f };
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(at + i * 4), values[i]);
    }
    private static void Put16(byte[] data, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), value);
    private static void Put32(byte[] data, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), value);

    private sealed class ModelData(byte[] bytes)
    {
        internal byte[] Bytes => bytes;
        internal void Range(int at, int size, int? end = null)
        {
            if (at < 0 || size < 0 || at > (end ?? bytes.Length) - size || at > bytes.Length - size) throw new InvalidDataException("Invalid model region.");
        }
        internal uint U32(int at) { Range(at, 4); return BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)); }
        internal int Int(int at) => checked((int)U32(at));
        internal ushort U16(int at) { Range(at, 2); return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at)); }
    }
}
