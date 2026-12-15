using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private ImmutableArray<string> importWarnings = [];
    private string glamourerConfigPath = string.Empty;
    private bool openGlamourerImport;

    private void DrawGlamourerImport()
    {
        if (openGlamourerImport) { openGlamourerImport = false; ImGui.OpenPopup("GlamourerImport"); }
        if (!ImGui.BeginPopup("GlamourerImport")) return;
        ImGui.SetNextItemWidth(400); ImGui.InputText("Config or designs folder", ref glamourerConfigPath, 2048);
        ImGui.SameLine();
        if (ImGui.SmallButton("Browse##GlamourerConfig")) dialogs.OpenFolderDialog("Glamourer config or designs folder", (accepted, path) =>
        { if (accepted) glamourerConfigPath = path; });
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(glamourerConfigPath));
        if (ImGui.Button("Import")) { StartGlamourerImport(); ImGui.CloseCurrentPopup(); }
        ImGui.EndDisabled(); ImGui.EndPopup();
    }

    private void StartGlamourerImport()
    {
        if (Busy || designLoadFailed) return;
        var directory = glamourerConfigPath; var existing = designs; var token = cancellation.Token;
        status = "Importing Glamourer";
        operation = Task.Run<Action>(() =>
        {
            var result = GlamourerLibraryImporter.Read(directory, existing, token);
            return () =>
            {
                token.ThrowIfCancellationRequested();
                if (!result.Designs.IsEmpty && !StoreDesigns(designs.AddRange(result.Designs))) return;
                if (!result.Designs.IsEmpty)
                {
                    selectedDesign = result.Designs[0].Id;
                    designSection = "Equipment";
                    designSearch = string.Empty;
                    designFavoritesOnly = false;
                }
                importWarnings = result.Warnings;
                status = $"Imported: {result.Designs.Length}   Skipped: {result.Skipped}   Warnings: {result.Warnings.Length}";
            };
        }, token);
    }

    private void StartAppearanceImport(string file)
    {
        if (Busy || designLoadFailed) return;
        var token = cancellation.Token; status = "Importing";
        operation = Task.Run<Action>(async () =>
        {
            if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("File exceeds the document limit.");
            var imported = AppearanceImport.Read(await File.ReadAllBytesAsync(file, token), Path.GetFileNameWithoutExtension(file));
            return () => { token.ThrowIfCancellationRequested(); PublishImport(imported); };
        }, token);
    }

    private void StartClipboardImport()
    {
        if (Busy || designLoadFailed) return;
        var text = ImGui.GetClipboardText(); var token = cancellation.Token; status = "Importing";
        operation = Task.Run<Action>(() =>
        {
            token.ThrowIfCancellationRequested(); var imported = AppearanceImport.ReadClipboard(text, items, items.ContainsItemModel);
            return () => { token.ThrowIfCancellationRequested(); PublishImport(imported); };
        }, token);
    }

    private void PublishImport(ImportedAppearance imported)
    {
        var design = imported.Save();
        if (!StoreDesigns(designs.Add(design))) return;
        selectedDesign = design.Id;
        designSection = "Equipment";
        designSearch = string.Empty;
        designFavoritesOnly = false;
        importWarnings = imported.Warnings;
        status = importWarnings.IsEmpty ? "Imported" : "Imported — Review details";
    }
}
