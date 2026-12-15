using System.Collections.Immutable;
using System.Text.Json;
using CommonSync.Contracts;

namespace CommonSync.Providers;

public interface ICoordinatorApi
{
    (int Major, int Minor) ApiVersion();
    string Register(string internalName, string manifest);
    string Status(string token);
    void Unregister(string token);
    ulong ActorGeneration(ushort index);
    void Changed(string token, ushort index, ulong generation, byte[] modules);
}
public sealed record ProviderScope(long Epoch, string Token, Guid Namespace)
{
    public string Owner(string lease) => $"{Namespace:N}|{lease}";
}
public sealed class ProviderRegistration(ICoordinatorApi coordinator, string internalName, string manifest) : IDisposable
{
    private bool attempted, disposed;
    private long epoch = 1;
    public ProviderScope? Scope { get; private set; }
    public event Action<ProviderScope>? Invalidated;
    public event Action<Exception, string>? Diagnostic;

    public void Initialize()
    {
        if (disposed) return;
        try
        {
            if (Scope is { } current)
            {
                using var status = JsonDocument.Parse(coordinator.Status(current.Token));
                if (!IsCurrent(current) || status.RootElement.GetProperty("code").GetString() != "NotRegistered") return;
                CoordinatorDisposed();
            }
            if (disposed || attempted) return;
            var registeringEpoch = epoch;
            var version = coordinator.ApiVersion();
            if (disposed || registeringEpoch != epoch || version.Major != 1 || version.Minor < 0) return;
            attempted = true;
            using var result = JsonDocument.Parse(coordinator.Register(internalName, manifest));
            var root = result.RootElement;
            if (!root.GetProperty("success").GetBoolean())
            {
                var code = root.GetProperty("code").GetString();
                if (registeringEpoch == epoch && code is "NotLoaded" or "NotInstalled") attempted = false;
                Diagnostic?.Invoke(new InvalidOperationException($"{code}: {root.GetProperty("detail").GetString()}"), "CommonSync registration was rejected.");
                return;
            }
            var token = root.GetProperty("token").GetString();
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidDataException("Registration did not return a token.");
            if (disposed || registeringEpoch != epoch)
            {
                if (disposed && registeringEpoch == epoch) coordinator.Unregister(token);
                return;
            }
            Scope = new(epoch, token, Guid.NewGuid());
        }
        catch (Exception exception) { Diagnostic?.Invoke(exception, "CommonSync registration is unavailable."); }
    }
    public void CoordinatorDisposed()
    {
        if (disposed) return;
        var previous = Scope; Scope = null; attempted = false; epoch++;
        if (previous is not null) Invalidated?.Invoke(previous);
    }
    public bool IsCurrent(ProviderScope scope) => !disposed && ReferenceEquals(Scope, scope);
    public ulong ActorGeneration(ProviderScope scope, ushort index)
    {
        if (!IsCurrent(scope)) return 0;
        try
        {
            var generation = coordinator.ActorGeneration(index);
            return IsCurrent(scope) ? generation : 0;
        }
        catch (Exception exception) { Diagnostic?.Invoke(exception, "CommonSync actor generation is unavailable."); return 0; }
    }
    public bool NotifyChanged(ProviderScope scope, ushort index, ImmutableArray<ushort> modules)
    {
        var generation = ActorGeneration(scope, index);
        if (generation == 0) return false;
        try
        {
            var payload = ProviderCodec.EncodeModuleIds(modules);
            if (!IsCurrent(scope)) return false;
            coordinator.Changed(scope.Token, index, generation, payload); return true;
        }
        catch (Exception exception) { Diagnostic?.Invoke(exception, "CommonSync change notification failed."); return false; }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true; var previous = Scope; Scope = null;
        if (previous is null) return;
        try { Invalidated?.Invoke(previous); }
        finally
        {
            try { coordinator.Unregister(previous.Token); }
            catch (Exception exception) { Diagnostic?.Invoke(exception, "CommonSync unregistration failed."); }
        }
    }
}
