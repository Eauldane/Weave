namespace Weave;

internal unsafe ref struct NativeShaderScope
{
    private readonly nint* address;
    private readonly nint previous;
    private object? gate;

    internal NativeShaderScope(nint* address, nint shader, object gate)
    {
        this.address = address; previous = 0; this.gate = null;
        if (address == null || shader == 0) return;
        Monitor.Enter(gate); this.gate = gate; previous = *address; *address = shader;
    }
    public void Dispose()
    {
        if (gate is not { } held) return;
        *address = previous; gate = null; Monitor.Exit(held);
    }
}
