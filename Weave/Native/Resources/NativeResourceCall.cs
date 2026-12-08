using System.Text;
using Weave.Core;

namespace Weave;

internal unsafe delegate nint NativeResourceLoad(nint manager, uint* category, uint* type, uint* hash, byte* path, nint parameters, nint file, uint line);
internal delegate byte NativeResourceRelease(nint resource, nint second, uint third);

internal static unsafe class NativeResourceCall
{
    internal static nint Load(NativeResourceLoad load, nint manager, uint category, uint type, string path)
    {
        if (manager == 0) return 0;
        var hash = NativeResourceHash.Request(path); var bytes = Encoding.UTF8.GetBytes(path + '\0');
        fixed (byte* name = bytes) return load(manager, &category, &type, &hash, name, 0, 0, 0);
    }
}
