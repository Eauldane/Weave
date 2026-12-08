namespace Weave.Core;

public sealed class ResourceDocumentContexts(ResourceRequestRouter router) : IDisposable
{
    private sealed record Entry(NativeFileSnapshot? Snapshot, ResourceGenerationTracker.Usage? Pin);
    private readonly object gate = new();
    private readonly Dictionary<nint, Entry> documents = [];
    private bool disposed;

    public void Observe(nint document, NativeFileSnapshot? snapshot)
    {
        if (document == 0) return;
        lock (gate)
        {
            if (disposed) return;
            var pin = snapshot is null ? null : router.Lifetimes.BeginUsage(snapshot.Revision);
            var entry = new Entry(pin is null ? null : snapshot, pin);
            if (documents.Remove(document, out var previous)) previous.Pin?.Dispose();
            documents.Add(document, entry);
        }
    }
    public IDisposable? Enter(nint document)
    {
        lock (gate) return documents.TryGetValue(document, out var entry) ? router.EnterSnapshot(entry.Snapshot, true) : null;
    }
    public bool Recover(nint document, NativeFileSnapshot? snapshot)
    {
        if (document == 0) return false;
        lock (gate)
        {
            if (disposed || documents.ContainsKey(document)) return false;
            Observe(document, snapshot); return true;
        }
    }
    public IDisposable? Remove(nint document)
    {
        lock (gate)
        {
            if (!documents.Remove(document, out var entry)) return null;
            return new Removal(router.EnterSnapshot(entry.Snapshot, true), entry.Pin);
        }
    }
    private sealed class Removal(IDisposable scope, IDisposable? pin) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { scope.Dispose(); }
            finally { pin?.Dispose(); }
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return; disposed = true;
            foreach (var entry in documents.Values) entry.Pin?.Dispose();
            documents.Clear();
        }
    }
    public void StopObserving()
    {
        lock (gate)
        {
            foreach (var snapshot in documents.Values.Select(e => e.Snapshot).OfType<NativeFileSnapshot>().DistinctBy(s => s.Revision))
                router.Lifetimes.EndObservation(snapshot.Revision, "Native VFX documents stuck after teardopn.");
            Dispose();
        }
    }
}
