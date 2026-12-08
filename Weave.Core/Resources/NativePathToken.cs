using System.Runtime.InteropServices;

namespace Weave.Core;

public static class NativePathToken
{
    public const int Chars = 14;
    private const char Marker = '\u3F57';
    public static void Write(Span<char> destination, ulong pointer, int length)
    {
        if (destination.Length < Chars || pointer == 0 || length <= 0) throw new ArgumentException("Native path token is invalid.");
        var bytes = MemoryMarshal.AsBytes(destination[..Chars]); bytes.Fill(0xFF); destination[0] = Marker;
        for (var i = 0; i < 8; i++) bytes[2 + 2 * i] = (byte)(pointer >> (8 * i));
        for (var i = 0; i < 4; i++) bytes[18 + 2 * i] = (byte)((uint)length >> (8 * i));
        destination[Chars - 1] = '\0';
    }
    public static bool TryRead(ReadOnlySpan<char> source, out ulong pointer, out int length)
    {
        pointer = 0; length = 0;
        if (source.Length < Chars || source[0] != Marker || source[Chars - 1] != '\0') return false;
        var bytes = MemoryMarshal.AsBytes(source[..Chars]);
        for (var i = 3; i < 26; i += 2) if (bytes[i] != 0xFF) return false;
        for (var i = 0; i < 8; i++) pointer |= (ulong)bytes[2 + 2 * i] << (8 * i);
        uint size = 0;
        for (var i = 0; i < 4; i++) size |= (uint)bytes[18 + 2 * i] << (8 * i);
        if (size == 0 || size > int.MaxValue || pointer == 0) return false;
        length = (int)size; return true;
    }
    public static string WindowsPath(string path)
    {
        path = path.Replace('/', '\\');
        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal)) return path;
        return path.StartsWith("\\\\", StringComparison.Ordinal) ? "\\\\?\\UNC\\" + path[2..] : "\\\\?\\" + path;
    }
}
