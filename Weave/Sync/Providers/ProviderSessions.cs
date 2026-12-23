using System.Collections.Immutable;
using CommonSync.Contracts;

namespace CommonSync.Providers;

public sealed class ProviderSessions<TActor>(string internalName, string manifest,
    Func<ProviderRegistration, ProviderServer<TActor>> create) : IDisposable where TActor : class
{
    private sealed record Session(ProviderRegistration Registration, ProviderServer<TActor> Server);
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    public event Action<string, string, ulong, byte[]>? Completed;
    public event Action<Exception, string>? Diagnostic;

    public void Connect(string instance, ICoordinatorApi api)
    {
        if (sessions.ContainsKey(instance)) return;
        var registration = new ProviderRegistration(api, internalName, manifest);
        var server = create(registration);
        registration.Diagnostic += (error, message) => Diagnostic?.Invoke(error, message);
        registration.Invalidated += server.Invalidate;
        server.Diagnostic += error => Diagnostic?.Invoke(error, "CommonSync provider operation failed.");
        server.ApplicationCompleted += (lease, request, result) =>
        {
            if (registration.Scope is { } scope) Completed?.Invoke(scope.Token, lease, request, result);
        };
        sessions.Add(instance, new(registration, server));
        registration.Initialize();
    }

    public void Refresh()
    {
        foreach (var session in sessions.Values.ToArray()) session.Registration.Initialize();
    }

    public void Disconnect(string instance, bool unregister = false)
    {
        if (!sessions.Remove(instance, out var session)) return;
        if (!unregister) session.Registration.CoordinatorDisposed();
        session.Server.Dispose();
        session.Registration.Dispose();
    }

    public void Changed(ushort index, ImmutableArray<ushort> modules)
    {
        foreach (var session in sessions.Values.ToArray())
            if (session.Registration.Scope is { } scope) session.Registration.NotifyChanged(scope, index, modules);
    }

    public bool IsRegistered(string token) => Find(token) != null;

    private ProviderServer<TActor>? Find(string token)
    {
        ProviderServer<TActor>? match = null;
        foreach (var session in sessions.Values)
        {
            if (session.Registration.Scope is not { } scope || scope.Token != token) continue;
            if (match != null) return null;
            match = session.Server;
        }
        return match;
    }

    private static readonly Issue Unavailable = new(0, IssueCode.ProviderUnavailable, "Unknown coordinator registration.");
    private static byte[] Rejected(ulong request = 0) => ProviderCodec.Encode(new ApplyResult(request, ApplyOutcome.Rejected, [], [Unavailable]));

    private ProviderServer<TActor>? CaptureSource(string token, ushort index, out Issue issue)
    {
        var server = Find(token);
        issue = Unavailable;
        if (server == null || !sessions.Values.Any(session => session.Server.HasOverride(index))) return server;
        issue = new(0, IssueCode.Busy, "A temporary override is active on this actor.");
        return null;
    }

    public byte[] Capture(string token, ushort index, ulong generation, byte[] ids)
        => CaptureSource(token, index, out var issue)?.Capture(index, generation, ids) ?? ProviderCodec.Encode(new CaptureResult(0, CaptureOutcome.Unavailable, null, [issue]));
    public byte[] CaptureResources(string token, ushort index, ulong generation)
        => CaptureSource(token, index, out var issue)?.CaptureResources(index, generation) ?? ProviderCodec.Encode(new LocalResourceCapture(CaptureOutcome.Unavailable, 0, [], null, [issue]));
    public byte[] Apply(string token, ushort index, ulong generation, string lease, byte[] payload)
        => Find(token)?.Apply(index, generation, lease, payload) ?? Rejected();
    public byte[] Bind(string token, ushort index, ulong generation, string lease, byte[] payload)
        => Find(token)?.Bind(index, generation, lease, payload) ?? Rejected();
    public byte[] Redraw(string token, ushort index, ulong generation, string lease, ulong request)
        => Find(token)?.Redraw(index, generation, lease, request) ?? Rejected(request);
    public byte[] Release(string token, string lease) => Find(token)?.Release(lease) ?? Rejected();

    public void Dispose()
    {
        foreach (var instance in sessions.Keys.ToArray()) Disconnect(instance, unregister: true);
    }
}
