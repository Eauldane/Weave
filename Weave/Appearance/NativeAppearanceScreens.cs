using Weave.Appearance.Core;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace Weave.Appearance;

public sealed partial class NativeAppearanceService
{
    public static unsafe int? CurrentGearset()
    {
        var module = RaptureGearsetModule.Instance();
        if (module == null || module->CurrentGearsetIndex is < 0 or >= 100) return null;
        var entry = module->GetGearset(module->CurrentGearsetIndex);
        return entry != null && entry->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists) ? module->CurrentGearsetIndex : null;
    }
    public async Task ApplyAutomatic(NativeActor actor, DesignApplication patch, bool respectManual, CancellationToken token)
    {
        var pending = await framework.RunOnFrameworkThread<Task>(() =>
        {
            ApplyAutomaticCore(actor, patch, respectManual, token);
            return screenRebuilds.GetValueOrDefault(actor.Generation).Completion ?? Task.CompletedTask;
        });
        await pending;
    }

    public bool TryApplyLocalGearset(NativeActor actor, DesignApplication patch, bool respectManual, CancellationToken token)
    {
        CheckAppearanceFramework();
        if (actor.Index != 0 || !IsCurrent(actor)) throw new InvalidOperationException("The local player is unavailable.");
        return ApplyAutomaticCore(actor, patch, respectManual, token, allowRebuild: false);
    }

    public bool TryReleaseLocalGearset(NativeActor actor, bool restore, CancellationToken token)
    {
        CheckAppearanceFramework();
        if (actor.Index != 0 || !IsCurrent(actor)) throw new InvalidOperationException("The local player is unavailable.");
        return ReleaseAutomaticCore(actor, token, restore, allowRebuild: false);
    }
    public async Task ReleaseAutomatic(NativeActor actor, CancellationToken token, bool restore = true)
    {
        var pending = await framework.RunOnFrameworkThread<Task>(() =>
        {
            ReleaseAutomaticCore(actor, token, restore);
            return screenRebuilds.GetValueOrDefault(actor.Generation).Completion ?? Task.CompletedTask;
        });
        await pending;
    }
    public async Task Rebuild(NativeActor actor, AppearanceState state, CancellationToken token, bool applyModel = true)
    {
        var pending = await framework.RunOnFrameworkThread<Task>(() =>
        {
            RebuildCore(actor, state, token, applyModel);
            return screenRebuilds.GetValueOrDefault(actor.Generation).Completion ?? Task.CompletedTask;
        });
        await pending;
    }
    public async Task ApplyDesign(NativeActor actor, DesignApplication application, CancellationToken token)
    {
        var pending = await framework.RunOnFrameworkThread<Task>(() =>
        {
            RebuildCore(actor, application.State, token, application.ApplyModel, application.Policies.ForceRedraw, application.ResetMaterials);
            return screenRebuilds.GetValueOrDefault(actor.Generation).Completion ?? Task.CompletedTask;
        });
        await pending;
    }
    public async Task Preview(NativeActor actor, AppearanceState state, CancellationToken token, bool applyModel = true)
    {
        var pending = await framework.RunOnFrameworkThread<Task>(() =>
        {
            PreviewCore(actor, state, token, applyModel);
            return screenRebuilds.GetValueOrDefault(actor.Generation).Completion ?? Task.CompletedTask;
        });
        await pending;
    }
    private async Task ObserveScreenRebuild(NativeActor actor, long version, Task pending)
    {
        try { await pending; }
        catch (Exception exception)
        {
            await framework.RunOnFrameworkThread(() =>
            {
                if (screenRebuilds.GetValueOrDefault(actor.Generation).Version != version) return;
                replayStatus[actor.Generation] = "Screen refresh failed";
                if (replay.Find(actor.Address) is { } lifetime && lifetime.Generation == actor.Generation)
                    replay.Select(lifetime)?.Value.Receipt?.Fail(exception);
                log.Error(exception, "Could not finish a screen appearance rebuild.");
            });
        }
        finally
        {
            await framework.RunOnFrameworkThread(() =>
            {
                if (screenRebuilds.GetValueOrDefault(actor.Generation).Version == version) screenRebuilds.Remove(actor.Generation);
            });
        }
    }
}
