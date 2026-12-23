using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Weave.Core;

internal sealed class LodRecipeStore(string root)
{
    private const int Limit = 8 * 1024 * 1024;
    private readonly string directory = Path.Combine(root, "v1");
    private int writes;

    public LodRecipe? Read(string source, string hash)
    {
        try
        {
            var path = Path.Combine(directory, hash + ".lod.gz");
            if (!File.Exists(path)) return ReadTrial(source, hash);
            using var stream = File.OpenRead(path);
            if (stream.Length > Limit) return null;
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new BinaryReader(gzip);
            if (!reader.ReadBytes(32).AsSpan().SequenceEqual(Convert.FromHexString(hash))) return null;
            var count = reader.ReadInt32();
            if (count is <= 0 or > 1024) return null;
            var recipe = new LodRecipe(string.Empty, hash, new byte[count][], new byte[count][]);
            var remaining = Limit;
            foreach (var level in new[] { recipe.Lod1, recipe.Lod2 })
            for (var i = 0; i < count; i++)
            {
                var size = reader.ReadInt32();
                if (size <= 0 || size > remaining || size % 6 != 0) return null;
                remaining -= size;
                var encoded = ArrayPool<byte>.Shared.Rent(size);
                try
                {
                    gzip.ReadExactly(encoded.AsSpan(0, size));
                    level[i] = new byte[size];
                    var indices = MemoryMarshal.Cast<byte, ushort>(level[i].AsSpan());
                    ushort previous = 0;
                    for (var j = 0; j < indices.Length; j++)
                        indices[j] = previous = unchecked((ushort)(previous + encoded[j] + (encoded[j + indices.Length] << 8)));
                }
                finally { ArrayPool<byte>.Shared.Return(encoded); }
            }
            return gzip.ReadByte() == -1 ? recipe : null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or EndOfStreamException or FileNotFoundException)
        {
            return null;
        }
    }

    private LodRecipe? ReadTrial(string source, string hash)
    {
        var key = Path.GetFileNameWithoutExtension(source);
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigit)) return null;
        var path = Path.Combine(root, key + ".json.gz");
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > Limit) return null;
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var data = new MemoryStream();
        Span<byte> chunk = stackalloc byte[8192];
        int n;
        while ((n = gzip.Read(chunk)) > 0)
        {
            if (data.Length + n > Limit) return null;
            data.Write(chunk[..n]);
        }
        var recipe = JsonSerializer.Deserialize<LodRecipe>(data.GetBuffer().AsSpan(0, (int)data.Length));
        return hash.Equals(recipe?.Sha256, StringComparison.OrdinalIgnoreCase) ? recipe : null;
    }

    public void Save(LodRecipe recipe, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, recipe.Sha256 + ".lod.gz");
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(gzip))
            {
                writer.Write(Convert.FromHexString(recipe.Sha256));
                writer.Write(recipe.Lod1.Length);
                foreach (var range in recipe.Lod1.Concat(recipe.Lod2))
                {
                    token.ThrowIfCancellationRequested();
                    writer.Write(range.Length);
                    var indices = MemoryMarshal.Cast<byte, ushort>(range);
                    var encoded = ArrayPool<byte>.Shared.Rent(range.Length);
                    try
                    {
                        var previous = 0;
                        for (var j = 0; j < indices.Length; j++)
                        {
                            var delta = indices[j] - previous;
                            encoded[j] = unchecked((byte)delta);
                            encoded[j + indices.Length] = unchecked((byte)(delta >> 8));
                            previous = indices[j];
                        }
                        writer.Write(encoded, 0, range.Length);
                    }
                    finally { ArrayPool<byte>.Shared.Return(encoded); }
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, target, true);
        }
        finally { File.Delete(temp); }

        if (writes++ % 32 != 0) return;
        long total = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.lod.gz").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            if (file.Name.Length != 71 || !file.Name[..64].All(char.IsAsciiHexDigit)) continue;
            total += file.Length;
            if (total > 256L * 1024 * 1024) file.Delete();
        }
    }
}
