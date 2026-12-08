using System.Collections.Immutable;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Weave.Core;

namespace Weave;

internal readonly record struct NativeModelMetadataTarget(uint Slot, nint Model, nint Resource);
internal sealed record NativeModelMetadataSnapshot(ImmutableArray<ShapeModelState> States, ImmutableArray<NativeModelMetadataTarget> Targets);
internal static unsafe class NativeModelMetadata
{
    private static readonly uint[] Slots = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 16, 10, 11, 12];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static NativeModelMetadataSnapshot Capture(Human* human)
    {
        var states = ImmutableArray.CreateBuilder<ShapeModelState>(); var targets = ImmutableArray.CreateBuilder<NativeModelMetadataTarget>();
        if (human->Models == null) return new([], []);
        foreach (var slot in Slots)
        {
            if (slot >= human->SlotCount) continue;
            var model = human->Models[slot]; if (model == null || model->ModelResourceHandle == null) continue;
            var shapes = ImmutableDictionary.CreateBuilder<string, byte>(StringComparer.Ordinal);
            var attributes = ImmutableDictionary.CreateBuilder<string, byte>(StringComparer.Ordinal);
            if (model->ModelResourceHandle->Shapes.LongCount != 0)
                foreach (var (key, index) in model->ModelResourceHandle->Shapes)
                    if (index is >= 0 and < 32 && Name(key.Value) is { } name && ShapeAttributePlan.IsCustomShape(name)) shapes.TryAdd(name, (byte)index);
            if (model->ModelResourceHandle->Attributes.LongCount != 0)
                foreach (var (key, index) in model->ModelResourceHandle->Attributes)
                    if (index is >= 0 and < 32 && Name(key.Value) is { } name && (ShapeAttributePlan.IsCustomAttribute(name) || name.StartsWith("atr_", StringComparison.Ordinal))) attributes.TryAdd(name, (byte)index);
            var imc = slot < 10 ? *(ushort*)((byte*)human + 0xAAC + slot * 6) : (ushort)0;
            states.Add(new(slot, ModelId(human, slot), imc, model->EnabledShapeKeyIndexMask, model->EnabledAttributeIndexMask, shapes.ToImmutable(), attributes.ToImmutable()));
            targets.Add(new(slot, (nint)model, (nint)model->ModelResourceHandle));
        }
        return new(states.ToImmutable(), targets.ToImmutable());
    }
    internal static void Apply(Human* human, NativeModelMetadataSnapshot snapshot, ShapeAttributePlan plan)
    {
        var states = ImmutableArray.CreateBuilder<ShapeModelState>(); var targets = ImmutableArray.CreateBuilder<NativeModelMetadataTarget>();
        for (var i = 0; i < snapshot.Targets.Length; i++)
        {
            var target = snapshot.Targets[i];
            if (Current(human, target) == null) continue;
            var state = snapshot.States[i];
            var imc = state.Slot < 10 ? *(ushort*)((byte*)human + 0xAAC + state.Slot * 6) : (ushort)0;
            states.Add(state with { ModelId = ModelId(human, state.Slot), ImcAttributes = imc }); targets.Add(target);
        }
        var masks = plan.Apply(human->RaceSexId, states.ToImmutable());
        for (var i = 0; i < masks.Length; i++)
        {
            var mask = masks[i]; var model = Current(human, targets[i]); if (model == null) continue;
            var flags = (uint*)((byte*)model + 0x28);
            var shapes = model->EnabledShapeKeyIndexMask | mask.ShapeSet; var attributes = model->EnabledAttributeIndexMask & ~mask.AttributeClear;
            if (model->EnabledShapeKeyIndexMask != shapes) { model->EnabledShapeKeyIndexMask = shapes; *flags |= 4; }
            if (model->EnabledAttributeIndexMask != attributes) { model->EnabledAttributeIndexMask = attributes; *flags |= 2; }
        }
    }
    private static FFXIVClientStructs.FFXIV.Client.Graphics.Render.Model* Current(Human* human, NativeModelMetadataTarget target)
    {
        if (target.Slot >= human->SlotCount || human->Models == null) return null;
        var model = human->Models[target.Slot];
        return (nint)model == target.Model && model != null && (nint)model->ModelResourceHandle == target.Resource ? model : null;
    }
    private static ushort ModelId(Human* human, uint slot)
    {
        if (slot < 10) return human->ChangedEquipData != null ? *(ushort*)(human->ChangedEquipData + slot * 32) : human->EquipmentModels[(int)slot].Id;
        if (slot == 16) return human->ChangedEquipData != null ? *(ushort*)(human->ChangedEquipData + 10 * 32 + 8) : human->Glasses0.Id;
        return slot switch { 10 => human->HairId, 11 => human->FaceId, 12 => human->TailEarId, _ => 0 };
    }
    private static string? Name(byte* source)
    {
        if (source == null) return null;
        var length = 0; while (length <= 30 && source[length] != 0) length++;
        if (length is 0 or > 30) return null;
        try { return Utf8.GetString(new ReadOnlySpan<byte>(source, length)); }
        catch (DecoderFallbackException) { return null; }
    }
}
