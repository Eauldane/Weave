using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class AppearanceReplayFrame
{
    public static AppearanceRebuildFrame FromInputs(ActorRebuildInputs inputs, IItemModelSource items, IModelCharaSource models, bool inGPose, bool wet)
    {
        var id = inputs.ModelOverride >= 0 ? inputs.ModelOverride : inputs.ModelId;
        if (id < 0 || !models.TryGetModelType((uint)id, out var type)) throw new InvalidDataException("Current model is unavailable.");
        if (inputs.Customize.Length != HumanCustomizationLayout.NativeByteCount || inputs.Armor.Length != AppearanceModelEncoding.ArmorCount || inputs.Weapons.Length != AppearanceModelEncoding.WeaponCount) throw new InvalidDataException("Actor inputs are incomplete.");
        if (!items.TryGetGlasses(inputs.Glasses, out var glasses)) throw new InvalidDataException("Current facewear is unavailable.");
        if (!items.TryGetGlasses(inputs.Glasses2, out var second)) throw new InvalidDataException("Current second bonus item is unavailable.");
        var equipment = new EquipmentSnapshot(AppearanceModelEncoding.Slots(inputs.Weapons, inputs.Armor), [EquipmentPlan.ItemBits(glasses, false), EquipmentPlan.ItemBits(second, false)],
            (ushort)((inputs.Crests & 63) << 1), inputs.Weapons[0], inputs.Weapons[1], inGPose);
        var visibility = (byte)((wet ? 1 : 0) | ((inputs.Flags1 & 1) == 0 ? 2 : 0) | ((inputs.Flags2 & 16) != 0 ? 4 : 0)
            | ((inputs.Flags2 & 1) == 0 ? 8 : 0) | ((inputs.Flags2 & 32) == 0 ? 16 : 0));
        return new((uint)id, type == 1 ? (byte)0 : (byte)1, inputs.Customize, equipment, visibility, new([]));
    }
}
