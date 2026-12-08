using System.Collections.Concurrent;
using System.Collections.Immutable;
using CommonSync.Contracts;
using Dalamud.Hooking;
using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private readonly Dictionary<long, string> retainedEffectFailures = [];
    private readonly ConcurrentDictionary<AppearanceModel, long> parameterEpochs = [];
    private Hook<ActorCall>? incomingParameterBanks;
    private delegate nint ColorSetCall(nint model, uint slot);
    private Hook<ColorSetCall>? colorSetUpdate;
    private readonly ThreadLocal<AppearanceReplaySelection<ReplayPlan>?> enablingAppearance = new();
    private delegate int EquipGearsetCall(RaptureGearsetModule* module, int gearset, byte plate);
    private Hook<EquipGearsetCall>? gearsetUpdate;
    private long gearsetRevision;
    public long GearsetRevision => Interlocked.Read(ref gearsetRevision);
    public event Action<int, uint, bool>? GearsetEquipped;

    private int IncomingGearset(RaptureGearsetModule* module, int gearset, byte plate)
    {
        var repeat = module != null && module->CurrentGearsetIndex == gearset;
        var result = gearsetUpdate!.OriginalDisposeSafe(module, gearset, plate);
        if (result == 0 && !replayStopping)
        {
            Interlocked.Increment(ref gearsetRevision);
            if (framework.IsInFrameworkUpdateThread && gearset is >= 0 and < 100 && module != null)
            {
                var entry = module->GetGearset(gearset);
                if (entry != null)
                    try { GearsetEquipped?.Invoke(gearset, entry->ClassJob, repeat); }
                    catch (Exception exception) { log.Debug(exception, "Gearset automation will retry on the framework update."); }
            }
        }
        return result;
    }

    private nint IncomingColorSets(nint address, uint slot)
    {
        var result = colorSetUpdate!.OriginalDisposeSafe(address, slot);
        if (replayStopping || !framework.IsInFrameworkUpdateThread || ownRebuild.Value != 0 || ownAppearanceUpdate.Value != 0 || address == 0) return result;
        var changed = (CharacterBase*)address;
        var model = replay.FindModel(address);
        if (model is null && IsWeapon(changed) && ((Weapon*)changed)->AttachTarget != null)
            model = replay.FindModel((nint)((Weapon*)changed)->AttachTarget);
        if (model is null && enablingAppearance.Value is { } enabling && NativeCurrent(enabling.Actor) && SelectionCurrent(enabling))
        {
            var owner = (Character*)enabling.Actor.Identity.Address;
            var root = (CharacterBase*)owner->DrawObject;
            if (root != null && (changed == root || changed == (CharacterBase*)owner->DrawData.WeaponData[0].Weapon
                || changed == (CharacterBase*)owner->DrawData.WeaponData[1].Weapon))
                model = replay.Track(enabling.Actor, (nint)root);
        }
        if (model is null || !NativeCurrent(model.Actor) || replay.Select(model.Actor) is not { } selection
            || selection.Value.Intent.State.Get<MaterialsBody>(ModuleId.Materials) is not { Rows.Length: > 0 } materials) return result;
        var character = (Character*)model.Actor.Identity.Address;
        var draw = (CharacterBase*)character->DrawObject;
        if ((nint)draw != model.Address || !IsHuman(draw)) return result;
        var kind = changed == draw ? 1 : changed == (CharacterBase*)character->DrawData.WeaponData[0].Weapon ? 2
            : changed == (CharacterBase*)character->DrawData.WeaponData[1].Weapon ? 3 : 0;
        if (kind != 0) RefreshReadyMaterials(selection, model, new(materials.Rows.Where(row => row.DrawObject == kind
            && row.Slot == slot).ToImmutableArray()));
        return result;
    }

    private void RefreshReadyMaterials(AppearanceReplaySelection<ReplayPlan> selection, AppearanceModel model, MaterialsBody? subset = null)
    {
        if (!framework.IsInFrameworkUpdateThread || !NativeCurrent(selection.Actor) || !SelectionCurrent(selection)
            || (subset ?? selection.Value.Intent.State.Get<MaterialsBody>(ModuleId.Materials)) is not { Rows.Length: > 0 } materials) return;
        var plan = selection.Value;
        var character = (Character*)selection.Actor.Identity.Address;
        if (GameTransformed(character) || (nint)character->DrawObject != model.Address
            || !IsHuman((CharacterBase*)model.Address)) return;
        using var mutation = plan.Gate?.Enter(plan.GateVersion);
        if (mutation is null || plan.Lease is { } lease && !lease.CanWrite(plan.LeaseVersion)) return;
        if (ImplicitTransformation(character, model, plan)) return;
        try { RefreshMaterials(ActorHandle(selection.Actor), character, model, plan, materials); }
        catch (Exception exception) { log.Debug(exception, "Material rows will be checked on the framework update."); }
    }

    private void RefreshMaterials(NativeActor actor, Character* character, AppearanceModel model, ReplayPlan plan, MaterialsBody materials)
    {
        var human = (Human*)model.Address;
        var accepted = materials.Rows.Where(row => MaterialUsesCurrentEquipment(character, human, plan, row)).ToImmutableArray();
        if (accepted.IsEmpty) return;
        var entry = ExistingMaterials(actor);
        if (entry is null) { entry = new(actor, new(new MaterialAccess(this, actor)), model); materialPreviews[actor.Index] = entry; }
        entry.Preview.Refresh(new(accepted));
    }

    private static bool MaterialUsesCurrentEquipment(Character* character, Human* human, ReplayPlan plan, MaterialRow row)
    {
        if (row.DrawObject == 1 && row.Slot < AppearanceModelEncoding.ArmorCount)
        {
            var live = character->DrawData.EquipmentModelIds[row.Slot].Value;
            var expected = plan.Incoming!.Equipment(row.Slot, false, live, character->DrawData.IsHatHidden, character->DrawData.EquipmentModelIds[0].Value);
            return NativeAppearanceIncoming.IsGameArmor(row.Slot, human->EquipmentModels[row.Slot].Value, live, expected, character->DrawData.WeaponData[1].ModelId.Value);
        }
        if (row.DrawObject is not (2 or 3)) return true;
        var slot = row.DrawObject - 2;
        var basis = character->DrawData.WeaponData[slot].ModelId.Value;
        var actual = WeaponValue(character, slot);
        var context = new AppearanceWeaponContext(character->DrawData.WeaponData[0].ModelId.Value,
            character->DrawData.WeaponData[1].ModelId.Value, WeaponValue(character, 0), true);
        return actual == basis || actual == plan.Incoming!.Weapon((uint)slot, basis, context);
    }

    private bool ImplicitTransformation(Character* character, AppearanceModel model, ReplayPlan plan)
    {
        if (!implicitTransforms.ContainsKey(model)) return false;
        if (!IsHuman((CharacterBase*)model.Address)) return true;
        var game = new ReadOnlySpan<byte>(&character->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount);
        var drawn = new ReadOnlySpan<byte>(&((Human*)model.Address)->Customize, HumanCustomizationLayout.NativeByteCount);
        if (!NativeAppearanceIncoming.IsGameCustomization(plan.Incoming!, game, drawn)) return true;
        implicitTransforms.TryRemove(model, out _);
        return false;
    }

    private void IncomingParameterBanks(nint address)
    {
        var model = replay.FindModel(address);
        incomingParameterBanks!.OriginalDisposeSafe(address);
        if (model is not null && replay.IsCurrent(model) && NativeCurrent(model.Actor) && (nint)((Character*)model.Actor.Identity.Address)->DrawObject == address)
        {
            parameterEpochs.AddOrUpdate(model, 1, (_, epoch) => epoch + 1);
            if (!framework.IsInFrameworkUpdateThread || ownRebuild.Value != 0 || ownAppearanceUpdate.Value != 0 || replayStopping) return;
            var character = (Character*)model.Actor.Identity.Address;
            if (GameTransformed(character) || implicitTransforms.ContainsKey(model) || !IsHuman((CharacterBase*)address) || replay.Select(model.Actor) is not { } selection
                || selection.Value.Incoming?.Parameters.HasValues != true) return;
            var plan = selection.Value;
            using var mutation = plan.Gate?.Enter(plan.GateVersion);
            if (mutation is null || plan.Lease is { } lease && !lease.CanWrite(plan.LeaseVersion) || !SelectionCurrent(selection)) return;
            try { RefreshParameters(ActorHandle(model.Actor), character, (Human*)address, plan); }
            catch (Exception exception) { log.Debug(exception, "Parameter banks will be checked on the framework update."); }
        }
    }

    private void RefreshRetainedEffects()
    {
        var selections = replay.Selections();
        foreach (var selection in selections)
        {
            var plan = selection.Value; var parameters = plan.Incoming?.Parameters;
            var materials = plan.Intent.State.Get<MaterialsBody>(ModuleId.Materials);
            if (parameters?.HasValues != true && materials?.Rows.Length is not > 0) continue;
            if (PendingScreen(selection.Actor.Generation) || pendingReplay.ContainsKey(selection.Actor.Identity.Index) || pendingRebuildEffects.ContainsKey(selection.Actor.Identity.Index)) continue;
            using var mutation = plan.Gate?.Enter(plan.GateVersion);
            if (mutation is null || plan.Lease is { } lease && !lease.CanWrite(plan.LeaseVersion) || !SelectionCurrent(selection) || !NativeCurrent(selection.Actor)) continue;
            var character = (Character*)selection.Actor.Identity.Address;
            if (GameTransformed(character) || !NativeAppearanceMemory.Ready(character)) continue;
            var model = (CharacterBase*)character->DrawObject;
            if (!IsHuman(model) || ((Human*)model)->SlotNeedsUpdateBitfield != 0) continue;
            var actor = ActorHandle(selection.Actor); var human = (Human*)model;
            var stamp = TrackModel(actor, (nint)model);
            if (ImplicitTransformation(character, stamp, plan)) continue;
            try
            {
                if (parameters?.HasValues == true) RefreshParameters(actor, character, human, plan);
                if (materials?.Rows.Length > 0) RefreshMaterials(actor, character, stamp, plan, materials);
                retainedEffectFailures.Remove(actor.Generation);
            }
            catch (Exception exception)
            {
                if (retainedEffectFailures.GetValueOrDefault(actor.Generation) != exception.Message)
                    log.Error(exception, "Could not refresh retained Weave appearance effects.");
                retainedEffectFailures[actor.Generation] = exception.Message;
            }
        }
        foreach (var generation in retainedEffectFailures.Keys.Where(g => !selections.Any(s => s.Actor.Generation == g)).ToArray()) retainedEffectFailures.Remove(generation);
        foreach (var model in parameterEpochs.Keys.Where(m => !replay.IsCurrent(m))) parameterEpochs.TryRemove(model, out _);
    }

    private void RefreshParameters(NativeActor actor, Character* character, Human* human, ReplayPlan plan)
    {
        var customize = CustomizeBuffer(human); var decal = DecalBuffer(human);
        var parameters = plan.Incoming!.Parameters;
        if (!parameters.Ready(customize, decal) || parameters.Matches(customize, decal)) return;
        var entry = Existing(actor, human) ?? NewPreview(actor, human);
        previews[actor.Index] = entry;
        var values = entry.State.Apply(new(plan.Intent.State.Get<ParametersBody>(ModuleId.Parameters), null), customize, decal, Visibility(character, (CharacterBase*)human));
        Write(character, human, values, customize, decal);
    }
}
