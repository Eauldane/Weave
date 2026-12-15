using System.Buffers.Binary;
using System.Text;

namespace Weave.Core;

public static class TimelineDependencies
{
    private const int AnimationPack = 0x50504D54;
    private const int NestedTimeline = 0x32303043;
    private const int Animation = 0x39303043;
    private const int TimedAnimation = 0x30313043;
    private const int VisualEffect = 0x32313043;
    private const int Sound = 0x33363043;
    private const int BoundVisualEffect = 0x33373143;

    public static List<string> Read(ReadOnlySpan<byte> data)
    {
        var paths = new List<string>();
        if (data.Length < 12 || !data[..4].SequenceEqual("TMLB"u8) || ReadInt(data, 4) != data.Length) return paths;
        var count = ReadInt(data, 8);
        var position = 12;
        for (var index = 0; index < count && position <= data.Length - 8; index++)
        {
            var size = ReadInt(data, position + 4);
            if (size < 8 || size > data.Length - position) break;
            var tag = ReadInt(data, position);
            var field = tag switch
            {
                AnimationPack => 8,
                NestedTimeline => 24,
                Animation or VisualEffect or Sound or BoundVisualEffect => 20,
                TimedAnimation => 32,
                _ => 0,
            };
            if (field > 0 && field <= size - 4)
            {
                var offset = ReadInt(data, position + field);
                if (offset > 0 && offset < data.Length - position - 8)
                {
                    var value = data[(position + 8 + offset)..];
                    var length = value.IndexOf((byte)0);
                    if (length is > 0 and <= 260)
                    {
                        var path = Encoding.UTF8.GetString(value[..length]);
                        var extension = tag switch { NestedTimeline => ".tmb", AnimationPack or Animation or TimedAnimation => ".pap", _ => "" };
                        paths.Add(path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? path : path + extension);
                    }
                }
            }
            position += size;
        }
        return paths;
    }

    private static int ReadInt(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
}
