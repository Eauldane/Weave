using System.Buffers;
using System.Buffers.Binary;
using MeshOptimizer;
using Stream = System.IO.Stream;

namespace Weave.Core;

public readonly partial record struct SharedLodModel
{
    private const int FloatsPerVertex = 9;

    private static LodRecipe Generate(Stream source, string hash, int vertexStart, int vertexBytes,
        ReadOnlySpan<byte> declarations, ReadOnlySpan<byte> meshes, ReadOnlySpan<byte> parts,
        ReadOnlySpan<byte> indices, CancellationToken token)
    {
        var lod1 = new byte[parts.Length / 16][];
        var lod2 = new byte[lod1.Length][];
        int total = 0, next = 0, end = 0;
        for (var m = 0; m < meshes.Length; m += 36)
        {
            var mesh = meshes.Slice(m, 36);
            int start = Int(mesh, 16), size = Int(mesh, 4), count = Short(mesh, 12);
            Require(Short(mesh, 0) > 0 && Short(mesh, 10) == next && count > 0 && next + count <= lod1.Length
                && start >= end && size > 0 && start <= indices.Length / 2 - size);
            end = start + size;
            total += size;
            for (var i = 0; i < count; i++, next++)
            {
                var part = parts.Slice(next * 16, 16);
                var length = Int(part, 4);
                Require(Int(part, 0) == start && length is > 0 and <= 1500000 && length % 3 == 0 && length <= end - start);
                start += length;
            }
            Require(start == end);
        }
        Require(next == lod1.Length && total >= 75000);

        for (var m = 0; m < meshes.Length; m += 36)
        {
            token.ThrowIfCancellationRequested();
            var mesh = meshes.Slice(m, 36);
            int vertices = Short(mesh, 0), first = Short(mesh, 10), count = Short(mesh, 12);
            var scratch = ArrayPool<float>.Shared.Rent(vertices * FloatsPerVertex);
            try
            {
                var data = scratch.AsSpan(0, vertices * FloatsPerVertex);
                ReadVertices(source, vertexStart, vertexBytes, declarations.Slice(m / 36 * 136, 136), mesh, data);
                for (var p = first; p < first + count; p++)
                {
                    token.ThrowIfCancellationRequested();
                    var part = parts.Slice(p * 16, 16);
                    var length = Int(part, 4);
                    var bytes = indices.Slice(Int(part, 0) * 2, length * 2);
                    var buffers = ArrayPool<uint>.Shared.Rent(length * 2);
                    try
                    {
                        var input = buffers.AsSpan(0, length);
                        var output = buffers.AsSpan(length, length);
                        for (var i = 0; i < length; i++)
                        {
                            var index = Short(bytes, i * 2);
                            Require(index < vertices);
                            input[i] = (uint)index;
                        }
                        lod1[p] = Simplify(data, input, output, 0.5, 0.01f);
                        token.ThrowIfCancellationRequested();
                        lod2[p] = Simplify(data, input, output, 0.2, 0.03f);
                    }
                    finally { ArrayPool<uint>.Shared.Return(buffers); }
                }
            }
            finally { ArrayPool<float>.Shared.Return(scratch); }
        }
        return new(string.Empty, hash, lod1, lod2);
    }

    private static void ReadVertices(Stream source, int vertexStart, int vertexBytes, ReadOnlySpan<byte> declaration,
        ReadOnlySpan<byte> mesh, Span<float> data)
    {
        int vertices = Short(mesh, 0), streams = mesh[35] & 3, found = 0;
        data.Clear();
        for (var stream = 0; stream < streams; stream++)
        {
            int offset = Int(mesh, 20 + 4 * stream), stride = mesh[32 + stream], size = vertices * stride;
            Require(stride > 0 && offset >= 0 && offset <= vertexBytes - size);
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                source.Position = vertexStart + offset;
                var bytes = buffer.AsSpan(0, size);
                source.ReadExactly(bytes);
                for (var e = 0; e < declaration.Length && declaration[e] != 255; e += 8)
                {
                    if (declaration[e] != stream || declaration[e + 4] != 0) continue;
                    int field = declaration[e + 1], type = declaration[e + 2], usage = declaration[e + 3];
                    // XYZ position, first UV, normal and a zero padding component
                    var column = usage switch { 0 => 0, 4 => 3, 3 => 5, _ => -1 };
                    if (column < 0) continue;
                    Require((found & (1 << usage)) == 0);
                    found |= 1 << usage;
                    int width = usage == 4 ? 2 : 3, unit = type is 13 or 14 ? 2 : 4;
                    Require((type is 2 or 3 or 14 || (width == 2 && type is 1 or 13)) && field + width * unit <= stride);
                    for (var v = 0; v < vertices; v++)
                    for (var k = 0; k < width; k++)
                    {
                        var value = bytes[(v * stride + field + k * unit)..];
                        var number = unit == 2 ? (float)BinaryPrimitives.ReadHalfLittleEndian(value) : BinaryPrimitives.ReadSingleLittleEndian(value);
                        Require(float.IsFinite(number) && Math.Abs(number) <= 1e6f);
                        data[v * FloatsPerVertex + column + k] = number;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        Require(found == ((1 << 0) | (1 << 4) | (1 << 3)));
    }

    private static unsafe byte[] Simplify(Span<float> vertices, Span<uint> input, Span<uint> output, double ratio, float error)
    {
        ReadOnlySpan<float> weights = [0.1f, 0.1f, 0.25f, 0.25f, 0.25f, 0.25f];
        const int stride = FloatsPerVertex * sizeof(float);
        var target = Math.Max(3, (int)(input.Length * ratio / 3) * 3);
        nuint count;
        fixed (float* v = vertices, w = weights)
        fixed (uint* src = input, dst = output)
            count = Meshopt.SimplifyWithAttributes(dst, src, (nuint)input.Length, v, (nuint)(vertices.Length / FloatsPerVertex),
                stride, v + 3, stride, w, (nuint)weights.Length, null, (nuint)target, error, SimplificationOptions.SimplifyLockBorder, null);
        Require(count > 0 && count <= (nuint)input.Length && count % 3 == 0);
        var result = new byte[(int)count * 2];
        for (var i = 0; i < result.Length / 2; i++) SetShort(result, i * 2, checked((int)output[i]));
        return result;
    }
}
