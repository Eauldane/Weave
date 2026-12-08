using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal static unsafe class NativeResourceContext
{
    internal static IDisposable Enter(ResourceRequestRouter router, ResourceHandle* handle)
        => router.EnterContainer(handle == null ? null : NativeResourceName.Read(handle), (nint)handle, handle == null ? 0 : handle->FileType);
}
