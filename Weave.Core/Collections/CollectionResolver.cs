using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed class CollectionResolver(IImcDefaults defaults)
{
    public EffectiveCollection Resolve(IReadOnlyList<CollectionMod> mods)
    {
        var files = new Dictionary<string, (LocalRedirect Redirect, Guid Mod, int Priority)>(StringComparer.Ordinal);
        var metadata = new Dictionary<string, (MetadataEdit Edit, Guid Mod, int Priority)>(StringComparer.Ordinal);
        var conflicts = ImmutableArray.CreateBuilder<FileConflict>();
        var metadataConflicts = ImmutableArray.CreateBuilder<MetadataConflict>();
        foreach (var item in mods.Select((m, i) => (Value: m, Index: i)).Where(m => m.Value.Settings.Enabled)
                     .OrderByDescending(m => m.Value.Settings.Priority).ThenBy(m => m.Index))
        {
            var mod = item.Value.Mod; var settings = item.Value.Settings;
            var data = ResolveMod(mod, settings);
            foreach (var file in data.Files)
            {
                if (files.TryGetValue(file.GamePath, out var previous))
                {
                    if (previous.Mod != mod.Id) conflicts.Add(new(file.GamePath, previous.Mod, mod.Id,
                        previous.Priority == settings.Priority && previous.Mod != Guid.Empty && mod.Id != Guid.Empty));
                }
                else files.Add(file.GamePath, (file, mod.Id, settings.Priority));
            }
            foreach (var edit in data.Metadata)
            {
                var key = CanonicalCodec.MetadataKey(edit);
                if (metadata.TryGetValue(key, out var previous))
                {
                    if (previous.Mod != mod.Id) metadataConflicts.Add(new(previous.Edit, previous.Mod, mod.Id,
                        previous.Priority == settings.Priority && previous.Mod != Guid.Empty && mod.Id != Guid.Empty));
                }
                else metadata.Add(key, (edit, mod.Id, settings.Priority));
            }
        }
        return new(files.Values.Select(f => f.Redirect).OrderBy(f => f.GamePath, StringComparer.Ordinal).ToImmutableArray(),
            new(metadata.Values.Select(m => m.Edit).ToImmutableArray()), conflicts.ToImmutable())
        {
            MetadataConflicts = metadataConflicts.ToImmutable(),
            FileSources = files.ToImmutableDictionary(f => f.Key, f => f.Value.Mod, StringComparer.Ordinal),
            MetadataSources = metadata.ToImmutableDictionary(m => m.Key, m => m.Value.Mod, StringComparer.Ordinal),
        };
    }

    public ModData ResolveMod(ModDefinition mod, ModSettings settings)
    {
        if (!settings.Enabled) return ModData.Empty;
        var selected = new Dictionary<Guid, bool>();
        var values = new Dictionary<Guid, ulong>();
        foreach (var group in mod.Groups)
        {
            ValidateGroup(group);
            var value = settings.Selections.GetValueOrDefault(group.Id, group.DefaultSelection);
            value = Normalize(group, value); values.Add(group.Id, value);
            for (var i = 0; i < group.Options.Length; i++)
            {
                if (group.Options[i].Id == Guid.Empty) continue;
                selected.Add(group.Options[i].Id, group.Type == GroupType.Single ? value == (ulong)i : (value & (1UL << i)) != 0);
            }
        }
        var files = new Dictionary<string, LocalRedirect>(StringComparer.Ordinal);
        var metadata = new Dictionary<string, MetadataEdit>(StringComparer.Ordinal);
        void Add(ModData data)
        {
            foreach (var file in data.Files) files.TryAdd(file.GamePath, file);
            foreach (var edit in data.Metadata) metadata.TryAdd(CanonicalCodec.MetadataKey(edit), edit);
        }
        foreach (var (group, index) in mod.Groups.Select((g, i) => (g, i)).OrderByDescending(g => g.g.Priority).ThenByDescending(g => g.i))
        {
            if (group.Condition?.Evaluate(selected) == false) continue;
            var value = values[group.Id];
            switch (group.Type)
            {
                case GroupType.Single:
                    if (group.Options.Length != 0)
                    {
                        var option = group.Options[(int)value];
                        if (option.Condition?.Evaluate(selected) != false) Add(option.Data);
                    }
                    break;
                case GroupType.Multi:
                    foreach (var (option, i) in group.Options.Select((o, i) => (o, i)).OrderByDescending(o => o.o.Priority))
                        if ((value & (1UL << i)) != 0 && option.Condition?.Evaluate(selected) != false) Add(option.Data);
                    break;
                case GroupType.Combining:
                    var mask = 0UL;
                    for (var i = 0; i < group.Options.Length; i++)
                        if (group.Options[i].Condition?.Evaluate(selected) != false) mask |= 1UL << i;
                    Add(group.Combinations[(int)(value & mask)]);
                    break;
                case GroupType.Imc:
                    var disabled = false; var attributes = group.ImcDefault.AttributeMask;
                    for (var i = 0; i < group.Options.Length; i++)
                    {
                        var option = group.Options[i];
                        if ((value & (1UL << i)) == 0 || option.Condition?.Evaluate(selected) == false) continue;
                        if (group.CanDisable && option.IsDisable) disabled = true;
                        else attributes ^= option.AttributeMask;
                    }
                    if (disabled) break;
                    var identifier = group.ImcIdentifier!.Value;
                    var lastVariant = group.AllVariants ? defaults.GetLastVariant(identifier) : 0;
                    if (lastVariant is < 0 or > 255) throw new InvalidDataException("Invalid IMC variant count.");
                    var firstVariant = group.AllVariants && lastVariant != 0 ? 0 : identifier.Variant;
                    var endVariant = group.AllVariants && lastVariant != 0 ? lastVariant : identifier.Variant;
                    for (var variant = firstVariant; variant <= endVariant; variant++)
                    {
                        var key = identifier with { Variant = (byte)variant };
                        var entry = group.OnlyAttributes && defaults.TryGetEntry(key, out var stock) ? stock : group.ImcDefault;
                        var edit = new ImcEdit(key, entry with { AttributeMask = attributes });
                        metadata.TryAdd(CanonicalCodec.MetadataKey(edit), edit);
                    }
                    break;
                default: throw new NotSupportedException($"Unknown group type {group.Type}.");
            }
        }
        Add(mod.Default);
        return new(files.Values.ToImmutableArray(), metadata.Values.ToImmutableArray());
    }

    private static ulong Normalize(ModGroup group, ulong value) => group.Type switch
    {
        GroupType.Single => group.Options.Length == 0 ? 0 : Math.Min(value, (ulong)group.Options.Length - 1),
        GroupType.Combining => Math.Min(value, (ulong)group.Combinations.Length - 1),
        _ => value & ((1UL << group.Options.Length) - 1),
    };

    private static void ValidateGroup(ModGroup group)
    {
        if (group.Options.IsDefault || group.Combinations.IsDefault ||
            (group.Type != GroupType.Single && group.Options.Length > (group.Type == GroupType.Combining ? 8 : 32)))
            throw new InvalidDataException("Invalid option group.");
        if (group.Type == GroupType.Combining && group.Combinations.Length != 1 << group.Options.Length)
            throw new InvalidDataException("A combining group requires its complete power set.");
        if (group.Type == GroupType.Imc && group.ImcIdentifier is null)
            throw new InvalidDataException("An IMC group requires an identifier.");
    }
}
