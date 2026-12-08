using System.Collections.Immutable;
using System.Numerics;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private uint? selectedMaterialRow;

    private void DrawMaterials(ref AppearanceState editor, NativeActor? liveTarget, bool design)
    {
        if (editor.Get<MaterialsBody>(ModuleId.Materials) is not { } materials) return;
        var rows = materials.Rows.ToList(); var changed = false;
        if (ImGui.BeginTable("MaterialLocation", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow(); ImGui.TableNextColumn(); var objectIndex = materialDrawObject - 1;
            ImGui.SetNextItemWidth(-100); if (ImGui.Combo("Object", ref objectIndex, MaterialObjects, MaterialObjects.Length)) { materialDrawObject = objectIndex + 1; materialSlot = 0; }
            ImGui.TableNextColumn(); ImGui.BeginDisabled(materialDrawObject != 1);
            ImGui.SetNextItemWidth(-100); ImGui.Combo("Slot", ref materialSlot, MaterialSlots, MaterialSlots.Length); ImGui.EndDisabled();
            ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.SetNextItemWidth(-100);
            if (ImGui.InputInt("Material", ref materialIndex)) materialIndex = Math.Clamp(materialIndex, 0, 9);
            ImGui.TableNextColumn(); ImGui.SetNextItemWidth(-100);
            if (ImGui.InputInt("Row", ref materialRow)) materialRow = Math.Clamp(materialRow, 0, 31);
            ImGui.EndTable();
        }
        var requested = new MaterialRow((byte)materialDrawObject, (byte)materialSlot, (byte)materialIndex, (byte)materialRow, 1, 1, 0, [], null);
        if (ImGui.Button("Add row"))
        {
            if (rows.All(row => row.Address != requested.Address)) { rows.Add(requested); changed = true; }
            selectedMaterialRow = requested.Address;
        }
        if (!design)
        {
            ImGui.SameLine(); ImGui.BeginDisabled(liveTarget is null);
            if (ImGui.Button("Read row"))
            {
                if (rows.All(row => row.Address != requested.Address)) { rows.Add(requested); changed = true; }
                selectedMaterialRow = requested.Address; operation = ReadMaterialRow(liveTarget!, requested, cancellation.Token);
            }
            ImGui.SameLine(); if (ImGui.Button("Preview materials")) operation = PreviewMaterialRows(liveTarget!, materials, cancellation.Token);
            ImGui.EndDisabled();
        }
        ImGui.Separator();
        if (!rows.Any(row => row.Address == selectedMaterialRow))
        {
            if (rows.Count == 0) selectedMaterialRow = null;
            else SelectMaterialRow(rows[0]);
        }
        var index = rows.FindIndex(row => row.Address == selectedMaterialRow);
        if (index >= 0)
        {
            var row = rows[index];
            if (ImGui.BeginCombo("Edited row", MaterialLabel(row)))
            {
                foreach (var candidate in rows)
                {
                    ImGui.PushID(unchecked((int)candidate.Address));
                    if (ImGui.Selectable(MaterialLabel(candidate), row.Address == candidate.Address)) { SelectMaterialRow(candidate); row = candidate; index = rows.IndexOf(candidate); }
                    ImGui.PopID();
                }
                ImGui.EndCombo();
            }
            var restore = (row.Flags & 2) != 0; if (ImGui.Checkbox("Restore game row", ref restore)) { row = row with { Flags = (byte)(restore ? row.Flags | 2 : row.Flags & ~2) }; changed = true; }
            ImGui.BeginDisabled(restore);
            changed |= DrawMaterialColour(ref row, 0, "Diffuse");
            changed |= DrawMaterialColour(ref row, 3, "Specular");
            changed |= DrawMaterialColour(ref row, 6, "Emissive");
            if (ImGui.CollapsingHeader("Parameters & raw values"))
            {
                var mode = (int)row.Mode;
                if (ImGui.Combo("Shader", ref mode, new[] { "Legacy", "Dawntrail" }, 2)) { row = row with { Mode = (byte)mode }; changed = true; }
                if (ImGui.BeginTable("MaterialValues", 2, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg))
                {
                    ImGui.TableSetupColumn("Field"); ImGui.TableSetupColumn("Value"); ImGui.TableHeadersRow();
                    for (var field = 0; field < MaterialNames.Length; field++)
                    {
                        var present = (row.ValueMask & (1u << field)) != 0;
                        if (field >= 9 && (row.Mode == 0 ? field >= 11 : field < 11) && !present) continue;
                        var value = MaterialValue(row, field);
                        ImGui.PushID(field); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextUnformatted(MaterialNames[field]); ImGui.TableNextColumn();
                        ImGui.SetNextItemWidth(-1);
                        if (ImGui.InputFloat("##Value", ref value) && float.IsFinite(value)) { row = MaterialColorTable.WithValue(row, field, value) with { Flags = (byte)(row.Flags | 1) }; changed = true; }
                        ImGui.PopID();
                    }
                    ImGui.EndTable();
                }
                var sphereSet = row.SphereMapIndex.HasValue; var sphere = (int)(row.SphereMapIndex ?? 0);
                if (ImGui.Checkbox("Sphere map index", ref sphereSet)) { row = row with { SphereMapIndex = sphereSet ? (ushort)sphere : null }; changed = true; }
                ImGui.SameLine(); ImGui.BeginDisabled(!sphereSet);
                if (ImGui.InputInt("##Sphere", ref sphere)) { row = row with { SphereMapIndex = (ushort)Math.Clamp(sphere, 0, 65534) }; changed = true; }
                ImGui.EndDisabled();
            }
            ImGui.EndDisabled();
            if (design)
            {
                var included = (row.Flags & 1) != 0;
                if (ImGui.Checkbox("Include row", ref included))
                { row = row with { Flags = (byte)(included ? row.Flags | 1 : row.Flags & ~1) }; changed = true; }
            }
            rows[index] = row;
            ImGui.Separator(); if (ImGui.Button("Remove row")) { rows.RemoveAt(index); selectedMaterialRow = null; changed = true; }
        }
        else ImGui.TextDisabled("No material rows");
        if (changed)
        {
            var updated = new MaterialsBody(rows.ToImmutableArray());
            editor = editor.With(updated);
            if (liveTarget is { } target && !Busy && updated.Rows.Any(row => (row.Flags & 1) != 0)) operation = PreviewMaterialRows(target, updated, cancellation.Token);
        }
    }

    private void SelectMaterialRow(MaterialRow row)
    {
        selectedMaterialRow = row.Address; materialDrawObject = row.DrawObject; materialSlot = row.Slot; materialIndex = row.Material; materialRow = row.Row;
    }

    private static string MaterialLabel(MaterialRow row) => $"{(row.DrawObject == 1 ? MaterialSlots[row.Slot] : MaterialObjects[row.DrawObject - 1])} / Material {row.Material} / Row {row.Row}";
    private static float MaterialValue(MaterialRow row, int field) => (row.ValueMask & (1u << field)) == 0 ? 0 : row.Values[BitOperations.PopCount(row.ValueMask & ((1u << field) - 1))];
    private static bool DrawMaterialColour(ref MaterialRow row, int first, string label)
    {
        ImGui.PushID(first); var changed = false;
        var colour = new Vector3(MaterialValue(row, first), MaterialValue(row, first + 1), MaterialValue(row, first + 2));
        ImGui.TextUnformatted(label);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.ColorEdit3("##Colour", ref colour, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr))
        {
            for (var i = 0; i < 3; i++) row = MaterialColorTable.WithValue(row, first + i, colour[i]);
            row = row with { Flags = (byte)(row.Flags | 1) }; changed = true;
        }
        ImGui.PopID(); return changed;
    }
}
