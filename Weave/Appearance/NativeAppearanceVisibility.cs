using Dalamud.Hooking;
using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private Hook<NativeIncomingHeadgear>? incomingHeadgear;
    private Hook<NativeIncomingToggle>? incomingWeaponVisibility, incomingSetVisor, incomingEars;
    private Hook<NativeIncomingVisor>? incomingVisor;

    private void InstallVisibilityHooks()
    {
        incomingHeadgear = interop.HookFromSignature<NativeIncomingHeadgear>(NativeAppearanceSignatures.HideHeadgear, IncomingHeadgear);
        incomingWeaponVisibility = interop.HookFromSignature<NativeIncomingToggle>(NativeAppearanceSignatures.HideWeapons,
            (address, value) => IncomingToggle(address, 8, value, incomingWeaponVisibility!.OriginalDisposeSafe));
        incomingSetVisor = interop.HookFromSignature<NativeIncomingToggle>(NativeAppearanceSignatures.SetVisor,
            (address, value) => IncomingToggle(address, 4, value, incomingSetVisor!.OriginalDisposeSafe));
        incomingEars = interop.HookFromSignature<NativeIncomingToggle>(NativeAppearanceSignatures.HideVieraEars,
            (address, value) => IncomingToggle(address, 16, value, incomingEars!.OriginalDisposeSafe));
        incomingVisor = interop.HookFromSignature<NativeIncomingVisor>(NativeAppearanceSignatures.SetupVisor, IncomingVisor);
        incomingHeadgear.Enable(); incomingWeaponVisibility.Enable(); incomingSetVisor.Enable(); incomingEars.Enable(); incomingVisor.Enable();
    }
    private void StopVisibilityHooks()
    {
        incomingVisor?.Dispose(); incomingEars?.Dispose(); incomingSetVisor?.Dispose(); incomingWeaponVisibility?.Dispose(); incomingHeadgear?.Dispose();
        incomingVisor = null; incomingEars = null; incomingSetVisor = null; incomingWeaponVisibility = null; incomingHeadgear = null;
    }
    private AppearanceModel? IncomingDrawData(nint address)
    {
        var drawData = (DrawDataContainer*)address; var character = drawData == null ? null : drawData->OwnerObject;
        return character == null || character->DrawObject == null ? null : IncomingModel((nint)character->DrawObject);
    }
    private void IncomingHeadgear(nint address, uint id, byte hide)
    {
        var model = IncomingDrawData(address);
        if (model is null || id != 0) { incomingHeadgear!.OriginalDisposeSafe(address, id, hide); return; }
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        if (apply) NativeAppearanceIncoming.Headgear(plan!.Incoming!, (DrawDataContainer*)address, id, hide, incomingHeadgear!.OriginalDisposeSafe);
        else incomingHeadgear!.OriginalDisposeSafe(address, id, hide);
        gameAppearanceChanges[model.Actor.Generation] = model;
        if (apply && plan!.Incoming!.HasVisibility(2)) changedRetainedModels[model.Actor.Generation] = model;
    }
    private void IncomingToggle(nint address, byte bit, byte value, NativeIncomingToggle original)
    {
        var model = IncomingDrawData(address); if (model is null) { original(address, value); return; }
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        if (apply) NativeAppearanceIncoming.Toggle(plan!.Incoming!, (DrawDataContainer*)address, bit, value, original);
        else original(address, value);
        gameAppearanceChanges[model.Actor.Generation] = model;
        if (apply && plan!.Incoming!.HasVisibility(bit)) changedRetainedModels[model.Actor.Generation] = model;
    }
    private byte IncomingVisor(nint address, ushort modelId, byte value)
    {
        var model = IncomingModel(address); if (model is null) return incomingVisor!.OriginalDisposeSafe(address, modelId, value);
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        var result = apply ? NativeAppearanceIncoming.Visor(plan!.Incoming!, (Human*)address, modelId, value, incomingVisor!.OriginalDisposeSafe)
            : incomingVisor!.OriginalDisposeSafe(address, modelId, value);
        if (apply && plan!.Incoming!.HasVisibility(4)) changedRetainedModels[model.Actor.Generation] = model;
        return result;
    }
}
