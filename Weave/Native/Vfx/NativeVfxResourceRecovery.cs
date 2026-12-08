using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeVfxResourceRecovery
{
    internal static int Recover(ResourceRequestRouter router, ResourceDocumentContexts contexts, ResourceHandle* handle, nint singleton)
    {
        if (handle == null || handle->FileType != 0x61766678 || singleton == 0) return 0;
        var resource = ((ApricotResourceHandle*)handle)->VfxResourceObject;
        if (resource == null || (nint)resource->ApricotResourceHandle != (nint)handle) return 0;
        var root = *(nint*)((byte*)resource + 0x10); if (root == 0) return 0;
        var table = *(nint**)(singleton + 0x1498); if (table == null) return 0;
        var rootIndex = *(int*)(root + 0xC);
        if (rootIndex is < 0 or >= 0x400 || table[rootIndex] != root) return 0;
        var allocation = *(nuint*)root; var size = *(uint*)(root + 8);
        if (allocation == 0 || size is < 0x100 or > 0x40000 || size % 0x100 != 0) return 0;
        var end = allocation + size;
        if (end < allocation || (nuint)root < allocation || (nuint)root > end - 0x100 || ((nuint)root - allocation) % 0x100 != 0) return 0;
        var name = NativeResourceName.Read(handle);
        if (string.IsNullOrEmpty(name)) return 0;
        using var scope = NativeResourceContext.Enter(router, handle);
        var snapshot = router.Current;
        if (snapshot is null && (name.Contains('|') || Path.IsPathFullyQualified(name))) return 0;
        var recovered = 0;
        for (var address = allocation; address < end; address += 0x100)
        {
            var index = *(int*)(address + 0xC);
            if (index is < 0 or >= 0x400 || table[index] != (nint)address) continue;
            if (contexts.Recover((nint)address, snapshot)) recovered++;
        }
        return recovered;
    }
}
