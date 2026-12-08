using System.Collections.Immutable;

namespace Weave.Core;

public sealed partial record LibraryState
{
    public static StringComparer FolderNames { get; } = StringComparer.OrdinalIgnoreCase;
    public ImmutableArray<string> ModFolders { get; init; } = [];
    public ImmutableArray<string> ModOrder { get; init; } = [];

    public IEnumerable<string> GetModFolders()
        => Mods.Select(mod => mod.Folder).Concat(ModFolders).Concat(ModFolderTabs)
            .SelectMany(ModFolderParents).Distinct(FolderNames);

    public LibraryState CreateModFolder(string folder)
    {
        folder = NormalizeModFolder(folder);
        if (folder.Length == 0) throw new InvalidDataException("Enter a folder name.");
        if (GetModFolders().Contains(folder, FolderNames)) throw new InvalidDataException("Folder already exists.");
        return this with { ModFolders = ModFolders.Add(folder) };
    }

    public LibraryState RemoveEmptyModFolder(string folder)
    {
        if (Mods.Any(mod => IsInModFolder(mod.Folder, folder)) || GetModFolders().Any(path => IsBelowFolder(path, folder)))
            throw new InvalidOperationException("The folder is not empty.");
        return this with
        {
            ModFolders = ModFolders.Remove(folder, FolderNames),
            ModFolderTabs = ModFolderTabs.Remove(folder, FolderNames),
            ModOrder = ModOrder.Remove(ModListKey(folder), FolderNames),
        };
    }

    public LibraryState MoveModToFolder(Guid id, string folder)
    {
        var mod = Mods.Single(item => item.Id == id);
        folder = NormalizeModFolder(folder);
        if (FolderNames.Equals(mod.Folder, folder)) return this;

        var folders = ModFolders;
        if (mod.Folder.Length > 0 && !folders.Contains(mod.Folder, FolderNames)) folders = folders.Add(mod.Folder);
        if (folder.Length > 0 && !folders.Contains(folder, FolderNames)) folders = folders.Add(folder);
        return this with
        {
            Mods = Mods.SetItem(Mods.IndexOf(mod), mod with { Folder = folder }),
            ModFolders = folders,
            ModOrder = ModOrder.Remove(ModListKey(id), FolderNames),
        };
    }

    public LibraryState MoveModFolder(string source, string destination)
    {
        destination = NormalizeModFolder(destination);
        if (source == destination) return this;
        if (source.Length == 0 || destination.Length == 0 || IsBelowFolder(destination, source))
            throw new InvalidDataException("Choose a destination outside the folder.");
        var folders = GetModFolders().ToArray();
        if (!folders.Contains(source, FolderNames)) throw new InvalidDataException("Folder is unavailable.");
        if (!FolderNames.Equals(source, destination) && folders.Contains(destination, FolderNames))
            throw new InvalidDataException("Folder already exists.");

        string MovePath(string path) => IsInModFolder(path, source) ? destination + path[source.Length..] : path;
        var explicitFolders = ModFolders.Select(MovePath).Append(destination);
        var oldParent = ModFolderParent(source);
        if (oldParent.Length > 0) explicitFolders = explicitFolders.Append(oldParent);
        var order = FolderNames.Equals(oldParent, ModFolderParent(destination)) ? ModOrder : ModOrder.Remove(ModListKey(source), FolderNames);
        return this with
        {
            Mods = Mods.Select(mod => mod with { Folder = MovePath(mod.Folder) }).ToImmutableArray(),
            ModFolders = explicitFolders.Distinct(FolderNames).ToImmutableArray(),
            ModFolderTabs = ModFolderTabs.Select(MovePath).ToImmutableArray(),
            ModOrder = order.Select(key => key.StartsWith("folder:", StringComparison.Ordinal) ? ModListKey(MovePath(key[7..])) : key)
                .Distinct(FolderNames).ToImmutableArray(),
        };
    }

    public LibraryState OrderModSiblings(IEnumerable<string> keys)
    {
        var siblings = keys.ToImmutableArray();
        return this with { ModOrder = ModOrder.RemoveAll(key => siblings.Contains(key, FolderNames)).AddRange(siblings) };
    }

    public static string ModListKey(Guid mod) => $"mod:{mod:N}";
    public static string ModListKey(string folder) => "folder:" + folder;

    public static string ModFolderParent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];
    public static string ModFolderName(string path) => path[(path.LastIndexOf('/') + 1)..];
    public static bool IsInModFolder(string path, string folder) => FolderNames.Equals(path, folder) || IsBelowFolder(path, folder);
    public static string NormalizeModFolder(string path)
        => string.Join('/', path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static bool IsBelowFolder(string path, string folder) => path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    public static IEnumerable<string> ModFolderParents(string path)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            yield return path[..slash];
        if (path.Length > 0) yield return path;
    }
}
