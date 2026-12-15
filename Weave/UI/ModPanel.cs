using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class ModsPanel
{
    private string importPath = string.Empty;
    private string password = string.Empty;
    private ImportProgress? importProgress;

    private sealed class ImportProgressReporter(ModsPanel panel) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => Volatile.Write(ref panel.importProgress, value);
    }

    private IProgress<ImportProgress> BeginImportProgress()
    {
        importProgress = new("Preparing import", 0, 0, string.Empty);
        return new ImportProgressReporter(this);
    }

    private void DrawDeduplicateOnImport()
    {
        var enabled = library.DeduplicateOnImport;
        if (ImGui.Checkbox("Deduplicate files on import", ref enabled))
        {
            library = library with { DeduplicateOnImport = enabled };
            Changed();
        }
    }

    private void DrawMods(ModCollection collection, Func<ChangedObject, CancellationToken, Task>? applyChangedItem)
    {
        if (editingStorage) { DrawModStorage(); return; }
        DrawPenumbraImportResult();
        DrawModBrowser(collection, applyChangedItem);
    }

    private void DrawModImportMenu(ModCollection collection)
    {
        if (ImGui.Button("Import...")) ImGui.OpenPopup("ModImportMenu");
        var options = false;
        if (ImGui.BeginPopup("ModImportMenu"))
        {
            if (ImGui.MenuItem("Mod archive...")) dialogs.OpenFileDialog("Import mod", ".pmp,.ttmp,.ttmp2,.zip,.7z,.*", (accepted, path) =>
            { if (accepted) StartModImport(Current, path); });
            if (ImGui.MenuItem("Mod folder...")) dialogs.OpenFolderDialog("Add mod folder", (accepted, path) =>
            { if (accepted) StartModImport(Current, path); });
            if (ImGui.MenuItem("Penumbra library...")) openPenumbraImport = true;
            if (ImGui.MenuItem("Import options...")) options = true;
            ImGui.EndPopup();
        }
        DrawPenumbraImport(false);
        if (options) ImGui.OpenPopup("ImportOptions");
        if (ImGui.BeginPopup("ImportOptions"))
        {
            ImGui.SetNextItemWidth(400); ImGui.InputText("Path", ref importPath, 2048);
            ImGui.SetNextItemWidth(400); ImGui.InputText("Password", ref password, 256, ImGuiInputTextFlags.Password);
            DrawDeduplicateOnImport();
            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(importPath));
            if (ImGui.Button("Import")) { StartModImport(collection, importPath); ImGui.CloseCurrentPopup(); }
            ImGui.EndDisabled(); ImGui.EndPopup();
        }
    }

    private void StartModImport(ModCollection collection, string path)
    {
        if (Busy || loadFailed) return;
        if (RequireModStorage(() => StartModImport(Current, path))) return;
        importPath = path;
        var secret = password; var token = cancellation.Token;
        var deduplicate = library.DeduplicateOnImport;
        status = "Importing";
        var progress = BeginImportProgress();
        operation = Task.Run<Action>(async () =>
        {
            var mod = Directory.Exists(path) ? importer.InstallFolder(path, progress: progress, token: token, deduplicate: deduplicate)
                : await importer.ImportArchiveAsync(path, progress, string.IsNullOrEmpty(secret) ? null : secret, token, deduplicate: deduplicate);
            return () =>
            {
                loaded.Add(mod.Id, mod);
                library = library with { Mods = library.Mods.Add(new(mod.Id, mod.Directory) { ArchiveDirectory = mod.ArchiveDirectory }) };
                SetCollection(collection with { Mods = collection.Mods.Add(mod.Id, ModSettings.Disabled with { Enabled = true }) });
                SelectConflictMod(mod.Id);
                if (SaveLibrary() && !mod.MissingFiles.IsEmpty)
                    status = $"Imported with missing files ({mod.MissingFiles.Length}). See Missing files on the mod.";
            };
        }, token);
    }

    private static void DrawDescription(string description, bool beforeLabel = false)
    {
        if (string.IsNullOrWhiteSpace(description)) return;
        if (!beforeLabel) ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
            ImGui.TextUnformatted(FontAwesomeIcon.InfoCircle.ToIconString());
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 32);
            ImGui.TextUnformatted(description);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
        if (beforeLabel) ImGui.SameLine();
    }

    private static ModSettings DrawGroups(ModDefinition mod, ModSettings settings)
    {
        var selected = new Dictionary<Guid, bool>();
        foreach (var group in mod.Groups)
        {
            var value = settings.Selections.GetValueOrDefault(group.Id, group.DefaultSelection);
            if (group.Type == GroupType.Single && group.Options.Length != 0) value = Math.Min(value, (ulong)group.Options.Length - 1);
            for (var i = 0; i < group.Options.Length; i++)
                if (group.Options[i].Id != Guid.Empty) selected[group.Options[i].Id] = group.Type == GroupType.Single ? value == (ulong)i : (value & (1UL << i)) != 0;
        }
        foreach (var group in mod.Groups)
        {
            ImGui.PushID(group.Id.ToString());
            ImGui.BeginDisabled(group.Condition?.Evaluate(selected) == false);
            ImGui.TextUnformatted(group.Name);
            DrawDescription(group.Description);
            ImGui.SameLine(); if (ImGui.SmallButton("Reset")) settings = settings with { Selections = settings.Selections.Remove(group.Id) };
            var value = settings.Selections.GetValueOrDefault(group.Id, group.DefaultSelection);
            var changed = false;
            if (group.Type == GroupType.Single)
            {
                if (group.Options.Length != 0)
                {
                    value = Math.Min(value, (ulong)group.Options.Length - 1);
                    if (ImGui.BeginCombo("##selection", group.Options[(int)value].Name))
                    {
                        for (var i = 0; i < group.Options.Length; i++)
                        {
                            var option = group.Options[i];
                            ImGui.PushID(i); ImGui.BeginDisabled(option.Condition?.Evaluate(selected) == false);
                            DrawDescription(option.Description, beforeLabel: true);
                            if (ImGui.Selectable(option.Name, value == (ulong)i)) { value = (ulong)i; changed = true; }
                            ImGui.EndDisabled(); ImGui.PopID();
                        }
                        ImGui.EndCombo();
                    }
                    DrawDescription(group.Options[(int)value].Description);
                }
            }
            else
            {
                for (var i = 0; i < group.Options.Length; i++)
                {
                    var option = group.Options[i]; var on = (value & (1UL << i)) != 0;
                    ImGui.PushID(i); ImGui.BeginDisabled(option.Condition?.Evaluate(selected) == false);
                    if (ImGui.Checkbox(option.Name, ref on)) { value = on ? value | (1UL << i) : value & ~(1UL << i); changed = true; }
                    DrawDescription(option.Description);
                    ImGui.EndDisabled(); ImGui.PopID();
                }
            }
            if (changed) settings = settings with { Selections = settings.Selections.SetItem(group.Id, value) };
            ImGui.EndDisabled(); ImGui.PopID();
        }
        return settings;
    }
}
