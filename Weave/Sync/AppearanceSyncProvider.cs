using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using CommonSync.Dalamud;
using CommonSync.Providers;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Weave.Appearance;

public sealed class AppearanceSyncProvider : IDisposable
{
    private sealed class Backend(NativeAppearanceService appearance) : IAppearanceProviderBackend<NativeActor>
    {
        public NativeActor? FindActor(ushort index) => appearance.FindActor(index);
        public bool IsCurrent(NativeActor actor) => appearance.IsCurrent(actor);
        public CaptureResult Capture(NativeActor actor, ImmutableArray<ushort> requested) => appearance.CaptureAppearance(actor, requested);
        public Task<ApplyResult> Apply(NativeActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> current, CancellationToken token)
            => appearance.ApplyTemporaryAppearance(actor, generation, owner, apply, current, token);
        public Task<ApplyResult> Release(string owner) => appearance.ReleaseTemporaryAppearance(owner);
    }
    private readonly NativeAppearanceService appearance;
    private readonly IFramework framework;
    private readonly ProviderConnection connection;
    private readonly AppearanceProviderServer<NativeActor> server;
    private readonly List<Action> unregister = [];
    private bool disposed;
    public AppearanceSyncProvider(IDalamudPluginInterface plugin, IFramework framework, IPluginLog log, NativeAppearanceService appearance)
    {
        this.appearance = appearance; this.framework = framework;
        var manifest = AppearanceProviderManifest.Create(typeof(AppearanceSyncProvider).Assembly.GetName().Version!.ToString()).Serialize();
        connection = new(plugin, framework, log, "Weave", AppearanceProviderManifest.Prefix, manifest);
        server = new(connection.Registration, connection, new Backend(appearance));
        server.Diagnostic += error => log.Error(error, "CommonSync appearance operation failed.");
        server.ApplicationCompleted += connection.Complete; connection.Registration.Invalidated += server.Invalidate;
        try
        {
            var prefix = AppearanceProviderManifest.Prefix;
            var capture = plugin.GetIpcProvider<ushort, ulong, byte[], byte[]>($"{prefix}.Capture.V1"); capture.RegisterFunc(server.Capture); unregister.Add(capture.UnregisterFunc);
            var apply = plugin.GetIpcProvider<ushort, ulong, string, byte[], byte[]>($"{prefix}.Apply.V1"); apply.RegisterFunc(server.Apply); unregister.Add(apply.UnregisterFunc);
            var release = plugin.GetIpcProvider<string, byte[]>($"{prefix}.Release.V1"); release.RegisterFunc(server.Release); unregister.Add(release.UnregisterFunc);
            appearance.LocalChanged += LocalChanged;
            connection.Start();
        }
        catch { DisposeCore(); throw; }
    }
    private void LocalChanged(NativeActor actor)
    {
        if (appearance.IsCurrent(actor) && actor.Index is >= 0 and <= ushort.MaxValue) connection.Changed((ushort)actor.Index, [1, 2, 3, 4, 5]);
    }
    private void DisposeCore()
    {
        appearance.LocalChanged -= LocalChanged;
        server.Dispose(); connection.Dispose();
        server.ApplicationCompleted -= connection.Complete; connection.Registration.Invalidated -= server.Invalidate;
        foreach (var action in unregister) action(); unregister.Clear();
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        if (framework.IsInFrameworkUpdateThread) DisposeCore(); else _ = framework.RunOnFrameworkThread(DisposeCore);
    }
}
