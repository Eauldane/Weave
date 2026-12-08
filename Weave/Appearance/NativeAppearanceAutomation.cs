using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private sealed record AutomaticState(AppearanceActor Actor, AppearanceAutomationState State);
    private readonly Dictionary<long, AutomaticState> automaticStates = [];

    private bool ApplyAutomaticCore(NativeActor actor, DesignApplication patch, bool respectManual, CancellationToken token, bool allowRebuild = true)
    {
        Check(token); var lifetime = Lifetime(actor);
        var local = appearanceLeases.Local(lifetime);
        var previous = automaticStates.GetValueOrDefault(actor.Generation);
        var original = previous?.State ?? AppearanceAutomationState.Begin(local);
        var desired = original.Apply(patch, respectManual); var sources = items.Freeze(desired.State);
        var baseline = LeaseBaseline(actor, sources); var frame = desired.Plan(baseline, sources, sources);
        if (appearanceLeases.Temporary(lifetime) is not null || InheritedTemporary(lifetime)) appearanceLeases.SetLocal(lifetime, desired);
        else
        {
            var rebuild = patch.Policies.ForceRedraw || NeedsRetainedRebuild(lifetime, desired);
            if (rebuild && !allowRebuild) return false;
            var character = Character(actor);
            if (rebuild) { CheckRebuildActor(actor); SubmitRebuild(actor, CaptureFrame(actor, character, Model(character)), frame, false, token); }
            else PrepareRetainedEffects(actor, character);
            var selection = Retain(actor, new(desired, sources) { LocalIntent = desired, RestoreVisibility = rebuild });
            QueueRetainedRebuild(actor, selection, frame); localAppearanceChanges.Add(actor.Generation);
        }
        automaticStates[actor.Generation] = new(lifetime, original);
        return true;
    }

    private bool ReleaseAutomaticCore(NativeActor actor, CancellationToken token, bool restore, bool allowRebuild = true)
    {
        Check(token);
        if (!automaticStates.TryGetValue(actor.Generation, out var automatic)) return true;
        if (!restore || !NativeCurrent(automatic.Actor))
        { automaticStates.Remove(actor.Generation); return true; }
        var desired = automatic.State.Baseline; var sources = items.Freeze(desired.State);
        var baseline = LeaseBaseline(actor, sources); var frame = desired.Plan(baseline, sources, sources);
        if (appearanceLeases.Temporary(automatic.Actor) is not null || InheritedTemporary(automatic.Actor)) appearanceLeases.SetLocal(automatic.Actor, desired);
        else
        {
            var rebuild = NeedsRetainedRebuild(automatic.Actor, desired);
            if (rebuild && !allowRebuild) return false;
            var character = Character(actor);
            if (rebuild) { CheckRebuildActor(actor); SubmitRebuild(actor, CaptureFrame(actor, character, Model(character)), frame, false, token); }
            else PrepareRetainedEffects(actor, character);
            var selection = Retain(actor, new(desired, sources) { LocalIntent = desired, RestoreVisibility = rebuild });
            QueueRetainedRebuild(actor, selection, frame); localAppearanceChanges.Add(actor.Generation);
        }
        automaticStates.Remove(actor.Generation);
        return true;
    }
    private void RecordManualAutomaticEdit(NativeActor actor, AppearanceState patch, bool model, ulong resetDyes = 0)
    {
        if (automaticStates.TryGetValue(actor.Generation, out var current))
            automaticStates[actor.Generation] = current with { State = current.State.Edit(patch, model, resetDyes) };
    }
}
