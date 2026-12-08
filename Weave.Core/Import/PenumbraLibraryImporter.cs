using System.Collections.Immutable;
using System.Text.Json;

namespace Weave.Core.Import;

public sealed record PenumbraImportResult(LibraryState Library, ImmutableArray<ImportedMod> Mods,
    int AddedMods, int AddedCollections, ImmutableArray<string> Warnings);

public sealed partial class PenumbraLibraryImporter(ModImporter importer, ImportLimits? limits = null,
    Func<byte, IEnumerable<(uint Id, string Name)>>? npcNames = null)
{
    private readonly ImportLimits limits = limits ?? new();
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private sealed record SourceCollection(string Id, string Name, ModCollection Collection, ImmutableArray<string> Parents);
    private static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public string ReadModDirectory(string configDirectory)
    {
        configDirectory = FullPath(configDirectory);
        var path = Path.Combine(configDirectory, "config", "penumbra.json");
        if (!File.Exists(path)) path = configDirectory + ".json";
        using var json = ModJson.Read(path, limits);
        var directory = ModJson.Text(json.RootElement, "ModDirectory");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("Penumbra's mod folder is not configured. Select the mod folder manually.");
        return FullPath(directory);
    }

    public PenumbraImportResult Import(string modDirectory, string configDirectory, LibraryState library,
        IReadOnlyDictionary<Guid, ImportedMod> loaded, IProgress<ImportProgress>? progress = null, CancellationToken token = default, bool importAssignments = true)
    {
        var installed = new List<ModReference>();
        try { return ImportCore(modDirectory, configDirectory, library, loaded, installed, progress, token, importAssignments); }
        catch
        {
            foreach (var reference in installed) importer.DeleteUninstalledMod(reference);
            throw;
        }
    }

    private PenumbraImportResult ImportCore(string modDirectory, string configDirectory, LibraryState library,
        IReadOnlyDictionary<Guid, ImportedMod> loaded, List<ModReference> installed, IProgress<ImportProgress>? progress, CancellationToken token, bool importAssignments)
    {
        token.ThrowIfCancellationRequested();
        modDirectory = FullPath(modDirectory);
        configDirectory = FullPath(configDirectory);
        var collectionDirectory = Path.Combine(configDirectory, "collections");
        if (!Directory.Exists(collectionDirectory)) throw new DirectoryNotFoundException("Penumbra's collections folder was not found. Select its plugin configuration folder.");
        if (Directory.EnumerateFiles(modDirectory).Any(IsMeta))
            throw new InvalidDataException("Select Penumbra's mod library folder, containing the individual mod folders.");
        var warnings = ImmutableArray.CreateBuilder<string>();
        var references = library.Mods.ToBuilder();
        var existing = library.Mods.Where(reference => reference.ImportSourceDirectory is not null && reference.ArchiveDirectory is not null)
            .ToLookup(reference => FullPath(reference.ImportSourceDirectory!), Paths);
        var mods = new Dictionary<string, ImportedMod>(Paths);
        var directories = Directory.EnumerateDirectories(modDirectory).Order(Paths).ToArray();
        for (var index = 0; index < directories.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var directory = directories[index];
            var name = Path.GetFileName(directory);
            progress?.Report(new("Importing mods", index, 0, name) { TotalFiles = directories.Length });
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.Hidden) != 0 || !Directory.EnumerateFiles(directory).Any(IsMeta)) continue;
                var reference = existing[FullPath(directory)].FirstOrDefault();
                ImportedMod mod;
                if (reference is not null)
                    mod = loaded.TryGetValue(reference.Id, out var current) ? current : importer.ReadInstalledMod(reference);
                else
                {
                    mod = importer.InstallFolder(directory, token: token, deduplicate: library.DeduplicateOnImport);
                    var copy = new ModReference(mod.Id, mod.Directory)
                    {
                        ArchiveDirectory = mod.ArchiveDirectory, ImportSourceDirectory = FullPath(directory),
                    };
                    installed.Add(copy);
                    references.Add(copy);
                }
                mods.Add(name, mod);
                if (!mod.MissingFiles.IsEmpty) warnings.Add($"{name}: {mod.MissingFiles.Length} missing source files. Review Missing files on the mod.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { warnings.Add($"{Path.GetFileName(directory)}: {exception.Message}"); }
        }
        progress?.Report(new("Importing collections", 0, 0, string.Empty));
        var names = library.Collections.Select(collection => collection.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = new List<SourceCollection>();
        foreach (var file in Directory.EnumerateFiles(collectionDirectory, "*.json").Order(Paths))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var json = ModJson.Read(file, limits);
                var root = json.RootElement;
                var version = ModJson.Int(root, "Version");
                if (version is < 0 or > 2) throw new NotSupportedException($"Unsupported Penumbra collection format {version}.");
                var name = ModJson.Text(root, "Name");
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("Collection name is missing.");
                var id = ModJson.Text(root, "Id");
                if (version == 2 && (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)) throw new InvalidDataException("Collection ID is invalid.");
                if (Guid.TryParse(id, out var sourceId)) id = sourceId.ToString();
                if (id.Length != 0 && sources.Any(source => source.Id == id)) throw new InvalidDataException("Duplicate collection ID.");
                progress?.Report(new("Reading collections", sources.Count, 0, name));
                var settings = ImmutableDictionary.CreateBuilder<Guid, ModSettings>();
                var saved = ModJson.Get(root, "Settings");
                if (saved.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    foreach (var property in saved.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Null) continue;
                        if (version == 0 && IsLegacyDefault(property.Value)) continue;
                        if (!mods.TryGetValue(property.Name, out var mod)) { warnings.Add($"{name} / {property.Name}: mod unavailable; settings not imported."); continue; }
                        settings.Add(mod.Id, ReadSettings(property.Value, mod.Definition, name, warnings));
                    }
                var parents = ModJson.Array(ModJson.Get(root, "Inheritance")).Select(parent => parent.GetString()
                    ?? throw new InvalidDataException("Inherited collection is invalid.")).ToImmutableArray();
                var importedName = name;
                if (names.Contains(importedName)) importedName = name + " (Penumbra)";
                for (var suffix = 2; names.Contains(importedName); suffix++) importedName = $"{name} (Penumbra {suffix})";
                names.Add(importedName);
                sources.Add(new(id, name, ModCollection.Create(importedName) with { Mods = settings.ToImmutable() }, parents));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { warnings.Add($"{Path.GetFileName(file)}: collection not imported: {exception.Message}"); }
        }
        if (sources.Count == 0) throw new InvalidDataException("No readable Penumbra collections were found. " + string.Join(" ", warnings));
        var collections = ImmutableArray.CreateBuilder<ModCollection>();
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            var parents = ImmutableArray.CreateBuilder<Guid>();
            foreach (var value in source.Parents)
            {
                var key = Guid.TryParse(value, out var guid) ? guid.ToString() : value;
                var parent = sources.FirstOrDefault(candidate => candidate.Id.Length != 0 && candidate.Id == key)
                    ?? sources.FirstOrDefault(candidate => candidate.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
                if (parent is null) { warnings.Add($"{source.Name}: inherited collection {value} unavailable."); continue; }
                if (!parents.Contains(parent.Collection.Id)) parents.Add(parent.Collection.Id);
            }
            collections.Add(source.Collection with { Parents = parents.ToImmutable() });
        }
        ImportOrganization(configDirectory, references, mods, warnings, token, library.Mods.Length);
        var result = library with { Mods = references.ToImmutable(), Collections = library.Collections.AddRange(collections), SelectedCollection = collections[0].Id };
        foreach (var collection in collections) result.GetInheritance(collection);
        if (importAssignments) result = ImportAssignments(configDirectory, sources, result, warnings, token);
        token.ThrowIfCancellationRequested();
        return new(result, mods.Values.ToImmutableArray(), references.Count - library.Mods.Length, collections.Count, warnings.ToImmutable());
    }

    private static bool IsMeta(string path) => Path.GetFileName(path).Equals("meta.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyDefault(JsonElement saved)
    {
        var settings = ModJson.Get(saved, "Settings");
        return ModJson.Bool(saved, "Enabled") && ModJson.Int(saved, "Priority") == 0
            && (settings.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined || settings.EnumerateObject().All(entry => ModJson.Number(entry.Value) == 0));
    }

    private static ModSettings ReadSettings(JsonElement saved, ModDefinition mod, string collection, ImmutableArray<string>.Builder warnings)
    {
        var selections = ImmutableDictionary.CreateBuilder<Guid, ulong>();
        var values = ModJson.Get(saved, "Settings");
        if (values.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            foreach (var value in values.EnumerateObject())
            {
                var groups = mod.Groups.Where(group => group.Name == value.Name).ToArray();
                if (groups.Length == 0) { warnings.Add($"{collection} / {mod.Name}: option group {value.Name} unavailable."); continue; }
                var selection = ModJson.Number(value.Value);
                foreach (var group in groups)
                {
                    var fixedSelection = group.Type switch
                    {
                        GroupType.Single => group.Options.Length == 0 ? 0 : Math.Min(selection, (ulong)group.Options.Length - 1),
                        GroupType.Combining => Math.Min(selection, (ulong)group.Combinations.Length - 1),
                        _ => selection & ((1UL << group.Options.Length) - 1),
                    };
                    selections.Add(group.Id, fixedSelection);
                    if (fixedSelection != selection) warnings.Add($"{collection} / {mod.Name} / {group.Name}: stale selection adjusted as in Penumbra.");
                }
            }
        return new(ModJson.Bool(saved, "Enabled"), ModJson.Int(saved, "Priority"), selections.ToImmutable());
    }
}
