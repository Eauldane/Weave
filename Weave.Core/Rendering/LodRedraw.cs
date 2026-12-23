namespace Weave.Core;

public sealed class LodRedraw
{
    private readonly CancellationToken operation;
    private readonly ResourceBindingPlan binding;
    public ResourceLease Lease { get; }
    public NativeFileSnapshot Snapshot { get; }
    public ActorResourceActor Actor => Lease.Target.Actor;
    public string[] Sources { get; }

    public LodRedraw(ResourceLease lease)
    {
        Lease = lease;
        operation = lease.Cancellation.Token;
        Snapshot = lease.Active ?? throw new InvalidOperationException();
        binding = lease.Binding ?? throw new InvalidOperationException();
        Sources = Snapshot.Files.Values.Where(f => f.SharedIdentity != null && f.Target.EndsWith(".mdl", StringComparison.Ordinal))
            .Select(f => f.Target).Distinct(StringComparer.Ordinal).ToArray();
    }

    public bool Current(ActorResourceRegistry actors, ulong generation)
        => !operation.IsCancellationRequested && !Lease.Releasing && !Lease.Retired
            && generation == Lease.Target.CoordinatorGeneration && ReferenceEquals(Snapshot, Lease.Active)
            && actors.IsCurrent(Actor) && actors.HasTemporaryOwner(Actor, Lease.Owner)
            && ReferenceEquals(actors.Select(Actor, null).Snapshot, Snapshot);

    public bool Needed(IReadOnlyList<LoadedResourceRoute> loaded, StagedLod[] ready, Func<nint, bool> shared)
        => loaded.Any(file => file.Route.Revision == Snapshot.Revision && file.Route.SharedIdentity != null
            && ready.Any(model => model.Source == file.Route.Target) && !shared(file.Handle));

    public bool FilesCurrent(StagedLod[] ready)
    {
        if (operation.IsCancellationRequested) return false;
        try
        {
            binding.CheckFiles();
            return !operation.IsCancellationRequested && ready.All(model => model.Current());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
