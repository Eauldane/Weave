using System.Collections.Immutable;
using CommonSync.Contracts;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Weave.Appearance.Core;
using Weave.Core;

namespace Weave.Appearance;

public sealed class GameCustomizationData(ExcelModule excel, Func<string, byte[]?> readFile, Func<string, bool> fileExists)
{
    public sealed record Choice(byte Value, string Label, uint Icon = 0, uint? Colour = null, uint UnlockLink = 0);
    public sealed record Options(ImmutableArray<Choice> Choices, bool Percentage = false, string? Name = null);
    private readonly Dictionary<(uint Row, int Field, byte Face), Options> cache = [];
    private byte[]? colours;
    private bool coloursLoaded;
    public string? Error { get; private set; }

    internal uint HairIcon(ChangedCustomization hair)
    {
        if (hair.Part != "Hair" || hair.Model > byte.MaxValue || hair.RaceCode % 100 != 1) return 0;
        var gender = (byte)(hair.RaceCode / 100 % 2 == 0 ? 1 : 0);
        Span<byte> values = stackalloc byte[HumanCustomizationLayout.FieldCount];
        values.Clear();
        values[1] = gender;
        for (byte clan = 1; clan <= 16; clan++)
        {
            var race = (byte)((clan + 1) / 2);
            if (ChangedCustomization.PlayerRaceCode(race, clan, gender) != hair.RaceCode) continue;
            values[0] = race;
            values[4] = clan;
            if (Get(values, 6).Choices.FirstOrDefault(choice => choice.Value == hair.Model) is { Icon: > 0 } match)
                return match.Icon;
        }
        return 0;
    }

    public ulong NormalizeSelection(byte[] values, bool identity = true)
    {
        ulong changed = 0;
        foreach (var field in identity ? new[] { 5, 6, 30, 31, 32 } : new[] { 6 })
        {
            var options = Get(values, field);
            if (!options.Choices.IsEmpty && !options.Choices.Any(choice => choice.Value == values[field]))
            { values[field] = options.Choices[0].Value; changed |= 1UL << field; }
            else if (options.Percentage && values[field] > 100)
            { values[field] = 100; changed |= 1UL << field; }
        }
        return changed;
    }
    public uint FacialFeatureIcon(ReadOnlySpan<byte> values, int feature)
    {
        if (values.Length != HumanCustomizationLayout.FieldCount || values[4] is < 1 or > 16 || values[1] > 1 || feature is < 0 or > 6) return 0;
        var face = values[4] is 13 or 14 && values[5] is > 4 and < 9 ? values[5] - 4 : values[5];
        if (!excel.GetSheet<CharaMakeType>().TryGetRow((uint)((values[4] - 1) * 2 + values[1]), out var row)
            || face < 1 || face > row.FacialFeatureOption.Count) return 0;
        var options = row.FacialFeatureOption[face - 1];
        return (uint)(feature switch { 0 => options.Option1, 1 => options.Option2, 2 => options.Option3, 3 => options.Option4, 4 => options.Option5, 5 => options.Option6, _ => options.Option7 });
    }

    public Options Get(ReadOnlySpan<byte> values, int field)
    {
        if (values.Length != HumanCustomizationLayout.FieldCount || values[4] is < 1 or > 16 || values[1] > 1) return new([]);
        var mask = HumanCustomization.ValueMask(field);
        if ((mask & (mask - 1)) == 0) return new([]);
        var row = (uint)((values[4] - 1) * 2 + values[1]);
        var key = (row, field, field == 6 ? values[5] : (byte)0);
        if (cache.TryGetValue(key, out var saved)) return saved;
        try { return cache[key] = Build(row, values[4], values[1], values[5], field); }
        catch (Exception error) { Error = error.Message; return cache[key] = new([]); }
    }

    private Options Build(uint rowId, byte clan, byte gender, byte face, int field)
    {
        if (!excel.GetSheet<CharaMakeType>().TryGetRow(rowId, out var row)) return new([]);
        var nativeByte = HumanCustomizationLayout.NativeByte(field);
        var menu = row.CharaMakeStruct.Where(m => m.Customize == nativeByte && m.SubMenuNum > 0)
            .Select(m => (CharaMakeType.CharaMakeStructStruct?)m).FirstOrDefault();
        var name = field is 29 or 30 or 31 && menu is { } named && named.Menu.RowId != 0 && named.Menu.IsValid
            ? named.Menu.Value.Text.ExtractText() : null;
        if (menu is { SubMenuType: 5, SubMenuNum: > 0 }) return new([], true, name);
        if (field is 6 or 33)
        {
            if (!excel.GetSheet<RawRow>(name: "HairMakeType").TryGetRow(rowId, out var hair)) return new([]);
            var count = hair.ReadUInt8Column(field == 6 ? 30 : 37);
            var first = field == 6 ? 66 : 73;
            var faces = row.CharaMakeStruct.Where(m => m.Customize == 5 && m.SubMenuNum > 0).Select(m => (int)m.SubMenuNum).FirstOrDefault();
            var normalizedFace = clan is 13 or 14 && face is > 4 and < 9 ? face - 4 : face;
            var choices = IconChoices(Enumerable.Range(0, count).Select(i => hair.ReadUInt32Column(first + i * 9)), false, field == 6,
                clan is 13 or 14 && field == 6 && normalizedFace > 0 && normalizedFace <= faces ? normalizedFace + faces : 0);
            return new(choices, Name: name);
        }
        if (field is 8 or 9 or 10 or 11 or 20 or 22 or 29 or 35 && !(field == 29 && menu is { SubMenuType: 1 }))
        {
            if (!coloursLoaded) { coloursLoaded = true; colours = readFile("chara/xls/charamake/human.cmp"); }
            return new(CustomizationPalettes.Read(colours ?? [], field, clan, gender)
                .Select(c => new Choice(c.Value, c.Value.ToString(), Colour: c.Rgba)).ToImmutableArray(), Name: name);
        }
        if (menu is not { } available) return new([]);
        if (available.SubMenuType == 1)
        {
            var choices = IconChoices(available.SubMenuParam.Take(available.SubMenuNum), true, false, 0);
            if (field == 5 && clan is 13 or 14)
                choices = choices.Select(c => c with { Value = (byte)(c.Value + 4) }).ToImmutableArray();
            return new(choices, Name: name);
        }
        if (available.SubMenuType == 0 && field is 21 or 23 or 25 or 26 or 27 or 31)
            return new(Enumerable.Range(0, available.SubMenuNum).Select(i => new Choice((byte)(field == 31 ? i + 1 : i), (i + 1).ToString())).ToImmutableArray(), Name: name);
        return new([]);
    }

    private ImmutableArray<Choice> IconChoices(IEnumerable<uint> ids, bool oneBased, bool hair, int faceRestriction)
    {
        var sheet = excel.GetSheet<CharaMakeCustomize>();
        var choices = new List<Choice>(); var index = 0;
        foreach (var id in ids)
        {
            var fallback = index++ + (oneBased ? 1 : 0);
            if (id == uint.MaxValue) continue;
            uint value, icon, unlock = 0;
            if (sheet.TryGetRow(id, out var row))
            {
                value = row.FeatureID; icon = row.Icon;
                if (row.IsPurchasable) unlock = row.UnlockLink;
                if (faceRestriction != 0 && row.Unknown0 != 0 && row.Unknown0 != faceRestriction) continue;
                if (hair && !IconExists(icon)) continue;
            }
            else { value = (uint)fallback; icon = id; }
            if (value <= byte.MaxValue) choices.Add(new((byte)value, !oneBased && value == 0 ? "None" : (oneBased ? (uint)fallback : value).ToString(), icon, UnlockLink: unlock));
        }
        return choices.DistinctBy(c => c.Value).OrderBy(c => c.Value).ToImmutableArray();
    }

    private bool IconExists(uint icon)
        => fileExists($"ui/icon/{icon / 1000 * 1000:D6}/{icon:D6}.tex") || fileExists($"ui/icon/{icon / 1000 * 1000:D6}/{icon:D6}_hr1.tex");
}
