using System.Collections.Immutable;
using System.Text.Json;
using LiteDB;

namespace Weave.Core.Import;

public sealed partial class PenumbraLibraryImporter
{
    private sealed record SourceOrganization(string? Folder = null, string? SortName = null, ImmutableArray<string> Tags = default, bool Favorite = false);

    private void ImportOrganization(string config, ImmutableArray<ModReference>.Builder references, IReadOnlyDictionary<string, ImportedMod> mods,
        ImmutableArray<string>.Builder warnings, CancellationToken token, int firstImported)
    {
        var records = new Dictionary<string, SourceOrganization>(Paths);
        var names = mods.Keys.ToHashSet(Paths);
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(config, "mod_data", name + ".json");
            if (!File.Exists(path)) continue;
            try
            {
                using var json = ModJson.Read(path, limits);
                var root = json.RootElement;
                var tags = ModJson.Array(ModJson.Get(root, "LocalTags")).Select(tag => tag.GetString() ?? string.Empty).ToImmutableArray();
                records[name] = new(ModJson.Text(root, "Folder"), ModJson.Text(root, "SortOrderName"), tags, ModJson.Bool(root, "Favorite"));
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or InvalidDataException)
            { warnings.Add($"{name}: local mod data unavailable: {error.Message}"); }
        }
        var sortOrder = Path.Combine(config, "sort_order.json");
        if (File.Exists(sortOrder))
        {
            try
            {
                using var json = ModJson.Read(sortOrder, limits);
                var data = ModJson.Get(json.RootElement, "Data");
                if (data.ValueKind == JsonValueKind.Object)
                    foreach (var entry in data.EnumerateObject())
                    {
                        if (!names.Contains(entry.Name) || entry.Value.ValueKind != JsonValueKind.String) continue;
                        var value = entry.Value.GetString()!.Replace('\\', '/');
                        var delimiter = value.LastIndexOf('/');
                        records[entry.Name] = (records.GetValueOrDefault(entry.Name) ?? new()) with
                        {
                            Folder = delimiter < 0 ? string.Empty : value[..delimiter],
                            SortName = value[(delimiter + 1)..],
                        };
                    }
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or InvalidDataException)
            { warnings.Add($"Sort order: {error.Message}"); }
        }
        var db = Path.Combine(config, "mod_data.db");
        if (File.Exists(db))
        {
            try
            {
                using var database = new LiteDatabase(new ConnectionString { Filename = db, ReadOnly = true });
                var rows = database.GetCollection("LocalModData");
                foreach (var row in rows.FindAll())
                {
                    token.ThrowIfCancellationRequested();
                    if (!row["_id"].IsString || !names.Contains(row["_id"].AsString)) continue;
                    var tags = row["LocalTags"].IsArray ? row["LocalTags"].AsArray.Where(tag => tag.IsString).Select(tag => tag.AsString).ToImmutableArray() : [];
                    records[row["_id"].AsString] = new(row["Folder"].IsString ? row["Folder"].AsString : null,
                        row["SortOrderName"].IsString ? row["SortOrderName"].AsString : null, tags,
                        row["Favorite"].IsBoolean && row["Favorite"].AsBoolean);
                }
            }
            catch (Exception error) when (error is IOException or LiteException or UnauthorizedAccessException)
            { warnings.Add($"Local mod database: {error.Message}"); }
        }
        var organization = records.ToDictionary(item => mods[item.Key].Id, item => item.Value);
        for (var index = firstImported; index < references.Count; index++)
        {
            var item = references[index];
            if (!organization.TryGetValue(item.Id, out var source)) continue;
            references[index] = item with
            {
                Folder = item.Folder.Length == 0 ? string.Join('/', (source.Folder ?? string.Empty).Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : item.Folder,
                SortName = item.SortName ?? (string.IsNullOrWhiteSpace(source.SortName) ? null : source.SortName),
                Favorite = item.Favorite || source.Favorite,
                Tags = item.Tags.AddRange(source.Tags.IsDefault ? [] : source.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
            };
        }
    }
}
