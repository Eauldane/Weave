using Weave.Core;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace Weave;

internal enum NativeShaderPass { Human, Slot, Material, Mesh, ColorTable }

internal unsafe delegate nint NativeHumanMaterial(CharacterBase* model, ModelRenderer.OnRenderMaterialParams* parameters);
internal unsafe delegate nint NativeRendererMaterial(ModelRenderer* renderer, nint parameters, Material* material, uint index);
internal unsafe delegate void NativeRendererMesh(ModelRenderer* renderer, NativeShaderPayload* payload, uint first, uint second, uint third, uint fourth);
internal unsafe delegate nint NativePrepareColor(MaterialResourceHandle* material, byte first, byte second);

[StructLayout(LayoutKind.Explicit, Size = 0x40)]
internal unsafe struct NativeShaderPayload
{
    [FieldOffset(0)] internal ModelRenderer.OnRenderModelParams* Parameters;
    [FieldOffset(8)] internal ModelResourceHandle* Resource;
    [FieldOffset(0x30)] internal NativeShaderWrapper* Wrapper;
    [FieldOffset(0x3C)] internal ushort MeshIndex;
}

[StructLayout(LayoutKind.Explicit, Size = 0x10)]
internal unsafe struct NativeShaderWrapper
{
    [FieldOffset(8)] internal ShaderPackage* Package;
}

internal static unsafe class NativeShaderMemory
{
    internal static ShaderOverrides Select(ReadOnlySpan<byte> name, NativeShaderPass pass)
    {
        if (pass == NativeShaderPass.Human) return name.SequenceEqual("skin.shpk"u8) ? ShaderOverrides.Skin : ShaderOverrides.None;
        if (pass == NativeShaderPass.Slot) return name.SequenceEqual("characterstockings.shpk"u8) ? ShaderOverrides.Stockings : ShaderOverrides.None;
        if (pass == NativeShaderPass.ColorTable) return name.SequenceEqual("characterlegacy.shpk"u8) ? ShaderOverrides.Legacy : ShaderOverrides.None;
        if (name.SequenceEqual("characterocclusion.shpk"u8) || name.SequenceEqual("hairmask.shpk"u8)) return ShaderOverrides.Mask;
        if (pass == NativeShaderPass.Mesh)
        {
            if (name.SequenceEqual("iris.shpk"u8)) return ShaderOverrides.Iris;
            return name.SequenceEqual("characterstockings.shpk"u8) ? ShaderOverrides.Stockings : ShaderOverrides.None;
        }
        if (name.SequenceEqual("characterglass.shpk"u8)) return ShaderOverrides.Glass;
        if (name.SequenceEqual("charactertransparency.shpk"u8)) return ShaderOverrides.Transparency;
        return name.SequenceEqual("charactertattoo.shpk"u8) ? ShaderOverrides.Tattoo : ShaderOverrides.None;
    }
    internal static nint* Slot(CharacterUtility* utility, ModelRenderer* renderer, ShaderOverrides slot)
    {
        switch (slot)
        {
            case ShaderOverrides.Skin: return utility == null ? null : (nint*)&utility->SkinShaderPackageResourceHandle;
            case ShaderOverrides.Stockings: return utility == null ? null : (nint*)&utility->StockingsShaderPackageResourceHandle;
            case ShaderOverrides.Legacy: return utility == null ? null : (nint*)&utility->LegacyCharacterShaderPackageResourceHandle;
            case ShaderOverrides.Iris: return renderer == null ? null : (nint*)&renderer->IrisShaderPackage;
            case ShaderOverrides.Glass: return renderer == null ? null : (nint*)&renderer->CharacterGlassShaderPackage;
            case ShaderOverrides.Transparency: return renderer == null ? null : (nint*)&renderer->CharacterTransparencyShaderPackage;
            case ShaderOverrides.Tattoo: return renderer == null ? null : (nint*)&renderer->CharacterTattooShaderPackage;
            case ShaderOverrides.Mask: return renderer == null ? null : (nint*)&renderer->CharacterOcclusionShaderPackage;
            default: return null;
        }
    }
    internal static MaterialResourceHandle* Material(Model* model, uint index)
        => model == null || model->Materials == null || index >= model->MaterialCount || model->Materials[index] == null
            ? null : model->Materials[index]->MaterialResourceHandle;
    internal static MaterialResourceHandle* Material(NativeShaderPayload* payload)
    {
        if (payload == null || payload->Parameters == null || payload->Resource == null || payload->Wrapper == null) return null;
        var records = *(byte**)((byte*)payload->Resource + 0xE8);
        if (records == null) return null;
        var index = *(ushort*)(records + payload->MeshIndex * 0x24 + 8);
        var material = Material(payload->Parameters->Model, index);
        return material == null || material->ShaderPackageResourceHandle == null || material->ShaderPackageResourceHandle->ShaderPackage != payload->Wrapper->Package ? null : material;
    }
}
