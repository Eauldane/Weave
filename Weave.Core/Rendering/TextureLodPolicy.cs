namespace Weave.Core;

public sealed record TextureLodPolicy
{
    public const int DefaultNear = 14, DefaultFar = 18, Maximum = 60;
    public bool Enabled { get; }
    public int Near { get; }
    public int Far { get; }
    public bool KeepSelf { get; }

    public TextureLodPolicy(bool enabled = false, int near = DefaultNear, int far = DefaultFar, bool keepSelf = true)
    {
        Enabled = enabled;
        Far = Math.Clamp(far, 3, Maximum);
        Near = Math.Clamp(near, 1, Far - 2);
        KeepSelf = keepSelf;
    }

    public sealed class Demand
    {
        private long? distantSince;
        public float Nearest { get; private set; }
        public bool Shared { get; private set; }
        public bool WantsFull { get; private set; } = true;
        public bool CanReduce { get; private set; }

        public void BeginScan()
        {
            Nearest = float.PositiveInfinity;
            Shared = false;
        }

        public void Observe(float distance, bool protect)
        {
            if (float.IsFinite(Nearest)) Shared = true;
            Nearest = protect || !float.IsFinite(distance) || distance < 0 ? 0 : Math.Min(Nearest, distance);
        }

        public void Resolve(TextureLodPolicy policy, long now)
        {
            WantsFull = !policy.Enabled || !float.IsFinite(Nearest) || Nearest <= policy.Near;
            if (WantsFull || Nearest < policy.Far) distantSince = null;
            else distantSince ??= now;
            CanReduce = distantSince is { } start && now - start >= 1500;
        }
    }
}

public sealed class TextureLodBudget
{
    public const long MiB = 1024 * 1024;
    public const long MaxIncoming = 96 * MiB;
    public const long MaxRetained = 2048 * MiB;
    public const int MaxSources = 192;
    public const int ReleaseDelay = 500;
    private readonly Queue<(long Until, long Bytes)> retiring = [];
    public long Retiring { get; private set; }
    private long nextUpgrade;

    public void Retire(long now, long bytes)
    {
        retiring.Enqueue((now + ReleaseDelay, bytes));
        Retiring += bytes;
    }

    public void Advance(long now)
    {
        while (retiring.TryPeek(out var item) && now >= item.Until)
        {
            Retiring -= item.Bytes;
            retiring.Dequeue();
        }
    }

    public bool CanStart(long now, bool upgrade, long bytes, long headroom, long incoming, int inFlight)
    {
        if (inFlight >= 3 || bytes <= 0 || bytes + incoming > MaxIncoming || (upgrade && now < nextUpgrade))
            return false;
        var margin = upgrade ? 32 * MiB : MaxIncoming + 32 * MiB;
        return headroom >= margin + incoming + bytes + Retiring;
    }

    public void StartedUpgrade(long now) => nextUpgrade = now + 60;
}
