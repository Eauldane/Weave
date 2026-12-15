using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Plugin.Services;
using ElezenTools.UI;
using Weave.Appearance;
using Weave.Core;

namespace Weave;

public sealed class MainWindow : Window, IDisposable
{
    private static readonly ModernPalette Palette = ModernPalette.Default with
    {
        Accent = new(0.31f, 0.79f, 0.69f, 1), CompactBg = new(0.045f, 0.065f, 0.065f, 1),
        TitleBg = new(0.045f, 0.07f, 0.065f, 1), TitleBgActive = new(0.065f, 0.14f, 0.125f, 1),
        Button = new(0.14f, 0.18f, 0.18f, 1), ButtonHovered = new(0.20f, 0.27f, 0.25f, 1), ButtonActive = new(0.18f, 0.34f, 0.29f, 1),
        TabActive = new(0.12f, 0.34f, 0.29f, 1), TabHovered = new(0.18f, 0.44f, 0.37f, 1),
    };
    private readonly ModsPanel mods;
    private readonly AppearancePanel appearance;
    private readonly NativeAppearanceService actors;
    private readonly GameCustomizationData customization;
    private readonly ITargetManager targets;
    private readonly FileDialogManager dialogs = new();
    private NativeActor? selected;
    private NativeActor? designTarget;
    private string actorSearch = string.Empty;
    private string section = "Mods";
    private IDisposable? theme;
    internal ModsPanel Mods => mods;
    internal AppearancePanel Appearance => appearance;

    public MainWindow(string directory, IImcDefaults defaults, NativeResourceService resources, NativeAppearanceService actors, GameItemModels items, GameCustomizationData customization, ITextureProvider textures, ITargetManager targets) : base("Weave###Weave.Main")
    {
        this.actors = actors; this.targets = targets; this.customization = customization;
        mods = new(directory, defaults, resources, dialogs, items, customization, textures); appearance = new(Path.Combine(directory, "appearance.css"), actors, items, customization, textures, dialogs);
        mods.AvailableDesigns = () => appearance.Designs;
        mods.CurrentTargetIndex = () => targets.Target?.ObjectIndex;
        appearance.IsGearModded = resources.IsGearModded;
        appearance.DesignModChoices = mods.DesignModChoices;
        Size = new(1100, 740); SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new() { MinimumSize = new(850, 560), MaximumSize = new(float.MaxValue, float.MaxValue) };
        Flags |= ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
    }
    public override void PreDraw() { theme = ModernTheme.Push(Palette); ModernWindowStyle.PushTitleBar(); }
    public override void PostDraw() { ModernWindowStyle.PopTitleBar(); theme?.Dispose(); theme = null; }
    public void PollOperations() { mods.Update(); appearance.Update(); }
    public override void Draw()
    {
        using var style = ModernWindowStyle.PushContentPalette();
        section = ModernTabBar.Draw("WeaveSections", ["Mods", "Appearance", "Collections", "Changes", "Automation", "Advanced"], section);
        ImGui.Spacing(); ImGui.PushID(section);
        if (section == "Appearance")
        {
            var available = actors.Actors();
            if (selected is not null) selected = available.FirstOrDefault(a => a.Generation == selected.Generation);
            selected ??= actors.LocalPlayer;
            mods.SelectActor(selected); appearance.SelectActor(selected);
            appearance.Draw(available, actors.LocalPlayer, targets.Target is { } target ? available.FirstOrDefault(a => a.Address == target.Address) : null,
                actor => { selected = actor; mods.SelectActor(actor); appearance.SelectActor(actor); },
                () => { DrawActor(ref designTarget, "Apply to"); return designTarget; });
        }
        else mods.Draw(section, () => { DrawActor(ref selected); mods.SelectActor(selected); },
            (section is "Mods" or "Changes") && !appearance.Busy && actors.LocalPlayer is { } player
                ? (item, token) => ApplyChangedObject(player, item, token) : null);
        if (mods.ConsumeLibraryFocus()) section = "Mods";
        if (mods.ConsumeSectionRequest() is { } requested) section = requested;
        if (appearance.ConsumeEditorFocus()) section = "Appearance";
        ImGui.PopID();
        dialogs.Draw();
    }

    private Task ApplyChangedObject(NativeActor player, ModsPanel.ChangedObject item, CancellationToken token)
        => item.Equipment is { } equipment ? actors.ApplyChangedItem(player, equipment.Id, equipment.Slot, token)
            : item.Customization is { Part: "Hair" } hair ? actors.ApplyChangedHair(player, hair, customization, token)
            : Task.CompletedTask;
    private void DrawActor(ref NativeActor? selection, string label = "Character")
    {
        try
        {
            var available = actors.Actors();
            if (selection is not null)
            {
                var generation = selection.Generation;
                selection = available.FirstOrDefault(a => a.Generation == generation);
            }
            var local = actors.LocalPlayer;
            var target = targets.Target is { } currentTarget ? available.FirstOrDefault(a => a.Address == currentTarget.Address) : null;
            selection ??= local;
            ImGui.BeginDisabled(mods.Busy || appearance.Busy);
            var buttons = ImGui.CalcTextSize("My character").X + ImGui.CalcTextSize("Target").X + ImGui.GetStyle().FramePadding.X * 4;
            ImGui.SetNextItemWidth(Math.Clamp(ImGui.GetContentRegionAvail().X - buttons - ImGui.CalcTextSize(label).X - ImGui.GetStyle().ItemSpacing.X * 4, 120, 360));
            string ActorLabel(NativeActor actor) => available.Count(a => a.Name == actor.Name) > 1 ? $"{actor.Name} ({actor.Index})" : actor.Name;
            if (ImGui.BeginCombo(label, selection is null ? "None" : ActorLabel(selection)))
            {
                if (ImGui.IsWindowAppearing()) { actorSearch = string.Empty; ImGui.SetKeyboardFocusHere(); }
                ImGui.InputTextWithHint("##ActorSearch", "Search", ref actorSearch, 128);
                foreach (var actor in available)
                {
                    var actorLabel = ActorLabel(actor);
                    if (actorSearch.Length > 0 && !actorLabel.Contains(actorSearch, StringComparison.OrdinalIgnoreCase)) continue;
                    ImGui.PushID(actor.Generation.ToString()); if (ImGui.Selectable(actorLabel, selection?.Generation == actor.Generation)) selection = actor; ImGui.PopID();
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine(); ImGui.BeginDisabled(local is null);
            if (ImGui.Button("My character")) selection = local;
            ImGui.EndDisabled();
            ImGui.SameLine(); ImGui.BeginDisabled(target is null);
            if (ImGui.Button("Target")) selection = target;
            ImGui.EndDisabled(); ImGui.EndDisabled();
        }
        catch (Exception error) { selection = null; ImGui.TextWrapped(error.Message); }
    }
    public void Dispose() { appearance.Dispose(); mods.Dispose(); }
}
