using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Weave.Core;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace Weave;

public sealed partial class NativeResourceService
{
    private readonly ITargetManager animationTargets;
    private bool animationFailed, animationActive;
    internal volatile AnimationLodPolicy AnimationPolicy = new();
    internal NativeAnimationLodHooks? AnimationLods { get; private set; }
    internal string AnimationStatus => !AnimationPolicy.Enabled ? "Off" : animationFailed ? "Unavailable"
        : animationActive ? "Active" : "Paused";

    private unsafe void UpdateDistantAnimations(IFramework update)
    {
        if (disposed || animationFailed) return;
        var policy = AnimationPolicy;
        if (!policy.Enabled && AnimationLods?.Enabled != true) return;
        try
        {
            animationActive = false;
            AnimationLods?.BeginFrame();
            if (!policy.Enabled)
            {
                AnimationLods?.SetEnabled(false);
                return;
            }
            if (!client.IsLoggedIn || client.IsGPosing || client.IsPvP || conditions[ConditionFlag.InCombat]
                || conditions[ConditionFlag.BoundByDuty] || conditions[ConditionFlag.BoundByDuty56]
                || conditions[ConditionFlag.BoundByDuty95] || conditions[ConditionFlag.BetweenAreas]
                || conditions[ConditionFlag.BetweenAreas51] || conditions[ConditionFlag.OccupiedInCutSceneEvent]
                || conditions[ConditionFlag.WatchingCutscene78] || conditions[ConditionFlag.WatchingCutscene]
                || update.UpdateDelta.TotalMilliseconds > 100) return;
            var manager = CameraManager.Instance();
            if (manager == null || (uint)manager->CameraIndex >= manager->Cameras.Length || manager->CurrentCamera == null)
                return;
            AnimationLods ??= new(scanner, log);
            AnimationLods.SetEnabled(true);
            var start = Stopwatch.GetTimestamp();
            var camera = manager->CurrentCamera->Position;
            var target = animationTargets.Target?.Address ?? 0;
            var focus = animationTargets.FocusTarget?.Address ?? 0;
            var soft = animationTargets.SoftTarget?.Address ?? 0;
            animationActive = true;
            foreach (var actor in actors.CurrentActors)
            {
                var (index, _, address, _) = actor.Identity;
                if (index is <= 0 or >= 200 || address == target || address == focus || address == soft
                    || !actors.IsCurrent(actor)) continue;
                var obj = (GameObject*)address;
                if (obj->ObjectKind != ObjectKind.Pc || obj->DrawObject == null || NativeRedrawMemory.Hidden(obj)) continue;
                var pos = obj->Position;
                var x = camera.X - pos.X;
                var y = camera.Y - pos.Y;
                var z = camera.Z - pos.Z;
                var interval = policy.Period(x * x + y * y + z * z);
                if (interval == 1 || redraw.Phase(actor) is { } phase && phase != ActorRedrawPhase.Finished) continue;
                var character = (Character*)obj;
                if (character->InCombat || character->IsWeaponDrawn || character->IsMounted() || character->IsCasting) continue;
                var draw = (CharacterBase*)obj->DrawObject;
                if (obj->DrawObject->Object.ParentObject != null || draw->GetObjectType() != ObjectType.CharacterBase
                    || draw->GetModelType() != CharacterBase.ModelType.Human) continue;
                var root = draw->Skeleton;
                if (root == null || root->Owner != draw || root->PartialSkeletonCount == 0 || root->PartialSkeletons == null) continue;
                AnimationLods.Schedule(index, actor.Generation, (nint)draw, (nint)root, (nint)root->PartialSkeletons, interval);
            }
            AnimationLods.ScanTicks += Stopwatch.GetTimestamp() - start;
            AnimationLods.ScanFrames++;
        }
        catch (Exception exception)
        {
            animationFailed = true;
            AnimationLods?.Dispose();
            AnimationLods = null;
            log.Warning(exception, "Could not reduce distant player animations. Using native updates.");
        }
    }
}
