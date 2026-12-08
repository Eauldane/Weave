using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using Vortice.Direct3D11;
using Texture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace Weave.Appearance;

internal static unsafe class NativeMaterialTextures
{
    private static readonly object Gate = new();

    public static ushort[] Read(Texture* texture)
    {
        if (texture == null || texture->D3D11Texture2D == null) throw new InvalidOperationException("Color table texture is unavailable.");
        lock (Gate)
        {
            using var source = new ID3D11Texture2D((nint)texture->D3D11Texture2D); source.AddRef();
            var description = source.Description;
            if (description.Format != Vortice.DXGI.Format.R16G16B16A16_Float || description.Width != MaterialColorTable.Width || description.Height != MaterialColorTable.Height
                || description.MipLevels != 1 || description.ArraySize != 1 || description.SampleDescription.Count != 1)
                throw new NotSupportedException("Color table texture format is unavailable.");
            description.Usage = ResourceUsage.Staging; description.BindFlags = 0; description.CPUAccessFlags = CpuAccessFlags.Read; description.MiscFlags = 0;
            using var device = source.Device;
            using var staging = device.CreateTexture2D(description);
            using var context = device.ImmediateContext;
            using var multithread = context.QueryInterface<ID3D11Multithread>();
            if (!multithread.GetMultithreadProtected()) multithread.SetMultithreadProtected(true);
            multithread.Enter();
            try
            {
                context.CopyResource(staging, source);
                context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
                try
                {
                    var pitch = checked((int)mapped.RowPitch);
                    return MaterialColorTable.ReadPitched(new ReadOnlySpan<byte>((void*)mapped.DataPointer, checked(pitch * MaterialColorTable.Height)), pitch);
                }
                finally { context.Unmap(staging, 0); }
            }
            finally { multithread.Leave(); }
        }
    }

    public static Texture* Create(ReadOnlySpan<ushort> table)
    {
        if (table.Length != MaterialColorTable.TableHalves) throw new InvalidDataException("Color table is incomplete.");
        var device = Device.Instance();
        if (device == null || Device.MemberFunctionPointers.CreateTexture2D == null || Texture.MemberFunctionPointers.InitializeContents == null)
            throw new InvalidOperationException("Color table texture bindings are unavailable.");
        int* dimensions = stackalloc int[2] { MaterialColorTable.Width, MaterialColorTable.Height };
        var texture = device->CreateTexture2D(dimensions, 1, TextureFormat.R16G16B16A16_FLOAT,
            (TextureFlags)0x80000804, 7);
        if (texture == null) throw new InvalidOperationException("Color table texture creation failed.");
        fixed (ushort* data = table)
        {
            if (texture->InitializeContents(data)) return texture;
        }
        texture->DecRef(); throw new InvalidOperationException("Color table texture upload failed.");
    }
}
