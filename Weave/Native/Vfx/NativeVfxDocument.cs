using System.Runtime.InteropServices;
using Weave.Core;

namespace Weave;

internal unsafe delegate nint NativeCreateVfxDocument(nint singleton, nint owner, byte* path, byte* data, uint length, nint resource, uint* outputSize);
internal unsafe delegate byte NativeInitializeVfxDocument(nint document, nint parser, nint owner, byte* data, uint length, nint resource);
internal delegate void NativeCleanupVfxDocument(nint document);

internal static unsafe class NativeVfxDocument
{
    internal static byte Initialize(ResourceRequestRouter router, ResourceDocumentContexts contexts, nint document, nint parser, nint owner,
        byte* data, uint length, nint resource, NativeInitializeVfxDocument original)
    {
        var snapshot = router.Current;
        var result = original(document, parser, owner, data, length, resource);
        if (result != 0) contexts.Observe(document, snapshot);
        return result;
    }
    internal static void Cleanup(ResourceDocumentContexts contexts, nint document, NativeCleanupVfxDocument original)
    {
        using var scope = contexts.Remove(document);
        original(document);
    }
    internal static nint Create(ResourceRequestRouter router, nint singleton, nint owner, byte* path, byte* data, uint length, nint resource, uint* outputSize, NativeCreateVfxDocument original)
    {
        using var scope = router.EnterContainer(path == null ? null : Marshal.PtrToStringUTF8((nint)path), resource, 0x61766678);
        return original(singleton, owner, path, data, length, resource, outputSize);
    }
}
