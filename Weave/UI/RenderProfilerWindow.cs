using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Weave.Core;

namespace Weave;

internal sealed class RenderProfilerWindow(IFramework framework, NativeResourceService resources, IPluginLog log)
    : Window("Weave rendering profiler###Weave.Profiler", ImGuiWindowFlags.AlwaysAutoResize), IDisposable
{
    private NativeMeshHook? hook;
    private RenderSampleBuffer? buffer;
    private RenderSample? pending;
    private Task<RenderProfile>? analysis;
    private readonly List<(string Label, string Value)> rows = [];
    private FrameTimes times = new();
    private string timing = string.Empty;
    private string shaders = string.Empty;
    private long previous, nextSample;
    private bool paused;
    private string? error;

    public override void OnOpen()
    {
        Reset();
        framework.Update += Update;
    }

    public override void OnClose() => Dispose();

    public void Dispose()
    {
        framework.Update -= Update;
        StopSample();
        resources.StopProfiling();
        hook = null;
    }

    private void StopSample()
    {
        if (hook != null) hook.Sample = null;
        pending?.Seal();
        pending = null;
        buffer = null;
        analysis = null;
    }

    private void Reset()
    {
        StopSample();
        times = new();
        timing = "Waiting for frames…";
        rows.Clear();
        previous = nextSample = 0;
        paused = false;
        error = null;
    }

    private void Update(IFramework _)
    {
        if (!IsOpen) { Dispose(); return; }
        if (paused) return;
        try
        {
            hook ??= resources.MeshHook();
            buffer ??= new();
            var now = Stopwatch.GetTimestamp();
            if (previous != 0) times.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
            previous = now;
            if (pending is not null)
            {
                hook.Sample = null;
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
            pending = new(buffer);
            hook.Sample = pending;
        }
        catch (Exception exception)
        {
            StopSample();
            paused = true;
            error = "Sampling failed. See the Dalamud log.";
            log.Error(exception, "Could not sample rendering.");
        }
    }

    private void Show(RenderProfile p)
    {
        var (median, p95, worst) = times.Read();
        timing = $"Median {median:F2} ms    P95 {p95:F2} ms    Worst {worst:F2} ms";
        shaders = resources.ShaderOverrides ? "Shader override checks active" : "Shader override checks inactive";
        rows.Clear();
        void Row(string label, long value) => rows.Add((label, value.ToString("N0")));
        Row("Mesh calls", p.MeshCalls);
        Row("Already instanced", p.InstancedCalls);
        Row("Indices including instances", p.Indices);
        Row("Models", p.Models);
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
        if (p.Unmatched != 0) Row("Unmatched mesh or material", p.Unmatched);
        if (p.Dropped != 0) Row("Dropped observations", p.Dropped);
    }

    public override void Draw()
    {
        if (ImGui.Button(paused ? "Resume" : "Pause"))
        {
            if (paused) { previous = nextSample = 0; paused = false; error = null; }
            else { paused = true; StopSample(); }
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset")) Reset();
        ImGui.SameLine();
        ImGui.TextDisabled(paused ? "Paused" : "One mesh sample per second");
        if (error is not null) ImGui.TextUnformatted(error);
        ImGui.Separator();
        ImGui.TextUnformatted("Frame time (last 240 frames)");
        ImGui.TextUnformatted(timing);
        if (rows.Count == 0) return;
        ImGui.Separator();
        ImGui.TextUnformatted("Sampled mesh calls");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy report"))
            ImGui.SetClipboardText(string.Join(Environment.NewLine, new[] { "Weave rendering sample", timing, shaders }
                .Concat(rows.Select(row => $"{row.Label}  {row.Value}"))));
        if (ImGui.BeginTable("RenderMetrics", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            foreach (var row in rows)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextUnformatted(row.Label);
                ImGui.TableNextColumn(); ImGui.TextUnformatted(row.Value);
            }
            ImGui.EndTable();
        }
        ImGui.TextDisabled(shaders);
        ImGui.TextDisabled("Mesh calls cover part of the frame. Matches still need");
        ImGui.TextDisabled("compatible poses, dyes, views and render passes.");
    }

}
