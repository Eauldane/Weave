using System.Collections.Immutable;
using Dalamud.Bindings.ImGui;
using Weave.Core.Import;

namespace Weave;

public sealed partial class ModsPanel
{
    private string penumbraConfigPath = string.Empty;
    private string penumbraModPath = string.Empty;
    private string penumbraImportSummary = string.Empty;
    private bool importPenumbraAssignments = true;
    private ImmutableArray<string> penumbraImportWarnings = [];

    private bool openPenumbraImport;
    private void DrawPenumbraImport(bool showButton = true)
    {
        if (showButton && ImGui.Button("Import Penumbra")) openPenumbraImport = true;
        if (openPenumbraImport)
        {
            openPenumbraImport = false;
            if (penumbraModPath.Length == 0 && Directory.Exists(penumbraConfigPath)) ReadPenumbraPath();
            ImGui.OpenPopup("PenumbraImport");
        }
        if (!ImGui.BeginPopup("PenumbraImport")) return;
        ImGui.SetNextItemWidth(400); ImGui.InputText("Config folder", ref penumbraConfigPath, 2048);
        ImGui.SameLine(); if (ImGui.SmallButton("Browse##PenumbraConfig")) dialogs.OpenFolderDialog("Penumbra config folder", (accepted, path) =>
        { if (accepted) { penumbraConfigPath = path; ReadPenumbraPath(); } });
        ImGui.SetNextItemWidth(400); ImGui.InputText("Mod folder", ref penumbraModPath, 2048);
        ImGui.SameLine(); if (ImGui.SmallButton("Browse##PenumbraMods")) dialogs.OpenFolderDialog("Penumbra mod library", (accepted, path) =>
        { if (accepted) penumbraModPath = path; });
        if (ImGui.SmallButton("Read mod path")) ReadPenumbraPath();
        ImGui.Checkbox("Import active assignments", ref importPenumbraAssignments);
        DrawDeduplicateOnImport();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(penumbraModPath) || string.IsNullOrWhiteSpace(penumbraConfigPath));
        if (ImGui.Button("Import")) { StartPenumbraImport(); ImGui.CloseCurrentPopup(); }
        ImGui.EndDisabled(); ImGui.EndPopup();
    }

    private void ReadPenumbraPath()
    {
        try { penumbraModPath = new PenumbraLibraryImporter(importer).ReadModDirectory(penumbraConfigPath); }
        catch (Exception exception) { status = exception.Message; }
    }

    private void StartPenumbraImport()
    {
        if (Busy || loadFailed) return;
        if (RequireModStorage(StartPenumbraImport)) return;
        CommitModMetadata();
        var state = library; var definitions = loaded.ToImmutableDictionary(); var token = cancellation.Token;
        var modPath = penumbraModPath; var configPath = penumbraConfigPath; var assignments = importPenumbraAssignments;
        status = "Importing Penumbra"; penumbraImportSummary = string.Empty; penumbraImportWarnings = [];
        var progress = BeginImportProgress();
        operation = Task.Run<Action>(() =>
        {
            var result = new PenumbraLibraryImporter(importer, npcNames: items.NpcNames).Import(modPath, configPath, state, definitions, progress, token, assignments);
            return () =>
            {
                library = result.Library;
                foreach (var mod in result.Mods) { loaded[mod.Id] = mod; loadErrors.Remove(mod.Id); }
                if (!result.Mods.IsEmpty) SelectConflictMod(result.Mods[0].Id);
                penumbraImportWarnings = result.Warnings;
                penumbraImportSummary = $"Mods: {result.AddedMods}   Collections: {result.AddedCollections}   Warnings: {result.Warnings.Length}";
                Changed(); SaveAndApply();
            };
        }, token);
    }

    private void DrawPenumbraImportResult()
    {
        if (penumbraImportSummary.Length == 0) return;
        ImGui.TextUnformatted(penumbraImportSummary);
        if (!penumbraImportWarnings.IsEmpty && ImGui.CollapsingHeader("Import warnings"))
        {
            if (ImGui.BeginChild("PenumbraWarnings", new(0, 130)))
            {
                ImGui.PushTextWrapPos(0);
                foreach (var warning in penumbraImportWarnings) ImGui.TextUnformatted(warning);
                ImGui.PopTextWrapPos();
            }
            ImGui.EndChild();
        }
    }
}
