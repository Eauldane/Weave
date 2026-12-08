using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private string collectionName = string.Empty;
    private Guid collectionActionTarget;
    private bool renameCollection, openCollectionAction;

    private void RequestCollectionAction(ModCollection collection, bool rename)
    {
        collectionActionTarget = collection.Id;
        collectionName = collection.Name;
        renameCollection = rename;
        openCollectionAction = true;
    }

    private void DrawCollectionOptions(ModCollection collection)
    {
        if (ImGui.SmallButton("Rename")) RequestCollectionAction(collection, rename: true);
        ImGui.SameLine();
        ImGui.BeginDisabled(library.Collections.Length == 1);
        if (ImGui.SmallButton("Delete...")) RequestCollectionAction(collection, rename: false);
        ImGui.EndDisabled();
    }

    private void DrawCollectionActionPopup()
    {
        var title = renameCollection ? "Rename collection###CollectionLibraryAction" : "Delete collection###CollectionLibraryAction";
        if (openCollectionAction)
        {
            ImGui.OpenPopup(title);
            openCollectionAction = false;
        }
        if (!ImGui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize)) return;
        var collection = library.Collections.FirstOrDefault(entry => entry.Id == collectionActionTarget);
        if (collection is null) ImGui.CloseCurrentPopup();
        else
        {
            if (renameCollection)
            {
                if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                var submit = ImGui.InputText("Name", ref collectionName, 128, ImGuiInputTextFlags.EnterReturnsTrue);
                var valid = CollectionNameAvailable(collectionName, collection.Id);
                ImGui.BeginDisabled(!valid);
                if ((ImGui.Button("Rename") || submit) && valid)
                {
                    library = library.RenameCollection(collection.Id, collectionName);
                    Changed();
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndDisabled();
            }
            else
            {
                var id = collection.Id;
                ImGui.TextUnformatted(collection.Name);
                ImGui.TextUnformatted("Default: " + (library.DefaultAssignment?.Collection == id ? "Yes" : "No"));
                ImGui.TextUnformatted($"Assignments: {library.Assignments.Count(r => r.Collection == id)}");
                ImGui.TextUnformatted($"Inherited by: {library.Collections.Count(c => c.Parents.Contains(id))}");
                ImGui.BeginDisabled(library.Collections.Length == 1);
                if (ImGui.Button("Delete"))
                {
                    library = library.RemoveCollection(id);
                    Changed();
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndDisabled();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawInheritance(ModCollection collection)
    {
        if (ImGui.BeginCombo("Inherit from", "Select collection"))
        {
            foreach (var candidate in library.Collections)
            {
                if (collection.Parents.Contains(candidate.Id) || library.GetInheritance(candidate).Any(c => c.Id == collection.Id)) continue;
                ImGui.PushID(candidate.Id.ToString());
                if (ImGui.Selectable(candidate.Name))
                {
                    collection = collection with { Parents = collection.Parents.Add(candidate.Id) }; SetCollection(collection);
                }
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }
        if (ImGui.BeginTable("Parents", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("Order"); ImGui.TableSetupColumn("Collection"); ImGui.TableSetupColumn(string.Empty); ImGui.TableHeadersRow();
            var parents = collection.Parents;
            for (var i = 0; i < collection.Parents.Length; i++)
            {
                ImGui.PushID(i); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted((i + 1).ToString());
                ImGui.TableNextColumn(); ImGui.TextUnformatted(library.Collections.Single(c => c.Id == collection.Parents[i]).Name);
                ImGui.TableNextColumn();
                ImGui.BeginDisabled(i == 0); if (ImGui.SmallButton("Up")) parents = MoveParent(collection.Parents, i, i - 1); ImGui.EndDisabled();
                ImGui.SameLine(); ImGui.BeginDisabled(i + 1 == collection.Parents.Length);
                if (ImGui.SmallButton("Down")) parents = MoveParent(collection.Parents, i, i + 1); ImGui.EndDisabled();
                ImGui.SameLine(); if (ImGui.SmallButton("Remove")) parents = collection.Parents.RemoveAt(i);
                ImGui.PopID();
            }
            ImGui.EndTable();
            if (parents != collection.Parents) { collection = collection with { Parents = parents }; SetCollection(collection); }
        }
        ImGui.TextUnformatted("Resolution order");
        var order = 0;
        foreach (var source in library.GetInheritance(collection)) ImGui.TextUnformatted($"{++order}. {source.Name}");
    }

    private static ImmutableArray<Guid> MoveParent(ImmutableArray<Guid> parents, int from, int to)
        => parents.RemoveAt(from).Insert(to, parents[from]);
}
