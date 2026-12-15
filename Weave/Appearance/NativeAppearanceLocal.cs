using System.Collections.Immutable;
using Weave.Appearance.Core;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private AppearanceActor? localSessionActor;
    private ulong localSessionContentId;
    private AppearanceReplayIntent localSessionIntent = AppearanceReplayIntent.Empty;
    private AppearanceAutomationState? localSessionAutomatic;
    private EquipmentSnapshot? localGameEquipment;
    private bool localSessionRefresh;

    internal long? LocalSessionGeneration => localSessionActor?.Generation;

    internal void SaveForReload(string? ruleKey, bool restoreOnExit, ImmutableArray<DesignModSettings> manual,
        ImmutableArray<DesignModSettings> automatic)
    {
        if (framework.IsFrameworkUnloading || !clientState.IsLoggedIn)
        {
            AppearanceReload.Clear();
            return;
        }
        if (localSessionActor is not { } actor) return;
        var automation = automaticStates.GetValueOrDefault(actor.Generation)?.State;
        new AppearanceReload(localSessionContentId, appearanceLeases.Local(actor), localGameEquipment,
            automation, ruleKey, restoreOnExit, manual, automatic).Save();
    }

    internal (NativeActor Actor, AppearanceReload Saved)? RestoreAfterReload()
    {
        if (!clientState.IsLoggedIn)
        {
            AppearanceReload.Clear();
            return null;
        }
        if (objects.LocalPlayer is not { ObjectIndex: 0 } player) return null;
        var actor = Handle(player);
        var contentId = Character(actor)->ContentId;
        if (contentId == 0) return null;
        var saved = AppearanceReload.Take(contentId);
        var lifetime = Lifetime(actor);
        if (saved is null || appearanceLeases.LocalVersion(lifetime) != 0) return null;
        appearanceLeases.SetLocal(lifetime, saved.Intent);
        if (saved.Automation is { } automatic) automaticStates[actor.Generation] = new(lifetime, automatic);
        RememberLocalAppearance(actor);
        localGameEquipment = saved.GameEquipment;
        localSessionRefresh = saved.Intent.HasSelections;
        return (actor, saved);
    }

    private void RememberLocalAppearance(NativeActor actor)
    {
        if (actor.Index != 0 || !IsCurrent(actor)) return;
        var character = (Character*)actor.Address;
        if (character->ContentId == 0) return;
        if (localSessionContentId != character->ContentId)
        {
            localGameEquipment = null; localSessionAutomatic = null; localSessionRefresh = false;
        }
        localSessionContentId = character->ContentId;
        localSessionActor = Lifetime(actor);
        localSessionIntent = appearanceLeases.Local(localSessionActor);
        localSessionAutomatic = automaticStates.GetValueOrDefault(actor.Generation)?.State;
        localGameEquipment ??= ReadLocalGameEquipment(character);
    }

    private EquipmentSnapshot ReadLocalGameEquipment(Character* character)
    {
        var slots = ImmutableArray.CreateBuilder<ulong>(AppearanceModelEncoding.SlotCount);
        for (var i = 0; i < AppearanceModelEncoding.WeaponCount; i++) slots.Add(character->DrawData.WeaponData[i].ModelId.Value);
        for (var i = 0; i < AppearanceModelEncoding.ArmorCount; i++) slots.Add(character->DrawData.EquipmentModelIds[i].Value);
        var bonus = ImmutableArray.CreateBuilder<ulong>(AppearanceModelEncoding.BonusCount);
        for (var i = 0; i < AppearanceModelEncoding.BonusCount; i++)
            bonus.Add(items.TryGetGlasses(character->DrawData.GlassesIds[i], out var model) ? EquipmentPlan.ItemBits(model, false) : 0);
        return new(slots.MoveToImmutable(), bonus.MoveToImmutable(), (ushort)(character->DrawData.FreeCompanyCrestBitfield << 1),
            character->DrawData.WeaponData[0].ModelId.Value, character->DrawData.WeaponData[1].ModelId.Value, false);
    }

    private void LocalTerritoryChanged(uint territory)
    {
        localGameEquipment = null; localSessionRefresh = localSessionIntent.HasSelections;
    }

    private void RefreshLocalAppearance(bool gearset = false)
    {
        if (localSessionActor is { } previous)
        {
            localSessionIntent = appearanceLeases.Local(previous);
            localSessionAutomatic = automaticStates.GetValueOrDefault(previous.Generation)?.State;
        }
        if (!clientState.IsLoggedIn)
        {
            localSessionActor = null; localSessionContentId = 0;
            localSessionIntent = AppearanceReplayIntent.Empty; localSessionAutomatic = null;
            localGameEquipment = null; localSessionRefresh = false; return;
        }
        if (objects.LocalPlayer is not { ObjectIndex: 0 } player) return;
        var actor = Handle(player); var character = (Character*)actor.Address;
        if (character->ContentId == 0) return;
        if (localSessionContentId != character->ContentId) RememberLocalAppearance(actor);
        else if (localSessionActor != Lifetime(actor))
        {
            localSessionActor = Lifetime(actor);
            appearanceLeases.SetLocal(localSessionActor, localSessionIntent);
            if (localSessionAutomatic is { } restoredAutomatic) automaticStates[actor.Generation] = new(localSessionActor, restoredAutomatic);
            localGameEquipment = null; localSessionRefresh = localSessionIntent.HasSelections;
        }
        if (conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51])
        {
            localGameEquipment = null; localSessionRefresh = localSessionIntent.HasSelections; return;
        }
        if (conditions[ConditionFlag.OccupiedInCutSceneEvent] || GameTransformed(character)
            || PendingScreen(actor.Generation)) return;
        var ready = NativeAppearanceMemory.Ready(character);
        if (!ready && !gearset) return;
        var equipment = ReadLocalGameEquipment(character);
        var gameChanged = localGameEquipment is { } game && (!game.Slots.SequenceEqual(equipment.Slots) || !game.Bonus.SequenceEqual(equipment.Bonus));
        var desired = gameChanged ? localSessionIntent.FollowGameEquipment(localGameEquipment!, equipment) : localSessionIntent;
        var changed = !ReferenceEquals(desired, localSessionIntent);
        if (gameChanged && automaticStates.TryGetValue(actor.Generation, out var automatic))
            automaticStates[actor.Generation] = automatic with { State = automatic.State.FollowGameEquipment(localGameEquipment!, equipment) };
        if (changed)
        {
            appearanceLeases.SetLocal(Lifetime(actor), desired);
            localSessionRefresh = true;
        }
        localSessionIntent = desired; localGameEquipment = equipment;
        if (!ready) return;
        if (localSessionRefresh)
        {
            try
            {
                if (appearanceLeases.Temporary(Lifetime(actor)) is not null || InheritedTemporary(Lifetime(actor)))
                    appearanceLeases.SetLocal(Lifetime(actor), desired);
                else
                {
                    CheckRebuildActor(actor);
                    var sources = items.Freeze(desired.State);
                    var baseline = LeaseBaseline(actor, sources);
                    var frame = desired.Plan(baseline, sources, sources);
                    var selection = Retain(actor, new(desired, sources) { LocalIntent = desired });
                    SubmitRebuild(actor, baseline, frame, false, CancellationToken.None);
                    QueueRetainedRebuild(actor, selection, frame);
                    localAppearanceChanges.Add(actor.Generation);
                }
            }
            catch (AppearanceBusyException) { return; }
            catch (Exception exception)
            {
                log.Error(exception, "Could not refresh the local Weave appearance.");
                replayStatus[actor.Generation] = "Replay failed";
                localGameEquipment = equipment; localSessionRefresh = false; return;
            }
        }
        localSessionRefresh = false;
    }
}
