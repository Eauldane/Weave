using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ElezenTools.UI;
using Weave.Core;

namespace Weave;

internal sealed class WeaveSettings : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool SharedModelLods { get; set; } = true;
    public int LodDistancePercent { get; set; } = LodDistance.Balanced;
    public int VanillaLodDistancePercent { get; set; } = LodDistance.Native;
    public bool KeepSelfNative { get; set; } = true;
    public bool AutomaticTextureLods { get; set; }
    public bool DistantAnimations { get; set; }
    public int AnimationTwoFrames { get; set; } = AnimationLodPolicy.DefaultTwo;
    public int AnimationThreeFrames { get; set; } = AnimationLodPolicy.DefaultThree;
    public int AnimationFourFrames { get; set; } = AnimationLodPolicy.DefaultFour;
    public bool CompressSyncedColours { get; set; }
    public bool KeepSelfTextures { get; set; } = true;
    public int TextureNear { get; set; } = TextureLodPolicy.DefaultNear;
    public int TextureFar { get; set; } = TextureLodPolicy.DefaultFar;

    internal TextureLodPolicy TexturePolicy() => new(AutomaticTextureLods, TextureNear, TextureFar, KeepSelfTextures);
    internal AnimationLodPolicy AnimationPolicy() => new(DistantAnimations, AnimationTwoFrames, AnimationThreeFrames, AnimationFourFrames);
}

internal sealed class SettingsWindow : Window
{
    private static readonly string[] Tabs = ["Models", "Textures", "Animations"];
    private readonly WeaveTheme theme = new();
    private readonly IDalamudPluginInterface plugin;
    private readonly WeaveSettings settings;
    private readonly NativeResourceService resources;
    private readonly IPluginLog log;
    private readonly NativeLodPrototype lods;
    private readonly ModTexturePanel modTextures;
    private string tab = Tabs[0];
    private bool failed;

    internal SettingsWindow(IDalamudPluginInterface plugin, WeaveSettings settings, NativeResourceService resources,
        IPluginLog log, ModTexturePanel modTextures)
        : base("Weave Settings###Weave.Settings", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.plugin = plugin;
        this.settings = settings;
        this.resources = resources;
        this.log = log;
        this.modTextures = modTextures;
        lods = resources.Lods;
        Size = new(600, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new() { MinimumSize = new(460, 300), MaximumSize = new(float.MaxValue, float.MaxValue) };
    }

    public override void PreDraw()
    {
        theme.Push();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(14, 12) * ImGuiHelpers.GlobalScale);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar();
        theme.Pop();
    }

    public override void OnClose() => SavePendingChanges();

    private void SavePendingChanges()
    {
        modTextures.CancelConfirmation();
        SaveDistance();
        SaveAnimationPolicy();
        SaveTexturePolicy();
    }

    public override void Draw()
    {
        using var style = ModernWindowStyle.PushContentPalette();
        var next = ModernTabBar.Draw("WeaveSettings", Tabs, tab);
        if (next != tab)
        {
            SavePendingChanges();
            tab = next;
        }
        ImGui.Spacing();
        if (failed)
            ElezenImgui.ColouredWrappedText("Could not save settings. See the Dalamud log.", ModernTheme.Palette.BooleanFalse);

        var visible = ImGui.BeginChild(tab == "Textures" && modTextures.Open ? "MyTextures" : tab, Vector2.Zero);
        try
        {
            if (!visible) return;
            switch (tab)
            {
                case "Models": ModelSettings(); break;
                case "Textures": TextureSettings(); break;
                case "Animations": AnimationSettings(); break;
            }
        }
        finally { ImGui.EndChild(); }
    }

    private static void NextSection()
    {
        ImGui.Spacing();
        ModernSection.SoftSeparator();
        ImGui.Spacing();
    }

    private static bool DistanceHeader(string title, bool enabled)
    {
        NextSection();
        var width = ImGui.CalcTextSize("Reset distances").X + ImGui.GetStyle().FramePadding.X * 2;
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ModernSection.Header(FontAwesomeIcon.Ruler, title);
        ImGui.SameLine(right - width);
        ImGui.BeginDisabled(!enabled);
        var reset = ImGui.Button("Reset distances");
        ImGui.EndDisabled();
        return reset;
    }

    private static bool Slider(string label, ref int value, int min, int max, string format, ref bool save, float buttonWidth = 0)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(ImGui.CalcTextSize("Optimised models").X + ImGui.GetStyle().ItemSpacing.X * 2);
        ImGui.SetNextItemWidth(buttonWidth == 0 ? -1 : -buttonWidth - ImGui.GetStyle().ItemSpacing.X);
        ImGui.PushID(label);
        var changed = ImGui.SliderInt("##distance", ref value, min, max, format, ImGuiSliderFlags.AlwaysClamp);
        ImGui.PopID();
        save |= ImGui.IsItemDeactivatedAfterEdit();
        return changed;
    }

    private void SaveAnimationPolicy()
    {
        var old = settings.AnimationPolicy();
        var next = resources.AnimationPolicy;
        if (next == old) return;
        void Apply(AnimationLodPolicy policy)
        {
            settings.DistantAnimations = policy.Enabled;
            settings.AnimationTwoFrames = policy.TwoFrames;
            settings.AnimationThreeFrames = policy.ThreeFrames;
            settings.AnimationFourFrames = policy.FourFrames;
        }
        Apply(next);
        if (Save()) return;
        Apply(old);
        resources.AnimationPolicy = old;
    }

    private void AnimationSettings()
    {
        var policy = resources.AnimationPolicy;
        var enabled = policy.Enabled;
        var two = policy.TwoFrames;
        var three = policy.ThreeFrames;
        var four = policy.FourFrames;

        ModernSection.Header(FontAwesomeIcon.Running, "Distant players (experimental)");
        var save = ImGui.Checkbox("Reduce animation updates", ref enabled);
        if (enabled) ElezenImgui.ColouredWrappedText(resources.AnimationStatus, ModernTheme.Palette.Accent);

        var reset = DistanceHeader("Camera distance", enabled);
        ImGui.BeginDisabled(!enabled);
        var changed = Slider("Every 2 frames", ref two, 1, three - 1, "%d yalms", ref save);
        changed |= Slider("Every 3 frames", ref three, two + 1, four - 1, "%d yalms", ref save);
        changed |= Slider("Every 4 frames", ref four, three + 1, AnimationLodPolicy.Maximum, "%d yalms", ref save);
        ImGui.EndDisabled();
        if (reset) resources.AnimationPolicy = new(enabled);
        else if (changed || save) resources.AnimationPolicy = new(enabled, two, three, four);
        if (reset || save) SaveAnimationPolicy();
    }

    private void SaveTexturePolicy()
    {
        var old = settings.TexturePolicy();
        var next = resources.TexturePolicy;
        if (next == old) return;
        void Apply(TextureLodPolicy p)
        {
            settings.AutomaticTextureLods = p.Enabled;
            settings.KeepSelfTextures = p.KeepSelf;
            settings.TextureNear = p.Near;
            settings.TextureFar = p.Far;
        }
        Apply(next);
        if (Save()) return;
        Apply(old);
        resources.TexturePolicy = old;
    }

    private void TextureSettings()
    {
        if (modTextures.Open)
        {
            modTextures.Draw();
            return;
        }
        var policy = resources.TexturePolicy;
        var enabled = policy.Enabled;
        var near = policy.Near;
        var far = policy.Far;
        var keepSelf = policy.KeepSelf;
        var preview = resources.TexturePreviewBusy || resources.PreviewQuarter;

        ModernSection.Header(FontAwesomeIcon.Image, "Texture resolution (experimental)");
        ImGui.BeginDisabled(preview);
        var save = ImGui.Checkbox("Automatic texture LODs", ref enabled);
        ImGui.EndDisabled();
        if (preview) ImGui.TextDisabled("Profiler texture test active");
        ImGui.BeginDisabled(!enabled);
        save |= ImGui.Checkbox("Keep my textures at full resolution", ref keepSelf);
        ImGui.EndDisabled();
        if (enabled || resources.AutomaticTexturesBusy)
            ElezenImgui.ColouredWrappedText(resources.TextureStatus, ModernTheme.Palette.Accent);

        var reset = DistanceHeader("Camera distance", enabled);
        ImGui.BeginDisabled(!enabled);
        var changed = Slider("Reduce beyond", ref far, near + 2, TextureLodPolicy.Maximum, "%d yalms", ref save);
        changed |= Slider("Restore within", ref near, 1, far - 2, "%d yalms", ref save);
        ImGui.EndDisabled();
        if (reset) resources.TexturePolicy = new(enabled, keepSelf: keepSelf);
        else if (changed || save) resources.TexturePolicy = new(enabled, near, far, keepSelf);
        if (reset || save) SaveTexturePolicy();

        NextSection();
        ModernSection.Header(FontAwesomeIcon.Compress, "BC7 compression (experimental)");
        var compress = settings.CompressSyncedColours;
        if (ImGui.Checkbox("Compress incoming textures locally", ref compress))
        {
            settings.CompressSyncedColours = compress;
            if (Save()) resources.Colours.Enabled = compress;
            else settings.CompressSyncedColours = resources.Colours.Enabled;
        }
        if (ImGui.Button("Compress my mod textures..."))
        {
            SaveTexturePolicy();
            modTextures.Show();
        }
    }

    private void SaveDistance()
    {
        var policy = lods.Distances.Policy;
        var previous = (settings.LodDistancePercent, settings.KeepSelfNative, settings.VanillaLodDistancePercent);
        if (previous == (policy.Percent, policy.KeepSelfNative, policy.VanillaPercent)) return;
        settings.LodDistancePercent = policy.Percent;
        settings.VanillaLodDistancePercent = policy.VanillaPercent;
        settings.KeepSelfNative = policy.KeepSelfNative;
        if (Save()) return;
        (settings.LodDistancePercent, settings.KeepSelfNative, settings.VanillaLodDistancePercent) = previous;
        lods.Distances.Policy = new(previous.LodDistancePercent, previous.KeepSelfNative, previous.VanillaLodDistancePercent);
    }

    private void ModelSettings()
    {
        ModernSection.Header(FontAwesomeIcon.Cube, "Model simplification (experimental)");
        var enabled = settings.SharedModelLods;
        if (ImGui.Checkbox("Generate LODs for modded models", ref enabled))
        {
            settings.SharedModelLods = enabled;
            if (Save()) lods.Enabled = enabled;
            else settings.SharedModelLods = enabled = lods.Enabled;
        }
        ElezenImgui.ColouredWrappedText(lods.Status, ModernTheme.Palette.Accent);
        if (enabled && lods.Cache.Scanning) ImGui.TextDisabled("Preparing Snowcloak recipes...");

        NextSection();
        ModernSection.Header(FontAwesomeIcon.Ruler, "LOD distances");
        ImGui.BeginDisabled(!enabled);
        DistanceSlider(vanilla: false);
        ImGui.EndDisabled();
        DistanceSlider(vanilla: true);
        if (!lods.Distances.Available)
            ImGui.TextDisabled("Distance adjustment unavailable");

        NextSection();
        ModernSection.Header(FontAwesomeIcon.User, "My character");
        var policy = lods.Distances.Policy;
        var keepSelf = policy.KeepSelfNative;
        if (ImGui.Checkbox("Use native LOD distances", ref keepSelf))
        {
            lods.Distances.Policy = new(policy.Percent, keepSelf, policy.VanillaPercent);
            SaveDistance();
        }
    }

    private void DistanceSlider(bool vanilla)
    {
        var policy = lods.Distances.Policy;
        var percent = vanilla ? policy.VanillaPercent : policy.Percent;
        var width = ImGui.CalcTextSize("Balanced (60%)").X + ImGui.GetStyle().FramePadding.X * 2;
        var save = false;
        var changed = Slider(vanilla ? "Vanilla models" : "Optimised models", ref percent,
            LodDistance.Minimum, LodDistance.Native, "%d%%", ref save, width);
        ImGui.SameLine();
        var reset = ImGui.Button(vanilla ? "Native (100%)" : "Balanced (60%)", new(width, 0));
        if (reset) percent = vanilla ? LodDistance.Native : LodDistance.Balanced;
        if (changed || reset)
            lods.Distances.Policy = vanilla
                ? new(policy.Percent, policy.KeepSelfNative, percent)
                : new(percent, policy.KeepSelfNative, policy.VanillaPercent);
        if (save || reset) SaveDistance();
    }

    private bool Save()
    {
        try
        {
            plugin.SavePluginConfig(settings);
            failed = false;
            return true;
        }
        catch (Exception error)
        {
            failed = true;
            log.Error(error, "Could not save Weave settings.");
            return false;
        }
    }
}
