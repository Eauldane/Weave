using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Weave.Core;
using TimelineResources = FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base.SchedulerTimeline.Delegates.LoadTimelineResources;

namespace Weave;

internal sealed unsafe class NativeAnimationHooks : IDisposable
{
    private delegate nint ModelAnimation(nint model);
    private delegate void ActionLoad(TimelineContainer* container);
    private delegate void PapLoad(nint state, int kind, nint name, int variant);
    private delegate nint CharacterSound(VfxContainer* container, int sound, int second, nint target, ulong release, int weapon, int category, ulong last);
    private delegate void Footstep(nint actor, int sound, uint flags);
    private delegate byte ClipResources(nint clip);
    private readonly List<IDisposable> hooks = [];
    private readonly List<Action> enable = [];
    private readonly IFramework framework;
    private readonly object gate = new();
    private int activeCalls;
    private bool disposed, polling;

    private readonly ref struct AnimationCall
    {
        private readonly NativeAnimationHooks owner;
        internal AnimationCall(NativeAnimationHooks owner) { this.owner = owner; lock (owner.gate) owner.activeCalls++; }
        public void Dispose() { lock (owner.gate) owner.activeCalls--; }
    }

    internal NativeAnimationHooks(IGameInteropProvider interop, ISigScanner scanner, NativeActorRouting actors, ICondition conditions, TimelineCachePolicy timelineCache, IFramework framework)
    {
        this.framework = framework;
        try
        {
            Func<nint, IDisposable?> enterModel = actors.EnterModel;
            Func<nint, IDisposable?> enterAnimation = address => actors.Enter(actors.ForAnimation(address));
            var scheduleTimeline = (delegate* unmanaged<nint, nint>)scanner.ScanText(NativeAnimationSignatures.ScheduleTimeline);
            Hook<NativeMountAnimation>? mount = null;
            mount = Add(interop.HookFromSignature<NativeMountAnimation>(NativeAnimationSignatures.MountAnimation, (address, first, second, third) =>
            {
                using var call = new AnimationCall(this);
                NativeTransientAnimation.Mount(address, first, second, third, mount!.OriginalDisposeSafe, enterModel);
            }));
            Hook<NativeParasolAnimation>? parasol = null;
            parasol = Add(interop.HookFromSignature<NativeParasolAnimation>(NativeAnimationSignatures.ParasolAnimation, (address, value) =>
            {
                using var call = new AnimationCall(this);
                NativeTransientAnimation.Parasol(address, value, parasol!.OriginalDisposeSafe, enterModel);
            }));
            Hook<NativeDismountAnimation>? dismount = null;
            dismount = Add(interop.HookFromSignature<NativeDismountAnimation>(NativeAnimationSignatures.Dismount, (container, data) =>
            {
                using var call = new AnimationCall(this);
                NativeTransientAnimation.Dismount(container, data, dismount!.OriginalDisposeSafe, enterAnimation);
            }));
            Hook<NativeScheduleClipUpdate>? schedule = null;
            schedule = Add(interop.HookFromSignature<NativeScheduleClipUpdate>(NativeAnimationSignatures.ScheduleClipUpdate, scheduler =>
            {
                using var call = new AnimationCall(this);
                NativeTransientAnimation.Schedule(scheduler, actors.ScheduleOwner(scheduler, scheduleTimeline), schedule!.OriginalDisposeSafe, enterAnimation);
            }));
            var queries = new NativeClipQueries(
                (delegate* unmanaged<nint, byte>)scanner.ScanText(NativeAnimationSignatures.ClipCanUseSource),
                (delegate* unmanaged<nint, int, int>)scanner.ScanText(NativeAnimationSignatures.ClipSourceIndex),
                (delegate* unmanaged<nint, nint>)scanner.ScanText(NativeAnimationSignatures.ClipTarget));
            Hook<ClipResources>? clipResources = null;
            clipResources = Add(interop.HookFromSignature<ClipResources>(NativeAnimationSignatures.ClipResources, clip =>
            {
                using var call = new AnimationCall(this);
                var owner = actors.ClipOwner(clip, queries);
                if (owner == 0) return clipResources!.OriginalDisposeSafe(clip);
                using var scope = enterAnimation(owner); return clipResources!.OriginalDisposeSafe(clip);
            }));
            Hook<ModelAnimation>? model = null;
            model = Add(interop.HookFromSignature<ModelAnimation>(NativeAnimationSignatures.ModelAnimation, address =>
            {
                using var call = new AnimationCall(this);
                using var scope = actors.EnterModel(address); return model!.OriginalDisposeSafe(address);
            }));
            Hook<NativeTimelineLookup>? cached = null;
            cached = Add(interop.HookFromSignature<NativeTimelineLookup>(NativeAnimationSignatures.CachedTimeline, (scheduler, data, mode) =>
            {
                using var call = new AnimationCall(this);
                return NativeTimelineCache.Find(timelineCache, scheduler, data, mode,
                    cached!.OriginalDisposeSafe);
            }));
            Hook<NativeTimelineLoad>? tmb = null;
            tmb = Add(interop.HookFromSignature<NativeTimelineLoad>(NativeAnimationSignatures.LoadActionTmb, (scheduler, data, extra, first, second, mode) =>
            {
                using var call = new AnimationCall(this);
                return NativeTimelineCache.Load(timelineCache, scheduler, data, extra, first, second, mode,
                    tmb!.OriginalDisposeSafe);
            }));
            Hook<TimelineResources>? timeline = null;
            timeline = Add(interop.HookFromSignature<TimelineResources>(NativeAnimationSignatures.TimelineResources, address =>
            {
                using var call = new AnimationCall(this);
                if (conditions[ConditionFlag.OccupiedInCutSceneEvent] || conditions[ConditionFlag.WatchingCutscene78]) return timeline!.OriginalDisposeSafe(address);
                using var scope = actors.Enter(actors.ForIndex(NativeAnimationMemory.TimelineIndex((nint)address)));
                return timeline!.OriginalDisposeSafe(address);
            }));
            Hook<ActionLoad>? action = null;
            action = Add(interop.HookFromSignature<ActionLoad>(NativeAnimationSignatures.ActionLoad, container =>
            {
                using var call = new AnimationCall(this);
                using var scope = enterAnimation(NativeAnimationMemory.ActionOwner(container)); action!.OriginalDisposeSafe(container);
            }));
            Hook<PapLoad>? pap = null;
            pap = Add(interop.HookFromSignature<PapLoad>(NativeAnimationSignatures.PapLoad, (state, kind, name, variant) =>
            {
                using var call = new AnimationCall(this);
                using var scope = actors.Enter(actors.ForPapState(state)); pap!.OriginalDisposeSafe(state, kind, name, variant);
            }));
            Hook<CharacterSound>? sound = null;
            sound = Add(interop.HookFromSignature<CharacterSound>(NativeAnimationSignatures.CharacterSound, (container, id, second, target, release, weapon, category, last) =>
            {
                using var call = new AnimationCall(this);
                using var scope = actors.EnterActor(NativeAnimationMemory.SoundOwner(container));
                return sound!.OriginalDisposeSafe(container, id, second, target, release, weapon, category, last);
            }));
            Hook<Footstep>? footstep = null;
            footstep = Add(interop.HookFromSignature<Footstep>(NativeAnimationSignatures.Footstep, (actor, id, flags) =>
            {
                using var call = new AnimationCall(this);
                using var scope = actors.EnterActor(actor); footstep!.OriginalDisposeSafe(actor, id, flags);
            }));
            foreach (var activate in enable) activate();
        }
        catch { Dispose(); throw; }
    }
    private Hook<T> Add<T>(Hook<T> hook) where T : Delegate { hooks.Add(hook); enable.Add(hook.Enable); return hook; }
    internal bool TryStop()
    {
        lock (gate)
        {
            if (disposed) return true;
            if (activeCalls != 0) return false;
            for (var i = hooks.Count - 1; i >= 0; i--) hooks[i].Dispose(); hooks.Clear(); enable.Clear(); disposed = true; return true;
        }
    }
    private void PollStop(IFramework update)
    {
        if (!TryStop()) return;
        framework.Update -= PollStop; polling = false;
    }
    public void Dispose()
    {
        if (TryStop() || polling) return;
        polling = true; framework.Update += PollStop;
    }
}
