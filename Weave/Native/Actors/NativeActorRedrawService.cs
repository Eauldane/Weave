using System.Collections.Immutable;
using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Weave.Core;

namespace Weave;

internal sealed class NativeActorRedrawService
{
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly IObjectTable objects;
    private readonly NativeActorRouting actors;
    private readonly Backend backend;
    private readonly ActorRedrawQueue queue;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<long, ActorRedrawTicket> latest = [];
    private Action<ImmutableArray<ActorRedrawResult>>? stopped;
    private bool stopping;

    internal NativeActorRedrawService(IFramework framework, IObjectTable objects, NativeActorRouting actors, ICondition conditions, IClientState client, ITargetManager targets,
        Func<ActorResourceActor, Action, CancellationToken, Func<bool>?, Task> screenRefresh, IPluginLog log)
    {
        this.framework = framework; this.objects = objects; this.actors = actors; this.log = log; backend = new(actors, objects, conditions, client, targets, screenRefresh);
        queue = new(backend, TimeSpan.FromSeconds(60)); framework.Update += Update;
    }
    internal ActorRedrawPhase? Phase(ActorResourceActor actor) => latest.GetValueOrDefault(actor.Generation)?.Phase;
    internal bool OwnsRedraw(ActorResourceActor actor) => queue.OwnsRedraw(actor);
    internal bool CanRefreshLods(ActorResourceActor actor)
        => !stopping && queue.PendingRedraw(actor) == null && backend.Read(actor) is
            { Current: true, Supported: true, Blocked: false, Eligible: true, Hidden: false, Ready: true, Deferred: false };
    internal ActorRedrawResult? Result(ActorResourceActor actor)
        => latest.GetValueOrDefault(actor.Generation) is { Completion.IsCompletedSuccessfully: true } ticket ? ticket.Completion.GetAwaiter().GetResult() : null;
    internal ActorRedrawTicket Request(ActorResourceActor actor, CancellationToken token, Func<bool>? continueRequest = null, bool includeLocalOnly = false, Func<IDisposable?>? prepare = null)
    {
        if (stopping) throw new ObjectDisposedException(nameof(NativeActorRedrawService));
        if (!actors.IsCurrent(actor)) throw new InvalidOperationException("Actor is no longer available.");
        actors.Actors();
        var related = actors.Registry.Dependents(actor, includeLocalOnly).Where(actors.IsCurrent).ToImmutableArray();
        return Enqueue(actor, related, token, continueRequest, prepare);
    }
    internal ActorRedrawTicket[] RequestAll(CancellationToken token)
    {
        if (stopping) throw new ObjectDisposedException(nameof(NativeActorRedrawService));
        var candidates = new HashSet<ActorResourceActor>();
        var tickets = new HashSet<ActorRedrawTicket>();
        foreach (var entry in actors.Actors())
        {
            var actor = entry.Actor;
            var state = backend.Read(actor);
            if (!state.Current || !state.Supported || state.Deferred) continue;
            if (queue.PendingRedraw(actor) is { } pending) tickets.Add(pending);
            else if (state.Model != 0 && !state.Hidden) candidates.Add(actor);
        }
        var groups = candidates.ToDictionary(actor => actor,
            actor => actors.Registry.Dependents(actor, includeLocalOnly: true).Where(candidates.Contains).ToImmutableArray());
        var dependents = groups.Values.SelectMany(group => group).ToHashSet();
        foreach (var (actor, related) in groups)
            if (!dependents.Contains(actor)) tickets.Add(Enqueue(actor, related, token));
        return tickets.ToArray();
    }
    private ActorRedrawTicket Enqueue(ActorResourceActor actor, ImmutableArray<ActorResourceActor> related, CancellationToken token, Func<bool>? continueRequest = null, Func<IDisposable?>? prepare = null)
    {
        var ticket = queue.Enqueue(actor, actors.Revision(actor), related, clock.Elapsed, token, continueRequest, prepare); latest[actor.Generation] = ticket; return ticket;
    }
    private void Update(IFramework _) => Update();
    private void Update()
    {
        if (stopping && framework.IsFrameworkUnloading)
        {
            queue.AbortForFrameworkShutdown(); backend.CleanupScreens(latest.Keys.ToArray());
            framework.Update -= Update; var callback = stopped; stopped = null; latest.Clear();
            callback?.Invoke(queue.Stopped!.GetAwaiter().GetResult()); return;
        }
        var started = Stopwatch.GetTimestamp();
        try { queue.Tick(clock.Elapsed); }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (elapsed >= 50) log.Warning("Slow native redraw tick: {ElapsedMs:F2} ms synchronous execution", elapsed);
        }
        try { backend.RestoreTarget(); }
        finally
        {
            backend.CleanupScreens(latest.Values.Where(t => t.Completion.IsCompleted).Select(t => t.Actor.Generation));
            foreach (var key in latest.Where(p => !p.Value.Actor.IsAlive && p.Value.Completion.IsCompleted).Select(p => p.Key).ToArray()) latest.Remove(key);
            if (stopping && queue.Stopped is { IsCompleted: true } completion)
            {
                framework.Update -= Update; var callback = stopped; stopped = null;
                callback?.Invoke(completion.GetAwaiter().GetResult());
            }
        }
    }
    internal void Stop(Action<ImmutableArray<ActorRedrawResult>> completed, IEnumerable<ActorResourceActor> restore, Task appearanceStopped,
        TimeSpan visualTimeout)
    {
        stopping = true; stopped = completed;
        if (framework.IsFrameworkUnloading) { Update(); return; }
        var affected = restore.Concat(latest.Values.Where(ticket => !ticket.Completion.IsCompleted).Select(ticket => ticket.Actor))
            .Distinct().Where(actors.IsCurrent).ToArray();
        var plans = affected
            .Select(actor => new ActorRedrawRestoration(actor, actors.Registry.Dependents(actor, includeLocalOnly: true).Where(actors.IsCurrent).ToImmutableArray()));
        queue.Stop(plans, appearanceStopped, visualTimeout); Update();
    }
    internal void PollStop() { if (stopping && stopped is not null) Update(); }
    private sealed unsafe class Backend(NativeActorRouting actors, IObjectTable objects, ICondition conditions, IClientState client, ITargetManager targets,
        Func<ActorResourceActor, Action, CancellationToken, Func<bool>?, Task> screenRefresh) : IActorRedrawBackend
    {
        private ActorResourceActor? previousTarget;
        private readonly Dictionary<long, (CancellationTokenSource Cancellation, Task Completion)> screens = [];
        private static bool Screen(ActorResourceActor actor) => actor.Identity.Index is >= 440 and < 448;
        internal void CleanupScreens(IEnumerable<long> generations)
        {
            foreach (var generation in generations)
                if (screens.Remove(generation, out var work)) { work.Cancellation.Cancel(); work.Cancellation.Dispose(); }
        }
        private bool Blocked => conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51] || conditions[ConditionFlag.OccupiedInCutSceneEvent];
        public ActorRedrawState Read(ActorResourceActor actor)
        {
            if (!actors.IsCurrent(actor)) return default;
            var native = (GameObject*)actor.Identity.Address; var blocked = Blocked; var supported = NativeRedrawMemory.Supported(native);
            var creation = actors.Creation(actor, (nint)native->DrawObject);
            var failure = screens.TryGetValue(actor.Generation, out var work)
                ? work.Completion.IsFaulted ? work.Completion.Exception!.GetBaseException().Message : work.Completion.IsCanceled ? "Screen refresh cancelled." : null : null;
            return new(true, supported, blocked, Screen(actor) || NativeRedrawMemory.Eligible(native) && !NativeRedrawMemory.Fishing((Character*)native),
                !Screen(actor) && NativeRedrawMemory.Hidden(native), NativeRedrawPolicy.Direct(actor.Identity.Index, client.IsLoggedIn, client.IsGPosing), (nint)native->DrawObject,
                supported && !blocked && NativeRedrawMemory.Ready(native), actors.Revision(actor), creation?.Generation ?? 0, creation?.Revision ?? 0, Screen(actor), failure);
        }
        public void Hide(ActorResourceActor actor, bool direct)
        {
            if (!actors.IsCurrent(actor)) throw new InvalidOperationException("Actor is no longer available.");
            var native = (GameObject*)actor.Identity.Address;
            if (Screen(actor))
            {
                var cancellation = new CancellationTokenSource(); var revision = actors.Revision(actor);
                try
                {
                    var completion = screenRefresh(actor, () => { NativeRedrawMemory.Disable(native); NativeRedrawMemory.Enable(native); }, cancellation.Token,
                        () => actors.Revision(actor) == revision);
                    screens[actor.Generation] = (cancellation, completion); return;
                }
                catch { cancellation.Dispose(); throw; }
            }
            if (targets.Target?.Address == actor.Identity.Address) previousTarget = actor;
            NativeRedrawMemory.SetHidden(native, true);
            if (direct) { using var scope = actors.EnterActor(actor.Identity.Address); NativeRedrawMemory.Disable(native); }
        }
        public bool Show(ActorResourceActor actor, bool direct)
        {
            if (Screen(actor))
            {
                if (screens.Remove(actor.Generation, out var work)) { work.Cancellation.Cancel(); work.Cancellation.Dispose(); }
                return true;
            }
            if (!actors.IsCurrent(actor)) return true;
            var native = (GameObject*)actor.Identity.Address; NativeRedrawMemory.SetHidden(native, false);
            if (!direct || native->DrawObject != null) return true;
            if (Blocked) return false;
            using var scope = actors.EnterActor(actor.Identity.Address); NativeRedrawMemory.Enable(native); return true;
        }
        internal void RestoreTarget()
        {
            if (previousTarget is not { } actor) return;
            if (targets.Target is not null || !actors.IsCurrent(actor)) { previousTarget = null; return; }
            if (Blocked || !NativeRedrawMemory.Supported((GameObject*)actor.Identity.Address) || NativeRedrawMemory.Hidden((GameObject*)actor.Identity.Address)
                || !NativeRedrawMemory.Ready((GameObject*)actor.Identity.Address)) return;
            if (objects[actor.Identity.Index] is { } current && current.Address == actor.Identity.Address) targets.Target = current;
            previousTarget = null;
        }
    }
}
