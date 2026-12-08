using System.Collections.Immutable;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private sealed record ConflictEntry(byte Type, string Target, Guid Winner, Guid Loser, bool EqualPriority);
    private EffectiveCollection? conflictSnapshot;
    private ImmutableArray<ConflictEntry> conflictEntries = [];
    private ImmutableHashSet<Guid> overlappingMods = [];
    private ImmutableDictionary<Guid, int> unresolvedConflictCounts = ImmutableDictionary<Guid, int>.Empty;
    private string conflictSearch = string.Empty;
    private bool equalConflictsOnly;
    private bool focusModLibrary;
    private LibraryState? conflictPreviewState;
    private EffectiveCollection? conflictPreview;

    private EffectiveCollection? ResolveConflicts(ModCollection collection)
    {
        if (loadErrors.Count == 0) return Resolve(collection);
        if (ReferenceEquals(conflictPreviewState, library)) return conflictPreview;
        conflictPreviewState = library;
        try { return conflictPreview = library.Resolve(collection, loaded, defaults, ignoreUnavailable: true); }
        catch (Exception e) { status = e.Message; return conflictPreview = null; }
    }

    private ImmutableArray<ConflictEntry> ConflictEntries(EffectiveCollection snapshot)
    {
        if (ReferenceEquals(snapshot, conflictSnapshot)) return conflictEntries;
        conflictSnapshot = snapshot;
        conflictEntries = snapshot.Conflicts.Select(c => new ConflictEntry(0, c.GamePath, c.Winner, c.Loser, c.EqualPriority))
            .Concat(snapshot.MetadataConflicts.Select(c => new ConflictEntry(c.Edit.Type, MetadataTarget(c.Edit), c.Winner, c.Loser, c.EqualPriority)))
            .ToImmutableArray();
        overlappingMods = conflictEntries.SelectMany(c => new[] { c.Winner, c.Loser }).ToImmutableHashSet();
        unresolvedConflictCounts = conflictEntries.Where(c => c.EqualPriority).SelectMany(c => new[] { c.Winner, c.Loser })
            .GroupBy(id => id).ToImmutableDictionary(g => g.Key, g => g.Count());
        return conflictEntries;
    }

    private void DrawCollectionConflicts(ModCollection collection, Guid? mod = null)
    {
        var snapshot = ResolveConflicts(collection); if (snapshot is null) return;
        var entries = ConflictEntries(snapshot).Where(c => mod is null || c.Winner == mod || c.Loser == mod).ToArray();
        var total = entries.Length;
        if (mod is null)
        {
            ImGui.SetNextItemWidth(-1); ImGui.InputTextWithHint("##ConflictSearch", "Search conflicts", ref conflictSearch, 256);
            ImGui.Checkbox("Equal priority only", ref equalConflictsOnly);
            entries = entries.Where(c => (!equalConflictsOnly || c.EqualPriority) && (conflictSearch.Length == 0
                || c.Target.Contains(conflictSearch, StringComparison.OrdinalIgnoreCase)
                || ConflictName(c.Winner).Contains(conflictSearch, StringComparison.OrdinalIgnoreCase)
                || ConflictName(c.Loser).Contains(conflictSearch, StringComparison.OrdinalIgnoreCase)
                || ConflictType(c.Type).Contains(conflictSearch, StringComparison.OrdinalIgnoreCase))).ToArray();
        }
        ImGui.TextUnformatted($"Files: {entries.Count(c => c.Type == 0)}    Metadata: {entries.Count(c => c.Type != 0)}    Equal priority: {entries.Count(c => c.EqualPriority)}");
        if (entries.Length == 0) { ImGui.TextDisabled(total == 0 ? "No conflicts" : "No matches"); return; }
        foreach (var group in entries.GroupBy(c => (c.Winner, c.Loser, c.EqualPriority)).OrderByDescending(g => g.Key.EqualPriority)
                     .ThenBy(g => ConflictName(g.Key.Winner), StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(g => ConflictName(g.Key.Loser), StringComparer.CurrentCultureIgnoreCase))
        {
            ImGui.PushID(group.Key.Winner + "/" + group.Key.Loser);
            var label = $"{ConflictName(group.Key.Winner)} > {ConflictName(group.Key.Loser)} ({group.Count()})";
            if (group.Key.EqualPriority) label += " — Equal priority";
            if (ImGui.CollapsingHeader(label + "###ConflictPair", mod.HasValue ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
            {
                DrawConflictSource(ref collection, group.Key.Winner);
                DrawConflictSource(ref collection, group.Key.Loser);
                if (ImGui.BeginTable("ConflictResources", 2, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
                {
                    ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 90);
                    ImGui.TableSetupColumn("Resource", ImGuiTableColumnFlags.WidthStretch); ImGui.TableHeadersRow();
                    var index = 0;
                    foreach (var entry in group.OrderBy(c => c.Type).ThenBy(c => c.Target, StringComparer.Ordinal))
                    {
                        ImGui.PushID(index++); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(ConflictType(entry.Type));
                        ImGui.TableNextColumn(); ImGui.TextUnformatted(entry.Target); CopyResourceMenu(entry.Target); ImGui.PopID();
                    }
                    ImGui.EndTable();
                }
            }
            ImGui.PopID();
        }
    }

    private void DrawConflictSource(ref ModCollection collection, Guid id)
    {
        ImGui.PushID(id.ToString());
        if (id == Guid.Empty) ImGui.TextUnformatted("Overrides");
        else
        {
            if (ImGui.SmallButton(ConflictName(id))) SelectConflictMod(id);
            ImGui.SameLine();
            var inherited = library.GetModSettings(collection).GetValueOrDefault(id);
            var settings = inherited?.Settings ?? ModSettings.Disabled; var priority = settings.Priority;
            ImGui.SetNextItemWidth(120);
            if (ImGui.InputInt("Priority", ref priority))
            {
                collection = collection with { Mods = collection.Mods.SetItem(id, settings with { Priority = priority }) };
                SetCollection(collection);
            }
            ImGui.SameLine();
            ImGui.TextDisabled("Source: " + (inherited is null ? "Default" : library.Collections.Single(c => c.Id == inherited.Collection).Name));
        }
        ImGui.PopID();
    }

    private void SelectConflictMod(Guid id)
    {
        SelectMod(id);
        modSearch = string.Empty; modFilter = 0; modFolderTab = null; favouriteMods = false;
        selectAllModsTab = true; revealSelectedMod = true; focusModLibrary = true;
    }

    private string ConflictName(Guid id) => id == Guid.Empty ? "Overrides" : loaded.GetValueOrDefault(id)?.Definition.Name
        ?? (library.Mods.FirstOrDefault(m => m.Id == id) is { } reference ? ModName(reference) : id.ToString());

    private static string ConflictType(byte type) => type == 0 ? "File" : MetadataNames[type - 1];

    private static string MetadataTarget(MetadataEdit edit) => edit switch
    {
        ImcEdit e => $"Object {e.Key.ObjectType}, set {e.Key.PrimaryId}, secondary {e.Key.SecondaryId}, variant {e.Key.Variant}, slot {e.Key.EquipSlot}/{e.Key.BodySlot}",
        EqdpEdit e => $"Set {e.SetId}, slot {e.EquipSlot}, c{e.GenderRace:D4}",
        EqpEdit e => $"Set {e.SetId}, slot {e.EquipSlot}",
        EstEdit e => $"Set {e.SetId}, type {e.EstType}, c{e.GenderRace:D4}",
        GmpEdit e => $"Set {e.SetId}",
        RspEdit e => $"Clan {e.SubRace}, attribute {e.Attribute}",
        GlobalEqpEdit e => $"Operation {e.Operation}, set {e.ConditionSetId}",
        AtchEdit e => $"Attach {e.AttachType}, c{e.GenderRace:D4}, entry {e.EntryIndex}",
        ShpEdit e => $"Slot {e.HumanSlot}, model {e.ModelId?.ToString() ?? "Any"}, {e.Shape}, connector {e.ConnectorCondition}, c{e.GenderRaceCondition:D4}",
        AtrEdit e => $"Slot {e.HumanSlot}, model {e.ModelId?.ToString() ?? "Any"}, {e.Attribute}, c{e.GenderRaceCondition:D4}",
        _ => CanonicalCodec.MetadataKey(edit),
    };

    private static void CopyResourceMenu(string value)
    {
        ImGui.PushID(value);
        if (ImGui.BeginPopupContextItem("ResourceMenu"))
        {
            if (ImGui.MenuItem("Copy")) ImGui.SetClipboardText(value);
            ImGui.EndPopup();
        }
        ImGui.PopID();
    }
}
