using System.Collections.Immutable;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using ElezenTools.UI;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private sealed class DesignDraft(SavedDesign design)
    {
        public AppearanceState State = design.Read();
        public string Name = design.Name, Folder = design.Folder, Tags = string.Join(", ", design.Tags), Colour = design.Color;
        public bool Favourite = design.Favorite, ApplyModel = design.ApplyModel, Changed;
        public ImmutableArray<DesignLink> Links = design.Links;
        public DesignPolicies Policies = design.Policies;
        public ImmutableArray<DesignModSettings> Mods = design.Mods;
    }

    private static readonly AppearanceState DesignDefaults = AppearanceState.CreateDraft();
    private readonly Dictionary<Guid, DesignDraft> designDrafts = [];
    private string designSection = "Equipment";

    private void DrawDesignEditor()
    {
        var selected = designs.FirstOrDefault(design => design.Id == selectedDesign);
        if (selected is null) { ImGui.TextDisabled("No design selected"); return; }
        if (!designDrafts.TryGetValue(selected.Id, out var draft))
            designDrafts[selected.Id] = draft = new DesignDraft(selected);

        ImGui.PushID(selected.Id.ToString());
        if (selected.Folder.Length > 0) ImGui.TextDisabled(selected.Folder);
        ImGui.TextUnformatted(selected.Name); ImGui.SameLine();
        draft.Changed |= ImGui.Checkbox("Favourite", ref draft.Favourite);
        ImGui.SameLine();
        if (ImGui.SmallButton("Actions")) ImGui.OpenPopup("DesignActions");
        DrawDesignActions(selected, draft);
        designSection = ModernTabBar.Draw("DesignSections", DesignSections, designSection);
        ImGui.Separator();
        if (ImGui.BeginChild("DesignSection" + designSection, new(0, 0)))
        {
            if (designSection == "Details") draft.Changed |= DrawDesignDetails(draft);
            else if (designSection == "Rules") draft.Changed |= DrawDesignRules(selected, draft);
            else DrawDesignAppearance(draft);
        }
        ImGui.EndChild();
        ImGui.PopID();
    }

    private void DrawDesignActions(SavedDesign selected, DesignDraft draft)
    {
        if (ImGui.BeginPopup("DesignActions"))
        {
            if (ImGui.MenuItem("Copy from Actor editor")) { draft.State = state; draft.ApplyModel = applyModel; draft.Changed = true; }
            if (ImGui.MenuItem("Load into Actor editor")) { state = draft.State; applyModel = draft.ApplyModel; status = "Design loaded"; focusEditor = true; }
            if (ImGui.MenuItem("Merge into Actor editor"))
            {
                try
                {
                    var merged = new AppearanceReplayIntent(state, applyModel, state.Get<CustomizationBody>(ModuleId.Customization)?.Representation)
                        .Merge(draft.State, draft.ApplyModel);
                    state = merged.State; applyModel = merged.OwnModel; status = "Design merged"; focusEditor = true;
                }
                catch (Exception error) { status = error.Message; }
            }
            if (ImGui.MenuItem("Duplicate"))
            {
                var copy = selected with { Id = Guid.NewGuid(), Name = selected.Name + " copy", Quick = false };
                if (StoreDesigns(designs.Add(copy))) selectedDesign = copy.Id;
            }
            if (ImGui.MenuItem(selected.Quick ? "Clear quick design" : "Set as quick design"))
                StoreDesigns(designs.Select(design => design with { Quick = design.Id == selected.Id && !selected.Quick }).ToImmutableArray());
            if (ImGui.MenuItem("Delete...", "", false, !designLoadFailed)) RequestDesignAction(selected, rename: false);
            if (ImGui.MenuItem("Reload designs", "", false, !designDrafts.Values.Any(entry => entry.Changed))) LoadDesignLibrary();
            ImGui.EndPopup();
        }
    }

    private static bool DrawDesignDetails(DesignDraft draft)
    {
        var changed = false;
        var labelWidth = ImGui.CalcTextSize("Colour label").X + ImGui.GetStyle().ItemInnerSpacing.X;
        ImGui.SetNextItemWidth(-labelWidth); changed |= ImGui.InputText("Name", ref draft.Name, 256);
        ImGui.SetNextItemWidth(-labelWidth); changed |= ImGui.InputText("Folder", ref draft.Folder, 256);
        ImGui.SetNextItemWidth(-labelWidth); changed |= ImGui.InputText("Tags", ref draft.Tags, 1024);
        ImGui.SetNextItemWidth(-labelWidth); changed |= ImGui.InputText("Colour label", ref draft.Colour, 100);
        return changed;
    }

    private bool DrawDesignRules(SavedDesign selected, DesignDraft draft)
    {
        var changed = false;
        if (ImGui.CollapsingHeader("Linked designs")) changed |= DrawDesignLinks(selected, ref draft.Links);
        if (ImGui.CollapsingHeader("Mod settings")) changed |= DrawDesignMods(ref draft.Mods);
        if (ImGui.CollapsingHeader("Application"))
        {
            var designPolicies = draft.Policies;
            var redraw = designPolicies.ForceRedraw; var reset = designPolicies.ResetTemporarySettings;
            if (ImGui.Checkbox("Force redraw", ref redraw)) { designPolicies = designPolicies with { ForceRedraw = redraw }; changed = true; }
            if (ImGui.Checkbox("Reset temporary mod settings", ref reset)) { designPolicies = designPolicies with { ResetTemporarySettings = reset }; changed = true; }
            var resetDyes = DrawDyeSlots("Reset advanced dyes", designPolicies.ResetDyes);
            var revertDyes = DrawDyeSlots("Revert advanced dyes", designPolicies.RevertDyes);
            if (resetDyes != designPolicies.ResetDyes || revertDyes != designPolicies.RevertDyes)
            { designPolicies = designPolicies with { ResetDyes = resetDyes, RevertDyes = revertDyes }; changed = true; }
            draft.Policies = designPolicies;
        }
        return changed;
    }

    private void DrawDesignAppearance(DesignDraft draft)
    {
        var module = designSection switch
        {
            "Equipment" => ModuleId.Equipment,
            "Character" => ModuleId.Customization,
            "Visibility" => ModuleId.Visibility,
            "Colours" => ModuleId.Parameters,
            "Materials" => ModuleId.Materials,
            _ => throw new InvalidOperationException("Unknown appearance section."),
        };
        var editable = WithDesignEditorDefaults(draft.State, module);
        var before = editable;
        if (module != ModuleId.Equipment)
        {
            DrawApplySelection(ref editable, module);
            if (module == ModuleId.Customization)
            {
                ImGui.SameLine();
                if (ImGui.Checkbox("Apply model", ref draft.ApplyModel))
                {
                    if (draft.ApplyModel) draft.State = editable;
                    draft.Changed = true;
                }
            }
            ImGui.Separator();
        }
        DrawAppearanceSection(designSection, ref editable, liveTarget: null, design: true);
        if (ReferenceEquals(before, editable)) return;
        draft.State = editable;
        draft.Changed = true;
    }

    private static AppearanceState WithDesignEditorDefaults(AppearanceState editor, ModuleId module)
    {
        var fallback = DesignDefaults.Modules[module];
        if (!editor.Modules.TryGetValue(module, out var existing))
            return editor with { Modules = editor.Modules.Add(module, fallback) };
        var expanded = existing.Body switch
        {
            EquipmentBody equipment when equipment.NonhumanEquipment is null && equipment.Slots.Length < AppearanceModelEncoding.SlotCount => equipment with
            {
                Slots = equipment.Slots.Concat(((EquipmentBody)fallback.Body).Slots.Where(slot => !equipment.Slots.Any(entry => entry.Slot == slot.Slot)))
                    .OrderBy(slot => slot.Slot).ToImmutableArray(),
            },
            ParametersBody parameters when editor.Get<CustomizationBody>(ModuleId.Customization)?.Representation != 1
                && fallback.Body is ParametersBody defaults && parameters.Parameters.Length < defaults.Parameters.Length => parameters with
            {
                Parameters = parameters.Parameters.Concat(defaults.Parameters.Where(parameter => !parameters.Parameters.Any(entry => entry.Id == parameter.Id)))
                    .OrderBy(parameter => parameter.Id).ToImmutableArray(),
            },
            _ => existing.Body,
        };
        return ReferenceEquals(existing.Body, expanded) ? editor : editor with { Modules = editor.Modules.SetItem(module, existing with { Body = expanded }) };
    }

    private bool DrawDesignLinks(SavedDesign selected, ref ImmutableArray<DesignLink> designLinks)
    {
        var changed = false;
        for (var index = 0; index < designLinks.Length; index++)
        {
            var link = designLinks[index]; var linked = designs.FirstOrDefault(entry => entry.Id == link.Design || entry.SourceId == link.Design);
            ImGui.PushID(index);
            ImGui.TextUnformatted(linked?.Name ?? "Missing design");
            ImGui.SameLine();
            var after = link.After;
            if (ImGui.Checkbox("After", ref after)) { link = link with { After = after }; changed = true; }
            var jobs = items.JobChoices();
            var groupJobs = link.SourceJobGroup is { } group ? jobs.Where(choice => choice.Id != 0 && items.JobGroupMatches(group, (uint)choice.Id)).Select(choice => choice.Name).ToArray() : [];
            var jobName = link.SourceJobGroup is { } category ? groupJobs.Length == 0 ? $"Unknown job group ({category})" : $"Job group ({groupJobs.Length} jobs)" : jobs.FirstOrDefault(choice => choice.Id == link.Job)?.Name ?? $"Unknown job ({link.Job})";
            var jobComboOpen = ImGui.BeginCombo("Job", jobName);
            if (groupJobs.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join(", ", groupJobs));
            if (jobComboOpen)
            {
                foreach (var choice in jobs)
                {
                    ImGui.PushID(choice.Id.ToString());
                    if (ImGui.Selectable(choice.Name, link.SourceJobGroup is null && choice.Id == link.Job))
                    { link = link with { Job = (uint)choice.Id, SourceJobGroup = null }; changed = true; }
                    ImGui.PopID();
                }
                ImGui.EndCombo();
            }
            var gearset = link.Gearset is { } gear ? gear + 1 : 0;
            if (ImGui.InputInt("Gearset (0 = any)", ref gearset, 0) && gearset is >= 0 and <= 100)
            { link = link with { Gearset = gearset == 0 ? null : gearset - 1 }; changed = true; }
            foreach (var (field, label) in new[] { (DesignFields.Armor, "Armor"), (DesignFields.Character, "Character"), (DesignFields.Weapons, "Weapons"),
                         (DesignFields.Dyes, "Dyes"), (DesignFields.Accessories, "Accessories") })
            {
                var included = link.Fields.HasFlag(field);
                if (!ImGui.Checkbox(label, ref included)) continue;
                link = link with { Fields = included ? link.Fields | field : link.Fields & ~field }; changed = true;
            }
            designLinks = designLinks.SetItem(index, link);
            ImGui.BeginDisabled(index == 0);
            if (ImGui.SmallButton("Up")) { designLinks = designLinks.RemoveAt(index).Insert(index - 1, link); changed = true; }
            ImGui.EndDisabled(); ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) { designLinks = designLinks.Remove(link); changed = true; ImGui.PopID(); break; }
            ImGui.PopID();
        }
        if (ImGui.BeginCombo("Add link", "Select design"))
        {
            foreach (var candidate in designs)
            {
                if (candidate.Id == selected.Id || designLinks.Any(link => link.Design == candidate.Id || link.Design == candidate.SourceId)) continue;
                ImGui.PushID(candidate.Id.ToString());
                if (ImGui.Selectable(candidate.Name)) { designLinks = designLinks.Add(new(candidate.Id, true)); changed = true; }
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }
        return changed;
    }

    private static ulong DrawDyeSlots(string label, ulong mask)
    {
        if (!ImGui.BeginCombo(label, mask == 0 ? "None" : mask == DesignPolicies.MaterialSlots ? "All slots" : "Selected slots")) return mask;
        var all = mask == DesignPolicies.MaterialSlots;
        if (ImGui.Checkbox("All slots", ref all)) mask = all ? DesignPolicies.MaterialSlots : 0;
        for (var index = 0; index < MaterialSlots.Length + 2; index++)
        {
            var bit = 1UL << (index < MaterialSlots.Length ? index : index == MaterialSlots.Length ? 32 : 40);
            var selected = (mask & bit) != 0;
            var name = index < MaterialSlots.Length ? MaterialSlots[index] : SlotNames[index - MaterialSlots.Length];
            if (ImGui.Checkbox(name, ref selected)) mask = selected ? mask | bit : mask & ~bit;
        }
        ImGui.EndCombo(); return mask;
    }

    private bool DrawDesignMods(ref ImmutableArray<DesignModSettings> designMods)
    {
        var changed = false;
        for (var index = 0; index < designMods.Length; index++)
        {
            var mod = designMods[index];
            ImGui.PushID(index);
            ImGui.TextUnformatted(mod.Name.Length == 0 ? mod.Directory : mod.Name);
            ImGui.SameLine();
            if (ImGui.SmallButton("Remove")) { designMods = designMods.RemoveAt(index); changed = true; ImGui.PopID(); break; }
            var state = (int)mod.State;
            if (ImGui.Combo("State", ref state, ["Keep", "Inherit", "Disable", "Enable", "Toggle", "Reset temporary"], 6))
            { designMods = designMods.SetItem(index, mod with { State = (DesignModState)state }); changed = true; }
            ImGui.PopID();
        }
        if (!ImGui.BeginCombo("Copy mod settings", "Editing collection")) return changed;
        foreach (var choice in DesignModChoices?.Invoke() ?? [])
        {
            ImGui.PushID(choice.Id.ToString());
            if (ImGui.Selectable(choice.Name))
            {
                designMods = designMods.RemoveAll(mod => mod.Id == choice.Id || mod.Directory.Equals(choice.Directory, StringComparison.OrdinalIgnoreCase)).Add(choice);
                changed = true;
            }
            ImGui.PopID();
        }
        ImGui.EndCombo();
        return changed;
    }

    private void DrawDesignFooter(Func<NativeActor?> drawTargetPicker)
    {
        var selected = designs.FirstOrDefault(design => design.Id == selectedDesign);
        if (selected is null || !designDrafts.TryGetValue(selected.Id, out var draft)) return;

        ImGui.BeginDisabled(!draft.Changed || designLoadFailed || string.IsNullOrWhiteSpace(draft.Name));
        if (ImGui.Button("Save design")) selected = SaveDesign(selected, draft);
        ImGui.EndDisabled();
        ImGui.SameLine(); ImGui.BeginDisabled(!draft.Changed);
        if (ImGui.Button("Discard changes"))
        {
            designDrafts.Remove(selected.Id);
            draft.Changed = false;
            status = string.Empty;
        }
        ImGui.EndDisabled();
        if (draft.Changed) { ImGui.SameLine(); ImGui.TextUnformatted("Unsaved changes"); }

        var target = drawTargetPicker();
        ImGui.SameLine(); ImGui.BeginDisabled(target is null);
        if (ImGui.Button("Apply saved design")) operation = ApplySavedDesign(target!, selected, cancellation.Token);
        ImGui.EndDisabled();
    }
}
