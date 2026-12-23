using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Weave.Core;

public static class TexturePreviewSource
{
    public const int HeaderSize = 80;

    public static bool TryDescribe(ReadOnlySpan<byte> header, out TextureChain chain, bool allow2K = false)
        => TryDescribeChain(header, out chain) && (chain.Edge == 4096 || allow2K && chain.Edge == 2048);

    internal static bool TryDescribeChain(ReadOnlySpan<byte> header, out TextureChain chain)
    {
        chain = default;
        if (header.Length != HeaderSize || ReadUInt32LittleEndian(header) != 0x00800000
            || ReadUInt16LittleEndian(header[12..]) > 1 || header[15] > 1
            || ReadUInt32LittleEndian(header[16..]) != 0 || ReadUInt32LittleEndian(header[20..]) != 1
            || ReadUInt32LittleEndian(header[24..]) != 2) return false;

        chain = new(ReadUInt16LittleEndian(header[8..]), ReadUInt16LittleEndian(header[10..]),
            ReadUInt32LittleEndian(header[4..]), header[14]);
        if (Math.Min(chain.Width, chain.Height) < 4 || !chain.Supported
            || chain.Mips is < 3 or > 13 || chain.Format is not (0x1450 or 0x6432 or 0x6230 or 0x3420)) return false;
        long offset = HeaderSize;
        for (var level = 0; level < chain.Mips; level++)
        {
            if (ReadUInt32LittleEndian(header[(28 + 4 * level)..]) != offset) return false;
            offset += chain.LevelBytes(level);
        }
        return true;
    }

    public static SafeFileHandle Open(string path, ReadOnlySpan<byte> expected, bool allow2K = false)
    {
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            if (RandomAccess.Read(file, header, 0) != HeaderSize || !header.SequenceEqual(expected)
                || !TryDescribe(header, out var chain, allow2K) || RandomAccess.GetLength(file) < HeaderSize + chain.BytesBefore(chain.Mips))
                throw new InvalidDataException("The loaded texture and its source file no longer match.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }
}
