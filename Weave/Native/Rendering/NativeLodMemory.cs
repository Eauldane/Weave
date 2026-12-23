using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using Weave.Core;

namespace Weave;

internal sealed unsafe class NativeLodMemory : IDisposable
{
    private delegate nint ModelOperation(Model* model);
    private readonly Hook<ModelOperation> update;
    private readonly Hook<ModelOperation> cleanup;
    private readonly NativeLodPrototype lods;
    private readonly IPluginLog log;
    private readonly LodBufferTracker buffers = new();
    private volatile bool failed;

    internal NativeLodMemory(IGameInteropProvider interop, NativeLodPrototype lods, IPluginLog log)
    {
        this.lods = lods;
        this.log = log;
        update = interop.HookFromSignature<ModelOperation>(NativeShaderSignatures.UpdateModelIndices, Update);
        try
        {
            cleanup = interop.HookFromSignature<ModelOperation>(NativeShaderSignatures.CleanupModel, Cleanup);
            cleanup.Enable();
            update.Enable();
        }
        catch { update.Dispose(); cleanup?.Dispose(); throw; }
    }

    internal LodMemory? Snapshot() => failed ? null : buffers.Snapshot();

    private static LodIndexBuffer Read(byte* buffer)
        => buffer == null ? default : new(*(nint*)(buffer + 0x48), *(uint*)(buffer + 0x38));

    private nint Update(Model* model)
    {
        var result = update.OriginalDisposeSafe(model);
        if (failed || !lods.IsShared((nint)model->ModelResourceHandle)) return result;
        try
        {
            var slots = (byte**)((byte*)model + 0x70);
            buffers.Update((nint)model, Read(slots[1]), Read(slots[2]));
        }
        catch (Exception error) { Fail(error); }
        return result;
    }

    private nint Cleanup(Model* model)
    {
        try { buffers.Release((nint)model); }
        catch (Exception error) { Fail(error); }
        return cleanup.OriginalDisposeSafe(model);
    }

    private void Fail(Exception error)
    {
        failed = true;
        log.Warning(error, "Could not track live LOD index buffers.");
    }

    public void Dispose()
    {
        update.Dispose();
        cleanup.Dispose();
    }
}
