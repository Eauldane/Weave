using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private sealed record RebuildEntry(NativeActor Actor, nint Model, AppearanceRebuildFrame Original, AppearanceRebuildFrame Desired, bool Restoring = false, long ModelGeneration = 0)
    {
        public ImmutableArray<ushort> BonusIds { get; init; } = [];
    }
    private sealed record RebuildEffects(RebuildEntry Entry, CancellationToken Token)
    {
        public bool BonusQueued;
    }
    private readonly Dictionary<int, RebuildEntry> rebuilds = [];
    private readonly Dictionary<int, RebuildEffects> pendingRebuildEffects = [];
    private bool rebuildUpdateSubscribed;
    public Func<NativeActor, Action, CancellationToken, Task>? ScreenRebuild { private get; set; }
    private readonly Dictionary<long, (long Version, Task Completion)> screenRebuilds = [];
    private long screenRebuildVersion;
    private bool PendingScreen(long generation) => screenRebuilds.TryGetValue(generation, out var work) && !work.Completion.IsCompleted;

    private void RebuildCore(NativeActor actor, AppearanceState state, CancellationToken token, bool applyModel, bool forceRedraw = false, ulong resetDyes = 0)
    {
        Check(token); Character(actor);
        if (RetainLocalDuringLease(actor, state, applyModel, resetDyes)) return;
        var character = Character(actor); var model = Model(character);
        var current = CaptureFrame(actor, character, model); var active = ActiveRebuild(actor, model);
        var retained = PrepareReplay(actor, state, applyModel, resetDyes);
        var desired = retained.Intent.Plan(current, retained.Sources, retained.Sources);
        var original = active?.Original ?? OriginalFrame(actor, current);
        if (forceRedraw || NeedsRetainedRebuild(Lifetime(actor), retained.Intent))
        { CheckRebuildActor(actor); SubmitRebuild(actor, original, desired, false, token); }
        else PrepareRetainedEffects(actor, character);
        var selection = Retain(actor, retained); QueueRetainedRebuild(actor, selection, desired);
        localAppearanceChanges.Add(actor.Generation);
    }

    private bool NeedsRetainedRebuild(AppearanceActor actor, AppearanceReplayIntent intent)
        => intent.RequiresRebuild || replay.Select(actor)?.Value.Intent.RequiresRebuild == true;
    private void PrepareRetainedEffects(NativeActor actor, Character* character)
    {
        if (GameTransformed(character)) throw new AppearanceBusyException("Actor is transformed.");
        if (!NativeAppearanceMemory.Ready(character)) throw new AppearanceBusyException("Appearance buffers are loading.");
        Restore(actor);
    }

    private void CheckRebuildActor(NativeActor actor)
    {
        var screen = actor.Index is >= 440 and < 448;
        if (screen && ScreenRebuild is null) throw new InvalidOperationException("Screen rebuild service is unavailable.");
        if (conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51] || conditions[ConditionFlag.OccupiedInCutSceneEvent])
            throw new AppearanceBusyException("Actor rebuild is unavailable during this transition.");
        var character = Character(actor);
        if (GameTransformed(character)) throw new AppearanceBusyException("Actor is transformed.");
        if (!screen && (!NativeAppearanceMemory.Eligible(character) || NativeAppearanceMemory.Fishing(character))) throw new AppearanceBusyException("Actor rebuild is unavailable in the current state.");
        if ((*(nint**)character)[12] == 0 || (*(nint**)character)[13] == 0) throw new InvalidOperationException("Actor rebuild bindings are unavailable.");
    }
    private RebuildEntry? ActiveRebuild(NativeActor actor, CharacterBase* model)
    {
        if (!rebuilds.TryGetValue(actor.Index, out var entry)) return null;
        if (SameActor(entry.Actor, actor) && entry.Model == (nint)model && entry.ModelGeneration == TrackModel(actor, (nint)model).Generation) return entry;
        rebuilds.Remove(actor.Index); pendingRebuildEffects.Remove(actor.Index); return null;
    }
    private byte EffectiveVisibility(NativeActor actor, Character* character, CharacterBase* model)
    {
        var current = Visibility(character, model); var active = ActiveRebuild(actor, model);
        if (active is not null) current = (byte)((current & ~10) | (active.Desired.Visibility & 10));
        return replay.Select(Lifetime(actor))?.Value.Incoming?.MergeVisibility(current, 10) ?? current;
    }
    private AppearanceRebuildFrame CaptureFrame(NativeActor actor, Character* character, CharacterBase* model)
    {
        var active = ActiveRebuild(actor, model); var human = IsHuman(model) ? (Human*)model : null;
        var modelId = active?.Desired.ModelId ?? EffectiveModelId(character);
        var representation = human == null ? (byte)1 : (byte)0;
        if (!items.TryGetModelType(modelId, out var sourceType) || (sourceType == 1 ? 0 : 1) != representation)
            throw new NotSupportedException("Current model identity is unavailable.");
        var raw = human == null ? active?.Desired.Customize ?? new ReadOnlySpan<byte>(&character->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount).ToArray().ToImmutableArray()
            : new ReadOnlySpan<byte>(&human->Customize, HumanCustomizationLayout.NativeByteCount).ToArray().ToImmutableArray();
        EquipmentSnapshot equipment;
        ParametersBody parameters;
        if (human != null)
        {
            equipment = Context(character, human).Equipment;
            parameters = AppearanceParameterBuffer.CaptureAvailable(CustomizeBuffer(human), DecalBuffer(human), true);
        }
        else
        {
            var slots = new ulong[AppearanceModelEncoding.SlotCount]; slots[0] = WeaponValue(character, 0); slots[1] = WeaponValue(character, 1);
            for (var i = 0; i < AppearanceModelEncoding.ArmorCount; i++) slots[i + AppearanceModelEncoding.WeaponCount] = active?.Desired.Equipment.Slots[i + AppearanceModelEncoding.WeaponCount] ?? character->DrawData.EquipmentModelIds[i].Value;
            var bonuses = ImmutableArray.CreateBuilder<ulong>(AppearanceModelEncoding.BonusCount);
            for (var i = 0; i < AppearanceModelEncoding.BonusCount; i++)
                bonuses.Add(items.TryGetGlasses(character->DrawData.GlassesIds[i], out var glasses) ? EquipmentPlan.ItemBits(glasses, false) : 0);
            equipment = new(slots.ToImmutableArray(), bonuses.ToImmutable(), (ushort)(character->DrawData.FreeCompanyCrestBitfield << 1),
                character->DrawData.WeaponData[0].ModelId.Value, character->DrawData.WeaponData[1].ModelId.Value, clientState.IsGPosing && actor.Index is >= 201 and < 243);
            parameters = new([]);
        }
        return new(modelId, representation, raw, equipment, EffectiveVisibility(actor, character, model), parameters);
    }
    private AppearanceRebuildFrame OriginalFrame(NativeActor actor, AppearanceRebuildFrame current)
    {
        var character = Character(actor); var model = Model(character);
        ResetModelPreview(actor, TrackModel(actor, (nint)model));
        if (!previews.TryGetValue(actor.Index, out var preview) || !SameActor(preview.Actor, actor)) return current;
        var equipment = current.Equipment;
        var slots = equipment.Slots.ToBuilder(); var bonus = equipment.Bonus.ToBuilder(); var crests = equipment.Crests;
        foreach (var target in preview.Models.Targets)
        {
            if (target < AppearanceModelEncoding.SlotCount) slots[target] = preview.Models.Restore(target, slots[target]);
            else if (target is >= 16 and < 18 && target - 16 < bonus.Count) bonus[target - 16] = preview.Models.Restore(target, bonus[target - 16]);
            else if (target is >= 32 and < 44)
            {
                var slot = target - 32; var value = preview.Models.Restore(target, (ulong)((crests >> slot) & 1));
                crests = (ushort)(value != 0 ? crests | (1 << slot) : crests & ~(1 << slot));
            }
        }
        var customize = current.Customize;
        if (current.Representation == 0)
        {
            var logical = HumanCustomization.Expand(customize.AsSpan()).ToArray();
            for (var i = 0; i < HumanCustomizationLayout.FieldCount; i++) logical[i] = (byte)preview.Models.Restore(64 + i, logical[i]);
            customize = HumanCustomization.Merge(customize.AsSpan(), logical, HumanCustomization.AllFields).ToImmutableArray();
        }
        var parameters = current.Parameters; var visibility = current.Visibility;
        if (IsHuman(model))
        {
            var human = (Human*)model; var custom = CustomizeBuffer(human); var decal = DecalBuffer(human);
            if (preview.State.HasCustomizeChanges && custom.IsEmpty || preview.State.HasDecalChanges && decal.IsEmpty) throw new InvalidOperationException("Appearance parameter buffer is unavailable.");
            var restored = preview.State.Revert(custom, decal, visibility, false);
            parameters = AppearanceParameterBuffer.CaptureAvailable(restored.Customize, restored.Decal, true); visibility = restored.Visibility;
        }
        return current with { Customize = customize, Equipment = equipment with { Slots = slots.ToImmutable(), Bonus = bonus.ToImmutable(), Crests = crests }, Parameters = parameters, Visibility = visibility };
    }
    private void SubmitRebuild(NativeActor actor, AppearanceRebuildFrame original, AppearanceRebuildFrame desired, bool restoring, CancellationToken token)
    {
        CheckRebuildActor(actor); token.ThrowIfCancellationRequested();
        if (actor.Index is >= 440 and < 448)
        {
            var version = ++screenRebuildVersion;
            var pending = ScreenRebuild!(actor, () =>
            {
                if (screenRebuilds.GetValueOrDefault(actor.Generation).Version != version) return;
                var lifetime = Lifetime(actor); var selected = replay.Select(lifetime);
                using var mutation = selected?.Value.Gate?.Enter(selected.Value.GateVersion);
                if (selected is not null && (mutation is null || selected.Value.Lease is { } lease && !lease.CanWrite(selected.Value.LeaseVersion)))
                    throw new AppearanceBusyException("Appearance ownership changed before screen refresh.");
                CheckRebuildActor(actor);
                ExecuteRebuild(actor, original, desired, restoring, token);
                if (!restoring && replay.Select(lifetime) is { } current) QueueRetainedRebuild(actor, current, desired, true);
            }, token);
            screenRebuilds[actor.Generation] = (version, pending);
            _ = ObserveScreenRebuild(actor, version, pending);
            return;
        }
        ExecuteRebuild(actor, original, desired, restoring, token);
    }
    private void ExecuteRebuild(NativeActor actor, AppearanceRebuildFrame original, AppearanceRebuildFrame desired, bool restoring, CancellationToken token)
    {
        var character = Character(actor);
        RestoreMaterials(actor);
        var entry = new RebuildEntry(actor, 0, original, desired, restoring) { BonusIds = [character->DrawData.GlassesIds[0], character->DrawData.GlassesIds[1]] };
        rebuilds[actor.Index] = entry; pendingRebuildEffects.Remove(actor.Index);
        ownRebuild.Value++;
        try
        {
            ScopedActorRebuild.Execute(new RebuildTarget(this, actor), desired);
            var model = Model(character);
            if ((IsHuman(model) ? 0 : 1) != desired.Representation) throw new InvalidOperationException("Native model type differs from the requested model.");
            var stamp = TrackModel(actor, (nint)model); ResetModelPreview(actor, stamp);
            entry = entry with { Model = (nint)model, ModelGeneration = stamp.Generation }; rebuilds[actor.Index] = entry;
            if (restoring) QueueRebuildEffects(entry, token);
        }
        catch (Exception failure)
        {
            try
            {
                ScopedActorRebuild.Execute(new RebuildTarget(this, actor), original);
                var stamp = TrackModel(actor, (nint)Character(actor)->DrawObject); ResetModelPreview(actor, stamp);
                var recovered = entry with { Model = stamp.Address, ModelGeneration = stamp.Generation, Desired = original, Restoring = true };
                rebuilds[actor.Index] = recovered; QueueRebuildEffects(recovered, CancellationToken.None);
            }
            catch (Exception recovery) { throw new AggregateException("Actor rebuild and recovery failed.", failure, recovery); }
            throw;
        }
        finally { ownRebuild.Value--; }
    }
    private void QueueRebuildEffects(RebuildEntry entry, CancellationToken token)
    {
        var effects = new RebuildEffects(entry, token);
        if (ApplyRebuildEffects(effects)) return;
        pendingRebuildEffects[entry.Actor.Index] = effects;
        if (!rebuildUpdateSubscribed) { framework.Update += UpdateRebuildEffects; rebuildUpdateSubscribed = true; }
    }
    private bool ApplyRebuildEffects(RebuildEffects effects)
    {
        var entry = effects.Entry; var character = Character(entry.Actor);
        if ((nint)character->DrawObject != entry.Model) return true;
        var model = Model(character);
        if ((nint)model != entry.Model || TrackModel(entry.Actor, (nint)model).Generation != entry.ModelGeneration) return true;
        effects.Token.ThrowIfCancellationRequested();
        if (!NativeAppearanceMemory.Ready(character)) return false;
        var wet = (entry.Desired.Visibility & 1) != 0;
        character->Effects.StatusEffects = wet ? character->Effects.StatusEffects | EffectContainer.StatusEffect.IsGPoseWet : character->Effects.StatusEffects & ~EffectContainer.StatusEffect.IsGPoseWet;
        if (IsHuman(model))
        {
            var human = (Human*)model;
            if (human->SlotNeedsUpdateBitfield != 0) return false;
            if (!effects.BonusQueued)
            {
                var changed = false;
                for (byte i = 0; i < entry.Desired.Equipment.Bonus.Length; i++)
                {
                    var before = BonusValue(human, i); var desired = entry.Desired.Equipment.Bonus[i];
                    changed |= QueueEquipment(character, human, new(i, true, before, desired, EquipmentPlan.ArmorItemMask));
                }
                effects.BonusQueued = true;
                if (changed) return false;
            }
            var customize = CustomizeBuffer(human); var decal = DecalBuffer(human);
            if (entry.Desired.Parameters.Parameters.Any(p => p.Apply && p.Id != 10) && customize.IsEmpty || entry.Desired.Parameters.Parameters.Any(p => p.Apply && p.Id == 10) && decal.IsEmpty) return false;
            var values = new AppearanceBufferValues(customize.ToArray(), decal.ToArray(), entry.Desired.Visibility);
            AppearanceParameterBuffer.Apply(entry.Desired.Parameters, values.Customize, values.Decal);
            Write(character, human, values, customize, decal);
        }
        if (entry.Restoring && rebuilds.GetValueOrDefault(entry.Actor.Index) == entry) { rebuilds.Remove(entry.Actor.Index); previews.Remove(entry.Actor.Index); }
        return true;
    }
    private void UpdateRebuildEffects(IFramework _)
    {
        foreach (var (index, effects) in pendingRebuildEffects.ToArray())
        {
            try { if (ApplyRebuildEffects(effects)) pendingRebuildEffects.Remove(index); }
            catch (Exception exception) { pendingRebuildEffects.Remove(index); log.Error(exception, "Could not finish an Weave rebuild."); }
        }
        if (pendingRebuildEffects.Count == 0 && rebuildUpdateSubscribed) { framework.Update -= UpdateRebuildEffects; rebuildUpdateSubscribed = false; }
    }
    private bool RestoreRebuild(NativeActor actor)
    {
        var character = Character(actor); var model = Model(character); var entry = ActiveRebuild(actor, model);
        if (entry is null) return false;
        SubmitRebuild(actor, entry.Original, entry.Original, true, CancellationToken.None); return true;
    }
    private void StopRebuilds()
    {
        if (rebuildUpdateSubscribed) { framework.Update -= UpdateRebuildEffects; rebuildUpdateSubscribed = false; }
        pendingRebuildEffects.Clear(); rebuilds.Clear(); screenRebuilds.Clear();
    }

    private sealed class RebuildTarget(NativeAppearanceService service, NativeActor actor) : IActorRebuildTarget
    {
        public bool HasModel => service.Character(actor)->DrawObject != null;
        public ActorRebuildInputs Read()
        {
            return new NativeRebuildTarget(service.Character(actor)).Read();
        }
        public void Write(ActorRebuildInputs inputs) => new NativeRebuildTarget(service.Character(actor)).Write(inputs);
        public void Disable() => service.Character(actor)->DisableDraw();
        public void Enable() => service.Character(actor)->EnableDraw();
    }
}
