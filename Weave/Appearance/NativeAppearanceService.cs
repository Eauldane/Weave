using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace Weave.Appearance;

public sealed record NativeActor(int Index, ulong ObjectId, nint Address, string Name, long Generation, uint EntityId)
{
    public ushort HomeWorld { get; init; }
    public uint Job { get; init; }
}

public sealed unsafe partial class NativeAppearanceService(IObjectTable objects, IFramework framework, IPluginLog log, GameItemModels items, IClientState clientState, ICondition conditions, IGameInteropProvider interop, ISigScanner scanner) : IDisposable
{
    private sealed record PreviewEntry(NativeActor Actor, nint Model, nint CustomizeBuffer, nint CustomizeSource, nint DecalBuffer, nint DecalSource, AppearancePreview State, NativeFieldUndo Models, long ModelGeneration);
    private readonly Dictionary<int, PreviewEntry> previews = [];
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Stopped => stopped.Task;
    private bool disposed;
    private Action? pollStop;
    public void PollStop() => pollStop?.Invoke();

    public NativeActor? LocalPlayer => objects.LocalPlayer is { } actor ? Handle(actor) : null;
    public byte? ModelRepresentation(uint modelId) => items.TryGetModelType(modelId, out var type) ? type == 1 ? (byte)0 : (byte)1 : null;
    public ImmutableArray<NativeActor> Actors() => objects.OfType<ICharacter>().Select(Handle).ToImmutableArray();
    private NativeActor Handle(ICharacter actor)
    {
        EnsureReplay();
        var entityId = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address)->EntityId;
        var lifetime = replay.Observe(new AppearanceActorIdentity(actor.ObjectIndex, actor.GameObjectId, actor.Address, entityId));
        var model = ((Character*)actor.Address)->DrawObject; if (model != null) replay.Track(lifetime, (nint)model);
        var native = (Character*)actor.Address;
        return new(actor.ObjectIndex, actor.GameObjectId, actor.Address, actor.Name.TextValue, lifetime.Generation, entityId)
        { HomeWorld = native->HomeWorld, Job = native->CharacterData.ClassJob };
    }

    public Task<AppearanceState> Capture(NativeActor actor, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        Check(token); return CaptureCore(actor);
    });
    private AppearanceState CaptureCore(NativeActor actor)
    {
        var character = Character(actor); var model = Model(character); var human = IsHuman(model) ? (Human*)model : null;
        var active = ActiveRebuild(actor, model); var modelId = active?.Desired.ModelId ?? EffectiveModelId(character);
        var modules = new List<ModuleBody>();
        var customize = human == null ? &character->DrawData.CustomizeData : &human->Customize;
        var rawCustomize = human == null && active is not null ? active.Desired.Customize.AsSpan() : new ReadOnlySpan<byte>(customize, HumanCustomizationLayout.NativeByteCount);
        modules.Add(new CustomizationBody(modelId, human == null ? (byte)1 : (byte)0,
            human == null ? rawCustomize.ToArray().ToImmutableArray() : HumanCustomization.Expand(rawCustomize), 0));
        if (human == null)
        {
            modules.Add(new ParametersBody([]));
            if (active is not null)
            {
                var raw = AppearanceModelEncoding.ArmorBytes(active.Desired.Equipment.Slots);
                modules.Add(AppearanceModelEncoding.Nonhuman(raw));
            }
            else fixed (EquipmentModelId* equipment = character->DrawData.EquipmentModelIds)
                modules.Add(AppearanceModelEncoding.Nonhuman(new ReadOnlySpan<byte>(equipment, AppearanceModelEncoding.NonhumanByteCount)));
        }
        else
        {
            modules.Add(CaptureEquipment(actor, character, human, active));
            modules.Add(AppearanceParameterBuffer.CaptureAvailable(CustomizeBuffer(human), DecalBuffer(human)));
        }
        modules.Add(new VisibilityBody(EffectiveVisibility(actor, character, model), 0)); modules.Add(CaptureMaterials(actor));
        var state = new AppearanceState(0, modules.ToImmutableDictionary(m => m.Id, m => new CssModule(m)));
        _ = state.Encode(); return state;
    }

    internal AppearanceState? ReadAppearance(NativeActor actor) => IsCurrent(actor) ? CaptureCore(actor) : null;

    internal EquipmentBody? ReadEquipment(NativeActor actor)
    {
        if (!IsCurrent(actor)) return null;
        var character = (Character*)actor.Address;
        var model = (CharacterBase*)character->DrawObject;
        return model != null && ((DrawObject*)model)->Object.GetObjectType() == SceneObjectType.CharacterBase && IsHuman(model) ? CaptureEquipment(actor, character, (Human*)model, ActiveRebuild(actor, model)) : null;
    }

    private EquipmentBody CaptureEquipment(NativeActor actor, Character* character, Human* human, RebuildEntry? active)
    {
        var model = (CharacterBase*)human;
        var slots = ImmutableArray.CreateBuilder<EquipmentSlot>(AppearanceModelEncoding.SlotCount);
        for (byte i = 0; i < AppearanceModelEncoding.WeaponCount; i++)
        {
            var weapon = character->DrawData.WeaponData[i].Weapon;
            var native = character->DrawData.WeaponData[i].ModelId;
            var crest = false;
            if (weapon != null && IsWeapon((CharacterBase*)weapon))
            {
                native = new() { Id = weapon->ModelSetId, Type = weapon->SecondaryId, Variant = weapon->Variant, Stain0 = weapon->Stain0, Stain1 = weapon->Stain1 };
                crest = (weapon->SlotFreeCompanyCrestBitfield & 1) != 0;
            }
            slots.Add(AppearanceModelEncoding.Weapon(i, new ReadOnlySpan<byte>(&native, AppearanceModelEncoding.NativeWordBytes), crest));
        }
        for (byte i = 0; i < AppearanceModelEncoding.ArmorCount; i++)
        {
            var native = human->EquipmentModels[i];
            if (i == 0 && (EffectiveVisibility(actor, character, model) & 2) == 0)
                native.Value = active?.Desired.Equipment.Slots[2] ?? character->DrawData.EquipmentModelIds[i].Value;
            slots.Add(AppearanceModelEncoding.Armor((byte)(i + AppearanceModelEncoding.WeaponCount), new ReadOnlySpan<byte>(&native, AppearanceModelEncoding.NativeWordBytes), (human->SlotFreeCompanyCrestBitfield & (1u << i)) != 0));
        }
        var bonuses = Enumerable.Range(0, 2).Select(i =>
        {
            var value = BonusValue(human, i);
            return new BonusSlot((byte)i, ItemIdentity.CustomBonus((ushort)value, (byte)(value >> 16), (byte)(1 << i)), false);
        }).ToImmutableArray();
        return new EquipmentBody(slots.ToImmutable(), bonuses, null);
    }

    private void PreviewCore(NativeActor actor, AppearanceState state, CancellationToken token, bool applyModel)
    {
        Check(token); var character = Character(actor);
        if (GameTransformed(character)) throw new AppearanceBusyException("Actor is transformed.");
        var model = Model(character);
        var modelId = ActiveRebuild(actor, model)?.Desired.ModelId ?? EffectiveModelId(character);
        var context = IsHuman(model) ? Context(character, (Human*)model) : null;
        if (AppearancePreviewPlan.RequiresRebuild(state, modelId, IsHuman(model) ? (byte)0 : (byte)1, context, applyModel))
        { RebuildCore(actor, state, token, applyModel); return; }
        if (RetainLocalDuringLease(actor, state, applyModel)) return;
        if (state.Get<CustomizationBody>(ModuleId.Customization) is { } customization && !applyModel)
            state = customization.ApplyMask == 0 ? state with { Modules = state.Modules.Remove(ModuleId.Customization) }
                : state.With(customization with { ModelId = modelId });
        var human = (Human*)model;
        var plan = AppearancePreviewPlan.Create(state, ActiveRebuild(actor, model)?.Desired.ModelId ?? EffectiveModelId(character), context, items);
        if (plan.Parameters is null && plan.Visibility is null && plan.Customization is null && plan.Equipment is null && plan.Materials is null
            && !(applyModel && state.Get<CustomizationBody>(ModuleId.Customization) is not null)) throw new InvalidOperationException("No apply flags selected.");
        CheckBindings(character, human, plan);
        var entry = Existing(actor, human);
        var customize = CustomizeBuffer(human); var decal = DecalBuffer(human);
        if (entry?.State.HasCustomizeChanges == true && customize.IsEmpty || entry?.State.HasDecalChanges == true && decal.IsEmpty)
            throw new InvalidOperationException("Appearance parameter buffer is unavailable.");
        entry ??= NewPreview(actor, human);
        if (plan.Visibility is { Apply: var mask } && (mask & 4) != 0 && incomingVisor is null)
            throw new InvalidOperationException("Visor binding is unavailable.");
        if (plan.Parameters is not null) AppearanceParameterBuffer.Apply(plan.Parameters, customize.ToArray(), decal.ToArray());
        var retained = PrepareReplay(actor, state, applyModel);
        previews[actor.Index] = entry;
        WriteModels(character, human, context!, plan, entry.Models);
        entry = Existing(actor, human)!; customize = CustomizeBuffer(human); decal = DecalBuffer(human);
        var values = entry.State.Apply(plan, customize, decal, Visibility(character, model));
        Write(character, human, values, customize, decal);
        if (plan.Materials is not null) ApplyMaterials(actor, plan.Materials);
        Retain(actor, retained);
        localAppearanceChanges.Add(actor.Generation);
    }

    public Task Revert(NativeActor actor, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        Check(token); var lifetime = Lifetime(actor);
        if (appearanceLeases.Temporary(lifetime) is not null || InheritedTemporary(lifetime))
        {
            appearanceLeases.ClearLocal(lifetime);
            if (InheritedTemporary(lifetime)) { replay.Remove(lifetime); replay.InvalidateInherited(lifetime); }
            automaticStates.Remove(actor.Generation); replayStatus[actor.Generation] = "Local cleared"; return;
        }
        Restore(actor);
        automaticStates.Remove(actor.Generation);
        localAppearanceChanges.Add(actor.Generation);
    });

    private void Restore(NativeActor actor)
    {
        DrainGameAppearanceChanges();
        if (RestoreRetained(actor)) return;
        RestoreMaterials(actor);
        if (RestoreRebuild(actor)) return;
        var character = Character(actor); var model = Model(character);
        if (!IsHuman(model)) { previews.Remove(actor.Index); return; }
        var human = (Human*)model; var entry = Existing(actor, human); if (entry is null) return;
        RestoreModels(character, human, entry.Models);
        entry = Existing(actor, human)!;
        var customize = CustomizeBuffer(human); var decal = DecalBuffer(human);
        if (entry.State.HasCustomizeChanges && customize.IsEmpty || entry.State.HasDecalChanges && decal.IsEmpty)
            throw new InvalidOperationException("Appearance parameter buffer is unavailable.");
        var values = entry.State.Revert(customize, decal, Visibility(character, model));
        Write(character, human, values, customize, decal); previews.Remove(actor.Index);
    }
    private PreviewEntry? Existing(NativeActor actor, Human* human)
    {
        if (!previews.TryGetValue(actor.Index, out var entry)) return null;
        if (!SameActor(entry.Actor, actor))
        {
            previews.Remove(actor.Index); return null;
        }
        var stamp = TrackModel(actor, (nint)human);
        entry.State.ObserveParameterEpoch(parameterEpochs.GetValueOrDefault(stamp));
        if (entry.Model != (nint)human || entry.ModelGeneration != stamp.Generation)
        {
            entry.State.ForgetModel(); entry = NewPreview(actor, human, entry.State);
        }
        var customizeSource = Source(human->CustomizeParameterCBuffer); var decalSource = Source(human->DecalColorCBuffer);
        if (entry.CustomizeBuffer != (nint)human->CustomizeParameterCBuffer || customizeSource != 0 && customizeSource != entry.CustomizeSource)
        {
            entry.State.ForgetCustomize(); entry = entry with { CustomizeBuffer = (nint)human->CustomizeParameterCBuffer, CustomizeSource = customizeSource };
        }
        if (entry.DecalBuffer != (nint)human->DecalColorCBuffer || decalSource != 0 && decalSource != entry.DecalSource)
        {
            entry.State.ForgetDecal(); entry = entry with { DecalBuffer = (nint)human->DecalColorCBuffer, DecalSource = decalSource };
        }
        previews[actor.Index] = entry;
        return entry;
    }
    private void Write(Character* character, Human* human, AppearanceBufferValues values, Span<float> customize, Span<float> decal)
    {
        values.Customize.CopyTo(customize); values.Decal.CopyTo(decal);
        var current = Visibility(character, (CharacterBase*)human);
        if (((current ^ values.Visibility) & 1) != 0) SetWetness(character, values.Visibility);
        if (((current ^ values.Visibility) & 16) != 0) { human->HideVieraEars = (values.Visibility & 16) == 0; human->VieraEarsChanging = true; }
        if (((current ^ values.Visibility) & 4) != 0)
        {
            human->StateFlags |= (CharacterBase.StateFlag)0x40000000; human->VisorToggled = (values.Visibility & 4) != 0;
            incomingVisor!.OriginalDisposeSafe((nint)human, human->Head.Id, human->VisorToggled ? (byte)1 : (byte)0);
        }
    }
    private static void SetWetness(Character* character, byte visibility)
        => character->Effects.StatusEffects = (visibility & 1) != 0 ? character->Effects.StatusEffects | EffectContainer.StatusEffect.IsGPoseWet : character->Effects.StatusEffects & ~EffectContainer.StatusEffect.IsGPoseWet;

    private Character* Character(NativeActor target)
    {
        var lifetime = Lifetime(target);
        if (target.Index < 0 || target.Index >= objects.Length || objects[target.Index] is not ICharacter actor || actor.Address != target.Address || actor.GameObjectId != target.ObjectId
            || ((Character*)actor.Address)->EntityId != target.EntityId || !replay.IsCurrent(lifetime))
            throw new InvalidOperationException("Actor is no longer available.");
        return (Character*)actor.Address;
    }
    private static CharacterBase* Model(Character* character)
    {
        var draw = character->DrawObject;
        if (draw == null || draw->Object.GetObjectType() != SceneObjectType.CharacterBase) throw new InvalidOperationException("Actor model is unavailable.");
        return (CharacterBase*)draw;
    }
    private static bool IsHuman(CharacterBase* model) => model->GetModelType() == CharacterBase.ModelType.Human;
    private static uint EffectiveModelId(Character* character) => checked((uint)(character->ModelContainer.ModelCharaId_2 >= 0 ? character->ModelContainer.ModelCharaId_2 : character->ModelContainer.ModelCharaId));
    private static bool IsWeapon(CharacterBase* model) => model->DrawObject.Object.GetObjectType() == SceneObjectType.CharacterBase && model->GetModelType() == CharacterBase.ModelType.Weapon;
    private static byte Visibility(Character* actor, CharacterBase* model)
        => (byte)(((actor->Effects.StatusEffects & EffectContainer.StatusEffect.IsGPoseWet) != 0 ? 1 : 0) | (!actor->DrawData.IsHatHidden ? 2 : 0)
            | (model->VisorToggled ? 4 : 0) | (!actor->DrawData.IsWeaponHidden ? 8 : 0) | (!model->HideVieraEars ? 16 : 0));
    private static bool HasBuffer(ConstantBuffer* buffer, int floats) => buffer != null && buffer->UnsafeSourcePointer != null && buffer->ByteSize >= floats * sizeof(float);
    private static Span<float> CustomizeBuffer(Human* human) => HasBuffer(human->CustomizeParameterCBuffer, AppearanceParameterBuffer.CustomizeFloats)
        ? new(human->CustomizeParameterCBuffer->UnsafeSourcePointer, AppearanceParameterBuffer.CustomizeFloats) : Span<float>.Empty;
    private static Span<float> DecalBuffer(Human* human) => HasBuffer(human->DecalColorCBuffer, AppearanceParameterBuffer.DecalFloats)
        ? new(human->DecalColorCBuffer->UnsafeSourcePointer, AppearanceParameterBuffer.DecalFloats) : Span<float>.Empty;
    private static nint Source(ConstantBuffer* buffer) => buffer == null ? 0 : (nint)buffer->UnsafeSourcePointer;
    private void Check(CancellationToken token) { token.ThrowIfCancellationRequested(); ObjectDisposedException.ThrowIf(disposed, this); }

    public void Dispose() => Dispose(Task.CompletedTask);
    public void Dispose(Task resourcesCleared)
    {
        if (disposed) return; disposed = true; replayStopping = true;
        void Finish()
        {
            try
            {
                foreach (var entry in materialPreviews.Values) entry.Preview.Dispose();
            }
            finally
            {
                try { previews.Clear(); materialPreviews.Clear(); StopRebuilds(); StopReplay(); }
                finally { stopped.TrySetResult(); }
            }
        }
        void Stop()
        {
            foreach (var lease in appearanceLeases.Leases) appearanceLeases.BeginRelease(lease.Owner);
            replayCompletions.Cancel();
            var idle = appearanceLeases.SuspendAll();
            foreach (var lease in appearanceBodyResources.Keys.ToArray()) ReleaseAppearanceBodyResources(lease);
            var actors = framework.IsFrameworkUnloading ? [] : previews.Values.Select(e => e.Actor).Concat(rebuilds.Values.Select(e => e.Actor))
                .Concat(materialPreviews.Values.Select(e => e.Actor)).Concat(replay.Selections().Select(s => ActorHandle(s.Actor)))
                .Select(a => replay.Find(a.Address) is { } lifetime && lifetime.Generation == a.Generation ? lifetime : null)
                .OfType<AppearanceActor>().ToArray();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var drain = new AppearanceRestorationDrain(actors, resourcesCleared, idle, NativeCurrent, RestoreStoppedActor,
                () => pendingRebuildEffects.Count != 0 || screenRebuilds.Values.Any(w => !w.Completion.IsCompleted),
                exception => log.Warning(exception, "Could not finish Weave appearance restoration during unload."), NativeResourceService.UnloadVisualTimeout);
            void UpdateStop(IFramework update)
            {
                if (framework.IsFrameworkUnloading)
                {
                    if (!idle.IsCompleted) return;
                }
                else if (!drain.Tick(clock.Elapsed)) return;
                framework.Update -= UpdateStop; pollStop = null; Finish();
            }
            pollStop = () => UpdateStop(framework);
            framework.Update += UpdateStop; UpdateStop(framework);
        }
        if (framework.IsInFrameworkUpdateThread) Stop();
        else _ = framework.RunOnFrameworkThread(Stop);
    }
    private unsafe bool RestoreStoppedActor(AppearanceActor actor)
    {
        if (conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas]
            || conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas51]
            || conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent]) return false;
        var character = (Character*)actor.Identity.Address;
        if (!NativeAppearanceMemory.Ready(character)) return false;
        try { Restore(ActorHandle(actor)); return true; }
        catch (AppearanceBusyException) { return false; }
    }
}
