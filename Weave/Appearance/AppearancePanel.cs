using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Plugin.Services;
using ElezenTools.UI;

namespace Weave.Appearance;

public sealed partial class AppearancePanel : IDisposable
{
    private static readonly string[] CustomizeNames = ["Race", "Gender", "Body type", "Height", "Clan", "Face", "Hairstyle", "Highlights",
        "Skin", "Right eye", "Hair", "Highlight colour", "Facial feature 1", "Facial feature 2", "Facial feature 3", "Facial feature 4", "Facial feature 5",
        "Facial feature 6", "Facial feature 7", "Legacy tattoo", "Tattoo colour", "Eyebrows", "Left eye", "Eye shape", "Small iris", "Nose", "Jaw", "Mouth", "Lipstick",
        "Lip colour", "Muscle mass", "Tail shape", "Bust size", "Face paint", "Reversed face paint", "Face paint colour"];
    private static readonly string[] SlotNames = ["Main hand", "Off hand", "Head", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "Right ring", "Left ring"];
    private static readonly string[] RaceNames = ["Unknown", "Hyur", "Elezen", "Lalafell", "Miqo'te", "Roegadyn", "Au Ra", "Hrothgar", "Viera"];
    private static readonly string[] GenderNames = ["Male", "Female"];
    private static readonly string[] ClanNames = ["Unknown", "Midlander", "Highlander", "Wildwood", "Duskwight", "Plainsfolk", "Dunesfolk", "Seeker of the Sun",
        "Keeper of the Moon", "Seawolf", "Hellsguard", "Raen", "Xaela", "Helions", "The Lost", "Rava", "Veena"];
    private static readonly string[] MaterialObjects = ["Character", "Main hand", "Off hand"];
    private static readonly string[] MaterialSlots = ["Head", "Body", "Hands", "Legs", "Feet", "Earrings", "Necklace", "Bracelets", "Right ring", "Left ring",
        "Hair", "Face", "Ears", "Slot 13", "Slot 14", "Slot 15", "Facewear", "Bonus"];
    private static readonly string[] ParameterNames = ["Skin", "Muscle tone", "Lips", "Hair", "Highlights", "Left eye", "Right eye", "Feature colour",
        "Face paint UV multiplier", "Face paint UV offset", "Decal", "Left limbal intensity", "Right limbal intensity"];
    private static readonly string[] MaterialNames = ["Diffuse R", "Diffuse G", "Diffuse B", "Specular R", "Specular G", "Specular B", "Emissive R", "Emissive G", "Emissive B",
        "Specular strength", "Gloss strength", "Roughness", "Metalness", "Sheen", "Sheen tint", "Sheen aperture", "Exposure", "Anisotropy", "Sphere map mask"];
    private AppearanceState state = AppearanceState.CreateDraft();
    private string status = string.Empty;
    private Task<Action>? operation;
    private readonly NativeAppearanceService appearance;
    private readonly GameItemModels items;
    private readonly GameCustomizationData customization;
    private readonly ITextureProvider textures;
    private readonly FileDialogManager dialogs;
    private string choiceSearch = string.Empty;

    private bool rawIds;

    private NativeActor? actor;
    private CancellationTokenSource cancellation = new();
    private int materialDrawObject = 1, materialSlot, materialIndex, materialRow;

    public AppearancePanel(string initialPath, NativeAppearanceService appearance, GameItemModels items, GameCustomizationData customization, ITextureProvider textures, FileDialogManager dialogs)
    {
        this.appearance = appearance;
        liveEquipment = state.Get<EquipmentBody>(ModuleId.Equipment);
        this.items = items;
        this.customization = customization;
        this.textures = textures;
        this.dialogs = dialogs;
        designStore = new(Path.GetDirectoryName(initialPath)!); LoadDesignLibrary();
        glamourerConfigPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(initialPath)))!, "Glamourer");
    }
    public bool Busy => operation is not null;
    public void SelectActor(NativeActor? selected)
    {
        if (actor?.Generation != selected?.Generation)
        {
            state = AppearanceState.CreateDraft(); liveEquipment = state.Get<EquipmentBody>(ModuleId.Equipment);
            equipmentTarget = null; appearanceTarget = null; liveAppearance.Clear();
        }
        actor = selected;
    }
    public void Update() => PollOperation();

    private string appearanceSection = "Equipment";
    private async Task<Action> PreviewActor(NativeActor target, AppearanceState snapshot, CancellationToken token)
    {
        status = "Previewing"; await appearance.Preview(target, snapshot, token, applyModel); return FollowAppliedEquipment;
    }
    private async Task<Action> RevertActor(NativeActor target, CancellationToken token)
    {
        status = "Reverting"; await appearance.Revert(target, token); return FollowAppliedEquipment;
    }
    private async Task<Action> RebuildActor(NativeActor target, AppearanceState snapshot, CancellationToken token)
    {
        status = "Applying appearance"; await appearance.Rebuild(target, snapshot, token, applyModel); return FollowAppliedEquipment;
    }

    private void FollowAppliedEquipment()
    {
        liveEquipment = state.Get<EquipmentBody>(ModuleId.Equipment);
        nextEquipmentRead = 0;
        status = string.Empty;
    }

    public Func<NativeActor, byte, bool>? IsGearModded { private get; set; }
    private async Task<Action> ApplyGearEdit(NativeActor target, AppearanceState patch, CancellationToken token)
    {
        status = "Applying equipment";
        await appearance.Rebuild(target, patch, token, applyModel: false);
        return () => status = string.Empty;
    }

    private static void DrawApplySelection(ref AppearanceState editor, ModuleId module)
    {
        if (!editor.Modules.ContainsKey(module)) return;
        ImGui.PushID("ApplySelection" + module);
        ImGui.TextUnformatted("Apply fields"); ImGui.SameLine();
        if (ImGui.SmallButton("All")) editor = editor.SelectApplyFields(true, module);
        ImGui.SameLine(); if (ImGui.SmallButton("None")) editor = editor.SelectApplyFields(false, module);
        ImGui.PopID();
    }

    private static bool DrawCustomizeChoice(string[] names, int first, int last, ref byte value)
    {
        if (!ImGui.BeginCombo("##value", value < names.Length ? names[value] : value.ToString(CultureInfo.InvariantCulture))) return false;
        var changed = false;
        for (var index = first; index <= last; index++)
            if (ImGui.Selectable(names[index], value == index)) { value = (byte)index; changed = true; }
        ImGui.EndCombo(); return changed;
    }

    private void DrawVisibility(ref AppearanceState editor, bool design)
    {
        var v = editor.Get<VisibilityBody>(ModuleId.Visibility); if (v is null) return;
        string[] names = ["Wetness", "Hat visible", "Visor closed", "Weapons visible", "Viera ears visible"]; var values = v.Values; var applyMask = v.Apply; var changed = false;
        if (!ImGui.BeginTable("Visibility", design ? 3 : 2, ImGuiTableFlags.BordersInnerH)) return;
        ImGui.TableSetupColumn("Visibility", ImGuiTableColumnFlags.WidthFixed, 190);
        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        if (design) ImGui.TableSetupColumn("Include", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();
        for (var i = 0; i < names.Length; i++)
        {
            ImGui.PushID(100 + i); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(names[i]); ImGui.TableNextColumn();
            var value = (values & (1 << i)) != 0;
            if (ImGui.Checkbox("##value", ref value)) { values = (byte)(value ? values | (1 << i) : values & ~(1 << i)); applyMask |= (byte)(1 << i); changed = true; }
            if (design)
            {
                ImGui.TableNextColumn();
                if (DrawIncluded("Include " + names[i], (applyMask & (1 << i)) != 0, out var included))
                { applyMask = (byte)(included ? applyMask | (1 << i) : applyMask & ~(1 << i)); changed = true; }
            }
            ImGui.PopID();
        }
        ImGui.EndTable(); if (changed) editor = editor.With(new VisibilityBody(values, applyMask));
    }

    private void DrawParameters(ref AppearanceState editor, bool design)
    {
        var parameters = editor.Get<ParametersBody>(ModuleId.Parameters); if (parameters is null) return;
        var entries = parameters.Parameters.ToArray(); var changed = false;
        if (!ImGui.BeginTable("Parameters", design ? 3 : 2, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg)) return;
        ImGui.TableSetupColumn("Colour / parameter", ImGuiTableColumnFlags.WidthFixed, 190);
        ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        if (design) ImGui.TableSetupColumn("Include", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i]; ImGui.PushID(entry.Id);
            ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(ParameterNames[entry.Id]); ImGui.TableNextColumn();
            var values = entry.Values.ToArray();
            ImGui.SetNextItemWidth(-1);
            const ImGuiColorEditFlags colorFlags = ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr;
            if (values.Length == 3)
            {
                var color = new Vector3(values[0], values[1], values[2]);
                if (ImGui.ColorEdit3("##value", ref color, colorFlags))
                { values = [color.X, color.Y, color.Z]; entry = entry with { Apply = true }; changed = true; }
            }
            else if (values.Length == 4)
            {
                var color = new Vector4(values[0], values[1], values[2], values[3]);
                if (ImGui.ColorEdit4("##value", ref color, colorFlags | ImGuiColorEditFlags.AlphaBar))
                { values = [color.X, color.Y, color.Z, color.W]; entry = entry with { Apply = true }; changed = true; }
            }
            else if (ImGui.DragFloat("##value", ref values[0], 0.01f)) { entry = entry with { Apply = true }; changed = true; }
            if (design)
            {
                ImGui.TableNextColumn();
                if (DrawIncluded("Include " + ParameterNames[entry.Id], entry.Apply, out var included))
                { entry = entry with { Apply = included }; changed = true; }
            }
            entries[i] = entry with { Values = values.ToImmutableArray() }; ImGui.PopID();
        }
        ImGui.EndTable();
        if (changed)
        {
            try { editor = editor.With(new ParametersBody(entries.ToImmutableArray())); } catch (InvalidDataException e) { status = e.Message; }
        }
    }

    private async Task<Action> PreviewMaterialRows(NativeActor target, MaterialsBody materials, CancellationToken token)
    {
        status = "Previewing materials"; await appearance.PreviewMaterials(target, materials, token); return () => status = string.Empty;
    }
    private async Task<Action> ReadMaterialRow(NativeActor target, MaterialRow row, CancellationToken token)
    {
        status = "Reading material"; var captured = await appearance.ReadMaterial(target, row, token);
        return () =>
        {
            var materials = state.Get<MaterialsBody>(ModuleId.Materials)!;
            state = state.With(new MaterialsBody(materials.Rows.Select(r => r.Address == captured.Address ? captured with { Flags = 1 } : r).ToImmutableArray())); status = "Material read";
        };
    }

    private void PollOperation()
    {
        var completed = operation;
        if (completed?.IsCompleted != true) return;
        operation = null;
        try { completed.GetAwaiter().GetResult()(); }
        catch (OperationCanceledException) { status = "Cancelled"; }
        catch (Exception e) { status = e.Message; }
        if (cancellation.IsCancellationRequested) { cancellation.Dispose(); cancellation = new(); }
    }
    public void Dispose() { cancellation.Cancel(); cancellation.Dispose(); }
}
