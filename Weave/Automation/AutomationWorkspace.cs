using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private Guid? selectedDesignRule;
    private string designRuleSearch = string.Empty;

    private void DrawDesignRules()
    {
        var designs = AvailableDesigns();
        if (!ImGui.BeginTable("AutomationWorkspace", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV)) return;
        ImGui.TableSetupColumn("Rules", ImGuiTableColumnFlags.WidthFixed, 220);
        ImGui.TableSetupColumn("Editor", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow(); ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1); ImGui.InputTextWithHint("##RuleSearch", "Search rules", ref designRuleSearch, 128);
        if (ImGui.Button("Add rule"))
        {
            var target = ruleActor is null ? new ActorRuleTarget(ActorRuleScope.Self) : new(ActorRuleScope.Character, ruleActor.Name, ruleActor.HomeWorld);
            var rule = new DesignRule(Guid.NewGuid(), "New rule", target, [designs.IsEmpty ? AutomationDesign.Game : designs[0].Id]);
            library = library with { DesignRules = library.DesignRules.Add(rule) }; selectedDesignRule = rule.Id; Changed();
        }
        var visible = library.DesignRules.Where(rule => rule.Name.Contains(designRuleSearch, StringComparison.OrdinalIgnoreCase)).OrderByDescending(rule => rule.Priority).ToArray();
        if (!visible.Any(rule => rule.Id == selectedDesignRule)) selectedDesignRule = visible.FirstOrDefault()?.Id;
        if (ImGui.BeginChild("RuleList", new(0, 0)))
            foreach (var original in visible)
            {
                ImGui.PushID(original.Id.ToString()); var enabled = original.Enabled;
                if (ImGui.Checkbox("##Enabled", ref enabled)) { library = library with { DesignRules = library.DesignRules.Replace(original, original with { Enabled = enabled }) }; Changed(); }
                ImGui.SameLine(); if (ImGui.Selectable(original.Name, selectedDesignRule == original.Id)) selectedDesignRule = original.Id;
                ImGui.PopID();
            }
        ImGui.EndChild(); ImGui.TableNextColumn();
        if (ImGui.BeginChild("RuleEditor", new(0, 0)))
        {
            var original = library.DesignRules.FirstOrDefault(rule => rule.Id == selectedDesignRule);
            if (original is null) ImGui.TextDisabled("No rule selected");
            else
            {
                var rule = original;
                ImGui.TextUnformatted(rule.Name); ImGui.Separator();
                var name = rule.Name; ImGui.SetNextItemWidth(-100); if (ImGui.InputText("Name", ref name, 256)) rule = rule with { Name = name };
                var enabled = rule.Enabled; if (ImGui.Checkbox("Enabled", ref enabled)) rule = rule with { Enabled = enabled };
                ImGui.SameLine(); var priority = rule.Priority; ImGui.SetNextItemWidth(100); if (ImGui.InputInt("Priority", ref priority, 0)) rule = rule with { Priority = priority };
                ImGui.Spacing(); ImGui.TextUnformatted("Conditions");
                rule = rule with { Target = DrawRuleTarget(rule.Target) };
                var gearset = rule.Gearset is { } index ? index + 1 : 0;
                if (ImGui.InputInt("Gearset (0 = any)", ref gearset, 0) && gearset is >= 0 and <= 100)
                    rule = rule with { Gearset = gearset == 0 ? null : gearset - 1 };
                if (ImGui.BeginCombo("Jobs", rule.Jobs.IsDefaultOrEmpty ? "Any job" : string.Join(", ", items.JobChoices().Where(choice => rule.Jobs.Contains((uint)choice.Id)).Select(choice => choice.Name))))
                {
                    if (ImGui.Selectable("Any job", rule.Jobs.IsDefaultOrEmpty)) rule = rule with { Jobs = [] };
                    foreach (var job in items.JobChoices().Where(choice => choice.Id != 0))
                    {
                        var jobId = (uint)job.Id; var enabledJob = rule.Jobs.Contains(jobId);
                        if (ImGui.Checkbox(job.Name, ref enabledJob))
                            rule = rule with { Jobs = enabledJob ? rule.Jobs.Add(jobId) : rule.Jobs.Remove(jobId) };
                    }
                    ImGui.EndCombo();
                }
                ImGui.Spacing(); ImGui.TextUnformatted("Design order");
                if (ImGui.BeginTable("DesignOrder", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
                {
                    ImGui.TableSetupColumn("Order", ImGuiTableColumnFlags.WidthFixed, 40);
                    ImGui.TableSetupColumn("Design", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 230);
                    for (var i = 0; i < rule.Designs.Length; i++)
                    {
                        ImGui.PushID(i); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted((i + 1).ToString());
                        ImGui.TableNextColumn(); var id = rule.Designs[i]; ImGui.TextUnformatted(AutomationDesign.Name(id) ?? designs.FirstOrDefault(design => design.Id == id)?.Name ?? "Missing design");
                        ImGui.TableNextColumn(); ImGui.BeginDisabled(i == 0);
                        if (ImGui.SmallButton("Up")) rule = rule with { Designs = rule.Designs.RemoveAt(i).Insert(i - 1, id) };
                        ImGui.EndDisabled(); ImGui.SameLine(); ImGui.BeginDisabled(i + 1 == rule.Designs.Length);
                        if (ImGui.SmallButton("Down")) rule = rule with { Designs = rule.Designs.RemoveAt(i).Insert(i + 1, id) };
                        ImGui.EndDisabled(); ImGui.SameLine(); ImGui.BeginDisabled(rule.Designs.Length == 1);
                        if (ImGui.SmallButton("Remove"))
                        {
                            var remaining = rule.Designs.RemoveAt(i);
                            rule = rule with { Designs = remaining, Entries = remaining.Contains(id) ? rule.Entries : rule.Entries.Remove(id) };
                            ImGui.EndDisabled(); ImGui.PopID(); break;
                        }
                        ImGui.EndDisabled(); ImGui.SameLine();
                        if (ImGui.SmallButton("Conditions")) ImGui.OpenPopup("DesignConditions");
                        if (ImGui.BeginPopup("DesignConditions"))
                        {
                            var conditions = rule.Entries.GetValueOrDefault(id) ?? new();
                            if (id == AutomationDesign.Random)
                            {
                                var filter = conditions.RandomFilter;
                                if (ImGui.InputTextWithHint("Filter", "Name, folder or tag", ref filter, 1024)) conditions = conditions with { RandomFilter = filter };
                                var reroll = conditions.RerollOnRedraw;
                                if (ImGui.Checkbox("Reroll on redraw", ref reroll)) conditions = conditions with { RerollOnRedraw = reroll };
                                var avoidRepeats = conditions.AvoidRepeats;
                                if (ImGui.Checkbox("Avoid repeats", ref avoidRepeats)) conditions = conditions with { AvoidRepeats = avoidRepeats };
                            }
                            var job = conditions.Job;
                            if (DrawRuleChoice("Job", items.JobChoices(), ref job)) conditions = conditions with { Job = job };
                            var entryGear = conditions.Gearset is { } entryIndex ? entryIndex + 1 : 0;
                            if (ImGui.InputInt("Gearset (0 = any)", ref entryGear, 0) && entryGear is >= 0 and <= 100)
                                conditions = conditions with { Gearset = entryGear == 0 ? null : entryGear - 1 };
                            foreach (var (bit, field) in new (byte, string)[] { (1, "Armor"), (2, "Character"), (4, "Weapons"), (8, "Dyes"), (16, "Accessories") })
                            {
                                var included = (conditions.Fields & bit) != 0;
                                if (ImGui.Checkbox(field, ref included))
                                    conditions = conditions with { Fields = (byte)(included ? conditions.Fields | bit : conditions.Fields & ~bit) };
                            }
                            if (conditions != (rule.Entries.GetValueOrDefault(id) ?? new())) rule = rule with { Entries = rule.Entries.SetItem(id, conditions) };
                            ImGui.EndPopup();
                        }
                        ImGui.PopID();
                    }
                    ImGui.EndTable();
                }
                if (ImGui.BeginCombo("Add design", "Select design"))
                {
                    foreach (var id in new[] { AutomationDesign.Game, AutomationDesign.Quick, AutomationDesign.Random })
                        if (!rule.Designs.Contains(id) && ImGui.Selectable(AutomationDesign.Name(id)!)) rule = rule with { Designs = rule.Designs.Add(id) };
                    foreach (var design in designs)
                    { ImGui.PushID(design.Id.ToString()); if (ImGui.Selectable(design.Name)) rule = rule with { Designs = rule.Designs.Add(design.Id) }; ImGui.PopID(); }
                    ImGui.EndCombo();
                }
                var restore = rule.RevertOnExit; if (ImGui.Checkbox("Restore on exit", ref restore)) rule = rule with { RevertOnExit = restore };
                var manual = rule.RespectManual; if (ImGui.Checkbox("Respect manual edits", ref manual)) rule = rule with { RespectManual = manual };
                var unlocked = rule.UnlockedOnly; if (ImGui.Checkbox("Unlocked only", ref unlocked)) rule = rule with { UnlockedOnly = unlocked };
                if (rule != original) { library = library with { DesignRules = library.DesignRules.Replace(original, rule) }; Changed(); }
                ImGui.Separator();
                if (ImGui.Button("Remove rule")) { library = library with { DesignRules = library.DesignRules.RemoveAll(entry => entry.Id == rule.Id) }; selectedDesignRule = null; Changed(); }
            }
            if (RuleStatus.Length > 0) { ImGui.Spacing(); ImGui.TextWrapped(RuleStatus); }
        }
        ImGui.EndChild(); ImGui.EndTable();
    }
}
