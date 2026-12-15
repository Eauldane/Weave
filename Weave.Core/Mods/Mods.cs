using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record ModData(ImmutableArray<LocalRedirect> Files, ImmutableArray<MetadataEdit> Metadata)
{
    public static ModData Empty { get; } = new([], []);
}
public sealed record ModOption(Guid Id, string Name, ModData Data, int Priority = 0, SelectionCondition? Condition = null,
    ushort AttributeMask = 0, bool IsDisable = false, string Description = "");
public enum GroupType { Single, Multi, Combining, Imc }
public sealed record ModGroup(Guid Id, string Name, GroupType Type, int Priority, ulong DefaultSelection,
    ImmutableArray<ModOption> Options, ImmutableArray<ModData> Combinations,
    SelectionCondition? Condition = null, ImcKey? ImcIdentifier = null, ImcValue ImcDefault = default,
    bool AllVariants = false, bool OnlyAttributes = false, bool CanDisable = false, string Description = "");
public sealed record ModDefinition(Guid Id, string Name, ModData Default, ImmutableArray<ModGroup> Groups)
{
    public IEnumerable<LocalRedirect> ResourceFiles()
        => ResourceData().SelectMany(data => data.Files);

    public IEnumerable<ModData> ResourceData()
        => Groups.SelectMany(group => group.Options.Select(option => option.Data).Concat(group.Combinations)).Prepend(Default);
}
public sealed record ModSettings(bool Enabled, int Priority, ImmutableDictionary<Guid, ulong> Selections)
{
    public static ModSettings Disabled { get; } = new(false, 0, ImmutableDictionary<Guid, ulong>.Empty);
}
public abstract record SelectionCondition
{
    public abstract bool Evaluate(IReadOnlyDictionary<Guid, bool> selected);
}
public sealed record ConstantCondition(bool Value) : SelectionCondition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, bool> selected) => Value;
}
public sealed record OptionCondition(Guid OptionId) : SelectionCondition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, bool> selected)
        => selected.TryGetValue(OptionId, out var enabled) && enabled;
}
public sealed record NotCondition(SelectionCondition Child) : SelectionCondition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, bool> selected) => !Child.Evaluate(selected);
}
public sealed record AllCondition(ImmutableArray<SelectionCondition> Children) : SelectionCondition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, bool> selected) => Children.All(c => c.Evaluate(selected));
}
public sealed record AnyCondition(ImmutableArray<SelectionCondition> Children) : SelectionCondition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, bool> selected) => Children.Any(c => c.Evaluate(selected));
}
public interface IImcDefaults
{
    int GetLastVariant(ImcKey identifier);
    bool TryGetEntry(ImcKey identifier, out ImcValue entry);
}
public readonly record struct CollectionMod(ModDefinition Mod, ModSettings Settings);
public sealed record FileConflict(string GamePath, Guid Winner, Guid Loser, bool EqualPriority);
public sealed record MetadataConflict(MetadataEdit Edit, Guid Winner, Guid Loser, bool EqualPriority);
public sealed record EffectiveCollection(ImmutableArray<LocalRedirect> Files, MetadataBody Metadata, ImmutableArray<FileConflict> Conflicts)
{
    public ImmutableArray<MetadataConflict> MetadataConflicts { get; init; } = [];
    public ImmutableDictionary<string, Guid> FileSources { get; init; } = ImmutableDictionary<string, Guid>.Empty;
    public ImmutableDictionary<string, Guid> MetadataSources { get; init; } = ImmutableDictionary<string, Guid>.Empty;
}
