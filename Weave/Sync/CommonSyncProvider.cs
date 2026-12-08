using CommonSync.Contracts;
using System.Collections.Immutable;
using CommonSync.Dalamud;
using CommonSync.Providers;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

internal sealed class CommonSyncProvider : IDisposable
{
    private sealed class Backend(NativeResourceService resources) : IResourceProviderBackend<NativeResourceActor>
    {
        public NativeResourceActor? FindActor(ushort index) => resources.FindActor(index);
        public bool IsCurrent(NativeResourceActor actor) => resources.IsCurrent(actor);
        public LocalResourceCapture Capture(NativeResourceActor actor) => resources.CaptureResources(actor);
        public CaptureResult Capture(NativeResourceActor actor, ImmutableArray<ushort> requested) => new(0, CaptureOutcome.Unavailable, null, [new(6, IssueCode.ResourceExchangeRequired, "Use CaptureResources.")]);
        public Task<ApplyResult> Stage(NativeResourceActor actor, ulong generation, string owner, LocalResourceBinding binding, Func<ulong> current, CancellationToken token) => resources.StageResources(actor, generation, owner, binding, current, token);
        public Task<ApplyResult> Apply(NativeResourceActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> current, CancellationToken token) => resources.ActivateResources(actor, generation, owner, apply, current, token);
        public Task<ApplyResult> Redraw(NativeResourceActor actor, ulong generation, string owner, ulong request, Func<ulong> current, CancellationToken token) => resources.RedrawResources(actor, generation, owner, request, current, token);
        public Task<ApplyResult> Release(string owner) => resources.ReleaseResources(owner);
    }
    private readonly NativeResourceService resources;
    private readonly IFramework framework;
    private readonly ProviderConnection connection;
    private readonly ResourceProviderServer<NativeResourceActor> server;
    private readonly List<Action> unregister = [];
    private bool disposed;

    public CommonSyncProvider(IDalamudPluginInterface plugin, IFramework framework, IPluginLog log, NativeResourceService resources, ModsPanel mods)
    {
        this.resources = resources; this.framework = framework;
        var manifest = WeaveProviderManifest.Create(typeof(Plugin).Assembly.GetName().Version!.ToString()).Serialize();
        connection = new(plugin, framework, log, "Weave", WeaveProviderManifest.Prefix, manifest);
        server = new(connection.Registration, connection, new Backend(resources));
        server.Diagnostic += exception => log.Error(exception, "CommonSync resource operation failed.");
        server.ApplicationCompleted += connection.Complete; connection.Registration.Invalidated += server.Invalidate;
        try
        {
            var prefix = WeaveProviderManifest.Prefix;
            var capture = plugin.GetIpcProvider<ushort, ulong, byte[], byte[]>($"{prefix}.Capture.V1"); capture.RegisterFunc(server.Capture); unregister.Add(capture.UnregisterFunc);
            var apply = plugin.GetIpcProvider<ushort, ulong, string, byte[], byte[]>($"{prefix}.Apply.V1"); apply.RegisterFunc(server.Apply); unregister.Add(apply.UnregisterFunc);
            var release = plugin.GetIpcProvider<string, byte[]>($"{prefix}.Release.V1"); release.RegisterFunc(server.Release); unregister.Add(release.UnregisterFunc);
            var captureResources = plugin.GetIpcProvider<ushort, ulong, byte[]>($"{prefix}.CaptureResources.V1"); captureResources.RegisterFunc(server.CaptureResources); unregister.Add(captureResources.UnregisterFunc);
            var bind = plugin.GetIpcProvider<ushort, ulong, string, byte[], byte[]>($"{prefix}.BindResources.V1"); bind.RegisterFunc(server.Bind); unregister.Add(bind.UnregisterFunc);
            var redraw = plugin.GetIpcProvider<ushort, ulong, string, ulong, byte[]>($"{prefix}.RequestRedraw.V1"); redraw.RegisterFunc(server.Redraw); unregister.Add(redraw.UnregisterFunc);
            ImmutableDictionary<Guid, ImportedMod>? listedMods = null;
            string[] installedPaths = [];
            var installed = plugin.GetIpcProvider<string[]?>($"{prefix}.GetInstalledResourcePaths.V1");
            installed.RegisterFunc(() =>
            {
                if (mods.IsLoadingLibrary) return null;
                var definitions = mods.ModDefinitions;
                if (!ReferenceEquals(definitions, listedMods))
                {
                    installedPaths = definitions.Values.SelectMany(mod => mod.Definition.ResourceFiles())
                        .Where(file => file.Kind == LocalRedirectKind.SourceFile)
                        .Select(file => file.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    listedMods = definitions;
                }
                return installedPaths;
            });
            unregister.Add(installed.UnregisterFunc);
            resources.LocalChanged += LocalChanged;
            connection.Start();
        }
        catch { DisposeCore(); throw; }
    }
    private void LocalChanged(ActorResourceActor actor)
    {
        if (actor.Identity.Index is >= 0 and <= ushort.MaxValue && actor.IsAlive) connection.Changed((ushort)actor.Identity.Index, [6, 7]);
    }
    private void DisposeCore()
    {
        resources.LocalChanged -= LocalChanged;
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
