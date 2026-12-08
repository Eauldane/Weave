using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed record AppearanceReplayResult(ApplyOutcome Outcome, IssueCode? Code = null, string Detail = "");

public sealed class AppearanceReplayReceipt(AppearanceActor actor)
{
    private readonly TaskCompletionSource<AppearanceReplayResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AppearanceModel? model;
    public AppearanceActor Actor { get; } = actor;
    public Task<AppearanceReplayResult> Completion => completion.Task;
    public AppearanceModel? AppliedModel => Volatile.Read(ref model);
    public void InvalidateModel() => Volatile.Write(ref model, null);
    public void Succeed(AppearanceModel applied) { Volatile.Write(ref model, applied); completion.TrySetResult(new(ApplyOutcome.Applied)); }
    public void Fail(Exception error) => completion.TrySetResult(new(ApplyOutcome.Retryable, IssueCode.NativeRejection, error.Message));
    public void ActorAbsent() => completion.TrySetResult(new(ApplyOutcome.Retryable, IssueCode.ActorAbsent, "Actor is unavailable."));
    public void Cancel() => completion.TrySetResult(new(ApplyOutcome.Cancelled));
}

public sealed class AppearanceReplayCompletions
{
    private readonly HashSet<AppearanceReplayReceipt> pending = [];
    public AppearanceReplayReceipt Begin(AppearanceActor actor)
    {
        var receipt = new AppearanceReplayReceipt(actor); pending.Add(receipt); return receipt;
    }
    public void Update(Func<AppearanceActor, bool> current)
    {
        foreach (var receipt in pending.ToArray())
        {
            if (!receipt.Completion.IsCompleted && (!receipt.Actor.IsAlive || !current(receipt.Actor))) receipt.ActorAbsent();
            if (receipt.Completion.IsCompleted) pending.Remove(receipt);
        }
    }
    public void Cancel()
    {
        foreach (var receipt in pending) receipt.Cancel();
        pending.Clear();
    }
}
