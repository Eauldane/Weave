using System.Collections.Immutable;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using Weave.Core;

namespace Weave;

public sealed record NativeResourceActor(ActorResourceActor Actor, string Name);
internal sealed unsafe partial class NativeActorRouting : IDisposable
{
    internal readonly ActorResourceRegistry Registry = new();
    private readonly IObjectTable objects;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly ResourceRequestRouter router;
    private readonly IReadOnlySet<uint> humanModels;
    private readonly IReadOnlySet<uint> mannequinIds;
    private readonly GameObjectManager* manager;
    private readonly ThreadLocal<ActorResourceSelection?> owner = new();
    internal Action<ActorResourceActor>? Observed;
    internal Action<ActorResourceSelection>? ModelCreated;
    internal Action<ActorResourceActor>? OwnershipChanged;
    internal Action<ActorResourceIdentity, ActorResourceIdentity>? Copied;
    internal volatile CollectionOwnership Ownership = new();

    internal NativeActorRouting(IObjectTable objects, IFramework framework, ResourceRequestRouter router, ISigScanner scanner, IClientState client,
        IReadOnlySet<uint> humanModels, IReadOnlySet<uint> mannequinIds)
    {
        this.objects = objects; this.framework = framework; this.router = router; this.client = client;
        this.humanModels = humanModels; this.mannequinIds = mannequinIds;
        manager = (GameObjectManager*)scanner.GetStaticAddressFromSig(NativeActorSignatures.ObjectManager);
        framework.Update += Update;
    }
    internal ImmutableArray<NativeResourceActor> Actors()
    {
        var current = objects.OfType<ICharacter>().ToArray();
        var observed = Registry.Observe(current.Select(a => new ActorResourceIdentity(a.ObjectIndex, a.GameObjectId, a.Address, ((GameObject*)a.Address)->EntityId)));
        BindRoots(observed);
        var result = ImmutableArray.CreateBuilder<NativeResourceActor>();
        for (var i = 0; i < observed.Length; i++)
        {
            BindTree(observed[i]); if (IsCurrent(observed[i])) result.Add(new(observed[i], current[i].Name.TextValue));
        }
        return result.ToImmutable();
    }
    internal unsafe NativeResourceActor? AtIndex(ushort index)
    {
        if (index >= objects.Length || objects[index] is not ICharacter current) return null;
        var identity = new ActorResourceIdentity(current.ObjectIndex, current.GameObjectId, current.Address, ((GameObject*)current.Address)->EntityId);
        var actor = Registry.FindActor(current.Address);
        if (actor?.Identity != identity) { Refresh(); actor = Registry.FindActor(current.Address); }
        return actor is not null && actor.Identity == identity && IsCurrent(actor) ? new(actor, current.Name.TextValue) : null;
    }
    internal ImmutableArray<ActorResourceActor> CurrentActors { get; private set; } = [];
    private void Update(IFramework _) => CurrentActors = Refresh();
    private ImmutableArray<ActorResourceActor> Refresh()
    {
        var current = objects.OfType<ICharacter>().Select(a => new ActorResourceIdentity(a.ObjectIndex, a.GameObjectId, a.Address, ((GameObject*)a.Address)->EntityId));
        var observed = Registry.Observe(current); BindRoots(observed); foreach (var actor in observed) BindTree(actor); return observed;
    }
    private void BindRoots(ImmutableArray<ActorResourceActor> observed)
    {
        copies.Prune();
        if (!mannequinNames.IsEmpty)
            foreach (var actor in mannequinNames.Keys.Where(actor => !actor.IsAlive)) mannequinNames.TryRemove(actor, out _);
        foreach (var actor in observed) if (IsCurrent(actor)) copies.Refresh(actor, RuleContext(actor));
        RecoverCopies(observed);
        foreach (var actor in observed) if (IsCurrent(actor)) { UpdateOwnership(actor); Observed?.Invoke(actor); }
        foreach (var actor in observed)
            if (IsCurrent(actor)) Registry.BindModel((nint)((GameObject*)actor.Identity.Address)->DrawObject, actor);
    }
    internal bool IsCurrent(ActorResourceActor actor)
    {
        if (!Registry.IsCurrent(actor)) return false;
        if (manager != null && NativeActorMemory.Matches(&manager->Objects, actor.Identity)) return true;
        ForgetActor(actor); return false;
    }
    internal void ForgetActor(nint address)
    {
        if (Registry.FindActor(address) is { } actor) ForgetActor(actor);
    }
    private void ForgetActor(ActorResourceActor actor)
    {
        var dependents = Registry.Dependents(actor, includeLocalOnly: true).ToDictionary(child => child, child => Registry.Select(child, router.Active).Snapshot);
        Registry.ForgetActor(actor);
        foreach (var (child, previous) in dependents)
            if (Registry.IsCurrent(child) && Registry.Select(child, router.Active).Snapshot != previous) OwnershipChanged?.Invoke(child);
    }
    private ActorResourceActor? ObserveNative(GameObject* native)
    {
        if (native == null) return null;
        if (Registry.FindActor((nint)native) is { } actor && IsCurrent(actor)) return actor;
        if (!NativeOwnedActorMemory.Identity(native, manager == null ? null : &manager->Objects, out var identity)) return null;
        var observed = Registry.Observe(identity); Observed?.Invoke(observed); return observed;
    }
    private void UpdateOwnership(ActorResourceActor actor)
    {
        var before = Registry.Select(actor, router.Active).Snapshot;
        for (var current = actor; current is not null;)
        {
            var policy = Ownership;
            var source = copies.Find(current)?.Source;
            var copy = source is not null && IsCurrent(source);
            var hostile = !copy && ((Character*)current.Identity.Address)->CharacterData.IsHostile;
            var parent = copy ? source
                : ObserveNative(NativeOwnedActorMemory.Owner((GameObject*)current.Identity.Address, manager == null ? null : &manager->Objects,
                    policy.InheritOwner && policy.IncludeHostiles));
            if (!Registry.SetOwner(current, parent, copy || policy.InheritOwner, !hostile)) break;
            current = parent;
        }
        if (before != Registry.Select(actor, router.Active).Snapshot) OwnershipChanged?.Invoke(actor);
    }
    private ActorResourceSelection Select(ActorResourceActor actor)
    {
        if (owner.Value is { } current && current.Actor == actor) return current;
        UpdateOwnership(actor); Observed?.Invoke(actor); return Registry.Select(actor, router.Active);
    }
    internal ActorResourceSelection ForActor(nint address)
    {
        var actor = ObserveNative((GameObject*)address);
        if (actor is null) actor = ObserveNative(NativeOwnedActorMemory.Owner((GameObject*)address, manager == null ? null : &manager->Objects));
        if (actor is null) return new(router.Active, null);
        if (!IsCurrent(actor)) return new(null, actor);
        return WithDrawModel(Select(actor));
    }
    private ActorResourceSelection WithDrawModel(ActorResourceSelection selection)
    {
        if (selection.Creating || selection.HasModel || selection.Actor is not { } actor) return selection;
        var model = (nint)((GameObject*)actor.Identity.Address)->DrawObject;
        return Registry.WithModel(selection, model);
    }
    internal ActorResourceSelection ForModel(nint address)
    {
        var actor = Registry.FindModel(address);
        var inherited = owner.Value;
        if (actor is null)
        {
            if (inherited is not { Actor: { } parent } scope) return inherited ?? new(router.Active, null);
            return IsCurrent(parent) ? WithDrawModel(scope) : new(null, parent);
        }
        if (!IsCurrent(actor)) return new(null, actor);
        var selection = Select(actor);
        return selection.Creating ? selection : Registry.WithModel(selection, address);
    }
    internal IDisposable EnterActor(nint address) => Enter(ForActor(address));
    internal ActorResourceSelection ForAnimation(nint address)
    {
        var resolved = ForActor(address);
        if (resolved.Actor is not null || owner.Value is not { Actor: { } actor } inherited || !IsCurrent(actor))
            return resolved;
        return resolved.ForAnimation(WithDrawModel(inherited));
    }
    internal ActorResourceSelection ForIndex(int index)
        => ForAnimation(manager == null ? 0 : (nint)NativeActorMemory.AtIndex(&manager->Objects, index));
    internal ActorResourceSelection ForPapState(nint state)
        => ForAnimation(NativeAnimationMemory.PapOwner(state, manager == null ? null : &manager->Objects));
    internal nint ClipOwner(nint clip, NativeClipQueries queries)
        => queries.Owner(clip, manager == null ? null : &manager->Objects);
    internal nint ScheduleOwner(nint scheduler, delegate* unmanaged<nint, nint> timeline)
        => manager == null ? 0 : (nint)NativeActorMemory.AtIndex(&manager->Objects, NativeAnimationMemory.ScheduleIndex(scheduler, timeline));
    internal nint VfxOwner(NativeVfxOwner* parameters)
        => NativeVfxMemory.CharacterOwner(parameters, manager == null ? null : &manager->Objects);
    internal IDisposable? EnterListener(nint listener)
    {
        var actor = Registry.FindActor(NativeVfxMemory.ListenerActor(listener)) ?? Registry.FindModel(NativeVfxMemory.ListenerModel(listener));
        return actor is null ? null : Enter(IsCurrent(actor) ? WithDrawModel(Select(actor)) : new(null, actor));
    }
    internal long Revision(ActorResourceActor actor) => Registry.Select(actor, router.Active).Snapshot?.Revision ?? 0;
    internal IDisposable EnterModel(nint address) => Enter(ForModel(address));
    internal IDisposable? EnterCreation()
        => owner.Value is { } selection ? Enter(selection.ForCreation()) : null;
    internal IDisposable Enter(ActorResourceSelection selection)
    {
        var previous = owner.Value; owner.Value = selection;
        return new ActorScope(this, previous, router.EnterActor(selection));
    }
    private sealed class ActorScope(NativeActorRouting routing, ActorResourceSelection? previous, IDisposable snapshot) : IDisposable
    {
        private bool disposed;
        public void Dispose() { if (disposed) return; disposed = true; snapshot.Dispose(); routing.owner.Value = previous; }
    }
    internal void Created(nint model)
    {
        if (model != 0 && owner.Value is { Actor: { } actor } selection && IsCurrent(actor))
        {
            Registry.CreatedModel(model, actor, selection.Snapshot, router.Lifetimes);
            ModelCreated?.Invoke(Registry.WithModel(new(selection.Snapshot, actor), model));
        }
    }
    internal ActorModelCreation? Creation(ActorResourceActor actor, nint model) => Registry.Creation(actor, model);
    internal void BindTree(ActorResourceActor actor)
    {
        if (IsCurrent(actor)) NativeActorMemory.BindTree(Registry, actor, (SceneObject*)((GameObject*)actor.Identity.Address)->DrawObject);
    }
    public void Dispose() { framework.Update -= Update; copies.Clear(); mannequinNames.Clear(); Registry.Clear(); }
}
