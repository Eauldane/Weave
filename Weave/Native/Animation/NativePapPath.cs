using System.Text;
using Weave.Core;

namespace Weave;

internal static unsafe class NativePapPath
{
    internal static int Rewrite(byte* path, int length, ResourceRequestRouter router, InlineResourceInvocation invocation,
        Func<string, (NativeFileRoute? Route, Action<nint>? Acquired)> resolve)
    {
        if (path == null || length < 0) return length;
        var original = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(path, length));
        if (router.TryRead(original, out _)) return length;
        var (route, acquired) = resolve(original);
        if (route is null) return length;
        var compact = router.Compact(route);
        var bytes = Encoding.UTF8.GetBytes(compact.RequestPath);
        if (bytes.Length > length || !invocation.Track(compact, acquired)) return length;
        bytes.CopyTo(new Span<byte>(path, length + 1)); path[bytes.Length] = 0;
        return bytes.Length;
    }
}
