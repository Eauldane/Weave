using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private bool DrawCustomizeChoice(GameCustomizationData.Options options, ref byte value)
    {
        if (options.Percentage)
        {
            var number = (int)value;
            ImGui.SetNextItemWidth(-1);
            var changed = value <= 100 ? ImGui.SliderInt("##value", ref number, 0, 100, "%d%%") : ImGui.InputInt("##value", ref number);
            if (changed) value = (byte)Math.Clamp(number, 0, byte.MaxValue);
            return changed;
        }
        if (options.Choices.Any(choice => choice.Colour.HasValue)) return DrawPalette(options, ref value);
        var currentValue = value;
        var current = options.Choices.FirstOrDefault(c => c.Value == currentValue);
        var scale = ImGui.GetFontSize() / 17f;
        var size = 28 * scale;
        if (current?.Colour is { } colour)
        {
            ImGui.ColorButton("##current", Colour(colour), ImGuiColorEditFlags.NoTooltip, new(size)); ImGui.SameLine();
        }
        else if (current is { Icon: > 0 } && textures.GetFromGameIcon(new GameIconLookup(current.Icon)).TryGetWrap(out var preview, out _) && preview is not null)
        {
            ImGui.Image(preview.Handle, new(size)); ImGui.SameLine();
        }
        var hasColours = options.Choices.Any(c => c.Colour.HasValue);
        ImGui.SetNextItemWidth(-1);
        ImGui.SetNextWindowSizeConstraints(new((hasColours ? 460 : 290) * scale, 0), new(500 * scale, 380 * scale));
        if (!ImGui.BeginCombo("##value", current?.Label ?? "ID " + value.ToString(CultureInfo.InvariantCulture))) return false;
        var changedChoice = false;
        var grid = options.Choices.Any(c => c.Icon != 0 || c.Colour.HasValue);
        var columns = hasColours ? 12 : 6;
        for (var index = 0; index < options.Choices.Length; index++)
        {
            var choice = options.Choices[index]; ImGui.PushID(index);
            bool selected;
            if (!grid) selected = ImGui.Selectable(choice.Label, choice.Value == value);
            else
            {
                if (index % columns != 0) ImGui.SameLine();
                var start = ImGui.GetCursorScreenPos();
                if (choice.Colour is { } rgba)
                    selected = ImGui.ColorButton("##choice", Colour(rgba), ImGuiColorEditFlags.NoTooltip, new(size));
                else if (choice.Icon != 0 && textures.GetFromGameIcon(new GameIconLookup(choice.Icon)).TryGetWrap(out var icon, out _) && icon is not null)
                    selected = ImGui.ImageButton(icon.Handle, new(size));
                else selected = ImGui.Button(choice.Label, new(size + ImGui.GetStyle().FramePadding.X * 2, size + ImGui.GetStyle().FramePadding.Y * 2));
                if (choice.Value == value)
                    ImGui.GetWindowDrawList().AddRect(start, start + ImGui.GetItemRectSize(), ImGui.GetColorU32(ImGuiCol.CheckMark), 0, ImDrawFlags.None, 2 * scale);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{choice.Label} (ID {choice.Value})");
            }
            if (choice.Value == value) ImGui.SetItemDefaultFocus();
            if (selected) { value = choice.Value; changedChoice = true; ImGui.CloseCurrentPopup(); }
            ImGui.PopID();
        }
        ImGui.EndCombo(); return changedChoice;
    }

    private static Vector4 Colour(uint rgba) => new((rgba & 255) / 255f, ((rgba >> 8) & 255) / 255f, ((rgba >> 16) & 255) / 255f, 1);

    private bool DrawPalette(GameCustomizationData.Options options, ref byte value)
    {
        var selectedValue = value; var current = options.Choices.FirstOrDefault(choice => choice.Value == selectedValue);
        if (ImGui.ColorButton("##PaletteSwatch", Colour(current?.Colour ?? 0), ImGuiColorEditFlags.NoTooltip, new(28 * EditorScale))) ImGui.OpenPopup("Palette");
        ImGui.SameLine(); ImGui.TextUnformatted(value.ToString(CultureInfo.InvariantCulture));
        var changed = false;
        if (ImGui.BeginPopup("Palette"))
        {
            var appearing = ImGui.IsWindowAppearing(); var size = 20 * EditorScale; var gap = 3 * EditorScale;
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(gap));
            var rows = (options.Choices.Length + 11) / 12;
            if (ImGui.BeginChild("PaletteColours", new(size * 12 + gap * 11 + ImGui.GetStyle().ScrollbarSize, Math.Min(rows * (size + gap), ImGui.GetIO().DisplaySize.Y * .55f))))
            {
                for (var index = 0; index < options.Choices.Length; index++)
                {
                    var choice = options.Choices[index]; if (index % 12 != 0) ImGui.SameLine();
                    ImGui.PushID(choice.Value); var position = ImGui.GetCursorScreenPos();
                    if (ImGui.ColorButton("##Colour", Colour(choice.Colour ?? 0), ImGuiColorEditFlags.NoTooltip, new(size)))
                    { value = choice.Value; changed = true; ImGui.CloseCurrentPopup(); }
                    if (choice.Value == value)
                    {
                        ImGui.GetWindowDrawList().AddRect(position, position + new Vector2(size), ImGui.GetColorU32(ImGuiCol.Text), 0, ImDrawFlags.None, 2 * EditorScale);
                        if (appearing) ImGui.SetScrollHereY(0.5f);
                    }
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip(); ImGui.ColorButton("Preview", Colour(choice.Colour ?? 0), ImGuiColorEditFlags.NoTooltip, new(44 * EditorScale));
                        ImGui.SameLine(); ImGui.TextUnformatted(choice.Value.ToString(CultureInfo.InvariantCulture)); ImGui.EndTooltip();
                    }
                    ImGui.PopID();
                }
            }
            ImGui.EndChild(); ImGui.PopStyleVar(); ImGui.EndPopup();
        }
        return changed;
    }
}
