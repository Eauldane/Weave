using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed record AppearanceReplayIntent(AppearanceState State, bool OwnModel, byte? Representation = null)
{
    public static AppearanceReplayIntent Empty { get; } = new(new(0, ImmutableDictionary<ModuleId, CssModule>.Empty), false);
    public bool RequiresRebuild => OwnModel
        || State.Get<CustomizationBody>(ModuleId.Customization)?.ApplyMask > 0
        || State.Get<EquipmentBody>(ModuleId.Equipment) is { } e && (e.NonhumanEquipment is not null || e.Slots.Any(s => (s.Flags & 11) != 0) || e.Bonus.Any(b => b.Apply))
        || (State.Get<VisibilityBody>(ModuleId.Visibility)?.Apply & 30) > 0;
    public bool HasSelections => RequiresRebuild || State.Get<VisibilityBody>(ModuleId.Visibility)?.Apply > 0
        || State.Get<ParametersBody>(ModuleId.Parameters)?.Parameters.Any(p => p.Apply) == true
        || State.Get<MaterialsBody>(ModuleId.Materials)?.Rows.Any(r => (r.Flags & 1) != 0) == true;

    public AppearanceReplayIntent Merge(AppearanceState patch, bool ownModel = false, ulong resetDyes = 0)
    {
        _ = patch.Encode(false);
        if (patch.Get<MaterialsBody>(ModuleId.Materials) is { } materialPatch) MaterialColorTable.Validate(materialPatch);
        var next = State;
        if (resetDyes != 0 && next.Get<MaterialsBody>(ModuleId.Materials) is { } current)
            next = next.With(new MaterialsBody(current.Rows.Where(row => (DesignPolicies.Slot(row) & resetDyes) == 0).ToImmutableArray()));
        var customization = patch.Get<CustomizationBody>(ModuleId.Customization);
        var previous = next.Get<CustomizationBody>(ModuleId.Customization);
        if (ownModel && customization is not null && Representation is { } format && customization.Representation != format)
            next = next with { Modules = next.Modules.Remove(ModuleId.Customization).Remove(ModuleId.Equipment).Remove(ModuleId.Parameters).Remove(ModuleId.Materials) };
        if (customization is not null && (ownModel || customization.ApplyMask != 0))
        {
            previous = next.Get<CustomizationBody>(ModuleId.Customization);
            if (previous is not null && previous.Representation != customization.Representation) throw new InvalidDataException("Customization formats differ.");
            var values = previous?.Values.ToArray() ?? customization.Values.ToArray();
            for (var i = 0; i < values.Length; i++)
                if ((customization.ApplyMask & (1UL << i)) != 0) values[i] = customization.Values[i];
            next = next.With(customization with { ModelId = ownModel ? customization.ModelId : previous?.ModelId ?? customization.ModelId,
                Values = values.ToImmutableArray(), ApplyMask = (previous?.ApplyMask ?? 0) | customization.ApplyMask });
        }
        if (patch.Get<EquipmentBody>(ModuleId.Equipment) is { } equipment)
        {
            var old = next.Get<EquipmentBody>(ModuleId.Equipment);
            var slots = old?.Slots.ToDictionary(s => s.Slot) ?? [];
            foreach (var slot in equipment.Slots.Where(s => (s.Flags & 11) != 0))
            {
                if (!slots.TryGetValue(slot.Slot, out var before)) before = slot with { Flags = 0 };
                slots[slot.Slot] = before with
                {
                    ItemId = slot.ApplyItem ? slot.ItemId : before.ItemId,
                    Stain1 = slot.ApplyStains ? slot.Stain1 : before.Stain1,
                    Stain2 = slot.ApplyStains ? slot.Stain2 : before.Stain2,
                    Flags = (byte)(((before.Flags | slot.Flags) & 11) | (slot.ApplyCrest ? slot.Flags & 4 : before.Flags & 4)),
                };
            }
            var bonus = old?.Bonus.ToDictionary(b => b.Slot) ?? [];
            foreach (var slot in equipment.Bonus.Where(b => b.Apply)) bonus[slot.Slot] = slot;
            next = next.With(new EquipmentBody(slots.Values.OrderBy(s => s.Slot).ToImmutableArray(), bonus.Values.OrderBy(b => b.Slot).ToImmutableArray(), equipment.NonhumanEquipment ?? old?.NonhumanEquipment));
        }
        if (patch.Get<VisibilityBody>(ModuleId.Visibility) is { Apply: > 0 } visibility)
        {
            var before = next.Get<VisibilityBody>(ModuleId.Visibility) ?? new(0, 0);
            next = next.With(new VisibilityBody((byte)((before.Values & ~visibility.Apply) | (visibility.Values & visibility.Apply)), (byte)(before.Apply | visibility.Apply)));
        }
        if (patch.Get<ParametersBody>(ModuleId.Parameters) is { } parameters)
        {
            var values = next.Get<ParametersBody>(ModuleId.Parameters)?.Parameters.ToDictionary(p => p.Id) ?? [];
            foreach (var parameter in parameters.Parameters.Where(p => p.Apply)) values[parameter.Id] = parameter;
            next = next.With(new ParametersBody(values.Values.OrderBy(p => p.Id).ToImmutableArray()));
        }
        if (patch.Get<MaterialsBody>(ModuleId.Materials) is { } materials)
        {
            var rows = next.Get<MaterialsBody>(ModuleId.Materials)?.Rows.ToDictionary(r => r.Address) ?? [];
            foreach (var row in materials.Rows.Where(r => (r.Flags & 1) != 0))
            {
                if ((row.Flags & 2) != 0) { rows.Remove(row.Address); continue; }
                if (!rows.TryGetValue(row.Address, out var before) || before.Mode != row.Mode) { rows[row.Address] = row; continue; }
                rows[row.Address] = MaterialColorTable.Merge(before, row);
            }
            next = next.With(new MaterialsBody(rows.Values.OrderBy(r => r.Address).ToImmutableArray()));
        }
        var representation = customization?.Representation ?? Representation;
        if (representation is null && (next.Get<ParametersBody>(ModuleId.Parameters)?.Parameters.Any(p => p.Apply) == true
            || next.Get<MaterialsBody>(ModuleId.Materials)?.Rows.Length > 0
            || next.Get<EquipmentBody>(ModuleId.Equipment) is { NonhumanEquipment: null } gear && (gear.Slots.Length > 0 || gear.Bonus.Length > 0))) representation = 0;
        return new(next, OwnModel || ownModel && customization is not null, representation);
    }

    public AppearanceRebuildFrame Plan(AppearanceRebuildFrame current, IItemModelSource items, IModelCharaSource models)
    {
        var state = State;
        if (state.Get<CustomizationBody>(ModuleId.Customization) is { } customization && !OwnModel)
            state = state.With(customization with { ModelId = current.ModelId });
        return AppearanceRebuildPlan.Create(state, current, items, models);
    }

    public AppearanceReplayIntent FollowGameEquipment(EquipmentSnapshot previous, EquipmentSnapshot current)
    {
        var equipment = State.Get<EquipmentBody>(ModuleId.Equipment);
        if (equipment?.NonhumanEquipment is not null) return this;
        ulong materials = 0;
        var changed = false;
        var changes = new byte[AppearanceModelEncoding.SlotCount];
        for (byte slot = 0; slot < changes.Length; slot++)
        {
            var before = previous.Slots[slot]; var after = current.Slots[slot];
            var weapon = slot < AppearanceModelEncoding.WeaponCount;
            var itemMask = weapon ? EquipmentPlan.WeaponItemMask : EquipmentPlan.ArmorItemMask;
            var stainMask = weapon ? EquipmentPlan.WeaponStainMask : EquipmentPlan.ArmorStainMask;
            changes[slot] = (byte)(((before ^ after) & itemMask) != 0 ? 11 : ((before ^ after) & stainMask) != 0 ? 2 : 0);
            if (changes[slot] != 0) materials |= slot switch { 0 => 1UL << 32, 1 => 1UL << 40, _ => 1UL << (slot - 2) };
        }
        for (var slot = 0; slot < AppearanceModelEncoding.BonusCount; slot++)
            if (previous.Bonus[slot] != current.Bonus[slot]) materials |= 1UL << (16 + slot);
        var slots = (equipment?.Slots ?? []).Select(slot =>
        {
            changed |= (slot.Flags & changes[slot.Slot]) != 0;
            return slot with { Flags = (byte)(slot.Flags & ~changes[slot.Slot]) };
        }).Where(slot => (slot.Flags & 11) != 0).ToImmutableArray();
        var bonus = (equipment?.Bonus ?? []).Where(slot =>
        {
            if (previous.Bonus[slot.Slot] == current.Bonus[slot.Slot]) return true;
            changed = true; materials |= 1UL << (16 + slot.Slot); return false;
        }).ToImmutableArray();
        var state = equipment is null ? State : State.With(equipment with { Slots = slots, Bonus = bonus });
        if (state.Get<MaterialsBody>(ModuleId.Materials) is { } rows)
        {
            var retained = rows.Rows.Where(row => (DesignPolicies.Slot(row) & materials) == 0).ToImmutableArray();
            changed |= retained.Length != rows.Rows.Length;
            state = state.With(new MaterialsBody(retained));
        }
        return changed ? this with { State = state } : this;
    }
}
