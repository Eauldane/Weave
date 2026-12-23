using System.Collections.Concurrent;

namespace Weave.Core;

public sealed class TextureTrace
{
    private readonly ConcurrentDictionary<nint, TextureLifetime> live = new();
    private int serial, reads, syncReads, loaded, changed, openFailed, missing, retained, readyAgain, failedAgain, retired;
    private int seen, flagged, up, down, replaced, both;
    private TextureTransition? lastUp, lastDown;

    public TextureLifetime Identify(nint handle)
        => live.GetOrAdd(handle, static (_, trace) => new(Interlocked.Increment(ref trace.serial)), this);

    public void Forget(nint handle)
    {
        if (live.TryRemove(handle, out var lifetime))
            Interlocked.Add(ref retired, Interlocked.Exchange(ref lifetime.Missing, 0));
    }
    
    public void Reread(nint handle, bool sync, bool failedOpen, byte state, nint before, nint after)
    {
        Interlocked.Increment(ref reads);
        if (sync) Interlocked.Increment(ref syncReads);
        if (state == 7)
        {
            Interlocked.Increment(ref loaded);
            if (before != 0 && after != 0 && before != after) Interlocked.Increment(ref changed);
        }
        if (!failedOpen) return;
        Interlocked.Increment(ref openFailed);
        if (state != 9) return;
        Interlocked.Increment(ref missing);
        if (before != 0 && before == after) Interlocked.Increment(ref retained);
        Interlocked.Increment(ref Identify(handle).Missing);
    }

    public void ObserveBinding(nint handle, byte state)
    {
        if (Volatile.Read(ref missing) == 0 || state is < 7 or > 13 || !live.TryGetValue(handle, out var lifetime)
            || Volatile.Read(ref lifetime.Missing) == 0) return;
        var count = Interlocked.Exchange(ref lifetime.Missing, 0);
        if (state == 7) Interlocked.Add(ref readyAgain, count);
        else Interlocked.Add(ref failedAgain, count);
    }

    internal TextureReport Summarize(ReadOnlySpan<TextureObservation> observations)
    {
        int visible = 0, enabled = 0, multiple = 0, selectable = 0, reduced = 0;
        var levels = new int[3];
        var frame = new HashSet<TextureLifetime>();
        foreach (ref readonly var item in observations)
        {
            if (item.Binding.Lifetime is not { } lifetime || !frame.Add(lifetime)) continue;
            visible++;
            if (item.Binding.MultipleLevels) multiple++;
            if (item.Header.ChangeLod)
            {
                enabled++;
                if (!lifetime.Flagged) { lifetime.Flagged = true; flagged++; }
                if (item.Binding.MultipleLevels) selectable++;
                if (item.Binding.Level < 3) levels[item.Binding.Level]++;
            }
            if (item.Width < item.Header.Width || item.Height < item.Header.Height) reduced++;
            var current = new TextureSize(item.Width, item.Height, item.Mips);
            var prior = lifetime.Size;
            if (lifetime.Texture == 0) seen++;
            else if (item.Texture != lifetime.Texture)
            {
                var old = lifetime.Directions;
                if (current.Pixels > prior.Pixels)
                {
                    up++;
                    lifetime.Directions |= 1;
                    lastUp = new(lifetime.Id, prior, current);
                }
                else if (current.Pixels < prior.Pixels)
                {
                    down++;
                    lifetime.Directions |= 2;
                    lastDown = new(lifetime.Id, prior, current);
                }
                else replaced++;
                if (old != 3 && lifetime.Directions == 3) both++;
            }
            lifetime.Texture = item.Texture;
            lifetime.Size = current;
        }
        return new(visible, enabled, multiple, selectable, reduced, new(levels[0], levels[1], levels[2]),
            seen, flagged, up, down, replaced, both, lastUp, lastDown, reads, syncReads, loaded, changed,
            openFailed, missing, retained, readyAgain, failedAgain, retired);
    }
}

public sealed class TextureLifetime(int id)
{
    internal readonly int Id = id;
    internal nint Texture;
    internal TextureSize Size;
    internal bool Flagged;
    internal int Directions, Missing;
}

public readonly record struct TextureBinding(TextureLifetime? Lifetime, byte Level, bool MultipleLevels);
public readonly record struct TextureSize(uint Width, uint Height, byte Mips)
{
    internal ulong Pixels => (ulong)Width * Height;
}
public sealed record TextureTransition(int Handle, TextureSize From, TextureSize To);
public sealed record TextureReport(int Visible, int Enabled, int Multiple, int Selectable, int Reduced, LodCounts Levels,
    int Seen, int Flagged, int Up, int Down, int Other, int Both, TextureTransition? LastUp, TextureTransition? LastDown,
    int Reads, int SyncReads, int Loaded, int Changed, int FailedOpen, int Missing, int Retained,
    int ReadyAgain, int FailedAgain, int Retired);
