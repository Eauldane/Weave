using System.Collections.Concurrent;
using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using Dalamud.Hooking;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private sealed record ReplayPlan(AppearanceReplayIntent Intent, GameItemModels.Frozen Sources)
    {
        public AppearanceReplayIntent? LocalIntent { get; init; }
        public AppearanceLease? Lease { get; init; }
        public long LeaseVersion { get; init; }
        public AppearanceMutationGate? Gate { get; init; }
        public long GateVersion { get; init; }
        public AppearanceReplayReceipt? Receipt { get; init; }
        public bool RestoreVisibility { get; init; }
        public bool InspectRebuiltBody { get; init; }
        public AppearanceIncomingPlan? Incoming { get; init; }
        public AppearanceState? ManualPatch { get; init; }
        public bool ManualModel { get; init; }
        public ulong ManualResetDyes { get; init; }
        public bool OwnRestoration { get; init; }
    }
    private sealed record ReplayEvent(AppearanceReplaySelection<ReplayPlan> Selection, AppearanceModel Model, AppearanceRebuildFrame Base, AppearanceRebuildFrame Desired)
    {
        public ImmutableArray<ushort> BonusIds { get; init; } = [];
    }
    private sealed class ReplayWork(ReplayEvent created, long started)
    {
        public ReplayEvent Created { get; } = created;
        public long Started { get; } = started;
        public bool BonusQueued;
        public bool ClothingRetried;
        public string? WaitReason;

        public bool WaitFor(string reason)
        {
            WaitReason = reason;
            return false;
        }
    }
    private readonly AppearanceReplayStore<ReplayPlan> replay = new((_, source) => source with { Receipt = null, LocalIntent = null, ManualPatch = null, OwnRestoration = false }, plan => plan.OwnRestoration || plan.Lease is { Retired: false });
    private readonly AppearanceLeaseBook appearanceLeases = new();
    private readonly ConcurrentDictionary<long, ReplayEvent> replayEvents = new();
    private readonly ConcurrentDictionary<long, string> replayStatus = new();
    private readonly Dictionary<int, ReplayWork> pendingReplay = [];
    private readonly HashSet<long> suspendedTransformations = [];
    private readonly ThreadLocal<int> ownRebuild = new();
    private GameObjectManager* objectManager;
    private delegate void ActorCall(nint actor);
    private Hook<ActorCall>? replayEnable, replayDestroyActor, replayDestroyModel;
    private bool replayInstalled;
    private volatile bool replayStopping;
    private volatile bool replayGPose;
    public event Action<NativeActor>? ModelRecreated;

    public string ReplayStatus(NativeActor actor) => replayStatus.GetValueOrDefault(actor.Generation, string.Empty);
    private AppearanceActor Lifetime(NativeActor actor)
    {
        var current = replay.Find(actor.Address);
        if (current is null || current.Generation != actor.Generation || !replay.IsCurrent(current)) throw new InvalidOperationException("Actor is no longer available.");
        return current;
    }
    private static bool SameActor(NativeActor left, NativeActor right) => left.Generation == right.Generation && left.Address == right.Address;
    private AppearanceModel TrackModel(NativeActor actor, nint model) => replay.Track(Lifetime(actor), model);
    private bool NativeCurrent(AppearanceActor actor)
    {
        if (!replay.IsCurrent(actor)) return false;
        return objectManager != null && NativeAppearanceMemory.Matches(&objectManager->Objects, actor.Identity);
    }
    private void EnsureReplay()
    {
        if (replayInstalled) return;
        objectManager = (GameObjectManager*)scanner.GetStaticAddressFromSig(NativeAppearanceSignatures.ObjectManager);
        replayGPose = clientState.IsGPosing;
        try
        {
            Hook<ActorCall>? enable = null, destroyActor = null, destroyModel = null;
            enable = interop.HookFromSignature<ActorCall>(NativeAppearanceSignatures.EnableDraw, address => ReplayEnable(address, enable!.OriginalDisposeSafe));
            replayEnable = enable;
            destroyActor = interop.HookFromSignature<ActorCall>(NativeAppearanceSignatures.DestroyActor, address =>
            {
                replay.Forget(address); destroyActor!.OriginalDisposeSafe(address);
            });
            replayDestroyActor = destroyActor;
            destroyModel = interop.HookFromSignature<ActorCall>(NativeAppearanceSignatures.DestroyModel, address =>
            {
                replay.DestroyModel(address); destroyModel!.OriginalDisposeSafe(address);
            });
            replayDestroyModel = destroyModel;
            InstallIncomingHooks(); replayDestroyModel.Enable(); replayDestroyActor.Enable(); replayEnable.Enable();
            framework.Update += UpdateReplay;
            clientState.TerritoryChanged += LocalTerritoryChanged;
            replayInstalled = true;
        }
        catch
        {
            StopIncomingHooks(); replayEnable?.Dispose(); replayDestroyActor?.Dispose(); replayDestroyModel?.Dispose();
            replayEnable = null; replayDestroyActor = null; replayDestroyModel = null; throw;
        }
    }
    private ReplayPlan PrepareReplay(NativeActor actor, AppearanceState state, bool model, ulong resetDyes = 0)
    {
        EnsureReplay(); var lifetime = Lifetime(actor);
        var intent = appearanceLeases.Local(lifetime).Merge(state, model, resetDyes);
        return new(intent, items.Freeze(intent.State)) { LocalIntent = intent, ManualPatch = state, ManualModel = model, ManualResetDyes = resetDyes };
    }
    private AppearanceReplaySelection<ReplayPlan> Retain(NativeActor actor, ReplayPlan plan)
    {
        var lifetime = Lifetime(actor);
        var incoming = AppearanceIncomingPlan.Create(plan.Intent, plan.Sources);
        if (plan.LocalIntent is { } local)
        {
            appearanceLeases.SetLocal(lifetime, local);
            if (plan.ManualPatch is { } patch) RecordManualAutomaticEdit(actor, patch, plan.ManualModel, plan.ManualResetDyes);
        }
        var gate = appearanceLeases.Gate(lifetime);
        plan = plan with { LocalIntent = null, Gate = gate, GateVersion = gate.Open(), Incoming = incoming };
        var unfinished = pendingReplay.GetValueOrDefault(actor.Index)?.Created ?? replayEvents.GetValueOrDefault(actor.Generation);
        pendingRebuildEffects.Remove(actor.Index);
        if (rebuilds.GetValueOrDefault(actor.Index) is { Restoring: true }) rebuilds.Remove(actor.Index);
        var selection = replay.Set(Lifetime(actor), plan); pendingReplay.Remove(actor.Index);
        RememberLocalAppearance(actor);
        replayStatus[actor.Generation] = "Retained";
        if (unfinished is not null && replay.IsCurrent(unfinished.Model))
        {
            var desired = plan.Intent.Plan(unfinished.Base, plan.Sources, plan.Sources);
            PublishReplay(new(selection, unfinished.Model, unfinished.Base, desired));
            replayStatus[actor.Generation] = "Loading";
        }
        return selection;
    }
    private void ReplayEnable(nint address, ActorCall original)
    {
        var lifetime = replay.Find(address);
        var selection = lifetime is null ? null : replay.Select(lifetime);
        var plan = selection?.Value;
        using var mutation = plan?.Gate?.Enter(plan.GateVersion);
        var canReplay = mutation is not null && (plan!.Lease is null || plan.Lease.CanWrite(plan.LeaseVersion)) && SelectionCurrent(selection!);
        var character = (Character*)address;
        var before = (nint)character->DrawObject;
        var observed = lifetime is not null && NativeCurrent(lifetime) && before != 0 ? replay.Track(lifetime, before) : null;
        AppearanceRebuildFrame? baseline = null, desired = null;
        ActorRebuildInputs? temporary = null;
        var target = new NativeRebuildTarget(character);
        if (!replayStopping && canReplay && ownRebuild.Value == 0 && selection is not null && NativeCurrent(selection.Actor) && !GameTransformed(character))
        {
            try
            {
                baseline = BaseFrame(character, selection.Value.Sources);
                desired = selection.Value.Intent.Plan(baseline, selection.Value.Sources, selection.Value.Sources);
                temporary = ScopedActorRebuild.Inputs(target.Read(), desired);
            }
            catch (Exception exception)
            {
                replayStatus[selection.Actor.Generation] = "Replay failed";
                log.Error(exception, "Could not prepare an Weave model replay.");
                plan?.Receipt?.Fail(exception);
            }
        }
        if (temporary is null) original(address);
        else ScopedActorRebuild.DuringEnable(target, temporary, () => original(address));
        if (lifetime is null || !NativeCurrent(lifetime) || character->DrawObject == null) return;
        var model = replay.Track(lifetime, (nint)character->DrawObject);
        if (observed == model) return;
        plan?.Receipt?.InvalidateModel();
        if (desired is not null && baseline is not null && selection is not null && SelectionCurrent(selection))
        {
            PublishReplay(new(selection, model, baseline, desired)); replayStatus[lifetime.Generation] = "Loading";
        }
        if (!replayStopping && ownRebuild.Value == 0 && framework.IsInFrameworkUpdateThread)
            try { ModelRecreated?.Invoke(ActorHandle(lifetime)); }
            catch (Exception exception) { log.Debug(exception, "Could not notify automation of a model redraw."); }
    }
    private AppearanceRebuildFrame BaseFrame(Character* character, GameItemModels.Frozen sources)
        => AppearanceReplayFrame.FromInputs(new NativeRebuildTarget(character).Read(), sources, sources,
            replayGPose && character->ObjectIndex is >= 201 and < 243, (character->Effects.StatusEffects & EffectContainer.StatusEffect.IsGPoseWet) != 0);
    private void QueueRetainedRebuild(NativeActor actor, AppearanceReplaySelection<ReplayPlan> selection, AppearanceRebuildFrame desired, bool screenCreated = false)
    {
        if (!screenCreated && screenRebuilds.TryGetValue(actor.Generation, out var pending) && !pending.Completion.IsCompleted) return;
        var character = Character(actor); var stamp = TrackModel(actor, (nint)Model(character));
        var rebuilt = ActiveRebuild(actor, Model(character));
        PublishReplay(new(selection, stamp, BaseFrame(character, selection.Value.Sources), desired)
        { BonusIds = ReferenceEquals(rebuilt?.Desired, desired) ? rebuilt!.BonusIds : [] });
        replayStatus[actor.Generation] = "Loading";
    }
    private void UpdateReplay(IFramework update)
    {
        if (replayStopping) return;
        var clock = replayCompletions.Clock;
        clock.Update(Environment.TickCount64, conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51]
            || conditions[ConditionFlag.OccupiedInCutSceneEvent]);
        UpdateAppearanceLeases();
        DrainGameAppearanceChanges();
        replayGPose = clientState.IsGPosing;
        var current = objects.OfType<Dalamud.Game.ClientState.Objects.Types.ICharacter>().ToArray();
        replay.Observe(current.Select(a => new AppearanceActorIdentity(a.ObjectIndex, a.GameObjectId, a.Address, ((GameObject*)a.Address)->EntityId)));
        RefreshLocalAppearance();
        RefreshTransformations();
        RefreshAppearanceCopies();
        replayCompletions.Update(NativeCurrent);
        foreach (var pair in replayEvents.ToArray())
        {
            if (PendingScreen(pair.Key)) continue;
            if (!((ICollection<KeyValuePair<long, ReplayEvent>>)replayEvents).Remove(pair)) continue;
            var created = pair.Value;
            if (!SelectionCurrent(created.Selection) || !replay.IsCurrent(created.Model)) continue;
            if (!NativeCurrent(created.Selection.Actor) || (nint)((Character*)created.Selection.Actor.Identity.Address)->DrawObject != created.Model.Address) continue;
            var actor = current.FirstOrDefault(a => a.Address == created.Selection.Actor.Identity.Address);
            if (actor is null) continue;
            var handle = Handle(actor); ResetModelPreview(handle, created.Model);
            if (materialPreviews.TryGetValue(handle.Index, out var material) && material.Model != created.Model) ForgetMaterials(handle);
            pendingRebuildEffects.Remove(handle.Index);
            rebuilds[handle.Index] = new(handle, created.Model.Address, created.Base, created.Desired, ModelGeneration: created.Model.Generation);
            pendingReplay[handle.Index] = new(created, clock.ActiveMilliseconds);
        }
        RefreshRetainedEffects();
        foreach (var (index, work) in pendingReplay.ToArray())
        {
            if (PendingScreen(work.Created.Selection.Actor.Generation)) continue;
            try
            {
                if (!SelectionCurrent(work.Created.Selection) || !replay.IsCurrent(work.Created.Model)) { pendingReplay.Remove(index); continue; }
                if (clock.Paused) continue;
                if (clock.TimedOut(work.Started)) throw new TimeoutException($"Appearance replay timed out waiting for {work.WaitReason ?? "the model"}.");
                if (ApplyReplay(work))
                {
                    pendingReplay.Remove(index); replayStatus[work.Created.Selection.Actor.Generation] = "Replayed";
                    var elapsed = clock.ActiveMilliseconds - work.Started;
                    if (elapsed >= 1000)
                        log.Warning("Appearance replay for actor slot {Slot} took {ElapsedMs} ms. Last wait was for {Reason}.", index, elapsed, work.WaitReason ?? "the framework update");
                    if (SelectionCurrent(work.Created.Selection) && replay.IsCurrent(work.Created.Model)) work.Created.Selection.Value.Receipt?.Succeed(work.Created.Model);
                }
            }
            catch (Exception exception)
            {
                pendingReplay.Remove(index); replayStatus[work.Created.Selection.Actor.Generation] = "Replay failed";
                log.Error(exception, "Could not replay an Weave appearance.");
                work.Created.Selection.Value.Receipt?.Fail(exception);
            }
        }
        foreach (var entry in previews.Values.Where(p => replay.Find(p.Actor.Address)?.Generation != p.Actor.Generation).ToArray()) previews.Remove(entry.Actor.Index);
        foreach (var entry in materialPreviews.Values.Where(p => replay.Find(p.Actor.Address)?.Generation != p.Actor.Generation).ToArray()) { entry.Preview.Dispose(); materialPreviews.Remove(entry.Actor.Index); }
        foreach (var entry in rebuilds.Values.Where(p => replay.Find(p.Actor.Address)?.Generation != p.Actor.Generation).ToArray()) { rebuilds.Remove(entry.Actor.Index); pendingRebuildEffects.Remove(entry.Actor.Index); }
        var generations = current.Select(a => replay.Find(a.Address)?.Generation ?? 0).ToHashSet();
        foreach (var generation in replayStatus.Keys.Where(g => !generations.Contains(g))) replayStatus.TryRemove(generation, out _);
        NotifyLocalAppearanceChanges();
        UpdateCopiedRestorations();
    }
    private bool ApplyReplay(ReplayWork work)
    {
        var created = work.Created; var identity = created.Selection.Actor.Identity;
        var selected = created.Selection.Value;
        using var mutation = selected.Gate?.Enter(selected.GateVersion);
        if (mutation is null || selected.Lease is { } owner && !owner.CanWrite(selected.LeaseVersion)) return work.WaitFor("appearance ownership");
        if (!NativeCurrent(created.Selection.Actor)) throw new InvalidOperationException("Actor is no longer available.");
        var character = (Character*)identity.Address;
        if ((nint)character->DrawObject != created.Model.Address) return work.WaitFor("model publication");
        if (GameTransformed(character)) return work.WaitFor("transformation to end");
        if (!NativeAppearanceMemory.Ready(character)) return work.WaitFor("model readiness");
        var actor = Handle((Dalamud.Game.ClientState.Objects.Types.ICharacter)objects[identity.Index]!);
        var model = Model(character);
        if (ImplicitTransformation(character, created.Model, selected)) return work.WaitFor("native customization to settle");
        if ((IsHuman(model) ? 0 : 1) != created.Desired.Representation) throw new InvalidOperationException("Replayed model type differs.");
        if (!IsHuman(model))
        {
            var wetness = selected.RestoreVisibility ? new VisibilityBody(created.Desired.Visibility, 1) : selected.Intent.State.Get<VisibilityBody>(ModuleId.Visibility);
            if (wetness is { Apply: var bits } && (bits & 1) != 0)
            {
                if (!previews.TryGetValue(actor.Index, out var preview)) preview = new(actor, (nint)model, 0, 0, 0, 0, new(), new(), created.Model.Generation);
                previews[actor.Index] = preview;
                var wet = preview.State.Apply(new(null, wetness with { Apply = 1 }), [], [], Visibility(character, model)).Visibility;
                SetWetness(character, wet);
            }
            return true;
        }
        var human = (Human*)model;
        if (human->SlotNeedsUpdateBitfield != 0) return work.WaitFor("equipment slot updates");
        var state = created.Selection.Value.Intent.State;
        var entry = Existing(actor, human) ?? NewPreview(actor, human);
        previews[actor.Index] = entry;
        if (!work.BonusQueued)
        {
            var bonus = state.Get<EquipmentBody>(ModuleId.Equipment)?.Bonus ?? [];
            var preserved = !created.BonusIds.IsEmpty ? EquipmentPlan.RestoreBonus(Context(character, human).Equipment.Bonus, created.Desired.Equipment.Bonus, bonus,
                created.BonusIds, [character->DrawData.GlassesIds[0], character->DrawData.GlassesIds[1]]) : [];
            var plan = EquipmentPlan.Create(new([], bonus, null), Context(character, human).Equipment, created.Selection.Value.Sources);
            CheckBindings(character, human, new(null, null, Equipment: plan with { Changes = plan.Changes.AddRange(preserved) }));
            var changed = false;
            foreach (var change in preserved) changed |= QueueEquipment(character, human, change);
            WriteModels(character, human, Context(character, human), new(null, null, Equipment: plan), entry.Models);
            work.BonusQueued = true;
            if (changed || plan.Changes.Any(c => c.Before != c.Value)) return work.WaitFor("bonus equipment");
        }
        var parameters = state.Get<ParametersBody>(ModuleId.Parameters);
        var customize = CustomizeBuffer(human); var decal = DecalBuffer(human);
        if (parameters?.Parameters.Any(p => p.Apply && p.Id != 10) == true && customize.IsEmpty || parameters?.Parameters.Any(p => p.Apply && p.Id == 10) == true && decal.IsEmpty) return work.WaitFor("shader parameter buffers");
        if (selected.Receipt?.Completion.IsCompleted == false
            && selected.Lease?.Desired?.Get<EquipmentBody>(ModuleId.Equipment) is { } equipment)
        {
            var repairs = EquipmentPlan.ClothingRepairs(equipment, created.Desired.Equipment, Context(character, human).Equipment, work.ClothingRetried);
            if (!repairs.IsEmpty)
            {
                CheckBindings(character, human, new(null, null, Equipment: new(repairs, [])));
                foreach (var change in repairs)
                {
                    log.Warning("Retrying equipment for actor slot {Actor}, equipment slot {Slot}. Requested {Expected:X6}, drew {Actual:X6}.",
                        actor.Index, change.Slot, change.Value & EquipmentPlan.ArmorItemMask, change.Before & EquipmentPlan.ArmorItemMask);
                    QueueEquipment(character, human, change);
                }
                work.ClothingRetried = true;
                return work.WaitFor("clothing update");
            }
        }
        var visibility = state.Get<VisibilityBody>(ModuleId.Visibility);
        if (selected.RestoreVisibility) visibility = new(created.Desired.Visibility, 21);
        if (visibility is not null) visibility = visibility with { Apply = (byte)(visibility.Apply & 21) };
        if (visibility is { Apply: var mask } && (mask & 4) != 0 && incomingVisor is null) throw new InvalidOperationException("Visor binding is unavailable.");
        var values = entry.State.Apply(new(parameters, visibility), customize, decal, Visibility(character, model));
        Write(character, human, values, customize, decal);
        if (selected.InspectRebuiltBody && selected.Receipt?.Completion.IsCompleted == false)
            InspectRebuiltBody(actor, human, created.Desired);
        return true;
    }
    private PreviewEntry NewPreview(NativeActor actor, Human* human, AppearancePreview? undo = null)
    {
        var model = TrackModel(actor, (nint)human); var state = undo ?? new(); state.ObserveParameterEpoch(parameterEpochs.GetValueOrDefault(model));
        return new(actor, (nint)human, (nint)human->CustomizeParameterCBuffer, Source(human->CustomizeParameterCBuffer),
            (nint)human->DecalColorCBuffer, Source(human->DecalColorCBuffer), state, new(), model.Generation);
    }
    private void ResetModelPreview(NativeActor actor, AppearanceModel model)
    {
        if (!previews.TryGetValue(actor.Index, out var previous) || !SameActor(previous.Actor, actor)) return;
        if (previous.ModelGeneration == model.Generation) return;
        previous.State.ForgetModel();
        if (IsHuman((CharacterBase*)model.Address)) previews[actor.Index] = NewPreview(actor, (Human*)model.Address, previous.State);
        else previews[actor.Index] = previous with { Model = model.Address, ModelGeneration = model.Generation, Models = new() };
    }
    private void ForgetMaterials(NativeActor actor)
    {
        if (materialPreviews.Remove(actor.Index, out var entry)) entry.Preview.Dispose();
    }
    private bool RestoreRetained(NativeActor actor)
    {
        appearanceLeases.ClearLocal(Lifetime(actor));
        if (!replayStopping && replay.Inherited(Lifetime(actor)) is not null)
        {
            replay.Remove(Lifetime(actor)); replay.InvalidateInherited(Lifetime(actor)); inheritedApplied.Remove(actor.Generation);
            RefreshAppearanceCopy(Lifetime(actor)); return true;
        }
        if (screenRebuilds.Remove(actor.Generation)) screenRebuildVersion++;
        var lifetime = Lifetime(actor); var selected = replay.Select(lifetime); if (selected is null) return false;
        var character = Character(actor); var model = Model(character);
        var pendingModel = pendingReplay.GetValueOrDefault(actor.Index)?.Created.Model;
        var queuedModel = replayEvents.GetValueOrDefault(actor.Generation)?.Model;
        var created = ActiveRebuild(actor, model) is not null
            || changedRetainedModels.TryGetValue(lifetime.Generation, out var updated) && replay.IsCurrent(updated) && updated.Address == (nint)model
            || pendingModel is not null && pendingModel.Address == (nint)model && replay.IsCurrent(pendingModel)
            || queuedModel is not null && queuedModel.Address == (nint)model && replay.IsCurrent(queuedModel);
        if (!selected.Value.Intent.RequiresRebuild || !created)
        {
            replay.Remove(lifetime); pendingReplay.Remove(actor.Index); rebuilds.Remove(actor.Index); pendingRebuildEffects.Remove(actor.Index);
            replayStatus.TryRemove(actor.Generation, out _); return false;
        }
        CheckRebuildActor(actor);
        var baseline = BaseFrame(character, selected.Value.Sources);
        if (previews.TryGetValue(actor.Index, out var preview) && SameActor(preview.Actor, actor))
            baseline = baseline with { Visibility = (byte)((baseline.Visibility & ~1) | (preview.State.RevertVisibility(Visibility(character, model)) & 1)) };
        replay.Remove(lifetime); pendingReplay.Remove(actor.Index); replayStatus.TryRemove(actor.Generation, out _);
        SubmitRebuild(actor, baseline, baseline, true, CancellationToken.None); return true;
    }
    private void StopReplay()
    {
        replayCompletions.Cancel();
        framework.Update -= UpdateReplay;
        clientState.TerritoryChanged -= LocalTerritoryChanged;
        StopIncomingHooks();
        replayEnable?.Dispose(); replayDestroyActor?.Dispose(); replayDestroyModel?.Dispose();
        replayEnable = null; replayDestroyActor = null; replayDestroyModel = null;
        replayInstalled = false;
        pendingReplay.Clear(); replay.Clear(); replayStatus.Clear();
        suspendedTransformations.Clear();
        replayEvents.Clear();
        localAppearanceChanges.Clear();
        retainedEffectFailures.Clear();
        inheritedApplied.Clear(); inheritedVersions.Clear(); inheritedFailures.Clear();
        foreach (var work in inheritedRestorations) work.Completion.TrySetCanceled(); inheritedRestorations.Clear();
    }
    private void PublishReplay(ReplayEvent created) => replayEvents.AddOrUpdate(created.Selection.Actor.Generation, created,
        (_, old) => old.Selection.Revision > created.Selection.Revision || old.Selection.Revision == created.Selection.Revision && old.Model.Generation > created.Model.Generation ? old : created);
    private NativeActor ActorHandle(AppearanceActor actor)
    {
        var identity = actor.Identity;
        return new(identity.Index, identity.ObjectId, identity.Address, string.Empty, actor.Generation, identity.EntityId);
    }

    private static bool GameTransformed(Character* character)
        => character->CharacterData.TransformationId != 0
            || character->ModelContainer.ModelCharaId_2 >= 0 && character->ModelContainer.ModelCharaId_2 != character->ModelContainer.ModelCharaId;

    private void RefreshTransformations()
    {
        var selections = replay.Selections();
        if (suspendedTransformations.Count > 0) suspendedTransformations.RemoveWhere(generation => !selections.Any(selection => selection.Actor.Generation == generation));
        foreach (var selection in selections)
        {
            if (!SelectionCurrent(selection) || !NativeCurrent(selection.Actor)) continue;
            var actor = ActorHandle(selection.Actor);
            var character = (Character*)actor.Address;
            if (GameTransformed(character))
            {
                if (!suspendedTransformations.Add(actor.Generation)) continue;
                replayEvents.TryRemove(actor.Generation, out _);
                pendingReplay.Remove(actor.Index);
                pendingRebuildEffects.Remove(actor.Index);
                rebuilds.Remove(actor.Index);
                selection.Value.Receipt?.InvalidateModel();
                continue;
            }
            if (!suspendedTransformations.Contains(actor.Generation) || !NativeAppearanceMemory.Ready(character) || PendingScreen(actor.Generation)) continue;
            if (replayEvents.TryGetValue(actor.Generation, out var created) && created.Selection == selection && replay.IsCurrent(created.Model))
            { suspendedTransformations.Remove(actor.Generation); continue; }
            var plan = selection.Value;
            using var mutation = plan.Gate?.Enter(plan.GateVersion);
            if (mutation is null || plan.Lease is { } lease && !lease.CanWrite(plan.LeaseVersion)) continue;
            try
            {
                var baseline = LeaseBaseline(actor, plan.Sources);
                var desired = plan.Intent.Plan(baseline, plan.Sources, plan.Sources);
                if (plan.Intent.RequiresRebuild)
                { CheckRebuildActor(actor); SubmitRebuild(actor, baseline, desired, false, CancellationToken.None); }
                QueueRetainedRebuild(actor, selection, desired);
                suspendedTransformations.Remove(actor.Generation);
            }
            catch (AppearanceBusyException) { }
            catch (Exception error)
            {
                suspendedTransformations.Remove(actor.Generation);
                plan.Receipt?.Fail(error);
                log.Error(error, "Could not restore a retained appearance after transformation.");
            }
        }
    }
}
