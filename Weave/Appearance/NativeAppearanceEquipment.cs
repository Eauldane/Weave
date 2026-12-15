using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Weave.Core;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    internal Task ApplyChangedHair(NativeActor actor, ChangedCustomization hair, GameCustomizationData customization, CancellationToken token)
        => framework.RunOnFrameworkThread(() =>
        {
            const int hairField = 6;
            Check(token);
            var character = Character(actor);
            var model = Model(character);
            if (!IsHuman(model)) throw new InvalidOperationException("The current actor cannot change hairstyles.");
            var current = HumanCustomization.Expand(new ReadOnlySpan<byte>(&((Human*)model)->Customize, HumanCustomizationLayout.NativeByteCount));
            if (hair.RaceCode != ChangedCustomization.PlayerRaceCode(current[0], current[4], current[1])
                || !customization.Get(current.AsSpan(), hairField).Choices.Any(choice => choice.Value == hair.Model))
                throw new InvalidOperationException("This hairstyle is unavailable for the current character.");

            var modelId = ActiveRebuild(actor, model)?.Desired.ModelId ?? EffectiveModelId(character);
            var body = new CustomizationBody(modelId, 0, current.SetItem(hairField, (byte)hair.Model), 1UL << hairField);
            RebuildCore(actor, AppearanceReplayIntent.Empty.State.With(body), token, applyModel: false);
        });

    internal Task ApplyChangedItem(NativeActor actor, uint id, byte slot, CancellationToken token)
        => framework.RunOnFrameworkThread(() =>
        {
            Check(token);
            var character = Character(actor);
            var model = Model(character);
            if (!IsHuman(model)) throw new InvalidOperationException("The current actor cannot wear equipment.");

            ImmutableArray<EquipmentSlot> slots = slot == 0 && items.TryGetEquipmentModel(1, id, out _)
                ? [new(slot, id, 0, 0, 1), new(1, id, 0, 0, 1)] : [new(slot, id, 0, 0, 1)];
            var equipment = new EquipmentBody(slots, [], null);
            if (slot < AppearanceModelEncoding.WeaponCount)
            {
                var context = Context(character, (Human*)model);
                if (!EquipmentPlan.Create(equipment, context.Equipment, items).Changes.Any(change => change.Slot == slot))
                    throw new InvalidOperationException("This weapon is incompatible with the current job.");
            }

            var patch = AppearanceReplayIntent.Empty.State.With(equipment);
            RebuildCore(actor, patch, token, applyModel: false);
        });

    internal bool IsWearing(NativeActor actor, byte slot, ulong id)
    {
        if (!items.TryGetEquipmentModel(slot, id, out var expected) || !IsCurrent(actor)) return false;
        var character = (Character*)actor.Address;
        var model = (CharacterBase*)character->DrawObject;
        if (model == null || model->DrawObject.Object.GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase || !IsHuman(model)) return false;
        var value = slot < 2 ? WeaponValue(character, slot) : ArmorValue((Human*)character->DrawObject, slot - 2);
        var actual = slot < 2
            ? new ItemModel((ushort)value, (ushort)(value >> 16), (byte)(value >> EquipmentPlan.WeaponVariantShift))
            : new ItemModel((ushort)value, 0, (byte)(value >> EquipmentPlan.ArmorVariantShift));
        return actual == expected;
    }

    private AppearancePreviewContext Context(Character* actor, Human* human)
    {
        var slots = ImmutableArray.CreateBuilder<ulong>(AppearanceModelEncoding.SlotCount); slots.Add(WeaponValue(actor, 0)); slots.Add(WeaponValue(actor, 1));
        for (var i = 0; i < AppearanceModelEncoding.ArmorCount; i++) slots.Add(ArmorValue(human, i));
        var offhand = actor->DrawData.WeaponData[1].Weapon; ushort crests = (ushort)((human->SlotFreeCompanyCrestBitfield & 31) << 2);
        if (offhand != null && IsWeapon((CharacterBase*)offhand) && (offhand->SlotFreeCompanyCrestBitfield & 1) != 0) crests |= 2;
        var equipment = new EquipmentSnapshot(slots.ToImmutable(), [BonusValue(human, 0), BonusValue(human, 1)], crests,
            actor->DrawData.WeaponData[0].ModelId.Value, actor->DrawData.WeaponData[1].ModelId.Value, clientState.IsGPosing && actor->ObjectIndex is >= 201 and < 243);
        return new(new ReadOnlySpan<byte>(&human->Customize, HumanCustomizationLayout.NativeByteCount).ToArray().ToImmutableArray(), equipment);
    }
    private static ulong WeaponValue(Character* actor, int slot)
    {
        var weapon = actor->DrawData.WeaponData[slot].Weapon;
        return weapon != null && IsWeapon((CharacterBase*)weapon)
            ? (ulong)weapon->ModelSetId | (ulong)weapon->SecondaryId << 16 | (ulong)weapon->Variant << 32 | (ulong)weapon->Stain0 << 48 | (ulong)weapon->Stain1 << 56
            : actor->DrawData.WeaponData[slot].ModelId.Value;
    }
    private static ulong ArmorValue(Human* human, int slot)
        => human->ChangedEquipData != null && (human->SlotNeedsUpdateBitfield & (1u << slot)) != 0 ? *(ulong*)(human->ChangedEquipData + slot * 32) : human->EquipmentModels[slot].Value;
    private static ulong BonusValue(Human* human, int slot)
        => human->ChangedEquipData != null && (human->SlotNeedsUpdateBitfield & (1u << (16 + slot))) != 0 ? *(ulong*)(human->ChangedEquipData + (slot + 10) * 32 + 8) : human->GlassesModels[slot].Value;

    private void CheckBindings(Character* actor, Human* human, AppearancePreviewPlan plan)
    {
        if (plan.Customization is not null && incomingCustomize is null) throw new InvalidOperationException("Customization binding is unavailable.");
        foreach (var change in plan.Equipment?.Changes ?? [])
        {
            var available = !change.Bonus && change.Slot < 2 ? incomingWeapon is not null : (*(nint**)human)[change.Bonus ? 70 : 69] != 0;
            if (!available) throw new InvalidOperationException("Equipment binding is unavailable.");
        }
        foreach (var crest in plan.Equipment?.Crests ?? [])
        {
            var model = crest.Slot == 1 ? (CharacterBase*)actor->DrawData.WeaponData[1].Weapon : (CharacterBase*)human;
            var clearingOffhand = crest.Slot == 1 && plan.Equipment!.Changes.Any(c => !c.Bonus && c.Slot == 1 && (ushort)c.Value == 0);
            if (clearingOffhand && crest.Value) throw new InvalidDataException("An empty weapon cannot display a crest.");
            if (model == null && !crest.Value) continue;
            if (model == null || (*(nint**)model)[109] == 0) throw new InvalidOperationException("Crest model is unavailable.");
        }
    }

    private void WriteModels(Character* actor, Human* human, AppearancePreviewContext context, AppearancePreviewPlan plan, NativeFieldUndo undo)
    {
        if (plan.Customization is { } customize)
        {
            UpdateCustomize(human, customize.AsSpan());
            var before = HumanCustomization.Expand(context.Customize.AsSpan()); var after = HumanCustomization.Expand(customize.AsSpan());
            for (var i = 0; i < HumanCustomizationLayout.FieldCount; i++) undo.Record(64 + i, byte.MaxValue, before[i], after[i]);
        }
        foreach (var change in plan.Equipment?.Changes ?? [])
        {
            QueueEquipment(actor, human, change);
            var itemMask = change.Slot < 2 && !change.Bonus ? EquipmentPlan.WeaponItemMask : EquipmentPlan.ArmorItemMask;
            var stains = change.Slot < 2 && !change.Bonus ? EquipmentPlan.WeaponStainMask : EquipmentPlan.ArmorStainMask;
            var target = change.Bonus ? 16 + change.Slot : change.Slot;
            undo.Record(target, change.Mask & itemMask, change.Before, change.Value); undo.Record(target, change.Mask & stains, change.Before, change.Value);
        }
        foreach (var crest in plan.Equipment?.Crests ?? [])
        {
            SetCrest(actor, human, crest.Slot, crest.Value); undo.Record(32 + crest.Slot, 1, crest.Before ? 1UL : 0, crest.Value ? 1UL : 0);
        }
    }
    private void RestoreModels(Character* actor, Human* human, NativeFieldUndo undo)
    {
        var context = Context(actor, human); var logical = HumanCustomization.Expand(context.Customize.AsSpan()).ToArray(); var changed = false;
        foreach (var target in undo.Targets.Where(t => t >= 64))
        {
            var index = target - 64; var restored = (byte)undo.Restore(target, logical[index]); changed |= restored != logical[index]; logical[index] = restored;
        }
        if (changed) UpdateCustomize(human, HumanCustomization.Merge(context.Customize.AsSpan(), logical, HumanCustomization.AllFields));
        foreach (var target in undo.Targets.Where(t => t >= 64).ToArray()) undo.Forget(target);
        foreach (var target in undo.Targets.Where(t => t < 32).ToArray())
        {
            var bonus = target >= 16; var slot = (byte)(bonus ? target - 16 : target);
            var before = bonus ? BonusValue(human, slot) : slot < 2 ? WeaponValue(actor, slot) : ArmorValue(human, slot - 2);
            var restored = undo.Restore(target, before);
            if (restored != before) QueueEquipment(actor, human, new(slot, bonus, before, restored, ulong.MaxValue));
            undo.Forget(target);
        }
        foreach (var target in undo.Targets.Where(t => t is >= 32 and < 64).ToArray())
        {
            var slot = (byte)(target - 32); var current = (context.Equipment.Crests & (1 << slot)) != 0 ? 1UL : 0;
            var restored = undo.Restore(target, current); if (restored != current) SetCrest(actor, human, slot, restored != 0); undo.Forget(target);
        }
    }
    private bool QueueEquipment(Character* actor, Human* human, EquipmentChange change)
    {
        ownAppearanceUpdate.Value++;
        try
        {
            var before = change.Bonus ? BonusValue(human, change.Slot) : change.Slot < 2 ? WeaponValue(actor, change.Slot) : ArmorValue(human, change.Slot - 2);
            var value = change.Merge(before);
            if (value == before) return false;
            if (!change.Bonus && change.Slot < 2)
            {
                incomingWeapon!.OriginalDisposeSafe(&actor->DrawData, (DrawDataContainer.WeaponSlot)change.Slot, new WeaponModelId { Value = value }, 1, 0, 1, 0, false); return true;
            }
            var entry = new EquipmentModelId { Value = value };
            var update = (delegate* unmanaged<Human*, uint, EquipmentModelId*, byte>)(*(nint**)human)[change.Bonus ? 70 : 69];
            if (update(human, change.Bonus ? change.Slot : (uint)(change.Slot - 2), &entry) == 0) throw new InvalidOperationException("Native equipment update was rejected.");
            return true;
        }
        finally { ownAppearanceUpdate.Value--; }
    }
    private void UpdateCustomize(Human* human, ReadOnlySpan<byte> customize)
    {
        ownAppearanceUpdate.Value++;
        try
        {
            var data = new Human.DrawData { AnimationVariant = human->AnimationVariant };
            customize.CopyTo(new Span<byte>(&data.CustomizeData, HumanCustomizationLayout.NativeByteCount));
            var oldHair = human->HairId; human->HairId = 0;
            if (incomingCustomize!.OriginalDisposeSafe((nint)human, (byte*)(&data), 1) == 0) { human->HairId = oldHair; throw new InvalidOperationException("Native customization update was rejected."); }
        }
        finally { ownAppearanceUpdate.Value--; }
    }
    private void SetCrest(Character* actor, Human* human, byte slot, bool value)
    {
        var model = slot == 1 ? (CharacterBase*)actor->DrawData.WeaponData[1].Weapon : (CharacterBase*)human;
        if (model == null && !value) return;
        if (model == null) throw new InvalidOperationException("Crest model is unavailable.");
        var update = slot == 1 ? incomingWeaponCrest : incomingHumanCrest;
        update!.OriginalDisposeSafe((nint)model, slot == 1 ? 0U : (uint)(slot - 2), value ? (byte)1 : (byte)0);
    }
}
