using System.Collections.Immutable;
using Weave.Appearance;
using Weave.Appearance.Core;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class NativeResourceService
{
    private NativeResourceActor? MatchDesignActor(NativeActor actor)
    {
        var target = actors.AtIndex(checked((ushort)actor.Index));
        return target is not null && target.Actor.Identity.Address == actor.Address
            && target.Actor.Identity.EntityId == actor.EntityId && target.Actor.Identity.ObjectId == actor.ObjectId ? target : null;
    }

    internal long DesignBaseRevision(NativeActor actor)
    {
        var target = MatchDesignActor(actor);
        return target is null ? -1 : actors.Registry.LocalBase(target.Actor, router.Active)?.Revision ?? 0;
    }

    internal bool ResourceRedrawInProgress(NativeActor actor)
        => MatchDesignActor(actor) is { } target && redraw.OwnsRedraw(target.Actor);

    internal async Task<long> ApplyDesignSettings(NativeActor actor, LibraryState library, ImmutableArray<DesignModSettings> settings,
        IReadOnlyDictionary<Guid, ImportedMod> definitions, IImcDefaults defaults, CancellationToken token)
    {
        var request = await framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
            var target = MatchDesignActor(actor);
            var basis = target is null ? null : actors.Registry.LocalBase(target.Actor, router.Active);
            return (Target: target, Basis: basis, FilesOnly: basis is not null && ReferenceEquals(basis, router.Active) && library.DefaultAssignment?.FilesOnly == true);
        });
        if (request.Target is null) return -1;
        var collection = library.Collections.FirstOrDefault(entry => entry.Id == request.Basis?.Collection)
            ?? new ModCollection(Guid.Empty, "None", ImmutableDictionary<Guid, ModSettings>.Empty, ModData.Empty);
        NativeFileSnapshot? prepared = null;
        var committed = false;
        try
        {
            if (!settings.IsEmpty)
                prepared = await Task.Run(() =>
                {
                    var resolved = DesignModResolver.Resolve(library, collection, settings, definitions, defaults);
                    foreach (var warning in resolved.Warnings) log.Warning("Design mod settings: {Warning}", warning);
                    if (resolved.Collection is not { } effective) return null;
                    if (request.FilesOnly) effective = effective with { Metadata = new([]) };
                    return PrepareCollection(collection.Id, collection.Name, effective, token).Snapshot;
                }, token);
            return await framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this);
                var target = request.Target.Actor;
                if (!actors.IsCurrent(target)) return -1;
                if (actors.Registry.LocalBase(target, router.Active) != request.Basis) return -2;
                var before = CaptureActorSelections();
                if (prepared is not null)
                {
                    Initialize(prepared);
                    localSnapshots[prepared.Revision] = prepared;
                }
                actors.Registry.SetDesignSettings(target, prepared);
                committed = true;
                ReclaimLocalSnapshots(framework);
                QueueChangedActors(before);
                return request.Basis?.Revision ?? 0;
            });
        }
        finally { if (!committed && prepared is not null) _ = RetireSnapshot(prepared.Revision); }
    }
}
