using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Core;
using Weave.Appearance;

namespace Weave;

public sealed partial class ModsPanel
{
    private static readonly string[] RuleScopes = ["Character", "My character", "Players", "NPCs", "Owned actors", "GPose", "Screen actors", "All actors", "Retainers"];
    private static readonly string[] RuleGenders = ["Any gender", "Male", "Female"];
    private static readonly string[] RuleRaces = ["Any race", "Hyur", "Elezen", "Lalafell", "Miqo'te", "Roegadyn", "Au Ra", "Hrothgar", "Viera"];
    private static readonly string[] RuleClans = ["Any clan", "Midlander", "Highlander", "Wildwood", "Duskwight", "Plainsfolk", "Dunesfolk",
        "Seeker of the Sun", "Keeper of the Moon", "Seawolf", "Hellsguard", "Raen", "Xaela", "Helions", "The Lost", "Rava", "Veena"];
    private string ruleSearch = string.Empty;

    private void DrawAssignmentRules(bool individual)
    {
        if (ImGui.Button("Add assignment"))
        {
            var target = individual ? ruleActor is null ? new ActorRuleTarget(ActorRuleScope.Character) : new(ActorRuleScope.Character, ruleActor.Name, ruleActor.HomeWorld)
                : new ActorRuleTarget(ActorRuleScope.Players);
            library = library with { Assignments = library.Assignments.Add(new(Guid.NewGuid(), "New assignment", target, Current.Id, target.Scope == ActorRuleScope.Character ? 100 : 0)) }; Changed();
        }
        Guid? remove = null;
        if (ImGui.BeginTable("AssignmentRules", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn("Enabled", ImGuiTableColumnFlags.WidthFixed, 55);
            ImGui.TableSetupColumn("Rule", ImGuiTableColumnFlags.WidthStretch, 2);
            ImGui.TableSetupColumn("Scope", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Collection", ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableSetupColumn("Priority", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableSetupColumn("##Edit", ImGuiTableColumnFlags.WidthFixed, 45);
            ImGui.TableSetupColumn("##Remove", ImGuiTableColumnFlags.WidthFixed, 60); ImGui.TableHeadersRow();
            foreach (var original in library.Assignments.Where(rule => rule.Target.IsIndividual() == individual).InAssignmentOrder())
            {
                var rule = original; ImGui.PushID(rule.Id.ToString()); ImGui.TableNextRow(); ImGui.TableNextColumn();
                var enabled = rule.Enabled; if (ImGui.Checkbox("##Enabled", ref enabled)) rule = rule with { Enabled = enabled };
                ImGui.TableNextColumn(); ImGui.TextUnformatted(rule.Name);
                ImGui.TableNextColumn(); ImGui.TextUnformatted(RuleScopes[(int)rule.Target.Scope]);
                ImGui.TableNextColumn(); ImGui.TextUnformatted(rule.Collection is { } id ? library.Collections.Single(c => c.Id == id).Name : "None");
                ImGui.TableNextColumn(); var priority = rule.Priority; ImGui.SetNextItemWidth(-1);
                if (ImGui.InputInt("##Priority", ref priority, 0)) rule = rule with { Priority = priority };
                ImGui.TableNextColumn(); if (ImGui.SmallButton("Edit")) ImGui.OpenPopup("AssignmentEditor");
                if (ImGui.BeginPopup("AssignmentEditor"))
                {
                    var name = rule.Name; if (ImGui.InputText("Name", ref name, 256)) rule = rule with { Name = name };
                    rule = rule with { Target = DrawRuleTarget(rule.Target) };
                    if (ImGui.BeginCombo("Collection", rule.Collection is { } assigned ? library.Collections.Single(c => c.Id == assigned).Name : "None"))
                    {
                        if (ImGui.Selectable("None", rule.Collection is null)) rule = rule with { Collection = null };
                        foreach (var collection in library.Collections)
                            if (ImGui.Selectable(collection.Name, rule.Collection == collection.Id)) rule = rule with { Collection = collection.Id };
                        ImGui.EndCombo();
                    }
                    if (ImGui.Button("Done")) ImGui.CloseCurrentPopup(); ImGui.EndPopup();
                }
                ImGui.TableNextColumn(); if (ImGui.SmallButton("Remove")) remove = rule.Id;
                if (rule != original) { library = library with { Assignments = library.Assignments.Replace(original, rule) }; Changed(); }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        if (remove is { } removed) { library = library with { Assignments = library.Assignments.RemoveAll(rule => rule.Id == removed) }; Changed(); }
    }
    private ActorRuleTarget DrawRuleTarget(ActorRuleTarget target)
    {
        var scope = (int)target.Scope;
        if (ImGui.Combo("Scope", ref scope, RuleScopes, RuleScopes.Length))
            target = target with { Scope = (ActorRuleScope)scope, Kind = 0, DataId = 0, NpcAliases = [], Index = null, OwnerName = null, OwnerWorld = 0, PlayerNameOnly = false };
        if (target.Scope is ActorRuleScope.Character or ActorRuleScope.Retainers)
        {
            var name = target.Name; if (ImGui.InputText("Character", ref name, 256)) target = target with { Name = name };
            ImGui.BeginDisabled(ruleActor is null);
            if (ImGui.SmallButton("Use selected character")) target = target with { Name = ruleActor!.Name, World = ruleActor.HomeWorld };
            ImGui.EndDisabled();
        }
        if (target.Scope == ActorRuleScope.Retainers)
        {
            var retainer = (int)target.Retainer;
            if (ImGui.Combo("Retainer type", ref retainer, ["Any retainer", "Bell", "Mannequin"], 3)) target = target with { Retainer = (RetainerKind)retainer };
        }
        if (target.Scope is ActorRuleScope.Npcs or ActorRuleScope.Owned)
        {
            ImGui.BeginDisabled(ruleActor is null);
            if (ImGui.SmallButton("Use selected NPC") && ruleActor is { } actor
                && resources.RuleContext(checked((ushort)actor.Index)) is { Player: false, DataId: > 0 } context)
                target = target with { Kind = context.Kind, DataId = context.DataId, NpcAliases = [], OwnerName = target.Scope == ActorRuleScope.Owned ? context.OwnerName : null,
                    OwnerWorld = target.Scope == ActorRuleScope.Owned ? context.OwnerWorld : (ushort)0 };
            ImGui.EndDisabled();
            if (target.DataId != 0)
            {
                ImGui.TextUnformatted($"NPC ID {target.DataId}"); ImGui.SameLine();
                if (ImGui.SmallButton("Clear NPC")) target = target with { Kind = 0, DataId = 0, NpcAliases = [], Index = null, OwnerName = null, OwnerWorld = 0 };
            }
        }
        if (target.Scope == ActorRuleScope.Screen)
        {
            string[] screens = ["Any screen", "Character window", "Inspect", "Fitting room", "Dye preview", "Portrait", "Card 6", "Card 7", "Card 8"];
            var screen = target.Index is >= 440 and < 448 ? target.Index.Value - 439 : 0;
            if (ImGui.Combo("Screen", ref screen, screens, screens.Length)) target = target with { Index = screen == 0 ? null : (ushort)(screen + 439) };
        }
        var world = (uint)target.World; if (DrawRuleChoice("World", items.WorldChoices(), ref world)) target = target with { World = (ushort)world };
        var job = target.Job; if (DrawRuleChoice("Job", items.JobChoices(), ref job)) target = target with { Job = job };
        var gender = (int)target.Gender;
        if (ImGui.Combo("Gender", ref gender, RuleGenders, RuleGenders.Length)) target = target with { Gender = (byte)gender };
        var race = (int)target.Race;
        if (ImGui.Combo("Race", ref race, RuleRaces, RuleRaces.Length)) target = target with { Race = (byte)race };
        var clan = (int)target.Clan;
        if (ImGui.Combo("Clan", ref clan, RuleClans, RuleClans.Length)) target = target with { Clan = (byte)clan };
        var body = target.BodyType switch { 3 => 1, 4 => 2, _ => 0 };
        if (ImGui.Combo("Body type", ref body, ["Any body type", "Elderly", "Child"], 3)) target = target with { BodyType = (byte)(body == 0 ? 0 : body + 2) };
        return target;
    }
    private bool DrawRuleChoice(string label, ImmutableArray<GameItemModels.Choice> choices, ref uint value)
    {
        var current = value;
        if (!ImGui.BeginCombo(label, choices.FirstOrDefault(c => c.Id == current)?.Name ?? value.ToString())) return false;
        if (ImGui.IsWindowAppearing()) { ruleSearch = string.Empty; ImGui.SetKeyboardFocusHere(); }
        ImGui.InputTextWithHint("##Search", "Search", ref ruleSearch, 128); var changed = false;
        foreach (var choice in choices.Where(c => ruleSearch.Length == 0 || c.Name.Contains(ruleSearch, StringComparison.OrdinalIgnoreCase)))
        {
            ImGui.PushID(choice.Id.ToString());
            if (ImGui.Selectable(choice.Name, choice.Id == value)) { value = (uint)choice.Id; changed = true; }
            ImGui.PopID();
        }
        ImGui.EndCombo(); return changed;
    }
}
