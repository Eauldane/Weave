using CommonSync.Contracts;

namespace Weave.Core;

public sealed class ResourceOwnershipException(string detail) : InvalidOperationException(detail);
public sealed class StagedResourceMismatchException(string detail) : InvalidOperationException(detail);
public sealed class ResourceFileWork : IDisposable
{
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => completion.Task;
    public void Dispose() => completion.TrySetResult();
}
public sealed record ResourceLeaseTarget(ActorResourceActor Actor, ulong CoordinatorGeneration);
public sealed class ResourceLease
{
    public string Owner { get; }
    public Guid Registration { get; }
    public bool RedrawOnRelease { get; internal set; }
    public ResourceLeaseTarget Target { get; }
    public ulong RequestId { get; internal set; }
    public bool Releasing { get; internal set; }
    public bool Retired { get; internal set; }
    public NativeFileSnapshot? Active { get; internal set; }
    public ResourceBindingPlan? Binding { get; internal set; }
    public NativeFileSnapshot? Staged { get; internal set; }
    internal long Operation;
    internal long ReadyOperation;
    internal CancellationTokenSource Cancellation = new();
    private readonly List<NativeFileSnapshot> activated = [];
    private readonly List<NativeFileSnapshot> prepared = [];
    private readonly List<Task> fileWork = [];
    public NativeFileSnapshot[] ActivatedSnapshots => activated.ToArray();
    public NativeFileSnapshot[] PreparedSnapshots => prepared.ToArray();
    public Task[] PendingFileWork => fileWork.Where(t => !t.IsCompleted).ToArray();
    internal ResourceFileWork BeginFileWork() { var work = new ResourceFileWork(); fileWork.Add(work.Completion); return work; }
    internal void Activated(NativeFileSnapshot snapshot) { if (!activated.Contains(snapshot)) activated.Add(snapshot); }
    internal void Prepared(NativeFileSnapshot snapshot) { if (!prepared.Contains(snapshot)) prepared.Add(snapshot); }
    internal void ClearSnapshots() { Active = null; Staged = null; Binding = null; activated.Clear(); prepared.Clear(); fileWork.Clear(); }
    internal ResourceLease(string owner, ResourceLeaseTarget target, Guid registration) { Registration = registration; Owner = owner; Target = target; }
}
public sealed record ResourceStageOperation(ResourceLease Lease, long Operation, ResourceBindingPlan Plan, CancellationToken Token, ResourceFileWork FileWork);
public sealed record ResourceBindingValidation(ResourceBindingPlan Plan, ResourceFileWork FileWork);
public sealed class ResourceLeaseBook(ActorResourceRegistry actors)
{
    private readonly Dictionary<string, ResourceLease> leases = new(StringComparer.Ordinal);
    private readonly Dictionary<(long Actor, Guid Registration), ResourceLease> owners = [];
    private readonly HashSet<string> retiredOwners = new(StringComparer.Ordinal);
    private long operation;

    public ResourceStageOperation BeginStage(string owner, ResourceLeaseTarget target, ResourceBindingPlan plan, Guid registration = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (retiredOwners.Contains(owner)) throw new ResourceOwnershipException("Resource lease is retired or releasing.");
        if (target.CoordinatorGeneration == 0 || !actors.IsCurrent(target.Actor)) throw new InvalidOperationException("Actor generation is unavailable.");
        if (!leases.TryGetValue(owner, out var lease))
        {
            if (owners.ContainsKey((target.Actor.Generation, registration))) throw new ResourceOwnershipException("This registration already has a resource lease for the actor.");
            lease = new(owner, target, registration); leases.Add(owner, lease); owners.Add((target.Actor.Generation, registration), lease);
        }
        if (lease.Retired || lease.Releasing) throw new ResourceOwnershipException("Resource lease is retired or releasing.");
        if (lease.Target != target || lease.Registration != registration) throw new ResourceOwnershipException("Resource lease belongs to another actor generation.");
        lease.Cancellation.Cancel(); lease.Cancellation.Dispose(); lease.Cancellation = new();
        lease.RequestId = plan.RequestId; lease.Operation = ++operation;
        return new(lease, lease.Operation, plan, lease.Cancellation.Token, lease.BeginFileWork());
    }
    public bool IsCurrent(ResourceStageOperation stage)
        => !stage.FileWork.Completion.IsCompleted && !stage.Lease.Retired && !stage.Lease.Releasing && actors.IsCurrent(stage.Lease.Target.Actor)
            && stage.Lease.Operation == stage.Operation && !stage.Token.IsCancellationRequested;
    public bool CompleteStage(ResourceStageOperation stage, NativeFileSnapshot snapshot)
    {
        try
        {
            if (!IsCurrent(stage)) return false;
            stage.Lease.Binding = stage.Plan; stage.Lease.Staged = snapshot; stage.Lease.Prepared(snapshot); stage.Lease.ReadyOperation = stage.Operation; return true;
        }
        finally { stage.FileWork.Dispose(); }
    }
    public ResourceBindingValidation BeginValidation(string owner, ResourceLeaseTarget target, LocalApply apply)
    {
        var lease = ReadyLease(owner, target, apply);
        return new(lease.Binding!, lease.BeginFileWork());
    }
    public NativeFileSnapshot StagedSnapshot(string owner, ResourceLeaseTarget target, LocalApply apply) => ReadyLease(owner, target, apply).Staged!;
    private ResourceLease ReadyLease(string owner, ResourceLeaseTarget target, LocalApply apply)
    {
        if (apply.RequestId == 0) throw new InvalidDataException("Request ID must be nonzero.");
        if (!leases.TryGetValue(owner, out var lease) || lease.Releasing || lease.Retired || lease.Target != target || !actors.IsCurrent(target.Actor))
            throw new ResourceOwnershipException("Resource lease is unavailable.");
        if (lease.Staged is null || lease.Binding is null || lease.ReadyOperation != lease.Operation || !lease.Binding.Matches(apply)) throw new StagedResourceMismatchException("Staged resource binding does not match.");
        return lease;
    }
    public ResourceLease Activate(string owner, ResourceLeaseTarget target, LocalApply apply)
    {
        var lease = ReadyLease(owner, target, apply);
        var snapshot = lease.Staged!;
        actors.AssignTemporary(target.Actor, owner, snapshot);
        lease.RequestId = apply.RequestId; lease.Active = snapshot; lease.Activated(snapshot); return lease;
    }
    public ResourceLease? BeginRelease(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        retiredOwners.Add(owner);
        if (!leases.TryGetValue(owner, out var lease)) return null;
        if (lease.Retired || lease.Releasing) return lease;
        lease.Releasing = true; lease.Cancellation.Cancel(); lease.Operation = ++operation;
        lease.RedrawOnRelease = actors.HasTemporaryOwner(lease.Target.Actor, owner);
        actors.RemoveTemporary(lease.Target.Actor, owner); return lease;
    }
    public void Retire(ResourceLease lease)
    {
        if (!lease.Releasing) throw new InvalidOperationException("Resource lease is not releasing.");
        if (lease.Retired) return;
        if (lease.PendingFileWork.Length != 0) throw new InvalidOperationException("Resource file work is still running.");
        lease.Retired = true; lease.Cancellation.Dispose();
        lease.ClearSnapshots();
        owners.Remove((lease.Target.Actor.Generation, lease.Registration));
    }
    public ResourceLease? Find(string owner) => leases.GetValueOrDefault(owner);
    public ResourceLease Redraw(string owner, ResourceLeaseTarget target, ulong requestId)
    {
        if (requestId == 0) throw new InvalidDataException("Request ID must be nonzero.");
        if (!leases.TryGetValue(owner, out var lease) || lease.Retired || lease.Releasing || lease.Target != target || lease.Active is null
            || !actors.HasTemporarySnapshot(target.Actor, owner, lease.Active))
            throw new ResourceOwnershipException("Active resource lease is unavailable.");
        lease.RequestId = requestId; return lease;
    }
    public ResourceLease[] Leases => leases.Values.ToArray();
}
