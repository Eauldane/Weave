using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.File;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal sealed unsafe partial class NativeResourceHooks
{
    private const uint Mdl = 0x006D646C, Tex = 0x00746578, Scd = 0x00736364;
    private static readonly nint LocalModel = new(0xDEADBEEF);
    private delegate nint CheckFileState(nint service, ulong crc);
    private delegate byte ModelExternal(ResourceHandle* handle, FileDescriptor* descriptor, byte state, nint externalHeader);
    private delegate byte OnLoad(ResourceHandle* handle, FileDescriptor* descriptor, byte state);
    private Hook<CheckFileState>? checkFileState;
    private Hook<ModelExternal>? modelExternal;
    private Hook<OnLoad>? textureOnLoad;
    private Hook<OnLoad>? soundOnLoad;
    private delegate* unmanaged<ResourceHandle*, FileDescriptor*, byte, byte> loadModelLocal;
    private delegate* unmanaged<ResourceHandle*, uint, FileDescriptor*, byte, byte> loadTextureLocal;
    private delegate* unmanaged<ResourceHandle*, FileDescriptor*, byte, byte> loadSoundLocal;
    private delegate* unmanaged<ResourceHandle*, void> updateTextureCategory;
    private byte** lodConfiguration;
    internal byte? TextureLevel => lodConfiguration != null && *lodConfiguration != null ? (*lodConfiguration)[0xE] : null;

    private void CreateSubtypeHooks(IGameInteropProvider interop, ISigScanner scanner)
    {
        loadModelLocal = (delegate* unmanaged<ResourceHandle*, FileDescriptor*, byte, byte>)scanner.ScanText(NativeResourceSignatures.LoadMdlLocal);
        loadTextureLocal = (delegate* unmanaged<ResourceHandle*, uint, FileDescriptor*, byte, byte>)scanner.ScanText(NativeResourceSignatures.LoadTexLocal);
        loadSoundLocal = (delegate* unmanaged<ResourceHandle*, FileDescriptor*, byte, byte>)scanner.ScanText(NativeResourceSignatures.LoadScdLocal);
        updateTextureCategory = (delegate* unmanaged<ResourceHandle*, void>)scanner.ScanText(NativeResourceSignatures.TexUpdateCategory);
        lodConfiguration = (byte**)scanner.GetStaticAddressFromSig(NativeResourceSignatures.LodConfig);
        checkFileState = interop.HookFromSignature<CheckFileState>(NativeResourceSignatures.CheckFileState, CheckFileStateDetour);
        modelExternal = interop.HookFromSignature<ModelExternal>(NativeResourceSignatures.LoadMdlExternal, ModelExternalDetour);
        textureOnLoad = interop.HookFromSignature<OnLoad>(NativeResourceSignatures.TexOnLoad, TextureOnLoadDetour);
        soundOnLoad = interop.HookFromSignature<OnLoad>(NativeResourceSignatures.ScdOnLoad, SoundOnLoadDetour);
    }
    private void EnableSubtypeHooks() { checkFileState!.Enable(); modelExternal!.Enable(); textureOnLoad!.Enable(); soundOnLoad!.Enable(); }
    private void DisposeSubtypeHooks() { checkFileState?.Dispose(); modelExternal?.Dispose(); textureOnLoad?.Dispose(); soundOnLoad?.Dispose(); }
    private nint CheckFileStateDetour(nint service, ulong crc)
    {
        if (localChecksums.TryGetValue(crc, out var type)) return type == Mdl ? LocalModel : 0;
        return checkFileState!.OriginalDisposeSafe(service, crc);
    }
    private byte ModelExternalDetour(ResourceHandle* handle, FileDescriptor* descriptor, byte state, nint externalHeader)
    {
        if (externalHeader != LocalModel) return modelExternal!.OriginalDisposeSafe(handle, descriptor, state, externalHeader);
        var result = loadModelLocal(handle, descriptor, state);
        lods.Loaded(handle, descriptor, result);
        return result;
    }
    private byte TextureOnLoadDetour(ResourceHandle* handle, FileDescriptor* descriptor, byte state)
    {
        var local = IsLocal(handle); var result = textureOnLoad!.OriginalDisposeSafe(handle, descriptor, state);
        if (!local) return result;
        uint lod = 0;
        if ((*((byte*)handle + 0x104) & 1) != 0) lod = TextureLod.Select((*lodConfiguration)[0xE]);
        result = loadTextureLocal(handle, lod, descriptor, state); updateTextureCategory(handle); return result;
    }
    private byte SoundOnLoadDetour(ResourceHandle* handle, FileDescriptor* descriptor, byte state)
    {
        var local = IsLocal(handle); var result = soundOnLoad!.OriginalDisposeSafe(handle, descriptor, state);
        return local ? loadSoundLocal(handle, descriptor, state) : result;
    }
}
