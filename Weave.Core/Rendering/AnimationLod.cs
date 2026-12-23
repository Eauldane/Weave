namespace Weave.Core;

public sealed record AnimationLodPolicy
{
    public const int DefaultTwo = 10, DefaultThree = 20, DefaultFour = 35, Maximum = 60;
    public bool Enabled { get; }
    public int TwoFrames { get; }
    public int ThreeFrames { get; }
    public int FourFrames { get; }

    public AnimationLodPolicy(bool enabled = false, int twoFrames = DefaultTwo,
        int threeFrames = DefaultThree, int fourFrames = DefaultFour)
    {
        Enabled = enabled;
        if (twoFrames < 1 || twoFrames >= threeFrames || threeFrames >= fourFrames || fourFrames > Maximum)
            (twoFrames, threeFrames, fourFrames) = (DefaultTwo, DefaultThree, DefaultFour);
        TwoFrames = twoFrames;
        ThreeFrames = threeFrames;
        FourFrames = fourFrames;
    }

    public int Period(float squaredDistance)
        => !Enabled || !float.IsFinite(squaredDistance) || squaredDistance < TwoFrames * TwoFrames ? 1
            : squaredDistance < ThreeFrames * ThreeFrames ? 2 : squaredDistance < FourFrames * FourFrames ? 3 : 4;
}

public struct AnimationLod
{
    private long generation, lastFrame;
    private nint draw, skeleton, partials;
    private int period, missed;

    // Stagger players across frames. Never stack our skips indefinitely on top
    // of the game's own sampling cadence, even if the two are out of phase.
    public bool RequestSkip(long frame, int index, long actor, nint owner, nint root, nint parts, int interval)
    {
        var stable = lastFrame == frame - 1 && generation == actor && draw == owner
            && skeleton == root && partials == parts && period == interval;
        if (!stable) missed = 0;
        lastFrame = frame;
        generation = actor;
        draw = owner;
        skeleton = root;
        partials = parts;
        period = interval;
        return stable && interval > 1 && missed < interval - 1 && (frame + index / 2) % interval != 0;
    }

    public void Observe(bool sampled) => missed = sampled ? 0 : Math.Min(missed + 1, 4);
}
