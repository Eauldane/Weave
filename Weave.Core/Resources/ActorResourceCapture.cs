using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using CommonSync.Contracts;

namespace Weave.Core;

public readonly record struct LoadedResourceRoute(nint Handle, NativeFileRoute Route);

public sealed class ActorResourceCapture(Action<ActorResourceActor> changed)
{
    private sealed class Observations
    {
        public readonly HashSet<string> ObservedPaths = new(StringComparer.Ordinal);
        public readonly HashSet<(LocalRedirectKind Kind, string Target)> ObservedTargets = [];
        public readonly HashSet<Dependencies> Containers = [];
    }

    private sealed class ActorFiles
    {
        public long CapturedRevision = -1;
        public ulong Version;
        public ImmutableArray<LocalRedirect> Files = [];
    }

    private sealed class Dependencies(long revision)
    {
        public readonly long Revision = revision;
        public readonly HashSet<string> Paths = new(StringComparer.Ordinal);
        public readonly ConditionalWeakTable<ActorResourceActor, object> Owners = new();
    }

    private readonly object gate = new();
    private readonly ConditionalWeakTable<ActorResourceActor, ActorFiles> actors = new();
    private readonly ConditionalWeakTable<NativeFileSnapshot, ConditionalWeakTable<ActorResourceActor, Observations>> observations = new();
    private readonly Dictionary<nint, Dependencies> dependencies = [];

    public void Observe(ActorResourceActor? actor, NativeFileSnapshot snapshot, string requested,
        NativeFileRoute route, nint handle, nint container, bool transient, bool document)
    {
        if (handle == 0 || route.Revision != snapshot.Revision) return;
        var path = ResourceRequestRouter.Normalize(requested);
        var mappedPath = snapshot.Files.ContainsKey(path);
        lock (gate)
        {
            if (container != 0 && mappedPath)
            {
                var children = Container(container, snapshot.Revision);
                if (children.Paths.Add(path))
                    foreach (var owner in children.Owners)
                        if (owner.Key.IsAlive) changed(owner.Key);
            }

            if (actor is not { IsAlive: true } || !transient) return;
            var state = observations.GetOrCreateValue(snapshot).GetOrCreateValue(actor);
            var added = false;
            if (document)
            {
                var children = Container(handle, snapshot.Revision);
                added = state.Containers.Add(children) && children.Paths.Count != 0;
                children.Owners.GetOrCreateValue(actor);
            }
            if (mappedPath) added |= state.ObservedPaths.Add(path);
            else if (requested.StartsWith('|') && snapshot.Files.Values.Any(binding => binding.Kind == route.Kind && binding.Target == route.Target))
                added |= state.ObservedTargets.Add((route.Kind, route.Target));
            if (added) changed(actor);
        }
    }

    public void ForgetHandle(nint handle)
    {
        lock (gate) dependencies.Remove(handle);
    }

    public LocalResourceCapture CaptureForSync(ActorResourceActor actor, NativeFileSnapshot? snapshot,
        IReadOnlyCollection<LoadedResourceRoute> loaded, Func<string, bool> isRenderOnly)
    {
        var (version, files) = Capture(actor, snapshot, loaded);
        foreach (var file in files)
        {
            if (file.Kind != LocalRedirectKind.SourceFile) continue;
            if (isRenderOnly(file.Target) || !File.Exists(file.Target))
                return new(CaptureOutcome.Unavailable, 0, [], null, [new(6, IssueCode.LocalResourceUnavailable, "An original source file is unavailable.")]);
        }
        var metadata = CanonicalCodec.EncodeBody(snapshot?.LogicalMetadata ?? new MetadataBody([])).ToImmutableArray();
        return new(CaptureOutcome.Complete, version, files, metadata, []);
    }

    public (ulong Version, ImmutableArray<LocalRedirect> Files) Capture(ActorResourceActor actor,
        NativeFileSnapshot? snapshot, IReadOnlyCollection<LoadedResourceRoute> loaded)
    {
        lock (gate)
        {
            var revision = snapshot?.Revision ?? 0;
            var state = actors.GetOrCreateValue(actor);
            Observations? observed = null;
            if (snapshot is not null && observations.TryGetValue(snapshot, out var snapshotObservations))
                snapshotObservations.TryGetValue(actor, out observed);
            var files = snapshot is null ? [] : Select(snapshot, loaded, observed);
            if (state.CapturedRevision != revision || !state.Files.SequenceEqual(files))
            {
                state.CapturedRevision = revision;
                state.Files = files;
                state.Version++;
            }
            return (state.Version, state.Files);
        }
    }

    private Dependencies Container(nint handle, long revision)
    {
        if (!dependencies.TryGetValue(handle, out var children) || children.Revision != revision)
            dependencies[handle] = children = new(revision);
        return children;
    }

    private ImmutableArray<LocalRedirect> Select(NativeFileSnapshot snapshot,
        IReadOnlyCollection<LoadedResourceRoute> loaded, Observations? state)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<(LocalRedirectKind Kind, string Target)>();
        if (state is not null)
        {
            paths.UnionWith(state.ObservedPaths);
            targets.UnionWith(state.ObservedTargets);
            foreach (var container in state.Containers) paths.UnionWith(container.Paths);
        }
        foreach (var resource in loaded)
        {
            if (resource.Route.Revision != snapshot.Revision) continue;
            targets.Add((resource.Route.Kind, resource.Route.Target));
            AddDependencies(paths, resource.Handle, snapshot.Revision);
        }
        return snapshot.LogicalFiles.Where(file =>
        {
            var path = ResourceRequestRouter.Normalize(file.GamePath);
            return paths.Contains(path) || snapshot.Files.TryGetValue(path, out var route) && targets.Contains((route.Kind, route.Target));
        }).ToImmutableArray();
    }

    private void AddDependencies(HashSet<string> paths, nint handle, long revision)
    {
        if (dependencies.TryGetValue(handle, out var children) && children.Revision == revision)
            paths.UnionWith(children.Paths);
    }
}
