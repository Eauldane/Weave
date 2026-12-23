using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using Dalamud.Plugin.Services;

namespace Weave.Appearance;

public sealed partial class NativeAppearanceService
{
    private readonly AppearanceReplayCompletions replayCompletions = new();
    private readonly Dictionary<AppearanceLease, Func<ulong>> appearanceGenerations = [];
    private readonly Dictionary<string, Task<ApplyResult>> appearanceReleases = new(StringComparer.Ordinal);
    private readonly HashSet<long> localAppearanceChanges = [];
    public event Action<NativeActor>? LocalChanged;

    public NativeActor? FindActor(ushort index)
    {
        CheckAppearanceFramework();
        return index < objects.Length && objects[index] is Dalamud.Game.ClientState.Objects.Types.ICharacter actor ? Handle(actor) : null;
    }
    public unsafe bool IsCurrent(NativeActor actor)
    {
        if (disposed) return false;
        try { Character(actor); return true; }
        catch (InvalidOperationException) { return false; }
    }
    public unsafe CaptureResult CaptureAppearance(NativeActor actor, ImmutableArray<ushort> requested)
    {
        try
        {
            CheckAppearanceFramework();
            if (requested.Any(id => id is < 1 or > 5)) throw new NotSupportedException("Module is outside the appearance domain.");
            var character = Character(actor);
            if (requested.IsEmpty) return new(0, CaptureOutcome.Complete, new AppearanceState(0, ImmutableDictionary<ModuleId, CssModule>.Empty).Encode().ToImmutableArray(), []);
            var model = Model(character);
            if (PendingScreen(actor.Generation) || pendingReplay.ContainsKey(actor.Index) || replayEvents.ContainsKey(actor.Generation) || pendingRebuildEffects.ContainsKey(actor.Index)
                || IsHuman(model) && ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)model)->SlotNeedsUpdateBitfield != 0)
                return new(0, CaptureOutcome.Unavailable, null, [new(1, IssueCode.Busy, "Appearance update is pending.")]);
            if (GameTransformed(character) || !NativeAppearanceMemory.Ready(character)) return new(0, CaptureOutcome.Unavailable, null, [new(1, IssueCode.Busy, "Actor model is temporarily unavailable.")]);
            var state = CaptureCore(actor); var customization = state.Get<CustomizationBody>(ModuleId.Customization)!;
            if (!items.TryGetModelType(customization.ModelId, out var type) || (type == 1 ? 0 : 1) != customization.Representation)
                return new(0, CaptureOutcome.Unavailable, null, [new(1, IssueCode.CompletionUnobservable, "Model identity is unavailable.")]);
            var parameters = state.Get<ParametersBody>(ModuleId.Parameters) ?? new([]);
            if (requested.Contains(4) && customization.Representation == 0 && parameters.Parameters.Length != 13)
                return new(0, CaptureOutcome.Unavailable, null, [new(4, IssueCode.Busy, "Appearance parameter banks are unavailable.")]);
            state = state.With(ExistingMaterials(actor)?.Preview.Capture() ?? new MaterialsBody([]));
            state = state.SelectApplyFields(true);
            state = state with { Modules = state.Modules.Where(p => requested.Contains((ushort)p.Key)).ToImmutableDictionary() };
            return new(0, CaptureOutcome.Complete, state.Encode().ToImmutableArray(), []);
        }
        catch (Exception error)
        {
            var result = AppearanceFailure(0, error); return new(0, CaptureOutcome.Unavailable, null, result.Issues);
        }
    }
    public async Task<ApplyResult> ApplyTemporaryAppearance(NativeActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> currentGeneration, CancellationToken token, Guid registration)
    {
        try
        {
            var document = ProviderDomainDocument.Decode(apply.Document, [ModuleId.Customization, ModuleId.Equipment, ModuleId.Visibility, ModuleId.Parameters, ModuleId.Materials]);
            var source = document.Actors[0]; var state = new AppearanceState(source.Role, source.Modules.ToImmutableDictionary(m => m.Id));
            var lifetime = await framework.RunOnFrameworkThread(() => Lifetime(actor));
            using var change = await SyncActorOperations.Enter(lifetime, token);
            return await ApplyAppearanceState(actor, generation, owner, state, currentGeneration, token, registration, apply.RequestId);
        }
        catch (OperationCanceledException) { return AppearanceResult(apply.RequestId, ApplyOutcome.Cancelled); }
        catch (Exception exception) { return AppearanceFailure(apply.RequestId, exception); }
    }
    private async Task<ApplyResult> ApplyAppearanceState(NativeActor actor, ulong generation, string owner, AppearanceState state,
        Func<ulong> currentGeneration, CancellationToken token, Guid registration, ulong request)
    {
        AppearanceLease? lease = null;
        try
        {
            lease = await framework.RunOnFrameworkThread(() => BeginAppearanceChange(actor, generation, owner, state, currentGeneration, token, registration));
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
            var idleStarted = Environment.TickCount64;
            var idle = await framework.RunOnFrameworkThread<Task>(() => appearanceLeases.Gate(lease.Actor).Idle);
            await idle.WaitAsync(cancellation.Token);
            var idleWait = Environment.TickCount64 - idleStarted;
            if (idleWait >= 1000)
                log.Warning("CommonSync appearance request {Request} waited {ElapsedMs} ms for actor slot {Slot} to finish its previous mutation.", request, idleWait, actor.Index);
            var receipt = await framework.RunOnFrameworkThread(() => SubmitAppearanceChange(actor, generation, lease, state, currentGeneration, cancellation.Token));
            var result = await receipt.Completion.WaitAsync(cancellation.Token);
            return await framework.RunOnFrameworkThread(() =>
            {
                CheckAppearanceTarget(actor, generation, currentGeneration, cancellation.Token);
                if (result.Outcome != ApplyOutcome.Applied) return AppearanceResult(request, result.Outcome, result.Code, result.Detail);
                if (!lease.IsActive || receipt.AppliedModel is not { } model || !replay.IsCurrent(model))
                    return AppearanceResult(request, ApplyOutcome.Retryable, IssueCode.CompletionUnobservable, "Appearance model changed before completion.");
                return AppearanceResult(request, result.Outcome, result.Code, result.Detail);
            });
        }
        catch (OperationCanceledException) { return AppearanceResult(request, ApplyOutcome.Cancelled); }
        catch (TimeoutException) { return AppearanceResult(request, ApplyOutcome.Retryable, IssueCode.CompletionUnobservable, "Appearance replay timed out."); }
        catch (Exception exception) { return AppearanceFailure(request, exception); }
        finally
        {
            if (lease is not null) await framework.RunOnFrameworkThread(() => EndAppearanceChange(lease));
        }
    }
    private readonly Dictionary<AppearanceLease, IDisposable> appearanceBodyResources = [];
    internal Func<NativeActor, IDisposable?>? PinSyncedBodyResources { private get; set; }

    private void EndAppearanceChange(AppearanceLease lease)
    {
        ReleaseAppearanceBodyResources(lease);
        appearanceLeases.EndChange(lease);
    }

    private void ReleaseAppearanceBodyResources(AppearanceLease lease)
    {
        if (!appearanceBodyResources.Remove(lease, out var pinned)) return;
        try { pinned.Dispose(); }
        catch (Exception exception) { log.Error(exception, "Could not release Weave body resources."); }
    }

    private unsafe AppearanceLease BeginAppearanceChange(NativeActor actor, ulong generation, string owner, AppearanceState state, Func<ulong> currentGeneration, CancellationToken token, Guid registration)
    {
        CheckAppearanceTarget(actor, generation, currentGeneration, token); CheckRebuildActor(actor);
        if (state.Role >= 256 && (!clientState.IsGPosing || actor.Index is < 201 or >= 243)) throw new NotSupportedException("Session actor is unavailable.");
        var proposal = appearanceLeases.Propose(owner, Lifetime(actor), generation, state, registration);
        var sources = items.Freeze(proposal.Effective.State);
        proposal.Effective.Plan(LeaseBaseline(actor, sources), sources, sources);
        var lease = appearanceLeases.BeginChange(proposal); appearanceGenerations[lease] = currentGeneration;
        localAppearanceChanges.Remove(actor.Generation);
        replay.Select(lease.Actor)?.Value.Receipt?.Cancel(); return lease;
    }
    private unsafe AppearanceReplayReceipt SubmitAppearanceChange(NativeActor actor, ulong generation, AppearanceLease lease, AppearanceState state, Func<ulong> currentGeneration, CancellationToken token)
    {
        CheckAppearanceTarget(actor, generation, currentGeneration, token); CheckRebuildActor(actor);
        var proposal = appearanceLeases.Propose(lease.Owner, lease.Actor, generation, state, lease.Registration);
        var sources = items.Freeze(proposal.Effective.State); var baseline = LeaseBaseline(actor, sources);
        var desired = proposal.Effective.Plan(baseline, sources, sources);
        var character = Character(actor); var original = character->DrawObject == null ? baseline : CaptureFrame(actor, character, Model(character));
        var rebuildBody = desired.Representation == 0 && (character->DrawObject == null || original.Representation != 0
            || !HumanCustomizationLayout.SameBody(original.Customize.AsSpan(), desired.Customize.AsSpan()));
        if (rebuildBody && PinSyncedBodyResources?.Invoke(actor) is { } pinned)
            appearanceBodyResources.Add(lease, pinned);
        var effective = appearanceLeases.Activate(lease, state); var receipt = replayCompletions.Begin(lease.Actor);
        try
        {
            var rebuild = character->DrawObject == null || actor.Index is >= 440 and < 448 || AppearanceRebuildPlan.RequiresModelRebuild(original, desired);
            if (!rebuild && (previews.ContainsKey(actor.Index) || materialPreviews.ContainsKey(actor.Index)))
            {
                var previous = replay.Select(lease.Actor)?.Value.Intent.State;
                rebuild = previous is null || !previous.Encode(false).AsSpan().SequenceEqual(effective.State.Encode(false));
            }
            var selection = Retain(actor, new(effective, sources) { Lease = lease, LeaseVersion = lease.Version, Receipt = receipt,
                RestoreVisibility = true, InspectRebuiltBody = rebuildBody });
            if (rebuild) SubmitRebuild(actor, original, desired, false, token);
            QueueRetainedRebuild(actor, selection, desired);
            return receipt;
        }
        catch (Exception exception) { receipt.Fail(exception); throw; }
    }
    private unsafe AppearanceRebuildFrame LeaseBaseline(NativeActor actor, GameItemModels.Frozen sources)
    {
        var character = Character(actor); var baseline = BaseFrame(character, sources);
        if (previews.TryGetValue(actor.Index, out var preview) && SameActor(preview.Actor, actor))
            baseline = baseline with { Visibility = (byte)((baseline.Visibility & ~1) | (preview.State.RevertVisibility(baseline.Visibility) & 1)) };
        return baseline;
    }
    public async Task<ApplyResult> ReleaseTemporaryAppearance(string owner)
    {
        Task<ApplyResult>? release = null;
        await framework.RunOnFrameworkThread(() =>
        {
            if (!appearanceReleases.TryGetValue(owner, out release) || release.IsCompletedSuccessfully && release.Result.Outcome != ApplyOutcome.Released)
                appearanceReleases[owner] = release = ReleaseAppearanceCore(owner);
        });
        return await release!;
    }
    private async Task<ApplyResult> ReleaseAppearanceCore(string owner)
    {
        try
        {
            var lifetime = await framework.RunOnFrameworkThread(() => appearanceLeases.Find(owner)?.Actor);
            using var change = lifetime is null ? null : await SyncActorOperations.Enter(lifetime, CancellationToken.None);
            var lease = await framework.RunOnFrameworkThread(() =>
            {
                CheckAppearanceFramework();
                var found = appearanceLeases.BeginRelease(owner);
                if (found is null || found.Retired) return null;
                if (appearanceLeases.Temporary(found.Actor) != found)
                {
                    RetireAppearanceLease(found);
                    return null;
                }
                replay.Select(found.Actor)?.Value.Receipt?.Cancel();
                return found;
            });
            if (lease is null) return AppearanceResult(0, ApplyOutcome.Released);
            var idle = await framework.RunOnFrameworkThread<Task>(() => appearanceLeases.Gate(lease.Actor).Idle);
            await idle;
            var previous = await framework.RunOnFrameworkThread(() =>
                NativeCurrent(lease.Actor) ? appearanceLeases.Previous(lease, other =>
                    appearanceGenerations.TryGetValue(other, out var current) && current() == other.CoordinatorGeneration) : null);
            if (previous != null)
            {
                var current = await framework.RunOnFrameworkThread(() => appearanceGenerations[previous]);
                var result = await ApplyAppearanceState(ActorHandle(previous.Actor), previous.CoordinatorGeneration,
                    previous.Owner, previous.Desired!, current, CancellationToken.None, previous.Registration, 0);
                if (result.Outcome != ApplyOutcome.Applied) return result;
                await framework.RunOnFrameworkThread(() => RetireAppearanceLease(lease));
                return AppearanceResult(0, ApplyOutcome.Released);
            }
            while (true)
            {
                var restore = await framework.RunOnFrameworkThread(() => RestoreAppearanceLease(lease));
                if (restore.Receipt is not null)
                {
                    var result = await restore.Receipt.Completion;
                    if (result.Outcome != ApplyOutcome.Applied && await framework.RunOnFrameworkThread(() => NativeCurrent(lease.Actor)))
                        return AppearanceResult(0, result.Outcome, result.Code, result.Detail);
                }
                if (!await framework.RunOnFrameworkThread(() => PrepareAppearanceReleaseFinish(lease, restore.SourceRevision))) continue;
                var copies = await framework.RunOnFrameworkThread<Task>(() => WaitCopiedRestoration(lease.Actor));
                await copies;
                var finished = await framework.RunOnFrameworkThread(() => FinishAppearanceRelease(lease, restore.Version, restore.Receipt, restore.SourceRevision));
                if (finished) return AppearanceResult(0, ApplyOutcome.Released);
            }
        }
        catch (TimeoutException) { return AppearanceResult(0, ApplyOutcome.Retryable, IssueCode.CompletionUnobservable, "Appearance restoration timed out."); }
        catch (Exception exception) { return AppearanceFailure(0, exception); }
    }
    private void RetireAppearanceLease(AppearanceLease lease)
    {
        appearanceLeases.Retire(lease);
        appearanceGenerations.Remove(lease);
    }
    private unsafe (AppearanceReplayReceipt? Receipt, long Version, long SourceRevision) RestoreAppearanceLease(AppearanceLease lease)
    {
        CheckAppearanceFramework(); var version = appearanceLeases.LocalVersion(lease.Actor);
        if (!NativeCurrent(lease.Actor))
        {
            if (materialPreviews.TryGetValue(lease.Actor.Identity.Index, out var material) && material.Actor.Generation == lease.Actor.Generation) ForgetMaterials(ActorHandle(lease.Actor));
            return (null, version, 0);
        }
        var actor = ActorHandle(lease.Actor); CheckRebuildActor(actor);
        var local = appearanceLeases.Local(lease.Actor); var parent = replay.Inherited(lease.Actor);
        if (parent?.Value.Lease is { } sourceLease && !sourceLease.CanWrite(parent.Value.LeaseVersion)) throw new AppearanceBusyException("Copy source is updating.");
        var effective = parent is not null && (parent.Value.Lease is not null || !local.HasSelections) ? parent.Value.Intent : local;
        var sources = items.Freeze(effective.State);
        var baseline = LeaseBaseline(actor, sources); var desired = effective.Plan(baseline, sources, sources);
        var receipt = replayCompletions.Begin(lease.Actor, restoring: true);
        try
        {
            var selection = Retain(actor, new(effective, sources) { Receipt = receipt, RestoreVisibility = true, OwnRestoration = replay.Parent(lease.Actor) is not null });
            SubmitRebuild(actor, baseline, desired, false, CancellationToken.None); QueueRetainedRebuild(actor, selection, desired); return (receipt, version, parent?.Revision ?? 0);
        }
        catch (Exception exception) { receipt.Fail(exception); throw; }
    }
    private bool PrepareAppearanceReleaseFinish(AppearanceLease lease, long sourceRevision)
    {
        if ((replay.Inherited(lease.Actor)?.Revision ?? 0) != sourceRevision) return false;
        if (replay.Select(lease.Actor) is not { Value.OwnRestoration: true }) return true;
        var local = appearanceLeases.Local(lease.Actor); var parent = replay.Inherited(lease.Actor);
        if (parent?.Value.Lease is not null || !local.HasSelections)
        {
            replay.Remove(lease.Actor); replay.InvalidateInherited(lease.Actor);
            if (replay.Select(lease.Actor) is { } inherited) inheritedApplied[lease.Actor.Generation] = inherited;
            else inheritedApplied.Remove(lease.Actor.Generation);
        }
        else Retain(ActorHandle(lease.Actor), new(local, items.Freeze(local.State)) { RestoreVisibility = true });
        return true;
    }
    private unsafe bool FinishAppearanceRelease(AppearanceLease lease, long restoredVersion, AppearanceReplayReceipt? receipt, long sourceRevision)
    {
        if (lease.Actor.IsAlive && appearanceLeases.LocalVersion(lease.Actor) != restoredVersion) return false;
        if ((replay.Inherited(lease.Actor)?.Revision ?? 0) != sourceRevision) return false;
        if (!CopiesRestored(lease.Actor)) return false;
        if (NativeCurrent(lease.Actor) && (receipt?.AppliedModel is not { } model || !replay.IsCurrent(model) || (nint)((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)lease.Actor.Identity.Address)->DrawObject != model.Address)) return false;
        RetireAppearanceLease(lease);
        NotifyRestoredCopies(lease.Actor);
        if (lease.Actor.IsAlive && lease.InitialLocalVersion != appearanceLeases.LocalVersion(lease.Actor)) localAppearanceChanges.Add(lease.Actor.Generation);
        if (!appearanceLeases.Local(lease.Actor).HasSelections)
        {
            if (replay.Select(lease.Actor) is { Source: not null }) return true;
            ForgetEmptyCopies(lease.Actor);
            replay.Remove(lease.Actor);
            if (previews.TryGetValue(lease.Actor.Identity.Index, out var preview) && preview.Actor.Generation == lease.Actor.Generation) previews.Remove(lease.Actor.Identity.Index);
            if (rebuilds.TryGetValue(lease.Actor.Identity.Index, out var rebuild) && rebuild.Actor.Generation == lease.Actor.Generation) rebuilds.Remove(lease.Actor.Identity.Index);
        }
        return true;
    }
    private void UpdateAppearanceLeases()
    {
        foreach (var (lease, currentGeneration) in appearanceGenerations.ToArray())
        {
            if (lease.Releasing || lease.Retired) continue;
            var current = false;
            try { current = lease.Actor.IsAlive && currentGeneration() == lease.CoordinatorGeneration; }
            catch (Exception exception) { log.Debug(exception, "Coordinator generation became unavailable during appearance replay."); }
            if (!current) _ = ReleaseTemporaryAppearance(lease.Owner);
        }
    }
    private unsafe void NotifyLocalAppearanceChanges()
    {
        foreach (var generation in localAppearanceChanges.ToArray())
        {
            var lifetime = objects.OfType<Dalamud.Game.ClientState.Objects.Types.ICharacter>().Select(a => replay.Find(a.Address)).FirstOrDefault(a => a?.Generation == generation);
            if (lifetime is null || !NativeCurrent(lifetime)) { localAppearanceChanges.Remove(generation); continue; }
            if (appearanceLeases.Temporary(lifetime) is not null || InheritedLeasePending(lifetime)) { localAppearanceChanges.Remove(generation); continue; }
            var actor = ActorHandle(lifetime); var character = Character(actor);
            if (PendingScreen(generation) || !NativeAppearanceMemory.Ready(character) || pendingReplay.ContainsKey(actor.Index) || replayEvents.ContainsKey(generation) || pendingRebuildEffects.ContainsKey(actor.Index)) continue;
            var model = Model(character);
            if (IsHuman(model) && ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)model)->SlotNeedsUpdateBitfield != 0) continue;
            localAppearanceChanges.Remove(generation);
            try { LocalChanged?.Invoke(actor); }
            catch (Exception exception) { log.Error(exception, "Could not publish a local appearance change."); }
        }
    }
    private unsafe bool RetainLocalDuringLease(NativeActor actor, AppearanceState state, bool model, ulong resetDyes = 0)
    {
        var lifetime = Lifetime(actor); if (appearanceLeases.Temporary(lifetime) is null && !InheritedTemporary(lifetime)) return false;
        var local = appearanceLeases.Local(lifetime).Merge(state, model, resetDyes); var sources = items.Freeze(local.State);
        local.Plan(LeaseBaseline(actor, sources), sources, sources); appearanceLeases.SetLocal(lifetime, local);
        RecordManualAutomaticEdit(actor, state, model, resetDyes);
        replayStatus[actor.Generation] = "Local retained"; return true;
    }
    private void CheckAppearanceFramework()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!framework.IsInFrameworkUpdateThread) throw new InvalidOperationException("Appearance operation requires the framework thread.");
    }
    private void CheckAppearanceTarget(NativeActor actor, ulong generation, Func<ulong> currentGeneration, CancellationToken token)
    {
        Check(token); CheckAppearanceFramework();
        if (generation == 0 || currentGeneration() != generation || !IsCurrent(actor)) throw new AppearanceActorAbsentException();
    }
    private sealed class AppearanceActorAbsentException : InvalidOperationException;
    private sealed class AppearanceBusyException(string message) : InvalidOperationException(message);
    private static ApplyResult AppearanceResult(ulong request, ApplyOutcome outcome, IssueCode? code = null, string detail = "")
        => new(request, outcome, Enumerable.Range(1, 5).Select(id => new ModuleResult((ushort)id, outcome, [])).ToImmutableArray(), code is { } value ? [new(1, value, detail)] : []);
    private static ApplyResult AppearanceFailure(ulong request, Exception error) => error switch
    {
        AppearanceActorAbsentException => AppearanceResult(request, ApplyOutcome.Retryable, IssueCode.ActorAbsent, "Actor generation is unavailable."),
        AppearanceOwnershipException => AppearanceResult(request, ApplyOutcome.Rejected, IssueCode.OwnershipConflict, error.Message),
        AppearanceBusyException => AppearanceResult(request, ApplyOutcome.Retryable, IssueCode.Busy, error.Message),
        NotSupportedException => AppearanceResult(request, ApplyOutcome.Unsupported, IssueCode.UnsupportedFeature, error.Message),
        InvalidDataException => AppearanceResult(request, ApplyOutcome.Rejected, IssueCode.InvalidData, error.Message),
        ObjectDisposedException => AppearanceResult(request, ApplyOutcome.Retryable, IssueCode.ProviderUnavailable, "Appearance provider is unavailable."),
        _ => AppearanceResult(request, ApplyOutcome.Retryable, IssueCode.NativeRejection, error.Message),
    };
}
