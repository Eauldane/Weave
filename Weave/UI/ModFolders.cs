using System.Numerics;
using Dalamud.Bindings.ImGui;
using Weave.Core;
using static Weave.Core.LibraryState;

namespace Weave;

public sealed partial class ModsPanel
{
    private const string ModDragPayload = "WEAVE_MOD_LIST";
    private sealed record FolderRow(string Key, string Parent, string Name, string? Folder = null, ModReference? Mod = null);
    private sealed record FolderDrop(FolderRow Source, string Parent, string? Sibling, bool After);
    private FolderRow? draggedRow;
    private FolderDrop? folderDrop;
    private string? modFolderTab;
    private bool favouriteMods;
    private bool selectAllModsTab;
    private bool revealSelectedMod;
    private Guid? movingMod;
    private string moveFolder = string.Empty;
    private bool editingFolder;
    private string? renamedFolder;
    private string folderParent = string.Empty;
    private string folderPath = string.Empty;
    private string? revealFolder;

    private void DrawModFolderTabs()
    {
        if (!ImGui.BeginTabBar("ModFolders", ImGuiTabBarFlags.FittingPolicyScroll)) return;
        if (ImGui.BeginTabItem("All", selectAllModsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
        {
            modFolderTab = null; favouriteMods = false;
            ImGui.EndTabItem();
        }
        DrawModDropTarget(string.Empty);
        selectAllModsTab = false;
        if (ImGui.BeginTabItem("Favourites"))
        {
            modFolderTab = null; favouriteMods = true;
            ImGui.EndTabItem();
        }
        foreach (var folder in library.ModFolderTabs)
        {
            ImGui.PushID(folder);
            if (ImGui.BeginTabItem(ModFolderName(folder) + "###FolderTab"))
            {
                modFolderTab = folder; favouriteMods = false;
                ImGui.EndTabItem();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(folder);
            DrawModDropTarget(folder);
            if (ImGui.BeginPopupContextItem("FolderTabMenu"))
            {
                if (ImGui.MenuItem("Unpin tab")) ToggleFolderTab(folder);
                ImGui.EndPopup();
            }
            ImGui.PopID();
        }
        ImGui.EndTabBar();
    }

    private IEnumerable<FolderRow> ModFolderRows(LibraryState state)
    {
        var ranks = state.ModOrder.Select((key, index) => (key, index)).ToDictionary(item => item.key, item => item.index, FolderNames);
        return state.GetModFolders().Select(folder => new FolderRow(ModListKey(folder), ModFolderParent(folder), ModFolderName(folder), Folder: folder))
            .Concat(state.Mods.Select(mod => new FolderRow(ModListKey(mod.Id), mod.Folder, mod.SortName ?? ModName(mod), Mod: mod)))
            .OrderBy(row => ranks.GetValueOrDefault(row.Key, int.MaxValue))
            .ThenBy(row => row.Folder is null)
            .ThenByDescending(row => row.Mod?.Favorite == true)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Key, FolderNames);
    }

    private void DrawModFolders(ModReference[] mods, Action<ModReference> drawRow, bool expandMatches)
    {
        var root = modFolderTab ?? string.Empty;
        var visible = mods.Select(mod => mod.Id).ToHashSet();
        var visibleFolders = modFilter != 0 || favouriteMods ? mods.SelectMany(mod => ModFolderParents(mod.Folder)).ToHashSet(FolderNames) : null;
        var rows = ModFolderRows(library).ToLookup(row => row.Parent, FolderNames);
        var reveal = revealFolder ?? (revealSelectedMod ? mods.FirstOrDefault(mod => mod.Id == selectedMod)?.Folder : null);
        revealSelectedMod = false; revealFolder = null;
        DrawFolderContents(root);

        void DrawFolderContents(string parent)
        {
            foreach (var row in rows[parent])
            {
                if (row.Folder is not { } folder)
                {
                    if (row.Mod is { } mod && visible.Contains(mod.Id)) drawRow(mod);
                    continue;
                }
                if (visibleFolders is not null && !visibleFolders.Contains(folder)) continue;
                ImGui.PushID(folder);
                if (expandMatches || reveal is not null && IsInModFolder(reveal, folder)) ImGui.SetNextItemOpen(true, ImGuiCond.Always);
                var open = ImGui.TreeNodeEx(row.Name + "###Folder", ImGuiTreeNodeFlags.SpanAvailWidth);
                DrawModDragSource(row, row.Name);
                DrawModDropTarget(row.Parent, row.Key, folder);
                if (ImGui.BeginPopupContextItem("FolderMenu"))
                {
                    if (ImGui.MenuItem("New subfolder...")) EditFolder(null, folder + "/");
                    if (ImGui.MenuItem("Rename...")) EditFolder(folder, folder);
                    if (ImGui.MenuItem(library.ModFolderTabs.Contains(folder, FolderNames) ? "Unpin tab" : "Pin as tab"))
                        ToggleFolderTab(folder);
                    if (ImGui.MenuItem("Delete empty folder", string.Empty, false, !rows.Contains(folder)))
                        ChangeOrganization(state => state.RemoveEmptyModFolder(folder));
                    ImGui.EndPopup();
                }
                if (open) { DrawFolderContents(folder); ImGui.TreePop(); }
                ImGui.PopID();
            }
        }
    }

    private void DrawModDragSource(FolderRow row, string label)
    {
        if (!ImGui.BeginDragDropSource()) return;
        draggedRow = row;
        ImGui.SetDragDropPayload(ModDragPayload, [1]);
        ImGui.TextUnformatted(label);
        ImGui.EndDragDropSource();
    }

    private void DrawModDropTarget(string parent, string? sibling = null, string? folder = null)
    {
        if (draggedRow is not { } source || FolderNames.Equals(source.Key, sibling) || !ImGui.BeginDragDropTarget()) return;
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var position = (ImGui.GetMousePos().Y - min.Y) / Math.Max(1, max.Y - min.Y);
        var intoFolder = folder is not null && position is > .25f and < .75f;
        var after = position >= .5f;
        var destination = intoFolder ? folder! : parent;
        var invalid = source.Folder is { } moving && (FolderNames.Equals(moving, destination)
            || destination.StartsWith(moving + "/", StringComparison.OrdinalIgnoreCase));
        if (!invalid)
        {
            var reorder = sibling is not null && !intoFolder;
            var flags = ImGuiDragDropFlags.AcceptBeforeDelivery;
            if (reorder) flags |= ImGuiDragDropFlags.AcceptNoDrawDefaultRect;
            var payload = ImGui.AcceptDragDropPayload(ModDragPayload, flags);
            if (!payload.IsNull)
            {
                if (reorder)
                {
                    var y = after ? max.Y : min.Y;
                    ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, y), new Vector2(max.X, y), ImGui.GetColorU32(ImGuiCol.DragDropTarget), 2);
                }
                if (payload.IsDelivery())
                {
                    folderDrop = new(source, destination, reorder ? sibling : null, after);
                    draggedRow = null;
                }
            }
        }
        ImGui.EndDragDropTarget();
    }

    private void ApplyFolderDrop()
    {
        if (folderDrop is not { } drop) return;
        folderDrop = null;
        ChangeOrganization(state =>
        {
            var key = drop.Source.Key;
            if (drop.Source.Mod is { } mod) state = state.MoveModToFolder(mod.Id, drop.Parent);
            else if (drop.Source.Folder is { } folder)
            {
                var destination = JoinFolder(drop.Parent, ModFolderName(folder));
                state = state.MoveModFolder(folder, destination);
                key = ModListKey(destination);
            }
            if (drop.Sibling is null) return state;
            var siblings = ModFolderRows(state).Where(row => FolderNames.Equals(row.Parent, drop.Parent) && !FolderNames.Equals(row.Key, key))
                .Select(row => row.Key).ToList();
            var index = siblings.FindIndex(sibling => FolderNames.Equals(sibling, drop.Sibling));
            if (index < 0) return state;
            siblings.Insert(index + (drop.After ? 1 : 0), key);
            return state.OrderModSiblings(siblings);
        });
        revealFolder = drop.Parent;
    }

    private void EditFolder(string? rename, string path)
    {
        editingFolder = true; renamedFolder = rename;
        folderParent = rename is null ? path.TrimEnd('/') : string.Empty;
        folderPath = rename is null ? string.Empty : path;
    }

    private void DrawEditFolderPopup()
    {
        if (!editingFolder) return;
        var popup = renamedFolder is null ? "New folder###EditFolder" : "Rename folder###EditFolder";
        ImGui.OpenPopup(popup);
        if (!ImGui.BeginPopupModal(popup, ImGuiWindowFlags.AlwaysAutoResize)) return;
        if (folderParent.Length > 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(folderParent + "/");
            ImGui.SameLine(0, 0);
        }
        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("##FolderPath", "Folder / Subfolder", ref folderPath, 256);
        var destination = folderParent.Length > 0 ? JoinFolder(folderParent, folderPath) : folderPath;
        var canCreate = renamedFolder is not null || NormalizeModFolder(folderPath).Length > 0;
        if (!canCreate) ImGui.BeginDisabled();
        if (ImGui.Button(renamedFolder is null ? "Create folder" : "Rename")
            && ChangeOrganization(state => renamedFolder is { } old ? state.MoveModFolder(old, destination) : state.CreateModFolder(destination)))
        {
            revealFolder = NormalizeModFolder(destination); editingFolder = false; ImGui.CloseCurrentPopup();
        }
        if (!canCreate) ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) { editingFolder = false; ImGui.CloseCurrentPopup(); }
        ImGui.EndPopup();
    }

    private void ToggleFolderTab(string folder)
    {
        var tabs = library.ModFolderTabs;
        if (tabs.Contains(folder, FolderNames))
        {
            tabs = tabs.Remove(folder, FolderNames);
            if (FolderNames.Equals(modFolderTab, folder)) { modFolderTab = null; selectAllModsTab = true; }
        }
        else tabs = tabs.Add(folder);
        library = library with { ModFolderTabs = tabs };
        dirty = true; status = "Modified";
    }

    private void DrawMoveModPopup()
    {
        if (movingMod is not { } id || library.Mods.FirstOrDefault(mod => mod.Id == id) is not { } reference) return;
        ImGui.OpenPopup("Move to folder###MoveMod");
        if (!ImGui.BeginPopupModal("Move to folder###MoveMod", ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted(ModName(reference));
        ImGui.SetNextItemWidth(300);
        ImGui.InputTextWithHint("##FolderPath", "Folder / Subfolder", ref moveFolder, 256);
        if (ImGui.BeginCombo("Existing folder", moveFolder.Length == 0 ? "Unsorted" : moveFolder))
        {
            if (ImGui.Selectable("Unsorted", moveFolder.Length == 0)) moveFolder = string.Empty;
            foreach (var folder in library.GetModFolders().Order(StringComparer.CurrentCultureIgnoreCase))
                if (ImGui.Selectable(folder, FolderNames.Equals(folder, moveFolder))) moveFolder = folder;
            ImGui.EndCombo();
        }
        if (ImGui.Button("Move") && ChangeOrganization(state => state.MoveModToFolder(id, moveFolder)))
        {
            SelectConflictMod(id);
            movingMod = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) { movingMod = null; ImGui.CloseCurrentPopup(); }
        ImGui.EndPopup();
    }

    private bool ChangeOrganization(Func<LibraryState, LibraryState> change)
    {
        try
        {
            CommitModMetadata();
            var next = change(library);
            if (ReferenceEquals(library, next)) return true;
            library = next; editingMod = null; dirty = true; status = "Modified";
            if (modFolderTab is { } tab && !library.ModFolderTabs.Contains(tab, FolderNames))
            {
                modFolderTab = null; selectAllModsTab = true;
            }
            return true;
        }
        catch (Exception e) { status = e.Message; return false; }
    }

    private static string JoinFolder(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;
}
