using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Weave.Core;

namespace Weave;

public sealed partial class NativeResourceService
{
    private sealed record LodCheck(LodRedraw Request, Func<ulong> Generation, long Started);
    private sealed record LodValidation(LodCheck Check, StagedLod[] Models, Task<bool> Files);

    private readonly Queue<LodCheck> lodChecks = new();
    private LodValidation? lodValidation;
    private ActorRedrawTicket? lodTicket;
    private long nextLodCheck;

    private void ScheduleLodCheck(ResourceLease lease, Func<ulong> generation)
    {
        if (!Lods.CanRedraw || lease.Binding?.Role != 0 || lease.Target.Actor.Identity.Index == 0) return;
        var request = new LodRedraw(lease);
        if (request.Sources.Length > 0) lodChecks.Enqueue(new(request, generation, Environment.TickCount64));
    }

    private bool Current(LodCheck check)
        => !disposed && Lods.CanRedraw && check.Request.Current(actors.Registry, check.Generation())
            && actors.IsCurrent(check.Request.Actor);

    private unsafe bool NeedsLodRedraw(LodRedraw request, StagedLod[] ready)
    {
        var native = (GameObject*)request.Actor.Identity.Address;
        if (native->DrawObject == null) return false;
        var loaded = new NativeLoadedActorResources(router, request.Snapshot, modelsOnly: true)
            .Read(&native->DrawObject->Object, actors.Registry, request.Actor);
        return request.Needed(loaded, ready, Lods.IsShared);
    }
    
    private void UpdateLodRedraws()
    {
        if (lodChecks.Count == 0 && lodValidation == null) return;
        var now = Environment.TickCount64;
        if (lodValidation == null && (now < nextLodCheck || lodTicket is { Completion.IsCompleted: false })) return;
        try
        {
            if (lodValidation is { } validation)
            {
                if (!validation.Files.IsCompleted) return;
                lodValidation = null;
                var check = validation.Check;
                var request = check.Request;
                if (!validation.Files.GetAwaiter().GetResult() || !Current(check) || client.IsGPosing
                    || !redraw.CanRefreshLods(request.Actor)) return;
                var models = Lods.Cache.ReadyForRedraw(request.Snapshot.Revision, request.Sources);
                if (models == null || !models.SequenceEqual(validation.Models) || !NeedsLodRedraw(request, models)) return;
                lodTicket = redraw.Request(request.Actor, CancellationToken.None, () => Current(check) && !client.IsGPosing,
                    prepare: () => deformerHooks!.PinSkeletonResources(request.Actor, request.Snapshot));
                Lods.Redraws++;
                nextLodCheck = now + 1000;
                return;
            }

            nextLodCheck = now + 100;
            var next = lodChecks.Dequeue();
            if (!Current(next) || now - next.Started > 60000) return;
            var candidate = next.Request;
            if (now - next.Started < 1500 || client.IsGPosing || !redraw.CanRefreshLods(candidate.Actor))
            {
                lodChecks.Enqueue(next);
                return;
            }
            var ready = Lods.Cache.ReadyForRedraw(candidate.Snapshot.Revision, candidate.Sources);
            if (ready == null)
            {
                if (Lods.Cache.Pending > 0) lodChecks.Enqueue(next);
                return;
            }
            if (ready.Length == 0 || !NeedsLodRedraw(candidate, ready)) return;
            lodValidation = new(next, ready, Task.Run(() => candidate.FilesCurrent(ready)));
        }
        catch (Exception error) { log.Warning(error, "Could not check a synced player for a model LOD redraw."); }
    }
}
