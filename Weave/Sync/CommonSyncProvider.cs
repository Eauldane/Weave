using CommonSync.Contracts;
using System.Collections.Immutable;
using CommonSync.Providers;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

internal sealed class CommonSyncProvider : IDisposable
{
    private sealed class Backend(NativeResourceService resources, UserAutomation automation, ProviderRegistration registration) : IResourceProviderBackend<NativeResourceActor>
    {
        public NativeResourceActor? FindActor(ushort index) => resources.FindActor(index);
        public bool IsCurrent(NativeResourceActor actor) => resources.IsCurrent(actor);
        public LocalResourceCapture Capture(NativeResourceActor actor) => automation.CollectionsReady
            ? resources.CaptureResources(actor)
            : new(CaptureOutcome.Unavailable, 0, [], null, [new(6, IssueCode.Busy, "Restoring mod collections.")]);
        public CaptureResult Capture(NativeResourceActor actor, ImmutableArray<ushort> requested) => new(0, CaptureOutcome.Unavailable, null, [new(6, IssueCode.ResourceExchangeRequired, "Use CaptureResources.")]);
        public Task<ApplyResult> Stage(NativeResourceActor actor, ulong generation, string owner, LocalResourceBinding binding, Func<ulong> current, CancellationToken token) => resources.StageResources(actor, generation, owner, binding, current, token, registration.Scope!.Namespace);
        public Task<ApplyResult> Apply(NativeResourceActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> current, CancellationToken token) => resources.ActivateResources(actor, generation, owner, apply, current, token);
        public Task<ApplyResult> Redraw(NativeResourceActor actor, ulong generation, string owner, ulong request, Func<ulong> current, CancellationToken token) => resources.RedrawResources(actor, generation, owner, request, current, token);
        public Task<ApplyResult> Release(string owner) => resources.ReleaseResources(owner);
    }
    private readonly NativeResourceService resources;
    private readonly IFramework framework;
    private readonly ProviderConnection<NativeResourceActor> connection;
    private readonly List<Action> unregister = [];
    private bool disposed;

    public CommonSyncProvider(IDalamudPluginInterface plugin, IFramework framework, IPluginLog log, NativeResourceService resources,
        ModsPanel mods, UserAutomation automation)
    {
        this.resources = resources; this.framework = framework;
        var manifest = WeaveProviderManifest.Create(typeof(Plugin).Assembly.GetName().Version!.ToString()).Serialize();
        connection = new(plugin, framework, log, "Weave", WeaveProviderManifest.Prefix, manifest,
            (registration, dispatcher) => new ResourceProviderServer<NativeResourceActor>(registration, dispatcher, new Backend(resources, automation, registration)));
        try
        {
            var server = connection.Sessions;
            var prefix = WeaveProviderManifest.Prefix;
            var capture = plugin.GetIpcProvider<string, ushort, ulong, byte[], byte[]>($"{prefix}.Capture.V1"); capture.RegisterFunc(server.Capture); unregister.Add(capture.UnregisterFunc);
            var apply = plugin.GetIpcProvider<string, ushort, ulong, string, byte[], byte[]>($"{prefix}.Apply.V1"); apply.RegisterFunc(server.Apply); unregister.Add(apply.UnregisterFunc);
            var release = plugin.GetIpcProvider<string, string, byte[]>($"{prefix}.Release.V1"); release.RegisterFunc(server.Release); unregister.Add(release.UnregisterFunc);
            var captureResources = plugin.GetIpcProvider<string, ushort, ulong, byte[]>($"{prefix}.CaptureResources.V1"); captureResources.RegisterFunc(server.CaptureResources); unregister.Add(captureResources.UnregisterFunc);
            var bind = plugin.GetIpcProvider<string, ushort, ulong, string, byte[], byte[]>($"{prefix}.BindResources.V1"); bind.RegisterFunc(server.Bind); unregister.Add(bind.UnregisterFunc);
            var redraw = plugin.GetIpcProvider<string, ushort, ulong, string, ulong, byte[]>($"{prefix}.RequestRedraw.V1"); redraw.RegisterFunc(server.Redraw); unregister.Add(redraw.UnregisterFunc);
            ImmutableDictionary<Guid, ImportedMod>? listedMods = null;
            string[] installedPaths = [];
            var installed = plugin.GetIpcProvider<string, string[]?>($"{prefix}.GetInstalledResourcePaths.V1");
            installed.RegisterFunc(token =>
            {
                if (!server.IsRegistered(token) || mods.IsLoadingLibrary) return null;
                var definitions = mods.ModDefinitions;
                if (!ReferenceEquals(definitions, listedMods))
                {
                    installedPaths = definitions.Values.SelectMany(mod => mod.Definition.ResourceFiles())
                        .Where(file => file.Kind == LocalRedirectKind.SourceFile && !resources.Lods.Cache.IsRenderOnly(file.Target))
                        .Select(file => file.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    listedMods = definitions;
                }
                return installedPaths;
            });
            unregister.Add(installed.UnregisterFunc);
            Task<int> ConvertTextures(string[] paths, string[] hashes, Action<string, int, float> progress, CancellationToken token)
            {
                if (!framework.IsInFrameworkUpdateThread || disposed || mods.IsLoadingLibrary)
                    throw new InvalidOperationException("Weave's mod library is unavailable.");
                return resources.ConvertModTextures(mods.ModDefinitions, paths, hashes, progress, token);
            }
            var convert = plugin.GetIpcProvider<string[], string[], Action<string, int, float>, CancellationToken, Task<int>>("Weave.ConvertModTextures.V2");
            convert.RegisterFunc(ConvertTextures);
            unregister.Add(convert.UnregisterFunc);
            var legacy = plugin.GetIpcProvider<string[], string[], IProgress<(string, int)>, CancellationToken, Task<int>>("Weave.ConvertModTextures.V1");
            legacy.RegisterFunc((paths, hashes, progress, token) => ConvertTextures(paths, hashes,
                (path, index, fraction) => { if (fraction == 0) progress.Report((path, index)); }, token));
            unregister.Add(legacy.UnregisterFunc);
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
        connection.Dispose();
        foreach (var action in unregister) action(); unregister.Clear();
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        if (framework.IsInFrameworkUpdateThread) DisposeCore(); else _ = framework.RunOnFrameworkThread(DisposeCore);
    }
}
