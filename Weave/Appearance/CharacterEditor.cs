using System.Collections.Immutable;
using System.Globalization;
using CommonSync.Contracts;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private void DrawCustomize(ref AppearanceState editor, bool design)
    {
        if (customization.Error is { } error) ImGui.TextWrapped(error);
        if (editor.Get<CustomizationBody>(ModuleId.Customization) is not { } body) return;
        if (body.Representation == 0)
        {
            var values = body.Values.ToArray(); var mask = body.ApplyMask; var changed = false;
            if (ImGui.BeginTable("Identity", 3, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow();
                foreach (var field in new[] { 0, 4, 1 })
                {
                    ImGui.TableNextColumn(); ImGui.PushID(field); ImGui.TextUnformatted(CustomizeNames[field]);
                    var names = field == 0 ? RaceNames : field == 1 ? GenderNames : ClanNames;
                    var first = field == 1 ? 0 : field == 4 && values[0] is >= 1 and <= 8 ? values[0] * 2 - 1 : 1;
                    var last = field == 4 && values[0] is >= 1 and <= 8 ? first + 1 : names.Length - 1;
                    ImGui.SetNextItemWidth(-1);
                    if (DrawCustomizeChoice(names, first, last, ref values[field]))
                    {
                        changed = true; mask |= 1UL << field;
                        if (field == 0 && (values[4] < values[0] * 2 - 1 || values[4] > values[0] * 2))
                        { values[4] = (byte)(values[0] * 2 - 1); mask |= 1UL << 4; }
                        if (field == 4 && values[0] != (values[4] + 1) / 2) { values[0] = (byte)((values[4] + 1) / 2); mask |= 1UL; }
                        mask |= customization.NormalizeSelection(values);
                    }
                    if (design) changed |= DrawCharacterInclusion(field, ref mask);
                    ImGui.PopID();
                }
                ImGui.EndTable();
            }
            ImGui.Separator();
            if (ImGui.BeginTable("BodyControls", 2, ImGuiTableFlags.SizingStretchSame))
            {
                foreach (var field in new[] { 3, 30, 32 })
                {
                    var options = customization.Get(values, field);
                    if (!options.Percentage && options.Choices.IsEmpty) continue;
                    ImGui.TableNextColumn(); changed |= DrawCharacterField(values, field, ref mask, design);
                }
                ImGui.EndTable();
            }
            changed |= DrawCharacterIcons(values, 5, "Face", ref mask, 100, design);
            changed |= DrawCharacterIcons(values, 6, "Hairstyle", ref mask, 230, design);
            if (ImGui.BeginTable("EyeColours", 2, ImGuiTableFlags.SizingStretchSame))
            {
                ImGui.TableNextRow(); ImGui.TableNextColumn(); changed |= DrawCharacterField(values, 22, ref mask, design);
                ImGui.TableNextColumn(); changed |= DrawCharacterField(values, 9, ref mask, design); ImGui.EndTable();
            }
            changed |= DrawCharacterField(values, 8, ref mask, design);
            var shape = customization.Get(values, 31);
            if (shape.Choices.Any(choice => choice.Icon != 0)) changed |= DrawCharacterIcons(values, 31, shape.Name ?? "Tail shape", ref mask, 100, design);
            else if (!shape.Choices.IsEmpty || shape.Percentage) changed |= DrawCharacterField(values, 31, ref mask, design);
            ImGui.TextUnformatted("Facial features");
            var featureWidth = Math.Max(56, ImGui.CalcTextSize("Apply").X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X);
            var featureColumns = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / (featureWidth + ImGui.GetStyle().ItemSpacing.X)));
            for (var feature = 0; feature < 7; feature++)
            {
                if (feature % featureColumns != 0) ImGui.SameLine();
                var field = feature + 12; var bit = HumanCustomization.ValueMask(field); var iconId = customization.FacialFeatureIcon(values, feature);
                ImGui.PushID(field); ImGui.BeginGroup();
                var enabled = values[field] != 0;
                if (enabled) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.HeaderActive]);
                var selected = iconId != 0 && textures.GetFromGameIcon(new GameIconLookup(iconId)).TryGetWrap(out var icon, out _) && icon is not null
                    ? ImGui.ImageButton(icon.Handle, new(40)) : ImGui.Button((feature + 1).ToString(), new(48, 48));
                if (enabled) ImGui.PopStyleColor();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Facial feature {feature + 1}");
                if (selected) { values[field] = enabled ? (byte)0 : bit; mask |= 1UL << field; changed = true; }
                if (design) changed |= DrawCharacterInclusion(field, ref mask);
                ImGui.EndGroup(); ImGui.PopID();
            }
            if (ImGui.CollapsingHeader("Face & hair"))
                foreach (var field in new[] { 7, 10, 11, 19, 20, 21, 23, 24, 25, 26, 27, 28, 29, 33, 34, 35 })
                    changed |= DrawCharacterField(values, field, ref mask, design);
            if (changed) editor = editor.With(body with { Values = values.ToImmutableArray(), ApplyMask = mask });
        }
        if (body.Representation != 0 || ImGui.CollapsingHeader("Model & raw values")) DrawRawCustomization(ref editor, design);
    }

    private static bool DrawCharacterInclusion(int field, ref ulong mask)
    {
        var bit = 1UL << field;
        var included = (mask & bit) != 0;
        if (!ImGui.Checkbox("Include", ref included)) return false;
        mask = included ? mask | bit : mask & ~bit;
        return true;
    }

    private bool DrawCharacterField(byte[] values, int field, ref ulong mask, bool design)
    {
        ImGui.PushID(field); ImGui.BeginGroup();
        var options = customization.Get(values, field);
        ImGui.TextUnformatted(options.Name ?? CustomizeNames[field]); var changed = false;
        if ((HumanCustomization.ValueMask(field) & (HumanCustomization.ValueMask(field) - 1)) == 0)
        {
            var enabled = values[field] != 0;
            if (ImGui.Checkbox("##Value", ref enabled)) { values[field] = enabled ? HumanCustomization.ValueMask(field) : (byte)0; mask |= 1UL << field; changed = true; }
        }
        else if (DrawCustomizeChoice(options, ref values[field])) { mask |= 1UL << field; changed = true; }
        if (design) changed |= DrawCharacterInclusion(field, ref mask);
        ImGui.EndGroup(); ImGui.PopID(); return changed;
    }

    private bool DrawCharacterIcons(byte[] values, int field, string name, ref ulong mask, float height, bool design)
    {
        ImGui.PushID(field);
        var options = customization.Get(values, field);
        var currentValue = values[field];
        var current = options.Choices.FirstOrDefault(choice => choice.Value == currentValue);
        if (current is { Icon: > 0 } && textures.GetFromGameIcon(new GameIconLookup(current.Icon)).TryGetWrap(out var preview, out _) && preview is not null)
        { ImGui.Image(preview.Handle, new(32 * EditorScale)); ImGui.SameLine(); }
        ImGui.TextUnformatted($"{name}  {values[field]}");
        var changed = false;
        var size = 54 * EditorScale; var padding = ImGui.GetStyle().FramePadding;
        if (ImGui.BeginChild("Previews", new(0, height * EditorScale), true))
        {
            var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + ImGui.GetStyle().ItemSpacing.X) / (size + padding.X * 2 + ImGui.GetStyle().ItemSpacing.X)));
            for (var index = 0; index < options.Choices.Length; index++)
            {
                var choice = options.Choices[index]; if (index % columns != 0) ImGui.SameLine();
                ImGui.PushID(choice.Value); ImGui.BeginGroup();
                if (choice.Value == values[field]) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.HeaderActive]);
                var start = ImGui.GetCursorScreenPos();
                var picked = choice.Icon != 0 && textures.GetFromGameIcon(new GameIconLookup(choice.Icon)).TryGetWrap(out var icon, out _) && icon is not null
                    ? ImGui.ImageButton(icon.Handle, new(size)) : ImGui.Button(choice.Label, new(size + padding.X * 2, size + padding.Y * 2));
                if (choice.Value == values[field]) ImGui.GetWindowDrawList().AddRect(start, start + ImGui.GetItemRectSize(), ImGui.GetColorU32(ImGuiCol.CheckMark), 2, ImDrawFlags.None, 2 * EditorScale);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{name} {choice.Label}");
                if (choice.Value == values[field]) ImGui.PopStyleColor();
                ImGui.TextUnformatted(choice.Label);
                if (picked) { values[field] = choice.Value; mask |= 1UL << field; if (field == 5) mask |= customization.NormalizeSelection(values, false); changed = true; }
                ImGui.EndGroup(); ImGui.PopID();
            }
        }
        ImGui.EndChild();
        if (design) changed |= DrawCharacterInclusion(field, ref mask);
        ImGui.PopID(); return changed;
    }

    private void DrawRawCustomization(ref AppearanceState editor, bool design)
    {
        var body = editor.Get<CustomizationBody>(ModuleId.Customization)!;
        var model = body.ModelId.ToString(CultureInfo.InvariantCulture);
        if (ImGui.InputText("Model ID", ref model, 16, ImGuiInputTextFlags.EnterReturnsTrue) && uint.TryParse(model, out var modelId))
        {
            try { editor = editor.ChangeModel(modelId, appearance.ModelRepresentation(modelId) ?? body.Representation); body = editor.Get<CustomizationBody>(ModuleId.Customization)!; }
            catch (Exception exception) { status = exception.Message; }
        }
        if (body.Representation != 0)
        {
            var raw = Convert.ToHexString(body.Values.AsSpan());
            if (ImGui.InputText("Data", ref raw, 64, ImGuiInputTextFlags.EnterReturnsTrue))
            { try { editor = editor.With(body with { Values = Convert.FromHexString(raw).ToImmutableArray(), ApplyMask = (1UL << HumanCustomizationLayout.RawRepresentationLength) - 1 }); } catch (Exception exception) { status = exception.Message; } }

        }
        else
        {
            var values = body.Values.ToArray(); var mask = body.ApplyMask; var changed = false;
            for (var field = 0; field < values.Length; field++)
            {
                ImGui.PushID(field); var number = (int)values[field];
                if (ImGui.InputInt(CustomizeNames[field], ref number)) { values[field] = (byte)Math.Clamp(number, 0, HumanCustomization.ValueMask(field)); mask |= 1UL << field; changed = true; }
                if (design) changed |= DrawCharacterInclusion(field, ref mask);
                ImGui.PopID();
            }
            if (changed) editor = editor.With(body with { Values = values.ToImmutableArray(), ApplyMask = mask });
        }
    }
}
