using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed record AppearanceReplayResult(ApplyOutcome Outcome, IssueCode? Code = null, string Detail = "");

public sealed class AppearanceReplayClock
{
    private long? previous;
    public long ActiveMilliseconds { get; private set; }
    public bool Paused { get; private set; }

    public void Update(long now, bool paused)
    {
        if (!Paused && previous is { } last) ActiveMilliseconds += now - last;
        previous = now;
        Paused = paused;
    }

    public bool TimedOut(long started) => !Paused && ActiveMilliseconds - started >= 60_000;
}

public sealed class AppearanceReplayReceipt(AppearanceActor actor, bool restoring = false)
{
    private readonly TaskCompletionSource<AppearanceReplayResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AppearanceModel? model;
    public AppearanceActor Actor { get; } = actor;
    public Task<AppearanceReplayResult> Completion => completion.Task;
    public AppearanceModel? AppliedModel => Volatile.Read(ref model);
    public void InvalidateModel() => Volatile.Write(ref model, null);
    public void Succeed(AppearanceModel applied) { Volatile.Write(ref model, applied); completion.TrySetResult(new(ApplyOutcome.Applied)); }
    public void Fail(Exception error) => completion.TrySetResult(new(ApplyOutcome.Retryable, IssueCode.NativeRejection, error.Message));
    internal void TimeOut() => completion.TrySetResult(new(ApplyOutcome.Retryable, IssueCode.CompletionUnobservable,
        restoring ? "Appearance restoration timed out." : "Appearance replay timed out."));
    public void ActorAbsent() => completion.TrySetResult(new(ApplyOutcome.Retryable, IssueCode.ActorAbsent, "Actor is unavailable."));
    public void Cancel() => completion.TrySetResult(new(ApplyOutcome.Cancelled));
}

public sealed class AppearanceReplayCompletions
{
    public AppearanceReplayClock Clock { get; } = new();
    private readonly Dictionary<AppearanceReplayReceipt, long> pending = [];
    public AppearanceReplayReceipt Begin(AppearanceActor actor, bool restoring = false)
    {
        var receipt = new AppearanceReplayReceipt(actor, restoring); pending.Add(receipt, Clock.ActiveMilliseconds); return receipt;
    }
    public void Update(Func<AppearanceActor, bool> current)
    {
        foreach (var (receipt, started) in pending.ToArray())
        {
            if (!receipt.Completion.IsCompleted)
            {
                if (!receipt.Actor.IsAlive || !current(receipt.Actor)) receipt.ActorAbsent();
                else if (Clock.TimedOut(started)) receipt.TimeOut();
            }
            if (receipt.Completion.IsCompleted) pending.Remove(receipt);
        }
    }
    public void Cancel()
    {
        foreach (var receipt in pending.Keys) receipt.Cancel();
        pending.Clear();
    }
}
