namespace Weave.Core;

public sealed class InlineResourceInvocation(ResourceGenerationTracker lifetimes) : IDisposable
{
    private sealed record Pending(string Path, uint Hash, ResourceGenerationTracker.Acquisition Acquisition, Action<nint>? Acquired)
    {
        public void Observe(nint handle)
        {
            Acquisition.Observe(handle);
            if (handle != 0) Acquired?.Invoke(handle);
        }
    }
    private readonly List<Pending> pending = [];
    private bool disposed;

    public bool Track(NativeFileRoute route, Action<nint>? acquired = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var acquisition = lifetimes.BeginAcquisition(route.Revision, route.SharedIdentity);
        if (acquisition is null) return false;
        pending.Add(new(route.RequestPath, NativeResourceHash.Request(route.RequestPath), acquisition, acquired)); return true;
    }
    public bool Observe(string path, nint handle)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var observed = false;
        foreach (var entry in pending)
        {
            if (entry.Path != path) continue;
            entry.Observe(handle);
            observed = true;
        }
        return observed;
    }
    public void ObserveNull()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (pending.Count == 1) pending[0].Observe(0);
    }
    public void Observe(uint hash, nint handle)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string? path = null;
        foreach (var entry in pending)
        {
            if (entry.Hash != hash) continue;
            if (path is not null && path != entry.Path) return;
            path = entry.Path;
        }
        foreach (var entry in pending)
            if (entry.Hash == hash) entry.Observe(handle);
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        foreach (var entry in pending) entry.Acquisition.Dispose();
        pending.Clear();
    }
}
