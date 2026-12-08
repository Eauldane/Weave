using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using CommonSync.Contracts;

namespace Weave.Core.Import;

public static partial class TexToolsMetadata
{
    [GeneratedRegex(@"^chara/(?<type>[a-z]+)/(?<prefix>[a-z])(?<primary>\d{4})(?:/obj/(?<body>[a-z]+)/(?<secondaryPrefix>[a-z])(?<secondary>\d{4}))?/\k<prefix>\k<primary>(?:\k<secondaryPrefix>\k<secondary>)?(?:_(?<slot>[a-z]{3}))?\.meta$", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    public static ImmutableArray<MetadataEdit> ReadMeta(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 17) throw new InvalidDataException("Truncated TexTools metadata header.");
        var terminator = bytes[4..].IndexOf((byte)0);
        if (terminator < 0) throw new InvalidDataException("TexTools metadata path is unterminated.");
        var path = ModJson.GamePath(new UTF8Encoding(false, true).GetString(bytes.Slice(4, terminator)));
        var match = PathPattern().Match(path);
        if (!match.Success) throw new NotSupportedException($"Unsupported TexTools metadata path: {path}");
        var primary = ushort.Parse(match.Groups["primary"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var secondary = match.Groups["secondary"].Success ? ushort.Parse(match.Groups["secondary"].Value, System.Globalization.CultureInfo.InvariantCulture) : (ushort)0;
        var type = match.Groups["type"].Value switch { "demihuman" => (byte)2, "accessory" => 3, "monster" => 6, "equipment" => 11, "human" => 12, "weapon" => 13, _ => throw new NotSupportedException("Unsupported TexTools metadata object type.") };
        var body = match.Groups["body"].Value;
        var slot = match.Groups["slot"].Value switch { "met" => (byte)3, "top" => 4, "glv" => 5, "dwn" => 7, "sho" => 8, "ear" => 9, "nek" => 10, "wrs" => 11, "rir" => 12, "ril" => 14, _ => 0 };
        var position = 5 + terminator;
        Need(bytes, position, 12);
        var count = U32(bytes, position); var stride = U32(bytes, position + 4); var table = U32(bytes, position + 8);
        if (stride < 12 || table > bytes.Length || count > (bytes.Length - table) / stride) throw new InvalidDataException("Invalid TexTools metadata table.");
        var edits = new Dictionary<string, MetadataEdit>(StringComparer.Ordinal);
        var types = new HashSet<uint>();
        void Add(MetadataEdit edit) => edits.TryAdd(CanonicalCodec.MetadataKey(edit), edit);
        for (var h = 0u; h < count; h++)
        {
            var header = checked((int)(table + h * stride)); var kind = U32(bytes, header); var offset = U32(bytes, header + 4); var size = U32(bytes, header + 8);
            if (!types.Add(kind)) throw new InvalidDataException("Duplicate TexTools metadata section.");
            Need(bytes, offset, size); var data = bytes.Slice(checked((int)offset), checked((int)size));
            switch (kind)
            {
                case 1:
                    if (data.Length % 6 != 0 || data.Length > 256 * 6 || type is not (2 or 3 or 6 or 11 or 13)) throw new InvalidDataException("Invalid TexTools IMC section.");
                    for (var i = 0; i < data.Length / 6; i++)
                    {
                        var entry = data.Slice(i * 6, 6); var combined = U16(entry, 2);
                        var key = new ImcKey(primary, (byte)i, (byte)type, secondary, (byte)slot, (byte)(type is 6 or 13 ? 4 : 0));
                        Add(new ImcEdit(key, new(entry[0], entry[1], (ushort)(combined & 1023), (byte)(combined >> 10), entry[4], entry[5])));
                    }
                    break;
                case 2:
                    if (data.Length % 5 != 0 || slot == 0) throw new InvalidDataException("Invalid TexTools EQDP section.");
                    for (var i = 0; i < data.Length; i += 5)
                    {
                        var race = checked((ushort)U32(data, i)); Race(race);
                        Add(new EqdpEdit(primary, (byte)slot, race, (data[i + 4] & 1) != 0, (data[i + 4] & 2) != 0));
                    }
                    break;
                case 3:
                    var (length, shift) = slot switch { 4 => (2, 0), 7 => (1, 16), 5 => (1, 24), 8 => (1, 32), 3 => (3, 40), _ => throw new InvalidDataException("Invalid TexTools EQP slot.") };
                    if (data.Length != length) throw new InvalidDataException("Invalid TexTools EQP section size.");
                    ulong value = 0; for (var i = 0; i < length; i++) value |= (ulong)data[i] << (i * 8 + shift);
                    Add(new EqpEdit(primary, (byte)slot, value));
                    break;
                case 4:
                    var estType = body switch { "face" => 72, "hair" => 73, _ => slot switch { 3 => 74, 4 => 75, _ => 0 } };
                    if (data.Length % 6 != 0 || estType == 0) throw new InvalidDataException("Invalid TexTools EST section.");
                    for (var i = 0; i < data.Length; i += 6)
                    {
                        var race = U16(data, i); Race(race); Add(new EstEdit(U16(data, i + 2), (byte)estType, race, U16(data, i + 4)));
                    }
                    break;
                case 5:
                    if (data.Length != 5) throw new InvalidDataException("Invalid TexTools GMP section size.");
                    var packed = (ulong)U32(data, 0) | ((ulong)data[4] << 32);
                    Add(new GmpEdit(primary, (packed & 1) != 0, (packed & 2) != 0, (ushort)((packed >> 2) & 1023), (ushort)((packed >> 12) & 1023),
                        (ushort)((packed >> 22) & 1023), (byte)((packed >> 32) & 15), (byte)((packed >> 36) & 15)));
                    break;
                default: throw new NotSupportedException($"Unsupported TexTools metadata section {kind}.");
            }
        }
        return Validate(edits.Values.ToImmutableArray());
    }

    public static ImmutableArray<MetadataEdit> ReadRgsp(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is not (42 or 45)) throw new InvalidDataException("Invalid RGSP file size.");
        int position; byte race;
        if (bytes[0] == 255)
        {
            if (bytes.Length != 45 || U16(bytes, 1) != 2) throw new NotSupportedException("Unsupported RGSP version.");
            race = checked((byte)(bytes[3] + 1)); position = 4;
        }
        else { race = checked((byte)(bytes[0] + 1)); position = 1; }
        if (race is < 1 or > 16 || bytes[position] > 1) throw new InvalidDataException("Invalid RGSP race or gender.");
        var female = bytes[position++] == 1; var count = female ? 10 : 4;
        var result = ImmutableArray.CreateBuilder<MetadataEdit>(count);
        for (var i = 0; i < count; i++) result.Add(new RspEdit(race, (byte)((female ? 4 : 0) + i), BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(position + 4 * i, 4))));
        return Validate(result.ToImmutable());
    }

    private static ImmutableArray<MetadataEdit> Validate(ImmutableArray<MetadataEdit> edits)
    {
        CanonicalCodec.EncodeBody(new MetadataBody(edits), new(MaxDocumentBytes: 64 * 1024 * 1024, MaxListItems: 1000000)); return edits;
    }
    private static void Race(ushort race)
    {
        if (race == 0 || !GameProfile1.IsDefined("GenderRace", race)) throw new InvalidDataException("Invalid TexTools metadata race.");
    }
    private static void Need(ReadOnlySpan<byte> bytes, long offset, long size)
    {
        if (offset < 0 || offset > bytes.Length || size < 0 || size > bytes.Length - offset) throw new InvalidDataException("Truncated TexTools metadata.");
    }
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
}
