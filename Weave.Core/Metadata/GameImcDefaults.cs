using System.Buffers.Binary;
using System.Numerics;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed class GameImcDefaults(Func<string, byte[]?> readFile) : IImcDefaults
{
    private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);

    public static string GamePath(ImcKey key) => key.ObjectType switch
    {
        2 => $"chara/demihuman/d{key.PrimaryId:D4}/obj/equipment/e{key.SecondaryId:D4}/e{key.SecondaryId:D4}.imc",
        3 => $"chara/accessory/a{key.PrimaryId:D4}/a{key.PrimaryId:D4}.imc",
        6 => $"chara/monster/m{key.PrimaryId:D4}/obj/body/b{key.SecondaryId:D4}/b{key.SecondaryId:D4}.imc",
        11 => $"chara/equipment/e{key.PrimaryId:D4}/e{key.PrimaryId:D4}.imc",
        13 => $"chara/weapon/w{key.PrimaryId:D4}/obj/body/b{key.SecondaryId:D4}/b{key.SecondaryId:D4}.imc",
        _ => throw new InvalidDataException("Unsupported IMC object type."),
    };

    public int GetLastVariant(ImcKey identifier) => BinaryPrimitives.ReadUInt16LittleEndian(Read(identifier));

    public bool TryGetEntry(ImcKey identifier, out ImcValue entry)
    {
        var bytes = Read(identifier).AsSpan();
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        var mask = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]);
        var part = identifier.EquipSlot switch { 4 or 10 => 1, 5 or 11 => 2, 7 or 12 => 3, 8 or 14 => 4, _ => 0 };
        var parts = BitOperations.PopCount(mask);
        entry = default;
        if (identifier.Variant > count || (mask & (1 << part)) == 0 || part >= parts) return false;
        var data = bytes.Slice(4 + 6 * (identifier.Variant * parts + part), 6);
        var attributesAndSound = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        entry = new(data[0], data[1], (ushort)(attributesAndSound & 1023), (byte)(attributesAndSound >> 10), data[4], data[5]);
        return true;
    }

    private byte[] Read(ImcKey key)
    {
        var path = GamePath(key);
        lock (files)
        {
            if (files.TryGetValue(path, out var existing)) return existing;
            var bytes = readFile(path) ?? throw new FileNotFoundException("Stock IMC file not found.", path);
            if (bytes.Length < 4) throw new InvalidDataException($"Truncated stock IMC: {path}");
            var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
            var mask = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2));
            var parts = BitOperations.PopCount(mask);
            if (parts == 0 || bytes.Length < 4 + (count + 1) * parts * 6)
                throw new InvalidDataException($"Truncated stock IMC entries: {path}");
            files.Add(path, bytes);
            return bytes;
        }
    }
}
