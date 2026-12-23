using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Weave.Appearance;
using Weave.Appearance.Core;
using Weave.Core;

namespace Weave;

internal sealed class UserAutomation : IDisposable
{
    private sealed record Applied(NativeActor Actor, string Key, bool Restore);
    private sealed record AutomaticPlan(DesignApplication Intent, string Key, bool Restore, bool RespectManual);
    private sealed record AppliedSettings(NativeActor Actor, ImmutableArray<DesignModSettings> Manual, ImmutableArray<DesignModSettings> Automatic,
        long BaseRevision, LibraryState? Library);
    private readonly ModsPanel mods;
    private readonly AppearancePanel designs;
    private readonly NativeResourceService resources;
    private readonly NativeAppearanceService appearance;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly AutomationUnlocks unlocks;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Dictionary<long, Applied> applied = [];
    private readonly ConcurrentDictionary<long, AppliedSettings> settings = [];
    private readonly SemaphoreSlim settingWrites = new(1);
    private readonly Dictionary<(long Actor, Guid Rule), (Guid Design, uint Job, int? Gearset, string Filter, long Redraw)> randomChoices = [];
    private readonly Dictionary<long, long> modelRedraws = [];
    private Dictionary<Guid, SavedDesign> compiled = [];
    private Dictionary<Guid, AppearanceState> decoded = [];
    private ImmutableArray<SavedDesign> lastDesigns;
    private LibraryState? lastAssignments, failedAssignments;
    internal bool CollectionsReady => !mods.IsLoadingLibrary && mods.SavedState is { } state
        && (ReferenceEquals(lastAssignments, state) || ReferenceEquals(failedAssignments, state));
    private Task? pending;
    private long nextUpdate;
    private long lastGearsetRevision;
    private string? lastFailure;
    private bool reloadPending = AppearanceReload.Pending;

    internal UserAutomation(ModsPanel mods, AppearancePanel designs, NativeResourceService resources, NativeAppearanceService appearance, IFramework framework, IPluginLog log,
        IDataManager data, string directory)
    {
        this.mods = mods; this.designs = designs; this.resources = resources; this.appearance = appearance; this.framework = framework; this.log = log;
        unlocks = new(data, directory, log);
        designs.ApplyDesignWithResources = ApplyManualDesign;
        appearance.GearsetEquipped += OnGearsetEquipped;
        appearance.ModelRecreated += OnModelRecreated;
        framework.Update += Update;
    }
    private void Update(IFramework update)
    {
        if (pending is { IsCompleted: false }) return;
        var gearsetRevision = appearance.GearsetRevision;
        if (gearsetRevision == lastGearsetRevision && Environment.TickCount64 < nextUpdate) return;
        nextUpdate = Environment.TickCount64 + 500;
        if (pending is not null)
        {
            if (pending.Exception is { } failure) Report(failure.GetBaseException());
            pending = null;
        }
        var state = mods.SavedState; if (state is null) return;
        if (!ReferenceEquals(lastAssignments, state) && !ReferenceEquals(failedAssignments, state))
        {
            var definitions = mods.ModDefinitions;
            mods.RuleStatus = "Updating rules";
            pending = Configure(state, definitions); return;
        }
        lastGearsetRevision = gearsetRevision;
        try
        {
            if (reloadPending)
            {
                var restored = appearance.RestoreAfterReload();
                reloadPending = AppearanceReload.Pending;
                if (restored is { } reload)
                {
                    var (actor, saved) = reload;
                    if (saved.RuleKey is { } key) applied[actor.Generation] = new(actor, key, saved.RestoreOnExit);
                    if (!saved.ManualMods.IsEmpty || !saved.AutomaticMods.IsEmpty)
                        pending = ChangeSettings(actor, current => current with
                        {
                            Manual = saved.ManualMods, Automatic = saved.AutomaticMods,
                        }, cancellation.Token);
                    return;
                }
            }
            var catalog = designs.Designs;
            if (!lastDesigns.Equals(catalog))
            {
                compiled = catalog.ToDictionary(d => d.Id);
                decoded = catalog.ToDictionary(d => d.Id, d => d.Read());
                lastDesigns = catalog;
            }
            if (state.DesignRules.All(r => !r.Enabled) && applied.Count == 0 && settings.IsEmpty) return;
            if (state.DesignRules.Any(rule => rule.Enabled && rule.UnlockedOnly)) unlocks.Scan(appearance.LocalPlayer);
            var gearset = NativeAppearanceService.CurrentGearset();
            var changes = new List<Func<Task>>(); var present = new HashSet<long>();
            var randomActive = new HashSet<(long Actor, Guid Rule)>();
            foreach (var actor in appearance.Actors())
            {
                present.Add(actor.Generation);
                try
                {
                    var context = resources.RuleContext(checked((ushort)actor.Index)); if (context is null) continue;
                    var plan = Plan(state, actor, context.Value, gearset, randomActive);
                    if (plan is null)
                    {
                        if (applied.TryGetValue(actor.Generation, out var previous)) changes.Add(() => Release(previous));
                        continue;
                    }
                    if (applied.TryGetValue(actor.Generation, out var existing) && existing.Key == plan.Key)
                    { applied[actor.Generation] = existing with { Restore = plan.Restore }; continue; }
                    changes.Add(() => Apply(actor, plan.Intent, plan.Key, plan.Restore, plan.RespectManual));
                }
                catch (Exception error) { Report(error); }
            }
            foreach (var key in randomChoices.Keys.Where(key => !randomActive.Contains(key)).ToArray()) randomChoices.Remove(key);
            foreach (var key in modelRedraws.Keys.Where(key => !present.Contains(key)).ToArray()) modelRedraws.Remove(key);
            foreach (var missing in applied.Values.Where(a => !present.Contains(a.Actor.Generation)).ToArray()) changes.Add(() => Release(missing with { Restore = false }));
            foreach (var entry in settings.Values)
            {
                var generation = entry.Actor.Generation;
                if (!present.Contains(generation)) { settings.TryRemove(generation, out _); continue; }
                if (entry.BaseRevision != resources.DesignBaseRevision(entry.Actor) || !ReferenceEquals(entry.Library, state))
                    changes.Add(() => ChangeSettings(entry.Actor, current => current, cancellation.Token, entry));
            }
            if (changes.Count > 0) pending = Run(changes);
        }
        catch (Exception error) { Report(error); }
    }

    private void OnModelRecreated(NativeActor actor)
    {
        if (cancellation.IsCancellationRequested || !randomChoices.Keys.Any(key => key.Actor == actor.Generation)
            || resources.ResourceRedrawInProgress(actor)) return;
        modelRedraws[actor.Generation] = modelRedraws.GetValueOrDefault(actor.Generation) + 1;
        nextUpdate = 0;
    }

    private void OnGearsetEquipped(int gearset, uint job, bool repeat)
    {
        if (cancellation.IsCancellationRequested || appearance.LocalPlayer is not { Index: 0 } actor) return;
        if (repeat)
            foreach (var key in randomChoices.Keys.Where(key => key.Actor == actor.Generation).ToArray())
            {
                var previousChoice = randomChoices[key];
                randomChoices[key] = (previousChoice.Design, previousChoice.Job, null, previousChoice.Filter, previousChoice.Redraw);
            }
        if (pending is { IsCompleted: false } || mods.SavedState is not { } state
            || !ReferenceEquals(state, lastAssignments) || !lastDesigns.Equals(designs.Designs)
            || resources.RuleContext(0) is not { } current || settings.ContainsKey(actor.Generation)) return;
        var context = current with { Job = job == 0 ? current.Job : job };
        if (state.DesignRules.Any(rule => rule.Enabled && rule.UnlockedOnly && rule.Matches(context, gearset))) return;
        var plan = Plan(state, actor, context, gearset, []);
        var previous = applied.GetValueOrDefault(actor.Generation);
        if (plan is null)
        {
            if (previous is not null && appearance.TryReleaseLocalGearset(actor, previous.Restore, cancellation.Token)) applied.Remove(actor.Generation);
            return;
        }
        if (!plan.Intent.Mods.IsEmpty || plan.Intent.Policies.ResetTemporarySettings) return;
        if (plan.Key != previous?.Key && !appearance.TryApplyLocalGearset(actor, plan.Intent, plan.RespectManual, cancellation.Token)) return;
        applied[actor.Generation] = new(actor, plan.Key, plan.Restore);
    }

    private AutomaticPlan? Plan(LibraryState state, NativeActor actor, ActorRuleContext context, int? gearset,
        HashSet<(long Actor, Guid Rule)> randomActive)
    {
        var matches = state.DesignRules.Reverse().Where(rule => rule.Enabled && rule.Matches(context, gearset))
            .OrderBy(rule => rule.Priority)
            .Select(rule => (Rule: rule, Designs: rule.Designs.Where(id => rule.Entries.GetValueOrDefault(id)?.Matches(context, gearset) != false).ToArray()))
            .Where(match => match.Designs.Length > 0).ToArray();
        if (matches.Length == 0) return null;
        var selected = matches.SelectMany(match => match.Designs.Select(id => (match.Rule, Id: id))).Reverse()
            .Select(entry => ResolveEntry(actor, context, context.Self ? gearset : null, entry.Rule, entry.Id, randomActive)).OfType<DesignApplication>();
        var intent = DesignApplication.Combine(selected);
        var rule = matches[^1].Rule;
        var key = string.Join('|', matches.Select(match => match.Rule.Id)) + ":" + Convert.ToHexString(SHA256.HashData(intent.State.Encode(false))) + ":" + intent.ApplyModel
            + ":" + intent.Policies + ":" + intent.GameFields + ":" + rule.RespectManual + ":" + context.Job + ":" + JsonSerializer.Serialize(intent.Mods);
        return new(intent, key, rule.RevertOnExit, rule.RespectManual);
    }

    private DesignApplication? ResolveEntry(NativeActor actor, ActorRuleContext context, int? gearset, DesignRule rule, Guid id,
        HashSet<(long Actor, Guid Rule)> randomActive)
    {
        var entry = rule.Entries.GetValueOrDefault(id) ?? new();
        var fields = (DesignFields)entry.Fields;
        if (id == AutomationDesign.Game) return DesignApplication.Game(fields);
        SavedDesign? design;
        if (id == AutomationDesign.Quick) design = lastDesigns.FirstOrDefault(value => value.Quick);
        else if (id == AutomationDesign.Random)
        {
            var key = (actor.Generation, rule.Id);
            randomActive.Add(key);
            var previous = randomChoices.GetValueOrDefault(key);
            var filter = entry.RandomFilter.Trim();
            var redraw = entry.RerollOnRedraw ? modelRedraws.GetValueOrDefault(actor.Generation) : 0;
            if (previous.Job == context.Job && previous.Gearset == gearset && previous.Filter == filter
                && previous.Redraw == redraw && compiled.TryGetValue(previous.Design, out var existing) && existing.MatchesRandomFilter(filter)) design = existing;
            else
            {
                var choices = lastDesigns.Where(value => value.MatchesRandomFilter(filter)).ToArray();
                if (choices.Length == 0) return null;
                var alternatives = entry.AvoidRepeats ? choices.Where(value => value.Id != previous.Design).ToArray() : choices;
                design = alternatives.Length == 0 ? choices[0] : alternatives[Random.Shared.Next(alternatives.Length)];
                randomChoices[key] = (design.Id, context.Job, gearset, filter, redraw);
            }
        }
        else if (!compiled.TryGetValue(id, out design))
            throw new InvalidDataException("An automatic rule refers to a missing design.");
        return design is null ? null : designs.ResolveDesign(design, context.Job, gearset, decoded, fields,
            rule.UnlockedOnly ? state => unlocks.Filter(state, context, designs) : null);
    }

    private async Task Configure(LibraryState state, IReadOnlyDictionary<Guid, Core.Import.ImportedMod> definitions)
    {
        try
        {
            if (await resources.ConfigureAssignments(state, definitions, mods.Defaults, cancellation.Token, () => ReferenceEquals(mods.SavedState, state)))
            { lastAssignments = state; failedAssignments = null; mods.RuleStatus = string.Empty; lastFailure = null; }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { failedAssignments = state; Report(error); }
    }
    private async Task Run(IEnumerable<Func<Task>> changes)
    {
        var failed = false;
        foreach (var change in changes)
        {
            if (cancellation.IsCancellationRequested) return;
            try { await change(); lastFailure = null; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception error) { failed = true; Report(error); }
        }
        if (!failed) mods.RuleStatus = string.Empty;
    }
    private async Task Apply(NativeActor actor, DesignApplication intent, string key, bool restore, bool respectManual)
    {
        var prior = settings.GetValueOrDefault(actor.Generation);
        var installed = prior;
        if (!intent.Mods.IsEmpty || intent.Policies.ResetTemporarySettings || settings.ContainsKey(actor.Generation))
            installed = await ChangeSettings(actor, current => current with
            {
                Manual = intent.Policies.ResetTemporarySettings ? [] : current.Manual,
                Automatic = intent.Mods,
            }, cancellation.Token);
        try { await appearance.ApplyAutomatic(actor, intent, respectManual, cancellation.Token); }
        catch { await RollbackSettings(actor, prior, installed, cancellation.Token); throw; }
        applied[actor.Generation] = new(actor, key, restore);
    }
    private async Task Release(Applied previous)
    {
        if (settings.ContainsKey(previous.Actor.Generation))
            await ChangeSettings(previous.Actor, current => current with
            {
                Automatic = [], Manual = previous.Restore ? current.Manual : CombineSettings(current.Manual, current.Automatic),
            }, cancellation.Token);
        await appearance.ReleaseAutomatic(previous.Actor, cancellation.Token, previous.Restore);
        applied.Remove(previous.Actor.Generation);
    }
    private async Task ApplyManualDesign(NativeActor actor, DesignApplication intent, CancellationToken token)
    {
        var prior = settings.GetValueOrDefault(actor.Generation);
        var installed = prior;
        if (!intent.Mods.IsEmpty || intent.Policies.ResetTemporarySettings)
            installed = await ChangeSettings(actor, current => current with
            {
                Manual = CombineSettings(intent.Mods, intent.Policies.ResetTemporarySettings ? [] : current.Manual),
                Automatic = intent.Policies.ResetTemporarySettings ? [] : current.Automatic,
            }, token);
        try { await appearance.ApplyDesign(actor, intent, token); }
        catch { await RollbackSettings(actor, prior, installed, token); throw; }
    }

    private async Task RollbackSettings(NativeActor actor, AppliedSettings? prior, AppliedSettings? installed, CancellationToken token)
    {
        if (token.IsCancellationRequested || ReferenceEquals(prior, installed)) return;
        try
        {
            await ChangeSettings(actor, current => current with { Manual = prior?.Manual ?? [], Automatic = prior?.Automatic ?? [] },
                token, installed, checkExpected: true);
        }
        catch (Exception error) { log.Warning(error, "Could not restore design mod settings."); }
    }

    private static ImmutableArray<DesignModSettings> CombineSettings(ImmutableArray<DesignModSettings> stronger, ImmutableArray<DesignModSettings> weaker)
        => stronger.AddRange(weaker).DistinctBy(mod => (mod.Id, mod.Directory.ToUpperInvariant())).ToImmutableArray();

    private async Task<AppliedSettings?> ChangeSettings(NativeActor actor, Func<AppliedSettings, AppliedSettings> change, CancellationToken token,
        AppliedSettings? expected = null, bool checkExpected = false)
    {
        await settingWrites.WaitAsync(token);
        try
        {
            var prior = settings.GetValueOrDefault(actor.Generation);
            if ((expected is not null || checkExpected) && !ReferenceEquals(expected, prior)) return prior;
            var next = change(prior ?? new(actor, [], [], -1, null));
            if (prior is null && next.Manual.IsEmpty && next.Automatic.IsEmpty) return null;
            var library = mods.SavedState ?? throw new InvalidOperationException("Mod library is unavailable.");
            if (expected is null && !checkExpected && prior is not null && ReferenceEquals(prior.Library, library)
                && prior.Manual.SequenceEqual(next.Manual) && prior.Automatic.SequenceEqual(next.Automatic)) return prior;
            var combined = CombineSettings(next.Manual, next.Automatic);
            long revision;
            do
            {
                revision = await resources.ApplyDesignSettings(actor, library, combined, mods.ModDefinitions, mods.Defaults, token);
            }
            while (revision == -2);
            if (revision == -1 || combined.IsEmpty) { settings.TryRemove(actor.Generation, out _); return null; }
            return settings[actor.Generation] = next with { BaseRevision = revision, Library = library };
        }
        finally { settingWrites.Release(); }
    }
    private void Report(Exception error)
    {
        mods.RuleStatus = error.Message;
        if (lastFailure != error.Message) log.Warning(error, "Could not update Weave user rules.");
        lastFailure = error.Message;
    }
    public void Dispose()
    {
        framework.Update -= Update; appearance.GearsetEquipped -= OnGearsetEquipped; appearance.ModelRecreated -= OnModelRecreated;
        try
        {
            var generation = appearance.LocalSessionGeneration ?? 0;
            var rule = applied.GetValueOrDefault(generation);
            var mods = settings.GetValueOrDefault(generation);
            appearance.SaveForReload(rule?.Key, rule?.Restore ?? false, mods?.Manual ?? [], mods?.Automatic ?? []);
        }
        catch (Exception error) { log.Warning(error, "Could not save your appearance for reload."); }
        cancellation.Cancel(); cancellation.Dispose();
    }
}
