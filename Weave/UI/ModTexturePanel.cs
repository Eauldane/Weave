using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Plugin.Services;
using ElezenTools.UI;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

internal sealed class ModTexturePanel(ModsPanel mods, NativeResourceService resources, IFramework framework, IPluginLog log)
{
    private sealed record ConversionProgress(string Path, int Index, float Fraction);
    private ImmutableDictionary<Guid, ImportedMod>? library;
    private ModTextureCandidate[] files = [], visible = [];
    private readonly HashSet<ModTextureCandidate> selected = [];
    private Task<ModTextureCandidate[]>? scan;
    private Task<int>? conversion;
    private CancellationTokenSource? cancellation;
    private string search = string.Empty, status = string.Empty;
    private volatile ConversionProgress progress = new(string.Empty, 0, 0);
    private bool confirming;
    private bool showSkipped;
    private int skipped;
    private long savings;

    internal bool Open { get; private set; }

    internal void Show()
    {
        Open = true;
        if (scan == null && conversion == null) Scan();
    }

    internal void CancelConfirmation()
    {
        if (!confirming) return;
        confirming = false;
        Filter();
    }

    private void Scan(string result = "")
    {
        Clear();
        files = visible = [];
        status = result;
        if (mods.IsLoadingLibrary || mods.Busy)
        {
            status = "Mod library busy. Retry the scan.";
            return;
        }
        var snapshot = mods.ModDefinitions;
        library = snapshot;
        var token = (cancellation = new()).Token;
        scan = framework.RunOnTick<Task<ModTextureCandidate[]>>(
            () => resources.ScanModTextures(snapshot, token), cancellationToken: token).Unwrap();
    }

    private void Convert()
    {
        var snapshot = library;
        var paths = visible.Select(file => file.Path).ToArray();
        var hashes = visible.Select(file => file.Hash).ToArray();
        var token = (cancellation = new()).Token;
        confirming = false;
        progress = new(string.Empty, 0, 0);
        conversion = framework.RunOnTick<Task<int>>(() =>
        {
            token.ThrowIfCancellationRequested();
            if (snapshot == null || snapshot != mods.ModDefinitions || mods.IsLoadingLibrary || mods.Busy)
                throw new InvalidOperationException("The mod library changed. Scan again.");
            return resources.ConvertModTextures(snapshot, paths, hashes,
                (path, index, fraction) => progress = new(path, index, fraction), token);
        }, cancellationToken: token).Unwrap();
    }

    private void Poll()
    {
        if (scan is not { IsCompleted: true } && conversion is not { IsCompleted: true }) return;
        var refresh = conversion != null;
        try
        {
            if (scan != null)
            {
                files = scan.GetAwaiter().GetResult();
                skipped = files.Count(f => f.SkipReason != null);
                showSkipped = skipped == files.Length;
                Filter();
                if (files.Length == 0 && status.Length == 0) status = "No uncompressed mod textures found.";
            }
            else
            {
                var count = conversion!.GetAwaiter().GetResult();
                var stopped = cancellation!.IsCancellationRequested;
                status = $"{count:N0} converted · {selected.Count - count:N0} {(stopped ? "skipped or cancelled" : "skipped")}";
            }
        }
        catch (OperationCanceledException) { status = "Cancelled"; }
        catch (Exception ex)
        {
            log.Error(ex, "BC7 texture operation failed.");
            status = "Operation failed. See the Dalamud log.";
        }
        finally
        {
            cancellation!.Dispose();
            cancellation = null;
            scan = null;
            conversion = null;
        }
        if (refresh) Scan(status);
    }

    private void Filter()
        => visible = confirming ? files.Where(selected.Contains).ToArray()
            : files.Where(f => (showSkipped || f.SkipReason == null)
                && (search.Length == 0 || f.Mod.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || f.Role.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || f.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();

    private void Select(ModTextureCandidate file, bool value)
    {
        if (file.SkipReason != null) return;
        if (value && selected.Add(file)) savings += file.Savings;
        if (!value && selected.Remove(file)) savings -= file.Savings;
    }

    private void Clear()
    {
        selected.Clear();
        confirming = false;
        savings = 0;
        library = null;
    }

    internal void Draw()
    {
        Poll();
        ModernSection.Header(FontAwesomeIcon.Compress, "My mod textures · BC7");
        if (scan != null || conversion != null)
        {
            if (conversion != null)
            {
                var current = progress;
                var fraction = (Math.Max(0, current.Index - 1) + current.Fraction) / visible.Length;
                ImGui.ProgressBar(fraction, new(-1, 0), $"BC7   {current.Index:N0} / {visible.Length:N0}");
            }
            if (ImGui.Button("Cancel")) cancellation!.Cancel();
            ImGui.SameLine();
            ImGui.TextUnformatted(cancellation!.IsCancellationRequested ? "Cancelling..." : scan != null
                ? "Scanning installed mods..." : Path.GetFileName(progress.Path));
            return;
        }

        if (files.Length > 0 && library != mods.ModDefinitions)
        {
            Clear();
            files = visible = [];
            status = "Mod library changed. Scan again.";
        }
        if (confirming)
        {
            ElezenImgui.ColouredWrappedText("Lossy BC7 can change normals, masks and dye colours. Replaces installed files, keeps .bak copies and syncs the results.", ModernTheme.Palette.Accent);
            if (ImGui.Button("Back")) CancelConfirmation();
            ImGui.SameLine();
            if (ImGui.Button($"Convert {selected.Count:N0} to BC7")) { Convert(); return; }
        }
        else
        {
            if (status.Length > 0) ImGui.TextUnformatted(status);
            if (ImGui.Button("Back")) { Open = false; Clear(); files = visible = []; search = string.Empty; return; }
            ImGui.SameLine();
            if (ImGui.Button("Scan again")) { Scan(); return; }
            if (files.Length == 0) return;
            ImGui.SameLine();
            ImGui.BeginDisabled(selected.Count == 0);
            var review = ImGui.Button("Review selected");
            ImGui.EndDisabled();
            if (review) { confirming = true; Filter(); return; }
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##textureFilter", "Filter by mod, file or role", ref search, 160)) Filter();
            if (ImGui.SmallButton("Select filtered"))
                foreach (var file in visible) Select(file, true);
            ImGui.SameLine();
            if (ImGui.SmallButton("Clear"))
            {
                selected.Clear();
                savings = 0;
            }
            if (skipped > 0)
            {
                ImGui.SameLine();
                if (ImGui.Checkbox($"Skipped ({skipped:N0})", ref showSkipped)) Filter();
            }
        }
        var estimate = savings >= 0 ? "saved" : "extra";
        ImGui.PushTextWrapPos(0);
        ImGui.TextDisabled($"{selected.Count:N0} of {files.Length - skipped:N0} selected · ~{Math.Abs(savings) / 1048576d:N2} MiB {estimate}");
        ImGui.PopTextWrapPos();
        DrawList();
    }

    private void DrawList()
    {
        if (visible.Length == 0) { ImGui.TextDisabled("No matches"); return; }
        if (!ImGui.BeginTable("OwnerTextures", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.Resizable, new(0, Math.Max(ImGui.GetFrameHeight() * 4, ImGui.GetContentRegionAvail().Y)))) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("##select", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight());
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 0.4f);
        ImGui.TableSetupColumn("Texture", ImGuiTableColumnFlags.WidthStretch, 0.6f);
        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("4096 × 4096").X);
        ImGui.TableSetupColumn("Role", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Normal map").X);
        ImGui.TableHeadersRow();
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(visible.Length);
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                {
                    var file = visible[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.PushID(i);
                    var check = selected.Contains(file);
                    ImGui.BeginDisabled(confirming || file.SkipReason != null);
                    if (ImGui.Checkbox("##file", ref check)) Select(file, check);
                    ImGui.EndDisabled();
                    ImGui.PopID();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(file.Mod);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(file.Mod);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(Path.GetFileName(file.RelativePath));
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(file.Path);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{file.Width} × {file.Height}");
                    ImGui.TableNextColumn();
                    if (file.SkipReason != null) ImGui.TextDisabled(file.SkipReason);
                    else ImGui.TextUnformatted(file.Role);
                }
            }
        }
        finally { clipper.Destroy(); ImGui.EndTable(); }
    }
}
