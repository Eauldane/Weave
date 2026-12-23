using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using CommonSync.Contracts;

namespace Weave.Core;

public enum AnimationHint { None, Accepted, Expired, Creation, OtherActor, OtherModel, OldAssignment }

public readonly record struct AnimationRequest(string Path, uint Type, ActorResourceSelection Selection,
    NativeFileSnapshot? Selected, AnimationHint Hint, PapDecision? Compatibility = null);

public readonly record struct AnimationEvent(string Event, long Actor, long? Model, long Assigned, long? Bound)
{
    public DateTime Utc { get; init; } = DateTime.UtcNow;
    public long? Selected { get; init; }
    public string? Reason { get; init; }
    public string? Hint { get; init; }
    public string? GamePath { get; init; }
    public uint? Resource { get; init; }
    public uint? ModelId { get; init; }
    public int? Bones { get; init; }
    public string? Mappers { get; init; }
    public PapDecision? Compatibility { get; init; }

    public static AnimationEvent From(string name, ActorResourceSelection selection)
        => new(name, selection.Actor?.Generation ?? 0, selection.Creation?.Generation,
            selection.Snapshot?.Revision ?? 0, selection.Creation?.Revision);
}

public sealed class AnimationHistory : IAsyncDisposable
{
    private readonly record struct Pending(AnimationEvent Entry, string? PapFile);
    private readonly Channel<Pending> pending = Channel.CreateBounded<Pending>(new BoundedChannelOptions(2048)
    {
        SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task worker;
    private const int SegmentSize = 2048;

    public AnimationHistory(string directory, Action<Exception> failed)
        => worker = Task.Run(() => Write(directory, failed));

    public void Record(AnimationEvent entry) => pending.Writer.TryWrite(new(entry, null));

    public bool Request(AnimationRequest request)
    {
        var path = request.Path;
        if (!path.StartsWith("chara/", StringComparison.OrdinalIgnoreCase) || path.Length > 260) return false;
        var pap = request.Type == 0x706170;
        var selected = request.Selected;
        var selection = request.Selection;
        var route = selected?.Files.GetValueOrDefault(ResourceRequestRouter.Normalize(path));
        var rejected = request.Hint is not (AnimationHint.None or AnimationHint.Accepted);
        if (!rejected && route == null && selected == selection.Snapshot &&
            (pap || !ResourceRequestRouter.IsBaseSkeleton(path))) return false;

        var entry = AnimationEvent.From(pap ? "PAP" : "SKLB", selection) with
        {
            GamePath = path, Selected = selected?.Revision ?? 0,
            Reason = selection.Creating ? "Creating" : selection.Creation != null ? "Model" :
                selection.HasModel ? "Observed" : selection.Actor != null ? "Actor" : "Default",
            Hint = request.Hint == AnimationHint.None ? null : request.Hint.ToString(),
            Resource = NativeResourceHash.Request(route?.RequestPath ?? path),
            ModelId = request.Compatibility?.ModelId,
            Compatibility = request.Compatibility,
        };
        return pending.Writer.TryWrite(new(entry, pap && request.Compatibility == null &&
            route?.Kind == LocalRedirectKind.SourceFile ? route.Target : null));
    }

    private async Task Write(string directory, Action<Exception> failed)
    {
        StreamWriter? output = null;
        try
        {
            Directory.CreateDirectory(directory);
            var prior = Directory.EnumerateFiles(directory, "animation-*.jsonl")
                .GroupBy(path => Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path)))
                .Where(group => Guid.TryParseExact(group.Key.Split('-').Last(), "N", out _))
                .OrderByDescending(group => group.Key, StringComparer.Ordinal);
            foreach (var group in prior.Skip(3))
                foreach (var file in group)
                    try { File.Delete(file); } catch (IOException) { }
            var name = Path.Combine(directory, $"animation-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}");
            var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
            var modelIds = new Dictionary<string, uint?>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            while (await pending.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (var i = 0; i < 128 && pending.Reader.TryRead(out var item); i++)
                {
                    if (count % SegmentSize == 0)
                    {
                        output?.Dispose();
                        output = new StreamWriter($"{name}.{count / SegmentSize % 2}.jsonl");
                        modelIds.Clear();
                    }
                    var entry = item.Entry;
                    if (item.PapFile is { } file)
                    {
                        if (!modelIds.TryGetValue(file, out var id)) modelIds[file] = id = ReadModelId(file);
                        entry = entry with { ModelId = id };
                    }
                    output!.WriteLine(JsonSerializer.Serialize(entry, options));
                    count++;
                }
                output?.Flush();
            }
        }
        catch (Exception error)
        {
            pending.Writer.TryComplete();
            failed(error);
        }
        finally { output?.Dispose(); }
    }

    private static uint? ReadModelId(string file)
    {
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[12];
            input.ReadExactly(header);
            return header[..4].SequenceEqual("pap "u8) ? BinaryPrimitives.ReadUInt16LittleEndian(header[10..]) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        pending.Writer.TryComplete();
        return new(worker);
    }
}
