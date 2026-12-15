using System.Globalization;
using System.Text.RegularExpressions;
using CommonSync.Contracts;

namespace Weave.Core;

public readonly partial record struct ChangedCustomization(string Part, ushort RaceCode, ushort Model)
{
    public string RaceName
    {
        get
        {
            var pair = (RaceCode / 100 + 1) / 2;
            var race = pair switch
            {
                1 => "Midlander", 2 => "Highlander", 3 => "Elezen", 4 => "Miqo'te", 5 => "Roegadyn",
                6 => "Lalafell", 7 => "Au Ra", 8 => "Hrothgar", 9 => "Viera", _ => null,
            };
            return race is null || RaceCode % 100 != 1 ? $"c{RaceCode:D4}"
                : $"{race} {(RaceCode / 100 % 2 == 0 ? "female" : "male")}";
        }
    }

    public static ChangedCustomization? Identify(string path)
    {
        var match = ModelPath().Match(path);
        if (!match.Success) return null;
        var prefix = match.Groups["prefix"].ValueSpan[0];
        var part = match.Groups["part"].Value switch
        {
            "hair" when prefix == 'h' => "Hair", "face" when prefix == 'f' => "Face", "tail" when prefix == 't' => "Tail",
            "ear" when prefix == 'z' => "Ears", "body" when prefix == 'b' => "Body", _ => null,
        };
        return part is null ? null : new(part, Number("race"), Number("model"));

        ushort Number(string group) => ushort.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    public static ChangedCustomization? Identify(MetadataEdit edit) => edit switch
    {
        EstEdit { EstType: 72 } e => new("Face", e.GenderRace, e.SetId),
        EstEdit { EstType: 73 } e => new("Hair", e.GenderRace, e.SetId),
        _ => null,
    };

    public static ushort PlayerRaceCode(byte race, byte clan, byte gender)
    {
        var maleCode = race switch
        {
            1 => clan == 2 ? 3 : 1, 2 => 5, 3 => 11, 4 => 7, 5 => 9, 6 => 13, 7 => 15, 8 => 17, _ => 0,
        };
        return maleCode == 0 || gender > 1 ? (ushort)0 : (ushort)((maleCode + gender) * 100 + 1);
    }

    [GeneratedRegex("^chara/human/c(?<race>[0-9]{4})/(?:obj|skeleton)/(?<part>hair|face|tail|ear|body)/(?<prefix>[hftzb])(?<model>[0-9]{4})/", RegexOptions.CultureInvariant)]
    private static partial Regex ModelPath();
}
