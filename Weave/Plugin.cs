using Dalamud.Game.Command;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ElezenTools;
using Lumina.Excel.Sheets;
using Weave.Core;
using Weave.Appearance;

namespace Weave;

public sealed partial class Plugin : IAsyncDalamudPlugin
{
    private readonly IDalamudPluginInterface plugin;
    private readonly ICommandManager commands;
    private readonly WindowSystem windows = new("Weave");
    private readonly MainWindow window;
    private readonly RenderProfilerWindow profiler;
    private readonly SettingsWindow settings;
    private readonly NativeResourceService resources;
    private readonly CommonSyncProvider sync;
    private readonly NativeAppearanceService appearance;
    private readonly AppearanceSyncProvider appearanceSync;
    private readonly UserAutomation automation;
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IChatGui chat;
    private readonly IPluginLog log;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IDataManager dataManager, IGameInteropProvider interop, ISigScanner scanner, IFramework framework, IPluginLog log, IObjectTable objects, ICondition conditions, IClientState client, ITargetManager targets, ITextureProvider textures, IGameGui gameGui, IChatGui chat, INotificationManager notifications)
    {
        plugin = pluginInterface; commands = commandManager; this.framework = framework;
        this.objects = objects; this.chat = chat; this.log = log;
        ElezenInit.Init(pluginInterface, this);
        var directory = pluginInterface.GetPluginConfigDirectory(); Directory.CreateDirectory(directory);
        var timelines = dataManager.GetExcelSheet<ActionTimeline>().Where(row => !row.Key.IsEmpty).Select(row => KeyValuePair.Create(row.Key.ToString(), row.RowId)).ToArray();
        var humans = dataManager.GetExcelSheet<ModelChara>().Where(row => row.Type == 1).Select(row => row.RowId).ToHashSet();
        uint[] mannequinRows = [1026228, 1026229, 1026986, 1026987, 1026988, 1026989, 1032291, 1032292, 1032293, 1032294, 1033046, 1033047, 1033658, 1033659, 1007137];
        var eventNpcs = dataManager.GetExcelSheet<ENpcResident>();
        var mannequins = mannequinRows.Where(eventNpcs.HasRow).ToHashSet();
        resources = new(interop, scanner, framework, log, path => dataManager.GetFile(path)?.Data, Path.Combine(directory, "generated"), objects, conditions, client, targets, timelines, humans, mannequins);
        resources.ScreenGui = gameGui;
        var config = plugin.GetPluginConfig() as WeaveSettings ?? new();
        resources.Lods.Enabled = config.SharedModelLods;
        resources.Lods.Distances.Policy = new(config.LodDistancePercent, config.KeepSelfNative, config.VanillaLodDistancePercent);
        resources.Lods.Cache.StartBackgroundScan(Path.Combine(directory, "..", "Snowcloak", "config.json"), SnowcloakModelReader.Open);
        resources.TexturePolicy = config.TexturePolicy();
        resources.AnimationPolicy = config.AnimationPolicy();
        resources.Colours.Enabled = config.CompressSyncedColours;
        var items = new GameItemModels(dataManager);
        appearance = new(objects, framework, log, items, client, conditions, interop, scanner);
        appearance.ScreenRebuild = resources.RebuildScreenActor;
        appearance.PinSyncedBodyResources = resources.PinSyncedBodyResources;
        appearance.CopyRelations = resources.AppearanceCopies;
        resources.CharacterCopied += (copy, source) => appearance.AssociateCopy(new(copy.Index, copy.ObjectId, copy.Address, copy.EntityId), new(source.Index, source.ObjectId, source.Address, source.EntityId));
        var customization = new GameCustomizationData(dataManager.Excel, path => dataManager.GetFile(path)?.Data, dataManager.FileExists);
        window = new(directory, new GameImcDefaults(path => dataManager.GetFile(path)?.Data), resources, appearance, items, customization, textures, targets); windows.AddWindow(window);
        settings = new(plugin, config, resources, log, new(window.Mods, resources, framework, log));
        windows.AddWindow(settings);
        automation = new(window.Mods, window.Appearance, resources, appearance, framework, log, dataManager, directory);
        sync = new(pluginInterface, framework, log, resources, window.Mods, automation);
        appearanceSync = new(pluginInterface, framework, log, appearance);
        profiler = new(framework, resources, log); windows.AddWindow(profiler);
        commands.AddHandler("/weave", new CommandInfo(OnCommand) { HelpMessage = "Open Weave. Use /weave settings or /weave profiler to open those windows." });
        plugin.UiBuilder.Draw += Draw; plugin.UiBuilder.OpenMainUi += Open; plugin.UiBuilder.OpenConfigUi += OpenSettings;
    }
    private void Draw() { window.PollOperations(); windows.Draw(); }
    private void Open() => window.IsOpen = true;
    private void OpenSettings() => settings.IsOpen = true;
    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 1 && args[0].Equals("settings", StringComparison.OrdinalIgnoreCase)) OpenSettings();
        else if (args.Length > 0 && args[0].Equals("profiler", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length == 1) profiler.IsOpen = !profiler.IsOpen;
            else chat.PrintError("[Weave] Usage: /weave profiler");
        }
        else if (args.Length == 0 || !args[0].Equals("redraw", StringComparison.OrdinalIgnoreCase)) Open();
        else if (args.Length == 1) _ = RedrawSelf();
        else if (args.Length == 2 && args[1].Equals("all", StringComparison.OrdinalIgnoreCase)) _ = RedrawAll();
        else chat.PrintError("[Weave] Usage: /weave redraw [all]");
    }
    private async Task RedrawAll()
    {
        try
        {
            if (disposal is not null) return;
            var results = await resources.RequestRedrawAll(CancellationToken.None);
            if (disposal is not null) return;
            if (results.Length == 0) { chat.PrintError("[Weave] No actors available to redraw."); return; }
            var completed = results.Count(result => result.Outcome == ActorRedrawOutcome.Ready);
            if (completed == results.Length) chat.Print("[Weave] Redraw all complete.");
            else chat.PrintError($"[Weave] Redraw all incomplete ({completed}/{results.Length} requests completed).");
        }
        catch (Exception exception)
        {
            log.Error(exception, "Could not redraw all actors.");
            if (disposal is null) chat.PrintError("[Weave] Redraw failed. See the Dalamud log.");
        }
    }
    private async Task RedrawSelf()
    {
        try
        {
            if (disposal is not null) return;
            var actor = await framework.RunOnFrameworkThread(() => objects.LocalPlayer is { } player ? resources.FindActor(player.ObjectIndex) : null);
            if (actor is null) { chat.PrintError("[Weave] Character unavailable."); return; }
            var result = await resources.RequestRedraw(actor, CancellationToken.None);
            if (disposal is not null) return;
            if (result.Outcome == ActorRedrawOutcome.Ready) chat.Print("[Weave] Redrawn.");
            else chat.PrintError($"[Weave] {result.Error ?? result.Outcome.ToString()}");
        }
        catch (Exception exception)
        {
            log.Error(exception, "Could not redraw your character.");
            if (disposal is null) chat.PrintError("[Weave] Redraw failed. See the Dalamud log.");
        }
    }
}
