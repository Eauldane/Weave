using System.Collections.Immutable;

namespace Weave.Core;

public enum ActorRedrawPhase { Queued, Waiting, Removing, Creating, Loading, Restoring, Finished }
public enum ActorRedrawOutcome { Ready, Superseded, Cancelled, ActorAbsent, Rejected, TimedOut, Failed, Unobservable }
public readonly record struct ActorRedrawState(bool Current, bool Supported, bool Blocked, bool Eligible, bool Hidden, bool Direct, nint Model, bool Ready, long Revision, long ModelGeneration = 0, long ModelRevision = 0, bool Deferred = false, string? Failure = null);
public sealed record ActorRedrawResult(ulong RequestId, ActorRedrawOutcome Outcome, nint Model, string? Error);
public sealed record ActorRedrawRestoration(ActorResourceActor Actor, ImmutableArray<ActorResourceActor> Related);
public interface IActorRedrawBackend
{
    ActorRedrawState Read(ActorResourceActor actor);
    void Hide(ActorResourceActor actor, bool direct);
    bool Show(ActorResourceActor actor, bool direct);
}
public sealed class ActorRedrawTicket
{
    private readonly TaskCompletionSource<ActorRedrawResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ulong RequestId { get; }
    public ActorResourceActor Actor { get; }
    public ActorRedrawPhase Phase { get; internal set; }
    public Task<ActorRedrawResult> Completion => completion.Task;
    internal ActorRedrawTicket(ulong id, ActorResourceActor actor) { RequestId = id; Actor = actor; }
    internal void Complete(ActorRedrawResult result) { Phase = ActorRedrawPhase.Finished; completion.TrySetResult(result); }
}
public sealed class ActorRedrawQueue(IActorRedrawBackend backend, TimeSpan timeout)
{
    private sealed class Work(ActorRedrawTicket ticket, long revision, ImmutableArray<ActorResourceActor> actors, TimeSpan queued,
        TimeSpan timeout, CancellationToken token, Func<bool>? continueRequest, Func<IDisposable?>? prepare)
    {
        internal readonly ActorRedrawTicket Ticket = ticket;
        internal readonly long Revision = revision;
        internal ImmutableArray<ActorResourceActor> Actors = actors;
        internal readonly TimeSpan Queued = queued;
        internal readonly TimeSpan Timeout = timeout;
        internal readonly CancellationToken Token = token;
        internal readonly Func<bool>? ContinueRequest = continueRequest;
        internal readonly Func<IDisposable?>? Prepare = prepare;
        internal IDisposable? Prepared;
        internal readonly Dictionary<ActorResourceActor, ActorRedrawState> Initial = [];
        internal readonly Dictionary<ActorResourceActor, (nint Model, long Generation)> Created = [];
        internal readonly HashSet<ActorResourceActor> Hidden = [];
        internal bool Claimed;
        internal ActorRedrawOutcome? Abort;
        internal string? Error;
    }
    private readonly List<Work> work = [];
    private TaskCompletionSource<ImmutableArray<ActorRedrawResult>>? stopped;
    private Task restorationReady = Task.CompletedTask;
    private TimeSpan? restorationTimeout;
    private ImmutableArray<(ActorRedrawRestoration Plan, nint Model, long Generation)> restoration = [];
    private readonly List<ActorRedrawTicket> restorationTickets = [];
    private readonly List<ActorRedrawResult> restorationErrors = [];
    private bool restorationPending;
    private ulong requestId;
    public int Count => work.Count;
    public bool OwnsRedraw(ActorResourceActor actor) => work.Any(item => item.Claimed && item.Actors.Contains(actor));
    public ActorRedrawTicket? PendingRedraw(ActorResourceActor actor)
        => work.FirstOrDefault(item => item.Abort is null && item.Actors.Contains(actor))?.Ticket;
    public Task<ImmutableArray<ActorRedrawResult>>? Stopped => stopped?.Task;
    public ActorRedrawTicket Enqueue(ActorResourceActor actor, long revision, ImmutableArray<ActorResourceActor> related, TimeSpan now, CancellationToken token = default, Func<bool>? continueRequest = null, Func<IDisposable?>? prepare = null)
    {
        ObjectDisposedException.ThrowIf(stopped is not null, this);
        return EnqueueCore(actor, revision, related, now, token, continueRequest, prepare);
    }
    private ActorRedrawTicket EnqueueCore(ActorResourceActor actor, long revision, ImmutableArray<ActorResourceActor> related, TimeSpan now,
        CancellationToken token = default, Func<bool>? continueRequest = null, Func<IDisposable?>? prepare = null, TimeSpan? workTimeout = null)
    {
        foreach (var previous in work.Where(w => w.Ticket.Actor == actor)) previous.Abort ??= ActorRedrawOutcome.Superseded;
        var ticket = new ActorRedrawTicket(++requestId, actor);
        work.Add(new(ticket, revision, related.Prepend(actor).Distinct().ToImmutableArray(), now, workTimeout ?? timeout,
            token, continueRequest, prepare)); return ticket;
    }
    public void CancelAll() { foreach (var item in work) item.Abort ??= ActorRedrawOutcome.Cancelled; }
    public Task<ImmutableArray<ActorRedrawResult>> Stop(IEnumerable<ActorRedrawRestoration> restore, Task ready, TimeSpan? visualTimeout = null)
    {
        if (stopped is not null) return stopped.Task;
        var captured = ImmutableArray.CreateBuilder<(ActorRedrawRestoration, nint, long)>();
        foreach (var plan in restore)
        {
            try
            {
                var state = ReadState(plan.Actor);
                if (state.Current && state.Model != 0) captured.Add((plan, state.Model, state.ModelGeneration));
            }
            catch (Exception exception) { restorationErrors.Add(new(0, ActorRedrawOutcome.Failed, 0, exception.Message)); }
        }
        restoration = captured.ToImmutable();
        restorationReady = ready; restorationTimeout = visualTimeout; restorationPending = true;
        stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancelAll(); return stopped.Task;
    }
    public void AbortForFrameworkShutdown()
    {
        stopped ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (stopped.Task.IsCompleted) return;
        const string reason = "Visual restoration cancelled because the framework is shutting down.";
        var results = restorationErrors.ToList();
        foreach (var item in work.ToArray())
        {
            item.Error ??= reason; Finish(item, ActorRedrawOutcome.Cancelled);
            results.Add(item.Ticket.Completion.GetAwaiter().GetResult());
        }
        results.AddRange(restoration.Select(_ => new ActorRedrawResult(0, ActorRedrawOutcome.Cancelled, 0, reason)));
        restoration = []; restorationPending = false; restorationReady = Task.CompletedTask;
        stopped.TrySetResult(results.ToImmutableArray());
    }
    public void Tick(TimeSpan now)
    {
        foreach (var item in work.ToArray())
        {
            try
            {
                if (item.Token.IsCancellationRequested) item.Abort ??= ActorRedrawOutcome.Cancelled;
                Continue(item);
                if (now - item.Queued >= item.Timeout) item.Abort ??= ActorRedrawOutcome.TimedOut;
                var states = ReadStates(item);
                if (states.Any(p => !p.Key.IsAlive || !p.Value.Current)) item.Abort ??= ActorRedrawOutcome.ActorAbsent;
                if (states[item.Ticket.Actor].Revision != item.Revision) item.Abort ??= ActorRedrawOutcome.Superseded;
                if (item.Claimed && item.Initial.Any(p => states[p.Key].Revision != p.Value.Revision)) item.Abort ??= ActorRedrawOutcome.Superseded;
                if (states.Values.FirstOrDefault(s => s.Failure is not null).Failure is { } failure)
                { item.Abort ??= ActorRedrawOutcome.Failed; item.Error = failure; }
                if (item.Abort is not null) { Restore(item); continue; }
                switch (item.Ticket.Phase)
                {
                    case ActorRedrawPhase.Queued:
                    case ActorRedrawPhase.Waiting:
                        if (states.Values.Any(s => !s.Supported)) { Finish(item, ActorRedrawOutcome.Rejected); break; }
                        if (states.Values.Any(s => s.Blocked || !s.Eligible || s.Hidden)
                            || work.Any(w => w != item && w.Claimed && w.Actors.Intersect(item.Actors).Any()))
                        { item.Ticket.Phase = ActorRedrawPhase.Waiting; break; }
                        item.Prepared = item.Prepare?.Invoke();
                        foreach (var (actor, state) in states) item.Initial.Add(actor, state);
                        item.Claimed = true; item.Ticket.Phase = ActorRedrawPhase.Removing;
                        foreach (var (actor, state) in states)
                        {
                            if (!Continue(item)) { Restore(item); break; }
                            if (actor != item.Ticket.Actor && Missing(actor, ReadState(actor))) { Drop(item, actor); continue; }
                            item.Hidden.Add(actor);
                            try { backend.Hide(actor, state.Direct); }
                            catch when (actor != item.Ticket.Actor && Missing(actor, ReadState(actor))) { Drop(item, actor); }
                        }
                        if (item.Abort is null && item.Actors.All(a => item.Initial[a].Direct)) AdvanceRemoved(item);
                        break;
                    case ActorRedrawPhase.Removing:
                        AdvanceRemoved(item); break;
                    case ActorRedrawPhase.Creating:
                        Show(item); break;
                    case ActorRedrawPhase.Loading:
                        foreach (var (actor, state) in states)
                        {
                            if (state.Model == 0 || state.ModelGeneration == 0) continue;
                            if (item.Created.TryGetValue(actor, out var model) && model != (state.Model, state.ModelGeneration)) item.Abort = ActorRedrawOutcome.Superseded;
                            else item.Created[actor] = (state.Model, state.ModelGeneration);
                        }
                        if (item.Abort is not null) Restore(item);
                        else if (states.Values.All(s => !s.Blocked && !s.Hidden && s.Model != 0 && s.Ready))
                        {
                            if (states.Values.Any(s => s.ModelGeneration == 0)) Finish(item, ActorRedrawOutcome.Unobservable);
                            else if (states.Any(p => p.Value.ModelRevision != item.Initial[p.Key].Revision || p.Value.ModelGeneration == item.Initial[p.Key].ModelGeneration))
                                Finish(item, ActorRedrawOutcome.Superseded);
                            else Finish(item, ActorRedrawOutcome.Ready, states[item.Ticket.Actor].Model);
                        }
                        break;
                }
            }
            catch (Exception e)
            {
                item.Error = e.Message; item.Abort ??= ActorRedrawOutcome.Failed;
                try
                {
                    var states = ReadStates(item);
                    if (item.Abort == ActorRedrawOutcome.Failed && Missing(item.Ticket.Actor, states[item.Ticket.Actor])) item.Abort = ActorRedrawOutcome.ActorAbsent;
                    Restore(item);
                }
                catch (Exception cleanup) { item.Error = $"{e.Message}; {cleanup.Message}"; item.Ticket.Phase = ActorRedrawPhase.Restoring; }
            }
        }
        AdvanceStop(now);
    }
    private void AdvanceStop(TimeSpan now)
    {
        if (stopped is null || stopped.Task.IsCompleted || work.Count != 0) return;
        if (restorationPending)
        {
            if (!restorationReady.IsCompleted) return;
            restorationPending = false;
            if (!restorationReady.IsCompletedSuccessfully)
            {
                stopped.TrySetResult([new(0, ActorRedrawOutcome.Failed, 0, restorationReady.Exception?.GetBaseException().Message ?? "Appearance restoration was cancelled.")]);
                restoration = []; return;
            }
            var candidates = new List<(ActorRedrawRestoration Plan, long Revision)>();
            foreach (var (plan, model, generation) in restoration)
            {
                try
                {
                    var current = ReadState(plan.Actor);
                    if (current.Current && current.Model == model && current.ModelGeneration == generation) candidates.Add((plan, current.Revision));
                }
                catch (Exception exception) { restorationErrors.Add(new(0, ActorRedrawOutcome.Failed, 0, exception.Message)); }
            }
            var dependents = candidates.SelectMany(candidate => candidate.Plan.Related).ToHashSet();
            foreach (var (plan, revision) in candidates.Where(candidate => !dependents.Contains(candidate.Plan.Actor)))
                restorationTickets.Add(EnqueueCore(plan.Actor, revision, plan.Related, now, workTimeout: restorationTimeout));
            restoration = [];
        }
        if (work.Count == 0) stopped.TrySetResult(restorationErrors.Concat(restorationTickets.Select(ticket => ticket.Completion.GetAwaiter().GetResult())).ToImmutableArray());
    }
    private void AdvanceRemoved(Work item)
    {
        var states = ReadStates(item);
        if (!Continue(item)) { Restore(item); return; }
        if (states.Any(p => !p.Value.Current || !p.Key.IsAlive)) { item.Abort = ActorRedrawOutcome.ActorAbsent; Restore(item); return; }
        if (states.Any(p => p.Value.Revision != item.Initial[p.Key].Revision)) { item.Abort = ActorRedrawOutcome.Superseded; Restore(item); return; }
        if (states.Values.Any(s => s.Blocked)) return;
        if (states.Any(p => !item.Initial[p.Key].Deferred && p.Value.Model != 0 && p.Value.Model != item.Initial[p.Key].Model))
        { item.Abort = ActorRedrawOutcome.Superseded; Restore(item); return; }
        if (states.Any(p => item.Initial[p.Key].Deferred
            ? p.Value.Model == 0 || p.Value.ModelGeneration == 0 || p.Value.ModelGeneration == item.Initial[p.Key].ModelGeneration
            : p.Value.Model != 0)) return;
        item.Ticket.Phase = ActorRedrawPhase.Creating; Show(item);
    }
    private void Show(Work item)
    {
        if (!Continue(item)) { Restore(item); return; }
        foreach (var actor in item.Hidden.ToArray())
        {
            if (Missing(actor, ReadState(actor)))
            {
                if (actor == item.Ticket.Actor) { item.Hidden.Remove(actor); item.Abort ??= ActorRedrawOutcome.ActorAbsent; }
                else Drop(item, actor);
            }
            else
            {
                try { if (backend.Show(actor, item.Initial[actor].Direct)) item.Hidden.Remove(actor); }
                catch when (actor != item.Ticket.Actor && Missing(actor, ReadState(actor))) { Drop(item, actor); }
            }
        }
        if (item.Abort is not null) Restore(item);
        else if (item.Hidden.Count == 0) item.Ticket.Phase = ActorRedrawPhase.Loading;
    }
    private void Restore(Work item)
    {
        item.Ticket.Phase = ActorRedrawPhase.Restoring;
        foreach (var actor in item.Hidden.ToArray())
        {
            if (Missing(actor, ReadState(actor)))
            {
                if (actor == item.Ticket.Actor) item.Hidden.Remove(actor);
                else Drop(item, actor);
            }
            else
            {
                try { if (backend.Show(actor, item.Initial[actor].Direct)) item.Hidden.Remove(actor); }
                catch when (actor != item.Ticket.Actor && Missing(actor, ReadState(actor))) { Drop(item, actor); }
            }
        }
        if (item.Hidden.Count == 0) Finish(item, item.Abort ?? ActorRedrawOutcome.Failed);
    }
    private void Finish(Work item, ActorRedrawOutcome outcome, nint model = 0)
    {
        try { item.Prepared?.Dispose(); }
        catch (Exception exception) { item.Error ??= exception.Message; outcome = ActorRedrawOutcome.Failed; model = 0; }
        work.Remove(item); item.Ticket.Complete(new(item.Ticket.RequestId, outcome, model, item.Error));
    }
    private static bool Continue(Work item)
    {
        if (item.ContinueRequest?.Invoke() != false) return true;
        item.Abort ??= ActorRedrawOutcome.Cancelled; return false;
    }
    private ActorRedrawState ReadState(ActorResourceActor actor) => actor.IsAlive ? backend.Read(actor) : default;
    private static bool Missing(ActorResourceActor actor, ActorRedrawState state) => !actor.IsAlive || !state.Current;
    private static void Drop(Work item, ActorResourceActor actor)
    {
        item.Actors = item.Actors.Remove(actor); item.Initial.Remove(actor); item.Created.Remove(actor); item.Hidden.Remove(actor);
    }
    private Dictionary<ActorResourceActor, ActorRedrawState> ReadStates(Work item)
    {
        var states = item.Actors.ToDictionary(a => a, ReadState);
        foreach (var actor in states.Where(p => p.Key != item.Ticket.Actor && Missing(p.Key, p.Value)).Select(p => p.Key).ToArray())
        {
            Drop(item, actor); states.Remove(actor);
        }
        return states;
    }
}
