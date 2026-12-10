using System.Collections.Concurrent;
using Dalamud.Hooking;
using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using NativeIncomingWeapon = FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer.Delegates.LoadWeapon;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private readonly ThreadLocal<int> ownAppearanceUpdate = new();
    private readonly ConcurrentDictionary<long, AppearanceModel> gameAppearanceChanges = [];
    private readonly ConcurrentDictionary<long, AppearanceModel> changedRetainedModels = [];
    private readonly ConcurrentDictionary<AppearanceModel, byte> implicitTransforms = [];
    private Hook<NativeIncomingEquipment>? incomingArmor, incomingBonus;
    private Hook<NativeIncomingCustomize>? incomingCustomize;
    private Hook<NativeIncomingWeapon>? incomingWeapon;

    private void InstallIncomingHooks()
    {
        try
        {
            incomingArmor = interop.HookFromSignature<NativeIncomingEquipment>(NativeAppearanceSignatures.ArmorUpdate, (model, slot, data) => IncomingEquipment(model, slot, data, false, incomingArmor!.OriginalDisposeSafe));
            incomingBonus = interop.HookFromSignature<NativeIncomingEquipment>(NativeAppearanceSignatures.BonusUpdate, (model, slot, data) => IncomingEquipment(model, slot, data, true, incomingBonus!.OriginalDisposeSafe));
            incomingCustomize = interop.HookFromSignature<NativeIncomingCustomize>(NativeAppearanceSignatures.CustomizeUpdate, IncomingCustomize);
            incomingWeapon = interop.HookFromSignature<NativeIncomingWeapon>(NativeAppearanceSignatures.WeaponUpdate, IncomingWeapon);
            incomingParameterBanks = interop.HookFromSignature<ActorCall>(NativeAppearanceSignatures.ParameterBanks, IncomingParameterBanks);
            if (RaptureGearsetModule.MemberFunctionPointers.EquipGearsetInternal != null)
                gearsetUpdate = interop.HookFromAddress<EquipGearsetCall>((nint)RaptureGearsetModule.MemberFunctionPointers.EquipGearsetInternal, IncomingGearset);
            InstallVisibilityHooks(); InstallCrestHooks(); incomingArmor.Enable(); incomingBonus.Enable(); incomingCustomize.Enable(); incomingWeapon.Enable();
            incomingParameterBanks.Enable(); gearsetUpdate?.Enable();
        }
        catch { StopIncomingHooks(); throw; }
    }
    private void StopIncomingHooks()
    {
        StopCrestHooks(); StopVisibilityHooks();
        incomingParameterBanks?.Dispose(); incomingParameterBanks = null; parameterEpochs.Clear();
        implicitTransforms.Clear();
        gearsetUpdate?.Dispose(); gearsetUpdate = null;
        incomingWeapon?.Dispose(); incomingCustomize?.Dispose(); incomingBonus?.Dispose(); incomingArmor?.Dispose(); incomingWeapon = null; incomingCustomize = null; incomingBonus = null; incomingArmor = null;
        gameAppearanceChanges.Clear(); changedRetainedModels.Clear();
    }
    private AppearanceModel? IncomingModel(nint address)
    {
        if (replayStopping || ownAppearanceUpdate.Value != 0 || ownRebuild.Value != 0) return null;
        var model = replay.FindModel(address);
        if (model is null || !NativeCurrent(model.Actor)) return null;
        var character = (Character*)model.Actor.Identity.Address;
        return (nint)character->DrawObject == address && !GameTransformed(character) ? model : null;
    }
    private ulong IncomingEquipment(nint address, uint slot, ulong* data, bool bonus, NativeIncomingEquipment original)
    {
        var model = IncomingModel(address); if (model is null) return original(address, slot, data);
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion))
            && SelectionCurrent(selection!) && !implicitTransforms.ContainsKey(model) && data != null;
        var character = (Character*)model.Actor.Identity.Address;
        var value = data != null ? *data : 0;
        var changed = false;
        if (apply)
        {
            var incoming = plan!.Incoming!;
            var customize = !bonus && IsHuman((CharacterBase*)address)
                ? new ReadOnlySpan<byte>(&((Human*)address)->Customize, HumanCustomizationLayout.NativeByteCount)
                : default;
            var hatHidden = character->DrawData.IsHatHidden;
            var gameHead = character->DrawData.EquipmentModelIds[0].Value;
            if (!bonus && slot < AppearanceModelEncoding.ArmorCount)
            {
                var live = character->DrawData.EquipmentModelIds[(int)slot].Value;
                var expected = incoming.Equipment(slot, false, live, hatHidden, gameHead, customize);
                apply = NativeAppearanceIncoming.IsGameArmor(slot, value, live, expected, character->DrawData.WeaponData[1].ModelId.Value);
            }
            if (apply)
            {
                var resolved = incoming.Equipment(slot, bonus, value, hatHidden, gameHead, customize);
                changed = resolved != value;
                value = resolved;
            }
        }
        var selectedEquipment = apply && plan!.Incoming!.HasEquipment(slot, bonus);
        var result = changed || selectedEquipment ? original(address, slot, &value) : original(address, slot, data);
        if ((byte)result != 0)
        {
            gameAppearanceChanges[model.Actor.Generation] = model;
            if (changed || selectedEquipment) changedRetainedModels[model.Actor.Generation] = model;
        }
        return result;
    }
    private byte IncomingCustomize(nint address, byte* data, byte skipEquipment)
    {
        var model = IncomingModel(address); if (model is null) return incomingCustomize!.OriginalDisposeSafe(address, data, skipEquipment);
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        if (apply && data != null)
        {
            var character = (Character*)model.Actor.Identity.Address;
            var game = new ReadOnlySpan<byte>(&character->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount);
            var incoming = new ReadOnlySpan<byte>(data, HumanCustomizationLayout.NativeByteCount);
            apply = NativeAppearanceIncoming.IsGameCustomization(plan!.Incoming!, game, incoming);
            if (apply) implicitTransforms.TryRemove(model, out _);
            else implicitTransforms[model] = 0;
        }
        var result = apply ? NativeAppearanceIncoming.Customize(plan!.Incoming!, address, data, skipEquipment, incomingCustomize!.OriginalDisposeSafe)
            : incomingCustomize!.OriginalDisposeSafe(address, data, skipEquipment);
        if (result != 0)
        {
            gameAppearanceChanges[model.Actor.Generation] = model;
            if (apply && plan!.Incoming!.HasCustomization) changedRetainedModels[model.Actor.Generation] = model;
        }
        return result;
    }
    private void IncomingWeapon(DrawDataContainer* drawData, DrawDataContainer.WeaponSlot slot, WeaponModelId weapon, byte redraw, byte second, byte skipGameObject, byte fourth, bool alternate)
    {
        var character = drawData == null ? null : drawData->OwnerObject;
        var model = character == null || character->DrawObject == null ? null : IncomingModel((nint)character->DrawObject);
        if (model is null || implicitTransforms.ContainsKey(model) || !IsHuman((CharacterBase*)model.Address))
        { incomingWeapon!.OriginalDisposeSafe(drawData, slot, weapon, redraw, second, skipGameObject, fourth, alternate); return; }
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        if (apply)
        {
            NativeAppearanceIncoming.Weapon(plan!.Incoming!, drawData, slot, weapon, redraw, second, skipGameObject, fourth, alternate,
                replayGPose && model.Actor.Identity.Index is >= 201 and < 243, WeaponValue(character, 0), incomingWeapon!.OriginalDisposeSafe);
            if (slot == DrawDataContainer.WeaponSlot.OffHand && plan.Incoming!.HasCrest(1) && character->DrawData.WeaponData[1].Weapon != null && IsWeapon((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)character->DrawData.WeaponData[1].Weapon))
            {
                SetCrest(character, (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)model.Address, 1, plan.Incoming.CrestValue(1, 0) != 0);
                changedRetainedModels[model.Actor.Generation] = model;
            }
        }
        else incomingWeapon!.OriginalDisposeSafe(drawData, slot, weapon, redraw, second, skipGameObject, fourth, alternate);
        if ((uint)slot <= 1)
        {
            gameAppearanceChanges[model.Actor.Generation] = model;
            if (apply && plan!.Incoming!.HasWeapon((uint)slot)) changedRetainedModels[model.Actor.Generation] = model;
        }
    }
    private void DrainGameAppearanceChanges()
    {
        foreach (var pair in gameAppearanceChanges.ToArray())
            if (((ICollection<KeyValuePair<long, AppearanceModel>>)gameAppearanceChanges).Remove(pair) && replay.IsCurrent(pair.Value) && NativeCurrent(pair.Value.Actor)) localAppearanceChanges.Add(pair.Key);
        foreach (var pair in changedRetainedModels.Where(p => !replay.IsCurrent(p.Value)).ToArray())
            ((ICollection<KeyValuePair<long, AppearanceModel>>)changedRetainedModels).Remove(pair);
        foreach (var model in implicitTransforms.Keys.Where(model => !replay.IsCurrent(model))) implicitTransforms.TryRemove(model, out _);
    }
}
