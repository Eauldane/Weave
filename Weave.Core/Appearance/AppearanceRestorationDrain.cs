namespace Weave.Appearance.Core;

public sealed class AppearanceRestorationDrain(IEnumerable<AppearanceActor> actors, Task ready, Task mutations,
    Func<AppearanceActor, bool> current, Func<AppearanceActor, bool> restore, Func<bool> effectsPending,
    Action<Exception> failed, TimeSpan timeout)
{
    private readonly HashSet<AppearanceActor> remaining = actors.ToHashSet();
    private TimeSpan? started;
    private bool completed;

    public bool Tick(TimeSpan now)
    {
        if (completed) return true;
        if (!ready.IsCompleted || !mutations.IsCompleted) return false;
        if (ready.IsFaulted || mutations.IsFaulted || ready.IsCanceled || mutations.IsCanceled)
        {
            failed((Exception?)ready.Exception ?? (Exception?)mutations.Exception ?? new InvalidOperationException("Appearance restoration prerequisites were cancelled."));
            completed = true; return true;
        }
        started ??= now;
        foreach (var actor in remaining.ToArray())
        {
            try
            {
                if (!actor.IsAlive || !current(actor) || restore(actor)) remaining.Remove(actor);
            }
            catch (Exception exception) { remaining.Remove(actor); failed(exception); }
        }
        if (remaining.Count == 0 && !effectsPending()) { completed = true; return true; }
        if (now - started.Value < timeout) return false;
        failed(new TimeoutException("Appearance restoration timed out during unload."));
        remaining.Clear(); completed = true; return true;
    }
}
