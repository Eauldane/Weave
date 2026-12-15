using System.Collections.Concurrent;
using System.Collections.Immutable;
using CommonSync.Providers;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace CommonSync.Dalamud;

public sealed class ProviderConnection : IProviderDispatcher, IDisposable
{
    private sealed class Coordinator(IDalamudPluginInterface plugin) : ICoordinatorApi
    {
        public (int Major, int Minor) ApiVersion() => plugin.GetIpcSubscriber<(int, int)>("CommonSync.ApiVersion.V1").InvokeFunc();
        public string Register(string name, string manifest) => plugin.GetIpcSubscriber<string, string, string>("CommonSync.RegisterProvider.V1").InvokeFunc(name, manifest);
        public string Status(string token) => plugin.GetIpcSubscriber<string, string>("CommonSync.GetProviderStatus.V1").InvokeFunc(token);
        public void Unregister(string token) => plugin.GetIpcSubscriber<string, string>("CommonSync.UnregisterProvider.V1").InvokeFunc(token);
        public ulong ActorGeneration(ushort index) => plugin.GetIpcSubscriber<ushort, ulong>("CommonSync.GetActorGeneration.V1").InvokeFunc(index);
        public void Changed(string token, ushort index, ulong generation, byte[] modules) => plugin.GetIpcSubscriber<string, ushort, ulong, byte[], object>("CommonSync.ProviderChanged.V1").InvokeAction(token, index, generation, modules);
    }
    private readonly IDalamudPluginInterface plugin;
    private readonly string internalName;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ConcurrentQueue<Action> pending = new();
    private readonly ICallGateSubscriber<object> coordinatorInitialized, coordinatorDisposed;
    private readonly ICallGateProvider<object> initialized, disposedEvent;
    private readonly ICallGateProvider<string, ulong, byte[], object> completed;
    private bool started, disposed;
    public ProviderRegistration Registration { get; }
    public bool IsFrameworkThread => framework.IsInFrameworkUpdateThread;

    public ProviderConnection(IDalamudPluginInterface plugin, IFramework framework, IPluginLog log, string name, string prefix, string manifest)
    {
        this.plugin = plugin; internalName = name;
        this.framework = framework; this.log = log;
        Registration = new(new Coordinator(plugin), name, manifest);
        Registration.Diagnostic += (exception, message) => log.Debug(exception, message);
        coordinatorInitialized = plugin.GetIpcSubscriber<object>("CommonSync.Initialized.V1");
        coordinatorDisposed = plugin.GetIpcSubscriber<object>("CommonSync.Disposed.V1");
        initialized = plugin.GetIpcProvider<object>($"{prefix}.Initialized.V1"); disposedEvent = plugin.GetIpcProvider<object>($"{prefix}.Disposed.V1");
        completed = plugin.GetIpcProvider<string, ulong, byte[], object>($"{prefix}.ApplicationCompleted.V1");
        framework.Update += Update;
    }
    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) return; started = true;
        plugin.ActivePluginsChanged += OnPluginsChanged;
        coordinatorInitialized.Subscribe(OnInitialized); coordinatorDisposed.Subscribe(OnDisposed);
        void Ready() { Registration.Initialize(); Send(initialized.SendMessage); }
        if (IsFrameworkThread) Ready(); else Post(Ready);
    }
    private void OnPluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.Kind == PluginListInvalidationKind.Loaded && args.AffectedInternalNames.Contains(internalName))
            Post(Registration.Initialize);
    }
    private void OnInitialized() { if (IsFrameworkThread) Registration.Initialize(); else Post(Registration.Initialize); }
    private void OnDisposed() { if (IsFrameworkThread) Registration.CoordinatorDisposed(); else Post(Registration.CoordinatorDisposed); }
    public void Post(Action action) { if (!disposed) pending.Enqueue(action); }
    public void Complete(string lease, ulong request, byte[] result)
    {
        if (!disposed) Send(() => completed.SendMessage(lease, request, result));
    }
    public void Changed(ushort index, ImmutableArray<ushort> modules)
    {
        if (!disposed && Registration.Scope is { } scope) Registration.NotifyChanged(scope, index, modules);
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
        plugin.ActivePluginsChanged -= OnPluginsChanged;
        coordinatorInitialized.Unsubscribe(OnInitialized); coordinatorDisposed.Unsubscribe(OnDisposed);
        try { Registration.Dispose(); Send(disposedEvent.SendMessage); }
        finally
        {
            framework.Update -= Update;
            while (pending.TryDequeue(out _)) { }
        }
    }
}
