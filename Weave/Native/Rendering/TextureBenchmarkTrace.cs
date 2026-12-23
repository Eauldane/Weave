using System.Diagnostics;
using System.Text.Json;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Weave;

internal sealed class TextureBenchmarkTrace
{
    private readonly long origin = Stopwatch.GetTimestamp();
    private readonly List<double> frames = new(5000);
    private readonly List<Marker> events = [];
    private readonly Task worker;
    private volatile bool stopping;
    private long headroom = -1;
    internal readonly string FileName = $"Weave-TextureBenchmark-{Guid.NewGuid():N}.json";
    internal bool Completed => worker.IsCompleted;
    internal long Headroom => Volatile.Read(ref headroom);
    internal double Now => Milliseconds(Stopwatch.GetTimestamp());
    private double Milliseconds(long tick) => Stopwatch.GetElapsedTime(origin, tick).TotalMilliseconds;
    private record Marker(double Ms, string Event, int Wave, int Slot, long Bytes);
    private record Sample(double Ms, ulong Usage, ulong Budget);

    internal static IDXGIAdapter3 Adapter(nint texture)
    {
        using var source = new ID3D11Texture2D(texture);
        source.AddRef();
        using var device = source.Device;
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        return adapter.QueryInterface<IDXGIAdapter3>();
    }

    internal TextureBenchmarkTrace(nint texture)
    {
        var monitor = Adapter(texture);
        try { worker = Task.Run(() => SampleMemory(monitor)); }
        catch { monitor.Dispose(); throw; }
    }

    private void SampleMemory(IDXGIAdapter3 monitor)
    {
        var memory = new List<Sample>(24000);
        using (monitor)
        {
            while (!stopping)
            {
                var info = monitor.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                memory.Add(new(Now, info.CurrentUsage, info.Budget));
                Volatile.Write(ref headroom, Math.Max(0, (long)info.Budget - (long)info.CurrentUsage));
                Thread.Sleep(2);
            }
        }
        using var stream = new FileStream(Path.Combine(Path.GetTempPath(), FileName), FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(stream, new { frames, events, memory });
    }

    internal void Frame() => frames.Add(Now);

    internal void Mark(string name, int wave, int slot = -1, long bytes = 0, long tick = 0)
        => events.Add(new(tick == 0 ? Now : Milliseconds(tick), name, wave, slot, bytes));

    internal void Stop() => stopping = true;
    internal void Finish() => worker.GetAwaiter().GetResult();
}
