using System.Threading.Channels;

namespace Weave.Core;

public sealed class TimelineCacheJournal : IAsyncDisposable
{
    private readonly TimelineCachePolicy policy;
    private readonly Action<TimelineCacheState> save;
    private readonly Action<Exception> failed;
    private readonly object gate = new();
    private readonly Channel<byte> changed = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task worker;
    private int disposed;

    public TimelineCacheJournal(TimelineCachePolicy policy, Action<TimelineCacheState> save, Action<Exception> failed)
    {
        this.policy = policy; this.save = save; this.failed = failed; policy.Changed += Changed;
        worker = Task.Run(Run);
    }
    private void Changed() => changed.Writer.TryWrite(0);
    private void Save() { lock (gate) save(policy.Capture()); }
    private async Task Run()
    {
        await foreach (var signal in changed.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            while (changed.Reader.TryRead(out _)) { }
            try { Save(); } catch (Exception exception) { failed(exception); }
        }
    }
    public Task Flush() => Task.Run(Save);
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) { policy.Changed -= Changed; changed.Writer.TryComplete(); }
        await worker.ConfigureAwait(false); await Flush().ConfigureAwait(false);
    }
}
