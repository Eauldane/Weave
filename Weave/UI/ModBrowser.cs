using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Core;
using Weave.Core.Import;
using static Weave.Core.LibraryState;

namespace Weave;

public sealed partial class ModsPanel
{
    private static readonly string[] ModFilters = ["All statuses", "Enabled", "Disabled", "Unavailable", "Overlaps", "Conflicts"];
    private Guid? selectedMod;
    private string modSearch = string.Empty;
    private int modFilter;
    private Guid? editingMod;
    private string modFolderEdit = string.Empty, modTagsEdit = string.Empty, modSortNameEdit = string.Empty;

    private void DrawModBrowser(ModCollection collection, Func<ChangedObject, CancellationToken, Task>? applyChangedItem)
    {
        if (!ImGui.BeginTable("ModBrowser", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV,
                new(0, Math.Max(120, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() - 5)))) return;
        ImGui.TableSetupColumn("Mods", ImGuiTableColumnFlags.WidthFixed, 280);
        ImGui.TableSetupColumn("Options", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow(); ImGui.TableNextColumn();
        var wasFavourite = favouriteMods;
        DrawModFolderTabs();
        var expandMatches = favouriteMods && !wasFavourite;
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##ModSearch", "Search mods", ref modSearch, 256);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##ModFilter", ModFilters[modFilter]))
        {
            for (var i = 0; i < ModFilters.Length; i++)
                if (ImGui.Selectable(ModFilters[i], modFilter == i)) { modFilter = i; expandMatches = i != 0; }
            ImGui.EndCombo();
        }
        var inherited = library.GetModSettings(collection);
        var snapshot = ResolveConflicts(collection);
        if (snapshot is not null) ConflictEntries(snapshot);
        var counts = snapshot is null ? ImmutableDictionary<Guid, int>.Empty : unresolvedConflictCounts;
        var overlaps = snapshot is null ? ImmutableHashSet<Guid>.Empty : overlappingMods;
        var query = modSearch.Trim();
        var visible = library.Mods.Where(reference =>
        {
            var mod = loaded.GetValueOrDefault(reference.Id);
            var enabled = inherited.GetValueOrDefault(reference.Id)?.Settings.Enabled == true;
            if (modFilter == 1 && !enabled || modFilter == 2 && enabled || modFilter == 3 && mod is not null
                || modFilter == 4 && !overlaps.Contains(reference.Id) || modFilter == 5 && !counts.ContainsKey(reference.Id)) return false;
            if (favouriteMods && !reference.Favorite || modFolderTab is { } folder && !IsInModFolder(reference.Folder, folder)) return false;
            return query.Length == 0 || ModName(reference).Contains(query, StringComparison.OrdinalIgnoreCase)
                || mod?.Info.Author.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || reference.Folder.Contains(query, StringComparison.OrdinalIgnoreCase)
                || reference.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase))
                || reference.Directory.Contains(query, StringComparison.OrdinalIgnoreCase);
        }).OrderByDescending(reference => reference.Favorite).ThenBy(reference => reference.Folder, StringComparer.CurrentCultureIgnoreCase)
          .ThenBy(reference => reference.SortName ?? ModName(reference), StringComparer.CurrentCultureIgnoreCase).ThenBy(reference => reference.Id).ToArray();
        if (!visible.Any(reference => reference.Id == selectedMod)) SelectMod(visible.FirstOrDefault()?.Id);
        ImGui.TextDisabled($"{visible.Length} / {library.Mods.Length} mods");
        if (ImGui.BeginChild("ModList", new(0, -ImGui.GetFrameHeightWithSpacing() - 6)))
        {
            void DrawRow(ModReference reference)
            {
                ImGui.PushID(reference.Id.ToString());
                var settings = inherited.GetValueOrDefault(reference.Id)?.Settings ?? ModSettings.Disabled;
                var enabled = settings.Enabled;
                if (ImGui.Checkbox("##Enabled", ref enabled))
                {
                    collection = collection with { Mods = collection.Mods.SetItem(reference.Id, settings with { Enabled = enabled }) };
                    SetCollection(collection);
                }
                ImGui.SameLine();
                var count = enabled ? counts.GetValueOrDefault(reference.Id) : 0;
                var colour = !enabled ? ImGuiCol.TextDisabled
                    : count > 0 ? ImGuiCol.PlotHistogram
                    : loadErrors.ContainsKey(reference.Id) ? ImGuiCol.PlotLinesHovered : ImGuiCol.Text;
                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetColorU32(colour));
                var label = (reference.Favorite ? "* " : string.Empty) + ModName(reference) + (count > 0 ? $" ({count})" : string.Empty);
                if (ImGui.Selectable(label + "###Mod", selectedMod == reference.Id)) SelectMod(reference.Id);
                ImGui.PopStyleColor();
                if (ImGui.IsItemHovered())
                {
                    if (loadErrors.TryGetValue(reference.Id, out var error)) ImGui.SetTooltip(error);
                    else if (count > 0) ImGui.SetTooltip("Equal priority");
                }
                if (query.Length == 0)
                {
                    DrawModDragSource(new(ModListKey(reference.Id), reference.Folder, ModName(reference), Mod: reference), ModName(reference));
                    DrawModDropTarget(reference.Folder, ModListKey(reference.Id));
                }
                if (ImGui.BeginPopupContextItem("ModActions"))
                {
                    if (ImGui.MenuItem("Move to folder..."))
                    {
                        SelectMod(reference.Id);
                        movingMod = reference.Id;
                        moveFolder = reference.Folder;
                    }
                    if (ImGui.MenuItem("Uninstall...")) RequestUninstall(reference.Id);
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
            if (query.Length == 0) DrawModFolders(visible, DrawRow, expandMatches);
            else foreach (var reference in visible) DrawRow(reference);
            if (visible.Length == 0) ImGui.TextDisabled(library.Mods.Length == 0 ? "No mods" : "No matches");
            DrawMoveModPopup();
        }
        ImGui.EndChild();
        ApplyFolderDrop();
        DrawCreateMod(); ImGui.SameLine(); DrawModImportMenu(collection);
        ImGui.SameLine();
        if (ImGui.Button("New folder...")) EditFolder(null, modFolderTab is { } folder ? folder + "/" : string.Empty);
        DrawEditFolderPopup();
        ImGui.TableNextColumn();
        if (ImGui.BeginChild("ModOptions", new(0, 0)) && selectedMod is { } id)
            DrawModOptions(collection, library.Mods.Single(reference => reference.Id == id), applyChangedItem);
        ImGui.EndChild(); ImGui.EndTable();
        DrawRemoveModPopup();
    }

    private string ModName(ModReference reference)
        => loaded.GetValueOrDefault(reference.Id)?.Definition.Name ?? Path.GetFileName(reference.Directory);
    private void SelectMod(Guid? id)
    {
        if (selectedMod == id) return;
        CommitModMetadata(); selectedMod = id; focusModOptions = true;
    }

    private bool focusModOptions;
    private void DrawModOptions(ModCollection collection, ModReference reference, Func<ChangedObject, CancellationToken, Task>? applyChangedItem)
    {
        ImGui.PushID(reference.Id.ToString());
        var mod = loaded.GetValueOrDefault(reference.Id);
        ImGui.TextUnformatted(ModName(reference));
        var detail = string.Join(" - ", new[] { mod?.Info.Author, mod?.Info.Version }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (detail.Length > 0) ImGui.TextDisabled(detail);
        if (editingMod != reference.Id) { editingMod = reference.Id; modFolderEdit = reference.Folder; modTagsEdit = string.Join(", ", reference.Tags); modSortNameEdit = reference.SortName ?? string.Empty; }
        if (ImGui.BeginTabBar("ModDetails"))
        {
            if (ImGui.BeginTabItem("Options", focusModOptions ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
            {
                focusModOptions = false;
                DrawModSettings(collection, reference, mod);
                ImGui.EndTabItem();
            }
            if (importer.GetArchiveDirectory(reference) is not null && ImGui.BeginTabItem("Edit"))
            { DrawModAuthoring(reference); ImGui.EndTabItem(); }
            if (mod is not null && ImGui.BeginTabItem("Changed Items"))
            {
                DrawModChangedItems(mod.Definition, applyChangedItem);
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Conflicts")) { DrawCollectionConflicts(collection, reference.Id); ImGui.EndTabItem(); }
            if (ImGui.BeginTabItem("Information"))
            {
                DrawModInformation(reference);
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
        ImGui.PopID();
    }
    private void DrawModSettings(ModCollection collection, ModReference reference, ImportedMod? mod)
    {
        var inherited = library.GetModSettings(collection);
        var settings = inherited.GetValueOrDefault(reference.Id)?.Settings ?? ModSettings.Disabled;
        var own = collection.Mods.ContainsKey(reference.Id);
        if (ImGui.SmallButton(own ? "Inherit" : "Override"))
        {
            collection = collection with { Mods = own ? collection.Mods.Remove(reference.Id) : collection.Mods.SetItem(reference.Id, settings) };
            SetCollection(collection); inherited = library.GetModSettings(collection);
            settings = inherited.GetValueOrDefault(reference.Id)?.Settings ?? ModSettings.Disabled;
        }
        ImGui.SameLine();
        var source = inherited.GetValueOrDefault(reference.Id);
        ImGui.TextDisabled($"Source: {(source is null ? "Default" : library.Collections.Single(c => c.Id == source.Collection).Name)}");
        var previous = settings;
        var enabled = settings.Enabled; var priority = settings.Priority;
        if (ImGui.Checkbox("Enabled", ref enabled)) settings = settings with { Enabled = enabled };
        ImGui.SameLine(); ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("Priority", ref priority)) settings = settings with { Priority = priority };
        if (loadErrors.TryGetValue(reference.Id, out var error)) ImGui.TextWrapped(error);
        if (mod is { MissingFiles.IsEmpty: false } && ImGui.CollapsingHeader($"Missing files ({mod.MissingFiles.Length})"))
        {
            if (ImGui.BeginChild("MissingFiles", new(0, 120)))
            {
                ImGui.PushTextWrapPos(0);
                foreach (var missing in mod.MissingFiles) ImGui.TextUnformatted(Path.GetRelativePath(mod.Directory, missing));
                ImGui.PopTextWrapPos();
            }
            ImGui.EndChild();
        }
        if (mod is not null) settings = DrawGroups(mod.Definition, settings);
        if (settings != previous)
        {
            collection = collection with { Mods = collection.Mods.SetItem(reference.Id, settings) }; SetCollection(collection);
        }
    }

    private void DrawModInformation(ModReference reference)
    {
        DrawModUpdates(reference);
        if (editingMod != reference.Id) { editingMod = reference.Id; modFolderEdit = reference.Folder; modTagsEdit = string.Join(", ", reference.Tags); modSortNameEdit = reference.SortName ?? string.Empty; }
        var favorite = reference.Favorite;
        if (ImGui.Checkbox("Favourite", ref favorite)) { reference = reference with { Favorite = favorite }; UpdateModReference(reference); }
        ImGui.SetNextItemWidth(-80); if (ImGui.InputText("Folder", ref modFolderEdit, 256)) { dirty = true; status = "Modified"; }
        if (ImGui.IsItemDeactivatedAfterEdit()) CommitModMetadata();
        ImGui.SetNextItemWidth(-80); if (ImGui.InputText("Tags", ref modTagsEdit, 1024)) { dirty = true; status = "Modified"; }
        if (ImGui.IsItemDeactivatedAfterEdit()) CommitModMetadata();
        ImGui.SetNextItemWidth(-80); if (ImGui.InputTextWithHint("Sort name", ModName(reference), ref modSortNameEdit, 256)) { dirty = true; status = "Modified"; }
        if (ImGui.IsItemDeactivatedAfterEdit()) CommitModMetadata();

        if (ImGui.SmallButton("Uninstall...")) RequestUninstall(reference.Id);
    }

    private void UpdateModReference(ModReference reference)
    {
        var index = library.Mods.IndexOf(library.Mods.Single(m => m.Id == reference.Id));
        library = library with { Mods = library.Mods.SetItem(index, reference) }; Changed();
    }
    private void CommitModMetadata()
    {
        if (editingMod is not { } id || selectedMod != id || library.Mods.FirstOrDefault(m => m.Id == id) is not { } reference) return;
        modFolderEdit = NormalizeModFolder(modFolderEdit);
        var tags = modTagsEdit.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var sortName = string.IsNullOrWhiteSpace(modSortNameEdit) ? null : modSortNameEdit.Trim();
        if (!FolderNames.Equals(reference.Folder, modFolderEdit))
        {
            library = library.MoveModToFolder(id, modFolderEdit);
            dirty = true; status = "Modified";
            reference = library.Mods.Single(mod => mod.Id == id);
            revealFolder = modFolderEdit;
        }
        if (reference.SortName != sortName || !reference.Tags.SequenceEqual(tags))
            UpdateModReference(reference with { SortName = sortName, Tags = tags });
    }
}

