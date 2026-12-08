using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativePathHooks : IDisposable
{
    private delegate nint PerSlot(nint model, nint buffer, nint size, uint slot);
    private delegate nint Named(nint model, nint buffer, nint size, uint slot, nint name);
    private delegate nint Timeline(nint model, nint buffer, nint size, nint name);
    private delegate nint Motion(nint model, nint buffer, nint size, uint slot, uint id);
    private delegate nint Single(nint model, nint buffer, nint size);
    private delegate nint Skeleton(nint model, int type, nint output);
    private readonly List<IDisposable> hooks = [];
    private readonly List<Action> enable = [];
    private readonly HashSet<nint> addresses = [];
    private readonly NativeActorRouting actors;
    private readonly ResourceRequestRouter router;
    internal nint HumanTable { get; }

    internal NativePathHooks(IGameInteropProvider interop, ISigScanner scanner, NativeActorRouting actors, ResourceRequestRouter router)
    {
        this.actors = actors; this.router = router;
        try
        {
            HumanTable = scanner.GetStaticAddressFromSig(NativeActorSignatures.HumanTable);
            var tables = new[] { HumanTable, scanner.GetStaticAddressFromSig(NativeActorSignatures.WeaponTable),
                scanner.GetStaticAddressFromSig(NativeActorSignatures.DemiHumanTable), scanner.GetStaticAddressFromSig(NativeActorSignatures.MonsterTable) };
            foreach (var table in tables)
            {
                foreach (var (slot, type) in new (int, uint)[] { (76, 0x736B6C62), (77, 0x6D646C), (78, 0x736B70), (79, 0x70687962), (80, 0x6B6462),
                    (82, 0x626E6D62), (89, 0x696D63), (91, 0x6D74726C), (92, 0x746578) })
                {
                    var address = ((nint*)table)[slot]; if (!addresses.Add(address)) continue;
                    Hook<PerSlot>? hook = null;
                    hook = Add(interop.HookFromAddress<PerSlot>(address, (model, buffer, size, index) =>
                    {
                        var selection = actors.ForModel(model); using var scope = actors.Enter(selection);
                        return Record(hook!.OriginalDisposeSafe(model, buffer, size, index), type, selection);
                    }));
                }
                foreach (var (slot, type) in new (int, uint)[] { (84, 0x706170), (90, 0x6D74726C), (93, 0x61766678) })
                {
                    var address = ((nint*)table)[slot]; if (!addresses.Add(address)) continue;
                    Hook<Named>? hook = null;
                    hook = Add(interop.HookFromAddress<Named>(address, (model, buffer, size, index, name) =>
                    {
                        var selection = actors.ForModel(model); using var scope = actors.Enter(selection);
                        return Record(hook!.OriginalDisposeSafe(model, buffer, size, index, name), type, selection);
                    }));
                }
                var timeline = ((nint*)table)[85];
                if (addresses.Add(timeline))
                {
                    Hook<Timeline>? hook = null;
                    hook = Add(interop.HookFromAddress<Timeline>(timeline, (model, buffer, size, name) =>
                    {
                        var selection = actors.ForModel(model); using var scope = actors.Enter(selection);
                        return Record(hook!.OriginalDisposeSafe(model, buffer, size, name), 0x746D62, selection);
                    }));
                }
                var motion = ((nint*)table)[87];
                if (addresses.Add(motion))
                {
                    Hook<Motion>? hook = null;
                    hook = Add(interop.HookFromAddress<Motion>(motion, (model, buffer, size, index, id) =>
                    {
                        var selection = actors.ForModel(model); using var scope = actors.Enter(selection);
                        return Record(hook!.OriginalDisposeSafe(model, buffer, size, index, id), 0x706170, selection);
                    }));
                }
                var single = ((nint*)table)[94];
                if (addresses.Add(single))
                {
                    Hook<Single>? hook = null;
                    hook = Add(interop.HookFromAddress<Single>(single, (model, buffer, size) =>
                    {
                        var selection = actors.ForModel(model); using var scope = actors.Enter(selection);
                        return Record(hook!.OriginalDisposeSafe(model, buffer, size), 0x656964, selection);
                    }));
                }
            }
            foreach (var slot in new[] { 81, 83 })
            {
                Hook<Skeleton>? hook = null;
                hook = Add(interop.HookFromAddress<Skeleton>(((nint*)HumanTable)[slot], (model, type, output) =>
                {
                    using var scope = actors.EnterModel(model); return hook!.OriginalDisposeSafe(model, type, output);
                }));
            }
            foreach (var activate in enable) activate();
        }
        catch { Dispose(); throw; }
    }
    private Hook<T> Add<T>(Hook<T> hook) where T : Delegate { hooks.Add(hook); enable.Add(hook.Enable); return hook; }
    private nint Record(nint path, uint type, ActorResourceSelection selection)
    {
        router.RecordPath(path == 0 ? null : Marshal.PtrToStringUTF8(path), type, selection);
        return path;
    }
    public void Dispose() { for (var i = hooks.Count - 1; i >= 0; i--) hooks[i].Dispose(); hooks.Clear(); enable.Clear(); }
}
