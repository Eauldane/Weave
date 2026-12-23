using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeLodDistances(NativeLodPrototype lods, IPluginLog log) : IDisposable
{
    private delegate byte RenderCharacter(CharacterBase* character, int view, uint mask, float distanceSquared);
    private delegate void QueueModel(ModelRenderer* renderer, Model* model, uint mask, byte level, void* parameters);
    private Hook<RenderCharacter>? render;
    private Hook<QueueModel>? queue;
    private ActorResourceRegistry? actors;
    private byte** configuration;
    private NativeLodPreview? preview;
    private volatile bool failed;
    private int measurementErrorLogged;
    private long earlier, vanillaEarlier;
    internal volatile LodDistance Policy = new();
    internal bool Available => render != null && !failed;
    internal bool CanPreview => queue != null && !failed;
    internal long Earlier => Interlocked.Read(ref earlier);
    internal long VanillaEarlier => Interlocked.Read(ref vanillaEarlier);
    internal void Reset()
    {
        Interlocked.Exchange(ref earlier, 0);
        Interlocked.Exchange(ref vanillaEarlier, 0);
    }
    
    private struct Draw
    {
        internal CharacterBase* Character;
        internal float DistanceSquared;
        internal LodDistance? Policy;
        internal byte? Level, VanillaLevel;
    }
    [ThreadStatic] private static Draw current;

    internal void Initialize(IGameInteropProvider interop, ActorResourceRegistry registry, byte** lodConfiguration)
    {
        actors = registry;
        configuration = lodConfiguration;
        try
        {
            queue = interop.HookFromSignature<QueueModel>(NativeShaderSignatures.QueueModel, Submit);
            queue.Enable();
        }
        catch (Exception error)
        {
            queue?.Dispose();
            queue = null;
            log.Warning(error, "Model LOD submission unavailable. Using native distances.");
            return;
        }
        try
        {
            render = interop.HookFromSignature<RenderCharacter>(NativeShaderSignatures.RenderCharacter, Render);
            render.Enable();
        }
        catch (Exception error)
        {
            render?.Dispose();
            render = null;
            log.Warning(error, "Character distance unavailable. Using native LOD distances.");
        }
    }

    internal NativeLodPreview Preview(byte level)
    {
        var next = new NativeLodPreview(lods, lods.CurrentLoad, level);
        Interlocked.Exchange(ref preview, next)?.Dispose();
        return next;
    }

    internal void EndPreview(NativeLodPreview active) => Interlocked.CompareExchange(ref preview, null, active);

    private byte Render(CharacterBase* character, int view, uint mask, float distanceSquared)
    {
        var policy = Policy;
        if (lods.Sample is { } sample && view != 85 && character != null && mask != 0)
        {
            try
            {
                if (actors!.FindModel((nint)character) is { IsAlive: true, Identity.Index: 0 }
                    && character->GetModelType() == CharacterBase.ModelType.Human)
                    sample.RecordLocalLod(view, distanceSquared, Radius(character), policy);
            }
            catch (Exception error)
            {
                if (Interlocked.Exchange(ref measurementErrorLogged, 1) == 0)
                    log.Warning(error, "Could not measure the local character's LOD distance.");
            }
        }
        var previous = current;
        var adjust = policy.VanillaPercent != LodDistance.Native || (lods.Enabled && policy.Percent != LodDistance.Native);
        current = view == 85 || !adjust ? default
            : new Draw { Character = character, DistanceSquared = distanceSquared, Policy = policy };
        try { return render!.OriginalDisposeSafe(character, view, mask, distanceSquared); }
        finally { current = previous; }
    }

    private void Submit(ModelRenderer* renderer, Model* model, uint mask, byte level, void* parameters)
    {
        try
        {
            if (!failed && mask != 0 && model != null)
                level = Select(model, level);
        }
        catch (Exception error)
        {
            failed = true;
            log.Warning(error, "Could not select model detail. Using native LOD distances.");
        }
        queue!.OriginalDisposeSafe(renderer, model, mask, level, parameters);
    }

    private byte Select(Model* model, byte native)
    {
        var manual = Volatile.Read(ref preview);
        var character = current.Character;
        if (manual == null && (character == null || native >= 2)) return native;
        var resource = model->ModelResourceHandle;
        var shared = lods.IsShared((nint)resource);
        if (shared && manual != null && manual.Matches((nint)resource))
        {
            var level = manual.Level;
            return level is 1 or 2 && HasIndices(model, level) ? level : native;
        }
        if (character == null || native >= 2 || character->Models == null) return native;
        var policy = current.Policy!;
        if (shared)
        {
            if (!lods.Enabled || policy.Percent == LodDistance.Native) return native;
        }
        else if (policy.VanillaPercent == LodDistance.Native || !NativeRenderSample.IsVanilla(resource)) return native;
        if (!OwnsModel(character, model)) return native;
        var target = shared
            ? (current.Level ??= Choose(character, native, policy, false))
            : (current.VanillaLevel ??= Choose(character, native, policy, true));
        if (target <= native || !HasIndices(model, target)) return native;
        if (shared) Interlocked.Increment(ref earlier);
        else
        {
            var vertex = *(byte**)((byte*)resource + 0x198 + 8 * target);
            if (vertex == null || *(nint*)(vertex + 0x40) == 0) return native;
            Interlocked.Increment(ref vanillaEarlier);
        }
        return target;
    }

    private static bool OwnsModel(CharacterBase* character, Model* model)
    {
        var index = model->SlotIndex;
        if (index < character->SlotCount && character->Models[index] == model) return true;
        for (var slot = 0; slot < character->SlotCount; slot++)
            if (character->Models[slot] == model) return true;
        return false;
    }

    private byte Choose(CharacterBase* character, byte native, LodDistance policy, bool vanilla)
    {
        var data = (byte*)character;
        if (configuration == null || *configuration == null || (*configuration)[0x0F] != 0xFF
            || data[0x8A] != 0xFF || (*(uint*)(data + 0x90) & 0x80000) != 0
            || *(ushort*)(data + 0x1DA) != 0xFFFF || character->GetModelType() != CharacterBase.ModelType.Human)
            return native;

        return policy.Select(actors!.FindModel((nint)character), current.DistanceSquared, Radius(character), native, vanilla);
    }

    private static float Radius(CharacterBase* character) => *(float*)((byte*)character + 0x1EC);

    private static bool HasIndices(Model* model, byte level)
    {
        var indices = *(byte**)((byte*)model + 0x70 + 8 * level);
        return indices != null && *(nint*)(indices + 0x48) != 0;
    }

    public void Dispose()
    {
        failed = true;
        render?.Dispose();
        queue?.Dispose();
    }
}
