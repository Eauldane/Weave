using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public interface IModelCharaSource
{
    bool TryGetModelType(uint modelId, out byte type);
}
public sealed record AppearanceRebuildFrame(uint ModelId, byte Representation, ImmutableArray<byte> Customize,
    EquipmentSnapshot Equipment, byte Visibility, ParametersBody Parameters);
public static class AppearanceRebuildPlan
{
    public static bool RequiresModelRebuild(AppearanceRebuildFrame current, AppearanceRebuildFrame desired)
        => current.ModelId != desired.ModelId
            || current.Representation != desired.Representation
            || !current.Customize.AsSpan().SequenceEqual(desired.Customize.AsSpan())
            || !current.Equipment.Slots.AsSpan().SequenceEqual(desired.Equipment.Slots.AsSpan())
            || !current.Equipment.Bonus.AsSpan().SequenceEqual(desired.Equipment.Bonus.AsSpan())
            || current.Equipment.Crests != desired.Equipment.Crests
            || ((current.Visibility ^ desired.Visibility) & 30) != 0;

    public static AppearanceRebuildFrame Create(AppearanceState desired, AppearanceRebuildFrame current, IItemModelSource items, IModelCharaSource models)
    {
        _ = desired.Encode(false);
        var customization = desired.Get<CustomizationBody>(ModuleId.Customization);
        var modelId = customization?.ModelId ?? current.ModelId;
        if (modelId > int.MaxValue || !models.TryGetModelType(modelId, out var type) || type is < 1 or > 3)
            throw new InvalidDataException("Model is unavailable.");
        var representation = type == 1 ? (byte)0 : (byte)1;
        if (customization is not null && customization.Representation != representation) throw new InvalidDataException("Model and customization format differ.");
        if (current.Customize.Length != HumanCustomizationLayout.NativeByteCount) throw new InvalidDataException("Current customization is incomplete.");
        var customize = current.Customize.ToArray();
        if (customization is not null)
        {
            if (representation == 0) customize = HumanCustomizationLayout.Merge(customize, customization.Values.AsSpan(), customization.ApplyMask);
            else
                for (var i = 0; i < HumanCustomizationLayout.RawRepresentationLength; i++) if ((customization.ApplyMask & (1UL << i)) != 0) customize[i] = customization.Values[i];
        }
        var equipment = current.Equipment;
        var module = desired.Get<EquipmentBody>(ModuleId.Equipment);
        if (module is not null)
        {
            if (representation == 0)
            {
                var plan = EquipmentPlan.Create(module, equipment, items);
                foreach (var change in plan.Changes)
                    equipment = change.Bonus ? equipment with { Bonus = equipment.Bonus.SetItem(change.Slot, change.Value) } : equipment with { Slots = equipment.Slots.SetItem(change.Slot, change.Value) };
                foreach (var crest in plan.Crests)
                    equipment = equipment with { Crests = (ushort)(crest.Value ? equipment.Crests | (1 << crest.Slot) : equipment.Crests & ~(1 << crest.Slot)) };
            }
            else
            {
                if (module.NonhumanEquipment is { } raw)
                {
                    var armor = AppearanceModelEncoding.ArmorWords(raw.AsSpan());
                    var slots = equipment.Slots.ToBuilder();
                    for (var i = 0; i < armor.Length; i++) slots[i + AppearanceModelEncoding.WeaponCount] = armor[i];
                    equipment = equipment with { Slots = slots.ToImmutable() };
                }
            }
        }
        if (representation == 0)
        {
            var slots = equipment.Slots;
            for (var slot = AppearanceModelEncoding.WeaponCount; slot < slots.Length; slot++)
            {
                var resolved = StarterGear.Resolve((uint)slot, slots[slot], customize);
                if (resolved != slots[slot]) slots = slots.SetItem(slot, resolved);
            }
            equipment = equipment with { Slots = slots };
        }
        var visibility = desired.Get<VisibilityBody>(ModuleId.Visibility);
        var values = visibility is null ? current.Visibility : (byte)((current.Visibility & ~visibility.Apply) | (visibility.Values & visibility.Apply));
        var parameters = desired.Get<ParametersBody>(ModuleId.Parameters) ?? new([]);
        if (parameters.Parameters.Any(p => p.Apply)) AppearanceParameterBuffer.Apply(parameters, new float[28], new float[4]);
        if (representation != 0) parameters = new([]);
        if (desired.Get<MaterialsBody>(ModuleId.Materials) is { } materials)
        {
            MaterialColorTable.Validate(materials);
        }
        return new(modelId, representation, customize.ToImmutableArray(), equipment, values, parameters);
    }
}
