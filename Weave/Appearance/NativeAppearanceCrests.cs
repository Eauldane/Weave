using Dalamud.Hooking;
using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private Hook<NativeIncomingToggle>? incomingCrestFlags;
    private Hook<NativeIncomingCrestPacket>? incomingCrestPacket;
    private Hook<NativeIncomingCrest>? incomingHumanCrest, incomingWeaponCrest;
    private readonly ThreadLocal<int> incomingCrestUpdate = new();

    private void InstallCrestHooks()
    {
        var humanTable = (nint*)scanner.GetStaticAddressFromSig(NativeAppearanceSignatures.HumanTable);
        var weaponTable = (nint*)scanner.GetStaticAddressFromSig(NativeAppearanceSignatures.WeaponTable);
        incomingHumanCrest = interop.HookFromAddress<NativeIncomingCrest>(humanTable[109], (model, slot, visible) => IncomingCrestModel(model, slot, visible, false, incomingHumanCrest!.OriginalDisposeSafe));
        incomingWeaponCrest = interop.HookFromAddress<NativeIncomingCrest>(weaponTable[109], (model, slot, visible) => IncomingCrestModel(model, slot, visible, true, incomingWeaponCrest!.OriginalDisposeSafe));
        incomingCrestFlags = interop.HookFromSignature<NativeIncomingToggle>(NativeAppearanceSignatures.CrestFlags, IncomingCrestFlags);
        incomingCrestPacket = interop.HookFromSignature<NativeIncomingCrestPacket>(NativeAppearanceSignatures.CrestPacket, IncomingCrestPacket);
        incomingHumanCrest.Enable(); incomingWeaponCrest.Enable(); incomingCrestFlags.Enable(); incomingCrestPacket.Enable();
    }
    private void StopCrestHooks()
    {
        incomingCrestPacket?.Dispose(); incomingCrestFlags?.Dispose(); incomingWeaponCrest?.Dispose(); incomingHumanCrest?.Dispose();
        incomingCrestPacket = null; incomingCrestFlags = null; incomingWeaponCrest = null; incomingHumanCrest = null;
    }
    private AppearanceModel? IncomingCrestOwner(nint address, bool weapon)
    {
        if (!weapon) return IncomingModel(address);
        if (address == 0) return null;
        var draw = (Weapon*)address;
        var model = IncomingModel((nint)draw->AttachTarget) ?? IncomingModel((nint)((CharacterBase*)draw)->DrawObject.Object.ParentObject);
        return model is not null && ((Character*)model.Actor.Identity.Address)->DrawData.WeaponData[1].Weapon == draw ? model : null;
    }
    private void IncomingCrestModel(nint address, uint slot, byte visible, bool weapon, NativeIncomingCrest original)
    {
        var model = incomingCrestUpdate.Value == 0 ? IncomingCrestOwner(address, weapon) : null;
        if (model is null) { original(address, slot, visible); return; }
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        if (apply) NativeAppearanceIncoming.CrestModel(plan!.Incoming!, address, slot, visible, weapon, original);
        else original(address, slot, visible);
        if (apply && (weapon ? slot == 0 : slot < 5) && plan!.Incoming!.HasCrest(weapon ? 1 : slot + 2)) changedRetainedModels[model.Actor.Generation] = model;
    }
    private void IncomingCrestFlags(nint address, byte flags)
    {
        var model = IncomingDrawData(address); if (model is null) { incomingCrestFlags!.OriginalDisposeSafe(address, flags); return; }
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        incomingCrestUpdate.Value++;
        try
        {
            if (apply) NativeAppearanceIncoming.Crests(plan!.Incoming!, (DrawDataContainer*)address, flags, incomingCrestFlags!.OriginalDisposeSafe);
            else incomingCrestFlags!.OriginalDisposeSafe(address, flags);
        }
        finally { incomingCrestUpdate.Value--; }
        gameAppearanceChanges[model.Actor.Generation] = model;
        if (apply && plan!.Incoming!.HasCrests) changedRetainedModels[model.Actor.Generation] = model;
    }
    private void IncomingCrestPacket(nint address, byte* data)
    {
        var model = IncomingDrawData(address); if (model is null) { incomingCrestPacket!.OriginalDisposeSafe(address, data); return; }
        var selection = replay.Select(model.Actor); var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var apply = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        incomingCrestUpdate.Value++;
        try
        {
            if (apply) NativeAppearanceIncoming.CrestPacket(plan!.Incoming!, (DrawDataContainer*)address, data, incomingCrestPacket!.OriginalDisposeSafe, incomingCrestFlags!.OriginalDisposeSafe);
            else incomingCrestPacket!.OriginalDisposeSafe(address, data);
        }
        finally { incomingCrestUpdate.Value--; }
        gameAppearanceChanges[model.Actor.Generation] = model;
        if (apply && plan!.Incoming!.HasCrests) changedRetainedModels[model.Actor.Generation] = model;
    }
}
