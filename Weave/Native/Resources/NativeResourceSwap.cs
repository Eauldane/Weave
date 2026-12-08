namespace Weave;

internal sealed unsafe class NativeResourceSwap : IDisposable
{
    private static readonly object Gate = new();
    private readonly nint* address;
    private readonly nint previous, resource;
    private readonly Action<nint> release;
    private bool disposed;

    private NativeResourceSwap(nint* address, nint previous, nint resource, Action<nint> release)
    {
        this.address = address; this.previous = previous; this.resource = resource; this.release = release;
    }
    internal static NativeResourceSwap? Enter(nint* address, Func<nint> acquire, Action<nint> release)
    {
        if (address == null) return null;
        Monitor.Enter(Gate);
        try
        {
            var resource = acquire();
            if (resource == 0) { Monitor.Exit(Gate); return null; }
            var scope = new NativeResourceSwap(address, *address, resource, release); *address = resource; return scope;
        }
        catch { Monitor.Exit(Gate); throw; }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        try { *address = previous; release(resource); }
        finally { Monitor.Exit(Gate); }
    }
}
