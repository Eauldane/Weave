using System.Buffers.Binary;
using System.Text;
using CommonSync.Contracts;

namespace Weave.Core;

public static class AttachmentFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public static string GamePath(ushort genderRace)
    {
        if (genderRace % 100 != 1 || genderRace / 100 is < 1 or > 18) throw new InvalidDataException("Invalid attachment gender/race.");
        return $"chara/xls/attachoffset/c{genderRace:D4}.atch";
    }
    public static void Validate(AtchEdit edit)
    {
        _ = GamePath(edit.GenderRace);
        if (edit.AttachType == 0 || edit.EntryIndex == ushort.MaxValue || string.IsNullOrEmpty(edit.Bone) || edit.Bone.Contains('\0') || Utf8.GetByteCount(edit.Bone) > 34)
            throw new InvalidDataException("Invalid attachment edit.");
        if (!float.IsFinite(edit.Scale) || !float.IsFinite(edit.Offset.X) || !float.IsFinite(edit.Offset.Y) || !float.IsFinite(edit.Offset.Z)
            || !float.IsFinite(edit.Rotation.X) || !float.IsFinite(edit.Rotation.Y) || !float.IsFinite(edit.Rotation.Z))
            throw new InvalidDataException("Attachment values must be finite.");
    }
    public static byte[] Apply(ReadOnlySpan<byte> source, IEnumerable<AtchEdit> edits)
    {
        if (source.Length < 4) throw new InvalidDataException("Truncated attachment header.");
        var points = BinaryPrimitives.ReadUInt16LittleEndian(source); var entries = BinaryPrimitives.ReadUInt16LittleEndian(source[2..]);
        var start = 4 + points * 4 + 32; var records = points * entries;
        if (points == 0 || points > 256 || entries == 0 || source.Length < start + records * 32) throw new InvalidDataException("Truncated attachment entries.");
        var strings = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (var i = 0; i < records; i++)
        {
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(source[(start + i * 32)..]);
            if (offset < start + records * 32 || offset >= source.Length) throw new InvalidDataException("Invalid attachment bone offset.");
            var remaining = source[(int)offset..]; var length = remaining.IndexOf((byte)0);
            if (length is < 0 or > 34) throw new InvalidDataException("Invalid attachment bone name.");
            strings.TryAdd(Convert.ToHexString(remaining[..length]), offset);
        }
        var rows = edits.ToArray(); foreach (var edit in rows) Validate(edit);
        using var output = new MemoryStream(); output.Write(source); Span<byte> data = stackalloc byte[32];
        foreach (var edit in rows)
        {
            var point = -1;
            for (var i = 0; i < points; i++)
                if (BinaryPrimitives.ReadUInt32LittleEndian(source[(4 + i * 4)..]) == edit.AttachType) { point = i; break; }
            if (point < 0 || edit.EntryIndex >= entries) throw new InvalidDataException("Attachment point or entry is unavailable.");
            var bone = Utf8.GetBytes(edit.Bone); var key = Convert.ToHexString(bone);
            if (!strings.TryGetValue(key, out var stringOffset))
            {
                output.Position = output.Length; stringOffset = checked((uint)output.Position); output.Write(bone); output.WriteByte(0); strings.Add(key, stringOffset);
            }
            var record = start + (point * entries + edit.EntryIndex) * 32;
            output.Position = record;
            BinaryPrimitives.WriteUInt32LittleEndian(data, stringOffset); BinaryPrimitives.WriteSingleLittleEndian(data[4..], edit.Scale);
            BinaryPrimitives.WriteSingleLittleEndian(data[8..], edit.Offset.X); BinaryPrimitives.WriteSingleLittleEndian(data[12..], edit.Offset.Y); BinaryPrimitives.WriteSingleLittleEndian(data[16..], edit.Offset.Z);
            BinaryPrimitives.WriteSingleLittleEndian(data[20..], edit.Rotation.X); BinaryPrimitives.WriteSingleLittleEndian(data[24..], edit.Rotation.Y); BinaryPrimitives.WriteSingleLittleEndian(data[28..], edit.Rotation.Z);
            output.Write(data);
        }
        return output.ToArray();
    }
}
