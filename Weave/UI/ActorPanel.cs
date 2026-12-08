using Dalamud.Bindings.ImGui;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private NativeResourceActor? selectedActor;
    private ActorResourceIdentity? actorIdentity;
    private Weave.Appearance.NativeActor? ruleActor;
    public void SelectActor(Weave.Appearance.NativeActor? actor)
    { actorIdentity = actor is null ? null : new(actor.Index, actor.ObjectId, actor.Address, actor.EntityId); ruleActor = actor; }
    private void DrawActors(ModCollection collection)
    {
        try { selectedActor = actorIdentity is null ? null : resources.Actors().FirstOrDefault(a => a.Actor.Identity == actorIdentity); }
        catch (Exception error) { selectedActor = null; status = error.Message; }
        ImGui.BeginDisabled(selectedActor is null);
        if (ImGui.Button("Apply temporarily") && selectedActor is { } target)
        {
            var resolved = Resolve(collection);
            if (resolved is not null) operation = ApplyActor(target, collection, resolved, cancellation.Token);
        }
        ImGui.SameLine();
        if (ImGui.Button(library.Assignments.Any(r => r.Enabled) ? "Use rules" : "Use default") && selectedActor is { } clear) operation = ClearActor(clear, cancellation.Token);
        ImGui.SameLine(); if (ImGui.Button("Redraw") && selectedActor is { } redraw) operation = RedrawActor(redraw, cancellation.Token);
        ImGui.EndDisabled();
        if (selectedActor is { } current) ImGui.TextUnformatted($"Effective collection: {resources.ActorCollection(current) ?? "None"}");
        if (selectedActor is { } owned && resources.HasTemporaryResources(owned)) ImGui.TextDisabled("Temporary assignment");
        if (selectedActor is { } pending && resources.RedrawPhase(pending) is { } phase && phase != ActorRedrawPhase.Finished) ImGui.TextUnformatted("Redrawing");
        else if (selectedActor is { } completed && resources.RedrawResult(completed) is { Outcome: not ActorRedrawOutcome.Ready } result)
            ImGui.TextWrapped(result.Error ?? result.Outcome switch
            {
                ActorRedrawOutcome.ActorAbsent => "Character unavailable", ActorRedrawOutcome.TimedOut => "Redraw timed out",
                ActorRedrawOutcome.Unobservable => "Redraw not confirmed", ActorRedrawOutcome.Rejected => "Redraw unavailable",
                _ => result.Outcome.ToString(),
            });
    }
    private async Task<Action> ApplyActor(NativeResourceActor actor, ModCollection collection, EffectiveCollection resolved, CancellationToken token)
    {
        status = "Applying collection"; await resources.ApplyActor(actor, collection.Id, collection.Name, resolved, token); return await RedrawActor(actor, token);
    }
    private async Task<Action> ClearActor(NativeResourceActor actor, CancellationToken token)
    {
        status = "Clearing assignment"; await resources.ClearActor(actor, token); return await RedrawActor(actor, token);
    }
    private async Task<Action> RedrawActor(NativeResourceActor actor, CancellationToken token)
    {
        status = "Redrawing"; var result = await resources.RequestRedraw(actor, token);
        return () => status = result.Outcome == ActorRedrawOutcome.Ready ? "Redrawn" : result.Error ?? result.Outcome.ToString();
    }
}
