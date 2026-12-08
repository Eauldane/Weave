using System.Collections.Immutable;

namespace Weave.Appearance.Core;

public readonly record struct AppearanceActorIdentity(int Index, ulong ObjectId, nint Address, uint EntityId);
public sealed class AppearanceActor(AppearanceActorIdentity identity, long generation)
{
    public AppearanceActorIdentity Identity { get; } = identity;
    public long Generation { get; } = generation;
    public bool IsAlive => Volatile.Read(ref alive) != 0;
    private int alive = 1;
    internal void Expire() => Volatile.Write(ref alive, 0);
}
public sealed record AppearanceReplaySelection<T>(AppearanceActor Actor, long Revision, T Value) where T : class
{
    public AppearanceActor? Source { get; init; }
}
public sealed record AppearanceCopyPair(AppearanceActorIdentity Copy, AppearanceActorIdentity Source);
public sealed record AppearanceParent(AppearanceActor Copy, AppearanceActor Source);
public sealed record AppearanceModel(AppearanceActor Actor, nint Address, long Generation);

public sealed class AppearanceReplayStore<T>(Func<AppearanceActor, T, T>? inherit = null, Func<T, bool>? temporary = null) where T : class
{
    private readonly object gate = new();
    private readonly Dictionary<nint, AppearanceActor> actors = [];
    private readonly Dictionary<long, AppearanceReplaySelection<T>> selections = [];
    private readonly Dictionary<nint, AppearanceModel> models = [];
    private readonly Dictionary<long, AppearanceActor> parents = [];
    private readonly Dictionary<long, (AppearanceReplaySelection<T> Source, AppearanceReplaySelection<T> Selection)> inherited = [];
    private long actorGeneration, modelGeneration, revision;

    public AppearanceActor Observe(AppearanceActorIdentity identity)
    {
        lock (gate) return ObserveLocked(identity);
    }
    public ImmutableArray<AppearanceActor> Observe(IEnumerable<AppearanceActorIdentity> identities)
    {
        lock (gate)
        {
            var observed = identities.Select(ObserveLocked).ToImmutableArray();
            var current = observed.ToHashSet();
            foreach (var actor in actors.Values.Where(a => !current.Contains(a)).ToArray()) ForgetLocked(actor);
            return observed;
        }
    }
    private AppearanceActor ObserveLocked(AppearanceActorIdentity identity)
    {
        if (identity.Address == 0 || identity.Index < 0) throw new ArgumentException("Actor identity is unavailable.");
        if (actors.TryGetValue(identity.Address, out var current))
        {
            if (current.Identity == identity) return current;
            ForgetLocked(current);
        }
        foreach (var old in actors.Values.Where(a => a.Identity.Index == identity.Index).ToArray()) ForgetLocked(old);
        var actor = new AppearanceActor(identity, ++actorGeneration); actors[identity.Address] = actor; return actor;
    }
    public AppearanceActor? Find(nint address) { lock (gate) return actors.GetValueOrDefault(address); }
    public ImmutableArray<AppearanceReplaySelection<T>> Selections()
    {
        lock (gate) return actors.Values.Select(SelectLocked).OfType<AppearanceReplaySelection<T>>().ToImmutableArray();
    }
    public bool SetParent(AppearanceActor copy, AppearanceActor source)
    {
        lock (gate)
        {
            if (!Current(copy) || !Current(source) || copy == source || copy.Identity.Index is < 200 or >= 448) return false;
            for (var current = source; parents.TryGetValue(current.Generation, out var parent); current = parent)
                if (parent == copy) return false;
            if (parents.GetValueOrDefault(copy.Generation) == source) return true;
            parents[copy.Generation] = source; inherited.Remove(copy.Generation); return true;
        }
    }
    public ImmutableArray<AppearanceParent> Parents()
    {
        lock (gate) return actors.Values.Where(a => parents.ContainsKey(a.Generation)).Select(a => new AppearanceParent(a, parents[a.Generation])).ToImmutableArray();
    }
    public ImmutableArray<AppearanceActor> Descendants(AppearanceActor source)
    {
        lock (gate) return actors.Values.Where(actor =>
        {
            for (var current = actor; parents.TryGetValue(current.Generation, out var parent); current = parent)
                if (parent == source) return true;
            return false;
        }).ToImmutableArray();
    }
    public AppearanceReplaySelection<T>? Inherited(AppearanceActor copy)
    {
        lock (gate) return Current(copy) && parents.TryGetValue(copy.Generation, out var parent) ? SelectLocked(parent) : null;
    }
    public AppearanceActor? Parent(AppearanceActor copy) { lock (gate) return parents.GetValueOrDefault(copy.Generation); }
    public AppearanceReplaySelection<T> SetInherited(AppearanceActor copy, T value)
    {
        lock (gate)
        {
            var source = Inherited(copy) ?? throw new InvalidOperationException("Copy source is unavailable.");
            var selection = new AppearanceReplaySelection<T>(copy, ++revision, value) { Source = source.Actor };
            inherited[copy.Generation] = (source, selection); return selection;
        }
    }
    public void InvalidateInherited(AppearanceActor copy) { lock (gate) inherited.Remove(copy.Generation); }
    public bool IsCurrent(AppearanceActor actor) { lock (gate) return Current(actor); }
    private bool Current(AppearanceActor actor) => actor.IsAlive && actors.GetValueOrDefault(actor.Identity.Address) == actor;
    public AppearanceReplaySelection<T> Set(AppearanceActor actor, T value)
    {
        lock (gate)
        {
            if (!Current(actor)) throw new InvalidOperationException("Actor is no longer available.");
            var selection = new AppearanceReplaySelection<T>(actor, ++revision, value); selections[actor.Generation] = selection; return selection;
        }
    }
    public AppearanceReplaySelection<T>? Select(AppearanceActor actor)
    {
        lock (gate) return SelectLocked(actor);
    }
    private AppearanceReplaySelection<T>? SelectLocked(AppearanceActor actor)
    {
        if (!Current(actor)) return null;
        selections.TryGetValue(actor.Generation, out var own);
        var source = parents.TryGetValue(actor.Generation, out var parent) ? SelectLocked(parent) : null;
        if (own is not null && (source is null || temporary?.Invoke(own.Value) == true || temporary?.Invoke(source.Value) != true)) return own;
        if (source is null) { inherited.Remove(actor.Generation); return null; }
        if (inherited.TryGetValue(actor.Generation, out var previous) && previous.Source == source) return previous.Selection;
        var selection = new AppearanceReplaySelection<T>(actor, ++revision, inherit is null ? source.Value : inherit(actor, source.Value)) { Source = source.Actor };
        inherited[actor.Generation] = (source, selection); return selection;
    }
    public bool IsCurrent(AppearanceReplaySelection<T> selection)
    {
        lock (gate) return Current(selection.Actor) && SelectLocked(selection.Actor) == selection;
    }
    public T? Remove(AppearanceActor actor)
    {
        lock (gate) return selections.Remove(actor.Generation, out var selection) ? selection.Value : null;
    }
    public AppearanceModel Track(AppearanceActor actor, nint address)
    {
        lock (gate)
        {
            if (!Current(actor) || address == 0) throw new InvalidOperationException("Actor model is unavailable.");
            if (models.TryGetValue(address, out var model) && model.Actor == actor) return model;
            foreach (var old in models.Values.Where(m => m.Actor == actor).ToArray()) models.Remove(old.Address);
            model = new(actor, address, ++modelGeneration); models[address] = model; return model;
        }
    }
    public bool IsCurrent(AppearanceModel model)
    {
        lock (gate) return Current(model.Actor) && models.GetValueOrDefault(model.Address) == model;
    }
    public void DestroyModel(nint address) { lock (gate) models.Remove(address); }
    public AppearanceModel? FindModel(nint address) { lock (gate) return models.GetValueOrDefault(address); }
    public void Forget(nint address) { lock (gate) { if (actors.TryGetValue(address, out var actor)) ForgetLocked(actor); } }
    private void ForgetLocked(AppearanceActor actor)
    {
        actor.Expire(); actors.Remove(actor.Identity.Address); selections.Remove(actor.Generation); inherited.Remove(actor.Generation); parents.Remove(actor.Generation);
        foreach (var model in models.Values.Where(m => m.Actor == actor).ToArray()) models.Remove(model.Address);
    }
    public void Clear()
    {
        lock (gate) { foreach (var actor in actors.Values) actor.Expire(); actors.Clear(); models.Clear(); selections.Clear(); parents.Clear(); inherited.Clear(); }
    }
}
