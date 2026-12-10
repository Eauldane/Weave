using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private void InspectRebuiltBody(NativeActor actor, Human* human, AppearanceRebuildFrame desired)
    {
        const int torsoSlot = 1;
        const int feetSlot = 4;
        var drawn = new ReadOnlySpan<byte>(&human->Customize, HumanCustomizationLayout.NativeByteCount);
        var model = (CharacterBase*)human;
        var meshSlots = 0;
        List<string>? failed = null;
        for (var slot = torsoSlot; slot <= feetSlot && slot < model->SlotCount; slot++)
        {
            var mesh = model->Models == null ? null : model->Models[slot];
            if (mesh == null) continue;
            meshSlots |= 1 << slot;
            RecordFailure((ResourceHandle*)mesh->ModelResourceHandle);
            if (mesh->Materials != null)
                foreach (var material in mesh->MaterialsSpan)
                    if (material.Value != null) RecordFailure((ResourceHandle*)material.Value->MaterialResourceHandle);
        }
        foreach (var skin in human->SlotSkinMaterials) RecordFailure((ResourceHandle*)skin.Value);

        var expected = desired.Customize.AsSpan();
        var expectsTorso = (ushort)desired.Equipment.Slots[torsoSlot + AppearanceModelEncoding.WeaponCount] != 0;
        if (HumanCustomizationLayout.SameBody(expected, drawn) && (!expectsTorso || (meshSlots & (1 << torsoSlot)) != 0) && failed is null) return;

        log.Warning("Weave body rebuild for actor slot {Slot} requested customization bytes {Expected}, drew {Actual}. Mesh slots: {MeshSlots:X}. Requested armor: {RequestedArmor}. Drawn armor: {DrawnArmor}. Failed resources: {FailedResources}.",
            actor.Index, Convert.ToHexString(expected[..5]), Convert.ToHexString(drawn[..5]), meshSlots,
            string.Join(", ", desired.Equipment.Slots.Skip(torsoSlot + AppearanceModelEncoding.WeaponCount).Take(feetSlot - torsoSlot + 1).Select(word => (word & EquipmentPlan.ArmorItemMask).ToString("X6"))),
            string.Join(", ", human->EquipmentModels[torsoSlot..(feetSlot + 1)].ToArray().Select(armor => (armor.Value & EquipmentPlan.ArmorItemMask).ToString("X6"))),
            failed is null ? "none observed" : string.Join(", ", failed));

        void RecordFailure(ResourceHandle* handle)
        {
            if (handle != null && handle->LoadState is >= 0x09 and <= 0x0D)
                (failed ??= []).Add($"{NativeResourceName.Read(handle)} ({handle->LoadState:X2})");
        }
    }
}
