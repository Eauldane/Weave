using System.Runtime.InteropServices;
using Weave.Core;

namespace Weave;

[StructLayout(LayoutKind.Explicit, Size = 0x10)]
internal unsafe struct NativeTimelineLoadData
{
    [FieldOffset(0)] internal byte* Key;
    [FieldOffset(8)] internal uint Id;
}

internal unsafe delegate nint NativeTimelineLookup(nint scheduler, NativeTimelineLoadData* data, byte pathLookup);
internal unsafe delegate nint NativeTimelineLoad(nint scheduler, NativeTimelineLoadData* data, nint extra, byte first, byte second, byte pathLookup);

internal static unsafe class NativeTimelineCache
{
    internal static bool Bypass(TimelineCachePolicy policy, NativeTimelineLoadData* data)
        => data != null && policy.Bypass(data->Key == null ? null : Marshal.PtrToStringUTF8((nint)data->Key), data->Id);
    internal static nint Find(TimelineCachePolicy policy, nint scheduler, NativeTimelineLoadData* data, byte pathLookup,
        NativeTimelineLookup original)
        => Bypass(policy, data) ? 0 : original(scheduler, data, pathLookup);
    internal static nint Load(TimelineCachePolicy policy, nint scheduler, NativeTimelineLoadData* data, nint extra, byte first, byte second, byte pathLookup,
        NativeTimelineLoad original)
        => original(scheduler, data, extra, first, second, Bypass(policy, data) && pathLookup == 0 ? (byte)1 : pathLookup);
}
