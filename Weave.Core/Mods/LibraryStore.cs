using System.Collections.Immutable;
using System.Text.Json;
using CommonSync.Contracts;
using Weave.Core.Import;

namespace Weave.Core;

public sealed class LibraryStore(string directory)
{
    private sealed record StoredCollection(Guid Id, string Name, Dictionary<Guid, ModSettings> Mods, LocalRedirect[] Files, byte[] Metadata, Guid[]? Parents = null);
    private sealed record StoredLibrary(int Version, ModReference[] Mods, StoredCollection[] Collections, Guid SelectedCollection,
        DefaultCollectionAssignment? DefaultAssignment = null, CollectionRule[]? Assignments = null, DesignRule[]? DesignRules = null,
        Guid? InterfaceCollection = null, CollectionOwnership? Ownership = null, ScreenCollectionPolicy? Screens = null,
        string? ModStorageDirectory = null, string[]? ModFolderTabs = null, string[]? ModFolders = null, string[]? ModOrder = null,
        ModReference[]? PendingModUninstalls = null, bool? DeduplicateOnImport = null);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string FilePath { get; } = Path.GetFullPath(Path.Combine(directory, "library.json"));
    private const int MaxBytes = 64 * 1024 * 1024;

    public LibraryState Load()
    {
        if (!File.Exists(FilePath)) return LibraryState.Create();
        using var stream = File.OpenRead(FilePath);
        if (stream.Length > MaxBytes) throw new InvalidDataException("Library exceeds the size limit.");
        var stored = JsonSerializer.Deserialize<StoredLibrary>(stream, Json) ?? throw new InvalidDataException("Library is empty.");
        if (stored.Version is not (1 or 2)) throw new InvalidDataException("Unsupported library version.");
        if (stored.Mods is null || stored.Collections is null) throw new InvalidDataException("Library contents are missing.");
        var collections = stored.Collections.Select(c =>
        {
            if (c is null || c.Files is null || c.Metadata is null || c.Mods is null) throw new InvalidDataException("Collection contents are missing.");
            var metadata = (MetadataBody)CanonicalCodec.DecodeBody(ModuleId.Metadata, c.Metadata);
            var parents = stored.Version == 1 ? [] : c.Parents ?? throw new InvalidDataException("Collection inheritance is missing.");
            return new ModCollection(c.Id, c.Name, c.Mods.ToImmutableDictionary(), new(c.Files.ToImmutableArray(), metadata.Edits))
            { Parents = parents.ToImmutableArray() };
        }).ToImmutableArray();
        var state = new LibraryState(stored.Mods.ToImmutableArray(), collections, stored.SelectedCollection)
        { DefaultAssignment = stored.DefaultAssignment, InterfaceCollection = stored.InterfaceCollection, Ownership = stored.Ownership ?? new(), Screens = stored.Screens ?? new(),
            Assignments = (stored.Assignments ?? []).ToImmutableArray(), DesignRules = (stored.DesignRules ?? []).ToImmutableArray(),
            ModStorageDirectory = stored.ModStorageDirectory, ModFolderTabs = (stored.ModFolderTabs ?? []).ToImmutableArray(),
            ModFolders = (stored.ModFolders ?? []).ToImmutableArray(), ModOrder = (stored.ModOrder ?? []).ToImmutableArray(),
            PendingModUninstalls = (stored.PendingModUninstalls ?? []).Where(mod => mod is null || mod.ArchiveDirectory is not null).ToImmutableArray(),
            DeduplicateOnImport = stored.DeduplicateOnImport ?? true };
        Validate(state);
        return state;
    }

    public void Save(LibraryState state)
    {
        Validate(state);
        var stored = new StoredLibrary(2, state.Mods.ToArray(), state.Collections.Select(c => new StoredCollection(c.Id, c.Name,
            c.Mods.ToDictionary(), c.Overrides.Files.ToArray(), CanonicalCodec.EncodeBody(new MetadataBody(c.Overrides.Metadata)), c.Parents.ToArray())).ToArray(),
            state.SelectedCollection, state.DefaultAssignment, state.Assignments.ToArray(), state.DesignRules.ToArray(), state.InterfaceCollection,
            state.Ownership, state.Screens, state.ModStorageDirectory, state.ModFolderTabs.ToArray(),
            state.ModFolders.ToArray(), state.ModOrder.ToArray(), state.PendingModUninstalls.ToArray(), state.DeduplicateOnImport);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(stored, Json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Library exceeds the size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes); stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void Validate(LibraryState state)
    {
        if (state.Mods.IsDefault || state.Collections.IsDefaultOrEmpty) throw new InvalidDataException("Library requires a collection.");
        if (state.ModStorageDirectory is { } storage && !Path.IsPathFullyQualified(storage))
            throw new InvalidDataException("Mod storage path must be absolute.");
        foreach (var entries in new[] { state.ModFolderTabs, state.ModFolders, state.ModOrder })
            if (entries.IsDefault || entries.Any(string.IsNullOrWhiteSpace)
                || entries.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
                throw new InvalidDataException("Invalid mod organization.");
        if (state.PendingModUninstalls.IsDefault || state.PendingModUninstalls.Any(mod => mod is null
            || !ModImporter.IsValidUninstallReference(mod)))
            throw new InvalidDataException("Invalid pending mod uninstall.");
        var ids = new HashSet<Guid>();
        foreach (var mod in state.Mods)
        {
            if (mod is null || mod.Id == Guid.Empty || !ids.Add(mod.Id) || !Path.IsPathFullyQualified(mod.Directory)
                || mod.Folder is null || mod.Tags.IsDefault || mod.Tags.Any(string.IsNullOrWhiteSpace)
                || mod.ImportSourceDirectory is { } source && !Path.IsPathFullyQualified(source)
                || mod.ArchiveDirectory is { } archive && !ModImporter.IsArchiveDirectory(archive, mod.Directory))
                throw new InvalidDataException("Invalid mod reference.");
        }
        var collections = new HashSet<Guid>();
        foreach (var collection in state.Collections)
        {
            if (collection is null || collection.Id == Guid.Empty || !collections.Add(collection.Id) || string.IsNullOrWhiteSpace(collection.Name)
                || collection.Mods is null || collection.Overrides is null || collection.Overrides.Files.IsDefault || collection.Overrides.Metadata.IsDefault)
                throw new InvalidDataException("Invalid collection.");
            foreach (var (modId, settings) in collection.Mods)
                if (!ids.Contains(modId) || settings is null || settings.Selections is null)
                    throw new InvalidDataException("Collection refers to an unknown mod or invalid settings.");
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in collection.Overrides.Files)
            {
                CanonicalCodec.ValidateResourcePath(file.GamePath);
                if (!paths.Add(file.GamePath)) throw new InvalidDataException("Duplicate resource override.");
                if (file.Kind == LocalRedirectKind.SourceFile)
                {
                    if (!Path.IsPathFullyQualified(file.Target)) throw new InvalidDataException("Source file path must be absolute.");
                }
                else if (file.Kind == LocalRedirectKind.GamePathSwap) CanonicalCodec.ValidateResourcePath(file.Target);
                else throw new InvalidDataException("Unknown resource override type.");
            }
            CanonicalCodec.EncodeBody(new MetadataBody(collection.Overrides.Metadata));
        }
        if (!collections.Contains(state.SelectedCollection)) throw new InvalidDataException("Selected collection is absent.");
        if (state.DefaultAssignment is { } assignment && !collections.Contains(assignment.Collection)) throw new InvalidDataException("Default collection is absent.");
        if (state.InterfaceCollection is { } ui && ui != Guid.Empty && !collections.Contains(ui)) throw new InvalidDataException("Interface collection is absent.");
        if (state.Assignments.IsDefault || state.DesignRules.IsDefault) throw new InvalidDataException("Rule list is unavailable.");
        var rules = new HashSet<Guid>();
        foreach (var rule in state.Assignments)
        {
            if (rule is null || rule.Id == Guid.Empty || !rules.Add(rule.Id) || string.IsNullOrWhiteSpace(rule.Name) || rule.Target is null
                || !Enum.IsDefined(rule.Target.Scope) || rule.Target.Name is null || rule.Collection is { } id && !collections.Contains(id))
                throw new InvalidDataException("Invalid collection rule.");
        }
        rules.Clear();
        foreach (var rule in state.DesignRules)
        {
            if (rule is null || rule.Id == Guid.Empty || !rules.Add(rule.Id) || string.IsNullOrWhiteSpace(rule.Name) || rule.Target is null
                || !Enum.IsDefined(rule.Target.Scope) || rule.Target.Name is null || rule.Designs.IsDefaultOrEmpty || rule.Designs.Contains(Guid.Empty)
                || rule.Jobs.IsDefault || rule.Jobs.Contains(0u) || rule.Gearset is < 0 or >= 100 || rule.Entries is null
                || rule.Entries.Any(entry => !rule.Designs.Contains(entry.Key) || entry.Value is null || entry.Value.RandomFilter is null
                    || entry.Value.Fields > 31 || entry.Value.Gearset is < 0 or >= 100))
                throw new InvalidDataException("Invalid design rule.");
        }
        foreach (var collection in state.Collections) state.GetInheritance(collection);
    }
}
