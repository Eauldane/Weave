using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace Weave;

internal sealed unsafe class NativeShaderHooks : IDisposable
{
    private readonly NativeShaderResources resources;
    private Hook<NativeHumanMaterial>? human;
    private Hook<NativeRendererMaterial>? material;
    private Hook<NativeRendererMesh>? mesh;
    private Hook<NativePrepareColor>? color;
    private NativeFaceMaterialHook? face;

    internal NativeShaderHooks(IGameInteropProvider interop, ISigScanner scanner, nint humanTable, NativeShaderResources resources)
    {
        this.resources = resources;
        try
        {
            face = new(scanner);
            human = interop.HookFromAddress<NativeHumanMaterial>(((nint*)humanTable)[64], Human);
            material = interop.HookFromSignature<NativeRendererMaterial>(NativeShaderSignatures.Material, Material);
            mesh = interop.HookFromSignature<NativeRendererMesh>(NativeShaderSignatures.Mesh, Mesh);
            color = interop.HookFromSignature<NativePrepareColor>(NativeShaderSignatures.ColorTable, Color);
            human.Enable(); material.Enable(); mesh.Enable(); color.Enable();
        }
        catch { Dispose(); throw; }
    }
    private nint Human(CharacterBase* model, ModelRenderer.OnRenderMaterialParams* parameters)
    {
        if (!resources.Enabled || parameters == null) return human!.OriginalDisposeSafe(model, parameters);
        using var scope = resources.Borrow(NativeShaderMemory.Material(parameters->Model, parameters->MaterialIndex), NativeShaderPass.Human);
        return human!.OriginalDisposeSafe(model, parameters);
    }
    private nint Material(ModelRenderer* renderer, nint parameters, Material* current, uint index)
    {
        using var scope = resources.Borrow(current == null ? null : current->MaterialResourceHandle, NativeShaderPass.Material, renderer);
        return material!.OriginalDisposeSafe(renderer, parameters, current, index);
    }
    private void Mesh(ModelRenderer* renderer, NativeShaderPayload* payload, uint first, uint second, uint third, uint fourth)
    {
        if (!resources.Enabled) { mesh!.OriginalDisposeSafe(renderer, payload, first, second, third, fourth); return; }
        using var scope = resources.Borrow(NativeShaderMemory.Material(payload), NativeShaderPass.Mesh, renderer);
        mesh!.OriginalDisposeSafe(renderer, payload, first, second, third, fourth);
    }
    private nint Color(MaterialResourceHandle* current, byte first, byte second)
    {
        using var scope = resources.Borrow(current == null || current->Material == null ? null : current, NativeShaderPass.ColorTable);
        return color!.OriginalDisposeSafe(current, first, second);
    }
    public void Dispose() { color?.Dispose(); mesh?.Dispose(); material?.Dispose(); human?.Dispose(); face?.Dispose(); }
}
