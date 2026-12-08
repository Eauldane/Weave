using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed record ImportedAppearance(AppearanceState State, string Name, string Folder, ImmutableArray<string> Tags, ImmutableArray<string> Warnings)
{
    public Guid? SourceId { get; init; }
    public string Color { get; init; } = string.Empty;
    public ImmutableArray<DesignLink> Links { get; init; } = [];
    public DesignPolicies Policies { get; init; } = new();
    public ImmutableArray<DesignModSettings> Mods { get; init; } = [];
    public SavedDesign Save() => new(Guid.NewGuid(), Name, State.Encode())
    { Folder = Folder, Tags = Tags, Color = Color, SourceId = SourceId, Links = Links, Policies = Policies, Mods = Mods };
}

public static class AppearanceImport
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly string[] Slots = ["MainHand", "OffHand", "Head", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "RFinger", "LFinger"];
    private static readonly byte[] SourceSlots = [1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 14];
    private static readonly string[] Customizations = ["Race", "Gender", "BodyType", "Height", "Clan", "Face", "Hairstyle", "Highlights", "SkinColor", "EyeColorRight", "HairColor", "HighlightsColor",
        "FacialFeature1", "FacialFeature2", "FacialFeature3", "FacialFeature4", "FacialFeature5", "FacialFeature6", "FacialFeature7", "LegacyTattoo", "TattooColor", "Eyebrows", "EyeColorLeft",
        "EyeShape", "SmallIris", "Nose", "Jaw", "Mouth", "Lipstick", "LipColor", "MuscleMass", "TailShape", "BustSize", "FacePaint", "FacePaintReversed", "FacePaintColor"];
    private static readonly string[] Parameters = ["SkinDiffuse", "MuscleTone", "LipDiffuse", "HairDiffuse", "HairHighlight", "LeftEye", "RightEye", "FeatureColor", "FacePaintUvMultiplier", "FacePaintUvOffset", "DecalColor", "LeftLimbalIntensity", "RightLimbalIntensity"];
    private static readonly string[] MaterialFields = ["DiffuseR", "DiffuseG", "DiffuseB", "SpecularR", "SpecularG", "SpecularB", "EmissiveR", "EmissiveG", "EmissiveB", "SpecularA", "Gloss", "Roughness", "Metalness", "Sheen", "SheenTint", "SheenAperture", "Exposure", "Anisotropy", "SphereMapMask"];

    public static ImportedAppearance Read(ReadOnlyMemory<byte> bytes, string fallbackName = "Imported design")
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Appearance exceeds the document limit.");
        if (bytes.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
        var index = 0; while (index < bytes.Length && char.IsWhiteSpace((char)bytes.Span[index])) index++;
        if (index < bytes.Length && bytes.Span[index] == '{') return Glamourer(bytes, fallbackName);
        return new(AppearanceState.Decode(bytes), fallbackName, string.Empty, [], []);
    }

    public static ImportedAppearance ReadClipboard(string text, IModelCharaSource? models = null, Func<byte, ItemModel, bool>? knownEquipment = null)
    {
        text = text.Trim();
        if (text.Length > MaxBytes * 2) throw new InvalidDataException("Clipboard appearance exceeds the document limit.");
        if (text.StartsWith('{')) return Read(Encoding.UTF8.GetBytes(text));
        var data = Convert.FromBase64String(text);
        if (data.Length == 0) throw new InvalidDataException("Clipboard appearance is empty.");
        if (data[0] == '{') return Read(data);
        if (data[0] is 1 or 2 or 4) return ReadLegacyClipboard(data, models, knownEquipment);
        var offset = data[0] switch { 3 or 6 => 1, 5 when data.Length > 95 && data[95] == 5 => 96, _ => 0 };
        if (offset == 0) throw new NotSupportedException("Unsupported Glamourer clipboard format.");
        using var source = new MemoryStream(data, offset, data.Length - offset);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream(); var buffer = new byte[8192]; int read;
        while ((read = gzip.Read(buffer)) != 0)
        {
            if (output.Length + read > MaxBytes) throw new InvalidDataException("Clipboard appearance exceeds the document limit.");
            output.Write(buffer, 0, read);
        }
        return Glamourer(output.ToArray(), "Imported design");
    }

    private static ImportedAppearance ReadLegacyClipboard(ReadOnlySpan<byte> data, IModelCharaSource? models, Func<byte, ItemModel, bool>? knownEquipment)
    {
        var version = data[0];
        var expectedSize = version switch { 1 => 86, 2 => 91, _ => 95 };
        if (data.Length != expectedSize) throw new InvalidDataException("Legacy Glamourer clipboard data has an invalid length.");
        var model = version == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data[91..]) : 0;
        var human = model == 0;
        if (model != 0)
        {
            if (models?.TryGetModelType(model, out var type) != true) throw new InvalidDataException("Legacy clipboard model is unavailable.");
            human = type == 1;
        }
        var apply = data[1];
        var raw = data.Slice(4, HumanCustomizationLayout.NativeByteCount);
        var customize = human ? HumanCustomization.Expand(raw) : raw.ToArray().ToImmutableArray();
        var customizeMask = (apply & 1) == 0 ? 0 : human ? HumanCustomization.AllFields : (1UL << HumanCustomizationLayout.RawRepresentationLength) - 1;
        var state = AppearanceState.CreateDraft().With(new CustomizationBody(model, human ? (byte)0 : (byte)1, customize, customizeMask));
        var selected = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        var warnings = ImmutableArray.CreateBuilder<string>();
        if (human)
        {
            var mainModel = BinaryPrimitives.ReadUInt16LittleEndian(data[30..]);
            var gauntlet = BinaryPrimitives.ReadUInt16LittleEndian(data[37..]);
            var gauntletVariant = BinaryPrimitives.ReadUInt16LittleEndian(data[39..]);
            var legacyFist = mainModel is > 1600 and < 1651 && data[41] == 0 && gauntletVariant != 0;
            var recoveredGauntlet = legacyFist && gauntletVariant <= byte.MaxValue
                && knownEquipment?.Invoke(4, new(gauntlet, 0, (byte)gauntletVariant)) == true;
            var slots = ImmutableArray.CreateBuilder<EquipmentSlot>(Slots.Length);
            for (byte slot = 0; slot < Slots.Length; slot++)
            {
                var weapon = slot < AppearanceModelEncoding.WeaponCount;
                var record = weapon ? data.Slice(30 + slot * 7, 7) : data.Slice(44 + (slot - 2) * 4, 4);
                var primary = BinaryPrimitives.ReadUInt16LittleEndian(record);
                var secondary = weapon ? BinaryPrimitives.ReadUInt16LittleEndian(record[2..]) : (ushort)0;
                var variant = record[weapon ? 4 : 2];
                var stain = record[weapon ? 6 : 3];
                var type = weapon
                    ? checked((byte)GameProfile1.Enums["FullEquipType"][slot == 0 ? "UnknownMainhand" : "UnknownOffhand"])
                    : (byte)Math.Min(slot - 1, 9);
                var flags = (byte)((selected & (1 << slot)) != 0 ? 3 : 0);
                if (slot == 1 && legacyFist)
                {
                    primary = (ushort)(mainModel + 50);
                    secondary = BinaryPrimitives.ReadUInt16LittleEndian(data[32..]);
                    variant = data[34];
                }
                if (slot == 4 && legacyFist)
                {
                    if (recoveredGauntlet) { primary = gauntlet; variant = (byte)gauntletVariant; stain = data[36]; }
                    else if (flags != 0) { warnings.Add("Legacy fist gauntlet unavailable; kept the stored hands slot"); }
                }
                slots.Add(new(slot, ItemIdentity.CustomModel(primary, secondary, variant, type), stain, 0, flags));
            }
            state = state.With(new EquipmentBody(slots.MoveToImmutable(), [], null));
        }
        else
        {
            warnings.Add("Legacy nonhuman equipment requires review");
        }
        var visibility = (byte)(((apply & 2) != 0 ? 1 : 0) | 2 | 8);
        var visibilityMask = (byte)1;
        if (version != 1)
        {
            var saved = data[90];
            visibility = (byte)((visibility & 1) | ((saved & 1) == 0 ? 2 : 0) | ((saved & 16) != 0 ? 4 : 0) | ((saved & 2) == 0 ? 8 : 0));
            visibilityMask |= (byte)(((apply & 4) != 0 ? 2 : 0) | ((apply & 16) != 0 ? 4 : 0) | ((apply & 8) != 0 ? 8 : 0));
        }
        else if ((apply & 28) != 0) warnings.Add("Legacy clipboard has no visibility values");
        if ((apply & 32) != 0) warnings.Add("Source design was write-protected");
        return new(state.With(new VisibilityBody(visibility, visibilityMask)), "Imported design", string.Empty, [], warnings.ToImmutable());
    }

    private static ImportedAppearance Glamourer(ReadOnlyMemory<byte> bytes, string fallbackName)
    {
        using var document = JsonDocument.Parse(bytes, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement; var version = Get(root, "FileVersion").GetInt32();
        if (version is < 1 or > 3) throw new NotSupportedException("Glamourer design file version is unavailable.");
        if (!new[] { "Customize", "Equipment", "Parameters", "Materials" }.Any(name => Get(root, name).ValueKind == JsonValueKind.Object))
            throw new InvalidDataException("Glamourer appearance data is absent.");
        var warnings = new HashSet<string>(StringComparer.Ordinal); var state = AppearanceState.CreateDraft();
        var customize = Get(root, "Customize"); var equipment = Get(root, "Equipment"); var rawCustomize = Text(customize, "Array");
        var model = Number(customize, "ModelId");
        if (rawCustomize.Length > 0)
        {
            var raw = Convert.FromBase64String(rawCustomize);
            if (raw.Length != HumanCustomizationLayout.RawRepresentationLength) throw new InvalidDataException("Nonhuman customization must contain 26 bytes.");
            state = state.With(new CustomizationBody(checked((uint)model), 1, raw.ToImmutableArray(), (1UL << HumanCustomizationLayout.RawRepresentationLength) - 1));
        }
        else
        {
            var current = state.Get<CustomizationBody>(ModuleId.Customization)!; var values = current.Values.ToArray(); ulong mask = 0;
            for (var index = 0; index < Customizations.Length; index++)
            {
                var entry = Get(customize, Customizations[index]); if (entry.ValueKind != JsonValueKind.Object) continue;
                values[index] = (byte)(checked((byte)Number(entry, "Value")) & HumanCustomization.ValueMask(index));
                if (Flag(entry, "Apply")) mask |= 1UL << index;
            }
            state = state.With(current with { ModelId = checked((uint)model), Values = values.ToImmutableArray(), ApplyMask = mask });
        }
        var slots = state.Get<EquipmentBody>(ModuleId.Equipment)!.Slots.ToArray();
        for (byte index = 0; index < Slots.Length; index++)
        {
            var entry = Get(equipment, Slots[index]); if (entry.ValueKind != JsonValueKind.Object) continue;
            var flags = (byte)((Flag(entry, "Apply") ? 1 : 0) | (Flag(entry, "ApplyStain") ? 2 : 0) | (Flag(entry, "Crest") ? 4 : 0) | (Flag(entry, "ApplyCrest") ? 8 : 0));
            if ((flags & 8) != 0 && index is < 1 or > 6) { warnings.Add("Unsupported crest slots"); flags &= 7; }
            var identity = Number(entry, "ItemId", ItemIdentity.Nothing(SourceSlots[index])); _ = ItemIdentity.Decode(identity);
            slots[index] = new(index, identity, checked((byte)Number(entry, "Stain")), checked((byte)Number(entry, "Stain2")), flags);
        }
        var bonus = ImmutableArray.CreateBuilder<BonusSlot>(); var bonuses = Get(root, "Bonus");
        foreach (var (name, slot) in new[] { ("Glasses", (byte)0), ("UnkSlot", (byte)1) })
        {
            var entry = Get(bonuses, name); if (entry.ValueKind != JsonValueKind.Object) continue;
            var identity = Number(entry, "BonusId"); if (identity <= ushort.MaxValue) identity = ItemIdentity.BonusItem((ushort)identity);
            _ = ItemIdentity.Decode(identity); bonus.Add(new(slot, identity, Flag(entry, "Apply")));
        }
        ImmutableArray<byte>? rawEquipment = null;
        if (Text(equipment, "Array") is { Length: > 0 } array)
        {
            var raw = Convert.FromBase64String(array);
            if (raw.Length == AppearanceModelEncoding.NonhumanByteCount) rawEquipment = raw.ToImmutableArray(); else warnings.Add("Truncated nonhuman equipment");
        }
        state = state.With(new EquipmentBody(slots.ToImmutableArray(), bonus.ToImmutable(), rawEquipment));
        byte visibility = 0, apply = 0;
        void Visibility(JsonElement container, string name, string value, int bit)
        {
            var entry = Get(container, name);
            if (Flag(entry, value)) visibility |= (byte)(1 << bit);
            if (Flag(entry, "Apply")) apply |= (byte)(1 << bit);
        }
        Visibility(customize, "Wetness", "Value", 0); Visibility(equipment, "Hat", "Show", 1); Visibility(equipment, "Visor", "IsToggled", 2);
        Visibility(equipment, "Weapon", "Show", 3); Visibility(equipment, "VieraEars", "Show", 4);
        state = state.With(new VisibilityBody(visibility, apply));
        var parameters = Get(root, "Parameters"); var existing = state.Get<ParametersBody>(ModuleId.Parameters)!;
        state = state.With(new ParametersBody(existing.Parameters.Select(parameter =>
        {
            var entry = Get(parameters, Parameters[parameter.Id]); var values = new float[parameter.Values.Length];
            string[] fields = values.Length > 1 ? ["Red", "Green", "Blue", "Alpha"] : [parameter.Id is 1 or 11 or 12 ? "Percentage" : "Value"];
            for (var index = 0; index < values.Length; index++) values[index] = Float(entry, fields[index]) ?? 0;
            if (parameter.Id == 2 && Get(entry, "Alpha").ValueKind == JsonValueKind.Undefined) values[3] = Float(Get(parameters, "LipOpacity"), "Percentage") ?? 0;
            return parameter with { Apply = Flag(entry, "Apply"), Values = values.ToImmutableArray() };
        }).ToImmutableArray()));
        var materials = Get(root, "Materials"); var rows = ImmutableArray.CreateBuilder<MaterialRow>();
        var addresses = new HashSet<uint>();
        if (materials.ValueKind == JsonValueKind.Object)
            foreach (var property in materials.EnumerateObject())
            {
                try
                {
                    var key = uint.Parse(property.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture); var entry = property.Value;
                    var mode = Get(entry, "Mode") is { ValueKind: JsonValueKind.Number } numeric ? checked((byte)numeric.GetInt32())
                        : Text(entry, "Mode", "Legacy") switch { "Legacy" => (byte)0, "Dawntrail" => (byte)1, _ => throw new InvalidDataException("Unknown material mode.") };
                    var flags = (byte)((Flag(entry, "Enabled") ? 1 : 0) | (Flag(entry, "Revert") ? 2 : 0));
                    uint mask = 0; var values = ImmutableArray.CreateBuilder<float>();
                    for (var index = 0; index < MaterialFields.Length; index++)
                    {
                        if (index >= 9 && (mode == 0 ? index > 10 : index < 11)) continue;
                        var value = Float(entry, MaterialFields[index]);
                        if (value is null && index < 9 && Get(entry, MaterialFields[index]).ValueKind == JsonValueKind.Undefined) value = 0;
                        if (value is null) continue;
                        mask |= 1u << index; values.Add(value.Value);
                    }
                    ushort? sphere = mode == 1 && Get(entry, "SphereMapIndex").ValueKind != JsonValueKind.Undefined ? checked((ushort)Number(entry, "SphereMapIndex")) : null;
                    if (sphere == ushort.MaxValue) sphere = null;
                    var row = new MaterialRow((byte)(key >> 24), (byte)(key >> 16), (byte)(key >> 8), (byte)key, flags, mode, mask, values.ToImmutable(), sphere);
                    _ = CanonicalCodec.EncodeBody(new MaterialsBody([row]));
                    if (addresses.Add(row.Address)) rows.Add(row); else warnings.Add("Duplicate material rows");
                }
                catch (Exception error) when (error is FormatException or OverflowException or InvalidOperationException or InvalidDataException or ArgumentException)
                { warnings.Add("Invalid material rows"); }
            }
        var materialRows = rows.ToImmutable();
        if (version == 1 && Get(root, "Identifier").ValueKind != JsonValueKind.Undefined)
            materialRows = MigrateLegacyMaterials(root, materialRows, warnings);
        state = state.With(new MaterialsBody(materialRows));
        if (parameters.ValueKind == JsonValueKind.Object)
            foreach (var parameter in parameters.EnumerateObject().Where(p => p.Name != "LipOpacity" && !Parameters.Contains(p.Name) && Flag(p.Value, "Apply")))
                warnings.Add("Parameter: " + parameter.Name);
        var mods = ReadModSettings(Get(root, "Mods"), version, warnings);
        var sourceId = Guid.TryParse(Text(root, "Identifier"), out var source) && source != Guid.Empty ? source : (Guid?)null;
        var links = ImmutableArray.CreateBuilder<DesignLink>();
        var linkData = Get(root, "Links");
        foreach (var (position, after) in new[] { ("Before", false), ("After", true) })
            if (Get(linkData, position) is { ValueKind: JsonValueKind.Array } list)
                foreach (var link in list.EnumerateArray())
                {
                    if (!Guid.TryParse(Text(link, "Design"), out var id) || id == Guid.Empty || id == sourceId)
                    { warnings.Add("Invalid design links"); continue; }
                    var conditions = Get(link, "Conditions");
                    var group = Get(conditions, "JobGroup");
                    var gearset = Get(conditions, "Gearset");
                    var fields = (DesignFields)(Number(link, "Type", (byte)DesignFields.All) & (byte)DesignFields.All);
                    links.Add(new(id, after, fields, Gearset: gearset.TryInt(0, 99), SourceJobGroup: group.TryInt(2, int.MaxValue)));
                }
        var policies = new DesignPolicies(Flag(root, "ForcedRedraw"), ReadMaterialSlots(Get(root, "ResetAdvancedDyes")),
            ReadMaterialSlots(Get(root, "RevertAdvancedDyes")), Flag(root, "ResetTemporarySettings"));
        var tags = Get(root, "Tags");
        var designName = Text(root, "Name", fallbackName); if (string.IsNullOrWhiteSpace(designName)) designName = fallbackName;
        return new(state, designName, Text(root, "FileSystemFolder"), tags.ValueKind == JsonValueKind.Array
            ? tags.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString() ?? string.Empty)
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray() : [],
            warnings.Order(StringComparer.Ordinal).ToImmutableArray())
        { SourceId = sourceId, Color = Text(root, "Color"), Links = links.ToImmutable(), Policies = policies, Mods = mods };
    }

    private static ImmutableArray<DesignModSettings> ReadModSettings(JsonElement list, int version, HashSet<string> warnings)
    {
        if (list.ValueKind != JsonValueKind.Array) return [];
        var mods = ImmutableArray.CreateBuilder<DesignModSettings>();
        static Guid Id(JsonElement element) => Guid.TryParse(Text(element, "Identifier"), out var id) ? id : Guid.Empty;
        foreach (var mod in list.EnumerateArray())
        {
            var name = Text(mod, "Name");
            var directory = Text(mod, "Directory");
            if (directory.Length == 0) { warnings.Add("Invalid associated mods"); continue; }
            var groupData = Get(mod, "Settings");
            var groups = ImmutableArray.CreateBuilder<DesignModGroup>();
            var state = DesignModState.Keep;
            if (version <= 2)
            {
                state = Flag(mod, "Remove") ? DesignModState.RemoveTemporary : Flag(mod, "Inherit") ? DesignModState.Inherited
                    : Get(mod, "Enabled").ValueKind switch { JsonValueKind.True => DesignModState.Enabled, JsonValueKind.False => DesignModState.Disabled, _ => DesignModState.Keep };
                if (groupData.ValueKind == JsonValueKind.Object)
                    foreach (var group in groupData.EnumerateObject())
                    {
                        var options = group.Value.ValueKind == JsonValueKind.Array ? group.Value.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String)
                            .Select(entry => new DesignOption(Guid.Empty, entry.GetString()!, DesignOptionState.Enabled)).ToImmutableArray() : [];
                        groups.Add(new(Guid.Empty, group.Name, options, true));
                    }
            }
            else
            {
                if (Enum.TryParse<DesignModState>(Text(mod, "State"), true, out var value) && Enum.IsDefined(value)) state = value;
                if (groupData.ValueKind == JsonValueKind.Array)
                    foreach (var group in groupData.EnumerateArray())
                    {
                        var options = Get(group, "Options");
                        groups.Add(new(Id(group), Text(group, "Name"), options.ValueKind == JsonValueKind.Array
                            ? options.EnumerateArray().Select(entry => new DesignOption(Id(entry), Text(entry, "Name"),
                                Enum.TryParse<DesignOptionState>(Text(entry, "State"), true, out var option) && Enum.IsDefined(option) ? option : DesignOptionState.Keep)).ToImmutableArray()
                            : [], Flag(group, "DisableAllUnknown")));
                    }
            }
            mods.Add(new(Guid.Empty, directory, name, state, Get(mod, "Priority").TryInt(int.MinValue, int.MaxValue), groups.ToImmutable()));
        }
        return mods.ToImmutable();
    }

    private static int? TryInt(this JsonElement value, int min, int max)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max ? number : null;

    private static ulong ReadMaterialSlots(JsonElement value) => (value.ValueKind switch
    {
        JsonValueKind.True => DesignPolicies.MaterialSlots,
        JsonValueKind.String when value.GetString() == "All" => DesignPolicies.MaterialSlots,
        JsonValueKind.Number => value.GetUInt64(),
        JsonValueKind.Object => (Number(value, "Human") & uint.MaxValue) | ((Number(value, "Mainhand") & 1) << 32) | ((Number(value, "Offhand") & 1) << 40),
        _ => 0UL,
    }) & DesignPolicies.MaterialSlots;

    private static ImmutableArray<MaterialRow> MigrateLegacyMaterials(JsonElement root, ImmutableArray<MaterialRow> rows, HashSet<string> warnings)
    {
        var legacy = rows.Where(row => row.Mode == 0).ToArray();
        if (legacy.Length == 0) return rows;
        static long? Timestamp(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var milliseconds)
            ? milliseconds : value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date) ? date.ToUnixTimeMilliseconds() : null;
        var created = Timestamp(Get(root, "CreationDate"));
        var edited = Timestamp(Get(root, "LastEdit"));
        var lastEdit = Math.Max(created ?? long.MinValue, edited ?? long.MinValue);
        var cutoff = new DateTimeOffset(2024, 8, 7, 16, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        static float Value(MaterialRow row, int field)
        {
            var bit = 1u << field;
            return (row.ValueMask & bit) == 0 ? float.NaN : row.Values[System.Numerics.BitOperations.PopCount(row.ValueMask & (bit - 1))];
        }
        var larger = legacy.Count(row => Value(row, 9) > Value(row, 10));
        var swap = lastEdit != long.MinValue && lastEdit <= cutoff || legacy.Any(row => Value(row, 10) < 0)
            || larger > 0 && legacy.Any(row => Value(row, 10) <= 0) || larger > legacy.Length / 2;
        if (!swap)
        {
            if (lastEdit != long.MinValue) return rows;
            warnings.Add("Legacy material order unknown; rows left unapplied");
            return rows.Select(row => row.Mode == 0 ? row with { Flags = (byte)(row.Flags & ~1) } : row).ToImmutableArray();
        }
        warnings.Add("Migrated legacy gloss and specular strength");
        return rows.Select(row =>
        {
            const uint specular = 1 << 9, gloss = 1 << 10;
            if (row.Mode != 0 || (row.ValueMask & (specular | gloss)) == 0) return row;
            var mask = row.ValueMask & ~(specular | gloss) | (row.ValueMask & specular) << 1 | (row.ValueMask & gloss) >> 1;
            var values = row.Values.Take(System.Numerics.BitOperations.PopCount(row.ValueMask & (specular - 1))).ToImmutableArray().ToBuilder();
            if ((mask & specular) != 0) values.Add(Math.Clamp(Value(row, 10), 0, (float)Half.MaxValue));
            if ((mask & gloss) != 0) values.Add(Math.Clamp(Value(row, 9), 0, (float)Half.MaxValue));
            return row with { ValueMask = mask, Values = values.ToImmutable() };
        }).ToImmutableArray();
    }

    private static JsonElement Get(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;
    private static string Text(JsonElement parent, string name, string fallback = "") => Get(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : fallback;
    private static bool Flag(JsonElement parent, string name) => Get(parent, name).ValueKind == JsonValueKind.True;
    private static ulong Number(JsonElement parent, string name, ulong fallback = 0) => Get(parent, name) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value ? value.GetUInt64() : fallback;
    private static float? Float(JsonElement parent, string name)
    {
        var value = Get(parent, name);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || value.ValueKind == JsonValueKind.String && value.GetString() == "NaN") return null;
        var number = value.GetSingle();
        return float.IsFinite(number) ? number : throw new InvalidDataException("Appearance value is not finite.");
    }
}
