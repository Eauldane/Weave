using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeScreenViews : IDisposable
{
    private sealed record Work(ActorResourceActor Actor, Action Rebuild, Func<bool> Current, CancellationToken Token, long Started, TaskCompletionSource Completion);
    private delegate void RenderCall(nint view, uint frame);
    private delegate nint CharacterCall(nint view);
    private readonly Hook<RenderCall> render;
    private readonly CharacterCall getCharacter;
    private readonly NativeActorRouting actors;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly List<Work> pending = [];
    private readonly object gate = new();
    private bool disposed;

    internal NativeScreenViews(IGameInteropProvider interop, ISigScanner scanner, NativeActorRouting actors, IFramework framework, IPluginLog log)
    {
        this.actors = actors; this.framework = framework; this.log = log;
        getCharacter = Marshal.GetDelegateForFunctionPointer<CharacterCall>(scanner.ScanText(NativeScreenSignatures.GetCharacter));
        render = interop.HookFromSignature<RenderCall>(NativeScreenSignatures.Render, Render);
        try { render.Enable(); framework.Update += Update; }
        catch { render.Dispose(); throw; }
    }
    internal Task Request(ActorResourceActor actor, Action rebuild, CancellationToken token, Func<bool>? current = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this); token.ThrowIfCancellationRequested();
        if (actor.Identity.Index is < 440 or >= 448 || !actors.IsCurrent(actor)) throw new InvalidOperationException("Screen actor is no longer available.");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) pending.Add(new(actor, rebuild, current ?? (() => true), token, Environment.TickCount64, completion));
        return completion.Task;
    }
    private bool Current(Work work) => !disposed && !framework.IsFrameworkUnloading && !work.Token.IsCancellationRequested && actors.IsCurrent(work.Actor) && work.Current();
    internal void CancelPending()
    {
        lock (gate) { foreach (var work in pending) work.Completion.TrySetCanceled(); pending.Clear(); }
    }
    private void Update(IFramework _)
    {
        lock (gate)
            foreach (var work in pending.ToArray())
            {
                try
                {
                    if (!Current(work)) { pending.Remove(work); work.Completion.TrySetCanceled(); }
                    else if (Environment.TickCount64 - work.Started > 60_000)
                    { pending.Remove(work); work.Completion.TrySetException(new TimeoutException("Screen view did not become ready.")); }
                }
                catch (Exception exception) { pending.Remove(work); work.Completion.TrySetException(exception); }
            }
    }
    private void Render(nint address, uint frame)
    {
        var ready = new List<Work>(); var finished = new List<Work>();
        try
        {
            lock (gate)
            {
                if (!framework.IsFrameworkUnloading && framework.IsInFrameworkUpdateThread && pending.Count != 0)
                {
                    var view = (CharaView*)address;
                    var actor = view->State == 6 && view->ClientObjectIndex < 8 && view->ClientObjectId == view->ClientObjectIndex + 40
                        ? (Character*)getCharacter(address) : null;
                    if (NativeScreenViewMemory.Matches(view, actor))
                        foreach (var work in pending.Where(w => w.Actor.Identity.Address == (nint)actor).ToArray())
                        { pending.Remove(work); ready.Add(work); }
                }
            }
            if (ready.Count != 0) NativeScreenViewMemory.Refresh((CharaView*)address, (Character*)ready[0].Actor.Identity.Address, () =>
            {
                foreach (var work in ready)
                {
                    try
                    {
                        if (!Current(work)) { work.Completion.TrySetCanceled(); continue; }
                        using var scope = actors.EnterActor(work.Actor.Identity.Address);
                        if (!Current(work)) { work.Completion.TrySetCanceled(); continue; }
                        work.Rebuild();
                        finished.Add(work);
                    }
                    catch (Exception exception) { work.Completion.TrySetException(exception); log.Error(exception, "Could not refresh a screen view."); }
                }
            });
        }
        finally
        {
            render.OriginalDisposeSafe(address, frame);
            foreach (var work in finished) work.Completion.TrySetResult();
        }
    }
    public void Dispose()
    {
        disposed = true; framework.Update -= Update; render.Dispose();
        CancelPending();
    }
}

