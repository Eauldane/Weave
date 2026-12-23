using System.Numerics;
using Blake3;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Weave.Core;

public static class Bc7Texture
{
    public const int HeaderSize = TexturePreviewSource.HeaderSize;

    public static bool IsColour(string path)
        => path.StartsWith("chara/", StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith("_base.tex", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("_d.tex", StringComparison.OrdinalIgnoreCase));

    public static bool TrySource(ReadOnlySpan<byte> header, long length, bool automatic, out TextureChain chain)
        => TryLayout(header, length, automatic, out chain, out var padding) && padding == 0;

    internal static bool TryLayout(ReadOnlySpan<byte> header, long length, bool automatic, out TextureChain chain, out int padding)
    {
        padding = 0;
        if (automatic)
            return TexturePreviewSource.TryDescribeChain(header, out chain) && chain.Format == 0x1450
                && chain.Edge is >= 2048 and <= 4096 && BitOperations.IsPow2(chain.Width) && BitOperations.IsPow2(chain.Height)
                && length == HeaderSize + chain.BytesBefore(chain.Mips);
        if (!TryOwnerChain(header, out chain) || !IsUncompressed(chain.Format) || length > Array.MaxLength) return false;
        var extra = length - HeaderSize - chain.BytesBefore(chain.Mips);
        if (extra is not (0 or 4 or 80 or 160)) return false;
        padding = (int)extra;
        return true;
    }

    internal static bool IsUncompressed(uint format)
        => format is 0x1130 or 0x1131 or 0x1440 or 0x1441 or 0x1450 or 0x1451
            or 0x2150 or 0x2250 or 0x2260 or 0x2460 or 0x2470;

    private static bool TryOwnerChain(ReadOnlySpan<byte> header, out TextureChain chain)
    {
        chain = default;
        if (header.Length != HeaderSize || ReadUInt32LittleEndian(header) is not (0x00800000 or 0x80800000)
            || ReadUInt16LittleEndian(header[12..]) > 1 || header[15] > 1) return false;
        chain = new(ReadUInt16LittleEndian(header[8..]), ReadUInt16LittleEndian(header[10..]),
            ReadUInt32LittleEndian(header[4..]), header[14] & 0x7F);
        if (!chain.Supported || chain.Mips > 13 || chain.Width % 4 != 0 || chain.Height % 4 != 0) return false;
        for (var lod = 0; lod < 3; lod++)
            if (ReadUInt32LittleEndian(header[(16 + 4 * lod)..]) > Math.Max(2, chain.Mips - 1)) return false;
        long offset = HeaderSize;
        for (var mip = 0; mip < chain.Mips; mip++)
        {
            if (ReadUInt32LittleEndian(header[(28 + 4 * mip)..]) != offset) return false;
            offset += chain.LevelBytes(mip);
        }
        return true;
    }

    // Include owner-file padding in the reviewed digest, but never feed it to the encoder.
    internal static string? FinishHash(Stream file, Hasher hasher, int padding)
    {
        if (padding > 0)
        {
            Span<byte> tail = stackalloc byte[padding];
            file.ReadExactly(tail);
            if (tail.ContainsAnyExcept((byte)0)) return null;
            hasher.Update(tail);
        }
        return hasher.Finalize().ToString();
    }

    public static byte[]? Read(Stream file, string expectedHash, bool automatic, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        if (file.Length < HeaderSize) return null;
        file.ReadExactly(header);
        if (!TryLayout(header, file.Length, automatic, out _, out var padding)) return null;
        var bytes = GC.AllocateUninitializedArray<byte>((int)file.Length - padding);
        header.CopyTo(bytes);
        file.ReadExactly(bytes.AsSpan(HeaderSize));
        token.ThrowIfCancellationRequested();
        using var hasher = Hasher.New();
        hasher.Update(bytes);
        return FinishHash(file, hasher, padding)?.Equals(expectedHash, StringComparison.OrdinalIgnoreCase) == true ? bytes : null;
    }

    public static byte[] Allocate(ReadOnlySpan<byte> source, out TextureChain input)
    {
        if (source.Length < HeaderSize || !TrySource(source[..HeaderSize], source.Length, false, out input))
            throw new InvalidDataException("Unsupported texture layout.");
        var chain = input with { Format = 0x6432 };
        var bytes = new byte[HeaderSize + chain.BytesBefore(chain.Mips)];
        source[..28].CopyTo(bytes);
        WriteUInt32LittleEndian(bytes.AsSpan(4), chain.Format);
        for (var level = 0; level < chain.Mips; level++)
            WriteUInt32LittleEndian(bytes.AsSpan(28 + level * 4), (uint)(HeaderSize + chain.BytesBefore(level)));
        return bytes;
    }

    public static bool Matches(ReadOnlySpan<byte> source, ReadOnlySpan<byte> output)
        => source.Length >= HeaderSize && output.Length >= HeaderSize
            && TryOwnerChain(output[..HeaderSize], out var chain)
            && chain.Format == 0x6432 && output.Length == HeaderSize + chain.BytesBefore(chain.Mips)
            && source[..4].SequenceEqual(output[..4])
            && source[8..28].SequenceEqual(output[8..28]);

    // Explicit edits allow lossy data maps. Still reject a black or transparent band
    // when the source has colour or opacity well above BC7 rounding noise.
    public static bool ValidOwnerBand(ReadOnlySpan<byte> original, ReadOnlySpan<byte> decoded)
    {
        if (original.IsEmpty || original.Length != decoded.Length || original.Length % 4 != 0) return false;
        int rgb = 0, alpha = 0, resultRgb = 0, resultAlpha = 0;
        for (var i = 0; i < original.Length; i += 4)
        {
            rgb |= original[i] | original[i + 1] | original[i + 2];
            alpha |= original[i + 3];
            resultRgb |= decoded[i] | decoded[i + 1] | decoded[i + 2];
            resultAlpha |= decoded[i + 3];
            if (resultRgb != 0 && resultAlpha != 0) return true;
        }
        return (rgb < 16 || resultRgb != 0) && (alpha < 16 || resultAlpha != 0);
    }

    public static bool Acceptable(ReadOnlySpan<byte> original, ReadOnlySpan<byte> decoded)
    {
        if (original.IsEmpty || original.Length != decoded.Length || original.Length % 4 != 0) return false;
        long error = 0;
        for (var i = 0; i < original.Length; i += 4)
        {
            int alpha = original[i + 3], result = decoded[i + 3];
            if (Math.Abs(alpha - result) > 4 || (alpha >= 128) != (result >= 128)
                || (alpha == 0 && result != 0)) return false;
            for (var j = i; j < i + 3; j++)
            {
                var delta = original[j] - decoded[j];
                if (Math.Abs(delta) > 48) return false;
                error += delta * delta;
            }
        }
        // Limit RGB RMS error to five channel steps in every band, including small mips.
        return error <= 25L * 3 * (original.Length / 4);
    }

    public static void WriteVerified(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        output.Write(bytes);
        output.Flush(true);
        output.Position = 0;
        Span<byte> chunk = stackalloc byte[8192];
        for (var offset = 0; offset < bytes.Length; offset += chunk.Length)
        {
            var slice = chunk[..Math.Min(bytes.Length - offset, chunk.Length)];
            output.ReadExactly(slice);
            if (!slice.SequenceEqual(bytes.AsSpan(offset, slice.Length)))
                throw new IOException("BC7 file verification failed.");
        }
    }
}
