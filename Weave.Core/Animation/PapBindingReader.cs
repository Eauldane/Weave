using System.Buffers.Binary;
using System.Text;

namespace Weave.Core;

internal readonly record struct PapRequirements(ushort ModelId, int RequiredBones);

internal sealed class PapBindingReader(Stream input, long end, CancellationToken token)
{
    private readonly record struct Field(string Name, int Kind, int Width, string? Element);
    private sealed record Schema(string Name, Field[] Fields);
    private readonly List<Schema> classes = [new("", [])];
    private readonly Dictionary<string, int> indices = new(StringComparer.Ordinal);
    private readonly List<string> strings = ["", ""];
    private int budget = 4_000_000;
    private int bindings;
    private int requiredBones;

    internal static PapRequirements Read(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[26];
        header.Clear();
        input.Position = 0;
        try
        {
            input.ReadExactly(header);
            if (!header.StartsWith("pap "u8)) return default;
            var count = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
            var id = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
            var start = BinaryPrimitives.ReadUInt32LittleEndian(header[18..]);
            var limit = BinaryPrimitives.ReadUInt32LittleEndian(header[22..]);
            var info = BinaryPrimitives.ReadUInt32LittleEndian(header[14..]);
            if (count == 0 || id == 0 || info < header.Length || info + 40L * count > start || start >= limit || limit > input.Length)
                return new(id, 0);
            input.Position = start;
            var reader = new PapBindingReader(input, limit, token);
            return new(id, reader.ReadBindings(count));
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException)
        {
            return new(BinaryPrimitives.ReadUInt16LittleEndian(header[10..]), 0);
        }
    }

    private int ReadBindings(int count)
    {
        Span<byte> magic = stackalloc byte[8];
        input.ReadExactly(magic);
        if (BinaryPrimitives.ReadUInt64LittleEndian(magic) != 0xD011FACECAB00D1EUL || Number() != 1)
            throw new InvalidDataException();
        var version = Number();
        if (version == 5)
        {
            Text();
            Skip(6); // Tagfile 5 layout rules.
        }
        else if (version != 3) throw new InvalidDataException();

        int tag;
        while ((tag = Number()) == 2)
        {
            if (classes.Count > 256) throw new InvalidDataException();
            var name = Text();
            Number(); // class version
            var parent = Class(Number());
            var size = Number();
            if (size < 0 || size > 64 - parent.Fields.Length) throw new InvalidDataException();
            var fields = new Field[parent.Fields.Length + size];
            parent.Fields.CopyTo(fields, 0);
            for (var i = parent.Fields.Length; i < fields.Length; i++)
            {
                var member = Text();
                var kind = Number();
                var width = (kind & 32) == 0 ? 1 : Number();
                if (kind is < 0 or > 63 || width is < 1 or > 65536) throw new InvalidDataException();
                fields[i] = new(member, kind, width, (kind & 15) is 8 or 9 ? Text() : null);
            }
            if (!indices.TryAdd(name, classes.Count)) throw new InvalidDataException();
            classes.Add(new(name, fields));
        }
        while (tag == 4)
        {
            token.ThrowIfCancellationRequested();
            ObjectFields(Class(Number()), 1, 0);
            tag = Number();
        }
        return tag == 7 && bindings >= count && input.Position <= end ? requiredBones : 0;
    }

    private Schema Class(int index)
        => (uint)index < classes.Count ? classes[index] : throw new InvalidDataException();

    private void ObjectFields(Schema schema, int rows, int depth)
    {
        if (depth > 12) throw new InvalidDataException();
        ulong mask = 0;
        for (var i = 0; i < schema.Fields.Length; i += 8)
            mask |= (ulong)Next() << i;
        var binding = schema.Name == "hkaAnimationBinding";
        var mapped = false;
        for (var i = 0; i < schema.Fields.Length; i++)
        {
            if ((mask & (1UL << i)) == 0) continue;
            var field = schema.Fields[i];
            var array = (field.Kind & 16) != 0;
            var map = binding && field.Name == "transformTrackToBoneIndices";
            if (map && (field.Kind != 18 || rows != 1)) throw new InvalidDataException();
            for (var row = 0; row < (array ? rows : 1); row++)
            {
                var length = checked((array ? Number() : rows) * field.Width);
                if (length < 0 || map && (length is < 1 or > short.MaxValue)) throw new InvalidDataException();
                switch (field.Kind & 15)
                {
                    case 1: Skip(length); break;
                    case 2:
                    case 8:
                        if ((field.Kind & 15) == 2 && (field.Kind & 48) != 0 && Number() != 4)
                            throw new InvalidDataException();
                        for (var j = 0; j < length; j++)
                        {
                            var value = Number();
                            if (!map) continue;
                            if (value is < 0 or > short.MaxValue) throw new InvalidDataException();
                            requiredBones = Math.Max(requiredBones, value + 1);
                        }
                        mapped |= map;
                        break;
                    case 3: Skip(4L * length); break;
                    case >= 4 and <= 7: Skip(16L * ((field.Kind & 15) - 3) * length); break;
                    case 9:
                        if (!indices.TryGetValue(field.Element!, out var id)) throw new InvalidDataException();
                        ObjectFields(Class(id), length, depth + 1);
                        break;
                    case 10:
                        for (var j = 0; j < length; j++) Text();
                        break;
                    default: throw new InvalidDataException();
                }
            }
        }
        if (!binding) return;
        if (!mapped) throw new InvalidDataException();
        bindings++;
    }

    private string Text()
    {
        var length = Number();
        if (length <= 0) return length > -strings.Count ? strings[-length] : throw new InvalidDataException();
        if (length > 4096 || strings.Count >= 16384 || (budget -= length) < 0) throw new InvalidDataException();
        Span<byte> bytes = stackalloc byte[length];
        input.ReadExactly(bytes);
        var value = Encoding.UTF8.GetString(bytes);
        strings.Add(value);
        return value;
    }

    private void Skip(long bytes)
    {
        if (bytes < 0 || bytes > end - input.Position) throw new InvalidDataException();
        input.Seek(bytes, SeekOrigin.Current);
    }

    private int Next()
    {
        var value = input.ReadByte();
        if (--budget < 0 || value < 0) throw new InvalidDataException();
        if ((budget & 4095) == 0) token.ThrowIfCancellationRequested();
        return value;
    }

    private int Number()
    {
        uint value = 0;
        for (var shift = 0; shift <= 28; shift += 7)
        {
            var next = Next();
            if (shift == 28 && next > 15) throw new InvalidDataException();
            value |= (uint)(next & 127) << shift;
            if (next < 128) return (value & 1) == 0 ? (int)(value >> 1) : -(int)(value >> 1);
        }
        throw new InvalidDataException();
    }
}
