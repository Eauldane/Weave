namespace Weave.Core;

public sealed record ResourceGenerationStatus(long Revision, int Acquisitions, int Handles, int Destructors, bool Closing, bool Retired, string? Error)
{
    public int Scopes { get; init; }
}
public sealed record ResourceGenerationRetirement(long Revision, bool Retired, string? Error);
public sealed class ResourceGenerationTracker
{
    private sealed class Generation(long revision)
    {
        internal readonly long Revision = revision;
        internal int Acquisitions, Handles, Destructors, Scopes;
        internal bool Closing, Retired;
        internal string? Error;
        internal readonly TaskCompletionSource<ResourceGenerationRetirement> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Handle(Generation generation, string? sharedIdentity)
    {
        internal readonly HashSet<Generation> Generations = [generation];
        internal readonly string? SharedIdentity = sharedIdentity;
    }
    public sealed class Usage : IDisposable
    {
        private readonly ResourceGenerationTracker owner;
        private readonly Generation generation;
        private bool disposed;
        private Usage(ResourceGenerationTracker owner, Generation generation) { this.owner = owner; this.generation = generation; }
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return; disposed = true; generation.Scopes--; owner.Finish(generation);
            }
        }
        internal static Usage Create(ResourceGenerationTracker owner, long revision)
        {
            var generation = owner.generations[revision]; generation.Scopes++; return new(owner, generation);
        }
    }
    public sealed class Acquisition : IDisposable
    {
        private readonly ResourceGenerationTracker owner;
        private readonly Generation generation;
        private bool disposed;
        private bool returned;
        private readonly string? sharedIdentity;
        private Acquisition(ResourceGenerationTracker owner, Generation generation, string? sharedIdentity)
        { this.owner = owner; this.generation = generation; this.sharedIdentity = sharedIdentity; }
        public void Observe(nint handle)
        {
            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                returned = true;
                if (handle == 0) return;
                if (owner.handles.TryGetValue(handle, out var existing))
                {
                    if (existing.Generations.Contains(generation)) return;
                    if (sharedIdentity is not null && existing.SharedIdentity == sharedIdentity)
                    {
                        if (sharedIdentity.StartsWith("|weave-asset-", StringComparison.Ordinal))
                        {
                            var previous = existing.Generations.Single();
                            if (generation.Revision < previous.Revision) return;
                            existing.Generations.Remove(previous);
                            previous.Handles--;
                            owner.Finish(previous);
                        }
                        existing.Generations.Add(generation);
                        generation.Handles++;
                    }
                    else
                    {
                        foreach (var member in existing.Generations)
                            owner.Fault(member, "Resource address appeared in multiple generations without destruction.");
                        owner.Fault(generation, "Resource address appeared in multiple generations without destruction.");
                    }
                    return;
                }
                owner.handles[handle] = new(generation, sharedIdentity); generation.Handles++;
            }
        }
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return; disposed = true;
                generation.Acquisitions--;
                if (!returned) owner.Fault(generation, "Native resource acquisition did not return an observed result.");
                owner.Finish(generation);
            }
        }
        internal static Acquisition Create(ResourceGenerationTracker owner, long revision, string? sharedIdentity)
        {
            var generation = owner.generations[revision]; generation.Acquisitions++; return new(owner, generation, sharedIdentity);
        }
    }
    public sealed class Destruction : IDisposable
    {
        private readonly ResourceGenerationTracker owner;
        private readonly Handle handle;
        private bool disposed;
        private bool completed;
        private Destruction(ResourceGenerationTracker owner, Handle handle) { this.owner = owner; this.handle = handle; }
        public void Complete() { lock (owner.gate) { ObjectDisposedException.ThrowIf(disposed, this); completed = true; } }
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return; disposed = true;
                foreach (var generation in handle.Generations)
                {
                    generation.Destructors--;
                    if (!completed) owner.Fault(generation, "Native resource destruction did not finish.");
                    owner.Finish(generation);
                }
            }
        }
        internal static Destruction? Remove(ResourceGenerationTracker owner, nint address)
        {
            if (!owner.handles.Remove(address, out var handle)) return null;
            foreach (var generation in handle.Generations) { generation.Handles--; generation.Destructors++; }
            return new(owner, handle);
        }
    }
    private readonly object gate = new();
    private readonly Dictionary<long, Generation> generations = [];
    private readonly Dictionary<nint, Handle> handles = [];
    private bool stopped;
    public void Register(long revision)
    {
        if (revision <= 0) throw new ArgumentOutOfRangeException(nameof(revision));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            generations.TryAdd(revision, new(revision));
        }
    }
    public Acquisition? BeginAcquisition(long revision, string? sharedIdentity = null)
    {
        lock (gate)
        {
            if (stopped || !generations.TryGetValue(revision, out var generation) || generation.Retired) return null;
            return Acquisition.Create(this, revision, sharedIdentity);
        }
    }
    public void RegisterRecovered(long revision)
    {
        Register(revision);
        lock (gate) generations[revision].Error = "Cached handles predate current native observation.";
    }
    public Usage? BeginUsage(long revision)
    {
        lock (gate)
        {
            if (stopped || !generations.TryGetValue(revision, out var generation) || generation.Retired) return null;
            return Usage.Create(this, revision);
        }
    }
    public Destruction? BeginDestruction(nint address)
    {
        lock (gate) return Destruction.Remove(this, address);
    }

    public bool IsObserved(nint address)
    {
        lock (gate) return handles.ContainsKey(address);
    }
    public Task<ResourceGenerationRetirement> Close(long revision)
    {
        lock (gate)
        {
            if (!generations.TryGetValue(revision, out var generation)) throw new InvalidOperationException("Resource generation is unknown.");
            generation.Closing = true; Finish(generation); return generation.Completion.Task;
        }
    }
    public bool IsRetired(long revision) { lock (gate) return stopped || generations.GetValueOrDefault(revision)?.Retired == true; }
    public bool CanRead(long revision) { lock (gate) return !stopped && generations.TryGetValue(revision, out var generation) && !generation.Retired; }
    public void EndObservation(long revision, string reason)
    {
        lock (gate)
            if (generations.TryGetValue(revision, out var generation) && !generation.Retired) Fault(generation, reason);
    }
    public ResourceGenerationStatus Status(long revision)
    {
        lock (gate)
        {
            var g = generations[revision]; return new(revision, g.Acquisitions, g.Handles, g.Destructors, g.Closing, g.Retired, g.Error) { Scopes = g.Scopes };
        }
    }
    private void Fault(Generation generation, string error) { generation.Error ??= error; Finish(generation); }
    private void Finish(Generation generation)
    {
        if (!generation.Closing || generation.Retired) return;
        if (generation.Error is not null) { generation.Completion.TrySetResult(new(generation.Revision, false, generation.Error)); return; }
        if (generation.Acquisitions != 0 || generation.Handles != 0 || generation.Destructors != 0 || generation.Scopes != 0) return;
        generation.Retired = true; generation.Completion.TrySetResult(new(generation.Revision, true, null));
    }
    public void Stop()
    {
        lock (gate)
        {
            stopped = true;
            foreach (var generation in generations.Values.Where(g => !g.Retired))
            {
                generation.Closing = true; Fault(generation, "Native resource observation stopped before retirement.");
            }
        }
    }
}
