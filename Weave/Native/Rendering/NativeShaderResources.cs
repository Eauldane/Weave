using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeShaderResources
{
    private readonly nint* utility;
    private readonly ResourceRequestRouter router;
    private readonly object[] gates = Enumerable.Range(0, 8).Select(_ => new object()).ToArray();
    internal bool Enabled(ShaderOverrides slots) => (router.ShaderSlots & slots) != 0;
    internal volatile ShaderTimings? Sample;

    internal NativeShaderResources(ISigScanner scanner, ResourceRequestRouter router)
    {
        this.router = router; utility = (nint*)scanner.GetStaticAddressFromSig(NativeSharedResourceSignatures.CharacterUtility);
    }
    internal NativeShaderScope Borrow(MaterialResourceHandle* material, NativeShaderPass pass, ModelRenderer* renderer = null)
    {
        if (material == null || material->Strings == null || material->ShaderPackageResourceHandle == null) return default;
        var slot = NativeShaderMemory.Select(material->ShpkName.AsSpan(), pass);
        if (!Enabled(slot)) return default;
        var index = System.Numerics.BitOperations.TrailingZeroCount((uint)slot);
        return new NativeShaderScope(NativeShaderMemory.Slot((CharacterUtility*)*utility, renderer, slot),
            (nint)material->ShaderPackageResourceHandle, gates[index], Sample);
    }
    internal NativeShaderScope ForSlot(CharacterBase* model, uint slot)
    {
        if (!Enabled(ShaderOverrides.Stockings) || model == null || model->Models == null || slot >= model->SlotCount) return default;
        var current = model->Models[slot];
        if (current == null) return default;
        for (uint index = 0; index < current->MaterialCount; index++)
        {
            var material = NativeShaderMemory.Material(current, index);
            if (material == null || material->Strings == null || !material->ShpkName.AsSpan().SequenceEqual("characterstockings.shpk"u8)) continue;
            return Borrow(material, NativeShaderPass.Slot);
        }
        return default;
    }
}
