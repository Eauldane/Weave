using Dalamud.Bindings.ImGui;
using ElezenTools.UI;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private string collectionSearch = string.Empty;
    private string collectionModSearch = string.Empty;
    private string collectionSection = "Assignments";

    private void DrawCollectionWorkspace(Action characterPicker)
    {
        if (!ImGui.BeginTable("CollectionWorkspace", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV)) return;
        ImGui.TableSetupColumn("Collections", ImGuiTableColumnFlags.WidthFixed, 220);
        ImGui.TableSetupColumn("Editor", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow(); ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1); ImGui.InputTextWithHint("##CollectionSearch", "Search collections", ref collectionSearch, 128);
        DrawNewCollection(); ImGui.SameLine();
        if (ImGui.Button("Duplicate")) { library = library.DuplicateCollection(Current.Id, UniqueCollectionName(Current.Name + " copy")); Changed(); }
        if (ImGui.BeginChild("CollectionList", new(0, Math.Max(ImGui.GetTextLineHeight() * 4, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing()))))
            foreach (var item in library.Collections.Where(c => c.Name.Contains(collectionSearch, StringComparison.OrdinalIgnoreCase)))
            {
                ImGui.PushID(item.Id.ToString());
                if (ImGui.Selectable(item.Name + "###Collection", item.Id == library.SelectedCollection))
                { library = library with { SelectedCollection = item.Id }; effective = null; dirty = true; }
                if (ImGui.BeginPopupContextItem("CollectionContext"))
                {
                    if (ImGui.MenuItem("Rename...")) RequestCollectionAction(item, rename: true);
                    if (ImGui.MenuItem("Delete...", "", false, library.Collections.Length > 1)) RequestCollectionAction(item, rename: false);
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
        ImGui.EndChild(); DrawPenumbraImport();
        ImGui.TableNextColumn();
        if (ImGui.BeginChild("CollectionEditor", new(0, 0), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            var collection = Current;
            if (ImGui.BeginTable("CollectionHeader", 2))
            {
                ImGui.TableSetupColumn("Collection", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed,
                    ImGui.CalcTextSize("RenameDelete...").X + ImGui.GetStyle().FramePadding.X * 4 + ImGui.GetStyle().ItemSpacing.X);
                ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(collection.Name);
                ImGui.TableNextColumn(); DrawCollectionOptions(collection); ImGui.EndTable();
            }
            ImGui.Spacing();
            collectionSection = ModernTabBar.Draw("CollectionEditorTabs", ["Assignments", "Individuals", "Groups", "Mods", "Inheritance"], collectionSection);
            ImGui.Spacing();
            if (ImGui.BeginChild("CollectionTabContent", new(0, 0)))
                switch (collectionSection)
                {
                    case "Assignments": DrawSimpleAssignments(); break;
                    case "Individuals": DrawAssignmentRules(true); break;
                    case "Groups": DrawGroupAssignments(); break;
                    case "Mods": DrawCollectionMods(collection); break;
                    case "Inheritance":
                        if (ImGui.CollapsingHeader("Inheritance", ImGuiTreeNodeFlags.DefaultOpen)) DrawInheritance(collection);
                        ImGui.Separator(); DrawCollectionOwnership(); DrawBaseFilesOnly(); DrawScreenCollections(); ImGui.Separator();
                        characterPicker(); ImGui.TextDisabled("Session assignment"); DrawActors(collection); DrawAssignmentMatches(); break;
                }
            ImGui.EndChild();
        }
        ImGui.EndChild(); ImGui.EndTable();
        DrawCollectionActionPopup();
    }

    private void DrawNewCollection()
    {
        if (ImGui.Button("New")) ImGui.OpenPopup("NewCollection");
        if (!ImGui.BeginPopup("NewCollection")) return;
        ImGui.InputText("Name", ref newName, 128);
        ImGui.BeginDisabled(!CollectionNameAvailable(newName));
        if (ImGui.Button("Create"))
        {
            library = library.AddCollection(newName, resources.RuleContext(0));
            Changed(); ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled(); ImGui.EndPopup();
    }

    private bool CollectionNameAvailable(string name, Guid? except = null) => !string.IsNullOrWhiteSpace(name)
        && !library.Collections.Any(collection => collection.Id != except && collection.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private string UniqueCollectionName(string name)
    {
        var candidate = name; var suffix = 2;
        while (!CollectionNameAvailable(candidate)) candidate = name + " " + suffix++;
        return candidate;
    }

    private void DrawCollectionMods(ModCollection collection)
    {
        ImGui.SetNextItemWidth(-1); ImGui.InputTextWithHint("##CollectionModSearch", "Search mods", ref collectionModSearch, 128);
        var inherited = library.GetModSettings(collection);
        if (ImGui.BeginTable("CollectionMods", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable,
                new(0, Math.Max(150, ImGui.GetContentRegionAvail().Y))))
        {
            ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 2);
            ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 115);
            ImGui.TableSetupColumn("Priority", ImGuiTableColumnFlags.WidthFixed, 95);
            ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();
            foreach (var reference in library.Mods.Where(r => ModName(r).Contains(collectionModSearch, StringComparison.OrdinalIgnoreCase)))
            {
                ImGui.PushID(reference.Id.ToString()); ImGui.TableNextRow(); ImGui.TableNextColumn();
                if (ImGui.Selectable(ModName(reference), selectedMod == reference.Id)) SelectConflictMod(reference.Id);
                var source = inherited.GetValueOrDefault(reference.Id); var settings = source?.Settings ?? ModSettings.Disabled;
                var mode = collection.Mods.ContainsKey(reference.Id) ? settings.Enabled ? 1 : 2 : 0;
                ImGui.TableNextColumn(); ImGui.SetNextItemWidth(-1);
                if (ImGui.Combo("##State", ref mode, ["Inherit", "Enabled", "Disabled"], 3))
                {
                    collection = collection with { Mods = mode == 0 ? collection.Mods.Remove(reference.Id) : collection.Mods.SetItem(reference.Id, settings with { Enabled = mode == 1 }) };
                    SetCollection(collection);
                    inherited = library.GetModSettings(collection);
                    source = inherited.GetValueOrDefault(reference.Id); settings = source?.Settings ?? ModSettings.Disabled;
                }
                ImGui.TableNextColumn(); var priority = settings.Priority; ImGui.SetNextItemWidth(-1);
                if (ImGui.InputInt("##Priority", ref priority, 0))
                { collection = collection with { Mods = collection.Mods.SetItem(reference.Id, settings with { Priority = priority }) }; SetCollection(collection); inherited = library.GetModSettings(collection); source = inherited.GetValueOrDefault(reference.Id); }
                ImGui.TableNextColumn(); ImGui.TextUnformatted(source is null ? "None" : library.Collections.Single(c => c.Id == source.Collection).Name);
                ImGui.TextDisabled(settings.Enabled ? "Enabled" : "Disabled"); ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }

    private void DrawDefaultAssignment()
    {
        var selected = library.DefaultAssignment?.Collection;
        var name = selected is { } id ? library.Collections.Single(c => c.Id == id).Name : "None";
        ImGui.SetNextItemWidth(-1);
        PushAssignmentColor(selected is not null);
        if (ImGui.BeginCombo("##Base", name))
        {
            if (ImGui.Selectable("None", selected is null)) { library = library with { DefaultAssignment = null }; Changed(); }
            foreach (var collection in library.Collections)
                if (ImGui.Selectable(collection.Name, selected == collection.Id))
                { library = library with { DefaultAssignment = new(collection.Id, library.DefaultAssignment?.FilesOnly ?? false) }; Changed(); }
            ImGui.EndCombo();
        }
        ImGui.PopStyleColor();
    }

    private void DrawBaseFilesOnly()
    {
        if (library.DefaultAssignment is { } assignment)
        {
            var filesOnly = assignment.FilesOnly;
            if (ImGui.Checkbox("Base files only", ref filesOnly)) { library = library with { DefaultAssignment = assignment with { FilesOnly = filesOnly } }; Changed(); }
        }
    }

    private void DrawAssignmentMatches()
    {
        if (selectedActor is not { } actor || resources.RuleContext(actor) is not { } context) return;
        ImGui.TextUnformatted(dirty ? "Matching rules (draft)" : "Matching rules");
        var matches = library.Assignments.Where(rule => rule.Enabled && rule.Target.Matches(context)).InAssignmentOrder().ToArray();
        for (var i = 0; i < matches.Length; i++)
            ImGui.TextUnformatted($"{i + 1}. {matches[i].Name} ({matches[i].Priority}){(i == 0 ? " — First match" : string.Empty)}");
        if (matches.Length == 0) ImGui.TextDisabled("Base");
    }

    private void DrawInterfaceAssignment()
    {
        var selected = library.InterfaceCollection;
        var name = selected is null ? "Base" : selected == Guid.Empty ? "None" : library.Collections.Single(c => c.Id == selected).Name;
        ImGui.SetNextItemWidth(-1);
        PushAssignmentColor(selected is { } id ? id != Guid.Empty : library.DefaultAssignment is not null);
        if (ImGui.BeginCombo("##Interface", name))
        {
            if (ImGui.Selectable("Base", selected is null)) { library = library with { InterfaceCollection = null }; Changed(); }
            if (ImGui.Selectable("None", selected == Guid.Empty)) { library = library with { InterfaceCollection = Guid.Empty }; Changed(); }
            foreach (var collection in library.Collections)
                if (ImGui.Selectable(collection.Name, selected == collection.Id)) { library = library with { InterfaceCollection = collection.Id }; Changed(); }
            ImGui.EndCombo();
        }
        ImGui.PopStyleColor();
    }

    private void DrawCollectionOwnership()
    {
        var inherit = library.Ownership.InheritOwner;
        if (ImGui.Checkbox("Inherit owner collection", ref inherit)) { library = library with { Ownership = library.Ownership with { InheritOwner = inherit } }; Changed(); }
        ImGui.SameLine();
        ImGui.BeginDisabled(!inherit);
        var hostile = library.Ownership.IncludeHostiles;
        if (ImGui.Checkbox("Include hostile NPCs", ref hostile)) { library = library with { Ownership = library.Ownership with { IncludeHostiles = hostile } }; Changed(); }
        ImGui.EndDisabled();
    }

    private void DrawScreenCollections()
    {
        if (!ImGui.CollapsingHeader("Screen collections")) return;
        var settings = library.Screens;
        var lobby = settings.Lobby; var character = settings.CharacterWindow; var tryOn = settings.TryOn;
        var cards = settings.Cards; var inspect = settings.Inspect; var vanillaInspect = settings.VanillaInspect;
        ImGui.Checkbox("Lobby mods", ref lobby);
        ImGui.Checkbox("Character window uses character collection", ref character);
        ImGui.Checkbox("Try-on uses character collection", ref tryOn);
        ImGui.Checkbox("Cards and portraits use character collections", ref cards);
        ImGui.Checkbox("Inspect uses character collection", ref inspect);
        ImGui.Checkbox("Inspect without mods", ref vanillaInspect);
        var next = new ScreenCollectionPolicy(lobby, character, tryOn, cards, inspect, vanillaInspect);
        if (settings != next) { library = library with { Screens = next }; Changed(); }
    }
}
