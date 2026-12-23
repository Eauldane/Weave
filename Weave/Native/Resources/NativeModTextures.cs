using System.Collections.Immutable;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class NativeResourceService
{
    private readonly CancellationTokenSource conversionStop = new();
    private Task<int>? conversion;
    private Task? textureScan;

    internal Task<ModTextureCandidate[]> ScanModTextures(ImmutableDictionary<Guid, ImportedMod> mods, CancellationToken token)
    {
        CheckFramework();
        if (textureScan is { IsCompleted: false }) throw new InvalidOperationException("A texture scan is already running.");
        var scan = ScanAsync();
        textureScan = scan;
        return scan;

        async Task<ModTextureCandidate[]> ScanAsync()
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(conversionStop.Token, token);
            return await Task.Run(() => ModTextureEdit.Scan(mods.Values, Lods.Cache.IsRenderOnly, linked.Token, includeSkipped: true),
                linked.Token).ConfigureAwait(false);
        }
    }

    internal Task<int> ConvertModTextures(ImmutableDictionary<Guid, ImportedMod> mods, string[] paths, string[] hashes,
        Action<string, int, float> progress, CancellationToken token)
    {
        CheckFramework();
        if (conversion is { IsCompleted: false } || paths.Length == 0 || paths.Length != hashes.Length)
            throw new InvalidOperationException("Weave can't start another texture conversion.");
        var player = FindActor(0);
        return conversion = ConvertBatch(mods, [.. paths], [.. hashes], progress, player, token);
    }

    private async Task<int> ConvertBatch(ImmutableDictionary<Guid, ImportedMod> mods, string[] paths, string[] hashes,
        Action<string, int, float> progress, NativeResourceActor? player, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, conversionStop.Token);
        var token = linked.Token;
        var changed = 0;
        try
        {
            await Task.Run(() =>
            {
                var eligible = ModTextureEdit.Eligible(mods.Values, paths, token);
                if (eligible.Count == 0 || token.IsCancellationRequested) return;
                using var device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
                for (var i = 0; i < paths.Length && !token.IsCancellationRequested; i++)
                {
                    var path = Path.GetFullPath(paths[i]);
                    var index = i + 1;
                    progress(path, index, 0);
                    if (!eligible.Remove(path) || Lods.Cache.IsRenderOnly(path)) continue;
                    try
                    {
                        if (ModTextureEdit.ConvertFile(path, hashes[i],
                            bytes => Bc7Encoder.Encode(bytes, device.NativePointer, token, manual: true,
                                report: fraction => progress(path, index, fraction)), token)) changed++;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception error) { log.Warning(error, "Could not convert a mod texture to BC7."); }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            if (changed > 0 && !conversionStop.IsCancellationRequested)
                await framework.RunOnFrameworkThread(() =>
                {
                    if (disposed || player == null || !IsCurrent(player) || HasTemporaryResources(player)) return;
                    NotifyLocalChanged(player.Actor);
                    redraw.Request(player.Actor, CancellationToken.None);
                }).ConfigureAwait(false);
        }
        return changed;
    }
}
