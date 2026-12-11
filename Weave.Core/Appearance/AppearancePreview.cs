using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed record AppearancePreviewContext(ImmutableArray<byte> Customize, EquipmentSnapshot Equipment);
public sealed record AppearancePreviewPlan(ParametersBody? Parameters, VisibilityBody? Visibility,
    ImmutableArray<byte>? Customization = null, EquipmentPlan? Equipment = null, MaterialsBody? Materials = null)
{
    private static bool StructuralChange(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        foreach (var field in new[] { 0, 1, 2, 4, 5 })
        {
            var native = HumanCustomizationLayout.NativeByte(field);
            if (before[native] != after[native]) return true;
        }
        return false;
    }
    public static bool RequiresRebuild(AppearanceState state, uint modelId, byte representation, AppearancePreviewContext? context, bool applyModel)
    {
        _ = state.Encode(false);
        if (representation != 0) return true;
        if (state.Get<CustomizationBody>(ModuleId.Customization) is { } customization)
        {
            if (applyModel && (customization.ModelId != modelId || customization.Representation != representation)) return true;
            if (customization.ApplyMask != 0)
            {
                if (customization.Representation != representation || context is null) return true;
                var merged = HumanCustomization.Merge(context.Customize.AsSpan(), customization.Values.AsSpan(), customization.ApplyMask);
                if (StructuralChange(context.Customize.AsSpan(), merged)) return true;
            }
        }
        return state.Get<EquipmentBody>(ModuleId.Equipment)?.NonhumanEquipment is not null
            || (state.Get<VisibilityBody>(ModuleId.Visibility)?.Apply & 10) > 0;
    }

    public static AppearancePreviewPlan Create(AppearanceState state, uint modelId, AppearancePreviewContext? context = null, IItemModelSource? items = null)
    {
        _ = state.Encode(false);
        ImmutableArray<byte>? customization = null; EquipmentPlan? equipment = null;
        foreach (var module in state.Modules.Values)
        {
            switch (module.Body)
            {
                case CustomizationBody c:
                    if (c.ModelId != modelId || c.Representation != 0) throw new NotSupportedException("This customization requires an actor rebuild.");
                    if (c.ApplyMask == 0) break;
                    if (context is null) throw new NotSupportedException("Customization preview is unavailable.");
                    var merged = HumanCustomizationLayout.Merge(context.Customize.AsSpan(), c.Values.AsSpan(), c.ApplyMask);
                    if (StructuralChange(context.Customize.AsSpan(), merged)) throw new NotSupportedException("Race, clan, gender, body and face changes require an actor rebuild.");
                    if (!merged.AsSpan().SequenceEqual(context.Customize.AsSpan())) customization = merged.ToImmutableArray();
                    break;
                case EquipmentBody e when e.NonhumanEquipment is not null || e.Slots.Any(s => (s.Flags & 11) != 0) || e.Bonus.Any(b => b.Apply):
                    if (context is null || items is null) throw new NotSupportedException("Equipment preview is unavailable.");
                    equipment = EquipmentPlan.Create(e, context.Equipment, items, context.Customize.AsSpan()); break;
                case VisibilityBody v when (v.Apply & ~21) != 0:
                    throw new NotSupportedException("Hat and weapon visibility preview is unavailable.");
                case MaterialsBody m:
                    MaterialColorTable.Validate(m); break;
                case ModuleBody body when body.Id is < ModuleId.Customization or > ModuleId.Materials:
                    throw new InvalidDataException("Appearance contains another domain.");
            }
        }
        var parameters = state.Get<ParametersBody>(ModuleId.Parameters); var visibility = state.Get<VisibilityBody>(ModuleId.Visibility);
        var materials = state.Get<MaterialsBody>(ModuleId.Materials);
        return new(parameters?.Parameters.Any(p => p.Apply) == true ? parameters : null, visibility?.Apply != 0 ? visibility : null, customization, equipment,
            materials?.Rows.Any(r => (r.Flags & 1) != 0) == true ? materials : null);
    }
}

public sealed record AppearanceBufferValues(float[] Customize, float[] Decal, byte Visibility);

public sealed class AppearancePreview
{
    public bool HasParameterChanges => customize.Count != 0 || decal.Count != 0;
    public bool HasCustomizeChanges => customize.Count != 0;
    public bool HasDecalChanges => decal.Count != 0;
    private long? parameterEpoch;
    public void ObserveParameterEpoch(long epoch)
    {
        if (parameterEpoch.HasValue && parameterEpoch.Value != epoch) { customize.Clear(); decal.Clear(); }
        parameterEpoch = epoch;
    }
    public void ForgetCustomize() => customize.Clear();
    public void ForgetDecal() => decal.Clear();
    public void ForgetModel() { customize.Clear(); decal.Clear(); visibilityMask &= 1; }
    private readonly Dictionary<int, (float Original, float Written)> customize = [];
    private readonly Dictionary<int, (float Original, float Written)> decal = [];
    private byte visibilityMask;
    private byte originalVisibility;
    private byte writtenVisibility;

    public AppearanceBufferValues Apply(AppearancePreviewPlan plan, ReadOnlySpan<float> currentCustomize, ReadOnlySpan<float> currentDecal, byte currentVisibility)
    {
        var next = new AppearanceBufferValues(currentCustomize.ToArray(), currentDecal.ToArray(), currentVisibility);
        if (plan.Parameters is not null) AppearanceParameterBuffer.Apply(plan.Parameters, next.Customize, next.Decal);
        if (plan.Visibility is { } visibility) next = next with { Visibility = (byte)((currentVisibility & ~visibility.Apply) | (visibility.Values & visibility.Apply)) };
        visibilityMask &= (byte)~(currentVisibility ^ writtenVisibility);
        Track(customize, currentCustomize, next.Customize); Track(decal, currentDecal, next.Decal);
        var changed = (byte)(currentVisibility ^ next.Visibility);
        for (var bit = 1; bit <= 16; bit <<= 1)
        {
            if ((changed & bit) == 0) continue;
            if ((visibilityMask & bit) == 0 || (currentVisibility & bit) != (writtenVisibility & bit))
                originalVisibility = (byte)((originalVisibility & ~bit) | (currentVisibility & bit));
        }
        visibilityMask |= changed; writtenVisibility = (byte)((writtenVisibility & ~changed) | (next.Visibility & changed));
        return next;
    }

    public AppearanceBufferValues Revert(ReadOnlySpan<float> currentCustomize, ReadOnlySpan<float> currentDecal, byte currentVisibility, bool clear = true)
    {
        var next = new AppearanceBufferValues(currentCustomize.ToArray(), currentDecal.ToArray(), currentVisibility);
        Restore(customize, next.Customize); Restore(decal, next.Decal);
        next = next with { Visibility = RevertVisibility(currentVisibility) };
        if (clear) { customize.Clear(); decal.Clear(); visibilityMask = 0; }
        return next;
    }
    public byte RevertVisibility(byte currentVisibility)
    {
        var restored = currentVisibility;
        for (var bit = 1; bit <= 16; bit <<= 1)
            if ((visibilityMask & bit) != 0 && (currentVisibility & bit) == (writtenVisibility & bit))
                restored = (byte)((restored & ~bit) | (originalVisibility & bit));
        return restored;
    }

    private static void Track(Dictionary<int, (float Original, float Written)> changes, ReadOnlySpan<float> current, ReadOnlySpan<float> next)
    {
        foreach (var (index, values) in changes.ToArray()) if (!Same(current[index], values.Written)) changes.Remove(index);
        for (var i = 0; i < current.Length; i++)
        {
            if (Same(current[i], next[i])) continue;
            var original = changes.TryGetValue(i, out var previous) && Same(current[i], previous.Written) ? previous.Original : current[i];
            changes[i] = (original, next[i]);
        }
    }
    private static void Restore(Dictionary<int, (float Original, float Written)> changes, Span<float> current)
    {
        foreach (var (index, values) in changes) if (Same(current[index], values.Written)) current[index] = values.Original;
    }
    private static bool Same(float left, float right) => BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right);
}
