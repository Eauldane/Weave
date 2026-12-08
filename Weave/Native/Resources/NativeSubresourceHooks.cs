using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeSubresourceHooks : IDisposable
{
    private delegate byte OnLoad(ResourceHandle* resource, nint opaque, byte status);
    private delegate byte LoadDependencies(ResourceHandle* resource);
    private readonly ResourceRequestRouter router;
    private Hook<OnLoad>? material, vfx;
    private Hook<LoadDependencies>? textures, shader;

    internal NativeSubresourceHooks(IGameInteropProvider interop, ResourceRequestRouter router)
    {
        this.router = router;
        try
        {
            material = interop.HookFromSignature<OnLoad>(NativeSubresourceSignatures.Material, Material);
            textures = interop.HookFromSignature<LoadDependencies>(NativeSubresourceSignatures.Textures, Textures);
            shader = interop.HookFromSignature<LoadDependencies>(NativeSubresourceSignatures.Shader, Shader);
            vfx = interop.HookFromSignature<OnLoad>(NativeSubresourceSignatures.Vfx, Vfx);
            material.Enable(); textures.Enable(); shader.Enable(); vfx.Enable();
        }
        catch { Dispose(); throw; }
    }
    private byte Material(ResourceHandle* resource, nint opaque, byte status)
    {
        using var scope = NativeResourceContext.Enter(router, resource);
        return material!.OriginalDisposeSafe(resource, opaque, status);
    }
    private byte Textures(ResourceHandle* resource)
    {
        using var scope = NativeResourceContext.Enter(router, resource);
        return textures!.OriginalDisposeSafe(resource);
    }
    private byte Shader(ResourceHandle* resource)
    {
        using var scope = NativeResourceContext.Enter(router, resource);
        return shader!.OriginalDisposeSafe(resource);
    }
    private byte Vfx(ResourceHandle* resource, nint opaque, byte status)
    {
        using var scope = NativeResourceContext.Enter(router, resource);
        return vfx!.OriginalDisposeSafe(resource, opaque, status);
    }
    public void Dispose() { vfx?.Dispose(); shader?.Dispose(); textures?.Dispose(); material?.Dispose(); }
}
