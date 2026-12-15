using System.Collections.Immutable;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    public Func<ImmutableArray<AppearanceCopyPair>>? CopyRelations { private get; set; }
    private readonly Dictionary<long, AppearanceReplaySelection<ReplayPlan>> inheritedApplied = [];
    private readonly Dictionary<long, (long Parent, long Local)> inheritedVersions = [];
    private readonly Dictionary<long, string> inheritedFailures = [];
    private readonly List<(AppearanceActor Source, long Started, TaskCompletionSource Completion)> inheritedRestorations = [];

    public void AssociateCopy(AppearanceActorIdentity copy, AppearanceActorIdentity source)
    {
        if (!replayInstalled || replayStopping) return;
        var parent = replay.Observe(source); var child = replay.Observe(copy);
        if (NativeCurrent(parent) && NativeCurrent(child)) replay.SetParent(child, parent);
    }
    private bool SelectionCurrent(AppearanceReplaySelection<ReplayPlan> selection)
        => replay.IsCurrent(selection) && (selection.Source is null || NativeCurrent(selection.Source));
    private bool InheritedTemporary(AppearanceActor actor)
        => replay.Select(actor) is { Source: not null, Value.Lease: { Retired: false } };
    private bool InheritedLeasePending(AppearanceActor actor)
    {
        for (var parent = replay.Parent(actor); parent is not null; parent = replay.Parent(parent))
            if (appearanceLeases.Temporary(parent) is { Retired: false }) return true;
        return false;
    }
    private void RefreshAppearanceCopies()
    {
        if (CopyRelations is { } relations)
            foreach (var pair in relations()) AssociateCopy(pair.Copy, pair.Source);
        foreach (var parent in replay.Parents())
        {
            if (!NativeCurrent(parent.Copy)) { inheritedApplied.Remove(parent.Copy.Generation); inheritedVersions.Remove(parent.Copy.Generation); continue; }
            try { RefreshAppearanceCopy(parent.Copy); inheritedFailures.Remove(parent.Copy.Generation); }
            catch (AppearanceBusyException) { }
            catch (Exception exception)
            {
                if (inheritedFailures.GetValueOrDefault(parent.Copy.Generation) != exception.Message) log.Error(exception, "Could not update a copied appearance.");
                inheritedFailures[parent.Copy.Generation] = exception.Message;
            }
        }
        var current = replay.Parents().Select(parent => parent.Copy.Generation).ToHashSet();
        foreach (var key in inheritedApplied.Keys.Concat(inheritedVersions.Keys).Concat(inheritedFailures.Keys).Distinct().Where(key => !current.Contains(key)).ToArray())
        { inheritedApplied.Remove(key); inheritedVersions.Remove(key); inheritedFailures.Remove(key); }
    }
    private void RefreshAppearanceCopy(AppearanceActor copy)
    {
        var selection = replay.Select(copy);
        if (selection is { Source: null, Value.OwnRestoration: true }) return;
        if (selection is { Source: null, Value.Lease: null } && !selection.Value.Intent.HasSelections && replay.Inherited(copy) is not null)
        {
            replay.Remove(copy); replay.InvalidateInherited(copy); selection = replay.Select(copy); inheritedApplied.Remove(copy.Generation);
        }
        if (selection is { Source: null, Value.Lease: null } && inheritedApplied.GetValueOrDefault(copy.Generation)?.Source is not null)
        {
            replay.Remove(copy); replay.InvalidateInherited(copy);
            var latest = appearanceLeases.Local(copy);
            selection = latest.HasSelections ? Retain(ActorHandle(copy), new(latest, items.Freeze(latest.State)) { LocalIntent = latest, RestoreVisibility = true }) : replay.Select(copy);
        }
        if (selection is { Source: null } && inheritedApplied.GetValueOrDefault(copy.Generation)?.Source is null)
        { inheritedApplied.Remove(copy.Generation); return; }
        var local = appearanceLeases.Local(copy); var parent = replay.Inherited(copy);
        var actor = ActorHandle(copy); var character = Character(actor);
        if (parent is null && selection is null && local.HasSelections)
        {
            var own = new ReplayPlan(local, items.Freeze(local.State)) { LocalIntent = local, RestoreVisibility = true };
            selection = Retain(actor, own);
        }
        else if (selection is { Source: not null } && selection.Value.Lease is null && local.HasSelections)
        {
            var version = (parent!.Revision, appearanceLeases.LocalVersion(copy));
            if (inheritedVersions.GetValueOrDefault(copy.Generation) != version)
            {
                var intent = parent.Value.Intent.Merge(local.State, local.OwnModel); var sources = items.Freeze(intent.State);
                selection = replay.SetInherited(copy, selection.Value with { Intent = intent, Sources = sources, Incoming = AppearanceIncomingPlan.Create(intent, sources) });
                inheritedVersions[copy.Generation] = version;
            }
        }
        if (selection is null)
        {
            if (!inheritedApplied.TryGetValue(copy.Generation, out var previous)) return;
            if (!NativeAppearanceMemory.Ready(character)) return;
            CheckRebuildActor(actor);
            var baseline = LeaseBaseline(actor, previous.Value.Sources);
            SubmitRebuild(actor, baseline, baseline, true, CancellationToken.None);
            localAppearanceChanges.Add(copy.Generation);
            inheritedApplied.Remove(copy.Generation); inheritedVersions.Remove(copy.Generation); return;
        }
        if (inheritedApplied.GetValueOrDefault(copy.Generation) == selection) return;
        if (replayEvents.TryGetValue(copy.Generation, out var created) && created.Selection == selection
            || pendingReplay.TryGetValue(copy.Identity.Index, out var work) && work.Created.Selection == selection)
        { inheritedApplied[copy.Generation] = selection; return; }
        if (!NativeAppearanceMemory.Ready(character) || PendingScreen(copy.Generation)) return;
        using var mutation = selection.Value.Gate?.Enter(selection.Value.GateVersion);
        if (mutation is null || !SelectionCurrent(selection) || selection.Value.Lease is { } lease && !lease.CanWrite(selection.Value.LeaseVersion)) return;
        CheckRebuildActor(actor);
        var original = LeaseBaseline(actor, selection.Value.Sources);
        var desired = selection.Value.Intent.Plan(original, selection.Value.Sources, selection.Value.Sources);
        SubmitRebuild(actor, original, desired, false, CancellationToken.None); QueueRetainedRebuild(actor, selection, desired);
        if (selection.Value.Lease is null) localAppearanceChanges.Add(copy.Generation);
        inheritedApplied[copy.Generation] = selection;
    }
    private Task WaitCopiedRestoration(AppearanceActor source)
    {
        if (CopiesRestored(source)) return Task.CompletedTask;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inheritedRestorations.Add((source, replayCompletions.Clock.ActiveMilliseconds, completion)); return completion.Task;
    }
    private bool CopiesRestored(AppearanceActor source)
    {
        foreach (var copy in replay.Descendants(source))
        {
            if (!NativeCurrent(copy)) continue;
            var selection = replay.Select(copy);
            if (selection is { Source: null } && (selection.Value.Lease is not null || selection.Value.OwnRestoration)) continue;
            if (selection is { Source: not null } && inheritedApplied.GetValueOrDefault(copy.Generation) != selection) return false;
            if (inheritedApplied.TryGetValue(copy.Generation, out var applied) && !SelectionCurrent(applied)) return false;
            if (PendingScreen(copy.Generation) || pendingReplay.ContainsKey(copy.Identity.Index) || replayEvents.ContainsKey(copy.Generation) || pendingRebuildEffects.ContainsKey(copy.Identity.Index)) return false;
            if (!NativeAppearanceMemory.Ready((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)copy.Identity.Address)) return false;
        }
        return true;
    }
    private void UpdateCopiedRestorations()
    {
        foreach (var work in inheritedRestorations.ToArray())
        {
            if (CopiesRestored(work.Source)) { inheritedRestorations.Remove(work); work.Completion.TrySetResult(); }
            else if (replayCompletions.Clock.TimedOut(work.Started))
            { inheritedRestorations.Remove(work); work.Completion.TrySetException(new TimeoutException("Copied appearance restoration timed out.")); }
        }
    }
    private void ForgetEmptyCopies(AppearanceActor source)
    {
        foreach (var copy in replay.Descendants(source))
            if (inheritedApplied.TryGetValue(copy.Generation, out var selection) && !selection.Value.Intent.HasSelections)
                inheritedApplied.Remove(copy.Generation);
    }
    private void NotifyRestoredCopies(AppearanceActor source)
    {
        foreach (var copy in replay.Descendants(source)) if (NativeCurrent(copy)) localAppearanceChanges.Add(copy.Generation);
    }
}
