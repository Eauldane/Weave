using System.Collections.Immutable;
using System.Numerics;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Plugin.Services;
using ElezenTools.UI;
using Weave.Core;
using Weave.Core.Import;
using Weave.Appearance;
using Weave.Appearance.Core;

namespace Weave;

public sealed partial class ModsPanel : IDisposable
{
    private static readonly string[] MetadataNames = ["IMC", "EQDP", "EQP", "EST", "GMP", "RSP", "Global EQP", "ATCH", "SHP", "ATR"];
    private LibraryState library = LibraryState.Create();
    private readonly LibraryStore store;
    private readonly string libraryDirectory;
    private ModImporter importer;
    private readonly IImcDefaults defaults;
    private readonly NativeResourceService resources;
    private readonly FileDialogManager dialogs;
    private readonly GameItemModels items;
    private readonly GameCustomizationData customization;
    private readonly ITextureProvider textures;
    private LibraryState? savedState;
    private ImmutableDictionary<Guid, ImportedMod> publishedMods = ImmutableDictionary<Guid, ImportedMod>.Empty;
    public LibraryState? SavedState => Volatile.Read(ref savedState);
    public ImmutableDictionary<Guid, ImportedMod> ModDefinitions => Volatile.Read(ref publishedMods);
    internal bool IsLoadingLibrary => loading || restoringDefault;
    public IImcDefaults Defaults => defaults;
    public Func<ImmutableArray<SavedDesign>> AvailableDesigns { get; set; } = () => [];
    internal ImmutableArray<DesignModSettings> DesignModChoices()
    {
        var settings = library.GetModSettings(Current);
        return library.Mods.Where(reference => loaded.ContainsKey(reference.Id)).Select(reference =>
        {
            var mod = loaded[reference.Id].Definition;
            var saved = settings.GetValueOrDefault(reference.Id)?.Settings ?? ModSettings.Disabled;
            return new DesignModSettings(mod.Id, Path.GetFileName(Path.TrimEndingDirectorySeparator(reference.Directory)), mod.Name,
                saved.Enabled ? DesignModState.Enabled : DesignModState.Disabled, saved.Priority, mod.Groups.Select(group =>
                {
                    var value = saved.Selections.GetValueOrDefault(group.Id, group.DefaultSelection);
                    return new DesignModGroup(group.Id, group.Name, group.Options.Select((option, index) => new DesignOption(option.Id, option.Name,
                        (group.Type == GroupType.Single ? value == (ulong)index : (value & (1UL << index)) != 0)
                            ? DesignOptionState.Enabled : DesignOptionState.Disabled)).ToImmutableArray(), true);
                }).ToImmutableArray());
        }).OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase).ToImmutableArray();
    }
    public string RuleStatus { get; set; } = string.Empty;
    private Dictionary<Guid, ImportedMod> loaded = [];
    private Dictionary<Guid, string> loadErrors = [];
    private EffectiveCollection? effective;
    private bool dirty;
    private bool loading;
    private bool restoringDefault;
    private bool loadFailed;
    private string newName = "New collection";
    private string gamePath = string.Empty;
    private string target = string.Empty;
    private string filePath;
    private string status = "Draft";
    private LocalRedirectKind kind;
    private Task<Action>? operation;
    private CancellationTokenSource cancellation = new();
    private string? requestedSection;
    private string advancedSection = "Metadata";
    public string? ConsumeSectionRequest() { var requested = requestedSection; requestedSection = null; return requested; }

    public ModsPanel(string directory, IImcDefaults defaults, NativeResourceService resources, FileDialogManager dialogs, GameItemModels items,
        GameCustomizationData customization, ITextureProvider textures)
    {
        libraryDirectory = directory;
        store = new(directory); importer = new(directory); this.defaults = defaults; this.resources = resources;
        penumbraConfigPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(directory))!, "Penumbra");
        this.dialogs = dialogs; this.items = items; this.customization = customization; this.textures = textures;
        filePath = Path.Combine(directory, "resources.css");
        LoadLibrary();
    }
    public bool Busy => operation is not null;
    public bool ConsumeLibraryFocus() { var requested = focusModLibrary; focusModLibrary = false; return requested; }
    public void Update()
    {
        PollOperation();
        ProcessPendingModUninstalls();
    }

    internal void Draw(string section = "Mods", Action? characterPicker = null,
        Func<ChangedObject, CancellationToken, Task>? applyChangedItem = null)
    {
        if (Busy && ImGui.Button("Cancel")) cancellation.Cancel();
        ImGui.BeginDisabled(Busy || loadFailed);
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y + 1;
        if (ImGui.BeginChild("SectionContent", new(0, -footer), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (section == "Collections") DrawCollectionWorkspace(characterPicker ?? (() => { }));
            else if (section == "Automation") DrawDesignRules();
            else
            {
                ImGui.SetNextItemWidth(300);
                if (ImGui.BeginCombo("Editing collection", Current.Name))
                {
                    foreach (var item in library.Collections)
                        if (ImGui.Selectable(item.Name, Current.Id == item.Id))
                        { library = library with { SelectedCollection = item.Id }; effective = null; dirty = true; }
                    ImGui.EndCombo();
                }
                ImGui.SameLine(); if (ImGui.Button("Manage")) requestedSection = "Collections";
                if (section == "Mods") DrawMods(Current, applyChangedItem);
                else if (section == "Changes")
                {
                    if (dirty && (SavedState is not { } saved || (saved with { SelectedCollection = library.SelectedCollection }) != library))
                    {
                        ImGui.SameLine();
                        ImGui.AlignTextToFramePadding();
                        ImGui.TextDisabled("Draft");
                    }
                    DrawChanges(Current, applyChangedItem);
                }
                else DrawAdvanced();
            }
        }
        ImGui.EndChild(); ImGui.EndDisabled(); ImGui.Separator();
        var style = ImGui.GetStyle();
        var buttonsWidth = ImGui.CalcTextSize("Reload").X + ImGui.CalcTextSize("Save & apply").X
            + style.FramePadding.X * 4 + style.ItemSpacing.X;
        var footerRight = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        if (status != "Loaded") { ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(status); ImGui.SameLine(); }
        if (Busy && Volatile.Read(ref importProgress) is { } progress)
        {
            var width = Math.Min(240, footerRight - buttonsWidth - ImGui.GetCursorPosX() - style.ItemSpacing.X);
            if (width > 0)
            {
                var total = progress.TotalFiles.GetValueOrDefault();
                var fraction = total > 0 ? Math.Clamp((float)progress.Files / total, 0, 1) : -(float)ImGui.GetTime();
                var label = total > 0 ? $"{progress.Stage} {progress.Files}/{total}" : progress.Stage;
                ImGui.ProgressBar(fraction, new(width, ImGui.GetFrameHeight()), label);
                if (progress.CurrentFile.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(progress.CurrentFile);
                ImGui.SameLine();
            }
        }
        else if (dirty && status != "Modified") { ImGui.AlignTextToFramePadding(); ImGui.TextDisabled("Modified"); ImGui.SameLine(); }
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), footerRight - buttonsWidth));
        ImGui.BeginDisabled(Busy); if (ImGui.Button("Reload")) LoadLibrary(); ImGui.EndDisabled();
        ImGui.SameLine(); ImGui.BeginDisabled(Busy || loadFailed); if (ImGui.Button("Save & apply")) SaveAndApply();
        ImGui.EndDisabled();
    }

    private void DrawAdvanced()
    {
        ImGui.Separator();
        if (!ImGui.BeginTable("AdvancedWorkspace", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV)) return;
        ImGui.TableSetupColumn("Sections", ImGuiTableColumnFlags.WidthFixed, 170);
        ImGui.TableSetupColumn("Editor", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow(); ImGui.TableNextColumn();
        foreach (var name in new[] { "Metadata", "Local overrides", "Conflicts", "Import / export" })
            if (ImGui.Selectable(name, advancedSection == name)) advancedSection = name;
        ImGui.TableNextColumn();
        if (ImGui.BeginChild("AdvancedEditor", new(0, 0)))
        {
            ImGui.TextUnformatted(advancedSection); ImGui.Separator();
            switch (advancedSection)
            {
                case "Metadata": DrawMetadata(Current); break;
                case "Local overrides": DrawResources(Current); break;
                case "Conflicts": DrawCollectionConflicts(Current); break;
                case "Import / export":
                    DrawExport(Current); ImGui.Separator();
                    if (ImGui.Button("Set files-only default")) { var resolved = Resolve(Current); if (resolved is not null) operation = ApplyFiles(Current, resolved, cancellation.Token); }
                    break;
            }
        }
        ImGui.EndChild(); ImGui.EndTable();
    }

    private void DrawResources(ModCollection collection)
    {
        if (ImGui.RadioButton("File", kind == LocalRedirectKind.SourceFile)) kind = LocalRedirectKind.SourceFile;
        ImGui.SameLine(); if (ImGui.RadioButton("Swap", kind == LocalRedirectKind.GamePathSwap)) kind = LocalRedirectKind.GamePathSwap;
        ImGui.InputText("Game path", ref gamePath, 1024); ImGui.InputText(kind == LocalRedirectKind.SourceFile ? "Source file" : "Game file", ref target, 2048);
        if (ImGui.Button("Add"))
        {
            try
            {
                var path = NormalizePath(gamePath);
                var destination = target;
                if (kind == LocalRedirectKind.GamePathSwap) destination = NormalizePath(destination);
                else
                {
                    destination = Path.GetFullPath(destination);
                    if (!File.Exists(destination)) throw new FileNotFoundException("Source file not found.", destination);
                }
                collection = collection with { Overrides = collection.Overrides with
                {
                    Files = collection.Overrides.Files.Where(f => f.GamePath != path).Append(new(path, kind, destination)).ToImmutableArray(),
                }};
                SetCollection(collection);
            }
            catch (Exception e) { status = e.Message; }
        }
        if (!ImGui.BeginTable("Resources", 4, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY, new(0, 320))) return;
        foreach (var label in new[] { "Game path", "Type", "Target", string.Empty }) ImGui.TableSetupColumn(label);
        ImGui.TableHeadersRow(); var remove = -1;
        for (var i = 0; i < collection.Overrides.Files.Length; i++)
        {
            var entry = collection.Overrides.Files[i]; ImGui.PushID(i); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(entry.GamePath);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(entry.Kind == LocalRedirectKind.SourceFile ? "File" : "Swap");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(entry.Target); ImGui.TableNextColumn(); if (ImGui.SmallButton("Remove")) remove = i; ImGui.PopID();
        }
        ImGui.EndTable(); if (remove >= 0) SetCollection(collection with { Overrides = collection.Overrides with { Files = collection.Overrides.Files.RemoveAt(remove) } });
    }

    private void DrawMetadata(ModCollection collection)
    {
        var snapshot = Resolve(collection); if (snapshot is null) return;
        if (!ImGui.BeginTable("Metadata", 2, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg)) return;
        ImGui.TableSetupColumn("Type"); ImGui.TableSetupColumn("Edits"); ImGui.TableHeadersRow();
        for (var i = 0; i < MetadataNames.Length; i++)
        {
            ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(MetadataNames[i]); ImGui.TableNextColumn();
            ImGui.TextUnformatted(snapshot.Metadata.Edits.Count(e => e.Type == i + 1).ToString());
        }
        ImGui.EndTable();
        if (ImGui.CollapsingHeader("Resolved edits") && ImGui.BeginTable("ResolvedMetadata", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 90); ImGui.TableSetupColumn("Resource"); ImGui.TableSetupColumn("Mod"); ImGui.TableHeadersRow();
            foreach (var edit in snapshot.Metadata.Edits)
            {
                var key = CanonicalCodec.MetadataKey(edit); ImGui.PushID(key);
                ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(ConflictType(edit.Type));
                ImGui.TableNextColumn(); var target = MetadataTarget(edit); ImGui.TextUnformatted(target); CopyResourceMenu(target);
                ImGui.TableNextColumn(); if (snapshot.MetadataSources.TryGetValue(key, out var source)) ImGui.TextUnformatted(ConflictName(source));
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }

    private void DrawExport(ModCollection collection)
    {
        ImGui.InputText("File", ref filePath, 2048);
        if (ImGui.Button("Export CSS"))
        {
            var snapshot = Resolve(collection); if (snapshot is null) return;
            var file = filePath; var token = cancellation.Token; status = "Exporting";
            operation = Task.Run<Action>(async () =>
            {
                var document = await ResourceSnapshotBuilder.CreateAsync(snapshot, cancellationToken: token);
                await File.WriteAllBytesAsync(file, CanonicalCodec.EncodeDocument(document, compress: true), token); return () => status = "Exported";
            }, token);
        }
        ImGui.SameLine();
        if (ImGui.Button("Import metadata"))
        {
            var file = filePath; var token = cancellation.Token; status = "Importing";
            operation = Task.Run<Action>(async () =>
            {
                if (new FileInfo(file).Length > new CodecLimits().MaxDocumentBytes) throw new InvalidDataException("File exceeds the document limit.");
                var document = CanonicalCodec.DecodeDocument(await File.ReadAllBytesAsync(file, token));
                if (document.Actors.Length != 1) throw new InvalidDataException("Select a single-actor resource document.");
                var metadata = document.Actors[0].Modules.SingleOrDefault(m => m.Id == ModuleId.Metadata)?.Body as MetadataBody
                    ?? throw new InvalidDataException("Metadata module is absent.");
                return () => SetCollection(collection with { Overrides = collection.Overrides with { Metadata = metadata.Edits } });
            }, token);
        }
    }

    private void PollOperation()
    {
        var completed = operation;
        if (completed?.IsCompleted != true) return;
        var wasLoading = loading;
        operation = null; loading = false; restoringDefault = false;
        importProgress = null;
        try { completed.GetAwaiter().GetResult()(); }
        catch (OperationCanceledException) { status = "Cancelled"; if (wasLoading) loadFailed = true; }
        catch (Exception e) { status = e.Message; if (wasLoading) loadFailed = true; }
        if (cancellation.IsCancellationRequested) { cancellation.Dispose(); cancellation = new(); }
    }
    private ModCollection Current => library.Collections.Single(c => c.Id == library.SelectedCollection);
    private void SaveAndApply()
    {
        if (SaveLibrary()) operation = ApplySavedChanges(library, loaded.ToImmutableDictionary(), cancellation.Token);
    }
    private async Task<Action> ApplySavedChanges(LibraryState state, ImmutableDictionary<Guid, ImportedMod> definitions, CancellationToken token)
    {
        status = "Applying changes"; await resources.RefreshLocalCollections(state, definitions, defaults, token);
        return () => status = "Changes saved";
    }
    private async Task<Action> ApplyCollection(ModCollection collection, EffectiveCollection resolved, CancellationToken token)
    {
        status = "Applying collection"; await resources.ApplyCollection(collection.Id, collection.Name, resolved, token);
        return () => RememberDefault(new(collection.Id), "Collection active");
    }
    private async Task<Action> ApplyFiles(ModCollection collection, EffectiveCollection resolved, CancellationToken token)
    {
        status = "Applying files"; await resources.ApplyFiles(collection.Id, collection.Name, resolved.Files, token);
        return () => RememberDefault(new(collection.Id, true), "Files active");
    }
    private async Task<Action> ClearActive(CancellationToken token)
    {
        status = "Clearing"; await resources.Clear(token); return () => RememberDefault(null, "Cleared");
    }
    private void RememberDefault(DefaultCollectionAssignment? assignment, string success)
    {
        library = library with { DefaultAssignment = assignment }; dirty = true;
        if (SaveLibrary()) status = success;
    }
    private async Task<Action> RestoreDefault(LibraryState state, Dictionary<Guid, ImportedMod> mods, CancellationToken token)
    {
        status = "Restoring default";
        var application = await Task.Run(() => state.ResolveDefault(mods, defaults), token);
        if (application is not { } restored)
        {
            await resources.Clear(token);
            return () => status = loadErrors.Count == 0 ? "Loaded" : $"Unavailable mods: {loadErrors.Count}";
        }
        await resources.ApplyCollection(restored.Collection.Id, restored.Collection.Name, restored.Resources, token);
        return () => status = state.DefaultAssignment!.FilesOnly ? "Files active" : "Collection active";
    }
    private void Changed() { effective = null; dirty = true; status = "Modified"; }
    private void SetCollection(ModCollection collection)
    {
        var index = library.Collections.IndexOf(library.Collections.Single(c => c.Id == collection.Id));
        library = library with { Collections = library.Collections.SetItem(index, collection) }; Changed();
    }
    private static string NormalizePath(string value)
    {
        var path = string.Concat(value.Replace('\\', '/').Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c));
        CanonicalCodec.ValidateResourcePath(path); return path;
    }
    private EffectiveCollection? Resolve(ModCollection collection)
    {
        try { return effective ??= library.Resolve(collection, loaded, defaults); }
        catch (Exception e) { status = e.Message; return null; }
    }
    private bool SaveLibrary()
    {
        try
        {
            CommitModMetadata(); store.Save(library);
            Volatile.Write(ref publishedMods, loaded.ToImmutableDictionary()); Volatile.Write(ref savedState, library with { });
            dirty = false; status = "Saved"; return true;
        }
        catch (Exception e) { status = e.Message; return false; }
    }
    private void LoadLibrary()
    {
        status = "Loading"; loading = true;
        var token = cancellation.Token;
        operation = Task.Run<Action>(() =>
        {
            var state = store.Load(); var mods = new Dictionary<Guid, ImportedMod>(); var errors = new Dictionary<Guid, string>();
            var storedImporter = new ModImporter(libraryDirectory, storageDirectory: state.ModStorageDirectory);
            foreach (var reference in state.Mods)
            {
                token.ThrowIfCancellationRequested();
                try { mods.Add(reference.Id, storedImporter.ReadInstalledMod(reference)); }
                catch (Exception e) { errors.Add(reference.Id, e.Message); }
            }
            return () =>
            {
                importer = storedImporter; library = state; loaded = mods; loadErrors = errors; effective = null; dirty = false; loadFailed = false; editingMod = null;
                conflictPreviewState = null; modFolderTab = null; favouriteMods = false; selectAllModsTab = true; editingStorage = false; afterStorageSetup = null;
                updatedMod = null; resetSelections = [];
                Volatile.Write(ref publishedMods, mods.ToImmutableDictionary()); Volatile.Write(ref savedState, state);
                CheckStarterSetup();
                restoringDefault = true;
                operation = RestoreDefault(state, mods, token);
            };
        }, token);
    }
    public void Dispose()
    {
        PollOperation();
        cancellation.Cancel();
        if (dirty && !loadFailed) SaveLibrary();
        cancellation.Dispose();
    }
}
