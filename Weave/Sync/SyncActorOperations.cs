using System.Runtime.CompilerServices;

namespace Weave;

internal sealed class SyncActorOperations : IDisposable
{
    private static readonly ConditionalWeakTable<object, SemaphoreSlim> Gates = new();
    private readonly SemaphoreSlim gate;

    private SyncActorOperations(SemaphoreSlim gate) => this.gate = gate;

    public static async Task<SyncActorOperations> Enter(object actor, CancellationToken token)
    {
        var gate = Gates.GetValue(actor, static _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        return new(gate);
    }

    public void Dispose() => gate.Release();
}
