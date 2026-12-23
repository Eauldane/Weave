using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;
using Weave.Core;

namespace Weave;

internal unsafe sealed class NativeTextureTrial
{
    private readonly delegate* unmanaged<ResourceManager*, ResourceHandle*, nint> add, remove;
    private readonly delegate* unmanaged<ResourceHandle*, byte, int, int> select;
    internal readonly nint Update;

    internal NativeTextureTrial(ISigScanner scanner)
    {
        _ = scanner.ScanText(NativeResourceSignatures.ResourceUpdateLock);
        add = (delegate* unmanaged<ResourceManager*, ResourceHandle*, nint>)scanner.ScanText(NativeResourceSignatures.RegisterLod);
        remove = (delegate* unmanaged<ResourceManager*, ResourceHandle*, nint>)scanner.ScanText(NativeResourceSignatures.UnregisterLod);
        select = (delegate* unmanaged<ResourceHandle*, byte, int, int>)scanner.ScanText(NativeResourceSignatures.SelectLod);
        Update = scanner.ScanText(NativeResourceSignatures.TextureLodUpdate);
    }

    [DllImport("kernel32.dll")]
    private static extern int TryEnterCriticalSection(void* address);
    [DllImport("kernel32.dll")]
    private static extern void LeaveCriticalSection(void* address);
    
    private readonly ref struct Guard
    {
        internal readonly ResourceManager* Manager;
        private readonly void* resourceLock;

        internal Guard(ResourceHandle* resource)
        {
            var manager = ResourceManager.Instance();
            if (manager == null || resource->LoadStateCriticalSection == null) return;
            var gate = (byte*)manager + 0x30;
            if (TryEnterCriticalSection(gate) == 0) return;
            if (TryEnterCriticalSection(resource->LoadStateCriticalSection) == 0)
            {
                LeaveCriticalSection(gate);
                return;
            }
            Manager = manager;
            resourceLock = resource->LoadStateCriticalSection;
        }

        public void Dispose()
        {
            if (Manager == null) return;
            LeaveCriticalSection(resourceLock);
            LeaveCriticalSection((byte*)Manager + 0x30);
        }
    }

    internal sealed class Session(nint handle, SafeFileHandle file, IDisposable usage, TextureChain full)
    {
        internal readonly nint Handle = handle;
        internal readonly SafeFileHandle File = file;
        internal readonly IDisposable Usage = usage;
        internal readonly TextureChain Full = full;
        internal bool Automatic;
        internal readonly byte[] Previous = new byte[12];
        internal nint Allocation;
        internal string? Diagnostic;
        internal int AsyncReads, SyncReads;
        internal long Deadline = Environment.TickCount64 + 10000;
        internal long ReadStart, ReadEnd;
        internal volatile bool Requested;
        internal bool Reduced, Restoring;

        private int fileState;
        internal bool Reading => Volatile.Read(ref fileState) == 1;
        internal bool TryBorrow() => Interlocked.CompareExchange(ref fileState, 1, 0) == 0;
        internal void ReturnFile() => Volatile.Write(ref fileState, 0);
        internal bool TryClose() => Interlocked.CompareExchange(ref fileState, -1, 0) == 0;
    }

    internal static ReadOnlySpan<byte> Header(TextureResourceHandle* handle)
        => new(&handle->Header, TexturePreviewSource.HeaderSize);

    internal static TextureChain Allocation(TextureResourceHandle* handle)
    {
        var t = handle->Texture;
        return t == null || t->D3D11Texture2D == null ? default :
            new(t->AllocatedWidth, t->AllocatedHeight, (uint)t->TextureFormat, t->MipLevel);
    }

    private static TextureChain Inspect(TextureResourceHandle* handle, Session session)
    {
        var t = handle->Texture;
        var kernel = t == null ? default : new TextureChain(t->AllocatedWidth, t->AllocatedHeight, (uint)t->TextureFormat, t->MipLevel);
        var gpu = default(TextureChain);
        if (t != null && t->D3D11Texture2D != null)
        {
            using var source = new ID3D11Texture2D((nint)t->D3D11Texture2D);
            source.AddRef();
            var desc = source.Description;
            gpu = new(desc.Width, desc.Height, kernel.Format, (int)desc.MipLevels);
        }
        var levels = (byte*)handle + 0x6C;
        if (session.Diagnostic == null && (kernel != gpu || !gpu.Supported || levels[0] == 2 && !session.Reduced))
            session.Diagnostic = $"Selected/requested/committed {levels[0]}/{levels[1]}/{levels[3]}, kernel {kernel.Width}x{kernel.Height}x{kernel.Mips}, format {kernel.Format:X}, D3D {gpu.Width}x{gpu.Height}x{gpu.Mips}.";
        return gpu;
    }

    internal bool Start(Session session, ReadOnlySpan<byte> header, NativeResourceHooks hooks, string? request = null)
    {
        var resource = (ResourceHandle*)session.Handle;
        var texture = (TextureResourceHandle*)resource;
        var table = *(nint**)resource;
        var bytes = (byte*)resource;
        if (table[9] != (nint)select || table[14] != Update || ResourceHandle.MemberFunctionPointers.IncRef == null
            || ResourceHandle.MemberFunctionPointers.DecRef == null || ResourceManager.Instance() == null)
            throw new InvalidOperationException("The texture preview bindings are unavailable.");
        using var guard = new Guard(resource);
        if (guard.Manager == null) return false;
        if (resource->ReadState != 2 || resource->LoadState != 7 || resource->RefCount == 0
            || resource->FileType != 0x746578 || resource->Type.Category != ResourceHandleType.HandleCategory.Chara
            || hooks.TextureLevel != 0 || texture->ChangeLod || bytes[0x78] != 0 || resource->UserData is not (0 or 255)
            || !Header(texture).SequenceEqual(header) || Allocation(texture) != session.Full
            || request != null && NativeResourceName.Read(resource) != request)
            throw new InvalidOperationException("The texture is no longer ready at its original resolution.");

        new ReadOnlySpan<byte>(bytes + 0x6C, 12).CopyTo(session.Previous);
        session.Allocation = (nint)texture->Texture->D3D11Texture2D;
        if (resource->IncRef() != resource) throw new InvalidOperationException("Could not retain the texture.");
        hooks.TrackTrial(session);
        select(resource, 0, 1);
        add(guard.Manager, resource);
        return true;
    }

    internal bool Poll(Session session, NativeResourceHooks hooks, bool restore, bool shutdown,
        out TextureChain allocation, out string? error, bool holdFull = false)
    {
        error = null;
        allocation = default;
        if (shutdown && ResourceManager.Instance() == null)
        {
            if (!session.TryClose()) return false;
            hooks.ForgetTrial(session);
            session.File.Dispose();
            session.Usage.Dispose();
            error = "Texture preview stopped during shutdown.";
            return true;
        }
        var resource = (ResourceHandle*)session.Handle;
        var texture = (TextureResourceHandle*)resource;
        var bytes = (byte*)resource;
        using (var guard = new Guard(resource))
        {
            if (guard.Manager == null || session.Reading) return false;
            if (!shutdown && (resource->ReadState != 2 || resource->LoadState < 7)) return false;
            if (!shutdown && (resource->UserData == 0 && bytes[0x6F] == 2
                || resource->UserData == 2 && bytes[0x6F] == 0)) return false;
            if (!shutdown && resource->LoadState == 7) allocation = Inspect(texture, session);
            var now = Environment.TickCount64;
            if (shutdown)
                error = "Texture preview stopped during shutdown.";
            else if (resource->LoadState != 7)
                error = $"Texture load state {resource->LoadState}. Redraw your character.";
            else
            {
                var complete = resource->UserData == 0 && allocation == session.Full;
                if (!restore && !session.Restoring)
                {
                    if (resource->UserData == 2 && allocation.Supported && allocation.Width == session.Full.Width / 4
                        && allocation.Height == session.Full.Height / 4 && allocation.Mips == session.Full.Mips - 2
                        && session.Allocation != (nint)texture->Texture->D3D11Texture2D)
                    {
                        session.Reduced = true;
                        session.Deadline = now + 10000;
                        return false;
                    }
                    session.Reduced = false;
                    if (now < session.Deadline) return false;
                    error = "No resize observed. Check the game LOD setting.";
                }
                if (complete && holdFull && error == null)
                {
                    session.Allocation = (nint)texture->Texture->D3D11Texture2D;
                    session.Reduced = false;
                    return false;
                }
                if (!complete)
                {
                    if (!session.Restoring)
                    {
                        select(resource, 0, 1);
                        session.Restoring = true;
                        session.Deadline = now + 10000;
                        return false;
                    }
                    if (now < session.Deadline) return false;
                    error = "Could not restore the texture. Redraw your character.";
                }
            }
            if (!session.TryClose()) return false;
            remove(guard.Manager, resource);
            session.Previous.CopyTo(new Span<byte>(bytes + 0x6C, 12));
            hooks.ForgetTrial(session);
        }
        try { resource->DecRef(); }
        finally { session.File.Dispose(); session.Usage.Dispose(); }
        return true;
    }
}
