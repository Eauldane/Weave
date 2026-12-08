using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeMetadataHooks : IDisposable
{
    private delegate void Eqp(nint utility, ulong* output, byte* armor);
    private delegate void Eqdp(nint utility, ushort* output, uint set, uint race);
    private delegate ushort Est(ResourceHandle* resource, uint race, uint set);
    private delegate ulong Gmp(nint utility, ulong* output, ushort set);
    private delegate float Height(nint utility, uint clan, uint gender, uint body, uint height);
    private delegate float Tail(nint cmpResource, uint race, uint gender, uint secondClan, uint body, uint length);
    private delegate float* Bust(nint utility, float* output, uint clan, byte gender, uint body, uint size);
    private readonly ResourceRequestRouter router;
    private Hook<Eqp>? eqp;
    private Hook<Eqdp>? equipmentEqdp, accessoryEqdp;
    private Hook<Est>? est;
    private Hook<Gmp>? gmp;
    private Hook<Height>? height;
    private Hook<Tail>? tail;
    private Hook<Bust>? bust;

    public NativeMetadataHooks(IGameInteropProvider interop, ResourceRequestRouter router)
    {
        this.router = router;
        try
        {
            eqp = interop.HookFromSignature<Eqp>(NativeMetadataSignatures.Eqp, EqpDetour);
            equipmentEqdp = interop.HookFromSignature<Eqdp>(NativeMetadataSignatures.EqdpEquip, EquipmentEqdpDetour);
            accessoryEqdp = interop.HookFromSignature<Eqdp>(NativeMetadataSignatures.EqdpAccessory, AccessoryEqdpDetour);
            est = interop.HookFromSignature<Est>(NativeMetadataSignatures.Est, EstDetour);
            gmp = interop.HookFromSignature<Gmp>(NativeMetadataSignatures.Gmp, GmpDetour);
            height = interop.HookFromSignature<Height>(NativeMetadataSignatures.Height, HeightDetour);
            tail = interop.HookFromSignature<Tail>(NativeMetadataSignatures.Tail, TailDetour);
            bust = interop.HookFromSignature<Bust>(NativeMetadataSignatures.Bust, BustDetour);
            eqp.Enable(); equipmentEqdp.Enable(); accessoryEqdp.Enable(); est.Enable(); gmp.Enable(); height.Enable(); tail.Enable(); bust.Enable();
        }
        catch { Dispose(); throw; }
    }
    private void EqpDetour(nint utility, ulong* output, byte* armor)
    {
        eqp!.OriginalDisposeSafe(utility, output, armor);
        var plan = router.Current?.Metadata;
        if (plan is null || !plan.HasEqp && !plan.HasGlobalEqp) return;
        Span<ushort> sets = stackalloc ushort[10];
        for (var i = 0; i < sets.Length; i++) sets[i] = *(ushort*)(armor + i * 8);
        if (plan.HasEqp) *output = plan.ComposeEqp(sets);
        if (plan.HasGlobalEqp) *output = plan.ApplyGlobalEqp(*output, sets);
    }
    private void EquipmentEqdpDetour(nint utility, ushort* output, uint set, uint race)
    {
        equipmentEqdp!.OriginalDisposeSafe(utility, output, set, race);
        if (set <= ushort.MaxValue && race <= ushort.MaxValue && router.Current?.Metadata is { } plan) *output = plan.ApplyEqdp(*output, (ushort)set, (ushort)race, false);
    }
    private void AccessoryEqdpDetour(nint utility, ushort* output, uint set, uint race)
    {
        accessoryEqdp!.OriginalDisposeSafe(utility, output, set, race);
        if (set <= ushort.MaxValue && race <= ushort.MaxValue && router.Current?.Metadata is { } plan) *output = plan.ApplyEqdp(*output, (ushort)set, (ushort)race, true);
    }
    private ushort EstDetour(ResourceHandle* resource, uint race, uint set)
    {
        var utility = CharacterUtility.Instance(); byte type = 0;
        if (utility != null && resource != null)
        {
            if (resource == (ResourceHandle*)utility->FaceSkeletonTemplateResourceHandle) type = 72;
            else if (resource == (ResourceHandle*)utility->HairSkeletonTemplateResourceHandle) type = 73;
            else if (resource == (ResourceHandle*)utility->HeadSkeletonTemplateResourceHandle) type = 74;
            else if (resource == (ResourceHandle*)utility->BodySkeletonTemplateResourceHandle) type = 75;
        }
        return type != 0 && router.Current?.Metadata is { } plan && plan.TryEst((ushort)set, type, (ushort)race, out var value)
            ? value : est!.OriginalDisposeSafe(resource, race, set);
    }
    private ulong GmpDetour(nint utility, ulong* output, ushort set)
    {
        if (router.Current?.Metadata is not { } plan || !plan.TryGmp(set, out var value)) return gmp!.OriginalDisposeSafe(utility, output, set);
        *output = value; return value;
    }
    private float HeightDetour(nint utility, uint clan, uint gender, uint body, uint value)
        => router.Current?.Metadata is { } plan && plan.TryHeight(clan, gender, body, value, out var result) ? result : height!.OriginalDisposeSafe(utility, clan, gender, body, value);
    private float TailDetour(nint cmpResource, uint race, uint gender, uint secondClan, uint body, uint length)
        => router.Current?.Metadata is { } plan && plan.TryTail(race, gender, secondClan, body, length, out var result) ? result : tail!.OriginalDisposeSafe(cmpResource, race, gender, secondClan, body, length);
    private float* BustDetour(nint utility, float* output, uint clan, byte gender, uint body, uint size)
    {
        if (router.Current?.Metadata is { } plan && plan.TryBust(clan, gender, body, size, new Span<float>(output, 3))) return output;
        return bust!.OriginalDisposeSafe(utility, output, clan, gender, body, size);
    }
    public void Dispose()
    {
        eqp?.Dispose(); equipmentEqdp?.Dispose(); accessoryEqdp?.Dispose(); est?.Dispose(); gmp?.Dispose(); height?.Dispose(); tail?.Dispose(); bust?.Dispose();
    }
}
