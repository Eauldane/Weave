using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Weave;

internal static partial class SnowcloakModelReader
{
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share,
        nint security, FileMode mode, FileOptions options, nint template);

    [LibraryImport("kernel32.dll")]
    private static partial int SetFileTime(SafeFileHandle file, nint creation, in long access, nint write);

    internal static FileStream? Open(string path)
    {
        const uint genericRead = 0x80000000, writeAttributes = 0x100;
        var file = CreateFile(path, genericRead | writeAttributes, FileShare.Read | FileShare.Delete,
            0, FileMode.Open, FileOptions.None, 0);
        try
        {
            long suppress = -1;
            if (!file.IsInvalid && SetFileTime(file, 0, in suppress, 0) != 0)
                return new FileStream(file, FileAccess.Read);
            file.Dispose();
            return null;
        }
        catch { file.Dispose(); throw; }
    }
}
