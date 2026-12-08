using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using ElezenTools.UI;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private bool focusEditor;
    private static readonly string[] AppearanceSections = ["Equipment", "Character", "Visibility", "Colours", "Materials"];
    private static readonly string[] DesignSections = [.. AppearanceSections, "Details", "Rules"];
    private string appearanceMode = "Designs";
    private string actorListSearch = string.Empty;
    public bool ConsumeEditorFocus() { var focus = focusEditor; focusEditor = false; if (focus) { appearanceMode = "Actors"; appearanceSection = "Equipment"; } return focus; }

    public void Draw(ImmutableArray<NativeActor> available, NativeActor? local, NativeActor? target, Action<NativeActor?> selectActor, Func<NativeActor?> drawDesignTargetPicker)
    {
        if (Busy && ImGui.Button("Cancel")) cancellation.Cancel();
        ImGui.BeginDisabled(Busy);
        var before = state;
        var footerRows = appearanceMode == "Designs" ? 3 : 2;
        if (ImGui.BeginChild("AppearanceContent", new(0, -ImGui.GetFrameHeightWithSpacing() * footerRows - 12), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (ImGui.BeginTable("AppearanceWorkspace", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV))
            {
                ImGui.TableSetupColumn("List", ImGuiTableColumnFlags.WidthFixed, 260 * EditorScale);
                ImGui.TableSetupColumn("Editor", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableNextRow(); ImGui.TableNextColumn();
                appearanceMode = ModernTabBar.Draw("AppearanceMode", ["Actors", "Designs"], appearanceMode);
                if (ImGui.BeginChild("AppearanceList", new(0, 0)))
                {
                    if (appearanceMode == "Designs") DrawDesignList();
                    else DrawActorList(available, local, target, selectActor);
                }
                ImGui.EndChild(); ImGui.TableNextColumn();
                if (ImGui.BeginChild("AppearanceEditor", new(0, 0)))
                {
                    if (appearanceMode == "Designs") DrawDesignEditor();
                    else
                    {
                        appearanceSection = ModernTabBar.Draw("AppearanceSections", AppearanceSections, appearanceSection);
                        if (!Busy && appearanceSection == "Equipment") LoadEquipmentForTarget();
                        if (!Busy && appearanceSection is "Character" or "Visibility" or "Colours") LoadAppearanceForTarget();
                        before = state;
                        var width = ImGui.CalcTextSize("Save as design...").X + ImGui.GetStyle().FramePadding.X * 2;
                        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - width)); DrawSaveDesignPopup();
                        ImGui.Separator(); ImGui.Spacing();
                        DrawAppearanceSection(appearanceSection, ref state, actor, design: false);
                    }
                }
                ImGui.EndChild(); ImGui.EndTable();
            }
        }
        ImGui.EndChild();
        if (appearanceMode == "Designs") DrawDesignActionPopup();
        if (appearanceMode == "Actors" && !Busy && !ReferenceEquals(before, state)) { status = "Modified"; ApplyAppearanceEdit(before); }
        ImGui.Separator();
        var replay = appearanceMode != "Actors" || actor is null ? null : appearance.ReplayStatus(actor) switch
        {
            "Loading" => "Updating appearance",
            "Replay failed" => "Appearance update failed",
            "Screen refresh failed" => "Screen refresh failed",
            _ => null,
        };
        var message = replay ?? status;
        if (message.Length > 0) ImGui.TextUnformatted(message);
        if (!importWarnings.IsEmpty)
        {
            if (message.Length > 0) ImGui.SameLine();
            if (ImGui.SmallButton("Import details")) ImGui.OpenPopup("ImportWarnings");
        }
        if (ImGui.BeginPopup("ImportWarnings")) { foreach (var warning in importWarnings) ImGui.TextWrapped(warning); ImGui.EndPopup(); }
        if (appearanceMode == "Actors")
        {
            var applyLabel = actor is null ? "Apply" : "Apply to " + actor.Name;
            var width = new[] { "Revert character", "Preview", applyLabel }.Sum(label => ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2) + ImGui.GetStyle().ItemSpacing.X * 2;
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - width));
            ImGui.BeginDisabled(actor is null);
            if (ImGui.Button("Revert character")) operation = RevertActor(actor!, cancellation.Token);
            ImGui.SameLine(); if (ImGui.Button("Preview")) operation = PreviewActor(actor!, state, cancellation.Token);
            ImGui.SameLine(); if (ImGui.Button(applyLabel)) operation = RebuildActor(actor!, state, cancellation.Token);
            ImGui.EndDisabled();
        }
        else DrawDesignFooter(drawDesignTargetPicker);
        ImGui.EndDisabled();
    }

    private void DrawAppearanceSection(string section, ref AppearanceState editor, NativeActor? liveTarget, bool design)
    {
        switch (section)
        {
            case "Equipment": DrawEquipment(ref editor, liveTarget, design); break;
            case "Character": DrawCustomize(ref editor, design); break;
            case "Visibility": DrawVisibility(ref editor, design); break;
            case "Colours": DrawParameters(ref editor, design); break;
            case "Materials": DrawMaterials(ref editor, liveTarget, design); break;
        }
    }

    private static bool DrawIncluded(string label, bool included, out bool value)
    {
        value = included;
        if (!ImGui.Checkbox("##Include" + label, ref value))
        {
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(label);
            return false;
        }
        return true;
    }

    private void DrawActorList(ImmutableArray<NativeActor> available, NativeActor? local, NativeActor? target, Action<NativeActor?> selectActor)
    {
        ImGui.SetNextItemWidth(-1); ImGui.InputTextWithHint("##ActorListSearch", "Search actors", ref actorListSearch, 128);
        ImGui.BeginDisabled(local is null); if (ImGui.Button("My character")) selectActor(local); ImGui.EndDisabled();
        ImGui.SameLine(); ImGui.BeginDisabled(target is null); if (ImGui.Button("Target")) selectActor(target); ImGui.EndDisabled();
        if (ImGui.BeginChild("ActorList", new(0, 0)))
        {
            foreach (var candidate in available)
            {
                var label = available.Count(a => a.Name == candidate.Name) > 1 ? $"{candidate.Name} ({candidate.Index})" : candidate.Name;
                if (actorListSearch.Length > 0 && !label.Contains(actorListSearch, StringComparison.OrdinalIgnoreCase)) continue;
                ImGui.PushID(candidate.Generation.ToString());
                if (ImGui.Selectable(label, actor?.Generation == candidate.Generation)) selectActor(candidate);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }
}
