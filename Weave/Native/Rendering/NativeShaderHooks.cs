using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeShaderHooks : IDisposable
{
    private readonly NativeShaderResources resources;
    private Hook<NativeHumanMaterial>? human;
    private Hook<NativeRendererMaterial>? material;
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
            color = interop.HookFromSignature<NativePrepareColor>(NativeShaderSignatures.ColorTable, Color);
            human.Enable(); material.Enable(); color.Enable();
        }
        catch { Dispose(); throw; }
    }
    private nint Human(CharacterBase* model, ModelRenderer.OnRenderMaterialParams* parameters)
    {
        if (!resources.Enabled(ShaderOverrides.Skin) || parameters == null) return human!.OriginalDisposeSafe(model, parameters);
        using var scope = resources.Borrow(NativeShaderMemory.Material(parameters->Model, parameters->MaterialIndex), NativeShaderPass.Human);
        return human!.OriginalDisposeSafe(model, parameters);
    }
    private nint Material(ModelRenderer* renderer, nint parameters, Material* current, uint index)
    {
        if (!resources.Enabled(ShaderOverrides.MaterialPass)) return material!.OriginalDisposeSafe(renderer, parameters, current, index);
        using var scope = resources.Borrow(current == null ? null : current->MaterialResourceHandle, NativeShaderPass.Material, renderer);
        return material!.OriginalDisposeSafe(renderer, parameters, current, index);
    }
    private nint Color(MaterialResourceHandle* current, byte first, byte second)
    {
        if (!resources.Enabled(ShaderOverrides.Legacy)) return color!.OriginalDisposeSafe(current, first, second);
        using var scope = resources.Borrow(current == null || current->Material == null ? null : current, NativeShaderPass.ColorTable);
        return color!.OriginalDisposeSafe(current, first, second);
    }
    public void Dispose() { color?.Dispose(); material?.Dispose(); human?.Dispose(); face?.Dispose(); }
}

internal sealed unsafe class NativeMeshHook : IDisposable
{
    private readonly Hook<NativeRendererMesh> mesh;
    private readonly NativeLodPrototype lods;
    internal RenderSample? Sample { get => lods.Sample; set => lods.Sample = value; }
    internal volatile NativeShaderResources? Resources;

    internal NativeMeshHook(IGameInteropProvider interop, NativeLodPrototype lods)
    {
        this.lods = lods;
        mesh = interop.HookFromSignature<NativeRendererMesh>(NativeShaderSignatures.Mesh, Mesh);
        try { mesh.Enable(); }
        catch { mesh.Dispose(); throw; }
    }

    private void Mesh(ModelRenderer* renderer, NativeShaderPayload* payload, uint first, uint second, uint third, uint fourth)
    {
        if (Sample is { } sample)
        {
            var shared = payload != null ? lods.SharedModel((nint)payload->Resource) : null;
            if (shared != null && payload->Parameters != null)
                lods.SamplePreview((nint)payload->Resource, *(uint*)((byte*)payload->Parameters + 12));
            NativeRenderSample.Record(sample, payload, first, second, third, fourth, shared);
        }
        if (Resources is not { } resources || !resources.Enabled(ShaderOverrides.MeshPass))
        {
            mesh.OriginalDisposeSafe(renderer, payload, first, second, third, fourth);
            return;
        }
        using var scope = resources.Borrow(NativeShaderMemory.Material(payload), NativeShaderPass.Mesh, renderer);
        mesh.OriginalDisposeSafe(renderer, payload, first, second, third, fourth);
    }

    public void Dispose() => mesh.Dispose();
}
