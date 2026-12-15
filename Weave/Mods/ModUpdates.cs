using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class ModsPanel
{
    private Guid? updatedMod;
    private ImmutableArray<ModSelectionReset> resetSelections = [];

    private void DrawModUpdates(ModReference reference)
    {
        if (importer.GetArchiveDirectory(reference) is null) return;
        if (ImGui.SmallButton("Reload")) StartModUpdate(reference.Id, reference.Directory, reload: true);
        ImGui.SameLine();
        if (ImGui.SmallButton("Update archive")) dialogs.OpenFileDialog("Update mod", ".pmp,.ttmp,.ttmp2,.zip,.7z,.*", (accepted, path) =>
        { if (accepted) StartModUpdate(reference.Id, path); });
        ImGui.SameLine();
        if (ImGui.SmallButton("Update folder")) dialogs.OpenFolderDialog("Update mod folder", (accepted, path) =>
        { if (accepted) StartModUpdate(reference.Id, path); });
        if (updatedMod == reference.Id && !resetSelections.IsEmpty && ImGui.CollapsingHeader("Reset selections"))
            foreach (var reset in resetSelections)
                ImGui.TextUnformatted($"{library.Collections.FirstOrDefault(c => c.Id == reset.Collection)?.Name ?? reset.Collection.ToString()} / {reset.Group}");
    }

    private void StartModUpdate(Guid id, string path, bool reload = false)
    {
        if (Busy || loadFailed || library.Mods.FirstOrDefault(reference => reference.Id == id) is not { } target) return;
        if (importer.GetArchiveDirectory(target) is null) return;
        if (!reload && RequireModStorage(() => StartModUpdate(id, path))) return;
        CommitModMetadata();
        var token = cancellation.Token; var secret = password;
        var previous = loaded.GetValueOrDefault(id)?.Definition;
        var deduplicate = library.DeduplicateOnImport;
        status = "Updating mod";
        var progress = reload ? null : BeginImportProgress();
        operation = Task.Run<Action>(async () =>
        {
            token.ThrowIfCancellationRequested();
            var mod = reload ? importer.ReadInstalledMod(target)
                : Directory.Exists(path) ? importer.InstallFolder(path, id, progress, token, deduplicate)
                : await importer.ImportArchiveAsync(path, progress, string.IsNullOrEmpty(secret) ? null : secret, token, id, deduplicate);
            return () =>
            {
                var updated = library.UpdateMod(mod, previous);
                library = updated.Library; loaded[id] = mod; loadErrors.Remove(id);
                updatedMod = id; resetSelections = updated.Resets;
                SelectConflictMod(id);
                Changed(); status = resetSelections.IsEmpty ? "Mod updated" : $"Mod updated — Reset selections: {resetSelections.Length}";
                if (!mod.MissingFiles.IsEmpty) status += $" — Missing files ({mod.MissingFiles.Length})";
            };
        }, token);
    }
}
