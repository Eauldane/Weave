using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CommonSync.Contracts;

namespace Weave.Core.Import;

internal sealed class TexToolsConverter(ImportLimits limits)
{
    private sealed record Asset(string? Path, ImmutableArray<MetadataEdit> Metadata);
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    internal string Convert(string staging, Guid id, string name, long remainingBudget, IProgress<ImportProgress>? progress, CancellationToken token)
    {
        string Find(string name)
        {
            var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(p).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (files.Length != 1) throw new InvalidDataException($"A TexTools archive requires one {name}.");
            ImportPath.EnsureInside(staging, files[0]); return files[0];
        }
        var manifest = Find("TTMPL.mpl"); var packedPath = Find("TTMPD.mpd");
        if (new FileInfo(manifest).Length > limits.MaxJsonBytes) throw new InvalidDataException("TexTools manifest exceeds the JSON limit.");
        var raw = File.ReadAllText(manifest, new UTF8Encoding(false, true));
        JsonElement pack = default; JsonElement[]? legacy = null;
        try { using var json = JsonDocument.Parse(raw, JsonOptions); pack = json.RootElement.Clone(); }
        catch (JsonException)
        {
            legacy = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line)).Select(line =>
            {
                using var json = JsonDocument.Parse(line, JsonOptions); return json.RootElement.Clone();
            }).ToArray();
        }
        if (pack.ValueKind != JsonValueKind.Undefined && Get(pack, "FullPath").ValueKind != JsonValueKind.Undefined) legacy = [pack];
        if (legacy is null && pack.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid TexTools manifest.");
        if (legacy is null)
        {
            ValidateKeys(pack);
            if (Get(pack, "TTMPVersion").ValueKind == JsonValueKind.Undefined && Get(pack, "SimpleModsList").ValueKind == JsonValueKind.Undefined && Get(pack, "ModPackPages").ValueKind == JsonValueKind.Undefined)
                throw new InvalidDataException("TexTools manifest has no mod list.");
        }
        else foreach (var item in legacy) ValidateKeys(item);
        var destination = ImportPath.Child(staging, ".weave-converted-" + id.ToString("N")); Directory.CreateDirectory(destination);
        var assets = ImportPath.Child(destination, "assets"); Directory.CreateDirectory(assets);
        using var packed = File.OpenRead(packedPath); var reader = new SqPackEntryReader(packed, limits);
        var cache = new Dictionary<(long Offset, long Size, string Extension), Asset>();
        long decodedBytes = 0; var references = 0;
        ModData ReadData(IEnumerable<JsonElement> entries)
        {
            var files = new Dictionary<string, LocalRedirect>(StringComparer.Ordinal); var metadata = new Dictionary<string, MetadataEdit>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (++references > limits.MaxFiles) throw new InvalidDataException("TexTools manifest exceeds the entry-count limit.");
                var path = Text(entry, "FullPath"); if (path.Length == 0) continue;
                path = ModJson.GamePath(path); var extension = Path.GetExtension(path); var offset = Integer(entry, "ModOffset"); var size = Integer(entry, "ModSize");
                var key = (offset, size, extension);
                if (!cache.TryGetValue(key, out var asset))
                {
                    var target = ImportPath.Child(assets, cache.Count.ToString("D8", CultureInfo.InvariantCulture) + extension);
                    long length;
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                        length = reader.Extract(offset, size, output, token, Math.Max(0, remainingBudget - decodedBytes));
                    decodedBytes = checked(decodedBytes + length);
                    if (extension is ".meta" or ".rgsp")
                    {
                        if (length > limits.MaxJsonBytes) throw new InvalidDataException("TexTools metadata exceeds the import limit.");
                        var data = File.ReadAllBytes(target);
                        var edits = extension == ".meta" ? TexToolsMetadata.ReadMeta(data) : TexToolsMetadata.ReadRgsp(data);
                        asset = new(null, edits); ImportPath.EnsureInside(destination, target); File.Delete(target);
                    }
                    else asset = new(target, []);
                    cache.Add(key, asset); progress?.Report(new("Converting", cache.Count, decodedBytes, path));
                }
                if (asset.Path is not null) files[path] = new(path, LocalRedirectKind.SourceFile, asset.Path);
                foreach (var edit in asset.Metadata) metadata.TryAdd(CanonicalCodec.MetadataKey(edit), edit);
            }
            return new(files.Values.ToImmutableArray(), metadata.Values.ToImmutableArray());
        }
        var data = ReadData(legacy ?? Items(Get(pack, "SimpleModsList")));
        var groups = ImmutableArray.CreateBuilder<ModGroup>(); var groupNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in Items(Get(pack, "ModPackPages")))
        foreach (var group in Items(Get(page, "ModGroups")))
        {
            var options = Items(Get(group, "OptionList")).ToArray(); if (options.Length == 0) continue;
            var selection = Get(group, "SelectionType");
            var type = selection.ValueKind switch
            {
                JsonValueKind.String => selection.GetString()?.ToLowerInvariant() switch { "single" => GroupType.Single, "multi" => GroupType.Multi, _ => throw new InvalidDataException("Invalid TexTools group type.") },
                JsonValueKind.Number => selection.GetInt32() switch { 0 => GroupType.Single, 1 => GroupType.Multi, _ => throw new InvalidDataException("Invalid TexTools group type.") },
                JsonValueKind.Undefined => GroupType.Single,
                _ => throw new InvalidDataException("Invalid TexTools group type."),
            };
            var chunks = type == GroupType.Multi ? (options.Length + 31) / 32 : 1;
            for (var chunk = 0; chunk < chunks; chunk++)
            {
                var groupId = ModJson.StableId(id, "group:" + groups.Count); var imported = ImmutableArray.CreateBuilder<ModOption>(); ulong defaults = 0;
                var offset = type == GroupType.Multi ? chunk * 32 : 0; var length = type == GroupType.Multi ? Math.Min(32, options.Length - offset) : options.Length;
                for (var i = 0; i < length; i++)
                {
                    var option = options[offset + i]; var optionId = ModJson.StableId(groupId, "option:" + i);
                    imported.Add(new(optionId, Text(option, "Name", $"Option {offset + i + 1}"), ReadData(Items(Get(option, "ModsJsons"))), i,
                        Description: Text(option, "Description")));
                    if (Get(option, "IsChecked").ValueKind == JsonValueKind.True) defaults = type == GroupType.Single ? (ulong)i : defaults | (1UL << i);
                }
                var baseName = Text(group, "GroupName", $"Group {groups.Count + 1}"); if (chunks != 1) baseName += $", Part {chunk + 1}";
                var groupName = baseName; var suffix = 2; while (!groupNames.Add(groupName)) groupName = $"{baseName} ({suffix++})";
                groups.Add(new(groupId, groupName, type, groups.Count, defaults, imported.ToImmutable(), [], Description: Text(group, "Description")));
            }
        }
        token.ThrowIfCancellationRequested();
        var definition = new ModDefinition(id, legacy is null ? Text(pack, "Name", name) : name, data, groups.ToImmutable());
        var mod = new ImportedMod(id, destination, definition, new(Text(pack, "Author"), Text(pack, "Version"), Text(pack, "Description"), Text(pack, "Url")));
        TexToolsModWriter.Write(mod);
        packed.Dispose(); ImportPath.EnsureInside(staging, manifest); ImportPath.EnsureInside(staging, packedPath); File.Delete(manifest); File.Delete(packedPath);
        return destination;
    }

    private static JsonElement Get(JsonElement value, string property)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject()) if (field.Name.Equals(property, StringComparison.OrdinalIgnoreCase)) return field.Value;
        return default;
    }
    private static string Text(JsonElement value, string property, string fallback = "")
    {
        var field = Get(value, property); return field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? fallback : field.GetString()!;
    }
    private static long Integer(JsonElement value, string property)
    {
        var field = Get(value, property); return field.ValueKind switch
        {
            JsonValueKind.Undefined => 0, JsonValueKind.String => long.Parse(field.GetString()!, CultureInfo.InvariantCulture), _ => field.GetInt64(),
        };
    }
    private static IEnumerable<JsonElement> Items(JsonElement value) => ModJson.Array(value);
    private static void ValidateKeys(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw new InvalidDataException($"Duplicate TexTools property {field.Name}.");
                ValidateKeys(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) ValidateKeys(item);
    }
}
