using Dalamud.Bindings.ImGui;
using Weave.Core;
using Weave.Core.Import;
using System.Runtime.InteropServices;

namespace Weave;

public sealed partial class ModsPanel
{
    private bool editingStorage;
    private string storagePath = string.Empty;
    private Action? afterStorageSetup;
    private long nextUninstallCleanup;
    private bool starterSetup;
    private bool setupChecked;
    private string storageError = string.Empty;

    private void CheckStarterSetup()
    {
        if (setupChecked) return;
        setupChecked = true;
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!File.Exists(store.FilePath) || IsWithin(roaming, importer.StorageDirectory) || IsWithin(local, importer.StorageDirectory))
        {
            starterSetup = true;
            OpenModStorage();
            if (IsWithin(roaming, storagePath) || IsWithin(local, storagePath)) storagePath = string.Empty;
        }
    }

    private static bool IsWithin(string root, string path)
        => !string.IsNullOrEmpty(root) && ModImporter.ContainsDirectoryPath(root, path);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    private static extern int CfGetSyncRootInfoByPath(string path, int infoClass, out long info, uint size, out uint returnedLength);

    private static bool IsCloudSynced(string path)
    {
        if (Dalamud.Utility.Util.IsWine()) return false;
        while (!Directory.Exists(path) && Path.GetDirectoryName(path) is { } parent) path = parent;
        try { return CfGetSyncRootInfoByPath(path, 0, out _, sizeof(long), out var length) >= 0 && length == sizeof(long); }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (SEHException) { return false; }
    }

    private static string DownloadsPath()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(in id, 0, 0, out var result) != 0) return string.Empty;
        try { return Marshal.PtrToStringUni(result) ?? string.Empty; }
        finally { Marshal.FreeCoTaskMem(result); }
    }

    private string? ValidateStoragePath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return "Choose an absolute folder path.";
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) == true)
            return "Choose a folder, not a drive root.";
        if (full.Length > 64) return "Choose a shorter path (64 characters maximum).";
        var blocked = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DownloadsPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.GetDirectoryName(Path.GetDirectoryName(libraryDirectory)), Path.GetDirectoryName(Path.GetDirectoryName(Environment.ProcessPath)),
        };
        if (blocked.Any(root => root is not null && IsWithin(root, full))) return "Choose a folder outside the game, Dalamud, AppData, Desktop, Downloads, and Program Files.";
        if (IsCloudSynced(full)) return "Choose a folder outside cloud-synced storage.";
        return null;
    }

    private bool RequireModStorage(Action resume)
    {
        if (!IsWithin(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), importer.StorageDirectory)
            && !IsWithin(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), importer.StorageDirectory))
            return false;
        OpenModStorage();
        afterStorageSetup = resume;
        return true;
    }

    private void OpenModStorage()
    {
        storagePath = importer.StorageDirectory;
        storageError = string.Empty;
        editingStorage = true;
    }

    private void DrawModStorage()
    {
        if (starterSetup) ImGui.TextUnformatted("Storage setup");
        ImGui.SetNextItemWidth(Math.Min(500, ImGui.GetContentRegionAvail().X - 100));
        ImGui.InputTextWithHint("##ModStorage", "Mod installation folder", ref storagePath, 2048);
        ImGui.SameLine();
        if (ImGui.Button("Browse...")) dialogs.OpenFolderDialog("Mod installation folder", (accepted, path) =>
        { if (accepted && editingStorage) storagePath = path; });
        ImGui.TextDisabled("New mod installs and updates");
        if (storageError.Length > 0) ImGui.TextWrapped(storageError);
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(storagePath));
        if (ImGui.Button(afterStorageSetup is null ? "Save storage folder" : "Save and continue")) SaveModStorage(false);
        if (starterSetup)
        {
            ImGui.SameLine();
            if (ImGui.Button("Save and import Penumbra")) SaveModStorage(true);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) { editingStorage = false; starterSetup = false; afterStorageSetup = null; }
    }

    private void SaveModStorage(bool importPenumbra)
    {
        try
        {
            storageError = ValidateStoragePath(storagePath) ?? string.Empty;
            if (storageError.Length > 0) return;
            var next = new ModImporter(libraryDirectory, storageDirectory: storagePath);
            next.CreateStorageDirectory();
            var persisted = SavedState ?? library;
            persisted = persisted with { ModStorageDirectory = next.StorageDirectory };
            store.Save(persisted);
            library = library with { ModStorageDirectory = next.StorageDirectory };
            Volatile.Write(ref savedState, persisted);
            importer = next;
            var resume = afterStorageSetup;
            editingStorage = false; starterSetup = false; afterStorageSetup = null; status = "Storage folder saved";
            if (importPenumbra) openPenumbraImport = true;
            resume?.Invoke();
        }
        catch (Exception e) { storageError = e.Message; }
    }

    private Guid? removingMod;
    private bool openRemoveModPopup;
    private string? uninstallError;

    private void RequestUninstall(Guid id)
    {
        removingMod = id;
        openRemoveModPopup = true;
        uninstallError = null;
    }

    private void DrawRemoveModPopup()
    {
        if (removingMod is not { } id || library.Mods.FirstOrDefault(mod => mod.Id == id) is not { } reference) return;
        const string popup = "Uninstall mod";
        if (openRemoveModPopup) { ImGui.OpenPopup(popup); openRemoveModPopup = false; }
        if (!ImGui.BeginPopupModal(popup, ImGuiWindowFlags.AlwaysAutoResize)) return;
        var pending = reference with { ArchiveDirectory = importer.GetArchiveDirectory(reference) };
        var directory = pending.ArchiveDirectory is null ? null : ModImporter.GetUninstallDirectory(pending);
        ImGui.TextUnformatted($"Uninstall {ModName(reference)}?");
        if (directory is not null) ImGui.TextUnformatted($"Permanently delete folder:\n{directory}");
        if (uninstallError is not null) ImGui.TextWrapped(uninstallError);
        if (ImGui.Button("Uninstall") && UninstallMod(pending, directory)) ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) { removingMod = null; ImGui.CloseCurrentPopup(); }
        ImGui.EndPopup();
    }

    private bool UninstallMod(ModReference reference, string? directory)
    {
        var saved = SavedState ?? library;
        if (directory is not null && (library.UsesModDirectory(directory, reference.Id) || saved.UsesModDirectory(directory, reference.Id)))
        {
            uninstallError = "The folder is used by another mod or override.";
            return false;
        }

        LibraryState Remove(LibraryState state) => state.RemoveMod(reference.Id) with
        {
            PendingModUninstalls = directory is null ? state.PendingModUninstalls : state.PendingModUninstalls.Add(reference),
        };

        var state = Remove(saved);
        try
        {
            if (directory is not null) importer.ValidateUninstallTarget(reference);
            CommitModMetadata();
            store.Save(state);
        }
        catch (Exception e) { uninstallError = e.Message; return false; }

        library = Remove(library);
        loaded.Remove(reference.Id);
        loadErrors.Remove(reference.Id);
        selectedMod = null; editingMod = null; effective = null;
        var definitions = ModDefinitions.Remove(reference.Id);
        Volatile.Write(ref publishedMods, definitions);
        Volatile.Write(ref savedState, state);
        removingMod = null;
        status = "Uninstalling mod";
        nextUninstallCleanup = 0;
        operation = FinishRemoval();
        return true;

        async Task<Action> FinishRemoval()
        {
            try
            {
                await resources.RefreshLocalCollections(state, definitions, defaults, cancellation.Token);
                return () => status = directory is null ? "Mod uninstalled" : "Waiting to delete mod files";
            }
            catch (Exception e)
            {
                return () => status = $"Collection refresh failed. {e.Message}";
            }
        }
    }

    private void ProcessPendingModUninstalls()
    {
        if (Busy || loadFailed || library.PendingModUninstalls.IsEmpty || Environment.TickCount64 < nextUninstallCleanup) return;
        nextUninstallCleanup = Environment.TickCount64 + 5000;
        foreach (var reference in library.PendingModUninstalls)
        {
            var directory = ModImporter.GetUninstallDirectory(reference);
            if (library.UsesModDirectory(directory) || SavedState?.UsesModDirectory(directory) == true)
            {
                CompleteUninstallCleanup(reference, "Mod folder is used by another mod or override");
                return;
            }
            if (resources.UsesModDirectory(directory)) continue;
            var currentImporter = importer;
            operation = Task.Run<Action>(() =>
            {
                try
                {
                    currentImporter.DeleteUninstalledMod(reference);
                    return () => CompleteUninstallCleanup(reference, "Mod uninstalled");
                }
                catch (Exception e)
                {
                    return () => { status = $"{directory} — {e.Message}"; nextUninstallCleanup = Environment.TickCount64 + 30000; };
                }
            });
            return;
        }
    }

    private void CompleteUninstallCleanup(ModReference reference, string message)
    {
        var pending = library.PendingModUninstalls.Remove(reference);
        var persisted = (SavedState ?? library) with { PendingModUninstalls = pending };
        try
        {
            store.Save(persisted);
            library = library with { PendingModUninstalls = pending };
            Volatile.Write(ref savedState, persisted);
            nextUninstallCleanup = 0;
            status = message;
        }
        catch (Exception e) { status = e.Message; }
    }
}
