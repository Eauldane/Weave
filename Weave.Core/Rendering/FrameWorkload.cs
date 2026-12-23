namespace Weave.Core;

public sealed record FrameWorkload(int Frames, double ElapsedMs, double? MainMs, double? OtherMs, double? GpuMs)
{
    public double FrameMs => ElapsedMs / Frames;

    public string Summary
    {
        get
        {
            if (GpuMs == null || MainMs == null || OtherMs == null) return "Incomplete timing data";
            var cpu = Math.Max(MainMs.Value, OtherMs.Value) >= FrameMs * 0.9;
            var gpu = GpuMs >= FrameMs * 0.9;
            if (cpu && gpu) return "CPU and GPU both near capacity";
            if (gpu) return "GPU near capacity";
            if (cpu) return "CPU thread near capacity";
            return "No clear saturation";
        }
    }
}

public sealed record FrameCounters(int Frames, TimeSpan Elapsed, IReadOnlyDictionary<int, long> ThreadTicks,
    IReadOnlyDictionary<string, long> EngineTicks)
{
    public FrameWorkload? Since(FrameCounters start, int mainThread)
    {
        var frames = Frames - start.Frames;
        var elapsed = Elapsed - start.Elapsed;
        if (frames <= 0 || elapsed <= TimeSpan.Zero) return null;

        double? PerFrame(long ticks)
        {
            if (ticks < 0 || ticks > elapsed.Ticks + TimeSpan.TicksPerMillisecond * 50) return null;
            return (double)Math.Min(elapsed.Ticks, ticks) / TimeSpan.TicksPerMillisecond / frames;
        }

        double? main = null, other = null, gpu = null;
        foreach (var (id, ticks) in ThreadTicks)
        {
            if (!start.ThreadTicks.TryGetValue(id, out var before) || PerFrame(ticks - before) is not { } ms) continue;
            if (id == mainThread) main = ms;
            else if (other == null || ms > other) other = ms;
        }
        foreach (var (engine, ticks) in EngineTicks)
        {
            if (!start.EngineTicks.TryGetValue(engine, out var before) || PerFrame(ticks - before) is not { } ms) continue;
            if (gpu == null || ms > gpu) gpu = ms;
        }
        return new(frames, elapsed.TotalMilliseconds, main, other, gpu);
    }
}
