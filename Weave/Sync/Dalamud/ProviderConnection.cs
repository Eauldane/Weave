using System.Collections.Concurrent;
using System.Collections.Immutable;
using CommonSync.Contracts;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace CommonSync.Providers;

public sealed class ProviderConnection<TActor> : IProviderDispatcher, IDisposable where TActor : class
{
    private sealed class Coordinator(IDalamudPluginInterface plugin, string prefix) : ICoordinatorApi
    {
        public (int Major, int Minor) ApiVersion() => plugin.GetIpcSubscriber<(int, int)>($"{prefix}.ApiVersion.V1").InvokeFunc();
        public string Register(string name, string manifest) => plugin.GetIpcSubscriber<string, string, string>($"{prefix}.RegisterProvider.V1").InvokeFunc(name, manifest);
        public string Status(string token) => plugin.GetIpcSubscriber<string, string>($"{prefix}.GetProviderStatus.V1").InvokeFunc(token);
        public void Unregister(string token) => plugin.GetIpcSubscriber<string, string>($"{prefix}.UnregisterProvider.V1").InvokeFunc(token);
        public ulong ActorGeneration(ushort index) => plugin.GetIpcSubscriber<ushort, ulong>($"{prefix}.GetActorGeneration.V1").InvokeFunc(index);
        public void Changed(string token, ushort index, ulong generation, byte[] modules) => plugin.GetIpcSubscriber<string, ushort, ulong, byte[], object>($"{prefix}.ProviderChanged.V1").InvokeAction(token, index, generation, modules);
    }
    private readonly CoordinatorDirectory directory;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ConcurrentQueue<Action> pending = new();
    private readonly ICallGateProvider<object> initialized, disposedEvent;
    private readonly ICallGateProvider<string, string, ulong, byte[], object> completed;
    private bool started, disposed;
    public ProviderSessions<TActor> Sessions { get; }
    public bool IsFrameworkThread => framework.IsInFrameworkUpdateThread;

    public ProviderConnection(IDalamudPluginInterface plugin, IFramework framework, IPluginLog log, string name, string prefix, string manifest,
        Func<ProviderRegistration, IProviderDispatcher, ProviderServer<TActor>> create)
    {
        this.framework = framework; this.log = log;
        Sessions = new(name, manifest, registration => create(registration, this));
        Sessions.Diagnostic += (exception, message) => log.Debug(exception, message);
        Sessions.Completed += Complete;
        directory = new(plugin, framework, error => log.Error(error, "CommonSync discovery failed."));
        directory.Added += id => Sessions.Connect(id.Instance, new Coordinator(plugin, id.Prefix));
        directory.Removed += id => Sessions.Disconnect(id.Instance);
        directory.Refreshed += Sessions.Refresh;
        initialized = plugin.GetIpcProvider<object>($"{prefix}.Initialized.V1"); disposedEvent = plugin.GetIpcProvider<object>($"{prefix}.Disposed.V1");
        completed = plugin.GetIpcProvider<string, string, ulong, byte[], object>($"{prefix}.ApplicationCompleted.V1");
        framework.Update += Update;
    }
    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) return; started = true;
        void Ready()
        {
            if (disposed) return;
            directory.Start();
            Send(initialized.SendMessage);
        }
        if (IsFrameworkThread) Ready(); else Post(Ready);
    }
    public void Post(Action action) { if (!disposed) pending.Enqueue(action); }
    private void Complete(string token, string lease, ulong request, byte[] result)
    {
        if (!disposed) Send(() => completed.SendMessage(token, lease, request, result));
    }
    public void Changed(ushort index, ImmutableArray<ushort> modules)
    {
        if (!disposed) Sessions.Changed(index, modules);
    }
    private void Update(IFramework update)
    {
        while (pending.TryDequeue(out var action))
            try { action(); }
            catch (Exception exception) { log.Error(exception, "CommonSync provider callback failed."); }
    }
    private void Send(Action action)
    {
        try { action(); }
        catch (Exception exception) { log.Error(exception, "CommonSync provider event failed."); }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        try { Sessions.Dispose(); Send(disposedEvent.SendMessage); }
        finally
        {
            directory.Dispose();
            framework.Update -= Update;
            while (pending.TryDequeue(out _)) { }
        }
    }
}
