using System.Collections.Immutable;
using CommonSync.Contracts;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private long? appearanceTarget;
    private long nextAppearanceRead;
    private readonly Dictionary<ModuleId, ModuleBody> liveAppearance = [];
    private void LoadAppearanceForTarget()
    {
        if (actor is not { } target) return;
        var now = Environment.TickCount64;
        if (appearanceTarget == target.Generation && now < nextAppearanceRead) return;
        nextAppearanceRead = now + 500;
        try
        {
            if (appearance.ReadAppearance(target) is not { } captured) return;
            foreach (var id in new[] { ModuleId.Customization, ModuleId.Visibility, ModuleId.Parameters })
                if (captured.Modules.TryGetValue(id, out var module) && (appearanceTarget != target.Generation || !liveAppearance.TryGetValue(id, out var live) || state.Modules.TryGetValue(id, out var existing) && ReferenceEquals(existing.Body, live)))
                {
                    state = state with { Modules = state.Modules.SetItem(id, module) };
                    liveAppearance[id] = module.Body;
                }
            appearanceTarget = target.Generation;
        }
        catch (Exception error) { status = error.Message; }
    }

    private void ApplyAppearanceEdit(AppearanceState before)
    {
        if (actor is not { } target) return;
        var patch = AppearanceReplayIntent.Empty.State;
        var model = false;
        if (appearanceSection == "Character" && state.Get<CustomizationBody>(ModuleId.Customization) is { } current && before.Get<CustomizationBody>(ModuleId.Customization) is { } previous)
        {
            ulong mask = 0;
            for (var i = 0; i < Math.Min(current.Values.Length, previous.Values.Length); i++)
                if (current.Values[i] != previous.Values[i]) mask |= 1UL << i;
            model = current.ModelId != previous.ModelId || current.Representation != previous.Representation;
            if (model || mask != 0) patch = patch.With(current with { ApplyMask = model ? current.ApplyMask : mask });
        }
        else if (appearanceSection == "Visibility" && state.Get<VisibilityBody>(ModuleId.Visibility) is { } visibility && before.Get<VisibilityBody>(ModuleId.Visibility) is { } oldVisibility)
            patch = patch.With(visibility with { Apply = (byte)(visibility.Values ^ oldVisibility.Values) });
        else if (appearanceSection == "Colours" && state.Get<ParametersBody>(ModuleId.Parameters) is { } parameters && before.Get<ParametersBody>(ModuleId.Parameters) is { } oldParameters)
            patch = patch.With(new ParametersBody(parameters.Parameters.Select(p => p with { Apply = !oldParameters.Parameters.Any(old => old.Id == p.Id && old.Values.SequenceEqual(p.Values)) }).ToImmutableArray()));
        else return;
        foreach (var id in new[] { ModuleId.Customization, ModuleId.Visibility, ModuleId.Parameters })
            if (liveAppearance.TryGetValue(id, out var live) && before.Modules.TryGetValue(id, out var previousModule) && ReferenceEquals(previousModule.Body, live) && state.Modules.TryGetValue(id, out var updatedModule))
                liveAppearance[id] = updatedModule.Body;
        operation = ApplyLiveAppearance(target, patch, model, cancellation.Token);
        nextAppearanceRead = Environment.TickCount64 + 500;
    }

    private async Task<Action> ApplyLiveAppearance(NativeActor target, AppearanceState patch, bool model, CancellationToken token)
    {
        status = "Applying appearance";
        await appearance.Rebuild(target, patch, token, model);
        return () => status = string.Empty;
    }
}
