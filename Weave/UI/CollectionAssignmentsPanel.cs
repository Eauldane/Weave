using System.Numerics;
using Dalamud.Bindings.ImGui;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    public Func<ushort?> CurrentTargetIndex { get; set; } = () => null;

    private void DrawSimpleAssignments()
    {
        DrawAssignmentHeading("Global");
        DrawAssignmentRow("Base", "World and unassigned actors", DrawDefaultAssignment);
        DrawAssignmentRow("Interface", "UI, icons, maps and fonts", DrawInterfaceAssignment);
        ImGui.Spacing(); DrawAssignmentHeading("Characters");
        DrawAssignmentSlot("Your character", new(ActorRuleScope.Self), "All your characters");
        DrawAssignmentSlot("Male players", new(ActorRuleScope.Players, Gender: 1));
        DrawAssignmentSlot("Female players", new(ActorRuleScope.Players, Gender: 2));
        DrawAssignmentSlot("Male NPCs", new(ActorRuleScope.Npcs, Gender: 1));
        DrawAssignmentSlot("Female NPCs", new(ActorRuleScope.Npcs, Gender: 2));
        ImGui.TextDisabled("Individual assignments override character groups.");
        ImGui.Spacing(); DrawAssignmentHeading("Individual assignments");
        if (ImGui.BeginTable("IndividualTiles", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow(); ImGui.TableNextColumn();
            DrawIndividualTile("Current character", resources.RuleContext(0));
            ImGui.TableNextColumn();
            DrawIndividualTile("Current target", CurrentTargetIndex() is { } index ? resources.RuleContext(index) : null);
            ImGui.EndTable();
        }
    }

    private static void DrawAssignmentHeading(string label)
    {
        var start = ImGui.GetCursorScreenPos(); var width = ImGui.GetContentRegionAvail().X;
        ImGui.TextUnformatted(label);
        var line = start.Y + ImGui.GetTextLineHeight() / 2;
        var left = start.X + ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemSpacing.X;
        if (left < start.X + width)
            ImGui.GetWindowDrawList().AddLine(new(left, line), new(start.X + width, line), ImGui.GetColorU32(ImGuiCol.Separator));
        ImGui.Spacing();
    }

    private static void DrawAssignmentRow(string label, string? description, Action control)
    {
        ImGui.PushID(label);
        if (ImGui.BeginTable("Row", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow(); ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding(); ImGui.TextWrapped(label);
            if (description is not null)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
                ImGui.TextWrapped(description); ImGui.PopStyleColor();
            }
            ImGui.TableNextColumn(); control(); ImGui.EndTable();
        }
        ImGui.Separator(); ImGui.PopID();
    }

    private void DrawIndividualTile(string label, ActorRuleContext? context)
    {
        ImGui.PushID(label);
        ActorRuleTarget? target = context is { } actor ? IndividualTarget(actor) : null;
        var rule = target is null ? null : AssignmentFor(target);
        var assigned = rule?.Collection is not null;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, assigned ? new Vector4(0.08f, 0.23f, 0.20f, 1) : ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg]);
        var height = ImGui.GetTextLineHeightWithSpacing() * 2 + ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().WindowPadding.Y * 2;
        if (ImGui.BeginChild("Tile", new(0, height), true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            ImGui.TextUnformatted(label);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
            ImGui.TextUnformatted(context?.Name ?? "Unavailable"); ImGui.PopStyleColor();
            var available = ImGui.GetContentRegionAvail().X;
            var width = Math.Min(available, Math.Max(ImGui.GetFontSize() * 8, available * 0.65f));
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + available - width);
            ImGui.BeginDisabled(target is null);
            if (target is not null) DrawAssignmentCombo(label, target);
            else { ImGui.SetNextItemWidth(-1); if (ImGui.BeginCombo("##Assignment", "Unassigned")) ImGui.EndCombo(); }
            ImGui.EndDisabled();
        }
        ImGui.EndChild(); ImGui.PopStyleColor(); ImGui.PopID();
    }

    private static ActorRuleTarget IndividualTarget(ActorRuleContext actor)
    {
        var target = actor.Player ? new ActorRuleTarget(ActorRuleScope.Character, actor.Name, actor.World) { PlayerNameOnly = true }
            : actor.DataId != 0 ? new ActorRuleTarget(ActorRuleScope.Npcs) { Kind = actor.Kind, DataId = actor.DataId }
            : new ActorRuleTarget(ActorRuleScope.Character, actor.Name);
        return target;
    }

    private CollectionRule? AssignmentFor(ActorRuleTarget target)
        => library.Assignments.Where(rule => rule.Target == target && rule.Enabled).InAssignmentOrder().FirstOrDefault();

    private static void PushAssignmentColor(bool assigned)
        => ImGui.PushStyleColor(ImGuiCol.FrameBg, assigned ? new Vector4(0.08f, 0.23f, 0.20f, 1) : ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg]);

    private void DrawAssignmentSlot(string label, ActorRuleTarget target, string? description = null)
        => DrawAssignmentRow(label, description, () => DrawAssignmentCombo(label, target));

    private void DrawAssignmentCombo(string label, ActorRuleTarget target)
    {
        var rule = AssignmentFor(target);
        var name = rule is null ? "Unassigned" : rule.Collection is { } id ? library.Collections.Single(c => c.Id == id).Name : "None";
        ImGui.SetNextItemWidth(-1); PushAssignmentColor(rule?.Collection is not null);
        if (ImGui.BeginCombo("##Assignment", name))
        {
            if (ImGui.Selectable("Unassigned", rule is null)) { library = library.SetAssignment(label, target, null, false); Changed(); }
            if (ImGui.Selectable("None", rule is { Collection: null })) { library = library.SetAssignment(label, target, null); Changed(); }
            foreach (var collection in library.Collections)
                if (ImGui.Selectable(collection.Name, rule?.Collection == collection.Id))
                { library = library.SetAssignment(label, target, collection.Id); Changed(); }
            ImGui.EndCombo();
        }
        ImGui.PopStyleColor();
    }

    private void DrawGroupAssignments()
    {
        DrawAssignmentSlot("NPC Children", new(ActorRuleScope.Npcs) { BodyType = 4 });
        DrawAssignmentSlot("Elderly NPCs", new(ActorRuleScope.Npcs) { BodyType = 3 });
        if (ImGui.CollapsingHeader("Race and Clan Assignments"))
            foreach (var scope in new[] { ActorRuleScope.Players, ActorRuleScope.Npcs })
                for (byte gender = 1; gender <= 2; gender++)
                    for (byte clan = 1; clan < RuleClans.Length; clan++)
                        DrawAssignmentSlot($"{RuleGenders[gender]} {RuleClans[clan]} {(scope == ActorRuleScope.Players ? "Players" : "NPCs")}", new(scope, Gender: gender) { Clan = clan });
        ImGui.Separator(); DrawAssignmentRules(false);
    }
}
