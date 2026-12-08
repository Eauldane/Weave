using System.Collections.Immutable;
using System.Text.Json;

namespace Weave.Appearance.Core;

public sealed record SavedDesign(Guid Id, string Name, byte[] Document)
{
    public string Folder { get; init; } = string.Empty;
    public ImmutableArray<string> Tags { get; init; } = [];
    public bool Favorite { get; init; }
    public bool ApplyModel { get; init; } = true;
    public bool Quick { get; init; }
    public string Color { get; init; } = string.Empty;
    public Guid? SourceId { get; init; }
    public ImmutableArray<DesignLink> Links { get; init; } = [];
    public DesignPolicies Policies { get; init; } = new();
    public ImmutableArray<DesignModSettings> Mods { get; init; } = [];
    public AppearanceState Read() => AppearanceState.Decode(Document);

    public bool MatchesRandomFilter(string filter)
    {
        if (filter.Length == 0) return true;
        var path = Folder.Length == 0 ? Name : Folder + "/" + Name;
        var choices = filter.StartsWith('{') && filter.EndsWith('}')
            ? filter[1..^1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [filter];
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return choices.Length == 0 || choices.Any(choice =>
        {
            if (choice.StartsWith('/')) return path.StartsWith(choice[1..], comparison);
            if (choice.Length >= 4 && choice[0] == '"' && choice[2] == '?' && choice[^1] == '"')
            {
                var value = choice[3..^1];
                return char.ToLowerInvariant(choice[1]) switch
                {
                    'n' => Name.Equals(value, comparison), 'p' => path.Equals(value, comparison),
                    'i' => Id.ToString().Equals(value, comparison) || SourceId?.ToString().Equals(value, comparison) == true,
                    't' => Tags.Contains(value, StringComparer.OrdinalIgnoreCase), 'c' => Color.Equals(value, comparison), _ => false,
                };
            }
            return path.Contains(choice, comparison) || Id.ToString().Contains(choice, comparison) || Tags.Any(tag => tag.Contains(choice, comparison));
        });
    }
}
public sealed class DesignLibraryStore(string directory)
{
    private sealed record StoredLibrary(int Version, SavedDesign[] Designs);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string FilePath { get; } = Path.GetFullPath(Path.Combine(directory, "designs.json"));

    public ImmutableArray<SavedDesign> Load()
    {
        if (!File.Exists(FilePath)) return [];
        using var stream = File.OpenRead(FilePath);
        if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException("Design library exceeds the size limit.");
        var stored = JsonSerializer.Deserialize<StoredLibrary>(stream, Json) ?? throw new InvalidDataException("Design library is empty.");
        if (stored.Version != 1 || stored.Designs is null) throw new InvalidDataException("Invalid design library.");
        var designs = stored.Designs.ToImmutableArray(); Validate(designs); return designs;
    }
    public void Save(ImmutableArray<SavedDesign> designs)
    {
        Validate(designs);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StoredLibrary(1, designs.ToArray()), Json);
        if (bytes.Length > 64 * 1024 * 1024) throw new InvalidDataException("Design library exceeds the size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, FilePath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static void Validate(ImmutableArray<SavedDesign> designs)
    {
        if (designs.IsDefault) throw new InvalidDataException("Design list is unavailable.");
        var ids = new HashSet<Guid>();
        foreach (var design in designs)
        {
            if (design is null || design.Id == Guid.Empty || !ids.Add(design.Id) || string.IsNullOrWhiteSpace(design.Name)
                || design.Folder is null || design.Color is null || design.Tags.IsDefault || design.Tags.Any(string.IsNullOrWhiteSpace) || design.Document is null
                || design.Links.IsDefault || design.Links.Any(link => link is null || link.Design == Guid.Empty || link.Design == design.Id
                    || (link.Fields & ~DesignFields.All) != 0 || link.Gearset is < 0 or >= 100)
                || design.Policies is null || ((design.Policies.ResetDyes | design.Policies.RevertDyes) & ~DesignPolicies.MaterialSlots) != 0
                || design.Mods.IsDefault || design.Mods.Any(mod => mod is null || mod.Directory is null || mod.Name is null || mod.Groups.IsDefault))
                throw new InvalidDataException("Invalid saved design.");
            _ = design.Read();
        }
    }
}
