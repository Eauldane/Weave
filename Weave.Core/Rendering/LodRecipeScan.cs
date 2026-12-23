using System.Text.Json;

namespace Weave.Core;

internal sealed class LodRecipeScan(Func<string?> locate, Func<string, FileStream?> open) : IDisposable
{
    internal readonly record struct Candidate(string Path, long Length, DateTime Modified)
    {
        internal bool Current()
        {
            var file = new FileInfo(Path);
            return file.Exists && file.Length == Length && file.LastWriteTimeUtc == Modified;
        }
    }

    private HashSet<Candidate> previous = [];
    private HashSet<Candidate> seen = [];
    private volatile IEnumerator<Candidate>? scan;
    private Candidate? retry;
    private long next;
    internal bool Scanning => scan != null;
    internal FileStream? Open(string path) => open(path);

    internal static string? ReadFolder(string configuration)
    {
        if (!File.Exists(configuration)) return null;
        using var stream = new FileStream(configuration, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var json = JsonDocument.Parse(stream);
        if (!json.RootElement.TryGetProperty("CacheFolder", out var folder) || folder.ValueKind != JsonValueKind.String) return null;
        var path = folder.GetString();
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && Directory.Exists(path) ? path : null;
    }

    private static IEnumerable<Candidate> Inventory(string root)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var bucket in new DirectoryInfo(root).EnumerateDirectories("??", options))
        {
            if (bucket.Name.Length != 2 || !bucket.Name.All(char.IsAsciiHexDigit)) continue;
            foreach (var file in bucket.EnumerateFiles("*.mdl", options))
            {
                var name = file.Name;
                if (name.Length != 68 || !name.StartsWith(bucket.Name, StringComparison.OrdinalIgnoreCase)
                    || !name[..64].All(char.IsAsciiHexDigit) || !file.Exists) continue;
                yield return new(file.FullName, file.Length, file.LastWriteTimeUtc);
            }
        }
    }

    internal Candidate? Next()
    {
        if (retry is { } pending) { retry = null; return pending; }
        if (scan == null)
        {
            if (Environment.TickCount64 < next) return null;
            next = Environment.TickCount64 + 60000;
            if (locate() is not { } root) { previous.Clear(); return null; }
            scan = Inventory(root).GetEnumerator();
        }
        for (var i = 0; i < 32; i++)
        {
            if (!scan.MoveNext())
            {
                (previous, seen) = (seen, previous);
                Dispose();
                return null;
            }
            var file = scan.Current;
            if (!previous.Contains(file)) return file;
            seen.Add(file);
        }
        return null;
    }

    internal void Remember(Candidate file) => seen.Add(file);
    internal void Retry(Candidate file) => retry = file;

    public void Dispose()
    {
        scan?.Dispose();
        scan = null;
        retry = null;
        seen.Clear();
        next = Environment.TickCount64 + 60000;
    }
}
