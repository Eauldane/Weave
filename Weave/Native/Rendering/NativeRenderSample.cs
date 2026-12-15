using System.Globalization;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeRenderSample
{
    internal static void Record(RenderSample sample, NativeShaderPayload* payload, uint vertices, uint start, uint indices, uint pass)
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
            if (!sample.Record(new(range, (nint)model, (nint)material, (nint)model->Skeleton,
                    model->EnabledAttributeIndexMask, model->EnabledShapeKeyIndexMask, instances, source))
                || material == null || material->Textures == null) return;
            foreach (var binding in material->TexturesSpan)
            {
                var handle = binding.TextureResourceHandle;
                if (handle == null || ((ResourceHandle*)handle)->LoadState != 7) continue;
                var texture = handle->Texture;
                if (texture == null || texture->D3D11Texture2D == null) continue;
                sample.RecordTexture(new((nint)texture->D3D11Texture2D, texture->AllocatedWidth, texture->AllocatedHeight,
                    (uint)texture->TextureFormat, texture->MipLevel, CacheKey((ResourceHandle*)handle, ".tex"u8)));
            }
        }
        catch (Exception) { sample.Miss(); }
        finally { sample.Exit(); }
    }

    private static ulong CacheKey(ResourceHandle* resource, ReadOnlySpan<byte> extension)
    {
        if (resource->LoadState != 7) return 0;
        ReadOnlySpan<byte> name = resource->FileName.AsSpan();
        if (!name.StartsWith("|weave"u8)) return 0;
        var file = name[(name.LastIndexOf((byte)'/') + 1)..];
        if (file.Length != 68 || !file.EndsWith(extension)) return 0;
        return ulong.TryParse(file[..16], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key) ? key : 0;
    }
}
