using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

[Flags]
public enum DesignFields : byte { Armor = 1, Character = 2, Weapons = 4, Dyes = 8, Accessories = 16, All = 31 }

public sealed record DesignLink(Guid Design, bool After = false, DesignFields Fields = DesignFields.All, uint Job = 0, int? Gearset = null, int? SourceJobGroup = null)
{
    public bool Matches(uint job, int? gearset, Func<int, uint, bool>? jobGroup)
        => Gearset is { } gear ? gear == gearset : (Job == 0 || Job == job) && (SourceJobGroup is not { } group || jobGroup?.Invoke(group, job) == true);
}

public sealed record DesignPolicies(bool ForceRedraw = false, ulong ResetDyes = 0, ulong RevertDyes = 0, bool ResetTemporarySettings = false)
{
    public const ulong MaterialSlots = (1UL << 18) - 1 | (1UL << 32) | (1UL << 40);
    public static ulong Slot(MaterialRow row) => row.DrawObject switch
    {
        1 => 1UL << row.Slot, 2 => 1UL << 32, 3 => 1UL << 40, _ => 0,
    };
}

public sealed record DesignApplication(AppearanceState State, bool ApplyModel, DesignPolicies Policies)
{
    public ImmutableArray<DesignModSettings> Mods { get; init; } = [];
    public DesignFields GameFields { get; init; }
    public ulong ResetMaterials => Policies.ResetDyes | Policies.RevertDyes;
    public AppearanceReplayIntent ApplyTo(AppearanceReplayIntent previous)
        => ClearFields(previous, GameFields).Merge(State, ApplyModel, ResetMaterials);

    public static DesignApplication Game(DesignFields fields) => new(AppearanceReplayIntent.Empty.State, false,
        new(ResetDyes: fields.HasFlag(DesignFields.Dyes) ? DesignPolicies.MaterialSlots : 0, ResetTemporarySettings: true)) { GameFields = fields };

    public static DesignApplication Resolve(SavedDesign design, ImmutableArray<SavedDesign> library, uint job = 0, int? gearset = null,
        Func<int, uint, bool>? jobGroup = null, IReadOnlyDictionary<Guid, AppearanceState>? decoded = null, DesignFields include = DesignFields.All,
        Func<AppearanceState, AppearanceState>? filter = null)
    {
        var ordered = new List<(SavedDesign Design, DesignFields Fields)>();
        var visiting = new HashSet<Guid>();
        var seen = new HashSet<Guid>();
        Visit(design, include);
        var plans = ordered.Select(entry => (entry.Design, entry.Fields, State: Selected(entry.Design, entry.Fields))).ToArray();
        return Combine(plans.Select(plan => new DesignApplication(plan.State, plan.Design.ApplyModel && plan.Fields.HasFlag(DesignFields.Character), plan.Design.Policies)
        { Mods = plan.Design.Mods }));

        AppearanceState Selected(SavedDesign current, DesignFields fields)
        {
            var state = Restrict(decoded?.GetValueOrDefault(current.Id) ?? current.Read(), fields);
            return filter is null ? state : filter(state);
        }

        void Visit(SavedDesign current, DesignFields fields)
        {
            if (fields == 0) return;
            if (visiting.Contains(current.Id)) throw new InvalidDataException("Design links contain a cycle.");
            if (seen.Contains(current.Id)) return;
            visiting.Add(current.Id);
            void VisitLinks(bool after)
            {
                foreach (var link in current.Links.Where(link => link.After == after && link.Matches(job, gearset, jobGroup)))
                {
                    var target = library.FirstOrDefault(entry => entry.Id == link.Design) ?? library.FirstOrDefault(entry => entry.SourceId == link.Design);
                    if (target is not null) Visit(target, link.Fields);
                }
            }
            VisitLinks(false);
            ordered.Add((current, fields)); seen.Add(current.Id);
            VisitLinks(true);
            visiting.Remove(current.Id);
        }
    }

    public static DesignApplication Combine(IEnumerable<DesignApplication> inPriorityOrder)
    {
        var applications = inPriorityOrder.ToArray();
        var appearance = AppearanceReplayIntent.Empty;
        var gameFields = (DesignFields)0;
        foreach (var application in applications.Reverse())
        {
            appearance = ClearFields(appearance, application.GameFields)
                .Merge(application.State with { Modules = application.State.Modules.Remove(ModuleId.Materials) }, application.ApplyModel);
            gameFields |= application.GameFields;
        }
        var rows = new Dictionary<uint, MaterialRow>();
        var policies = new DesignPolicies();
        foreach (var application in applications)
        {
            if (application.State.Get<MaterialsBody>(ModuleId.Materials) is { } materials)
                foreach (var row in materials.Rows.Where(row => (row.Flags & 1) != 0 && (DesignPolicies.Slot(row) & policies.RevertDyes) == 0))
                    rows.TryAdd(row.Address, row);
            var next = application.Policies;
            policies = new(policies.ForceRedraw || next.ForceRedraw, policies.ResetDyes | next.ResetDyes,
                policies.RevertDyes | next.RevertDyes | (application.GameFields.HasFlag(DesignFields.Dyes) ? DesignPolicies.MaterialSlots : 0),
                policies.ResetTemporarySettings || next.ResetTemporarySettings);
        }
        return new(appearance.State.With(new MaterialsBody(rows.Values.OrderBy(row => row.Address).ToImmutableArray())), appearance.OwnModel, policies)
        {
            Mods = applications.SelectMany(application => application.Mods).DistinctBy(mod => (mod.Id, mod.Directory.ToUpperInvariant(), mod.Name.ToUpperInvariant())).ToImmutableArray(),
            GameFields = gameFields,
        };
    }

    private static AppearanceReplayIntent ClearFields(AppearanceReplayIntent previous, DesignFields fields)
        => fields == 0 ? previous : AppearanceReplayIntent.Empty.Merge(Restrict(previous.State, DesignFields.All & ~fields),
            previous.OwnModel && !fields.HasFlag(DesignFields.Character));

    private static AppearanceState Restrict(AppearanceState state, DesignFields fields)
    {
        if (fields == DesignFields.All) return state;
        var armor = fields.HasFlag(DesignFields.Armor);
        var weapons = fields.HasFlag(DesignFields.Weapons);
        var dyes = fields.HasFlag(DesignFields.Dyes);
        var accessories = fields.HasFlag(DesignFields.Accessories);
        var character = fields.HasFlag(DesignFields.Character);
        if (state.Get<EquipmentBody>(ModuleId.Equipment) is { } equipment)
            state = state.With(new EquipmentBody(equipment.Slots.Select(slot =>
                slot with { Flags = (byte)(slot.Flags & ((dyes ? 14 : 0) | ((slot.Slot < 2 ? weapons : slot.Slot < 7 ? armor : accessories) ? 1 : 0))) }).ToImmutableArray(),
                armor ? equipment.Bonus : [], armor ? equipment.NonhumanEquipment : null));
        if (state.Get<VisibilityBody>(ModuleId.Visibility) is { } visibility)
            state = state.With(visibility with { Apply = (byte)(visibility.Apply & ((character ? 1 : 0) | (armor ? 22 : 0) | (weapons ? 8 : 0))) });
        if (!dyes) state = state with { Modules = state.Modules.Remove(ModuleId.Materials) };
        if (!character) state = state with { Modules = state.Modules.Remove(ModuleId.Customization).Remove(ModuleId.Parameters) };
        return state;
    }
}
