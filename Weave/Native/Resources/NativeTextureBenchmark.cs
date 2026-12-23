using Microsoft.Win32.SafeHandles;
using Weave.Core;

namespace Weave;

public sealed partial class NativeResourceService
{
    internal bool BenchmarkRequested { get; set; }
    internal bool BenchmarkActive => BenchmarkRequested || benchmark != null;
    private OutfitBenchmark? benchmark;

    private sealed class OutfitBenchmark(PreviewTarget[] targets)
    {
        internal readonly PreviewTarget[] Targets = targets;
        internal readonly List<NativeTextureTrial.Session> Sessions = [];
        internal readonly Task<SafeFileHandle[]> Opening = Task.Run(() =>
        {
            var files = new List<SafeFileHandle>();
            try
            {
                foreach (var target in targets) files.Add(TexturePreviewSource.Open(target.Route.Target, target.Header));
                return files.ToArray();
            }
            catch
            {
                foreach (var file in files) file.Dispose();
                throw;
            }
        });
        internal TextureBenchmarkTrace? Trace;
        internal int Wave, Issued, Done;
        internal double Due, Started;
        internal bool Saving;
        internal string? Error;

        // Alternate order so that no test is always the first after warm-up
        internal static readonly int[] Groups = [1, 3, 0, 3, 0, 1, 0, 1, 3, 1, 0, 3];
        internal bool Complete => Wave == Groups.Length * 2;
        internal bool Down => Wave % 2 == 0;
        internal bool Stagger => Groups[Wave / 2] == 0;
        internal int Count => Stagger ? 3 : Groups[Wave / 2];
        internal string Mode => Stagger ? "Spaced" : Count == 3 ? "Together" : "Single";

        internal void Step(NativeTextureTrial trial, NativeResourceHooks hooks)
        {
            var trace = Trace!;
            trace.Frame();
            var now = trace.Now;
            if (trace.Completed)
            {
                trace.Finish();
                throw new InvalidOperationException("The memory sampler stopped.");
            }
            if (now > 90000) throw new TimeoutException("Texture benchmark timed out.");
            if ((now < Due && Issued == 0) || trace.Headroom < 0) return;
            if (trace.Headroom < 256L * 1024 * 1024) throw new InvalidOperationException("Insufficient video memory budget.");
            if (Issued == 0)
            {
                Started = now;
                trace.Mark(Mode + (Down ? "Down" : "Up"), Wave);
            }
            if (now - Started > 12000) throw new TimeoutException("Waiting for a texture reread.");
            if (now >= Due && Issued < Count && (!Stagger || Done == Issued))
            {
                do
                {
                    var session = Sessions[Issued];
                    var bytes = session.Full.BytesBefore(session.Full.Mips);
                    if (Down) bytes -= session.Full.BytesBefore(2);
                    trace.Mark("Request", Wave, Issued, bytes);
                    session.ReadStart = session.ReadEnd = 0;
                    session.Deadline = Environment.TickCount64 + 10000;
                    if (Down)
                    {
                        session.Restoring = false;
                        session.Requested = false;
                    }
                    Issued++;
                } while (!Stagger && Issued < Count);
            }

            for (var i = 0; i < Issued; i++)
            {
                var session = Sessions[i];
                if (session.Reduced == Down) continue;
                if (trial.Poll(session, hooks, !Down, false, out _, out var error, holdFull: true))
                {
                    Sessions.RemoveAt(i);
                    throw new InvalidOperationException(error ?? "A texture left the benchmark.");
                }
                if (Down && session.Restoring) throw new InvalidOperationException("The game did not resize the texture.");
                if (session.Reduced != Down) continue;
                if (session.ReadStart == 0 || session.ReadEnd < session.ReadStart || session.SyncReads > 0)
                    throw new InvalidOperationException("Expected an asynchronous texture reread.");
                trace.Mark("Read", Wave, i, tick: session.ReadStart);
                trace.Mark("ReadEnd", Wave, i, tick: session.ReadEnd);
                trace.Mark("Ready", Wave, i);
                Done++;
                Due = now + 250;
            }
            if (Done != Count) return;
            trace.Mark("Settling", Wave);
            Done = Issued = 0;
            Wave++;
            Due = now + 1250;
        }
    }

    private PreviewTarget[] BenchmarkTargets()
    {
        var excluded = new HashSet<nint>();
        var targets = new PreviewTarget[3];
        for (var i = 0; i < targets.Length; i++)
        {
            var target = FindTexture(excluded) ?? throw new InvalidOperationException("Equip three eligible local 4K textures.");
            targets[i] = target;
            excluded.Add(target.Handle);
        }
        return targets;
    }

    private void UpdateTextureBenchmark()
    {
        try
        {
            if (disposed || !BenchmarkRequested)
            {
                DrainBenchmark();
                return;
            }
            if (hooks == null || TextureLevel != 0) throw new InvalidOperationException("Use game texture LOD 0.");
            if (benchmark == null)
            {
                PreviewTextureName = PreviewTextureReads = PreviewTextureSize = string.Empty;
                textureTrial ??= new(scanner);
                benchmark = new(BenchmarkTargets());
                PreviewTextureStatus = "Checking three outfit textures...";
                return;
            }
            var run = benchmark;
            if (run.Trace == null)
            {
                if (!run.Opening.IsCompleted) return;
                var files = run.Opening.GetAwaiter().GetResult();
                var current = BenchmarkTargets();
                if (run.Sessions.Count == 0) hooks.EnableTextureTrial(interop, textureTrial!.Update);
                while (run.Sessions.Count < current.Length)
                {
                    var i = run.Sessions.Count;
                    var target = run.Targets[i];
                    if ((current[i] with { Header = target.Header }) != target || !current[i].Header.AsSpan().SequenceEqual(target.Header))
                        throw new InvalidOperationException("Outfit changed.");
                    var usage = router.Lifetimes.BeginUsage(target.Route.Revision) ?? throw new InvalidOperationException("Outfit expired.");
                    var session = new NativeTextureTrial.Session(target.Handle, files[i], usage, target.Full) { Requested = true };
                    try
                    {
                        if (!textureTrial!.Start(session, target.Header, hooks)) return;
                        run.Sessions.Add(session);
                    }
                    finally { if (run.Sessions.Count == i) usage.Dispose(); }
                }
                run.Trace = new(run.Sessions[0].Allocation);
                run.Due = 2000;
                PreviewTextureStatus = "Measuring baseline. Keep the camera still.";
                return;
            }
            if (run.Complete)
            {
                run.Trace.Frame();
                if (run.Trace.Now >= run.Due) BenchmarkRequested = false;
                return;
            }
            if (Environment.TickCount64 >= nextTextureCheck)
            {
                nextTextureCheck = Environment.TickCount64 + 250;
                if (run.Targets.Any(t => !StillWorn(t))) throw new InvalidOperationException("Outfit changed.");
            }
            run.Step(textureTrial!, hooks);
            if (!run.Complete && run.Issued > 0)
                PreviewTextureStatus = $"{run.Mode} · {(run.Down ? "Quarter" : "Full")} · {run.Wave + 1} of {OutfitBenchmark.Groups.Length * 2}";
        }
        catch (Exception exception)
        {
            BenchmarkRequested = false;
            if (benchmark != null) benchmark.Error = exception.Message;
            PreviewTextureStatus = "Benchmark stopped. " + exception.Message;
            log.Warning(exception, "Outfit texture benchmark stopped.");
        }
    }

    private void DrainBenchmark()
    {
        if (benchmark is not { } run || !run.Opening.IsCompleted) return;
        for (var i = run.Sessions.Count - 1; i >= 0; i--)
        {
            if (!textureTrial!.Poll(run.Sessions[i], hooks!, true, framework.IsFrameworkUnloading, out _, out var error)) continue;
            run.Error ??= error;
            run.Sessions.RemoveAt(i);
        }
        if (run.Sessions.Count > 0)
        {
            PreviewTextureStatus = "Restoring full resolution...";
            return;
        }
        if (!run.Saving)
        {
            hooks?.DisableTextureTrial();
            if (run.Opening.IsCompletedSuccessfully)
                foreach (var file in run.Opening.Result) file.Dispose();
            else _ = run.Opening.Exception;
            run.Saving = true;
            run.Trace?.Stop();
        }
        if (run.Trace is { Completed: false }) return;
        benchmark = null;
        run.Trace?.Finish();
        PreviewTextureStatus = run.Error != null ? "Benchmark stopped. " + run.Error :
            run.Complete ? "Benchmark complete. Full resolution restored." : "Benchmark cancelled.";
        if (run.Trace != null)
            log.Information("Outfit benchmark: {Status} Recorded {Waves} transitions in TEMP/{File}.",
                PreviewTextureStatus, run.Wave, run.Trace.FileName);
    }
}
