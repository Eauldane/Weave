using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Create = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.Delegates.Create;
using Weapon = FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer.Delegates.LoadWeapon;

namespace Weave;

internal sealed unsafe class NativeActorHooks : IDisposable
{
    private delegate void ActorCall(nint actor);
    private delegate byte Visor(nint model, ushort set, byte state);
    private delegate void Scaling(nint model, byte mode);
    private delegate byte Customize(nint model, void* data, byte skipEquipment);
    private delegate float Height(ModelContainer* container);
    private delegate byte Attachment1(nint data, uint slot, nint opaque, nint model);
    private delegate byte Attachment2(nint data, uint slot, nint opaque, nint model, uint extra);
    private readonly List<IDisposable> hooks = [];
    private readonly List<Action> activate = [];
    private readonly NativeActorRouting actors;
    private Hook<ActorCall>? enable, destroyModel, destroyActor;
    private Hook<Create>? create;
    private Hook<Weapon>? weapon;
    private Hook<Visor>? visor;
    private Hook<Scaling>? scaling;
    private Hook<Customize>? customize;
    private Hook<Height>? height;
    private Hook<Attachment1>? attachment1;
    private Hook<Attachment2>? attachment2;

    internal NativeActorHooks(IGameInteropProvider interop, nint humanTable, NativeActorRouting actors)
    {
        this.actors = actors;
        try
        {
            enable = Add(interop.HookFromSignature<ActorCall>(NativeActorSignatures.EnableDraw, Enable));
            create = Add(interop.HookFromSignature<Create>(NativeActorSignatures.CreateModel, CreateModel));
            destroyModel = Add(interop.HookFromSignature<ActorCall>(NativeActorSignatures.DestroyModel, DestroyModel));
            destroyActor = Add(interop.HookFromSignature<ActorCall>(NativeActorSignatures.DestroyActor, DestroyActor));
            weapon = Add(interop.HookFromSignature<Weapon>(NativeActorSignatures.LoadWeapon, LoadWeapon));
            visor = Add(interop.HookFromSignature<Visor>(NativeActorSignatures.SetupVisor, SetupVisor));
            scaling = Add(interop.HookFromSignature<Scaling>(NativeActorSignatures.SetupScaling, SetupScaling));
            customize = Add(interop.HookFromSignature<Customize>(NativeActorSignatures.ChangeCustomize, ChangeCustomize));
            height = Add(interop.HookFromSignature<Height>(NativeActorSignatures.CalculateHeight, CalculateHeight));
            attachment1 = Add(interop.HookFromSignature<Attachment1>(NativeActorSignatures.Attachment1, Attach1));
            attachment2 = Add(interop.HookFromSignature<Attachment2>(NativeActorSignatures.Attachment2, Attach2));
            Hook<ActorCall>? update = null;
            update = Add(interop.HookFromSignature<ActorCall>(NativeActorSignatures.UpdateModel, model => { using var scope = actors.EnterModel(model); update!.OriginalDisposeSafe(model); }));
            foreach (var slot in new[] { 4, 59 })
            {
                Hook<ActorCall>? hook = null;
                hook = Add(interop.HookFromAddress<ActorCall>(((nint*)humanTable)[slot], model => { using var scope = actors.EnterModel(model); hook!.OriginalDisposeSafe(model); }));
            }
            foreach (var enableHook in activate) enableHook();
        }
        catch { Dispose(); throw; }
    }
    private Hook<T> Add<T>(Hook<T> hook) where T : Delegate { hooks.Add(hook); activate.Add(hook.Enable); return hook; }
    private void Enable(nint actor)
    {
        var selection = actors.ForActor(actor); using var scope = actors.Enter(selection);
        enable!.OriginalDisposeSafe(actor);
        if (selection.Actor is { } owner) actors.BindTree(owner);
    }
    private CharacterBase* CreateModel(uint model, CustomizeData* data, EquipmentModelId* equipment, byte usage)
    {
        using var creation = actors.EnterCreation();
        var result = create!.OriginalDisposeSafe(model, data, equipment, usage); actors.Created((nint)result); return result;
    }
    private void DestroyModel(nint model)
    {
        using var destruction = actors.Registry.BeginModelDestruction(model);
        destroyModel!.OriginalDisposeSafe(model);
    }
    private void DestroyActor(nint actor) { actors.ForgetActor(actor); destroyActor!.OriginalDisposeSafe(actor); }
    private void LoadWeapon(DrawDataContainer* drawData, DrawDataContainer.WeaponSlot slot, WeaponModelId value, byte redraw, byte fifth, byte skip, byte seventh, bool alternate)
    {
        var selection = actors.ForActor((nint)drawData->OwnerObject); using var scope = actors.Enter(selection);
        weapon!.OriginalDisposeSafe(drawData, slot, value, redraw, fifth, skip, seventh, alternate);
        if (selection.Actor is { } actor) actors.BindTree(actor);
    }
    private byte SetupVisor(nint model, ushort set, byte state)
    {
        using var scope = actors.EnterModel(model); return visor!.OriginalDisposeSafe(model, set, state);
    }
    private void SetupScaling(nint model, byte mode)
    {
        using var scope = actors.EnterModel(model); scaling!.OriginalDisposeSafe(model, mode);
    }
    private byte ChangeCustomize(nint model, void* data, byte skipEquipment)
    {
        using var scope = actors.EnterModel(model); return customize!.OriginalDisposeSafe(model, data, skipEquipment);
    }
    private float CalculateHeight(ModelContainer* container)
    {
        using var scope = actors.EnterActor((nint)container->OwnerObject); return height!.OriginalDisposeSafe(container);
    }
    private byte Attach1(nint data, uint slot, nint opaque, nint model)
    {
        using var scope = actors.EnterModel(model); return attachment1!.OriginalDisposeSafe(data, slot, opaque, model);
    }
    private byte Attach2(nint data, uint slot, nint opaque, nint model, uint extra)
    {
        using var scope = actors.EnterModel(model); return attachment2!.OriginalDisposeSafe(data, slot, opaque, model, extra);
    }
    public void Dispose() { for (var i = hooks.Count - 1; i >= 0; i--) hooks[i].Dispose(); hooks.Clear(); activate.Clear(); }
}
