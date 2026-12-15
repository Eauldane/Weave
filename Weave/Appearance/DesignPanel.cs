using System.Collections.Immutable;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private readonly DesignLibraryStore designStore;
    private ImmutableArray<SavedDesign> designs = [];
    private Guid? selectedDesign;
    private string designSearch = string.Empty;
    private Guid designActionTarget;
    private bool renameDesign, openDesignAction;
    private string renameDesignName = string.Empty;
    private bool designFavoritesOnly, applyModel = true, designLoadFailed;
    public ImmutableArray<SavedDesign> Designs => designs;
    public Func<NativeActor, DesignApplication, CancellationToken, Task>? ApplyDesignWithResources { private get; set; }
    public Func<ImmutableArray<DesignModSettings>>? DesignModChoices { private get; set; }
    public DesignApplication ResolveDesign(SavedDesign design, uint job, int? gearset, IReadOnlyDictionary<Guid, AppearanceState>? decoded = null,
        DesignFields include = DesignFields.All, Func<AppearanceState, AppearanceState>? filter = null)
        => DesignApplication.Resolve(design, designs, job, gearset, items.JobGroupMatches, decoded, include, filter);
    public uint CustomizationUnlockLink(CustomizationBody body, byte gender, byte clan, byte face, int field)
    {
        var values = body.Values.ToArray();
        if ((body.ApplyMask & (1UL << 1)) == 0) values[1] = gender;
        if ((body.ApplyMask & (1UL << 4)) == 0) values[4] = clan;
        if ((body.ApplyMask & (1UL << 5)) == 0) values[5] = face;
        return customization.Get(values, field).Choices.FirstOrDefault(choice => choice.Value == values[field])?.UnlockLink ?? 0;
    }
    private string saveDesignName = "New design";
    private void DrawSaveDesignPopup(bool fromActor = true)
    {
        ImGui.BeginDisabled(designLoadFailed || fromActor && actor is null);
        if (ImGui.Button(fromActor ? "Save as design..." : "New design")) ImGui.OpenPopup("SaveEditorDesign");
        if (ImGui.BeginPopup("SaveEditorDesign"))
        {
            ImGui.InputText("Name", ref saveDesignName, 256);
            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(saveDesignName));
            if (ImGui.Button("Save"))
            {
                try
                {
                    var document = fromActor
                        ? (actor is { } target ? appearance.ReadAppearance(target) : null)?.SelectApplyFields(true)
                            ?? throw new InvalidOperationException("The actor's appearance is unavailable.")
                        : DesignDefaults;
                    var saved = new SavedDesign(Guid.NewGuid(), saveDesignName.Trim(), document.Encode()) { ApplyModel = fromActor && applyModel };
                    if (StoreDesigns(designs.Add(saved)))
                    {
                        selectedDesign = saved.Id;
                        designSection = "Equipment";
                        designSearch = string.Empty;
                        designFavoritesOnly = false;
                        ImGui.CloseCurrentPopup();
                    }
                }
                catch (Exception error) { status = error.Message; }
            }
            ImGui.EndDisabled(); ImGui.EndPopup();
        }
        ImGui.EndDisabled();
    }

    private void LoadDesignLibrary()
    {
        try
        {
            designs = designStore.Load();
            designDrafts.Clear();
            if (!designs.Any(design => design.Id == selectedDesign)) selectedDesign = designs.FirstOrDefault()?.Id;
            designLoadFailed = false;
        }
        catch (Exception error) { status = error.Message; designLoadFailed = true; }
    }
    private bool StoreDesigns(ImmutableArray<SavedDesign> next)
    {
        try { designStore.Save(next); designs = next; status = "Design saved"; return true; }
        catch (Exception error) { status = error.Message; return false; }
    }
    private void DrawDesignList()
    {
        ImGui.SetNextItemWidth(-1); ImGui.InputTextWithHint("##DesignSearch", "Search designs", ref designSearch, 256);
        ImGui.Checkbox("Favourites only", ref designFavoritesOnly);
        if (ImGui.BeginChild("DesignList", new(0, -ImGui.GetFrameHeightWithSpacing() - 6)))
        {
            var visible = designs.Where(d => (!designFavoritesOnly || d.Favorite) && (designSearch.Length == 0
                         || d.Name.Contains(designSearch, StringComparison.OrdinalIgnoreCase) || d.Folder.Contains(designSearch, StringComparison.OrdinalIgnoreCase)
                         || d.Tags.Any(t => t.Contains(designSearch, StringComparison.OrdinalIgnoreCase))))
                         .OrderBy(d => d.Folder, StringComparer.OrdinalIgnoreCase).ThenByDescending(d => d.Favorite).ThenBy(d => d.Name).ToArray();
            string? folder = null;
            foreach (var design in visible)
            {
                if (!string.Equals(folder, design.Folder, StringComparison.OrdinalIgnoreCase))
                {
                    folder = design.Folder;
                    ImGui.TextDisabled(folder.Length == 0 ? "Unfiled" : folder);
                }
                ImGui.PushID(design.Id.ToString());
                var dirty = designDrafts.TryGetValue(design.Id, out var draft) && draft.Changed;
                var label = (design.Favorite ? "* " : string.Empty) + design.Name + (dirty ? " *" : string.Empty);
                if (ImGui.Selectable(label + "###Design", selectedDesign == design.Id)) selectedDesign = design.Id;
                if (ImGui.BeginPopupContextItem("DesignContext"))
                {
                    if (ImGui.MenuItem("Rename...", "", false, !designLoadFailed)) RequestDesignAction(design, rename: true);
                    if (ImGui.MenuItem("Delete...", "", false, !designLoadFailed)) RequestDesignAction(design, rename: false);
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
            if (visible.Length == 0) ImGui.TextDisabled(designs.IsEmpty ? "No designs" : "No matches");
        }
        ImGui.EndChild();
        DrawSaveDesignPopup(fromActor: false); ImGui.SameLine();
        ImGui.BeginDisabled(designLoadFailed);
        if (ImGui.Button("Import...")) ImGui.OpenPopup("DesignImport");
        if (ImGui.BeginPopup("DesignImport"))
        {
            if (ImGui.MenuItem("From file...")) dialogs.OpenFileDialog("Import design", ".css,.json,.*", (accepted, file) =>
            { if (accepted) StartAppearanceImport(file); });
            if (ImGui.MenuItem("From clipboard")) StartClipboardImport();
            if (ImGui.MenuItem("Glamourer presets...")) openGlamourerImport = true;
            ImGui.EndPopup();
        }
        DrawGlamourerImport();
        ImGui.EndDisabled();
    }

    private void RequestDesignAction(SavedDesign design, bool rename)
    {
        designActionTarget = design.Id;
        renameDesign = rename;
        renameDesignName = design.Name;
        openDesignAction = true;
    }

    private void DrawDesignActionPopup()
    {
        var title = renameDesign ? "Rename design###DesignLibraryAction" : "Delete design###DesignLibraryAction";
        if (openDesignAction)
        {
            ImGui.OpenPopup(title);
            openDesignAction = false;
        }
        if (!ImGui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize)) return;
        var design = designs.FirstOrDefault(entry => entry.Id == designActionTarget);
        if (design is null || designLoadFailed) ImGui.CloseCurrentPopup();
        else
        {
            if (renameDesign)
            {
                if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                var submit = ImGui.InputText("Name", ref renameDesignName, 256, ImGuiInputTextFlags.EnterReturnsTrue);
                var name = renameDesignName.Trim();
                ImGui.BeginDisabled(name.Length == 0);
                if ((ImGui.Button("Rename") || submit) && name.Length > 0 && StoreDesigns(designs.Replace(design, design with { Name = name })))
                {
                    if (designDrafts.TryGetValue(design.Id, out var draft)) draft.Name = name;
                    status = "Design renamed";
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndDisabled();
            }
            else
            {
                ImGui.TextUnformatted(design.Name);
                if (ImGui.Button("Delete") && StoreDesigns(designs.Remove(design)))
                {
                    designDrafts.Remove(design.Id);
                    if (selectedDesign == design.Id) selectedDesign = designs.FirstOrDefault()?.Id;
                    status = "Design deleted";
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private SavedDesign SaveDesign(SavedDesign existing, DesignDraft draft)
    {
        try
        {
            var saved = existing with
            {
                Name = draft.Name.Trim(), Document = draft.State.Encode(),
                ApplyModel = draft.ApplyModel, Favorite = draft.Favourite,
                Folder = string.Join('/', draft.Folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
                Tags = draft.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
                Color = draft.Colour.Trim(),
                Links = draft.Links, Policies = draft.Policies, Mods = draft.Mods,
            };
            if (StoreDesigns(designs.Replace(existing, saved)))
            {
                draft.Changed = false;
                designDrafts.Remove(existing.Id);
                return saved;
            }
        }
        catch (Exception error) { status = error.Message; }
        return existing;
    }
    private async Task<Action> ApplySavedDesign(NativeActor target, SavedDesign design, CancellationToken token)
    {
        status = "Applying design";
        var application = ResolveDesign(design, target.Job, appearance.LocalPlayer?.Generation == target.Generation ? NativeAppearanceService.CurrentGearset() : null);
        if (ApplyDesignWithResources is { } apply) await apply(target, application, token);
        else await appearance.ApplyDesign(target, application, token);
        return () => status = string.Empty;
    }
}
