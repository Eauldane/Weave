using System.Collections.Concurrent;
using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Weave.Core;
using ObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace Weave;

internal sealed class NativeAnimationHistory : IAsyncDisposable
{
    private readonly AnimationHistory history;
    private readonly NativeActorRouting actors;
    private readonly ResourceRequestRouter router;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ConcurrentDictionary<ActorResourceActor, byte> pending = [];
    private int reported;

    internal NativeAnimationHistory(string directory, NativeActorRouting actors, ResourceRequestRouter router, IFramework framework, IPluginLog log)
    {
        this.actors = actors;
        this.router = router;
        this.framework = framework;
        this.log = log;
        history = new(directory, error => log.Warning(error, "Could not save Weave animation history."));
        router.AnimationRequested = Request;
        actors.ModelCreated = Created;
        framework.Update += Update;
    }

    private void Request(AnimationRequest request)
    {
        try
        {
            if (history.Request(request) && request.Selection.Actor is { } actor)
                pending.TryAdd(actor, 0);
        }
        catch (Exception error) { Report(error); }
    }

    private void Created(ActorResourceSelection selection)
    {
        try
        {
            if (selection.Actor is not { } actor || selection.Snapshot is null && !pending.ContainsKey(actor)) return;
            history.Record(AnimationEvent.From("Created", selection));
            pending.TryAdd(actor, 0);
        }
        catch (Exception error) { Report(error); }
    }

    internal unsafe void Transition(string name, ActorResourceActor actor)
    {
        try
        {
            if (!actors.IsCurrent(actor)) return;
            var model = (nint)((GameObject*)actor.Identity.Address)->DrawObject;
            var selection = actors.Registry.WithModel(actors.Registry.Select(actor, router.Active), model);
            history.Record(AnimationEvent.From(name, selection));
            if (!framework.IsFrameworkUnloading && !ReadSkeleton(actor)) pending.TryAdd(actor, 0);
        }
        catch (Exception error) { Report(error); }
    }

    private void Update(IFramework update)
    {
        if (update.IsFrameworkUnloading || pending.IsEmpty) return;
        var budget = 8;
        foreach (var (actor, _) in pending)
        {
            if (!pending.TryRemove(actor, out var retries)) continue;
            try
            {
                if (actors.IsCurrent(actor) && !ReadSkeleton(actor) && retries < 60)
                    pending.TryAdd(actor, (byte)(retries + 1));
            }
            catch (Exception error) { Report(error); }
            if (--budget == 0) break;
        }
    }

    private unsafe bool ReadSkeleton(ActorResourceActor actor)
    {
        var native = (GameObject*)actor.Identity.Address;
        if (!NativeRedrawMemory.Supported(native) || !NativeRedrawMemory.Ready(native)) return false;
        if (native->DrawObject->GetObjectType() != ObjectType.CharacterBase) return true;
        var root = (CharacterBase*)native->DrawObject;
        if (root->GetModelType() != CharacterBase.ModelType.Human) return true;
        var skeleton = root->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletonCount == 0 || skeleton->PartialSkeletons == null) return false;
        var handle = skeleton->PartialSkeletons[0].SkeletonResourceHandle;
        if (handle == null || ((ResourceHandle*)handle)->LoadState != 7 || handle->HavokSkeleton == null) return false;
        var header = handle->SkeletonData.SklbMagic == 0x736B6C62;
        var selection = actors.Registry.WithModel(actors.Registry.Select(actor, router.Active), (nint)root);
        var mappers = header ? MapperCounts(handle) : ImmutableArray<AnimationMapper>.Empty;
        var bones = handle->HavokSkeleton->Bones.Length;
        selection.ObserveSkeleton(header ? new(handle->SkeletonData.CharacterId, bones, mappers) : null);
        var file = NativeResourceName.Read((ResourceHandle*)handle);
        var info = AnimationEvent.From("Attached", selection) with
        {
            Resource = NativeResourceHash.Request(file),
            ModelId = header ? handle->SkeletonData.CharacterId : null,
            Bones = bones,
            Mappers = header ? string.Join(',', mappers.Select(m => $"{m.ModelId}/{m.Dictionary}={m.Bones}")) : null,
        };
        history.Record(info);
        return true;
    }

    private static unsafe ImmutableArray<AnimationMapper> MapperCounts(SkeletonResourceHandle* handle)
    {
        var counts = ImmutableArray.CreateBuilder<AnimationMapper>(4);
        foreach (var id in handle->SkeletonData.SkeletonMappers)
        {
            if (id == uint.MaxValue) continue;
            if (handle->SkeletonMapperDict1.LongCount is > 0 and <= 4 && handle->SkeletonMapperDict1.TryGetValue(id, out var first, false)
                && first.Value != null && first.Value->Mapping.SkeletonA.ptr != null)
                counts.Add(new(id, 1, first.Value->Mapping.SkeletonA.ptr->Bones.Length));
            if (handle->SkeletonMapperDict2.LongCount is > 0 and <= 4 && handle->SkeletonMapperDict2.TryGetValue(id, out var second, false)
                && second.Value != null && second.Value->Mapping.SkeletonA.ptr != null)
                counts.Add(new(id, 2, second.Value->Mapping.SkeletonA.ptr->Bones.Length));
        }
        return counts.ToImmutable();
    }

    private void Report(Exception error)
    {
        if (Interlocked.Exchange(ref reported, 1) == 0) log.Warning(error, "Could not capture Weave animation history.");
    }

    public ValueTask DisposeAsync()
    {
        framework.Update -= Update;
        actors.ModelCreated = null;
        router.AnimationRequested = null;
        return history.DisposeAsync();
    }
}
