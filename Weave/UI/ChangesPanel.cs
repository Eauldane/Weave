using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using ElezenTools.UI;
using Weave.Appearance;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private sealed record ResolvedChange(string Resource, string Target, Guid Source, string Mod,
        ChangedEquipment? Equipment, ChangedCustomization? Customization = null, string? GamePath = null, byte MetadataType = 0);
    internal sealed record ChangedObject(string Name, string Kind, GameItemModels.EquipmentMatch? Equipment = null,
        ChangedCustomization? Customization = null, uint Icon = 0, string? Details = null)
    {
        public bool CanApply => Equipment.HasValue || Customization is { Part: "Hair", RaceCode: > 0, Model: <= byte.MaxValue };
        public string TypeName => Customization?.Part ?? Kind;
    }
    private sealed record ChangedItem(ChangedObject Item, string Mods);

    private static readonly string[] ChangeViews = ["Effective Changes", "Changed Items"];
    private static readonly string[] ItemCategories = ["All types", "Weapons", "Armour", "Accessories", "Customization", "Emote", "Action", "Other"];
    private static readonly string[] ItemSlots = ["Main hand", "Off hand", "Head", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "Right ring", "Left ring"];
    private const ImGuiTableFlags ChangeTableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;

    private string changesView = ChangeViews[0];
    private string resourceSearch = string.Empty;
    private string targetSearch = string.Empty;
    private string itemSearch = string.Empty;
    private string itemModSearch = string.Empty;
    private int itemCategory;
    private EffectiveCollection? changesSnapshot;
    private ResolvedChange[] resolvedChanges = [];
    private ResolvedChange[]? filteredChanges;
    private ChangedItem[]? changedItems;
    private bool changesAnimationNamesReady;
    private ChangedObject[]? filteredItems;

    private void DrawChanges(ModCollection collection, Func<ChangedObject, CancellationToken, Task>? applyItem)
    {
        changesView = ModernTabBar.Draw("ChangesViews", ChangeViews, changesView);
        if (Resolve(collection) is not { } snapshot) return;
        if (!ReferenceEquals(snapshot, changesSnapshot))
        {
            resolvedChanges = BuildResolvedChanges(snapshot);
            changesSnapshot = snapshot;
            filteredChanges = null;
            changedItems = null;
            filteredItems = null;
        }

        if (changesView == ChangeViews[0]) DrawEffectiveChanges();
        else DrawChangedItems(applyItem);
    }

    private ResolvedChange[] BuildResolvedChanges(EffectiveCollection snapshot)
        => snapshot.Files.Select(file => DescribeFile(file, snapshot.FileSources[file.GamePath]))
            .Concat(snapshot.Metadata.Edits.Select(edit => DescribeMetadata(edit, snapshot.MetadataSources[CanonicalCodec.MetadataKey(edit)]))
                .OrderBy(row => row.Resource, StringComparer.Ordinal))
            .ToArray();

    private ResolvedChange DescribeFile(LocalRedirect file, Guid source) => new(file.GamePath, file.Target, source,
        ConflictName(source), ChangedEquipment.Identify(file.GamePath), ChangedCustomization.Identify(file.GamePath), file.GamePath);

    private ResolvedChange DescribeMetadata(MetadataEdit edit, Guid source) => new($"{ConflictType(edit.Type)} · {MetadataTarget(edit)}",
        edit is ImcEdit imc ? imc.Value.ToString() : edit.ToString()!, source, ConflictName(source),
        ChangedEquipment.Identify(edit), ChangedCustomization.Identify(edit), MetadataType: edit.Type);

    private ChangedItem[] BuildChangedItems(IEnumerable<ResolvedChange> changes)
        => changes.Distinct().SelectMany(change => IdentifyObjects(change).Select(item => (Item: item, change.Mod)))
            .GroupBy(entry => entry.Item)
            .Select(group => new ChangedItem(group.Key, string.Join(", ", group.Select(entry => entry.Mod).Distinct(StringComparer.Ordinal))))
            .OrderBy(row => row.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Item.Equipment?.Id).ThenBy(row => row.Item.Equipment?.Slot)
            .ThenBy(row => row.Item.Equipment?.Variant).ThenBy(row => row.Item.Kind, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

    private IEnumerable<ChangedObject> IdentifyObjects(ResolvedChange change)
    {
        var found = false;
        if (change.Equipment is { } equipment)
            foreach (var item in items.FindEquipment(equipment))
            {
                found = true;
                yield return new(item.Name, ItemSlots[item.Slot], item, Icon: item.Icon);
            }
        if (change.Customization is { } part)
        {
            found = true;
            yield return new($"{part.Part} {part.Model} · {part.RaceName}", "Customization", Customization: part, Icon: customization.HairIcon(part));
        }
        if (change.GamePath is { } path)
            foreach (var (name, kind, icon) in items.FindAnimations(path))
            {
                found = true;
                yield return new(name, kind, Icon: icon);
            }

        if (!found) yield return new(change.Resource, change.GamePath is null ? ConflictType(change.MetadataType) : Path.GetExtension(change.GamePath) switch
        {
            ".pap" or ".tmb" or ".skp" => "Animation",
            ".avfx" => "VFX", ".scd" => "Sound", ".mdl" => "Model", ".mtrl" => "Material", ".tex" => "Texture",
            ".sklb" or ".eid" => "Skeleton", ".phyb" => "Physics", ".shpk" => "Shader", _ => "File",
        });
    }

    private void DrawEffectiveChanges()
    {
        var width = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2;
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputTextWithHint("##GamePath", "Filter game path or metadata", ref resourceSearch, 256)) filteredChanges = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##ChangeTarget", "Filter target or mod", ref targetSearch, 256)) filteredChanges = null;

        filteredChanges ??= resolvedChanges.Where(row => Matches(row.Resource, resourceSearch)
            && (Matches(row.Target, targetSearch) || Matches(row.Mod, targetSearch))).ToArray();
        if (filteredChanges.Length == 0)
        {
            ImGui.TextDisabled(resolvedChanges.Length == 0 ? "No effective changes" : "No matching changes");
            return;
        }

        if (!ImGui.BeginTable("EffectiveChanges", 3, ChangeTableFlags, new(0, 0))) return;
        ImGui.TableSetupColumn("Game path or metadata", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableSetupColumn("Target", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();
        DrawVisibleChanges(filteredChanges.Length, index =>
        {
            var row = filteredChanges[index];
            ImGui.PushID(index);
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); DrawChangeValue(row.Resource, copy: true);
            ImGui.TableNextColumn(); DrawChangeValue(row.Target, copy: true);
            ImGui.TableNextColumn();
            if (row.Source == Guid.Empty) ImGui.TextUnformatted(row.Mod);
            else if (ImGui.Selectable(row.Mod)) SelectConflictMod(row.Source);
            ImGui.PopID();
        });
        ImGui.EndTable();
    }

    private void DrawChangedItems(Func<ChangedObject, CancellationToken, Task>? applyItem)
    {
        var animationReady = items.AnimationNamesReady;
        if (changedItems is null || animationReady != changesAnimationNamesReady)
        {
            changesAnimationNamesReady = animationReady;
            changedItems = BuildChangedItems(resolvedChanges);
            filteredItems = null;
        }
        var width = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3;
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputTextWithHint("##ChangedItem", "Filter item", ref itemSearch, 256)) filteredItems = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputTextWithHint("##ChangedItemMod", "Filter mod", ref itemModSearch, 256)) filteredItems = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##ItemCategory", ref itemCategory, ItemCategories, ItemCategories.Length)) filteredItems = null;

        filteredItems ??= FilterChangedItems(changedItems, itemSearch, itemModSearch, itemCategory);
        if (filteredItems.Length == 0)
        {
            ImGui.TextDisabled(changedItems.Length == 0 ? "No changes" : "No matching changes");
            return;
        }
        DrawChangedItemTable(filteredItems, applyItem);
    }

    private static ChangedObject[] FilterChangedItems(ChangedItem[] rows, string search, string mod = "", int category = 0)
    {
        var matches = rows.Where(row => (category == 0 || ItemCategory(row.Item) == category) && Matches(row.Mods, mod))
            .Select(row => row.Item)
            .Where(item => Matches(item.Name, search) || Matches(item.Kind, search)
                || (!item.CanApply && Matches(PluralName(item.TypeName), search))
                || (Matches("Metadata", search) && MetadataNames.Contains(item.Kind)))
            .ToLookup(item => item.CanApply);
        var summaries = matches[false].GroupBy(item => (item.Kind, item.TypeName))
            .OrderBy(group => group.Key.TypeName, StringComparer.CurrentCultureIgnoreCase)
            .Select(group =>
            {
                const int previewLimit = 10;
                var count = group.Count();
                var label = count == 1 ? group.Key.TypeName : PluralName(group.Key.TypeName);
                var details = string.Join("\n", group.Take(previewLimit).Select(item => item.Name));
                if (count > previewLimit) details += $"\n... and {count - previewLimit} more";
                return new ChangedObject($"[{count}] {label}", group.Key.Kind, Details: details);
            });
        return matches[true].Concat(summaries).ToArray();
    }

    private static string PluralName(string type) => type switch
    {
        "Body" => "Bodies",
        "Hair" => "Hairstyles",
        "Face" => "Faces", "Tail" => "Tails", "Action" => "Actions", "Emote" => "Emotes",
        "Animation" => "Animations", "Sound" => "Sounds", "Model" => "Models", "Material" => "Materials",
        "Texture" => "Textures", "Skeleton" => "Skeletons", "Shader" => "Shaders", "File" => "Files",
        _ => type,
    };

    private static int ItemCategory(ChangedObject item) => item.Equipment?.Slot switch
    {
        < 2 => 1, < 7 => 2, not null => 3,
        _ => item.Kind switch { "Customization" => 4, "Emote" => 5, "Action" => 6, _ => 7 },
    };

    private static bool Matches(string value, string filter) => value.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static void DrawChangeValue(string value, bool copy = false)
    {
        ImGui.TextUnformatted(value);
        if (ImGui.IsItemHovered() && ImGui.GetItemRectSize().X > ImGui.GetContentRegionAvail().X)
            ImGui.SetTooltip(value);
        if (copy) CopyResourceMenu(value);
    }

    private static void DrawVisibleChanges(int count, Action<int> draw)
    {
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(count);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++) draw(index);
        }
        finally { clipper.Destroy(); }
    }
}
