using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;

namespace Weave;

internal static unsafe class NativePapResults
{
    internal static void Observe(InlineResourceInvocation invocation, nint handle)
    {
        if (handle == 0) { invocation.ObserveNull(); return; }
        var resource = (ResourceHandle*)handle;
        if (resource->FileType == 0x706170 && !invocation.Observe(NativeResourceName.Read(resource), handle))
            invocation.Observe(resource->Id, handle);
    }
    internal static void ObserveVector(InlineResourceInvocation invocation, nint vector)
    {
        if (vector == 0) throw new InvalidDataException("PAP result vector is absent.");
        var begin = ((nuint*)vector)[0]; var end = ((nuint*)vector)[1];
        if (end < begin || (end - begin) % (nuint)sizeof(nint) != 0 || begin == 0 && end != 0) throw new InvalidDataException("PAP result vector is invalid.");
        for (var entry = begin; entry < end; entry += (nuint)sizeof(nint))
        {
            var handle = *(nint*)entry;
            if (handle != 0) Observe(invocation, handle);
        }
    }
}
