using System.Collections.Concurrent;

namespace Weave.Core;

public sealed class Bc7Cache : IAsyncDisposable
{
    private const long Limit = 512L << 20;
    private readonly string directory;
    private readonly Func<string, FileStream?> open;
    private readonly Func<byte[], CancellationToken, byte[]?> encode;
    private readonly Action<Exception> report;
    private readonly Lock gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly BlockingCollection<string> queue = new(128);
    private readonly HashSet<string> pending = [];
    private readonly HashSet<string> rejected = [];
    private readonly Dictionary<string, Copy> ready = [];
    private readonly Dictionary<nint, Copy?> handles = [];
    private readonly Task worker;
    private long size, savings, built, skipped, failed, original;
    private volatile bool enabled;
    private CancellationTokenSource? active;
    public bool Enabled
    {
        get => enabled;
        set
        {
            lock (gate)
            {
                enabled = value;
                if (!value) active?.Cancel();
            }
        }
    }

    private sealed class Copy(string path, long bytes, long saving, FileStream pin)
    {
        internal readonly string Path = path;
        internal readonly long Bytes = bytes, Saving = saving;
        internal readonly FileStream Pin = pin;
        internal int Users;
        internal long Used = Environment.TickCount64;
    }

    public Bc7Cache(string root, Func<string, FileStream?> open, Func<byte[], CancellationToken, byte[]?> encode, Action<Exception> report)
    {
        directory = Path.Combine(root, SharedLodCache.RenderDirectory, "bc7");
        this.open = open;
        this.encode = encode;
        this.report = report;
        worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public (int Pending, int Ready, long Built, long Skipped, long Failed, long Original, int Live, long Saved, long Size) Stats
    {
        get
        {
            lock (gate) return (pending.Count, ready.Count, built, skipped, failed, original,
                handles.Values.Count(c => c != null), savings, size);
        }
    }

    public void Prepare(NativeFileRoute route)
    {
        if (!Enabled || !route.ColourAsset) return;
        var source = route.Target;
        lock (gate)
        {
            if (!Enabled || ready.ContainsKey(source) || rejected.Contains(source) || !pending.Add(source)) return;
            if (!queue.TryAdd(source)) pending.Remove(source);
        }
    }

    public string? Select(NativeFileRoute route, nint handle, bool reread)
    {
        if (!route.ColourAsset) return null;
        lock (gate)
        {
            if (handles.TryGetValue(handle, out var current)) return current?.Path;
            if (reread || !Enabled || !ready.TryGetValue(route.Target, out var copy))
            {
                handles.Add(handle, null);
                original++;
                return null;
            }
            handles.Add(handle, copy);
            copy.Users++;
            copy.Used = Environment.TickCount64;
            savings += copy.Saving;
            return copy.Path;
        }
    }

    public string? PathFor(nint handle)
    {
        lock (gate) return handles.GetValueOrDefault(handle)?.Path;
    }

    public void Forget(nint handle)
    {
        lock (gate)
        {
            if (!handles.Remove(handle, out var copy) || copy == null) return;
            copy.Users--;
            savings -= copy.Saving;
        }
    }

    private void Run()
    {
        var token = stop.Token;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            if (Directory.Exists(directory))
                foreach (var file in Directory.EnumerateFiles(directory, "*.tex"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) Delete(file);
            while (!token.IsCancellationRequested)
            {
                if (!queue.TryTake(out var source, 60_000, token))
                {
                    Prune(0);
                    continue;
                }
                using var job = CancellationTokenSource.CreateLinkedTokenSource(token);
                try
                {
                    lock (gate)
                    {
                        if (!Enabled) continue;
                        active = job;
                    }
                    Build(source, job.Token);
                }
                catch (OperationCanceledException) when (job.IsCancellationRequested) { }
                catch (Exception error)
                {
                    lock (gate) failed++;
                    report(error);
                }
                finally
                {
                    lock (gate)
                    {
                        active = null;
                        pending.Remove(source);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { report(error); }
    }

    private void Build(string source, CancellationToken token)
    {
        byte[]? bytes;
        using (var file = open(source))
        {
            if (file == null) return;
            bytes = Bc7Texture.Read(file, Path.GetFileNameWithoutExtension(source), true, token);
        }
        if (bytes == null || encode(bytes, token) is not { } output || !Bc7Texture.Matches(bytes, output))
        {
            lock (gate)
            {
                if (rejected.Count >= 8192) rejected.Clear();
                rejected.Add(source);
                skipped++;
            }
            return;
        }
        if (!Enabled || !File.Exists(source) || token.IsCancellationRequested) return;
        Prune(output.Length);
        if (size + output.Length > Limit) return;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.tex");
        try
        {
            Bc7Texture.WriteVerified(path, output);
            var pin = File.OpenRead(path);
            lock (gate)
            {
                ready.Add(source, new(path, output.Length, bytes.Length - output.Length, pin));
                size += output.Length;
                built++;
            }
        }
        catch { Delete(path); throw; }
    }

    private void Prune(long incoming)
    {
        KeyValuePair<string, Copy>[] entries;
        lock (gate) entries = ready.ToArray();
        foreach (var (source, copy) in entries.OrderBy(item => item.Value.Used))
        {
            if (Enabled && size + incoming <= Limit && File.Exists(source)) continue;
            lock (gate)
            {
                if (copy.Users != 0) continue;
                ready.Remove(source);
                size -= copy.Bytes;
            }
            copy.Pin.Dispose();
            Delete(copy.Path);
        }
    }

    private void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException error) { report(error); }
    }

    public async ValueTask DisposeAsync()
    {
        Enabled = false;
        await stop.CancelAsync().ConfigureAwait(false);
        await worker.ConfigureAwait(false);
        queue.Dispose();
        stop.Dispose();
        foreach (var copy in ready.Values)
        {
            copy.Pin.Dispose();
            Delete(copy.Path);
        }
    }
}
