using System.Text;
using FFXIVClientStructs.FFXIV.Client.System.File;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.STD;
using Weave.Core;
using NativeFileMode = FFXIVClientStructs.FFXIV.Client.System.File.FileMode;

namespace Weave;

internal static unsafe class NativeResourceName
{
    internal static string Read(ResourceHandle* handle) => Encoding.UTF8.GetString(handle->FileName.AsSpan());
}
internal unsafe delegate byte NativeFileReader(nint reader, FileDescriptor* descriptor, int priority, byte sync);
internal static unsafe class NativeFileReadScope
{
    internal static byte Execute(nint reader, FileDescriptor* descriptor, int priority, byte sync, string path, bool local, NativeFileReader read,
        string? renderPath = null, TextureTrace? trace = null, nint borrowedFile = 0)
    {
        var bytes = Encoding.UTF8.GetBytes(path + '\0');
        var physical = renderPath == null ? bytes : Encoding.UTF8.GetBytes(renderPath + '\0');
        var handle = descriptor->ResourceHandle; var originalName = handle->FileName;
        var originalMode = descriptor->FileMode; var originalInterface = descriptor->FileInterface;
        Span<char> originalPath = stackalloc char[NativePathToken.Chars]; descriptor->FilePath[..NativePathToken.Chars].CopyTo(originalPath);
        Span<byte> io = stackalloc byte[0x60]; io.Clear();
        fixed (byte* target = bytes)
        fixed (byte* file = physical)
        fixed (byte* temporaryIo = io)
        {
            var borrowedName = default(StdString);
            *(byte**)borrowedName.BasicString.BufferBytes = target; borrowedName.BasicString.ULongLength = (ulong)(bytes.Length - 1);
            borrowedName.BasicString.ULongCapacity = (ulong)Math.Max(16, bytes.Length);
            try
            {
                handle->FileName = borrowedName;
                if (local)
                {
                    descriptor->FileMode = NativeFileMode.LoadUnpackedResource;
                    descriptor->FileInterface = (FileInterface*)(temporaryIo + 1);
                    if (borrowedFile != 0)
                    {
                        descriptor->FileInterface->PlatformHandle = borrowedFile;
                        descriptor->FileInterface->IsFileOpen = true;
                    }
                    NativePathToken.Write(new Span<char>(temporaryIo + 0x22, NativePathToken.Chars), (ulong)file, physical.Length - 1);
                    NativePathToken.Write(descriptor->FilePath, (ulong)file, physical.Length - 1);
                }
                if (trace == null) return read(reader, descriptor, priority, sync);
                var texture = (TextureResourceHandle*)handle;
                var before = (nint)texture->Texture;
                var result = read(reader, descriptor, priority, sync);
                try
                {
                    trace.Reread((nint)handle, sync != 0, ((FileInterface*)(temporaryIo + 1))->PlatformHandle == -1,
                        handle->LoadState, before, (nint)texture->Texture);
                }
                catch (Exception) { /* Profiling must preserve the native result. */ }
                return result;
            }
            finally
            {
                handle->FileName = originalName; descriptor->FileMode = originalMode; descriptor->FileInterface = originalInterface;
                originalPath.CopyTo(descriptor->FilePath);
            }
        }
    }
}
