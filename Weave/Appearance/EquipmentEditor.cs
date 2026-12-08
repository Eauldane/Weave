using System.Collections.Immutable;
using System.Globalization;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private ulong bulkDye1, bulkDye2;
    private EquipmentBody? liveEquipment;
    private long? equipmentTarget;
    private long nextEquipmentRead;

    private void LoadEquipmentForTarget()
    {
        if (actor is not { } target || liveEquipment is null ||
            !ReferenceEquals(liveEquipment, state.Get<EquipmentBody>(ModuleId.Equipment))) return;
        var sameTarget = equipmentTarget == target.Generation;
        var now = Environment.TickCount64;
        if (sameTarget && now < nextEquipmentRead) return;
        nextEquipmentRead = now + 500;
        try
        {
            if (appearance.ReadEquipment(target) is not { } equipment) return;
            if (sameTarget)
            {
                equipment = equipment with
                {
                    Slots = equipment.Slots.Select(slot => slot with
                    {
                        Flags = (byte)(slot.Flags | (liveEquipment.Slots[slot.Slot].Flags & 11)),
                    }).ToImmutableArray(),
                    Bonus = equipment.Bonus.Select(bonus => bonus with
                    {
                        Apply = liveEquipment.Bonus.Any(previous => previous.Slot == bonus.Slot && previous.Apply),
                    }).ToImmutableArray(),
                };
                if (equipment.Slots.SequenceEqual(liveEquipment.Slots) && equipment.Bonus.SequenceEqual(liveEquipment.Bonus)) return;
            }
            state = state.With(equipment);
            liveEquipment = equipment;
            equipmentTarget = target.Generation;
        }
        catch (InvalidDataException error) { status = error.Message; }
    }

    private void DrawEquipment(ref AppearanceState editor, NativeActor? liveTarget, bool design)
    {
        if (editor.Get<EquipmentBody>(ModuleId.Equipment) is not { } equipment) return;
        var editingLiveEquipment = !design && ReferenceEquals(liveEquipment, equipment);
        var slots = equipment.Slots.ToArray();
        var edited = new byte[AppearanceModelEncoding.SlotCount];
        var editedBonus = new HashSet<byte>();
        var changed = DrawEquipmentRows(slots, edited, false, liveTarget);
        ImGui.Spacing(); ImGui.TextUnformatted("Dye all slots"); ImGui.SameLine();
        ImGui.SetNextItemWidth(150 * EditorScale);
        if (DrawChoice("##Bulk1", "Dye 1...", items.StainChoices, ref bulkDye1)) { DyeAll(slots, edited, 0, (byte)bulkDye1); changed = true; }
        ImGui.SameLine(); ImGui.SetNextItemWidth(150 * EditorScale);
        if (DrawChoice("##Bulk2", "Dye 2...", items.StainChoices, ref bulkDye2)) { DyeAll(slots, edited, 1, (byte)bulkDye2); changed = true; }
        ImGui.Spacing();
        var bonuses = equipment.Bonus.ToList();
        if (ImGui.CollapsingHeader("Weapons, accessories & facewear"))
        {
            changed |= DrawEquipmentRows(slots, edited, true, liveTarget);
            if (bonuses.All(b => b.Slot != 0) && ImGui.Button("Add facewear")) { bonuses.Add(new(0, ItemIdentity.BonusItem(0), design)); changed = true; }
            for (var i = 0; i < bonuses.Count; i++)
            {
                var bonus = bonuses[i]; if (bonus.Slot != 0) continue;
                ImGui.PushID(200 + bonus.Slot); var selected = bonus.ItemId;
                ImGui.TextUnformatted("Facewear");
                ImGui.SetNextItemWidth(Math.Max(180, ImGui.GetContentRegionAvail().X - 100));
                if (DrawChoice("Facewear", items.GlassesName(selected), items.GlassesChoices, ref selected)) { bonus = bonus with { ItemId = selected, Apply = true }; editedBonus.Add(bonus.Slot); changed = true; }

                bonuses[i] = bonus; ImGui.PopID();
            }
        }
        if (ImGui.CollapsingHeader("Crests"))
            for (var i = 0; i < slots.Length; i++)
            {
                var slot = slots[i]; if (slot.Slot is < 1 or > 6) continue;
                ImGui.PushID(400 + slot.Slot); var crest = slot.Crest;
                if (ImGui.Checkbox(SlotNames[slot.Slot], ref crest)) { slot = slot with { Flags = (byte)((crest ? slot.Flags | 4 : slot.Flags & ~4) | 8) }; edited[slot.Slot] |= 8; changed = true; }
                if (design)
                {
                    ImGui.SameLine();
                    changed |= DrawEquipmentInclusion(ref slot, 8, "Include crest");
                }

                slots[i] = slot; ImGui.PopID();
            }
        if (ImGui.CollapsingHeader("Advanced equipment"))
        {
            ImGui.Checkbox("Numeric IDs", ref rawIds);
            if (rawIds)
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    var slot = slots[i]; var text = slot.ItemId.ToString(CultureInfo.InvariantCulture);
                    if (ImGui.InputText(SlotNames[slot.Slot], ref text, 24, ImGuiInputTextFlags.EnterReturnsTrue) && ulong.TryParse(text, out var item))
                    { slots[i] = slot with { ItemId = item, Flags = (byte)(slot.Flags | 1) }; edited[slot.Slot] |= 1; changed = true; }
                }
                if (bonuses.All(b => b.Slot != 1) && ImGui.Button("Add bonus slot 2")) { bonuses.Add(new(1, ItemIdentity.CustomBonus(0, 0, 2), design)); changed = true; }
                for (var i = 0; i < bonuses.Count; i++)
                {
                    var bonus = bonuses[i]; ImGui.PushID(600 + bonus.Slot);
                    var text = bonus.ItemId.ToString(CultureInfo.InvariantCulture);
                    if (ImGui.InputText("Bonus ID", ref text, 24, ImGuiInputTextFlags.EnterReturnsTrue) && ulong.TryParse(text, out var id))
                    { bonus = bonus with { ItemId = id <= ushort.MaxValue ? ItemIdentity.BonusItem((ushort)id) : id, Apply = true }; editedBonus.Add(bonus.Slot); changed = true; }

                    bonuses[i] = bonus; ImGui.PopID();
                }
            }
            if (equipment.NonhumanEquipment is { } raw)
            {
                var text = Convert.ToHexString(raw.AsSpan());
                if (ImGui.InputText("Nonhuman equipment", ref text, 1024, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    try { equipment = equipment with { NonhumanEquipment = Convert.FromHexString(text).ToImmutableArray() }; changed = true; }
                    catch (Exception error) { status = error.Message; }
                }
            }
        }
        if (changed)
        {
            try
            {
                var updated = editor.With(equipment with
                {
                    Slots = design ? slots.Select(slot => (edited[slot.Slot] & 3) != 0 ? slot with { Flags = (byte)(slot.Flags | 3) } : slot).ToImmutableArray()
                        : slots.ToImmutableArray(),
                    Bonus = bonuses.ToImmutableArray(),
                });
                if (liveTarget is { } target && (edited.Any(flags => flags != 0) || editedBonus.Count > 0))
                {
                    var patch = AppearanceReplayIntent.Empty.State.With(new EquipmentBody(
                        slots.Where(slot => edited[slot.Slot] != 0)
                            .Select(slot => slot with { Flags = (byte)(edited[slot.Slot] | (slot.Flags & 4)) }).ToImmutableArray(),
                        bonuses.Where(bonus => editedBonus.Contains(bonus.Slot)).Select(bonus => bonus with { Apply = true }).ToImmutableArray(), null));
                    operation = ApplyGearEdit(target, patch, cancellation.Token);
                    nextEquipmentRead = Environment.TickCount64 + 500;
                }
                editor = updated;
                if (editingLiveEquipment) liveEquipment = editor.Get<EquipmentBody>(ModuleId.Equipment);
            }
            catch (InvalidDataException error) { status = error.Message; }
        }
    }

    private bool DrawEquipmentRows(EquipmentSlot[] slots, byte[] edited, bool accessories, NativeActor? liveTarget)
    {
        var changed = false;
        if (!ImGui.BeginTable(accessories ? "OtherEquipment" : "Clothing", 4, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp)) return false;
        ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, (accessories ? 82 : 48) * EditorScale);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.4f);
        ImGui.TableSetupColumn("Dye 1", ImGuiTableColumnFlags.WidthStretch, 1.1f);
        ImGui.TableSetupColumn("Dye 2", ImGuiTableColumnFlags.WidthStretch, 1.1f);
        ImGui.TableHeadersRow();
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i]; if (accessories == (slot.Slot is >= 2 and <= 6)) continue;
            ImGui.PushID(slot.Slot); ImGui.TableNextRow(ImGuiTableRowFlags.None, 56 * EditorScale); ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(SlotNames[slot.Slot]);
            ImGui.TableNextColumn(); var itemId = slot.ItemId;
            var choice = items.EquipmentChoice(slot.Slot, itemId);
            if (liveTarget is { } target && IsGearModded is { } isModded && appearance.IsWearing(target, slot.Slot, itemId) && isModded(target, slot.Slot))
                choice = choice with { Name = choice.Name + " (Modded)" };
            if (DrawEquipmentChoice("Item", choice, () => items.EquipmentChoices(slot.Slot), ref itemId, true, SlotNames[slot.Slot] + " item"))
            { slot = slot with { ItemId = itemId, Flags = (byte)(slot.Flags | 1) }; edited[slot.Slot] |= 1; changed = true; }
            var channels = items.DyeChannels(slot.ItemId);
            for (var channel = 0; channel < 2; channel++)
            {
                ImGui.TableNextColumn(); ImGui.BeginDisabled(channels <= channel);
                ulong dye = channel == 0 ? slot.Stain1 : slot.Stain2;
                var stain = channels > channel ? items.StainChoice((byte)dye) : null;
                if (DrawEquipmentChoice("Dye" + channel, stain ?? new(dye, "—"), items.StainChoices, ref dye, false, SlotNames[slot.Slot] + " dye " + (channel + 1)))
                { slot = channel == 0 ? slot with { Stain1 = (byte)dye, Flags = (byte)(slot.Flags | 2) } : slot with { Stain2 = (byte)dye, Flags = (byte)(slot.Flags | 2) }; edited[slot.Slot] |= 2; changed = true; }
                ImGui.EndDisabled();
            }
            slots[i] = slot; ImGui.PopID();
        }
        ImGui.EndTable(); return changed;
    }

    private static bool DrawEquipmentInclusion(ref EquipmentSlot slot, byte bit, string label)
    {
        var included = (slot.Flags & bit) != 0;
        if (!ImGui.Checkbox(label, ref included)) return false;
        slot = slot with { Flags = (byte)(included ? slot.Flags | bit : slot.Flags & ~bit) };
        return true;
    }

    private void DyeAll(EquipmentSlot[] slots, byte[] edited, int channel, byte stain)
    {
        for (var i = 0; i < slots.Length; i++)
            if (items.DyeChannels(slots[i].ItemId) > channel)
            {
                edited[slots[i].Slot] |= 2;
                slots[i] = channel == 0 ? slots[i] with { Stain1 = stain, Flags = (byte)(slots[i].Flags | 2) } : slots[i] with { Stain2 = stain, Flags = (byte)(slots[i].Flags | 2) };
                    }
    }
}
