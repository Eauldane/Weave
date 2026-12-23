using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Weave.Core;

namespace Weave;

internal sealed partial class NativeFrameSampler
{
    [LibraryImport("kernel32.dll")]
    private static partial int GetCurrentThreadId();

    private readonly int mainThread = GetCurrentThreadId();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly GpuEngineTimes gpu = new(Environment.ProcessId);
    private readonly Queue<FrameCounters> history = new();
    private Task reading = Task.CompletedTask;
    private int frames;
    private bool gpuUnavailable, cpuUnavailable;
    internal volatile FrameWorkload? Latest;

    internal void Frame() => Interlocked.Increment(ref frames);

    internal void Sample()
    {
        if (reading.IsCompleted) reading = Task.Run(Read);
    }

    private void Read()
    {
        Dictionary<string, long> engines = [];
        if (!gpuUnavailable)
        {
            try { engines = gpu.Read(); }
            catch (Exception) { gpuUnavailable = true; }
        }

        Dictionary<int, long> threads = [];
        if (!cpuUnavailable)
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                foreach (ProcessThread thread in process.Threads)
                {
                    using (thread)
                    {
                        try { threads[thread.Id] = thread.TotalProcessorTime.Ticks; }
                        catch (Win32Exception) { } 
                        catch (InvalidOperationException) { }
                    }
                }
            }
            catch (Exception) { cpuUnavailable = true; }
        }

        var current = new FrameCounters(Volatile.Read(ref frames), clock.Elapsed, threads, engines);
        if (history.Count > 0) Latest = current.Since(history.Peek(), mainThread);
        history.Enqueue(current);
        if (history.Count > 5) history.Dequeue();
    }

    internal async Task Stop()
    {
        try { await reading.ConfigureAwait(false); }
        finally { await Task.Run(gpu.Dispose).ConfigureAwait(false); }
    }
}
