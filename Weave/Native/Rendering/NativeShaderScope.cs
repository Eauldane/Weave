using System.Diagnostics;

namespace Weave;

internal sealed class ShaderTimings
{
    internal long Calls, Changes, Waits, WaitTicks;
}

internal unsafe ref struct NativeShaderScope
{
    private readonly nint* address;
    private readonly nint previous;
    private object? gate;

    internal NativeShaderScope(nint* address, nint shader, object gate, ShaderTimings? sample = null)
    {
        this.address = null; previous = 0; this.gate = null;
        if (address == null || shader == 0) return;
        // Even a stock draw must exclude a concurrent substitution in the same slot
        if (sample == null) Monitor.Enter(gate);
        else
        {
            Interlocked.Increment(ref sample.Calls);
            if (!Monitor.TryEnter(gate))
            {
                var start = Stopwatch.GetTimestamp();
                Monitor.Enter(gate);
                Interlocked.Add(ref sample.WaitTicks, Stopwatch.GetTimestamp() - start);
                Interlocked.Increment(ref sample.Waits);
            }
        }
        this.gate = gate;
        previous = *address;
        if (previous == shader) return;
        this.address = address;
        *address = shader;
        if (sample != null) Interlocked.Increment(ref sample.Changes);
    }
    public void Dispose()
    {
        if (gate is not { } held) return;
        if (address != null) *address = previous;
        gate = null;
        Monitor.Exit(held);
    }
}
