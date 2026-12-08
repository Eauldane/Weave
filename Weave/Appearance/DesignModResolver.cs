using System.Collections.Immutable;
using Weave.Appearance.Core;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

internal static class DesignModResolver
{
    internal static (EffectiveCollection? Collection, ImmutableArray<string> Warnings) Resolve(LibraryState library, ModCollection basis,
        ImmutableArray<DesignModSettings> settings, IReadOnlyDictionary<Guid, ImportedMod> mods, IImcDefaults defaults)
    {
        var overrides = basis.Mods.ToBuilder();
        var inherited = library.GetModSettings(basis);
        var warnings = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<Guid>();
        var changed = false;
        foreach (var preset in settings)
        {
            var matches = library.Mods.Where(mod => preset.Id != Guid.Empty ? mod.Id == preset.Id
                : Path.GetFileName(Path.TrimEndingDirectorySeparator(mod.Directory)).Equals(preset.Directory, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (matches.Length != 1 || !mods.TryGetValue(matches[0].Id, out var mod))
            { warnings.Add($"{preset.Name}: mod unavailable or ambiguous."); continue; }
            if (!seen.Add(mod.Id) || preset.State == DesignModState.RemoveTemporary) continue;
            if (preset.State == DesignModState.Inherited)
            { changed |= overrides.Remove(mod.Id); continue; }
            var before = inherited.GetValueOrDefault(mod.Id)?.Settings ?? ModSettings.Disabled;
            var enabled = preset.State switch
            {
                DesignModState.Enabled => true, DesignModState.Disabled => false, DesignModState.Toggle => !before.Enabled, _ => before.Enabled,
            };
            if (preset.State == DesignModState.Keep && !inherited.ContainsKey(mod.Id)) continue;
            var selections = before.Selections.ToBuilder();
            foreach (var setting in preset.Groups)
            {
                var group = Find(mod.Definition.Groups, setting.Id, setting.Name, value => value.Id, value => value.Name);
                if (group is null) { warnings.Add($"{mod.Definition.Name} / {setting.Name}: group unavailable or ambiguous."); continue; }
                var choices = new DesignOptionState[group.Options.Length];
                if (setting.DisableUnknown) Array.Fill(choices, DesignOptionState.Disabled);
                foreach (var choice in setting.Options)
                {
                    var option = Find(group.Options, choice.Id, choice.Name, value => value.Id, value => value.Name);
                    if (option is null) { warnings.Add($"{mod.Definition.Name} / {setting.Name} / {choice.Name}: option unavailable or ambiguous."); continue; }
                    choices[group.Options.IndexOf(option)] = choice.State;
                }
                var current = selections.GetValueOrDefault(group.Id, group.DefaultSelection);
                if (choices.Length != 0) selections[group.Id] = Select(group.Type, current, choices);
            }
            var next = new ModSettings(enabled, preset.Priority ?? before.Priority, selections.ToImmutable());
            changed |= next.Enabled != before.Enabled || next.Priority != before.Priority || !next.Selections.OrderBy(entry => entry.Key).SequenceEqual(before.Selections.OrderBy(entry => entry.Key));
            overrides[mod.Id] = next;
        }
        return (changed ? library.Resolve(basis with { Mods = overrides.ToImmutable() }, mods, defaults) : null, warnings.ToImmutable());
    }

    private static T? Find<T>(ImmutableArray<T> sources, Guid id, string name, Func<T, Guid> getId, Func<T, string> getName) where T : class
    {
        var byId = id == Guid.Empty ? null : sources.FirstOrDefault(source => getId(source) == id);
        if (byId is not null || name.Length == 0) return byId;
        var names = sources.Where(source => getName(source).Equals(name, StringComparison.Ordinal)).Take(2).ToArray();
        return names.Length == 1 ? names[0] : null;
    }

    private static ulong Select(GroupType type, ulong current, DesignOptionState[] options)
    {
        if (type == GroupType.Single)
        {
            var selected = Array.IndexOf(options, DesignOptionState.Enabled);
            if (selected >= 0) return (ulong)selected;
            for (var index = 0; index < options.Length; index++)
                if ((ulong)index != current && options[index] == DesignOptionState.Toggle) return (ulong)index;
            if (current < (ulong)options.Length && options[(int)current] == DesignOptionState.Keep) return current;
            selected = Array.IndexOf(options, DesignOptionState.Keep);
            return selected < 0 ? current : (ulong)selected;
        }
        for (var index = 0; index < options.Length; index++)
        {
            var bit = 1UL << index;
            current = options[index] switch
            {
                DesignOptionState.Enabled => current | bit, DesignOptionState.Disabled => current & ~bit, DesignOptionState.Toggle => current ^ bit, _ => current,
            };
        }
        return current;
    }
}
