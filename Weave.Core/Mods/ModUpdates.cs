using System.Collections.Immutable;
using Weave.Core.Import;

namespace Weave.Core;

public sealed record ModSelectionReset(Guid Collection, string Group);

public sealed partial record LibraryState
{
    public (LibraryState Library, ImmutableArray<ModSelectionReset> Resets) UpdateMod(ImportedMod updated, ModDefinition? previous)
    {
        var reference = Mods.SingleOrDefault(m => m.Id == updated.Id) ?? throw new KeyNotFoundException("Mod is unavailable.");
        if (updated.Definition.Id != updated.Id || previous is not null && previous.Id != updated.Id)
            throw new ArgumentException("Mod identities do not match.", nameof(updated));
        var resets = ImmutableArray.CreateBuilder<ModSelectionReset>();
        var collections = Collections.Select(collection =>
        {
            if (!collection.Mods.TryGetValue(updated.Id, out var settings)) return collection;
            var selections = ImmutableDictionary.CreateBuilder<Guid, ulong>();
            foreach (var (groupId, selection) in settings.Selections)
            {
                var old = previous?.Groups.SingleOrDefault(g => g.Id == groupId);
                var oldIndex = old is null ? -1 : previous!.Groups.IndexOf(old);
                var next = old is null ? null : UpdatedGroup(previous!, old, oldIndex, updated.Definition);
                if (old is null || next is null)
                {
                    resets.Add(new(collection.Id, old?.Name ?? groupId.ToString())); continue;
                }
                if (old.Type == GroupType.Single)
                {
                    var index = selection < (ulong)old.Options.Length ? UpdatedOption(old, (int)selection, next) : -1;
                    if (index >= 0) selections[next.Id] = (ulong)index;
                    else resets.Add(new(collection.Id, old.Name));
                    continue;
                }
                var value = next.DefaultSelection; var reset = false;
                var validMask = (1UL << old.Options.Length) - 1;
                if ((selection & ~validMask) != 0) reset = true;
                for (var index = 0; index < old.Options.Length; index++)
                {
                    var nextIndex = UpdatedOption(old, index, next); var selected = (selection & (1UL << index)) != 0;
                    if (nextIndex < 0) { if (selected) reset = true; continue; }
                    value = selected ? value | (1UL << nextIndex) : value & ~(1UL << nextIndex);
                }
                var nextMask = (1UL << next.Options.Length) - 1;
                selections[next.Id] = value & nextMask;
                if (reset) resets.Add(new(collection.Id, old.Name));
            }
            return collection with { Mods = collection.Mods.SetItem(updated.Id, settings with { Selections = selections.ToImmutable() }) };
        }).ToImmutableArray();
        var archiveDirectory = updated.ArchiveDirectory;
        if (archiveDirectory is null && string.Equals(updated.Directory, reference.Directory, ImportPath.Comparison))
            archiveDirectory = reference.ArchiveDirectory;
        return (this with
        {
            Mods = Mods.SetItem(Mods.IndexOf(reference), reference with { Directory = updated.Directory, ArchiveDirectory = archiveDirectory }),
            Collections = collections,
        }, resets.ToImmutable());
    }

    private static ModGroup? UpdatedGroup(ModDefinition previous, ModGroup old, int oldIndex, ModDefinition updated)
    {
        if (old.Id != ModJson.StableId(previous.Id, "group:" + oldIndex))
            for (var index = 0; index < updated.Groups.Length; index++)
            {
                var next = updated.Groups[index];
                if (next.Id == old.Id && next.Type == old.Type && next.Id != ModJson.StableId(updated.Id, "group:" + index)) return next;
            }
        var matches = updated.Groups.Where(next => next.Type == old.Type && next.Name.Equals(old.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1 || previous.Groups.Count(group => group.Type == old.Type && group.Name.Equals(old.Name, StringComparison.OrdinalIgnoreCase)) != 1) return null;
        var match = matches[0]; var nextIndex = updated.Groups.IndexOf(match);
        if (match.Id != ModJson.StableId(updated.Id, "group:" + nextIndex)
            && previous.Groups.Select((group, index) => (group, index)).Any(item => item.index != oldIndex && item.group.Id == match.Id
                && item.group.Id != ModJson.StableId(previous.Id, "group:" + item.index))) return null;
        return match;
    }

    private static int UpdatedOption(ModGroup old, int index, ModGroup updated)
    {
        var option = old.Options[index];
        if (option.Id != Guid.Empty && option.Id != ModJson.StableId(old.Id, "option:" + index))
            for (var nextIndex = 0; nextIndex < updated.Options.Length; nextIndex++)
                if (updated.Options[nextIndex].Id == option.Id && option.Id != ModJson.StableId(updated.Id, "option:" + nextIndex)) return nextIndex;
        var matches = updated.Options.Select((next, nextIndex) => (next, nextIndex))
            .Where(item => item.next.Name.Equals(option.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1 || old.Options.Count(item => item.Name.Equals(option.Name, StringComparison.OrdinalIgnoreCase)) != 1) return -1;
        var match = matches[0];
        if (match.next.Id != ModJson.StableId(updated.Id, "option:" + match.nextIndex)
            && old.Options.Select((candidate, sourceIndex) => (candidate, sourceIndex)).Any(item => item.sourceIndex != index && item.candidate.Id == match.next.Id
                && item.candidate.Id != ModJson.StableId(old.Id, "option:" + item.sourceIndex))) return -1;
        return match.nextIndex;
    }
}
