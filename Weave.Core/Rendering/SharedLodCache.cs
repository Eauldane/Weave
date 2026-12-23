using System.Collections.Concurrent;
using System.Diagnostics;

namespace Weave.Core;

public sealed record StagedLod(string Source, long Length, DateTime Modified, string Path, SharedLodModel Model, string Sha256)
{
    public bool Current()
    {
        var file = new FileInfo(Source);
        return file.Exists && file.Length == Length && file.LastWriteTimeUtc == Modified && File.Exists(Path);
    }

    public static StagedLod Create(string directory, LodRecipe recipe)
    {
        using var source = Open(recipe.Source);
        LodRecipe? existing = recipe;
        return Create(directory, recipe.Source, source, SharedLodModel.Hash(source), ref existing, CancellationToken.None);
    }

    internal static FileStream Open(string path)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || !path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a local model.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    internal static StagedLod Create(string directory, string path, FileStream source, string hash,
        ref LodRecipe? recipe, CancellationToken token)
    {
        var modified = File.GetLastWriteTimeUtc(source.SafeFileHandle);
        var renderDirectory = Directory.CreateDirectory(System.IO.Path.Combine(directory, SharedLodCache.RenderDirectory));
        var target = System.IO.Path.Combine(renderDirectory.FullName, $"{Guid.NewGuid():N}.mdl");
        var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            SharedLodModel model;
            using (output) model = SharedLodModel.Write(source, output, hash, ref recipe, token);
            return new(ResourceRequestRouter.Normalize(path), source.Length, modified, ResourceRequestRouter.Normalize(target), model, hash);
        }
        catch { File.Delete(target); throw; }
    }
}

public sealed partial class SharedLodCache(string directory, Action<Exception> report) : IDisposable
{
    internal const string RenderDirectory = "render-only";
    private readonly string renderRoot = Path.GetFullPath(Path.Combine(directory, RenderDirectory)) + Path.DirectorySeparatorChar;
    private readonly string recipeRoot = Path.GetFullPath(Path.Combine(directory, "lod-recipes")) + Path.DirectorySeparatorChar;
    private readonly string previewRecipe = Path.GetFullPath(Path.Combine(directory, "lod-test.json"));

    public bool IsRenderOnly(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(renderRoot, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(recipeRoot, StringComparison.OrdinalIgnoreCase)
            || full.Equals(previewRecipe, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Entry(string path, Entry? previous)
    {
        internal readonly string Path = path;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly HashSet<long> Owners = previous?.Owners ?? [];
        internal List<StagedLod>? Superseded = previous?.Superseded;
        internal StagedLod? Model;
        internal readonly long Started = Stopwatch.GetTimestamp();
        internal bool Ineligible;
        internal int OriginalLoads;
    }

    private readonly Dictionary<string, Entry> files = new(StringComparer.Ordinal);
    private readonly BlockingCollection<Entry> queue = new(512);
    private readonly object gate = new();
    private Thread? worker;
    private volatile LodRecipeScan? scan;
    private CancellationTokenSource? speculative;
    private readonly FrameTimes preparation = new();
    private int optimized, missed, warmed, inspected;
    private bool stopped;
    private volatile bool enabled = true;
    private int pending, ready, generated, reused, skipped, errors;
    public int Pending => Volatile.Read(ref pending);
    public int Count => Volatile.Read(ref ready);
    public int Generated => Volatile.Read(ref generated);
    public int Reused => Volatile.Read(ref reused);
    public int Skipped => Volatile.Read(ref skipped);
    public int Errors => Volatile.Read(ref errors);
    public int PreGenerated => Volatile.Read(ref warmed);
    public int Inspected => Volatile.Read(ref inspected);
    public bool Scanning => scan?.Scanning == true;
    public (int Optimized, int Missed, double MedianMs) Coverage
    {
        get { lock (gate) return (optimized, missed, preparation.Read().Median); }
    }

    public void StartBackgroundScan(string configuration, Func<string, FileStream?> open)
    {
        lock (gate)
        {
            if (stopped || scan != null) return;
            scan = new(() => LodRecipeScan.ReadFolder(configuration), open);
            StartWorker();
        }
    }

    private void StartWorker()
    {
        if (worker != null) return;
        worker = new Thread(Work) { IsBackground = true, Name = "Weave LODs", Priority = ThreadPriority.BelowNormal };
        worker.Start();
    }

    public bool Enabled
    {
        get => enabled;
        set
        {
            lock (gate)
            {
                enabled = value;
                if (!value)
                {
                    speculative?.Cancel();
                    foreach (var entry in files.Values)
                        if (entry.Model == null) entry.Cancellation.Cancel();
                }
            }
        }
    }

    public StagedLod? Find(string source)
    {
        lock (gate) return enabled ? files.GetValueOrDefault(source)?.Model : null;
    }

    public StagedLod? Prepare(long revision, string source)
    {
        if (!enabled || !source.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) return null;
        lock (gate)
        {
            if (stopped || !enabled) return null;
            if (files.TryGetValue(source, out var existing) && !existing.Cancellation.IsCancellationRequested)
            {
                existing.Owners.Add(revision);
                return existing.Model;
            }
            StartWorker();
            speculative?.Cancel();
            var entry = new Entry(source, existing);
            entry.Owners.Add(revision);
            Interlocked.Increment(ref pending);
            if (queue.TryAdd(entry)) files[source] = entry;
            else Interlocked.Decrement(ref pending);
            return null;
        }
    }
    
    public StagedLod? ForRead(long revision, string source)
    {
        var stale = Prepare(revision, source);
        if (stale == null || stale.Current()) return stale;
        lock (gate)
        {
            if (!files.TryGetValue(source, out var entry) || !ReferenceEquals(stale, entry.Model)) return null;
            (entry.Superseded ??= []).Add(stale);
            entry.Model = null;
            ready--;
            entry.Cancellation.Cancel();
        }
        Prepare(revision, source);
        return null;
    }

    private void Work()
    {
        var recipes = new LodRecipeStore(recipeRoot);
        while (!queue.IsCompleted)
        {
            var idle = scan;
            if (!queue.TryTake(out var entry, enabled && idle?.Scanning == true ? 5 : 500))
            {
                if (enabled && idle != null && !queue.IsCompleted) ScanNext(idle, recipes);
                continue;
            }
            var token = entry.Cancellation.Token;
            StagedLod? staged = null;
            try
            {
                token.ThrowIfCancellationRequested();
                if (IsRenderOnly(entry.Path)) continue;
                using var source = StagedLod.Open(entry.Path);
                var hash = SharedLodModel.Hash(source, automatic: true);
                token.ThrowIfCancellationRequested();
                LodRecipe? recipe = null;
                try { recipe = recipes.Read(entry.Path, hash); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report(error); }
                if (recipe != null)
                {
                    try { staged = StagedLod.Create(directory, entry.Path, source, hash, ref recipe, token); }
                    catch (InvalidDataException) { source.Position = 0; recipe = null; }
                }
                var fresh = staged == null;
                staged ??= StagedLod.Create(directory, entry.Path, source, hash, ref recipe, token);
                token.ThrowIfCancellationRequested();
                if (!staged.Current())
                {
                    entry.Cancellation.Cancel();
                    continue;
                }
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    entry.Model = staged;
                    staged = null;
                    preparation.Add(Stopwatch.GetElapsedTime(entry.Started).TotalMilliseconds);
                    missed += entry.OriginalLoads;
                    entry.OriginalLoads = 0;
                    ready++;
                }
                if (fresh)
                {
                    Interlocked.Increment(ref generated);
                    recipes.Save(recipe!, token);
                }
                else Interlocked.Increment(ref reused);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
            {
                lock (gate) entry.Ineligible = entry.Model == null;
                Interlocked.Increment(ref skipped);
            }
            catch (IOException error) when (staged == null && entry.Model == null)
            {
                entry.Cancellation.Cancel();
                if (error is not (FileNotFoundException or DirectoryNotFoundException)) Report(error);
            }
            catch (Exception error) { Report(error); }
            finally
            {
                if (staged != null) Delete(staged);
                Interlocked.Decrement(ref pending);
            }
        }
        scan?.Dispose();
    }

    public void Release(long revision)
    {
        List<StagedLod>? retired = null;
        lock (gate)
        {
            foreach (var (source, entry) in files)
            {
                if (!entry.Owners.Remove(revision) || entry.Owners.Count != 0) continue;
                files.Remove(source);
                entry.Cancellation.Cancel();
                if (entry.Superseded != null) (retired ??= []).AddRange(entry.Superseded);
                if (entry.Model == null) continue;
                ready--;
                (retired ??= []).Add(entry.Model);
            }
        }
        if (retired != null) foreach (var model in retired) Delete(model);
    }

    private void Delete(StagedLod model)
    {
        try { File.Delete(model.Path); }
        catch (Exception error) { Report(error); }
    }

    private void Report(Exception error)
    {
        Interlocked.Increment(ref errors);
        report(error);
    }

    public void Dispose()
    {
        List<StagedLod> retired = [];
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            speculative?.Cancel();
            queue.CompleteAdding();
            foreach (var entry in files.Values)
            {
                entry.Cancellation.Cancel();
                if (entry.Superseded != null) retired.AddRange(entry.Superseded);
                if (entry.Model != null) retired.Add(entry.Model);
            }
            files.Clear();
            ready = 0;
        }
        worker?.Join();
        queue.Dispose();
        foreach (var model in retired) Delete(model);
    }
}
