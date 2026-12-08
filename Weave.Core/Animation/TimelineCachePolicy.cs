using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Weave.Core;

public sealed record TimelineCacheState(ImmutableArray<string> Keys, ImmutableArray<uint> Ids);

public sealed class TimelineCachePolicy
{
    private const string Prefix = "chara/action/";
    private const string Extension = ".tmb";
    private readonly ConcurrentDictionary<string, byte> keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, byte> ids = [];
    private readonly object gate = new();
    private FrozenDictionary<string, ImmutableArray<uint>> index = FrozenDictionary<string, ImmutableArray<uint>>.Empty;
    internal event Action? Changed;

    public void Configure(IEnumerable<KeyValuePair<string, uint>> timelines)
    {
        var lookup = timelines.Where(p => !string.IsNullOrEmpty(p.Key) && p.Value != uint.MaxValue)
            .GroupBy(p => ResourceRequestRouter.Normalize(p.Key), StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.Select(p => p.Value).Distinct().ToImmutableArray(), StringComparer.Ordinal);
        var changed = false;
        lock (gate)
        {
            index = lookup;
            foreach (var key in keys.Keys)
                if (index.TryGetValue(key, out var values)) foreach (var id in values) changed |= ids.TryAdd(id, 0);
        }
        if (changed) Changed?.Invoke();
    }

    public void Observe(IEnumerable<string> paths)
    {
        var changed = false;
        lock (gate)
        {
            foreach (var path in paths)
            {
                var normalized = ResourceRequestRouter.Normalize(path);
                if (!normalized.StartsWith(Prefix, StringComparison.Ordinal) || !normalized.EndsWith(Extension, StringComparison.Ordinal) || normalized.Length <= Prefix.Length + Extension.Length) continue;
                var key = normalized[Prefix.Length..^Extension.Length]; changed |= keys.TryAdd(key, 0);
                if (index.TryGetValue(key, out var values)) foreach (var id in values) changed |= ids.TryAdd(id, 0);
            }
        }
        if (changed) Changed?.Invoke();
    }
    public bool Bypass(string? key, uint id)
    {
        if (id != uint.MaxValue && ids.ContainsKey(id)) return true;
        if (string.IsNullOrEmpty(key) || !keys.ContainsKey(ResourceRequestRouter.Normalize(key))) return false;
        var changed = false;
        if (id != uint.MaxValue) lock (gate) changed = ids.TryAdd(id, 0);
        if (changed) Changed?.Invoke();
        return true;
    }
    public TimelineCacheState Capture()
    {
        lock (gate) return new(keys.Keys.Order(StringComparer.Ordinal).ToImmutableArray(), ids.Keys.Order().ToImmutableArray());
    }
    public void Restore(TimelineCacheState state)
    {
        Observe(state.Keys.Select(key => Prefix + key + Extension)); var changed = false;
        lock (gate) foreach (var id in state.Ids) if (id != uint.MaxValue) changed |= ids.TryAdd(id, 0);
        if (changed) Changed?.Invoke();
    }
}
