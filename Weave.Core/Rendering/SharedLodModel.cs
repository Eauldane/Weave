using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Weave.Core;

public sealed record LodRecipe(string Source, string Sha256, byte[][] Lod1, byte[][] Lod2);

public readonly partial record struct SharedLodModel(int VertexOffset, int VertexBytes, int AdditionalIndexBytes)
{
    private int[]? MeshIndices { get; init; }
    
    public long EstimatedIndicesSaved(ushort mesh, uint level, uint drawn)
    {
        if (MeshIndices == null || level is not (1 or 2) || mesh >= MeshIndices.Length) return 0;
        var count = MeshIndices.Length / 3;
        var slot = mesh % count;
        var reduced = MeshIndices[slot + (int)level * count];
        return reduced <= 0 ? 0 : (long)drawn * (MeshIndices[slot] - reduced) / reduced;
    }

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool valid)
    {
        if (!valid) throw new InvalidDataException("This model or its index recipe is unsuitable for shared LODs.");
    }

    private static int Int(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadInt32LittleEndian(b[offset..]);
    private static int Short(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(b[offset..]);
    private static void Set(Span<byte> b, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(b[offset..], value);
    private static void SetShort(Span<byte> b, int offset, int value) => BinaryPrimitives.WriteUInt16LittleEndian(b[offset..], checked((ushort)value));

    public static SharedLodModel Write(Stream source, Stream output, LodRecipe recipe)
    {
        LodRecipe? existing = recipe;
        return Write(source, output, Hash(source), ref existing, CancellationToken.None);
    }

    internal static string Hash(Stream source, bool automatic = false)
    {
        Require(source.Position == 0 && source.Length is > 68 and <= 64 * 1024 * 1024);
        Span<byte> header = stackalloc byte[68];
        source.ReadExactly(header);
        Require(Int(header, 0) == 0x1000006 && header[64] == 1 && header[66] == 0);
        if (automatic) Require(Int(header, 52) >= 75000 * 2);
        source.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(source));
        source.Position = 0;
        return hash;
    }

    internal static SharedLodModel Write(Stream source, Stream output, string hash, ref LodRecipe? recipe, CancellationToken token)
    {
        const int fileHeader = 68, declaration = 136, mesh = 36, part = 16, level = 60;
        Require(recipe == null || hash.Equals(recipe.Sha256, StringComparison.OrdinalIgnoreCase));
        var file = new byte[fileHeader];
        source.ReadExactly(file);
        int stack = Int(file, 4), runtime = Int(file, 8), count = Short(file, 12);
        int vb = Int(file, 40), ib = Int(file, 52);
        Require(Int(file, 0) == 0x1000006 && file[64] == 1 && file[66] == 0 && count is > 0 and <= 64
            && stack == count * declaration && runtime is >= 64 and <= 1024 * 1024 && vb > 0 && ib > 0
            && Int(file, 16) == fileHeader + stack + runtime && Int(file, 28) == Int(file, 16) + (long)vb
            && source.Length - Int(file, 28) - ib is 0 or fileHeader);
        var declarations = new byte[stack];
        var data = new byte[runtime];
        source.ReadExactly(declarations);
        source.ReadExactly(data);
        Require(Int(data, 4) >= 0 && Int(data, 4) <= runtime - 64);
        var header = 8 + Int(data, 4);
        var h = data.AsSpan(header, 56);
        int parts = Short(h, 8), attributes = Short(h, 6);
        Require(Short(h, 4) == count && parts is > 0 and <= 1024 && Int(h, 16) == 0 && Short(h, 20) == 0
            && h[22] == 1 && h[26] == 0 && (h[27] & 16) == 0 && Short(h, 38) == 0 && h[43] == 0 && Int(h, 48) == 0);
        int lod = header + 56 + Short(h, 24) * 32, meshes = lod + 3 * level;
        int meshBytes = count * mesh, partBytes = parts * part, submeshes = meshes + meshBytes + attributes * 4;
        Require(submeshes + partBytes <= runtime);
        var original = data.AsSpan(lod, level);
        Require(Short(original, 0) == 0 && Short(original, 2) == count && Short(original, 14) == 0
            && Short(original, 18) == 0 && Short(original, 22) == 0 && Short(original, 26) == 0
            && Int(original, 28) == 0 && Int(original, 44) == vb && Int(original, 48) == ib);

        if (recipe == null) Require(ib >= 75000 * 2);
        using var indexBuffer = MemoryPool<byte>.Shared.Rent(ib);
        var indices = indexBuffer.Memory.Span[..ib];
        source.Position += vb;
        source.ReadExactly(indices);
        var padding = new byte[source.Length - source.Position];
        source.ReadExactly(padding);
        Require(!padding.AsSpan().ContainsAnyExcept((byte)0));
        recipe ??= Generate(source, hash, Int(file, 16), vb, declarations, data.AsSpan(meshes, meshBytes),
            data.AsSpan(submeshes, partBytes), indices, token);
        Require(recipe.Lod1?.Length == parts && recipe.Lod2?.Length == parts);

        int expanded = runtime + 2 * (meshBytes + partBytes);
        var vertexOffset = fileHeader + stack * 3 + expanded;
        Set(file, 4, stack * 3);
        Set(file, 8, expanded);
        SetShort(file, 12, count * 3);
        file[64] = h[22] = 3;
        SetShort(h, 4, count * 3);
        SetShort(h, 8, parts * 3);
        var tables = new byte[expanded];
        data.AsSpan(0, meshes).CopyTo(tables);
        data.AsSpan(meshes + meshBytes, attributes * 4).CopyTo(tables.AsSpan(meshes + 3 * meshBytes));
        data.AsSpan(submeshes + partBytes).CopyTo(tables.AsSpan(submeshes + 2 * meshBytes + 3 * partBytes));
        var budget = (vb + ib) * 12 / 100;
        using var extraBuffer = MemoryPool<byte>.Shared.Rent(budget);
        var extra = extraBuffer.Memory.Span[..budget];
        var written = 0;
        for (var i = 0; i < 3; i++)
        {
            var record = tables.AsSpan(lod + i * level, level);
            original.CopyTo(record);
            SetShort(record, 0, i * count);
            foreach (var field in new[] { 12, 16, 20, 24 }) SetShort(record, field, (i + 1) * count);
            var meshTable = tables.AsSpan(meshes + i * meshBytes, meshBytes);
            var partTable = tables.AsSpan(submeshes + 2 * meshBytes + i * partBytes, partBytes);
            data.AsSpan(meshes, meshBytes).CopyTo(meshTable);
            data.AsSpan(submeshes, partBytes).CopyTo(partTable);
            var offset = vertexOffset + vb + (i == 0 ? 0 : ib + written);
            var size = i == 0 ? ib : AppendIndices(extra[written..], i == 1 ? recipe.Lod1 : recipe.Lod2, meshTable, partTable, indices, vb, i);
            if (i != 0) written += size;
            Require(i == 0 || size < Int(file, 52 + (i - 1) * 4));
            Set(file, 16 + i * 4, vertexOffset);
            Set(file, 28 + i * 4, offset);
            Set(file, 40 + i * 4, vb);
            Set(file, 52 + i * 4, size);
            Set(record, 32, offset);
            if (i != 0 && Int(original, 36) != 0)
            {
                var triangles = 0;
                for (var m = 0; m < meshBytes; m += mesh) triangles += Int(meshTable, m + 4) / 3;
                Set(record, 36, triangles);
            }
            Set(record, 48, size);
            Set(record, 52, vertexOffset);
            Set(record, 56, offset);
        }
        if (ReferenceEquals(output, Stream.Null)) return default;
        var meshIndices = new int[count * 3];
        for (var i = 0; i < meshIndices.Length; i++)
            meshIndices[i] = Int(tables, meshes + i * mesh + 4);
        output.Write(file);
        for (var i = 0; i < 3; i++) output.Write(declarations);
        output.Write(tables);
        source.Position = fileHeader + stack + runtime;
        using var copyBuffer = MemoryPool<byte>.Shared.Rent(Math.Min(vb, 65536));
        var chunk = copyBuffer.Memory.Span;
        for (var remaining = vb; remaining > 0; remaining -= chunk.Length)
        {
            token.ThrowIfCancellationRequested();
            var bytes = chunk[..Math.Min(remaining, chunk.Length)];
            source.ReadExactly(bytes);
            output.Write(bytes);
        }
        output.Write(indices);
        output.Write(extra[..written]);
        return new(vertexOffset, vb, written) { MeshIndices = meshIndices };
    }

    private static int AppendIndices(Span<byte> output, byte[][] ranges, Span<byte> meshes, Span<byte> parts,
        ReadOnlySpan<byte> indices, int vb, int lod)
    {
        int written = 0, next = 0;
        using var allowedBuffer = MemoryPool<bool>.Shared.Rent(ushort.MaxValue);
        for (var m = 0; m < meshes.Length; m += 36)
        {
            var mesh = meshes.Slice(m, 36);
            int vertices = Short(mesh, 0), first = Short(mesh, 10), count = Short(mesh, 12), streams = mesh[35] & 3;
            Require(vertices > 0 && streams > 0 && count > 0 && first == next && first + count <= ranges.Length);
            for (var s = 0; s < streams; s++)
            {
                int offset = Int(mesh, 20 + 4 * s), stride = mesh[32 + s];
                Require(offset >= 0 && stride > 0 && offset <= vb - vertices * stride);
            }
            int oldStart = Int(mesh, 16), cursor = oldStart, newStart = written / 2;
            SetShort(mesh, 10, first + lod * ranges.Length);
            Set(mesh, 16, newStart);
            for (; next < first + count; next++)
            {
                var part = parts.Slice(next * 16, 16);
                int length = Int(part, 4);
                var range = ranges[next] ?? throw new InvalidDataException();
                Require(Int(part, 0) == cursor && cursor >= 0 && length > 0 && length % 3 == 0 && cursor <= indices.Length / 2 - length
                    && range.Length > 0 && range.Length % 6 == 0 && range.Length <= length * 2);
                Require(range.Length <= output.Length - written);
                var allowed = allowedBuffer.Memory.Span[..vertices];
                allowed.Clear();
                for (var j = cursor; j < cursor + length; j++)
                {
                    var vertex = Short(indices, 2 * j);
                    Require(vertex < vertices);
                    allowed[vertex] = true;
                }
                for (var j = 0; j < range.Length; j += 2)
                {
                    var vertex = Short(range, j);
                    Require(vertex < vertices && allowed[vertex]);
                }
                Set(part, 0, written / 2);
                Set(part, 4, range.Length / 2);
                range.CopyTo(output[written..]);
                written += range.Length;
                cursor += length;
            }
            Require(cursor - oldStart == Int(mesh, 4));
            Set(mesh, 4, written / 2 - newStart);
            var aligned = (written + 15) & ~15;
            Require(aligned <= output.Length);
            output[written..aligned].Clear();
            written = aligned;
        }
        Require(next == ranges.Length);
        return written;
    }
}
