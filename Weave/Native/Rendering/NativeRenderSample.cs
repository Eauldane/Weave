using System.Globalization;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeRenderSample
{
    internal static void Record(RenderSample sample, NativeShaderPayload* payload, uint vertices, uint start, uint indices, uint pass,
        SharedLodModel? shared = null)
    {
        if (!sample.TryEnter()) return;
        try
        {
            if (payload == null || payload->Parameters == null || payload->Resource == null || payload->Parameters->Model == null)
            {
                sample.Miss();
                return;
            }
            var model = payload->Parameters->Model;
            var material = NativeShaderMemory.Material(payload);
            var range = new MeshRange((nint)payload->Resource, payload->MeshIndex, vertices, start, indices, pass);
            // ModelRenderer reads from Model, not ModelResourceHandle
            var instances = *((byte*)model + 0x178);
            var source = CacheKey((ResourceHandle*)payload->Resource, ".mdl"u8);
            var level = *(uint*)((byte*)payload->Parameters + 12);
            if (!sample.Record(new(range, (nint)model, (nint)material, (nint)model->Skeleton,
                    model->EnabledAttributeIndexMask, model->EnabledShapeKeyIndexMask, instances, source,
                    level <= 2 ? (byte)level : byte.MaxValue, shared != null,
                    shared?.EstimatedIndicesSaved(range.Mesh, level, indices) ?? 0, shared == null && IsVanilla(payload->Resource)))
                || material == null || material->Textures == null) return;
            foreach (var binding in material->TexturesSpan)
            {
                var handle = binding.TextureResourceHandle;
                if (handle == null) continue;
                var resource = (ResourceHandle*)handle;
                var state = resource->LoadState;
                if (state != 7)
                {
                    sample.Trace?.ObserveBinding((nint)handle, state);
                    continue;
                }
                var texture = handle->Texture;
                if (texture == null || texture->D3D11Texture2D == null) continue;
                ref var header = ref handle->Header;
                var unsupported = (header.Type & TextureFlags.TextureTypeMask) != TextureFlags.TextureType2D
                    || header.Depth > 1 || header.ArraySize > 1;
                var bindingInfo = default(TextureBinding);
                ReadOnlySpan<byte> name = resource->FileName.AsSpan();
                if (sample.Trace is { } trace && name.StartsWith("|weave-asset-"u8))
                {
                    var levels = header.LodOffsets;
                    var mips = header.MipCountAndFlag & 63;
                    var multiple = !unsupported && levels[0] < mips &&
                        ((levels[1] < mips && levels[1] != levels[0]) || (levels[2] < mips && levels[2] != levels[0]));
                    bindingInfo = new(trace.Identify((nint)handle), resource->UserData, multiple);
                    trace.ObserveBinding((nint)handle, state);
                }
                sample.RecordTexture(new((nint)texture->D3D11Texture2D, texture->AllocatedWidth, texture->AllocatedHeight,
                    (uint)texture->TextureFormat, texture->MipLevel, CacheKey(name, ".tex"u8),
                    (nint)material, new(header.Width, header.Height, handle->ChangeLod, unsupported, name.StartsWith("chara/"u8)), bindingInfo));
            }
        }
        catch (Exception) { sample.Miss(); }
        finally { sample.Exit(); }
    }

    internal static bool IsVanilla(ModelResourceHandle* model)
    {
        var resource = (ResourceHandle*)model;
        return resource != null && resource->LoadState == 7 && resource->Type.Value == (uint)ResourceHandleType.HandleCategory.Chara
            && LodDistance.IsVanillaModelPath(resource->FileName.AsSpan());
    }

    private static ulong CacheKey(ResourceHandle* resource, ReadOnlySpan<byte> extension)
        => resource->LoadState == 7 ? CacheKey(resource->FileName.AsSpan(), extension) : 0;

    private static ulong CacheKey(ReadOnlySpan<byte> name, ReadOnlySpan<byte> extension)
    {
        if (!name.StartsWith("|weave"u8)) return 0;
        var file = name[(name.LastIndexOf((byte)'/') + 1)..];
        if (file.Length != 68 || !file.EndsWith(extension)) return 0;
        return ulong.TryParse(file[..16], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key) ? key : 0;
    }
}
