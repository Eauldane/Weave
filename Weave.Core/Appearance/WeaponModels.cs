using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class WeaponModels
{
    private readonly record struct Range(byte Main, byte Off, byte Split);
    private static readonly ImmutableArray<Range> Ranges;
    private static readonly ImmutableDictionary<byte, byte> Offhands;
    static WeaponModels()
    {
        using var stream = typeof(WeaponModels).Assembly.GetManifestResourceStream("Weave.Appearance.Core.WeaponModelsProfile1")!;
        using var document = JsonDocument.Parse(stream); var root = document.RootElement;
        Ranges = root.GetProperty("ranges").EnumerateArray().Select(r => new Range(r.GetProperty("main").GetByte(), r.GetProperty("off").GetByte(), r.GetProperty("split").GetByte())).ToImmutableArray();
        Offhands = root.GetProperty("offhands").EnumerateObject().ToImmutableDictionary(p => byte.Parse(p.Name, CultureInfo.InvariantCulture), p => p.Value.GetByte());
    }
    public static byte Identify(ushort primary)
    {
        if (primary == 0) return 0;
        var index = (primary - 1) / 100; if (index >= Ranges.Length) return 0;
        var range = Ranges[index]; return (primary - 1) % 100 >= range.Split ? range.Off : range.Main;
    }
    public static byte Offhand(byte type) => Offhands.GetValueOrDefault(type);
    public static bool Compatible(byte left, byte right)
    {
        if (left == right) return true;
        bool In(string[] names, byte value) => names.Any(name => GameProfile1.Enums["FullEquipType"][name] == value);
        string[] casters = ["Scepter", "Wand", "StaffWhm", "StaffBlm"];
        string[] swords = ["Sword", "Handaxe"];
        return In(casters, left) && In(casters, right) || In(swords, left) && In(swords, right);
    }
}
