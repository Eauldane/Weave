using System.Collections.Immutable;
using CommonSync.Contracts;
using Weave.Core.Import;

namespace Weave.Core;

public sealed record ModReference(Guid Id, string Directory)
{
    public string? ArchiveDirectory { get; init; }
    public string? ImportSourceDirectory { get; init; }
    public string Folder { get; init; } = string.Empty;
    public string? SortName { get; init; }
    public ImmutableArray<string> Tags { get; init; } = [];
    public bool Favorite { get; init; }
}
public sealed record ModCollection(Guid Id, string Name, ImmutableDictionary<Guid, ModSettings> Mods, ModData Overrides)
{
    public ImmutableArray<Guid> Parents { get; init; } = [];
    public static ModCollection Create(string name) => new(Guid.NewGuid(), name, ImmutableDictionary<Guid, ModSettings>.Empty, ModData.Empty);
}
public sealed record InheritedModSettings(ModSettings Settings, Guid Collection);
public sealed record DefaultCollectionAssignment(Guid Collection, bool FilesOnly = false);
public sealed record CollectionOwnership(bool InheritOwner = true, bool IncludeHostiles = false);
public sealed partial record LibraryState(ImmutableArray<ModReference> Mods, ImmutableArray<ModCollection> Collections, Guid SelectedCollection)
{
    public string? ModStorageDirectory { get; init; }
    public bool DeduplicateOnImport { get; init; } = true;
    public ImmutableArray<string> ModFolderTabs { get; init; } = [];
    public ImmutableArray<ModReference> PendingModUninstalls { get; init; } = [];
    public DefaultCollectionAssignment? DefaultAssignment { get; init; }
    public Guid? InterfaceCollection { get; init; }
    public CollectionOwnership Ownership { get; init; } = new();
    public ScreenCollectionPolicy Screens { get; init; } = new();
    public ImmutableArray<CollectionRule> Assignments { get; init; } = [];
    public ImmutableArray<DesignRule> DesignRules { get; init; } = [];

    public static LibraryState Create()
    {
        var collection = ModCollection.Create("Default");
        return new([], [collection], collection.Id) { DefaultAssignment = new(collection.Id), InterfaceCollection = collection.Id };
    }

    public (ModCollection Collection, EffectiveCollection Resources)? ResolveDefault(IReadOnlyDictionary<Guid, ImportedMod> loaded, IImcDefaults defaults)
    {
        if (DefaultAssignment is not { } assignment) return null;
        var collection = Collections.SingleOrDefault(c => c.Id == assignment.Collection)
            ?? throw new InvalidDataException("Default collection is absent.");
        var resources = Resolve(collection, loaded, defaults);
        if (assignment.FilesOnly) resources = resources with { Metadata = new([]) };
        return (collection, resources);
    }

    public LibraryState RemoveMod(Guid id) => this with
    {
        Mods = Mods.RemoveAll(mod => mod.Id == id),
        Collections = Collections.Select(collection => collection with { Mods = collection.Mods.Remove(id) }).ToImmutableArray(),
        ModOrder = ModOrder.Remove(ModListKey(id), FolderNames),
    };

    public bool UsesModDirectory(string directory, Guid? excludedMod = null)
        => Mods.Any(mod => mod.Id != excludedMod && (ModImporter.ContainsDirectoryPath(directory, mod.Directory)
            || ModImporter.ContainsDirectoryPath(mod.Directory, directory)))
           || Collections.Any(collection => collection.Overrides.Files.Any(file =>
               file.Kind == LocalRedirectKind.SourceFile && ModImporter.ContainsDirectoryPath(directory, file.Target)));

    public EffectiveCollection Resolve(ModCollection collection, IReadOnlyDictionary<Guid, ImportedMod> loaded, IImcDefaults defaults,
        bool ignoreUnavailable = false)
    {
        var inherited = GetModSettings(collection);
        var mods = new List<CollectionMod>
        {
            new(new(Guid.Empty, "Overrides", collection.Overrides, []), new(true, int.MaxValue, ImmutableDictionary<Guid, ulong>.Empty)),
        };
        foreach (var reference in Mods)
        {
            var settings = inherited.GetValueOrDefault(reference.Id)?.Settings ?? ModSettings.Disabled;
            if (!settings.Enabled) continue;
            if (!loaded.TryGetValue(reference.Id, out var mod))
            {
                if (ignoreUnavailable) continue;
                throw new InvalidDataException($"Enabled mod is unavailable: {reference.Directory}");
            }
            mods.Add(new(mod.Definition, settings));
        }
        return new CollectionResolver(defaults).Resolve(mods);
    }

    public ImmutableDictionary<Guid, InheritedModSettings> GetModSettings(ModCollection collection)
    {
        var settings = ImmutableDictionary.CreateBuilder<Guid, InheritedModSettings>();
        foreach (var source in GetInheritance(collection))
            foreach (var (id, value) in source.Mods)
                settings.TryAdd(id, new(value, source.Id));
        return settings.ToImmutable();
    }

    public ImmutableArray<ModCollection> GetInheritance(ModCollection collection)
    {
        var collections = Collections.ToDictionary(c => c.Id); collections[collection.Id] = collection;
        var result = ImmutableArray.CreateBuilder<ModCollection>();
        var seen = new HashSet<Guid>(); var path = new HashSet<Guid>();
        var pending = new Stack<(Guid Id, bool Exit)>(); pending.Push((collection.Id, false));
        while (pending.TryPop(out var item))
        {
            if (item.Exit) { path.Remove(item.Id); continue; }
            if (path.Contains(item.Id)) throw new InvalidDataException("Collection inheritance contains a cycle.");
            if (!seen.Add(item.Id)) continue;
            if (!collections.TryGetValue(item.Id, out var current)) throw new InvalidDataException("Inherited collection is unavailable.");
            if (current.Parents.IsDefault || current.Parents.Distinct().Count() != current.Parents.Length)
                throw new InvalidDataException("Invalid collection inheritance.");
            result.Add(current); path.Add(item.Id); pending.Push((item.Id, true));
            for (var i = current.Parents.Length - 1; i >= 0; i--) pending.Push((current.Parents[i], false));
        }
        return result.ToImmutable();
    }
}
