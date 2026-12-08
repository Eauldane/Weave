using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record RecoveredResourceRoute(string GamePath, NativeFileRoute Route);
public sealed record ResourceCacheSnapshot(string Prefix, Guid Collection, string Name, long Revision,
    ImmutableArray<RecoveredResourceRoute> Files, ImmutableArray<NativeFileRoute> Aliases, bool HasMetadata,
    byte[] Metadata, byte[] EqpDefaults, byte[] CmpDefaults, ImmutableArray<LocalRedirect> LogicalFiles);
public sealed record ResourceCacheEntry(string Process, ResourceCacheSnapshot Snapshot, string? Directory);
public sealed record ResourceCacheFile(string Path, ResourceCacheEntry Entry);
public sealed record TimelineCacheEntry(string Process, TimelineCacheState State);

public sealed class ResourceCacheRecovery
{
    private readonly string root;
    private readonly string process;
    private readonly ResourceSnapshotStorage storage;
    private readonly Func<string, bool> isProcessAlive;

    public ResourceCacheRecovery(string generatedDirectory, string processIdentity, Func<string, bool>? isProcessAlive = null)
    {
        root = Path.Combine(Path.GetFullPath(generatedDirectory), ".recovery"); process = processIdentity;
        storage = new(generatedDirectory);
        this.isProcessAlive = isProcessAlive ?? IsProcessAlive;
    }
    public string Save(ResourceCacheSnapshot snapshot, string? directory)
    {
        if (!ValidPrefix(snapshot.Prefix) || snapshot.Revision <= 0) throw new InvalidDataException("Invalid resource cache identity.");
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, snapshot.Prefix[7..39] + "-" + snapshot.Revision.ToString("x") + ".json");
        var temporary = target + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new ResourceCacheEntry(process, snapshot, directory)));
            File.Move(temporary, target, true); return target;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public ResourceCacheFile[] Load(Action<string, Exception> failed)
    {
        if (!Directory.Exists(root)) return [];
        var entries = new List<ResourceCacheFile>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<ResourceCacheEntry>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Resource cache entry is absent.");
                if (entry.Snapshot is null || !ValidPrefix(entry.Snapshot.Prefix) || entry.Snapshot.Revision <= 0) throw new InvalidDataException("Invalid resource cache identity.");
                if (entry.Process == process) entries.Add(new(path, entry));
                else if (!isProcessAlive(entry.Process)) { if (entry.Directory is { } directory) storage.Delete(directory); File.Delete(path); }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            { failed(path, exception); }
        }
        return entries.ToArray();
    }
    public void Delete(string path)
    {
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Resource cache entry is outside the owned directory.");
        File.Delete(path);
    }
    public void SaveTimeline(Guid owner, TimelineCacheState state)
    {
        Directory.CreateDirectory(root); var target = Path.Combine(root, owner.ToString("N") + ".timeline"); var temporary = target + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new TimelineCacheEntry(process, state))); File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public TimelineCacheState[] LoadTimelines(Action<string, Exception> failed)
    {
        if (!Directory.Exists(root)) return [];
        var states = new List<TimelineCacheState>();
        foreach (var path in Directory.EnumerateFiles(root, "*.timeline"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<TimelineCacheEntry>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Timeline cache state is absent.");
                if (entry.State is null || entry.State.Keys.IsDefault || entry.State.Ids.IsDefault) throw new InvalidDataException("Timeline cache state is incomplete.");
                if (entry.Process == process) states.Add(entry.State); else if (!isProcessAlive(entry.Process)) File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            { failed(path, exception); }
        }
        return states.ToArray();
    }
    internal static bool ValidPrefix(string value) => value is { Length: 40 } && value.StartsWith("|weave_", StringComparison.Ordinal)
        && value[39] == '_' && Guid.TryParseExact(value.AsSpan(7, 32), "N", out _);
    private static bool IsProcessAlive(string identity)
    {
        var parts = identity.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)) return false;
        try { using var other = Process.GetProcessById(pid); return other.StartTime.ToUniversalTime().Ticks == ticks; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}
