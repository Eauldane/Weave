using ElezenTools;

namespace Weave;

public sealed partial class Plugin
{
    private Task? disposal;

    public Task LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(disposal ??= StopAsync());

    private async Task StopAsync()
    {
        await framework.RunOnFrameworkThread(() =>
        {
            plugin.UiBuilder.Draw -= Draw; plugin.UiBuilder.OpenMainUi -= Open; plugin.UiBuilder.OpenConfigUi -= Open;
            commands.RemoveHandler("/weave"); automation.Dispose(); profiler.Dispose(); windows.RemoveAllWindows(); window.Dispose(); appearanceSync.Dispose(); sync.Dispose();
            appearance.Dispose(resources.AssignmentsCleared); resources.Dispose(appearance.Stopped);
        }).ConfigureAwait(false);
        var stopped = Task.WhenAll(appearance.Stopped, resources.Stopped);
        while (!stopped.IsCompleted)
        {
            if (framework.IsFrameworkUnloading)
                await framework.RunOnFrameworkThread(() => { appearance.PollStop(); resources.PollStop(); }).ConfigureAwait(false);
            await Task.WhenAny(stopped, Task.Delay(25)).ConfigureAwait(false);
        }
        await stopped.ConfigureAwait(false);
        await framework.RunOnFrameworkThread(ElezenInit.Dispose).ConfigureAwait(false);
    }
}
