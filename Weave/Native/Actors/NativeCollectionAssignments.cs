using System.Collections.Concurrent;
using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class NativeResourceService
{
    private sealed record InstalledAssignment(CollectionRule Rule, NativeFileSnapshot Snapshot);
    private InstalledAssignment[] installedAssignments = [];
    private ScreenCollectionPolicy screenPolicy = new();
    private NativeFileSnapshot? vanillaScreen;
    private readonly ConcurrentDictionary<ActorResourceActor, ScreenCharacter> publishedScreenCharacters = [];
    public IGameGui ScreenGui { set => actors.ScreenGui = value; }
    private readonly object assignmentGate = new();
    private ImmutableArray<NativeFileSnapshot> assignmentSnapshots = [];
    private readonly ConcurrentDictionary<ActorResourceActor, byte> assignmentChanges = [];

    public async Task<bool> ConfigureAssignments(LibraryState library, IReadOnlyDictionary<Guid, ImportedMod> mods, IImcDefaults defaults, CancellationToken token, Func<bool>? current = null)
    {
        var prepared = new List<NativeFileSnapshot>(); var committed = false;
        try
        {
            var installed = await Task.Run(() =>
            {
                var snapshots = new Dictionary<Guid, NativeFileSnapshot>(); var result = new List<InstalledAssignment>();
                NativeFileSnapshot GetSnapshot(Guid key)
                {
                    token.ThrowIfCancellationRequested();
                    if (!snapshots.TryGetValue(key, out var snapshot))
                    {
                        var collection = key != Guid.Empty ? library.Collections.Single(c => c.Id == key) : null;
                        var resolved = collection is null ? new EffectiveCollection([], new([]), []) : library.Resolve(collection, mods, defaults);
                        snapshot = PrepareCollection(key, collection?.Name ?? "None", resolved, token).Snapshot;
                        snapshots.Add(key, snapshot); prepared.Add(snapshot);
                    }
                    return snapshot;
                }
                foreach (var rule in library.Assignments.Where(r => r.Enabled).InAssignmentOrder())
                    result.Add(new(rule, GetSnapshot(rule.Collection ?? Guid.Empty)));
                return (Rules: result.ToArray(), Interface: library.InterfaceCollection is { } ui ? GetSnapshot(ui) : null,
                    Vanilla: !library.Screens.Lobby || library.Screens.VanillaInspect ? GetSnapshot(Guid.Empty) : null);
            }, token);
            await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
                if (current?.Invoke() == false) return;
                if (prepared.Count > 0) Initialize(prepared[0]);
                lock (assignmentGate)
                {
                    foreach (var snapshot in prepared) localSnapshots[snapshot.Revision] = snapshot;
                    assignmentSnapshots = prepared.ToImmutableArray(); Volatile.Write(ref installedAssignments, installed.Rules);
                    router.SetInterface(installed.Interface); committed = true;
                    screenPolicy = library.Screens; vanillaScreen = installed.Vanilla;
                    actors.Ownership = library.Ownership;
                    actors.Actors();
                }
                ReclaimLocalSnapshots(framework);
            });
        }
        finally { if (!committed) foreach (var snapshot in prepared) _ = RetireSnapshot(snapshot.Revision); }
        return committed;
    }
    public ActorRuleContext? RuleContext(ushort index)
    {
        CheckFramework(); var actor = actors.AtIndex(index); return actor is null ? null : ReadRuleContext(actor.Actor);
    }
    public unsafe ActorRuleContext? RuleContext(NativeResourceActor actor) => actors.IsCurrent(actor.Actor) ? ReadRuleContext(actor.Actor) : null;
    private unsafe ActorRuleContext ReadRuleContext(ActorResourceActor actor)
        => actors.RuleContext(actor);
    private void ObserveAssignment(ActorResourceActor actor)
    {
        lock (assignmentGate)
        {
            if (disposed) return;
            var rules = Volatile.Read(ref installedAssignments);
            NativeFileSnapshot? snapshot = null;
            if (rules.Length > 0 || vanillaScreen is not null)
            {
                var context = ReadRuleContext(actor);
                var screen = default(ScreenCharacter);
                if (actor.Identity.Index is >= 440 and < 448 or >= 200 and < 208)
                {
                    if (framework.IsInFrameworkUpdateThread)
                    {
                        screen = actors.ScreenCollectionCharacter(actor);
                        if (screen.Context == ScreenCollectionContext.None) publishedScreenCharacters.TryRemove(actor, out _);
                        else publishedScreenCharacters[actor] = screen;
                    }
                    else screen = publishedScreenCharacters.GetValueOrDefault(actor);
                }
                var resolved = screenPolicy.Resolve(context, screen);
                snapshot = resolved.Vanilla ? vanillaScreen : rules.FirstOrDefault(entry => entry.Rule.Target.Matches(resolved.Context))?.Snapshot;
            }
            if (actors.Registry.AssignPolicy(actor, snapshot)) assignmentChanges[actor] = 0;
        }
    }
    private unsafe void FlushAssignmentChanges()
    {
        if (!publishedScreenCharacters.IsEmpty)
            foreach (var actor in publishedScreenCharacters.Keys)
                if (!actor.IsAlive) publishedScreenCharacters.TryRemove(actor, out _);
        foreach (var actor in assignmentChanges.Keys)
        {
            if (!assignmentChanges.TryRemove(actor, out _) || !actors.IsCurrent(actor)) continue;
            NotifyLocalChanged(actor);
            if (actors.Registry.HasTemporaryAssignment(actor) || ((GameObject*)actor.Identity.Address)->DrawObject == null) continue;
            var revision = actors.Revision(actor);
            _ = redraw.Request(actor, CancellationToken.None, () => actors.IsCurrent(actor) && actors.Revision(actor) == revision, includeLocalOnly: true);
        }
    }
}
