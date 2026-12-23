using CommonSync.Contracts;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Microsoft.Win32.SafeHandles;
using Weave.Core;

namespace Weave;

public sealed partial class NativeResourceService
{
    private sealed record PreviewTarget(ActorResourceActor Actor, nint Draw, int Slot, nint Handle, NativeFileRoute Route,
        string Name, TextureChain Full, byte[] Header);

    private PreviewTarget? previewTarget;
    private NativeTextureTrial? textureTrial;
    private Task<SafeFileHandle>? openingTexture;
    private long nextTextureCheck;
    internal bool PreviewQuarter { get; set; }
    internal bool TexturePreviewBusy => openingTexture != null || hooks?.TextureTrial != null || BenchmarkActive;
    internal string PreviewTextureName { get; private set; } = string.Empty;
    internal string PreviewTextureStatus { get; private set; } = string.Empty;
    internal string PreviewTextureSize { get; private set; } = string.Empty;
    internal string PreviewTextureReads { get; private set; } = string.Empty;

    private unsafe PreviewTarget? FindTexture(HashSet<nint>? excluded = null)
    {
        if (client.IsGPosing || actors.AtIndex(0) is not { } self || actors.Registry.HasTemporaryAssignment(self.Actor)
            || actors.Registry.Select(self.Actor, router.Active).Snapshot is not { } snapshot
            || redraw.Phase(self.Actor) is { } phase && phase != ActorRedrawPhase.Finished) return null;
        var draw = (CharacterBase*)((GameObject*)self.Actor.Identity.Address)->DrawObject;
        if (draw == null || draw->GetObjectType() != ObjectType.CharacterBase
            || draw->GetModelType() != CharacterBase.ModelType.Human || draw->Models == null) return null;
        PreviewTarget? best = null;
        var score = -1;
        for (var slot = 0; slot < draw->SlotCount; slot++)
        {
            var model = draw->Models[slot];
            if (model == null || model->Materials == null) continue;
            foreach (var entry in model->MaterialsSpan)
            {
                if (entry.Value == null) continue;
                var material = entry.Value->MaterialResourceHandle;
                if (material == null || material->Textures == null) continue;
                foreach (var binding in material->TexturesSpan)
                {
                    var texture = binding.TextureResourceHandle;
                    var resource = (ResourceHandle*)texture;
                    if (resource == null || excluded?.Contains((nint)resource) == true || resource->LoadState != 7 || texture->ChangeLod
                        || !TexturePreviewSource.TryDescribe(NativeTextureTrial.Header(texture), out var chain)
                        || NativeTextureTrial.Allocation(texture) != chain) continue;
                    var request = NativeResourceName.Read(resource);
                    if (!request.StartsWith("|weave_", StringComparison.Ordinal)
                        || !router.TryRead(request, out var route, snapshot) || route.Revision != snapshot.Revision
                        || route.Kind != LocalRedirectKind.SourceFile || route.SharedIdentity != null) continue;
                    var path = snapshot.Files.FirstOrDefault(pair => pair.Value.RequestPath == request).Key;
                    if (path == null || !path.EndsWith(".tex", StringComparison.Ordinal)) continue;
                    var rank = (slot == 1 ? 20 : slot < 10 ? 10 : 0)
                        + (path.EndsWith("_n.tex", StringComparison.Ordinal) ? 2 : path.EndsWith("_id.tex", StringComparison.Ordinal) ? 0 : 1);
                    if (rank <= score) continue;
                    score = rank;
                    best = new(self.Actor, (nint)draw, slot, (nint)texture, route, Path.GetFileName(path), chain,
                        NativeTextureTrial.Header(texture).ToArray());
                }
            }
        }
        return best;
    }

    private unsafe bool StillWorn(PreviewTarget target)
    {
        if (!actors.IsCurrent(target.Actor) || client.IsGPosing || actors.Registry.HasTemporaryAssignment(target.Actor)
            || redraw.Phase(target.Actor) is { } phase && phase != ActorRedrawPhase.Finished
            || actors.Registry.Select(target.Actor, router.Active).Snapshot?.Revision != target.Route.Revision) return false;
        var draw = (CharacterBase*)((GameObject*)target.Actor.Identity.Address)->DrawObject;
        if ((nint)draw != target.Draw || draw->GetObjectType() != ObjectType.CharacterBase
            || draw->GetModelType() != CharacterBase.ModelType.Human || draw->Models == null || target.Slot >= draw->SlotCount) return false;
        var model = draw->Models[target.Slot];
        if (model == null || model->Materials == null) return false;
        foreach (var entry in model->MaterialsSpan)
        {
            if (entry.Value == null) continue;
            var material = entry.Value->MaterialResourceHandle;
            if (material == null || material->Textures == null) continue;
            foreach (var binding in material->TexturesSpan)
                if ((nint)binding.TextureResourceHandle == target.Handle) return true;
        }
        return false;
    }

    private void UpdateTexturePreview()
    {
        if (!TexturePolicy.Enabled && !AutomaticTexturesBusy) automaticFailed = false;
        if (AutomaticTexturesBusy || !disposed && TexturePolicy.Enabled && !automaticFailed && !TexturePreviewBusy && hooks != null)
        {
            UpdateAutomaticTextures();
            return;
        }
        if (BenchmarkActive)
        {
            UpdateTextureBenchmark();
            return;
        }
        if (!PreviewQuarter && !TexturePreviewBusy) return;
        try
        {
            if (hooks?.TextureTrial is { } session)
            {
                if (PreviewQuarter)
                {
                    if (Environment.TickCount64 < nextTextureCheck) return;
                    nextTextureCheck = Environment.TickCount64 + 250;
                    if (TextureLevel != 0 || !StillWorn(previewTarget!)) PreviewQuarter = false;
                }
                var reduced = session.Reduced;
                var finished = textureTrial!.Poll(session, hooks, !PreviewQuarter, framework.IsFrameworkUnloading,
                    out var actual, out var error);
                if (session.Diagnostic is { Length: > 0 } diagnostic)
                {
                    log.Information("Outfit texture preview: {Diagnostic}", diagnostic);
                    session.Diagnostic = string.Empty;
                }
                if (actual.Supported)
                {
                    var bytes = actual.BytesBefore(actual.Mips);
                    var saved = session.Full.BytesBefore(session.Full.Mips) - bytes;
                    PreviewTextureSize = $"{actual.Width}×{actual.Height}, {actual.Mips} mips, {bytes / 1048576d:N2} MiB ({saved / 1048576d:N2} saved)";
                }
                else if (session.Diagnostic != null && !finished)
                    PreviewTextureSize = "Waiting for the texture allocation...";
                PreviewTextureReads = $"{session.AsyncReads} / {session.SyncReads}";
                if (finished || session.Restoring) PreviewQuarter = false;
                PreviewTextureStatus = error ?? (finished ? "Full resolution restored." : !PreviewQuarter ? "Restoring full resolution..."
                    : session.Reduced ? "Quarter resolution." : "Waiting for the game to resize...");
                if (finished || session.Reduced && !reduced)
                    log.Information("Outfit texture preview: {Status} {Payload}, rereads (async / sync) {Reads}.",
                        PreviewTextureStatus, PreviewTextureSize, PreviewTextureReads);
                if (finished)
                {
                    hooks.DisableTextureTrial();
                    previewTarget = null;
                }
                return;
            }

            if (openingTexture == null)
            {
                PreviewTextureName = PreviewTextureSize = PreviewTextureReads = string.Empty;
                if (hooks == null || TextureLevel != 0)
                {
                    PreviewQuarter = false;
                    PreviewTextureStatus = "Preview requires game texture LOD 0.";
                    return;
                }
                if ((previewTarget = FindTexture()) is not { } target)
                {
                    PreviewQuarter = false;
                    PreviewTextureStatus = "No eligible 4K texture. Try a redraw or another outfit.";
                    return;
                }
                textureTrial ??= new(scanner);
                PreviewTextureName = $"{target.Name} ({target.Full.Width}×{target.Full.Height})";
                PreviewTextureStatus = "Checking the original texture...";
                openingTexture = Task.Run(() => TexturePreviewSource.Open(target.Route.Target, target.Header));
                return;
            }
            if (!openingTexture.IsCompleted) return;
            var file = openingTexture.GetAwaiter().GetResult();
            if (!PreviewQuarter || disposed)
            {
                file.Dispose();
                openingTexture = null;
                previewTarget = null;
                PreviewTextureStatus = "Full resolution.";
                return;
            }
            var current = FindTexture();
            if (current == null || current.Actor != previewTarget!.Actor || current.Draw != previewTarget.Draw || current.Slot != previewTarget.Slot
                || current.Handle != previewTarget.Handle || current.Route != previewTarget.Route
                || !current.Header.AsSpan().SequenceEqual(previewTarget.Header)) throw new InvalidOperationException("Outfit changed.");
            var usage = router.Lifetimes.BeginUsage(current.Route.Revision) ?? throw new InvalidOperationException("Outfit expired.");
            var started = false;
            try
            {
                hooks!.EnableTextureTrial(interop, textureTrial!.Update);
                started = textureTrial!.Start(new(current.Handle, file, usage, current.Full), current.Header, hooks!);
                if (started)
                {
                    openingTexture = null;
                    nextTextureCheck = 0;
                    log.Information("Requested quarter resolution for one {Width}x{Height} outfit texture.", current.Full.Width, current.Full.Height);
                }
            }
            finally
            {
                if (!started)
                {
                    hooks?.DisableTextureTrial();
                    usage.Dispose();
                }
            }
        }
        catch (Exception exception)
        {
            PreviewQuarter = false;
            if (openingTexture is { IsCompletedSuccessfully: true }) openingTexture.Result.Dispose();
            openingTexture = null;
            if (hooks?.TextureTrial == null) previewTarget = null;
            PreviewTextureStatus = "Preview unavailable. Check your outfit or see the Dalamud log.";
            log.Warning(exception, "Could not preview the local texture.");
        }
    }
}
