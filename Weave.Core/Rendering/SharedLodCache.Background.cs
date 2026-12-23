namespace Weave.Core;

public sealed partial class SharedLodCache
{
    private void ScanNext(LodRecipeScan idle, LodRecipeStore recipes)
    {
        LodRecipeScan.Candidate? candidate;
        try { candidate = idle.Next(); }
        catch (Exception error)
        {
            idle.Dispose();
            if (error is not (FileNotFoundException or DirectoryNotFoundException)) Report(error);
            return;
        }
        if (candidate is not { } file) return;
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        try
        {
            lock (gate)
            {
                if (stopped || !enabled || pending != 0)
                {
                    idle.Retry(file);
                    return;
                }
                speculative = cancellation;
            }
            if (!file.Current() || IsRenderOnly(file.Path)) return;
            using var source = idle.Open(file.Path);
            if (source == null) return;
            var hash = SharedLodModel.Hash(source, automatic: true);
            token.ThrowIfCancellationRequested();
            var recipe = recipes.Read(file.Path, hash);
            if (recipe != null)
            {
                try { SharedLodModel.Write(source, Stream.Null, hash, ref recipe, token); }
                catch (InvalidDataException) { source.Position = 0; recipe = null; }
            }
            if (recipe == null)
            {
                SharedLodModel.Write(source, Stream.Null, hash, ref recipe, token);
                token.ThrowIfCancellationRequested();
                if (!file.Current()) return;
                recipes.Save(recipe!, token);
                Interlocked.Increment(ref warmed);
            }
            idle.Remember(file);
            Interlocked.Increment(ref inspected);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { idle.Retry(file); }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            idle.Remember(file);
            Interlocked.Increment(ref inspected);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) { Report(error); }
        finally { lock (gate) speculative = null; }
    }
    
    public void RecordSyncedLoad(string path, bool shared)
    {
        lock (gate)
        {
            if (shared) { optimized++; return; }
            if (!files.TryGetValue(path, out var entry) || entry.Ineligible || entry.Cancellation.IsCancellationRequested) return;
            if (entry.Model != null) missed++;
            else entry.OriginalLoads++;
        }
    }

    public StagedLod[]? ReadyForRedraw(long revision, IReadOnlyList<string> sources)
    {
        lock (gate)
        {
            if (!enabled || stopped) return null;
            List<StagedLod> readyModels = [];
            foreach (var source in sources)
            {
                if (!files.TryGetValue(source, out var entry) || !entry.Owners.Contains(revision)
                    || entry.Cancellation.IsCancellationRequested) return null;
                if (entry.Ineligible) continue;
                if (entry.Model == null) return null;
                readyModels.Add(entry.Model);
            }
            return readyModels.ToArray();
        }
    }
}
