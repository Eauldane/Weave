using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Weave.Appearance.Core;

namespace Weave.Appearance;

public sealed partial class AppearancePanel
{
    private static float EditorScale => ImGui.GetFontSize() / 17f;
    private int choiceCursor;
    private string previousChoiceSearch = string.Empty;
    private ImmutableArray<GameItemModels.Choice> choiceSource;
    private GameItemModels.Choice[] choiceResults = [];

    private bool DrawEquipmentChoice(string id, GameItemModels.Choice current, Func<ImmutableArray<GameItemModels.Choice>> source, ref ulong value, bool item, string title)
    {
        ImGui.PushID(id);
        if (DrawPickerButton(current, Math.Max(30, ImGui.GetContentRegionAvail().X), item)) ImGui.OpenPopup("Picker");
        var changed = DrawChoicePopup(title, source, ref value);
        ImGui.PopID(); return changed;
    }

    private bool DrawChoice(string label, string preview, Func<ImmutableArray<GameItemModels.Choice>> source, ref ulong value, GameItemModels.Choice? current = null)
    {
        ImGui.PushID(label);
        if (DrawPickerButton(current ?? new(value, preview), ImGui.CalcItemWidth(), false)) ImGui.OpenPopup("Picker");
        var changed = DrawChoicePopup(preview, source, ref value);
        ImGui.PopID(); return changed;
    }

    private bool DrawPickerButton(GameItemModels.Choice choice, float width, bool item)
    {
        var height = item ? 48 * EditorScale : Math.Max(ImGui.GetFrameHeight(), 34 * EditorScale);
        var start = ImGui.GetCursorScreenPos();
        var clicked = ImGui.Button("##Value", new(width, height));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(item ? $"{choice.Name}\n{choice.Id}" : choice.Name);
        var draw = ImGui.GetWindowDrawList();
        var left = start + new Vector2(7 * EditorScale, (height - ImGui.GetFontSize()) * .5f);
        if (choice.Icon != 0 && textures.GetFromGameIcon(new GameIconLookup(choice.Icon)).TryGetWrap(out var icon, out _) && icon is not null)
        {
            var size = Math.Min(32 * EditorScale, height - 8 * EditorScale);
            var position = start + new Vector2(6 * EditorScale, (height - size) * .5f);
            draw.AddImage(icon.Handle, position, position + new Vector2(size)); left.X += size + 6 * EditorScale;
        }
        else if (choice.Colour is { } colour)
        {
            var position = start + new Vector2(6 * EditorScale, (height - 15 * EditorScale) * .5f);
            draw.AddRectFilled(position, position + new Vector2(15 * EditorScale), ImGui.ColorConvertFloat4ToU32(StainColour(colour)), 2);
            left.X += 21 * EditorScale;
        }
        draw.PushClipRect(start + new Vector2(4), start + new Vector2(Math.Max(4, width - 18 * EditorScale), height), true);
        draw.AddText(left, ImGui.GetColorU32(ImGuiCol.Text), choice.Name);
        draw.PopClipRect();
        var arrow = start + new Vector2(width - 10 * EditorScale, height * .5f);
        draw.AddTriangleFilled(arrow + new Vector2(-3, -2) * EditorScale, arrow + new Vector2(3, -2) * EditorScale, arrow + new Vector2(0, 2) * EditorScale, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        return clicked;
    }

    private bool DrawChoicePopup(string title, Func<ImmutableArray<GameItemModels.Choice>> source, ref ulong value)
    {
        if (!ImGui.IsPopupOpen("Picker")) return false;
        ImGui.SetNextWindowSizeConstraints(new(360 * EditorScale, 0), new(600 * EditorScale, 480 * EditorScale));
        if (!ImGui.BeginPopup("Picker")) return false;
        ImGui.TextUnformatted(title); ImGui.Separator();
        var appearing = ImGui.IsWindowAppearing(); var choices = source(); var selected = value;
        if (appearing) { choiceSearch = string.Empty; previousChoiceSearch = string.Empty; choiceCursor = 0; ImGui.SetKeyboardFocusHere(); }
        ImGui.SetNextItemWidth(-1);
        var enter = ImGui.InputTextWithHint("##Search", "Search name or ID", ref choiceSearch, 128, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.CallbackHistory, KeepChoiceFocus);
        var filtered = appearing || !choices.Equals(choiceSource) || previousChoiceSearch != choiceSearch;
        if (filtered)
        {
            choiceSource = choices; previousChoiceSearch = choiceSearch;
            choiceResults = choices.Where(choice => PickerSearch.Matches(choice.Name, choice.Id, choiceSearch)).ToArray();
            choiceCursor = appearing ? Math.Max(0, Array.FindIndex(choiceResults, choice => choice.Id == selected)) : 0;
        }
        var move = ImGui.IsKeyPressed(ImGuiKey.DownArrow) ? 1 : ImGui.IsKeyPressed(ImGuiKey.UpArrow) ? -1 : 0;
        choiceCursor = Math.Clamp(choiceCursor + move, 0, Math.Max(0, choiceResults.Length - 1));
        var changed = false;
        if (enter && choiceResults.Length != 0) { value = choiceResults[choiceCursor].Id; changed = true; ImGui.CloseCurrentPopup(); }
        if (ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
        ImGui.TextDisabled($"{choiceResults.Length} results");
        if (ImGui.BeginChild("Choices", new(440 * EditorScale, 270 * EditorScale)))
        {
            var height = 40 * EditorScale; var step = height + ImGui.GetStyle().ItemSpacing.Y;
            if (filtered || move != 0) ImGui.SetScrollY(Math.Max(0, choiceCursor * step - 100 * EditorScale));
            var origin = ImGui.GetCursorPosY();
            var start = Math.Clamp((int)(ImGui.GetScrollY() / step), 0, Math.Max(0, choiceResults.Length - 1));
            var end = Math.Min(choiceResults.Length, start + (int)(270 * EditorScale / step) + 3);
            ImGui.SetCursorPosY(origin + start * step);
            for (var i = start; i < end; i++)
            {
                var choice = choiceResults[i]; ImGui.PushID(choice.Id.ToString());
                var position = ImGui.GetCursorScreenPos();
                if (ImGui.Selectable("##Choice", i == choiceCursor, ImGuiSelectableFlags.None, new(0, height)))
                { value = choice.Id; changed = true; ImGui.CloseCurrentPopup(); }
                var text = position + new Vector2(38 * EditorScale, (height - ImGui.GetFontSize()) * .5f);
                var draw = ImGui.GetWindowDrawList();
                if (choice.Icon != 0 && textures.GetFromGameIcon(new GameIconLookup(choice.Icon)).TryGetWrap(out var icon, out _) && icon is not null)
                    draw.AddImage(icon.Handle, position + new Vector2(2 * EditorScale), position + new Vector2(34 * EditorScale));
                else if (choice.Colour is { } colour)
                    draw.AddRectFilled(position + new Vector2(7, 9) * EditorScale, position + new Vector2(27, 29) * EditorScale, ImGui.ColorConvertFloat4ToU32(StainColour(colour)), 2);
                draw.PushClipRect(text, position + new Vector2(ImGui.GetContentRegionAvail().X - 4, height), true);
                draw.AddText(text, ImGui.GetColorU32(ImGuiCol.Text), choice.Name); draw.PopClipRect();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{choice.Name}\nID: {choice.Id}");
                ImGui.PopID();
            }
            if (end < choiceResults.Length) { ImGui.SetCursorPosY(origin + choiceResults.Length * step); ImGui.Dummy(new(0, 1)); }
            if (choiceResults.Length == 0) ImGui.TextDisabled("No matches");
        }
        ImGui.EndChild(); ImGui.EndPopup(); return changed;
    }

    private static int KeepChoiceFocus(ref ImGuiInputTextCallbackData data) => 0;
    private static Vector4 StainColour(uint colour) => new(((colour >> 16) & 255) / 255f, ((colour >> 8) & 255) / 255f, (colour & 255) / 255f, 1);
}
