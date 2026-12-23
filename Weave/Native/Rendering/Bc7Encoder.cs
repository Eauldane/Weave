using System.Runtime.InteropServices;
using Hexa.NET.DirectXTex;
using Vortice.DXGI;
using Weave.Core;

namespace Weave;

internal static unsafe partial class Bc7Encoder
{
    private const string Library = "DirectXTex.dll";

    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial nint CreateScratchImage();
    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void ScratchImageRelease(nint scratch);
    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial Image* GetImage(nint scratch, nuint mip, nuint item, nuint slice);
    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Compress(Image* input, int format, TexCompressFlags flags, float threshold, nint* output);
    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Compress3(nint device, Image* input, int format, TexCompressFlags flags, float weight, nint* output);
    [LibraryImport(Library)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Decompress(Image* input, int format, nint* output);

    internal static byte[]? Encode(byte[] source, nint device, CancellationToken token, bool manual = false,
        Action<float>? report = null)
    {
        token.ThrowIfCancellationRequested();
        var output = Bc7Texture.Allocate(source, out var chain);
        var format = chain.Format switch
        {
            0x1130 => Format.R8_UNorm,
            0x1131 => Format.A8_UNorm,
            0x1440 => Format.B4G4R4A4_UNorm,
            0x1441 => Format.B5G5R5A1_UNorm,
            0x1450 => Format.B8G8R8A8_UNorm,
            0x1451 => Format.B8G8R8X8_UNorm,
            0x2150 => Format.R32_Float,
            0x2250 => Format.R16G16_Float,
            0x2260 => Format.R32G32_Float,
            0x2460 => Format.R16G16B16A16_Float,
            0x2470 => Format.R32G32B32A32_Float,
            _ => throw new InvalidDataException("Unsupported TEX format."),
        };
        var inputOffset = Bc7Texture.HeaderSize;
        var outputOffset = inputOffset;
        fixed (byte* pixels = source)
        {
            for (var level = 0; level < chain.Mips; level++)
            {
                var width = Math.Max(1u, chain.Width >> level);
                var height = Math.Max(1u, chain.Height >> level);
                var pitch = checked((uint)(chain.LevelBytes(level) / height));
                var rows = device == 0 ? 16u : 128u;
                for (uint y = 0; y < height; y += rows)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(rows, height - y);
                    var image = new Image
                    {
                        Width = width, Height = count, Format = (int)format,
                        RowPitch = pitch, SlicePitch = pitch * count, Pixels = pixels + inputOffset,
                    };
                    var size = (int)(((width + 3) / 4) * ((count + 3) / 4) * 16);
                    if (!EncodeBand(image, device, output.AsSpan(outputOffset, size), manual)) return null;
                    inputOffset += (int)image.SlicePitch;
                    outputOffset += size;
                    if (inputOffset < source.Length)
                        report?.Invoke((float)(inputOffset - Bc7Texture.HeaderSize) / (source.Length - Bc7Texture.HeaderSize));
                }
            }
        }
        if (inputOffset != source.Length || outputOffset != output.Length)
            throw new InvalidDataException("Unexpected BC7 mip layout.");
        return output;
    }

    private static bool EncodeBand(Image input, nint device, Span<byte> output, bool manual)
    {
        const int bc7 = (int)Format.BC7_UNorm;
        var compressed = CreateScratchImage();
        try
        {
            var result = device == 0
                ? Compress(&input, bc7, TexCompressFlags.Bc7Quick, 1, &compressed)
                : Compress3(device, &input, bc7, TexCompressFlags.Parallel, 1, &compressed);
            Marshal.ThrowExceptionForHR(result);
            var blocks = GetImage(compressed, 0, 0, 0);
            if (blocks == null || blocks->Format != bc7 || blocks->SlicePitch != (nuint)output.Length || blocks->Pixels == null)
                throw new InvalidDataException("Unexpected BC7 block count.");
            var decoded = CreateScratchImage();
            try
            {
                Marshal.ThrowExceptionForHR(Decompress(blocks, input.Format, &decoded));
                var colour = GetImage(decoded, 0, 0, 0);
                if (colour == null || colour->Format != input.Format || colour->Pixels == null
                    || colour->Width != input.Width || colour->Height != input.Height
                    || colour->RowPitch != input.RowPitch || colour->SlicePitch != input.SlicePitch) return false;
                var original = new ReadOnlySpan<byte>(input.Pixels, (int)input.SlicePitch);
                var resultPixels = new ReadOnlySpan<byte>(colour->Pixels, (int)colour->SlicePitch);
                if (manual)
                {
                    if (input.Format == (int)Format.B8G8R8A8_UNorm && !Bc7Texture.ValidOwnerBand(original, resultPixels)) return false;
                }
                else if (!Bc7Texture.Acceptable(original, resultPixels)) return false;
                new ReadOnlySpan<byte>(blocks->Pixels, output.Length).CopyTo(output);
                return true;
            }
            finally { ScratchImageRelease(decoded); }
        }
        finally { ScratchImageRelease(compressed); }
    }
}
