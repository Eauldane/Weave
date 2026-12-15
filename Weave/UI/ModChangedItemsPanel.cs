using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using Weave.Core;

namespace Weave;

public sealed partial class ModsPanel
{
    private ModDefinition? changedItemsMod;
    private ChangedItem[] modChangedItems = [];
    private bool modAnimationNamesReady;
    private ChangedObject[]? filteredModChangedItems;
    private string modChangedItemSearch = string.Empty;

    private void DrawModChangedItems(ModDefinition mod, Func<ChangedObject, CancellationToken, Task>? applyItem)
    {
        var animationReady = items.AnimationNamesReady;
        if (!ReferenceEquals(changedItemsMod, mod) || animationReady != modAnimationNamesReady)
        {
            modAnimationNamesReady = animationReady;
            var data = mod.ResourceData().SelectMany(data => data.Files.Select(file => DescribeFile(file, mod.Id))
                .Concat(data.Metadata.Select(edit => DescribeMetadata(edit, mod.Id))));
            var imc = mod.Groups.Where(group => group.Type == GroupType.Imc && group.ImcIdentifier.HasValue).Select(group =>
            {
                var edit = new ImcEdit(group.ImcIdentifier!.Value, group.ImcDefault);
                return DescribeMetadata(edit, mod.Id) with
                {
                    Resource = $"IMC group · {group.Name} · {MetadataTarget(edit)}"
                        + (group.AllVariants ? " · All variants" : string.Empty),
                    Equipment = ChangedEquipment.Identify(group),
                };
            });
            modChangedItems = BuildChangedItems(data.Concat(imc));
            changedItemsMod = mod;
            filteredModChangedItems = null;
        }

        if (modChangedItems.Length == 0)
        {
            ImGui.TextDisabled("No changes");
            return;
        }

        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##ModChangedItemSearch", "Filter item", ref modChangedItemSearch, 256))
            filteredModChangedItems = null;
        filteredModChangedItems ??= FilterChangedItems(modChangedItems, modChangedItemSearch);
        if (filteredModChangedItems.Length == 0)
        {
            ImGui.TextDisabled("No matching changes");
            return;
        }

        DrawChangedItemTable(filteredModChangedItems, applyItem);
    }

    private void DrawChangedItemTable(ChangedObject[] rows, Func<ChangedObject, CancellationToken, Task>? applyItem)
    {
        var size = ImGui.GetFrameHeight();
        if (!ImGui.BeginTable("ChangedItemList", 4, ChangeTableFlags, new(0, 0))) return;
        ImGui.TableSetupColumn("##ItemIcon", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, size);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Main hand").X);
        ImGui.TableSetupColumn("##Apply", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, size);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();
        DrawVisibleChanges(rows.Length, index =>
        {
            var item = rows[index];
            var canApply = item.CanApply;
            var disabled = applyItem is null || Busy;
            const string applyTooltip = "Apply to my character";
            ImGui.PushID(index);
            ImGui.TableNextRow(ImGuiTableRowFlags.None, size + ImGui.GetStyle().CellPadding.Y * 2);
            ImGui.TableNextColumn();
            var clicked = DrawChangedItemIcon(item, size, canApply && !disabled);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (canApply)
            {
                ImGui.BeginDisabled(disabled);
                clicked |= ImGui.Selectable(item.Name);
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(applyItem is null ? "Local character unavailable" : applyTooltip);
            }
            else
            {
                ImGui.TextUnformatted(item.Name);
                if (item.Details is { } details && ImGui.IsItemHovered()) ImGui.SetTooltip(details);
            }
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(item.Equipment is { } equipment ? ItemSlots[equipment.Slot] : item.Customization?.Part ?? string.Empty);
            ImGui.TableNextColumn();
            if (canApply)
            {
                ImGui.BeginDisabled(disabled);
                using (ImRaii.PushFont(UiBuilder.IconFont))
                    clicked |= ImGui.Button($"{FontAwesomeIcon.Check.ToIconString()}##Apply", new(size));
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(applyItem is null ? "Local character unavailable" : applyTooltip);
            }
            if (clicked && applyItem is not null)
                operation = ApplyChangedItem(applyItem, item, cancellation.Token);
            ImGui.PopID();
        });
        ImGui.EndTable();
    }

    private bool DrawChangedItemIcon(ChangedObject item, float size, bool canApply)
    {
        if (item.Icon != 0 && textures.GetFromGameIcon(new GameIconLookup(item.Icon)).TryGetWrap(out var icon, out _) && icon is not null)
        {
            ImGui.Image(icon.Handle, new(size));
            return canApply && ImGui.IsItemClicked(ImGuiMouseButton.Left);
        }

        var fallback = item.Equipment.HasValue ? FontAwesomeIcon.Tshirt : item.Kind switch
        {
            "Customization" => item.Customization?.Part == "Hair" ? FontAwesomeIcon.Cut : FontAwesomeIcon.User,
            "Emote" or "Animation" => FontAwesomeIcon.Running,
            "Action" => FontAwesomeIcon.Bolt,
            "Sound" => FontAwesomeIcon.Music,
            "VFX" or "Shader" => FontAwesomeIcon.Magic,
            "Texture" => FontAwesomeIcon.Image,
            _ when MetadataNames.Contains(item.Kind) => FontAwesomeIcon.Cogs,
            _ => FontAwesomeIcon.File,
        };
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        var glyph = fallback.ToIconString();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (size - ImGui.CalcTextSize(glyph).X) / 2);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(glyph);
        return canApply && ImGui.IsItemClicked(ImGuiMouseButton.Left);
    }

    private async Task<Action> ApplyChangedItem(Func<ChangedObject, CancellationToken, Task> applyItem,
        ChangedObject item, CancellationToken token)
    {
        status = "Applying appearance";
        await applyItem(item, token);
        return () => status = dirty ? "Modified" : "Loaded";
    }
}
