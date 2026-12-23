using System.Collections.Concurrent;

namespace Weave.Core;

public readonly record struct LodIndexBuffer(nint Id, uint Bytes);
public readonly record struct LodMemory(int Models, int Buffers, long Bytes);

public sealed class LodBufferTracker
{
    private readonly ConcurrentDictionary<nint, (LodIndexBuffer First, LodIndexBuffer Second)> models = new();

    public void Update(nint model, LodIndexBuffer first, LodIndexBuffer second)
    {
        if (first.Id == 0 && second.Id == 0) Release(model);
        else models[model] = (first, second);
    }

    public void Release(nint model) => models.TryRemove(model, out _);

    public LodMemory Snapshot()
    {
        var seen = new HashSet<nint>();
        long bytes = 0;
        var count = 0;
        void Add(LodIndexBuffer buffer)
        {
            if (buffer.Id != 0 && seen.Add(buffer.Id)) bytes += buffer.Bytes;
        }
        foreach (var (_, pair) in models)
        {
            count++;
            Add(pair.First);
            Add(pair.Second);
        }
        return new(count, seen.Count, bytes);
    }
}
