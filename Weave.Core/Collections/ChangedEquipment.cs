using System.Globalization;
using System.Text.RegularExpressions;
using CommonSync.Contracts;
using Weave.Appearance.Core;

namespace Weave.Core;

public readonly record struct EquipmentResource(ushort Set, ushort Body, byte? Slot)
{
    public static EquipmentResource FromModel(byte slot, ItemModel model)
        => new(model.Primary, model.Secondary, slot < 2 ? null : slot);
}

public readonly partial record struct ChangedEquipment(EquipmentResource Resource, byte? Variant)
{
    public static ChangedEquipment? Identify(string path)
    {
        var armor = ArmorPath().Match(path);
        if (armor.Success)
        {
            var slot = armor.Groups["slot"].Value switch
            {
                "met" => 2, "top" => 3, "glv" => 4, "dwn" => 5, "sho" => 6,
                "ear" => 7, "nek" => 8, "wrs" => 9, "rir" => 10, "ril" => 11,
                _ => -1,
            };
            var equipment = armor.Groups["folder"].Value == "equipment";
            if (slot < 0 || equipment != (slot <= 6) || equipment != (armor.Groups["prefix"].Value == "e")) return null;
            return FromPath(armor, 0, (byte)slot);
        }

        var weapon = WeaponPath().Match(path);
        return weapon.Success ? FromPath(weapon, Number(weapon.Groups["body"]), null) : null;
    }

    public static ChangedEquipment? Identify(MetadataEdit edit) => edit switch
    {
        ImcEdit e => IdentifyImc(e.Key, e.Key.Variant),
        EqdpEdit e when ArmorSlot(e.EquipSlot) is { } slot => ForSlot(e.SetId, slot),
        EqpEdit e when ArmorSlot(e.EquipSlot) is <= 6 and { } slot => ForSlot(e.SetId, slot),
        EstEdit { EstType: 74 } e => ForSlot(e.SetId, 2),
        EstEdit { EstType: 75 } e => ForSlot(e.SetId, 3),
        GmpEdit e => ForSlot(e.SetId, 2),
        GlobalEqpEdit { Operation: < 5 } e => ForSlot(e.ConditionSetId, (byte)(e.Operation + 7)),
        ShpEdit { HumanSlot: < 10, ModelId: { } set } e => ForSlot(set, (byte)(e.HumanSlot + 2)),
        AtrEdit { HumanSlot: < 10, ModelId: { } set } e => ForSlot(set, (byte)(e.HumanSlot + 2)),
        _ => null,
    };

    public static ChangedEquipment? Identify(ModGroup group) => group.Type == GroupType.Imc && group.ImcIdentifier is { } key
        ? IdentifyImc(key, group.AllVariants ? null : key.Variant) : null;

    private static ChangedEquipment? IdentifyImc(ImcKey key, byte? variant) => key.ObjectType switch
    {
        11 when ArmorSlot(key.EquipSlot) is <= 6 and { } slot => new(new(key.PrimaryId, 0, slot), variant),
        3 when ArmorSlot(key.EquipSlot) is >= 7 and { } slot => new(new(key.PrimaryId, 0, slot), variant),
        13 => new(new(key.PrimaryId, key.SecondaryId, null), variant),
        _ => null,
    };

    private static ChangedEquipment ForSlot(ushort set, byte slot) => new(new(set, 0, slot), null);

    private static byte? ArmorSlot(byte slot) => slot switch
    {
        3 => 2, 4 => 3, 5 => 4, 7 => 5, 8 => 6, 9 => 7, 10 => 8, 11 => 9, 12 => 10, 14 => 11,
        _ => null,
    };

    private static ChangedEquipment? FromPath(Match match, ushort body, byte? slot)
    {
        var variant = match.Groups["variant"];
        var resource = new EquipmentResource(Number(match.Groups["set"]), body, slot);
        var value = variant.Success ? Number(variant) : 0;
        return value <= byte.MaxValue ? new(resource, value == 0 ? null : (byte)value) : null;
    }

    private static ushort Number(Group group) => ushort.Parse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    [GeneratedRegex("^chara/(?<folder>equipment|accessory)/(?<prefix>[ea])(?<set>[0-9]{4})/(?:model/c[0-9]{4}\\k<prefix>\\k<set>_(?<slot>[a-z]{3})\\.mdl|material/v(?<variant>[0-9]{4})/mt_c[0-9]{4}\\k<prefix>\\k<set>_(?<slot>[a-z]{3})_[a-z0-9_]+\\.mtrl|texture/(?:--)?v(?<variant>[0-9]{2})_c[0-9]{4}\\k<prefix>\\k<set>_(?<slot>[a-z]{3})_[a-z0-9_]+\\.tex)$", RegexOptions.CultureInvariant)]
    private static partial Regex ArmorPath();

    [GeneratedRegex("^chara/weapon/w(?<set>[0-9]{4})/(?:obj/body/b(?<body>[0-9]{4})/(?:model/w\\k<set>b\\k<body>\\.mdl|material/v(?<variant>[0-9]{4})/mt_w\\k<set>b\\k<body>_[a-z0-9_]+\\.mtrl|texture/(?:--)?v(?<variant>[0-9]{2})_w\\k<set>b\\k<body>_[a-z0-9_]+\\.tex)|skeleton/base/b(?<body>[0-9]{4})/(?:eid|skl|phy)_w\\k<set>b\\k<body>\\.(?:eid|sklb|phyb|skp))$", RegexOptions.CultureInvariant)]
    private static partial Regex WeaponPath();
}
