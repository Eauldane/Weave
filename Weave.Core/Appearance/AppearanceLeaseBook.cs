using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed class AppearanceOwnershipException(string message) : InvalidOperationException(message);
public sealed class AppearanceMutationGate(AppearanceActor actor)
{
    private readonly object gate = new();
    private bool accepting;
    private long version;
    private int calls;
    private TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Idle { get { lock (gate) return calls == 0 ? Task.CompletedTask : idle.Task; } }
    public Task Suspend() { lock (gate) { accepting = false; return calls == 0 ? Task.CompletedTask : idle.Task; } }
    public long Open() { lock (gate) { accepting = true; return ++version; } }
    public IDisposable? Enter(long expected)
    {
        lock (gate)
        {
            if (!accepting || version != expected || !actor.IsAlive) return null;
            if (calls++ == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Work(this);
        }
    }
    private sealed class Work(AppearanceMutationGate owner) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return; disposed = true;
                if (--owner.calls == 0) owner.idle.TrySetResult();
            }
        }
    }
}
public sealed class AppearanceLease
{
    public string Owner { get; }
    public Guid Registration { get; }
    public AppearanceActor Actor { get; }
    public ulong CoordinatorGeneration { get; }
    public long InitialLocalVersion { get; }
    public AppearanceState? Desired { get; internal set; }
    public long Version => Interlocked.Read(ref version);
    public bool Updating { get; internal set; }
    public bool Releasing { get; internal set; }
    public bool Retired { get; internal set; }
    private int active;
    private readonly CancellationTokenSource cancellation = new();
    public CancellationToken Token => cancellation.Token;
    public bool IsActive => Volatile.Read(ref active) != 0 && Actor.IsAlive;
    public bool CanWrite(long version) => IsActive && Interlocked.Read(ref this.version) == version;
    private long version;
    internal AppearanceLease(string owner, AppearanceActor actor, ulong generation, long localVersion, Guid registration) { Registration = registration; Owner = owner; Actor = actor; CoordinatorGeneration = generation; InitialLocalVersion = localVersion; }
    internal void Suspend() => Volatile.Write(ref active, 0);
    internal void Activate(AppearanceState desired)
    {
        Desired = desired; Interlocked.Increment(ref version); Volatile.Write(ref active, 1);
    }
    internal void Cancel() { Suspend(); cancellation.Cancel(); }
    internal void Finish() { Suspend(); Retired = true; cancellation.Dispose(); Desired = null; }
}
public sealed record AppearanceLeaseProposal(string Owner, AppearanceActor Actor, ulong Generation, AppearanceState Desired, AppearanceReplayIntent Effective, Guid Registration);
public sealed class AppearanceLeaseBook
{
    private sealed record LocalState(AppearanceReplayIntent Intent, long Version);
    private readonly Dictionary<AppearanceActor, LocalState> locals = [];
    private readonly Dictionary<AppearanceActor, AppearanceMutationGate> gates = [];
    private readonly Dictionary<AppearanceActor, List<AppearanceLease>> owners = [];
    private readonly Dictionary<string, AppearanceLease> leases = new(StringComparer.Ordinal);
    private readonly HashSet<string> retired = new(StringComparer.Ordinal);
    private long version;
    public AppearanceReplayIntent Local(AppearanceActor actor) => locals.GetValueOrDefault(actor)?.Intent ?? AppearanceReplayIntent.Empty;
    public long LocalVersion(AppearanceActor actor) => locals.GetValueOrDefault(actor)?.Version ?? 0;
    public AppearanceMutationGate Gate(AppearanceActor actor)
    {
        if (!gates.TryGetValue(actor, out var result)) gates[actor] = result = new(actor);
        return result;
    }
    public Task SuspendAll() => Task.WhenAll(gates.Values.Select(g => g.Suspend()));
    public void SetLocal(AppearanceActor actor, AppearanceReplayIntent intent)
    {
        if (!actor.IsAlive) throw new AppearanceOwnershipException("Actor is no longer available.");
        locals[actor] = new(intent, ++version);
    }
    public void ClearLocal(AppearanceActor actor) => locals[actor] = new(AppearanceReplayIntent.Empty, ++version);
    public AppearanceLease? Temporary(AppearanceActor actor) => owners.GetValueOrDefault(actor)?[^1];
    public AppearanceLease? Previous(AppearanceLease lease, Func<AppearanceLease, bool> current)
        => owners.GetValueOrDefault(lease.Actor)?.LastOrDefault(other =>
            other != lease && !other.Releasing && other.Desired != null && current(other));
    public AppearanceLease? Find(string owner) => leases.GetValueOrDefault(owner);
    public AppearanceLease[] Leases => leases.Values.ToArray();
    public AppearanceLeaseProposal Propose(string owner, AppearanceActor actor, ulong generation, AppearanceState desired, Guid registration = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ProviderDomainDocument.Require(desired.ToDocument(), [ModuleId.Customization, ModuleId.Equipment, ModuleId.Visibility, ModuleId.Parameters, ModuleId.Materials]);
        _ = desired.Encode(false);
        if (!actor.IsAlive || generation == 0) throw new AppearanceOwnershipException("Actor generation is unavailable.");
        if (retired.Contains(owner)) throw new AppearanceOwnershipException("Appearance lease is retired.");
        if (leases.TryGetValue(owner, out var existing) && (existing.Registration != registration || existing.Actor != actor || existing.CoordinatorGeneration != generation || existing.Releasing || existing.Retired))
            throw new AppearanceOwnershipException("Appearance lease belongs to another actor generation or is releasing.");
        if (owners.TryGetValue(actor, out var active) && active.Any(l => l.Registration == registration && l.Owner != owner))
            throw new AppearanceOwnershipException("This registration already has an appearance lease for the actor.");
        return new(owner, actor, generation, desired, Local(actor).Merge(desired, true), registration);
    }
    public AppearanceLease BeginChange(AppearanceLeaseProposal proposal)
    {
        Propose(proposal.Owner, proposal.Actor, proposal.Generation, proposal.Desired, proposal.Registration);
        if (!owners.TryGetValue(proposal.Actor, out var active)) owners.Add(proposal.Actor, active = []);
        if (active.Any(l => l.Updating)) throw new AppearanceOwnershipException("An appearance operation is pending.");
        if (!leases.TryGetValue(proposal.Owner, out var lease))
        {
            var initial = active.Count == 0 ? LocalVersion(proposal.Actor) : active[0].InitialLocalVersion;
            lease = new(proposal.Owner, proposal.Actor, proposal.Generation, initial, proposal.Registration);
            leases.Add(proposal.Owner, lease);
        }
        if (active.Count != 0) active[^1].Suspend();
        active.Remove(lease);
        active.Add(lease);
        lease.Updating = true; lease.Suspend(); Gate(lease.Actor).Suspend(); return lease;
    }
    public void EndChange(AppearanceLease lease) => lease.Updating = false;
    public AppearanceReplayIntent Activate(AppearanceLease lease, AppearanceState desired)
    {
        var proposal = Propose(lease.Owner, lease.Actor, lease.CoordinatorGeneration, desired, lease.Registration);
        if (Temporary(lease.Actor) != lease || !lease.Updating) throw new AppearanceOwnershipException("Appearance operation is no longer current.");
        if (!Gate(lease.Actor).Idle.IsCompleted) throw new InvalidOperationException("Appearance mutation is still running.");
        lease.Activate(desired); return proposal.Effective;
    }
    public AppearanceLease? BeginRelease(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner); retired.Add(owner);
        if (!leases.TryGetValue(owner, out var lease)) return null;
        if (!lease.Releasing && !lease.Retired)
        {
            lease.Releasing = true;
            lease.Cancel();
            if (Temporary(lease.Actor) == lease) Gate(lease.Actor).Suspend();
        }
        return lease;
    }
    public void Retire(AppearanceLease lease)
    {
        if (lease.Retired) return;
        if (!lease.Releasing || Temporary(lease.Actor) == lease && !Gate(lease.Actor).Idle.IsCompleted) throw new InvalidOperationException("Appearance cleanup is still pending.");
        lease.Finish();
        var active = owners[lease.Actor];
        active.Remove(lease);
        if (active.Count == 0) owners.Remove(lease.Actor);
    }
}
