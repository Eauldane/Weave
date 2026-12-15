using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativePapHooks : IDisposable
{
    private delegate int Rewrite(byte* path, int length);
    private delegate nint Resident(nint data, nint output, uint model, uint variant);
    private delegate nint WeaponResident(nint data, nint output, uint model, uint variant, uint mainhand, uint offhand);
    private delegate nint Motion(nint data, nint output, int kind, uint model, nint extra, nint filter);
    private delegate nint Motion2(nint data, nint output, int kind, uint model, nint filter);
    private delegate nint Migratory(nint data, uint model, uint variant, uint first, uint second, int kind, byte* name, uint category);
    private readonly ResourceRequestRouter router;
    private readonly NativeActorRouting actors;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ActorResourceCapture capture;
    private readonly Action<nint> observeRead;
    private readonly List<IDisposable> wrappers = [];
    private readonly List<Action> enable = [];
    private readonly List<AsmHook> inline = [];
    private readonly ThreadLocal<Frame?> frame = new();
    private readonly Rewrite rewrite;
    private readonly Func<string, (NativeFileRoute? Route, Action<nint>? Acquired)> resolve;
    private readonly object gate = new();
    private int active;
    private bool stopping, disposed, polling;

    private sealed class Frame : IDisposable
    {
        private readonly NativePapHooks owner;
        private readonly Frame? previous;
        internal readonly InlineResourceInvocation Invocation;
        private bool disposed;
        internal Frame(NativePapHooks owner)
        {
            this.owner = owner; lock (owner.gate) owner.active++;
            previous = owner.frame.Value; Invocation = new(owner.router.Lifetimes); owner.frame.Value = this;
        }
        public void Dispose()
        {
            if (disposed) return; disposed = true;
            owner.frame.Value = previous;
            try { Invocation.Dispose(); } finally { lock (owner.gate) owner.active--; }
        }
    }
    internal NativePapHooks(IGameInteropProvider interop, ISigScanner scanner, ResourceRequestRouter router, NativeActorRouting actors, IFramework framework, IPluginLog log, ActorResourceCapture capture, Action<nint> observeRead)
    {
        this.router = router; this.actors = actors; this.framework = framework; this.log = log; rewrite = RewritePath; resolve = Resolve;
        this.capture = capture; this.observeRead = observeRead;
        try
        {
            using var discovery = new NativePapDiscovery(scanner.Module.FileName);
            var functions = NativePapSites.All.Select(plan =>
            {
                var address = scanner.ScanText(plan.Signature);
                return (Plan: plan, Address: address, Sites: discovery.Find(checked((int)(address - scanner.Module.BaseAddress))));
            }).ToArray();
            foreach (var (plan, address, _) in functions) AddWrapper(interop, plan.Kind, address);
            var bytes = NativePapCode.Build(Marshal.GetFunctionPointerForDelegate(rewrite));
            foreach (var (plan, address, sites) in functions)
                foreach (var offset in sites) inline.Add(new(address + offset, bytes, $"Weave.PAP.{plan.Kind}.{offset:X}", AsmHookBehaviour.ExecuteFirst));
            foreach (var start in enable) start();
            foreach (var hook in inline) hook.Enable();
        }
        catch { Dispose(); throw; }
    }
    private (NativeFileRoute? Route, Action<nint>? Acquired) Resolve(string path)
    {
        using var scope = router.EnterRequest(path, 0x706170, 4, actors.IsCurrent);
        var route = router.Resolve(path, 0x706170);
        if (route is null) return (null, null);
        if (router.CurrentActor is not { } actor || router.Current is not { } snapshot) return (route, observeRead);
        return (route, handle =>
        {
            observeRead(handle);
            capture.Observe(actor, snapshot, path, route, handle, 0, transient: true, document: false);
        });
    }
    private int RewritePath(byte* path, int length)
    {
        if (Volatile.Read(ref stopping) || frame.Value is not { } current) return length;
        try { return NativePapPath.Rewrite(path, length, router, current.Invocation, resolve); }
        catch (Exception error) { log.Error(error, "Could not prepare a PAP resource path."); return length; }
    }
    private void Observe(Frame current, nint output, bool vector)
    {
        try { if (vector) NativePapResults.ObserveVector(current.Invocation, output); else NativePapResults.Observe(current.Invocation, output); }
        catch (Exception error) { log.Error(error, "Could not observe a PAP acquisition result."); }
    }
    private Hook<T> Add<T>(Hook<T> hook) where T : Delegate { wrappers.Add(hook); enable.Add(hook.Enable); return hook; }
    private void AddWrapper(IGameInteropProvider interop, NativePapKind kind, nint address)
    {
        switch (kind)
        {
            case NativePapKind.Resident:
            case NativePapKind.Initial:
            {
                Hook<Resident>? hook = null;
                hook = Add(interop.HookFromAddress<Resident>(address, (data, output, model, variant) =>
                {
                    using var current = new Frame(this); var result = hook!.OriginalDisposeSafe(data, output, model, variant);
                    if (result == output) Observe(current, output, true); return result;
                })); break;
            }
            case NativePapKind.WeaponResident:
            {
                Hook<WeaponResident>? hook = null;
                hook = Add(interop.HookFromAddress<WeaponResident>(address, (data, output, model, variant, main, off) =>
                {
                    using var current = new Frame(this); var result = hook!.OriginalDisposeSafe(data, output, model, variant, main, off);
                    if (result == output) Observe(current, output, true); return result;
                })); break;
            }
            case NativePapKind.Motion:
            {
                Hook<Motion>? hook = null;
                hook = Add(interop.HookFromAddress<Motion>(address, (data, output, type, model, extra, filter) =>
                {
                    using var current = new Frame(this); var result = hook!.OriginalDisposeSafe(data, output, type, model, extra, filter);
                    Observe(current, output, true); return result;
                })); break;
            }
            case NativePapKind.Motion2:
            {
                Hook<Motion2>? hook = null;
                hook = Add(interop.HookFromAddress<Motion2>(address, (data, output, type, model, filter) =>
                {
                    using var current = new Frame(this); var result = hook!.OriginalDisposeSafe(data, output, type, model, filter);
                    Observe(current, output, true); return result;
                })); break;
            }
            case NativePapKind.Migratory:
            {
                Hook<Migratory>? hook = null;
                hook = Add(interop.HookFromAddress<Migratory>(address, (data, model, variant, first, second, type, name, category) =>
                {
                    using var current = new Frame(this); var result = hook!.OriginalDisposeSafe(data, model, variant, first, second, type, name, category);
                    Observe(current, result, false); return result;
                })); break;
            }
            default: throw new NotSupportedException("Unknown PAP loader.");
        }
    }
    internal void StopRedirecting() => Volatile.Write(ref stopping, true);

    internal bool TryStop()
    {
        lock (gate)
        {
            StopRedirecting();
            if (disposed) return true;
            if (active != 0) return false;
            for (var index = inline.Count - 1; index >= 0; index--) inline[index].Dispose();
            for (var index = wrappers.Count - 1; index >= 0; index--) wrappers[index].Dispose();
            inline.Clear(); wrappers.Clear(); enable.Clear(); disposed = true; return true;
        }
    }
    private void PollStop(IFramework _)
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
