using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using ElezenTools.UI;
using Weave.Core;
using Device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace Weave;

internal sealed class RenderProfilerWindow : Window, IDisposable
{
    private const string Overview = "Overview", Models = "Models", Textures = "Textures", Animations = "Animations";
    private static readonly string[] Tabs = [Overview, Models, Textures, Animations];
    private readonly WeaveTheme theme = new();
    private readonly IFramework framework;
    private readonly NativeResourceService resources;
    private readonly IPluginLog log;
    private string tab = Overview;
    private readonly record struct Section(string Tab, FontAwesomeIcon Icon, string Title, int Start);
    private readonly List<Section> sections = [];
    private NativeMeshHook? hook;
    private NativeLodPreview? preview;
    private byte requestedLevel;
    private RenderSampleBuffer? buffer;
    private RenderSample? pending;
    private Task<RenderProfile>? analysis;
    private NativeFrameSampler? counters;
    internal Task CountersStopped { get; private set; } = Task.CompletedTask;
    private readonly List<(string Label, string Value)> rows = [];
    private FrameTimes times = new();
    private string timing = string.Empty;
    private ShaderTimings? shaderTimings;
    private long previous, nextSample;
    private bool paused, inactive;
    private string? error;

    internal RenderProfilerWindow(IFramework framework, NativeResourceService resources, IPluginLog log)
        : base("Weave Rendering Profiler###Weave.Profiler", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.framework = framework;
        this.resources = resources;
        this.log = log;
        Size = new(680, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new() { MinimumSize = new(520, 360), MaximumSize = new(float.MaxValue, float.MaxValue) };
    }

    public override void PreDraw()
    {
        theme.Push();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14, 12) * ImGuiHelpers.GlobalScale);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar();
        theme.Pop();
    }

    private void Group(string page, FontAwesomeIcon icon, string title)
        => sections.Add(new(page, icon, title, rows.Count));

    public override void OnOpen()
    {
        Reset();
        framework.Update += Update;
    }

    public override void OnClose() => Dispose();

    public void Dispose()
    {
        framework.Update -= Update;
        StopPreview();
        StopSample();
        resources.StopProfiling();
        hook = null;
    }

    private void StopSample()
    {
        resources.SampleShaders(null);
        shaderTimings = null;
        resources.PreviewQuarter = false;
        resources.BenchmarkRequested = false;
        resources.Lods.TextureTrace = null;
        if (counters != null)
        {
            var stopped = counters.Stop();
            CountersStopped = CountersStopped.IsCompletedSuccessfully ? stopped : Task.WhenAll(CountersStopped, stopped);
            counters = null;
        }
        if (hook != null) hook.Sample = null;
        pending?.Seal();
        pending = null;
        buffer = null;
        analysis = null;
    }

    private void Reset()
    {
        StopPreview();
        StopSample();
        resources.Lods.Reset();
        resources.ResetTextureStats();
        resources.AnimationLods?.ResetStats();
        times = new();
        timing = "Waiting for frames...";
        rows.Clear();
        sections.Clear();
        previous = nextSample = 0;
        paused = inactive = false;
        error = null;
    }

    private void StopPreview()
    {
        requestedLevel = 0;
        preview?.Dispose();
        preview = null;
    }

    private void UpdatePreview()
    {
        if (preview is { Active: false } || paused || requestedLevel == 0)
        {
            if (preview != null) StopPreview();
            return;
        }
        if (!resources.Lods.Enabled || resources.Lods.Observed == 0) { StopPreview(); return; }
        if (preview?.Level == requestedLevel) return;
        preview ??= resources.PreviewLod(requestedLevel);
        preview.Level = requestedLevel;
        log.Information("LOD test previewing level {Level}.", requestedLevel);
    }

    private unsafe void Update(IFramework _)
    {
        if (!IsOpen) { Dispose(); return; }
        try
        {
            UpdatePreview();
            if (paused) return;
            var game = Framework.Instance();
            if (game != null && game->WindowInactive)
            {
                if (!inactive) StopSample();
                inactive = true;
                previous = nextSample = 0;
                return;
            }
            inactive = false;
            counters ??= new();
            counters.Frame();
            hook ??= resources.MeshHook();
            resources.Lods.TextureTrace ??= new();
            buffer ??= new();
            var now = Stopwatch.GetTimestamp();
            if (previous != 0) times.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
            previous = now;
            if (pending is not null)
            {
                hook.Sample = null;
                resources.SampleShaders(null);
                pending.Seal();
                if (!pending.Ready) return;
                analysis = Task.Run(pending.Summarize);
                pending = null;
            }
            if (analysis is { IsCompleted: true })
            {
                Show(analysis.GetAwaiter().GetResult());
                analysis = null;
            }
            if (analysis is not null || now < nextSample) return;
            nextSample = now + Stopwatch.Frequency;
            counters.Sample();
            pending = new(buffer, resources.Lods.TextureTrace);
            resources.SampleShaders(shaderTimings = new());
            hook.Sample = pending;
        }
        catch (Exception exception)
        {
            StopPreview();
            StopSample();
            paused = true;
            error = "Sampling failed. See the Dalamud log.";
            log.Error(exception, "Could not sample rendering.");
        }
    }

    private unsafe void ShowTiming()
    {
        var device = Device.Instance();
        if (device != null) rows.Add(("Game frame limit", device->FrameRateLimitPreset == 0 ? "Off" : "Enabled"));
        if (counters?.Latest is not { } sample)
        {
            rows.Add(("CPU and GPU timing", "Collecting..."));
            return;
        }
        string Busy(double? ms) => ms is { } value ? $"{value:F2} ms ({value / sample.FrameMs:P0})" : "Unavailable";
        rows.Add(($"Mean frame ({sample.Frames} frames, {sample.ElapsedMs / 1000:F1} s)", $"{sample.FrameMs:F2} ms"));
        rows.Add(("CPU main thread per frame", Busy(sample.MainMs)));
        rows.Add(("CPU busiest other thread per frame", Busy(sample.OtherMs)));
        rows.Add(("GPU busiest 3D engine per frame", Busy(sample.GpuMs)));
        rows.Add(("Near capacity (90% busy)", sample.Summary));
    }

    private void Show(RenderProfile p)
    {
        var (median, p95, worst) = times.Read();
        timing = $"Median {median:F2} ms    P95 {p95:F2} ms    Worst {worst:F2} ms";
        var slots = resources.ShaderSlots & ~ShaderOverrides.Other;
        rows.Clear();
        sections.Clear();
        Group(Overview, FontAwesomeIcon.Clock, "Frame workload");
        ShowTiming();
        Group(Overview, FontAwesomeIcon.Magic, "Shaders");
        rows.Add(("Shader override checks", slots == ShaderOverrides.None ? "Inactive" : $"Active ({slots})"));
        if (shaderTimings is { } stats && (slots != ShaderOverrides.None || stats.Calls != 0))
        {
            rows.Add(("Shader slot checks / substitutions", $"{stats.Calls:N0} / {stats.Changes:N0}"));
            rows.Add(("Shader lock waits / total thread time", $"{stats.Waits:N0} / {stats.WaitTicks * 1000d / Stopwatch.Frequency:F3} ms"));
        }
        void Row(string label, long value) => rows.Add((label, value.ToString("N0")));
        Group(Animations, FontAwesomeIcon.Running, "Distant players");
        rows.Add(("Distant player animations", resources.AnimationStatus));
        var animationPolicy = resources.AnimationPolicy;
        if (animationPolicy.Enabled)
            rows.Add(("Animation distances for 2 / 3 / 4 frames", $"{animationPolicy.TwoFrames}y / {animationPolicy.ThreeFrames}y / {animationPolicy.FourFrames}y"));
        if (resources.AnimationLods is { } animation && animationPolicy.Enabled)
        {
            var counts = animation.Enrolled;
            rows.Add(("Players at 2 / 3 / 4 frame intervals", $"{counts[2]} / {counts[3]} / {counts[4]}"));
            Group(Animations, FontAwesomeIcon.Clock, "Pose sampling");
            Row("Pose samples skipped by Weave since reset", animation.Skips);
            Row("Pose samples skipped by game since reset", animation.NativeSkips);
            Row("Distant poses sampled since reset", animation.Samples + animation.ForcedUpdates);
            Row("Of those, forced by game", animation.ForcedUpdates);
            if (animation.ScanFrames > 0)
                rows.Add(("Mean animation player scan", $"{animation.ScanTicks * 1000d / Stopwatch.Frequency / animation.ScanFrames:F3} ms"));
        }
        void Levels(string label, LodCounts counts) => rows.Add((label, $"{counts.Level0:N0} / {counts.Level1:N0} / {counts.Level2:N0}"));
        var lods = resources.Lods;
        Group(Models, FontAwesomeIcon.Ruler, "Camera distance");
        if (p.LocalLod is { } local)
        {
            void Thresholds(string label, int percent)
            {
                var (first, second) = LodDistance.Thresholds(local.Radius, percent);
                rows.Add((label, $"{first:F2}y / {second:F2}y"));
            }
            rows.Add(($"Self camera distance (view {local.View})", $"{local.Distance:F2}y"));
            rows.Add(("Self bounding radius", $"{local.Radius:F2}y"));
            Thresholds("Native LOD 1 / 2 (zoom out)", LodDistance.Native);
            Thresholds($"Vanilla LOD 1 / 2 ({local.VanillaPercent}%, zoom out)", local.VanillaPercent);
            if (lods.Enabled) Thresholds($"Optimised LOD 1 / 2 ({local.Percent}%, zoom out)", local.Percent);
            rows.Add(("Self automatic LOD distances", !lods.Distances.Available || local.KeepSelfNative ? "Native" : "Use sliders"));
        }
        else rows.Add(("Self camera distance", lods.Distances.Available ? "Not sampled" : "Unavailable"));
        Group(Overview, FontAwesomeIcon.Cube, "Sampled draws");
        Row("Mesh calls", p.MeshCalls);
        Row("Already instanced", p.InstancedCalls);
        Row("Indices including instances", p.Indices);
        Row("Models", p.Models);
        Group(Models, FontAwesomeIcon.Cube, "Model detail");
        Levels("Models at LOD 0 / 1 / 2", p.AllLevels);
        Levels("Vanilla at LOD 0 / 1 / 2", p.VanillaLevels);
        rows.Add(("Vanilla LOD distance", lods.Distances.Available
            ? $"{p.LocalLod?.VanillaPercent ?? lods.Distances.Policy.VanillaPercent}%" : "Native (unavailable)"));
        Row("Earlier vanilla submissions since reset", lods.Distances.VanillaEarlier);
        Row("Vanilla indices including instances", p.VanillaIndices);
        Group(Overview, FontAwesomeIcon.LayerGroup, "Resources");
        Row("Model resources", p.ModelResources);
        Row("Repeated ranges across models", p.RepeatedRanges);
        Row("Matching material, skeleton and masks", p.MatchingState);
        Row("Material resources", p.Materials);
        Row("D3D textures", p.Textures);
        Row("Textures at least 2048 px on one side", p.LargeTextures);
        Row("Cached model handles", p.CachedModels);
        Row("Extra handles for the same cached model", p.DuplicateModels);
        Row("Cached D3D textures", p.CachedTextures);
        Row("Extra copies at the same resolution", p.DuplicateTextures);
        ShowAutomaticTextures();
        if (p.TextureBudget is { } textures) ShowTextures(textures);
        if (p.TextureReport is { } trace) ShowTextureTrace(trace);
        if (!resources.TexturePolicy.Enabled && resources.PreviewTextureName.Length > 0)
        {
            Group(Textures, FontAwesomeIcon.Eye, "Preview sample");
            rows.Add(("Local test texture", resources.PreviewTextureName));
            rows.Add(("Texture preview", resources.PreviewTextureStatus));
            rows.Add(("Test texture payload (est.)", resources.PreviewTextureSize));
            rows.Add(("Test rereads (async / sync)", resources.PreviewTextureReads));
        }
        if (resources.Lods.Enabled || resources.Lods.SharedResources != 0)
        {
            Group(Models, FontAwesomeIcon.Cube, "Optimised models");
            Levels("Optimised at LOD 0 / 1 / 2", p.SharedLevels);
            Levels("Of those, synced at LOD 0 / 1 / 2", p.SharedCacheLevels);
            rows.Add(("Optimised LOD distance", lods.Enabled && lods.Distances.Available
                ? $"{p.LocalLod?.Percent ?? lods.Distances.Policy.Percent}%" : "Native"));
            Row("Earlier optimised submissions since reset", lods.Distances.Earlier);
            Row("Estimated triangles saved (optimised)", p.EstimatedTrianglesSaved);
            Group(Models, FontAwesomeIcon.Clock, "Preparation");
            var coverage = lods.Cache.Coverage;
            var eligible = coverage.Optimized + coverage.Missed;
            Row("Optimised synced loads this session", coverage.Optimized);
            Row("Eligible synced loads before LODs were ready", coverage.Missed);
            rows.Add(("Eligible synced loads optimised", eligible == 0 ? "No eligible loads" : $"{(double)coverage.Optimized / eligible:P1}"));
            rows.Add(("Median model preparation incl. queue", coverage.MedianMs == 0 ? "—" : $"{coverage.MedianMs:N1} ms"));
            Row("LOD redraws requested this session", lods.Redraws);
            Row("Cache models checked in background", lods.Cache.Inspected);
            Row("Recipes generated in background", lods.Cache.PreGenerated);
            Row("Models pending simplification", lods.Cache.Pending);
            Row("Simplified models ready", lods.Cache.Count);
            Row("Recipes generated on demand", lods.Cache.Generated);
            Row("Recipes reused on demand", lods.Cache.Reused);
            Row("Models skipped this session", lods.Cache.Skipped);
            Row("LOD errors this session", lods.Cache.Errors);
            Group(Models, FontAwesomeIcon.LayerGroup, "GPU buffers");
            Row("Shared model resources loaded", lods.SharedResources);
            if (lods.Memory is { } memory)
            {
                Row("Live models with extra indices", memory.Models);
                Row("Extra GPU index buffers", memory.Buffers);
                rows.Add(("Total LOD VRAM overhead", $"{memory.Bytes / 1048576d:N2} MiB ({memory.Bytes:N0} bytes)"));
            }
            else rows.Add(("Total LOD VRAM overhead", "Unavailable"));
            if (lods.Observed != 0)
                rows.Add(("Local preview calls since reset (0 / 1 / 2)", $"{lods.Draws(0):N0} / {lods.Draws(1):N0} / {lods.Draws(2):N0}"));
        }
        Group(Overview, FontAwesomeIcon.ExclamationTriangle, "Sampling");
        if (p.Unmatched != 0) Row("Unmatched mesh or material", p.Unmatched);
        if (p.Dropped != 0) Row("Dropped observations", p.Dropped);
    }

    private void ShowAutomaticTextures()
    {
        var policy = resources.TexturePolicy;
        var s = resources.TextureStats;
        static string MiB(long bytes) => $"{bytes / 1048576d:N2} MiB";
        static string Mean(double value, long count) => count == 0 ? "—" : $"{value / count:N0} ms";
        Group(Textures, FontAwesomeIcon.Compress, "Incoming BC7 copies");
        var bc7 = resources.Colours.Stats;
        rows.Add(("Local BC7 compression", resources.Colours.Enabled ? "On" : "Off"));
        rows.Add(("BC7 pending / ready / built", $"{bc7.Pending} / {bc7.Ready} / {bc7.Built}"));
        rows.Add(("BC7 skipped / errors / original loads", $"{bc7.Skipped} / {bc7.Failed} / {bc7.Original}"));
        rows.Add(("BC7 live handles / full mip savings (est.)", $"{bc7.Live} / {MiB(bc7.Saved)}"));
        rows.Add(("BC7 disk usage", MiB(bc7.Size)));
        Group(Textures, FontAwesomeIcon.Image, "Automatic LODs");
        rows.Add(("Automatic texture LODs", policy.Enabled ? resources.TextureStatus :
            resources.AutomaticTexturesBusy ? "Restoring full resolution" : "Off"));
        if (!policy.Enabled && !resources.AutomaticTexturesBusy && s.Down + s.Up + s.Failed == 0) return;
        rows.Add(("Texture reduce / restore", $"{policy.Far}y / {policy.Near}y"));
        rows.Add(("Self texture detail", policy.KeepSelf ? "Full" : "Use sliders"));
        rows.Add(("Eligible textures / synced", $"{s.Eligible} / {s.Synced}"));
        rows.Add(("Shared / kept full nearby", $"{s.Shared} / {s.HeldFull}"));
        rows.Add(("Quarter resolution / synced", $"{s.Reduced} / {s.SyncedReduced}"));
        rows.Add(("Texture savings after release delay (est.)", MiB(s.Saved)));
        Group(Textures, FontAwesomeIcon.Clock, "Resolution changes");
        rows.Add(("Sources open / opening", $"{s.Reduced + s.PendingDown} / {s.Opening}"));
        rows.Add(("Source payload held (est.)", MiB(s.Retained)));
        rows.Add(("In flight to Quarter / Full", $"{s.PendingDown} / {s.PendingUp}"));
        rows.Add(("Waiting for Quarter / Full", $"{s.Distant} / {s.Waiting}"));
        rows.Add(("Incoming / peak since reset (est.)", $"{MiB(s.Incoming)} / {MiB(s.PeakIncoming)}"));
        rows.Add(("Retiring / peak since reset (est.)", $"{MiB(s.Retiring)} / {MiB(s.PeakRetiring)}"));
        if (s.Headroom >= 0 && s.Baseline is { } start)
        {
            rows.Add(("Game local GPU usage / headroom", $"{MiB(s.Usage)} / {MiB(s.Headroom)}"));
            rows.Add(("Sampled change / peak since reset", $"{MiB(s.Usage - start)} / {MiB(s.PeakUsage - start)}"));
        }
        rows.Add(("Completed to Quarter / Full since reset", $"{s.Down} / {s.Up}"));
        rows.Add(("Mean time to Quarter / Full", $"{Mean(s.DownMs, s.Down)} / {Mean(s.UpMs, s.Up)}"));
        rows.Add(("Automatic rereads (async / sync)", $"{s.Async} / {s.Sync}"));
        rows.Add(("Scheduling deferrals since reset", s.BudgetWaits.ToString("N0")));
        rows.Add(("Source skips / errors since reset", $"{s.Skipped} / {s.Failed}"));
        rows.Add(("Texture scan last / worst", $"{s.ScanMs:F2} / {s.WorstScanMs:F2} ms"));
    }

    private void ShowTextures(TextureBudget budget)
    {
        static string MiB(long bytes) => $"{bytes / 1048576d:N2} MiB";
        static string Counts(int[] counts) => string.Join(" / ", counts.Select(n => n.ToString("N0")));
        Group(Textures, FontAwesomeIcon.LayerGroup, "Texture memory");
        rows.Add(("Sampled 2D textures (est.)", MiB(budget.TotalBytes)));
        rows.Add(("Cached 2D textures (est.)", MiB(budget.CachedBytes)));
        rows.Add(("Vanilla textures / ChangeLod / reduced",
            $"{budget.Vanilla:N0} / {budget.VanillaChangeLod:N0} / {budget.VanillaReduced:N0}"));
        if (budget.Unknown != 0)
            rows.Add(("Unestimated (all / cached)", $"{budget.Unknown:N0} / {budget.UnknownCached:N0}"));
        if (budget.CachedBytes == 0) return;
        Group(Textures, FontAwesomeIcon.Image, "Cached textures");
        rows.Add(("Cached long edge (px)", "≤512 / ≤1K / ≤2K / >2K"));
        rows.Add(("Source files by size", Counts(budget.SourceSizes)));
        rows.Add(("Allocated by size", Counts(budget.AllocatedSizes)));
        foreach (var (format, count) in budget.Formats.OrderByDescending(pair => pair.Value))
            rows.Add(($"Cached {(FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.TextureFormat)format}", count.ToString("N0")));
        rows.Add(("ChangeLod flag / reduced size", $"{budget.ChangeLod:N0} / {budget.Reduced:N0}"));
        rows.Add(("Cached with one mip", budget.SingleMip.ToString("N0")));
        rows.Add(("Cached savings at 2048 px (est.)", MiB(budget.Save2048)));
        rows.Add(("Cached savings at 1024 px (est.)", MiB(budget.Save1024)));
        rows.Add(("Cached savings at 512 px (est.)", MiB(budget.Save512)));
        rows.Add(("Used only at model LOD 1 or 2", budget.LowerOnly.ToString("N0")));
        rows.Add(("Shared by LOD 0 and lower detail", budget.Mixed.ToString("N0")));
        rows.Add(("LOD 1/2 only at 1024 px (est. saved)", MiB(budget.LowerOnlySave1024)));
    }

    private void ShowTextureTrace(TextureReport trace)
    {
        void Counts(string label, params int[] counts)
            => rows.Add((label, string.Join(" / ", counts.Select(n => n.ToString("N0")))));
        void Transition(string label, TextureTransition? change)
        {
            if (change == null) return;
            static string Size(TextureSize s) => $"{s.Width}×{s.Height} ({s.Mips})";
            rows.Add(($"{label} #{change.Handle} (mips)", $"{Size(change.From)} → {Size(change.To)}"));
        }

        Group(Textures, FontAwesomeIcon.Eye, "Native texture LODs");
        rows.Add(("Game texture LOD", resources.TextureLevel switch
        {
            null => "Unavailable", byte.MaxValue => "Automatic", var level => $"Level {level}"
        }));
        Counts("Synced handles / ChangeLod / reduced", trace.Visible, trace.Enabled, trace.Reduced);
        Counts("Distinct 2D mip choices (all / flagged)", trace.Multiple, trace.Selectable);
        Counts("Flagged at native texture LOD 0 / 1 / 2", trace.Levels.Level0, trace.Levels.Level1, trace.Levels.Level2);
        Group(Textures, FontAwesomeIcon.History, "Synced texture history");
        rows.Add(("Synced texture history", "Current focused run"));
        Counts("Handles seen / ever flagged", trace.Seen, trace.Flagged);
        Counts("D3D swaps (larger / smaller / same size)", trace.Up, trace.Down, trace.Other);
        Counts("Handles resized both ways", trace.Both);
        Transition("Last increase", trace.LastUp);
        Transition("Last decrease", trace.LastDown);
        Counts("Rereads (async / sync flag)", trace.Reads - trace.SyncReads, trace.SyncReads);
        Counts("Rereads ready / kernel texture changed", trace.Loaded, trace.Changed);
        Counts("Failed opens / file or path missing", trace.FailedOpen, trace.Missing);
        Counts("Missing with old texture still assigned", trace.Retained);
        Counts("After miss (ready / failed / destroyed)", trace.ReadyAgain, trace.FailedAgain, trace.Retired);
        if (trace.Missing > 0) Counts("Missing with no follow-up yet",
            Math.Max(0, trace.Missing - trace.ReadyAgain - trace.FailedAgain - trace.Retired));
    }

    public override void Draw()
    {
        using var style = ModernWindowStyle.PushContentPalette();
        tab = ModernTabBar.Draw("WeaveProfiler", Tabs, tab);
        ImGui.Spacing();
        if (ImGui.Button(paused ? "Resume" : "Pause"))
        {
            if (paused) { previous = nextSample = 0; paused = false; error = null; }
            else { paused = true; StopSample(); }
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset")) Reset();
        ImGui.SameLine();
        ImGui.BeginDisabled(rows.Count == 0);
        if (ImGui.Button("Copy report"))
            ImGui.SetClipboardText(string.Join(Environment.NewLine, new[] { "Weave rendering sample", timing }
                .Concat(rows.Select(row => $"{row.Label}  {row.Value}"))));
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(paused ? "Paused" : inactive ? "Game in background" : "Mesh sampling · 1 Hz");
        if (error is not null) ElezenImgui.ColouredWrappedText(error, ModernTheme.Palette.BooleanFalse);
        ImGui.Spacing();
        ModernSection.Header(FontAwesomeIcon.Clock, "Frame time (last 240 focused frames)");
        ElezenImgui.ColouredWrappedText(timing, ModernTheme.Palette.Accent);
        ModernSection.SoftSeparator();
        DrawPreviews();

        var visible = ImGui.BeginChild(tab, Vector2.Zero);
        try
        {
            if (!visible) return;
            var first = true;
            for (var i = 0; i < sections.Count; i++)
            {
                var section = sections[i];
                if (section.Tab != tab) continue;
                var end = i + 1 < sections.Count ? sections[i + 1].Start : rows.Count;
                if (section.Start >= end) continue;
                if (!first)
                {
                    ImGui.Spacing();
                    ModernSection.SoftSeparator();
                }
                first = false;
                ModernSection.Header(section.Icon, section.Title);
                if (!ImGui.BeginTable(section.Title, 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) continue;
                ImGui.TableSetupColumn("Metric", ImGuiTableColumnFlags.WidthStretch, 0.59f);
                ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch, 0.41f);
                for (var j = section.Start; j < end; j++)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    Wrapped(rows[j].Label);
                    ImGui.TableNextColumn();
                    Wrapped(rows[j].Value);
                }
                ImGui.EndTable();
            }
        }
        finally { ImGui.EndChild(); }
    }

    private static void Wrapped(string text)
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private void DrawPreviews()
    {
        if ((tab == Textures || resources.TexturePreviewBusy || resources.PreviewQuarter) && !paused && !inactive
            && !resources.TexturePolicy.Enabled && !resources.AutomaticTexturesBusy)
        {
            ModernSection.Header(FontAwesomeIcon.Image, "Outfit preview");
            ImGui.BeginDisabled(resources.BenchmarkActive);
            if (ImGui.RadioButton("Full##texture", !resources.PreviewQuarter)) resources.PreviewQuarter = false;
            ImGui.SameLine();
            ImGui.BeginDisabled(!resources.PreviewQuarter && resources.TexturePreviewBusy);
            if (ImGui.RadioButton("Quarter##texture", resources.PreviewQuarter)) resources.PreviewQuarter = true;
            ImGui.EndDisabled();
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (resources.BenchmarkActive)
            {
                if (ImGui.SmallButton("Stop benchmark")) resources.BenchmarkRequested = false;
            }
            else
            {
                ImGui.BeginDisabled(resources.TexturePreviewBusy || resources.PreviewQuarter);
                if (ImGui.SmallButton("Benchmark 3 textures")) resources.BenchmarkRequested = true;
                ImGui.EndDisabled();
            }
            if (resources.PreviewTextureStatus.Length > 0) ImGui.TextDisabled(resources.PreviewTextureStatus);
            if (resources.PreviewTextureName.Length > 0)
            {
                Wrapped(resources.PreviewTextureName);
                if (resources.PreviewTextureSize.Length > 0) Wrapped(resources.PreviewTextureSize);
            }
        }
        if ((tab == Models || requestedLevel != 0) && !paused && resources.Lods.Enabled && resources.Lods.Distances.CanPreview && resources.Lods.Observed != 0)
        {
            ModernSection.Header(FontAwesomeIcon.Cube, "Local model preview");
            if (ImGui.RadioButton("Automatic", requestedLevel == 0)) requestedLevel = 0;
            ImGui.SameLine();
            if (ImGui.RadioButton("LOD 1", requestedLevel == 1)) requestedLevel = 1;
            ImGui.SameLine();
            if (ImGui.RadioButton("LOD 2", requestedLevel == 2)) requestedLevel = 2;
        }
    }
}
