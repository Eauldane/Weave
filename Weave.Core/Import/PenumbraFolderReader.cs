using System.Collections.Immutable;
using System.Text.Json;
using CommonSync.Contracts;

namespace Weave.Core.Import;

public sealed class PenumbraFolderReader(ImportLimits? limits = null, bool requireAssets = true)
{
    private readonly ImportLimits limits = limits ?? new();

    public ImportedMod Read(string directory, Guid? assignedId = null)
        => Read(directory, assignedId, null);

    internal ImportedMod Read(string directory, Guid? assignedId, ICollection<string>? documents)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var metas = Directory.EnumerateFiles(directory).Where(p => Path.GetFileName(p).Equals("meta.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (metas.Length != 1) throw new InvalidDataException("A mod directory requires one meta.json.");
        documents?.Add(metas[0]);
        ImportPath.RejectLinks(directory, metas[0]);
        using var meta = ModJson.Read(metas[0], limits); var root = meta.RootElement;
        var version = ModJson.Int(root, "FileVersion", 1);
        if (version is < 1 or > 4) throw new NotSupportedException($"Unsupported Penumbra file version {version}.");
        var name = ModJson.Text(root, "Name");
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("A mod requires a name.");
        foreach (var feature in ModJson.Array(ModJson.Get(root, "RequiredFeatures")))
            if (feature.GetString() is not ("Atch" or "Shp" or "Atr" or "Layout")) throw new NotSupportedException($"Unsupported required mod feature {feature}.");
        var id = assignedId ?? (Guid.TryParse(ModJson.Text(root, "Identifier"), out var sourceId) && sourceId != Guid.Empty
            ? sourceId : ModJson.StableId(Guid.Empty, directory));
        ModData data;
        var missing = ImmutableArray.CreateBuilder<string>();
        var groups = ImmutableArray.CreateBuilder<ModGroup>();
        if (version >= 4)
        {
            data = ReadData(ModJson.Get(root, "DefaultData"), directory, missing);
            foreach (var group in ModJson.Array(ModJson.Get(root, "Groups"))) groups.Add(ReadGroup(group, directory, id, groups.Count, missing));
        }
        else
        {
            var defaultPath = Path.Combine(directory, "default_mod.json");
            if (File.Exists(defaultPath))
            {
                documents?.Add(defaultPath);
                ImportPath.RejectLinks(directory, defaultPath); using var defaults = ModJson.Read(defaultPath, limits);
                data = ReadData(defaults.RootElement, directory, missing);
            }
            else data = ModData.Empty;
            foreach (var file in Directory.EnumerateFiles(directory, "group_*.json").OrderBy(GroupIndex).ThenBy(Path.GetFileName, StringComparer.Ordinal))
            {
                documents?.Add(file);
                ImportPath.RejectLinks(directory, file); using var group = ModJson.Read(file, limits);
                groups.Add(ReadGroup(group.RootElement, directory, id, groups.Count, missing));
            }
        }
        var definition = new ModDefinition(id, name, data, groups.ToImmutable());
        ValidateReferences(definition);
        return new(id, directory, definition, new(ModJson.Text(root, "Author"), ModJson.Text(root, "Version"), ModJson.Text(root, "Description"), ModJson.Text(root, "Website")))
        { MissingFiles = missing.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToImmutableArray() };
    }

    private ModData ReadData(JsonElement obj, string root, ImmutableArray<string>.Builder missing)
    {
        if (obj.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return ModData.Empty;
        if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a mod data container.");
        var files = new Dictionary<string, LocalRedirect>(StringComparer.Ordinal);
        var fileMap = ModJson.Get(obj, "Files");
        if (fileMap.ValueKind == JsonValueKind.Object)
            foreach (var property in fileMap.EnumerateObject())
            {
                var key = ModJson.GamePath(property.Name); var path = ImportPath.Child(root, property.Value.GetString()!);
                if (!File.Exists(path))
                {
                    if (requireAssets) throw new FileNotFoundException($"A referenced mod asset is absent: {path}", path);
                    missing.Add(path);
                }
                ImportPath.RejectLinks(root, path, allowMissing: !requireAssets);
                files.TryAdd(key, new(key, LocalRedirectKind.SourceFile, path));
            }
        else if (fileMap.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) throw new InvalidDataException("Files must be a path dictionary.");
        var swaps = ModJson.Get(obj, "FileSwaps");
        if (swaps.ValueKind == JsonValueKind.Object)
            foreach (var property in swaps.EnumerateObject())
            {
                var key = ModJson.GamePath(property.Name); files.TryAdd(key, new(key, LocalRedirectKind.GamePathSwap, ModJson.GamePath(property.Value.GetString()!)));
            }
        else if (swaps.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) throw new InvalidDataException("FileSwaps must be a path dictionary.");
        return new(files.Values.ToImmutableArray(), PenumbraMetadataJson.Read(ModJson.Get(obj, "Manipulations")));
    }

    internal static GroupType ReadGroupType(JsonElement typeElement)
    {
        return typeElement.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => GroupType.Single,
            JsonValueKind.Number => typeElement.GetInt32() switch { 0 => GroupType.Single, 1 => GroupType.Multi, 2 => GroupType.Imc, 3 => GroupType.Combining, _ => throw new NotSupportedException("Unknown option group type.") },
            _ => typeElement.GetString() switch { "Single" => GroupType.Single, "Multi" => GroupType.Multi, "Combining" => GroupType.Combining, "Imc" => GroupType.Imc, _ => throw new NotSupportedException($"Unknown option group type {typeElement}.") },
        };
    }

    private ModGroup ReadGroup(JsonElement obj, string root, Guid mod, int index, ImmutableArray<string>.Builder missing)
    {
        var type = ReadGroupType(ModJson.Get(obj, "Type"));
        var id = Id(obj, mod, "group:" + index);
        var options = ImmutableArray.CreateBuilder<ModOption>();
        foreach (var option in ModJson.Array(ModJson.Get(obj, "Options")))
        {
            var attribute = checked((ushort)ModJson.UInt(option, "AttributeMask"));
            if (attribute > 1023) throw new InvalidDataException("IMC attributes exceed ten bits.");
            options.Add(new(Id(option, id, "option:" + options.Count), ModJson.Text(option, "Name"),
                type is GroupType.Single or GroupType.Multi ? ReadData(option, root, missing) : ModData.Empty,
                ModJson.Int(option, "Priority"), Condition(ModJson.Get(option, "Condition")), attribute, ModJson.Bool(option, "IsDisableSubMod"),
                ModJson.Text(option, "Description")));
        }
        var combinations = type == GroupType.Combining ? ModJson.Array(ModJson.Get(obj, "Containers")).Select(c => ReadData(c, root, missing)).ToImmutableArray() : [];
        if (type == GroupType.Combining && (options.Count > 8 || combinations.Length != 1 << options.Count))
            throw new InvalidDataException("A combining group requires its complete power set.");
        if (type is GroupType.Multi or GroupType.Imc && options.Count > 32) throw new InvalidDataException("A bitmask group exceeds 32 options.");
        var identifier = type == GroupType.Imc ? PenumbraMetadataJson.ReadImcKey(ModJson.Get(obj, "Identifier")) : (ImcKey?)null;
        var entry = type == GroupType.Imc ? PenumbraMetadataJson.ReadImcValue(ModJson.Get(obj, "DefaultEntry")) : default;
        if (type == GroupType.Imc && entry.MaterialId == 0) throw new InvalidDataException("An IMC option group requires a material entry.");
        return new(id, ModJson.Text(obj, "Name"), type, ModJson.Int(obj, "Priority"), ModJson.UInt(obj, "DefaultSettings"), options.ToImmutable(), combinations,
            Condition(ModJson.Get(obj, "Condition")), identifier, entry, ModJson.Bool(obj, "AllVariants"), ModJson.Bool(obj, "OnlyAttributes"), options.Any(o => o.IsDisable),
            ModJson.Text(obj, "Description"));
    }

    private static SelectionCondition? Condition(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        return ModJson.Text(value, "Type") switch
        {
            "True" => new ConstantCondition(true), "False" => new ConstantCondition(false),
            "Setting" => Guid.TryParse(ModJson.Text(value, "Setting"), out var id) && id != Guid.Empty ? new OptionCondition(id) : throw new InvalidDataException("A setting condition requires an option ID."),
            "Not" => new NotCondition(Condition(ModJson.Get(value, "Condition")) ?? throw new InvalidDataException("A negation requires a condition.")),
            "And" => new AllCondition(ModJson.Array(ModJson.Get(value, "Conditions")).Select(v => Condition(v) ?? throw new InvalidDataException("Null condition.")).ToImmutableArray()),
            "Or" => new AnyCondition(ModJson.Array(ModJson.Get(value, "Conditions")).Select(v => Condition(v) ?? throw new InvalidDataException("Null condition.")).ToImmutableArray()),
            _ => throw new NotSupportedException($"Unknown option condition {ModJson.Text(value, "Type")}.")
        };
    }
    private static Guid Id(JsonElement obj, Guid owner, string fallback)
    {
        var text = ModJson.Text(obj, "Id");
        if (text.Length == 0) return ModJson.StableId(owner, fallback);
        if (!Guid.TryParse(text, out var id)) throw new InvalidDataException("Invalid option or group ID.");
        return id == Guid.Empty ? ModJson.StableId(owner, fallback) : id;
    }
    private static int GroupIndex(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file).AsSpan(); var part = name[6..]; var end = part.IndexOf('_');
        return int.TryParse(end < 0 ? part : part[..end], out var index) ? index : int.MaxValue;
    }
    private static IEnumerable<Guid> References(SelectionCondition? condition) => condition switch
    {
        OptionCondition c => [c.OptionId], NotCondition c => References(c.Child),
        AllCondition c => c.Children.SelectMany(References), AnyCondition c => c.Children.SelectMany(References), _ => [],
    };
    private static void ValidateReferences(ModDefinition mod)
    {
        var ids = new HashSet<Guid>(); var options = new HashSet<Guid>();
        foreach (var group in mod.Groups)
        {
            if (!ids.Add(group.Id)) throw new InvalidDataException("Duplicate group ID.");
            foreach (var option in group.Options)
                if (!ids.Add(option.Id) || !options.Add(option.Id)) throw new InvalidDataException("Duplicate option ID.");
        }
        foreach (var group in mod.Groups)
            foreach (var reference in References(group.Condition).Concat(group.Options.SelectMany(o => References(o.Condition))))
                if (!options.Contains(reference)) throw new InvalidDataException("An option condition references an absent option.");
    }
}
