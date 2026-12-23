using CommonSync.Contracts;
using Weave.Appearance;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Weave.Core;

namespace Weave;

public sealed partial class NativeResourceService
{
    private readonly Dictionary<string, Task<ApplyResult>> resourceReleases = new(StringComparer.Ordinal);

    internal IDisposable? PinSyncedBodyResources(NativeActor actor)
    {
        CheckFramework();
        if (MatchDesignActor(actor) is not { } target || !actors.Registry.HasTemporaryAssignment(target.Actor)
            || actors.Registry.Select(target.Actor, router.Active).Snapshot is not { } snapshot) return null;
        Initialize(snapshot);
        return deformerHooks!.PinSkeletonResources(target.Actor, snapshot);
    }

    internal unsafe bool IsGearModded(NativeActor actor, byte slot)
    {
        if (MatchDesignActor(actor) is not { } target ||
            actors.Registry.Select(target.Actor, router.Active).Snapshot is not { Files.Count: > 0 } snapshot)
            return false;
        var character = (Character*)actor.Address;
        var model = slot < 2 ? (CharacterBase*)character->DrawData.WeaponData[slot].Weapon
            : (CharacterBase*)character->DrawObject;
        return NativeLoadedActorResources.IsSlotRedirected(router, model, slot < 2 ? 0 : slot - 2, snapshot);
    }

    public unsafe LocalResourceCapture CaptureResources(NativeResourceActor actor)
    {
        CheckFramework();
        if (!actors.IsCurrent(actor.Actor)) return new(CaptureOutcome.Unavailable, 0, [], null, [new(6, IssueCode.ActorAbsent, "Actor is unavailable.")]);
        var snapshot = actors.Registry.Select(actor.Actor, router.Active).Snapshot;
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Actor.Identity.Address;
        if (native->DrawObject == null || redraw.Phase(actor.Actor) is { } phase && phase != ActorRedrawPhase.Finished)
            return new(CaptureOutcome.Unavailable, 0, [], null, [new(6, IssueCode.LocalResourceUnavailable, "Actor resources are still drawing.")]);
        var loaded = snapshot is null ? [] : new NativeLoadedActorResources(router, snapshot).Read(&native->DrawObject->Object, actors.Registry, actor.Actor);
        return capture.CaptureForSync(actor.Actor, snapshot, loaded, Lods.Cache.IsRenderOnly);
    }
    public async Task<ApplyResult> StageResources(NativeResourceActor actor, ulong generation, string owner, LocalResourceBinding binding, Func<ulong> currentGeneration, CancellationToken token, Guid registration)
    {
        var requestId = binding.RequestId; (NativeFileSnapshot Snapshot, string? Directory)? prepared = null;
        ResourceStageOperation? staging = null;
        var accepted = false;
        try
        {
            var plan = ResourceBindingPlan.Create(binding);
            var stage = staging = await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); CheckTarget(actor, generation, currentGeneration);
                if (plan.Role >= 256 && (!client.IsGPosing || actor.Actor.Identity.Index is < 201 or >= 243)) throw new NotSupportedException("Session actor is unavailable.");
                return leases.BeginStage(owner, new(actor.Actor, generation), plan, registration);
            });
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, stage.Token);
            prepared = await Task.Run(() =>
            {
                cancellation.Token.ThrowIfCancellationRequested(); plan.CheckFiles();
                return PrepareCollection(Guid.NewGuid(), "CommonSync", plan.Collection, cancellation.Token, plan.ResolvedFiles);
            }, cancellation.Token);
            return await framework.RunOnFrameworkThread(() =>
            {
                cancellation.Token.ThrowIfCancellationRequested(); CheckTarget(actor, generation, currentGeneration);
                accepted = leases.CompleteStage(stage, prepared.Value.Snapshot);
                return ResourceResult(requestId, accepted ? ApplyOutcome.Applied : ApplyOutcome.Cancelled);
            });
        }
        catch (OperationCanceledException) { return ResourceResult(requestId, ApplyOutcome.Cancelled); }
        catch (Exception exception) { return ResourceFailure(requestId, exception); }
        finally
        {
            try
            {
                if (!accepted && prepared is { } abandoned) _ = RetireSnapshot(abandoned.Snapshot.Revision);
            }
            finally { staging?.FileWork.Dispose(); }
        }
    }
    public async Task<ApplyResult> ActivateResources(NativeResourceActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> currentGeneration, CancellationToken token)
    {
        try
        {
            var validation = await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); CheckTarget(actor, generation, currentGeneration);
                return leases.BeginValidation(owner, new(actor.Actor, generation), apply);
            });
            var plan = validation.Plan;
            using (validation.FileWork)
                await Task.Run(plan.CheckFiles, token);
            using var change = await SyncActorOperations.Enter(actor.Actor, token);
            return await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); CheckTarget(actor, generation, currentGeneration);
                var lease = leases.Find(owner);
                if (lease?.Staged is null || !ReferenceEquals(lease.Binding, plan)) throw new StagedResourceMismatchException("Staged resource binding changed.");
                Initialize(leases.StagedSnapshot(owner, new(actor.Actor, generation), apply));
                var previous = lease.Active;
                leases.Activate(owner, new(actor.Actor, generation), apply);
                animationHistory.Transition("Activated", actor.Actor);
                if (!ReferenceEquals(previous, lease.Active)) ScheduleLodCheck(lease, currentGeneration);
                return ResourceResult(apply.RequestId, ApplyOutcome.Applied);
            });
        }
        catch (OperationCanceledException) { return ResourceResult(apply.RequestId, ApplyOutcome.Cancelled); }
        catch (Exception exception) { return ResourceFailure(apply.RequestId, exception); }
    }
    public async Task<ApplyResult> RedrawResources(NativeResourceActor actor, ulong generation, string owner, ulong requestId, Func<ulong> currentGeneration, CancellationToken token)
    {
        try
        {
            using var change = await SyncActorOperations.Enter(actor.Actor, token);
            var operation = await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); CheckTarget(actor, generation, currentGeneration);
                var lease = leases.Redraw(owner, new(actor.Actor, generation), requestId);
                animationHistory.Transition("Redraw", actor.Actor);
                var snapshot = actors.Registry.Select(actor.Actor, router.Active).Snapshot;
                Initialize(snapshot);
                bool ContinueRequest()
                {
                    var current = false;
                    try { current = !disposed && currentGeneration() == generation && actors.IsCurrent(actor.Actor); }
                    catch (Exception exception) { log.Debug(exception, "Coordinator generation became unavailable during a resource redraw."); }
                    if (!current)
                    {
                        leases.BeginRelease(owner);
                        if (!disposed) _ = ReleaseResources(owner);
                        return false;
                    }
                    return !lease.Releasing && lease.RequestId == requestId && ReferenceEquals(actors.Registry.Select(actor.Actor, router.Active).Snapshot, snapshot);
                }
                return (Lease: lease, Snapshot: snapshot, Ticket: redraw.Request(actor.Actor, token, ContinueRequest,
                    prepare: () => snapshot is null ? null : deformerHooks!.PinSkeletonResources(actor.Actor, snapshot)));
            });
            var result = await operation.Ticket.Completion;
            return await framework.RunOnFrameworkThread(() =>
            {
                CheckTarget(actor, generation, currentGeneration);
                if (operation.Lease.Releasing || operation.Lease.RequestId != requestId || !ReferenceEquals(actors.Registry.Select(actor.Actor, router.Active).Snapshot, operation.Snapshot)) return ResourceResult(requestId, ApplyOutcome.Cancelled);
                if (result.Outcome == ActorRedrawOutcome.Ready) animationHistory.Transition("Ready", actor.Actor);
                return RedrawResult(requestId, result);
            });
        }
        catch (OperationCanceledException) { return ResourceResult(requestId, ApplyOutcome.Cancelled); }
        catch (Exception exception) { return ResourceFailure(requestId, exception); }
    }
    public async Task<ApplyResult> ReleaseResources(string owner)
    {
        Task<ApplyResult>? release = null;
        await framework.RunOnFrameworkThread(() =>
        {
            if (!resourceReleases.TryGetValue(owner, out release) || release.IsCompletedSuccessfully && release.Result.Outcome is not (ApplyOutcome.Released or ApplyOutcome.Submitted))
                resourceReleases[owner] = release = ReleaseResourcesCore(owner);
        });
        return await release!;
    }
    private async Task<ApplyResult> ReleaseResourcesCore(string owner)
    {
        ulong request = 0;
        try
        {
            var actor = await framework.RunOnFrameworkThread(() => leases.Find(owner)?.Target.Actor);
            using var change = actor is null ? null : await SyncActorOperations.Enter(actor, CancellationToken.None);
            var operation = await framework.RunOnFrameworkThread(() =>
            {
                CheckFramework(); var lease = leases.BeginRelease(owner);
                if (lease is null || lease.Retired) return (Lease: lease, Ticket: (ActorRedrawTicket?)null);
                if (!lease.RedrawOnRelease) return (Lease: lease, Ticket: (ActorRedrawTicket?)null);
                if (!actors.IsCurrent(lease.Target.Actor)) return (Lease: lease, Ticket: (ActorRedrawTicket?)null);
                animationHistory.Transition("Releasing", lease.Target.Actor);
                Initialize(actors.Registry.Select(lease.Target.Actor, router.Active).Snapshot);
                return (Lease: lease, Ticket: redraw.Request(lease.Target.Actor, CancellationToken.None));
            });
            request = operation.Lease?.RequestId ?? 0;
            if (operation.Lease is null || operation.Lease.Retired) return ResourceResult(request, ApplyOutcome.Released);
            await Task.WhenAll(operation.Lease.PendingFileWork);
            if (operation.Ticket is not null)
            {
                var draw = await operation.Ticket.Completion;
                if (draw.Outcome != ActorRedrawOutcome.Ready && await framework.RunOnFrameworkThread(() => actors.IsCurrent(operation.Lease.Target.Actor))) return RedrawResult(request, draw);
            }
            return await framework.RunOnFrameworkThread(() =>
            {
                foreach (var snapshot in operation.Lease.PreparedSnapshots) _ = RetireSnapshot(snapshot.Revision);
                animationHistory.Transition("Released", operation.Lease.Target.Actor);
                leases.Retire(operation.Lease); return ResourceResult(request, ApplyOutcome.Released);
            });
        }
        catch (Exception exception) { return ResourceFailure(request, exception); }
    }
    private void CheckFramework()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!framework.IsInFrameworkUpdateThread) throw new InvalidOperationException("Resource operation requires the framework thread.");
    }
    private void CheckTarget(NativeResourceActor actor, ulong generation, Func<ulong> currentGeneration)
    {
        CheckFramework();
        if (generation == 0 || currentGeneration() != generation || !actors.IsCurrent(actor.Actor)) throw new ActorUnavailableException();
    }
    private sealed class ActorUnavailableException : InvalidOperationException;
    private static ApplyResult RedrawResult(ulong request, ActorRedrawResult draw) => draw.Outcome switch
    {
        ActorRedrawOutcome.Ready => ResourceResult(request, ApplyOutcome.Applied),
        ActorRedrawOutcome.Cancelled or ActorRedrawOutcome.Superseded => ResourceResult(request, ApplyOutcome.Cancelled),
        ActorRedrawOutcome.ActorAbsent => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.ActorAbsent, "Actor is unavailable."),
        ActorRedrawOutcome.Unobservable => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.CompletionUnobservable, draw.Error ?? "Draw completion is unobservable."),
        ActorRedrawOutcome.Rejected => ResourceResult(request, ApplyOutcome.Unsupported, IssueCode.UnsupportedFeature, draw.Error ?? "Actor redraw is unavailable."),
        _ => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.NativeRejection, draw.Error ?? draw.Outcome.ToString()),
    };
    private static ApplyResult ResourceFailure(ulong request, Exception exception) => exception switch
    {
        ActorUnavailableException => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.ActorAbsent, "Actor generation is unavailable."),
        ResourceOwnershipException => ResourceResult(request, ApplyOutcome.Rejected, IssueCode.OwnershipConflict, exception.Message),
        StagedResourceMismatchException => ResourceResult(request, ApplyOutcome.Rejected, IssueCode.StagedBindingMismatch, exception.Message),
        ObjectDisposedException => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.ProviderUnavailable, "Resource provider is unavailable."),
        NotSupportedException => ResourceResult(request, ApplyOutcome.Unsupported, IssueCode.UnsupportedFeature, exception.Message),
        FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or IOException => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.LocalResourceUnavailable, exception.Message),
        InvalidDataException => ResourceResult(request, ApplyOutcome.Rejected, IssueCode.InvalidData, exception.Message),
        _ => ResourceResult(request, ApplyOutcome.Retryable, IssueCode.NativeRejection, exception.Message),
    };
    private static ApplyResult ResourceResult(ulong request, ApplyOutcome outcome, IssueCode? code = null, string detail = "")
        => new(request, outcome, [new(6, outcome, []), new(7, outcome, [])], code is { } value ? [new(6, value, detail)] : []);
    private void DeletePreparedDirectory(string directory)
    {
        var target = Path.GetFullPath(directory);
        snapshotStorage.Delete(target);
        foreach (var entry in generatedSnapshots.Where(e => Path.GetFullPath(e.Value).Equals(target, StringComparison.OrdinalIgnoreCase)).ToArray()) generatedSnapshots.TryRemove(entry.Key, out _);
    }
}
