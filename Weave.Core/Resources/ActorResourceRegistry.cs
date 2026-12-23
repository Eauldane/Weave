using System.Collections.Immutable;

namespace Weave.Core;

public readonly record struct ActorResourceIdentity(int Index, ulong ObjectId, nint Address, uint EntityId);
public sealed class ActorResourceActor(ActorResourceIdentity identity, long generation)
{
    private int alive = 1;
    public ActorResourceIdentity Identity { get; } = identity;
    public long Generation { get; } = generation;
    public bool IsAlive => Volatile.Read(ref alive) != 0;
    internal void Expire() => Volatile.Write(ref alive, 0);
}
public readonly record struct ActorResourceSelection(NativeFileSnapshot? Snapshot, ActorResourceActor? Actor)
{
    internal ActorModelBinding? Model { get; init; }
    public ActorModelCreation? Creation => Model?.Creation;
    public bool HasModel => Model != null;
    public bool Creating { get; internal init; }
    public ActorResourceSelection ForCreation() => new(Snapshot, Actor) { Creating = true };

    public void ObserveSkeleton(AnimationSkeleton? skeleton)
    {
        if (Model is { Expired: false, Creation: not null } model && model.Actor == Actor)
            model.Skeleton = skeleton;
    }

    public ActorResourceSelection ForAnimation(ActorResourceSelection? inherited)
        => Actor is null && inherited is { Actor.IsAlive: true } parent && parent.Model is not { Expired: true }
            ? parent : this;
}
public sealed record ActorModelCreation(ActorResourceActor Actor, long Generation, long Revision);
internal sealed class ActorModelBinding(ActorResourceActor actor, ActorModelCreation? creation = null,
    NativeFileSnapshot? snapshot = null, ResourceGenerationTracker.Usage? usage = null)
{
    internal readonly ActorResourceActor Actor = actor;
    internal readonly ActorModelCreation? Creation = creation;
    internal readonly NativeFileSnapshot? Snapshot = snapshot;
    internal volatile AnimationSkeleton? Skeleton;
    internal volatile bool Expired;
    internal void Expire() { Expired = true; usage?.Dispose(); }
}
public sealed class ActorResourceRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<nint, ActorResourceActor> actors = [];
    private readonly Dictionary<nint, ActorModelBinding> models = [];
    private readonly Dictionary<long, NativeFileSnapshot?> assignments = [];
    private readonly Dictionary<long, NativeFileSnapshot> policies = [];
    private readonly Dictionary<long, NativeFileSnapshot> designSettings = [];
    private readonly Dictionary<long, List<(string Owner, NativeFileSnapshot Snapshot)>> temporary = [];
    private readonly record struct OwnerLink(ActorResourceActor Actor, bool Local, bool Temporary);
    private readonly Dictionary<long, OwnerLink> owners = [];
    private long generation;
    private long modelGeneration;

    public ActorResourceActor Observe(ActorResourceIdentity identity) { lock (gate) return ObserveLocked(identity); }
    private ActorResourceActor ObserveLocked(ActorResourceIdentity identity)
    {
        if (actors.TryGetValue(identity.Address, out var actor))
        {
            if (actor.Identity == identity) return actor;
            Remove(actor);
        }
        foreach (var old in actors.Values.Where(a => a.Identity.Index == identity.Index).ToArray()) Remove(old);
        actor = new(identity, ++generation); actors.Add(identity.Address, actor); return actor;
    }

    public ImmutableArray<ActorResourceActor> Observe(IEnumerable<ActorResourceIdentity> current)
    {
        lock (gate)
        {
            var result = ImmutableArray.CreateBuilder<ActorResourceActor>(); var present = new HashSet<nint>();
            foreach (var identity in current)
            {
                present.Add(identity.Address);
                result.Add(ObserveLocked(identity));
            }
            foreach (var actor in actors.Values.Where(a => !present.Contains(a.Identity.Address)).ToArray()) Remove(actor);
            return result.ToImmutable();
        }
    }
    public ActorResourceActor? FindActor(nint address) { lock (gate) return actors.GetValueOrDefault(address); }
    public ActorResourceActor? FindModel(nint address) { lock (gate) return models.GetValueOrDefault(address)?.Actor; }
    public bool IsCurrent(ActorResourceActor actor) { lock (gate) return actor.IsAlive && actors.GetValueOrDefault(actor.Identity.Address) == actor; }
    public bool SetOwner(ActorResourceActor actor, ActorResourceActor? owner, bool local = true, bool temporary = true)
    {
        lock (gate)
        {
            if (!IsCurrent(actor)) return false;
            if (owner is null) { owners.Remove(actor.Generation); return true; }
            if (!IsCurrent(owner)) return false;
            for (var current = owner; current is not null; current = OwnerLocked(current)) if (current == actor) return false;
            owners[actor.Generation] = new(owner, local, temporary); return true;
        }
    }
    private ActorResourceActor? OwnerLocked(ActorResourceActor actor)
        => IsCurrent(actor) && owners.TryGetValue(actor.Generation, out var owner) && IsCurrent(owner.Actor) ? owner.Actor : null;
    private ActorResourceActor? LocalOwner(ActorResourceActor actor)
        => owners.TryGetValue(actor.Generation, out var owner) && owner.Local ? OwnerLocked(actor) : null;
    private ActorResourceActor? TemporaryOwner(ActorResourceActor actor)
        => owners.TryGetValue(actor.Generation, out var owner) && owner.Temporary ? OwnerLocked(actor) : null;
    public ImmutableArray<ActorResourceActor> Dependents(ActorResourceActor owner, bool includeLocalOnly = false)
    {
        lock (gate) return actors.Values.Where(actor =>
        {
            for (var parent = includeLocalOnly ? OwnerLocked(actor) : TemporaryOwner(actor); parent is not null;
                parent = includeLocalOnly ? OwnerLocked(parent) : TemporaryOwner(parent))
                if (parent == owner) return true;
            return false;
        }).ToImmutableArray();
    }
    private NativeFileSnapshot? SelectedLocked(ActorResourceActor actor, NativeFileSnapshot? fallback, bool localBase = false)
    {
        if (!IsCurrent(actor)) return null;
        if (!localBase)
            for (ActorResourceActor? current = actor; current is not null; current = TemporaryOwner(current))
                if (temporary.TryGetValue(current.Generation, out var lease)) return lease[^1].Snapshot;
        for (ActorResourceActor? current = actor; current is not null; current = LocalOwner(current))
        {
            if (!localBase && designSettings.TryGetValue(current.Generation, out var design)) return design;
            if (assignments.TryGetValue(current.Generation, out var snapshot)) return snapshot;
        }
        for (ActorResourceActor? current = actor; current is not null; current = LocalOwner(current))
            if (policies.TryGetValue(current.Generation, out var snapshot)) return snapshot;
        return fallback;
    }
    public bool AssignPolicy(ActorResourceActor actor, NativeFileSnapshot? snapshot)
    {
        lock (gate)
        {
            if (!IsCurrent(actor)) return false;
            var before = SelectedLocked(actor, null);
            if (snapshot is null) policies.Remove(actor.Generation); else policies[actor.Generation] = snapshot;
            return before != SelectedLocked(actor, null);
        }
    }
    public void BindModel(nint address, ActorResourceActor actor)
    {
        lock (gate)
        {
            if (address == 0 || !IsCurrent(actor) || models.GetValueOrDefault(address)?.Actor == actor) return;
            RemoveModel(address);
            models[address] = new(actor);
        }
    }
    public void CreatedModel(nint address, ActorResourceActor actor, NativeFileSnapshot? snapshot, ResourceGenerationTracker lifetimes)
    {
        lock (gate)
        {
            if (address == 0 || !IsCurrent(actor)) return;
            var usage = snapshot is null ? null : lifetimes.BeginUsage(snapshot.Revision);
            RemoveModel(address);
            models[address] = new(actor, new(actor, ++modelGeneration, snapshot?.Revision ?? 0), snapshot, usage);
        }
    }
    public ActorResourceSelection WithModel(ActorResourceSelection selection, nint address)
    {
        lock (gate)
            return models.TryGetValue(address, out var model) && model.Actor == selection.Actor
                ? selection with { Model = model } : selection;
    }
    public ActorModelCreation? Creation(ActorResourceActor actor, nint model)
    {
        lock (gate) return IsCurrent(actor) && models.TryGetValue(model, out var value) && value.Actor == actor ? value.Creation : null;
    }
    public void ForgetModel(nint address) { lock (gate) RemoveModel(address); }
    public IDisposable? BeginModelDestruction(nint address)
    {
        lock (gate) return models.TryGetValue(address, out var model) ? new ModelDestruction(this, address, model) : null;
    }
    private sealed class ModelDestruction(ActorResourceRegistry registry, nint address, ActorModelBinding binding) : IDisposable
    {
        public void Dispose()
        {
            lock (registry.gate)
                if (registry.models.GetValueOrDefault(address) == binding) registry.RemoveModel(address);
        }
    }
    private void RemoveModel(nint address)
    {
        if (models.Remove(address, out var model)) model.Expire();
    }
    public void ForgetActor(nint address) { lock (gate) { if (actors.TryGetValue(address, out var actor)) Remove(actor); } }
    public void ForgetActor(ActorResourceActor actor) { lock (gate) { if (IsCurrent(actor)) Remove(actor); } }
    public void Assign(ActorResourceActor actor, NativeFileSnapshot? snapshot)
    {
        lock (gate) { if (!IsCurrent(actor)) throw new InvalidOperationException("Actor is no longer available."); assignments[actor.Generation] = snapshot; }
    }
    public void Unassign(ActorResourceActor actor)
    {
        lock (gate) { if (!IsCurrent(actor)) throw new InvalidOperationException("Actor is no longer available."); assignments.Remove(actor.Generation); }
    }
    public ActorResourceSelection Select(ActorResourceActor actor, NativeFileSnapshot? fallback)
    {
        lock (gate) return new(SelectedLocked(actor, fallback), actor);
    }
    public NativeFileSnapshot? LocalBase(ActorResourceActor actor, NativeFileSnapshot? fallback)
    {
        lock (gate) return SelectedLocked(actor, fallback, true);
    }
    public void SetDesignSettings(ActorResourceActor actor, NativeFileSnapshot? snapshot)
    {
        lock (gate)
        {
            if (!IsCurrent(actor)) throw new InvalidOperationException("Actor is no longer available.");
            if (snapshot is null) designSettings.Remove(actor.Generation); else designSettings[actor.Generation] = snapshot;
        }
    }
    public void AssignTemporary(ActorResourceActor actor, string owner, NativeFileSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        lock (gate)
        {
            if (!IsCurrent(actor)) throw new InvalidOperationException("Actor is no longer available.");
            if (!temporary.TryGetValue(actor.Generation, out var assignments))
                temporary.Add(actor.Generation, assignments = []);
            assignments.RemoveAll(entry => entry.Owner == owner);
            assignments.Add((owner, snapshot));
        }
    }
    public bool RemoveTemporary(ActorResourceActor actor, string owner)
    {
        lock (gate)
        {
            if (!temporary.TryGetValue(actor.Generation, out var assignments)) return false;
            if (assignments.RemoveAll(entry => entry.Owner == owner) == 0) return false;
            if (assignments.Count == 0) temporary.Remove(actor.Generation);
            return true;
        }
    }
    internal bool HasTemporarySnapshot(ActorResourceActor actor, string owner, NativeFileSnapshot snapshot)
    {
        lock (gate) return IsCurrent(actor) && temporary.TryGetValue(actor.Generation, out var entries)
            && entries.Any(entry => entry.Owner == owner && ReferenceEquals(entry.Snapshot, snapshot));
    }
    public bool HasTemporaryOwner(ActorResourceActor actor, string owner)
    {
        lock (gate) return IsCurrent(actor) && temporary.TryGetValue(actor.Generation, out var current) && current[^1].Owner == owner;
    }
    public bool HasTemporaryAssignment(ActorResourceActor actor)
    {
        lock (gate)
        {
            if (!IsCurrent(actor)) return false;
            for (ActorResourceActor? current = actor; current is not null; current = TemporaryOwner(current)) if (temporary.ContainsKey(current.Generation)) return true;
            return false;
        }
    }
    public bool UsesDefault(ActorResourceActor actor)
    {
        lock (gate)
        {
            if (!IsCurrent(actor) || HasTemporaryAssignment(actor)) return false;
            for (ActorResourceActor? current = actor; current is not null; current = LocalOwner(current))
                if (assignments.ContainsKey(current.Generation) || policies.ContainsKey(current.Generation)
                    || designSettings.ContainsKey(current.Generation)) return false;
            return true;
        }
    }
    public bool TryGetAssignment(ActorResourceActor actor, out NativeFileSnapshot? snapshot)
    {
        lock (gate) { snapshot = null; return IsCurrent(actor) && assignments.TryGetValue(actor.Generation, out snapshot); }
    }
    public ImmutableArray<ActorResourceActor> ReplaceAssignments(IReadOnlyDictionary<long, NativeFileSnapshot> replacements, NativeFileSnapshot? fallback)
    {
        lock (gate)
        {
            var before = actors.Values.ToDictionary(actor => actor, actor => SelectedLocked(actor, fallback));
            foreach (var key in assignments.Keys.ToArray())
                if (assignments[key] is { } previous && replacements.TryGetValue(previous.Revision, out var next)) assignments[key] = next;
            return before.Where(pair => pair.Value != SelectedLocked(pair.Key, fallback)).Select(pair => pair.Key).ToImmutableArray();
        }
    }
    public void RemoveAssignments(IReadOnlySet<long> revisions)
    {
        lock (gate)
            foreach (var key in assignments.Keys.ToArray())
                if (assignments[key] is { } snapshot && revisions.Contains(snapshot.Revision)) assignments.Remove(key);
    }
    public void Clear()
    {
        lock (gate)
        {
            foreach (var actor in actors.Values) actor.Expire();
            foreach (var model in models.Values) model.Expire();
            actors.Clear(); models.Clear(); assignments.Clear(); policies.Clear(); designSettings.Clear(); temporary.Clear(); owners.Clear();
        }
    }
    public void ClearAssignments() { lock (gate) { assignments.Clear(); policies.Clear(); designSettings.Clear(); temporary.Clear(); } }
    public NativeFileSnapshot[] AssignedSnapshots
    {
        get { lock (gate) return assignments.Values.OfType<NativeFileSnapshot>().Concat(policies.Values).Concat(designSettings.Values).Concat(temporary.Values.SelectMany(entries => entries.Select(v => v.Snapshot))).DistinctBy(s => s.Revision).ToArray(); }
    }
    private void Remove(ActorResourceActor actor)
    {
        actor.Expire(); actors.Remove(actor.Identity.Address); assignments.Remove(actor.Generation); policies.Remove(actor.Generation); designSettings.Remove(actor.Generation); temporary.Remove(actor.Generation);
        owners.Remove(actor.Generation);
        foreach (var child in owners.Where(p => p.Value.Actor == actor).Select(p => p.Key).ToArray()) owners.Remove(child);
        foreach (var address in models.Where(p => p.Value.Actor == actor).Select(p => p.Key).ToArray()) RemoveModel(address);
    }
}
