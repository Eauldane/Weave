namespace Weave.Core;

public sealed class ActorCopySetup
{
    private sealed class Frame(bool associated)
    {
        internal readonly bool Associated = associated;
        internal bool Consumed;
    }
    private readonly ThreadLocal<Frame?> active = new();
    private readonly ThreadLocal<HashSet<nint>> scheduled = new(() => []);
    public nint Setup(bool copyPlayer, Func<nint> original)
    {
        var previous = active.Value; var frame = new Frame(copyPlayer); active.Value = frame;
        try
        {
            var scheduler = original();
            if (scheduler != 0)
            {
                if (copyPlayer && !frame.Consumed) scheduled.Value!.Add(scheduler);
                else scheduled.Value!.Remove(scheduler);
            }
            return scheduler;
        }
        finally { active.Value = previous; }
    }
    public bool Consume(nint scheduler)
    {
        if (scheduled.Value!.Remove(scheduler)) return true;
        var frame = active.Value;
        if (frame is not { Associated: true, Consumed: false }) return false;
        frame.Consumed = true; return true;
    }
}
