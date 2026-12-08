using System.Collections.Immutable;
using CommonSync.Contracts;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class NativeResourceService
{
    internal bool UsesModDirectory(string directory)
    {
        lock (assignmentGate)
            return router.CachedSnapshots.Concat(assignmentSnapshots).Concat(actors.Registry.AssignedSnapshots)
                .Any(snapshot => !router.Lifetimes.IsRetired(snapshot.Revision)
                    && snapshot.Files.Values.Any(file => file.Kind == LocalRedirectKind.SourceFile
                        && ModImporter.ContainsDirectoryPath(directory, file.Target)));
    }

    private sealed record LocalCollectionRefresh(NativeFileSnapshot? Default, ImmutableArray<NativeFileSnapshot> Assigned);
    public async Task RefreshLocalCollections(LibraryState library, IReadOnlyDictionary<Guid, ImportedMod> definitions, IImcDefaults defaults, CancellationToken token)
    {
        var current = await framework.RunOnFrameworkThread(() =>
        {
            CheckFramework(); token.ThrowIfCancellationRequested();
            return new LocalCollectionRefresh(router.Active, actors.Actors().Select(actor => actors.Registry.TryGetAssignment(actor.Actor, out var snapshot) ? snapshot : null)
                .OfType<NativeFileSnapshot>().DistinctBy(snapshot => snapshot.Revision).ToImmutableArray());
        });
        var prepared = new Dictionary<(Guid Collection, bool FilesOnly), NativeFileSnapshot>();
        var available = library.Collections.Select(collection => collection.Id).ToHashSet();
        var removed = current.Assigned.Where(snapshot => !available.Contains(snapshot.Collection)).Select(snapshot => snapshot.Revision).ToHashSet();
        var adopted = new HashSet<long>();
        try
        {
            await Task.Run(() =>
            {
                var requests = current.Assigned.Where(snapshot => !removed.Contains(snapshot.Revision)).Select(snapshot => (snapshot.Collection, FilesOnly: false));
                if (library.DefaultAssignment is { } configured)
                    requests = requests.Append((configured.Collection, configured.FilesOnly));
                foreach (var key in requests.Distinct())
                {
                    token.ThrowIfCancellationRequested();
                    var collection = library.Collections.SingleOrDefault(collection => collection.Id == key.Collection)
                        ?? throw new InvalidDataException("An active collection is unavailable.");
                    var resolved = library.Resolve(collection, definitions, defaults);
                    if (key.FilesOnly) resolved = resolved with { Metadata = new([]) };
                    prepared[key] = PrepareCollection(collection.Id, collection.Name, resolved, token).Snapshot;
                }
            }, token);
            await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
                foreach (var snapshot in prepared.Values) Initialize(snapshot);
                var before = CaptureActorSelections();
                foreach (var snapshot in prepared.Values) { localSnapshots[snapshot.Revision] = snapshot; adopted.Add(snapshot.Revision); }
                var replacements = current.Assigned.Where(previous => !removed.Contains(previous.Revision))
                    .ToDictionary(previous => previous.Revision, previous => prepared[(previous.Collection, false)]);
                actors.Registry.ReplaceAssignments(replacements, router.Active);
                actors.Registry.RemoveAssignments(removed);
                if (router.Active == current.Default)
                {
                    if (library.DefaultAssignment is { } configured) router.Publish(prepared[(configured.Collection, configured.FilesOnly)]);
                    else router.Clear();
                }
                QueueChangedActors(before); ReclaimLocalSnapshots(framework);
            });
        }
        finally
        {
            await framework.RunOnFrameworkThread(() =>
            {
                var references = actors.Registry.AssignedSnapshots.Select(snapshot => snapshot.Revision).ToHashSet();
                if (router.Active is { } active) references.Add(active.Revision);
                foreach (var snapshot in prepared.Values.Where(snapshot => !adopted.Contains(snapshot.Revision) && !references.Contains(snapshot.Revision)))
                { localSnapshots.Remove(snapshot.Revision); _ = RetireSnapshot(snapshot.Revision); }
                ReclaimLocalSnapshots(framework);
            });
        }
    }
    private Dictionary<ActorResourceActor, NativeFileSnapshot?> CaptureActorSelections()
        => actors.Actors().ToDictionary(actor => actor.Actor, actor => actors.Registry.Select(actor.Actor, router.Active).Snapshot);
    private unsafe void QueueChangedActors(Dictionary<ActorResourceActor, NativeFileSnapshot?> before)
    {
        var changed = before.Where(pair => actors.IsCurrent(pair.Key) && pair.Value != actors.Registry.Select(pair.Key, router.Active).Snapshot)
            .Select(pair => pair.Key).ToArray();
        foreach (var actor in changed) NotifyLocalChanged(actor);
        var dependents = changed.SelectMany(actor => actors.Registry.Dependents(actor, includeLocalOnly: true)).ToHashSet();
        foreach (var actor in changed.Where(actor => !dependents.Contains(actor)))
        {
            if (((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Identity.Address)->DrawObject == null || actors.Registry.HasTemporaryAssignment(actor)) continue;
            var revision = actors.Revision(actor);
            _ = redraw.Request(actor, CancellationToken.None, () => actors.IsCurrent(actor) && actors.Revision(actor) == revision, includeLocalOnly: true);
        }
    }
}
