using System.Collections.Immutable;
using System.Text;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record ShapeModelState(uint Slot, ushort ModelId, ushort ImcAttributes, uint ShapeMask, uint AttributeMask,
    ImmutableDictionary<string, byte> Shapes, ImmutableDictionary<string, byte> Attributes);
public readonly record struct ShapeMaskUpdate(uint Slot, uint Shapes, uint Attributes, uint ShapeSet = 0, uint AttributeClear = 0);
public sealed class ShapeAttributePlan
{
    public static ShapeAttributePlan Empty { get; } = new([], []);
    private readonly ImmutableDictionary<(string Name, byte Connector, uint Slot, ushort? Model, ushort Race), bool> shapes;
    private readonly ImmutableDictionary<(string Name, uint Slot, ushort? Model, ushort Race), bool> attributes;
    private readonly ImmutableArray<string>[] conditional;
    public bool HasEdits => shapes.Count != 0 || attributes.Count != 0;
    public ShapeAttributePlan(ImmutableArray<ShpEdit> shapes, ImmutableArray<AtrEdit> attributes)
    {
        var shapeMap = ImmutableDictionary.CreateBuilder<(string, byte, uint, ushort?, ushort), bool>();
        var attributeMap = ImmutableDictionary.CreateBuilder<(string, uint, ushort?, ushort), bool>();
        foreach (var edit in shapes)
        {
            Validate(edit.HumanSlot, edit.ModelId, edit.GenderRaceCondition);
            if (edit.ConnectorCondition > 3 || !IsCustomShape(edit.Shape)) throw new InvalidDataException("Invalid custom shape.");
            shapeMap.Add((edit.Shape, edit.ConnectorCondition, edit.HumanSlot, edit.ModelId, edit.GenderRaceCondition), edit.Value);
        }
        foreach (var edit in attributes)
        {
            Validate(edit.HumanSlot, edit.ModelId, edit.GenderRaceCondition);
            if (!IsCustomAttribute(edit.Attribute)) throw new InvalidDataException("Invalid custom attribute.");
            attributeMap.Add((edit.Attribute, edit.HumanSlot, edit.ModelId, edit.GenderRaceCondition), edit.Value);
        }
        this.shapes = shapeMap.ToImmutable(); this.attributes = attributeMap.ToImmutable();
        conditional = Enumerable.Range(0, 4).Select(c => shapes.Where(e => e.ConnectorCondition == c).Select(e => e.Shape).Distinct(StringComparer.Ordinal).ToImmutableArray()).ToArray();
    }
    private static void Validate(uint slot, ushort? model, ushort race)
    {
        if (slot != uint.MaxValue && slot is not (<= 12 or 16) || slot == uint.MaxValue && model.HasValue || model >= 10240 || slot is >= 10 and <= 12 && model > 255
            || race != 0 && (race % 100 != 1 || race / 100 is < 1 or > 18)) throw new InvalidDataException("Invalid shape or attribute condition.");
    }
    public static bool IsCustomShape(string name) => ValidName(name, "shpx_");
    public static bool IsCustomAttribute(string name) => ValidName(name, "atrx_");
    private static bool ValidName(string name, string prefix) => name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > 5 && !name.Contains('\0') && Encoding.UTF8.GetByteCount(name) <= 30;
    public bool? Shape(string name, byte connector, uint slot, ushort model, ushort race)
    {
        if (race != 0 && (race % 100 != 1 || race / 100 is < 1 or > 18)) return null;
        if (shapes.TryGetValue((name, connector, slot, model, race), out var value) || shapes.TryGetValue((name, connector, slot, model, 0), out value)
            || shapes.TryGetValue((name, connector, slot, null, race), out value) || shapes.TryGetValue((name, connector, uint.MaxValue, null, race), out value)
            || shapes.TryGetValue((name, connector, slot, null, 0), out value) || shapes.TryGetValue((name, connector, uint.MaxValue, null, 0), out value)) return value;
        return null;
    }
    public bool? Attribute(string name, uint slot, ushort model, ushort race)
    {
        if (race != 0 && (race % 100 != 1 || race / 100 is < 1 or > 18)) return null;
        if (attributes.TryGetValue((name, slot, model, race), out var value) || attributes.TryGetValue((name, slot, model, 0), out value)
            || attributes.TryGetValue((name, slot, null, race), out value) || attributes.TryGetValue((name, uint.MaxValue, null, race), out value)
            || attributes.TryGetValue((name, slot, null, 0), out value) || attributes.TryGetValue((name, uint.MaxValue, null, 0), out value)) return value;
        return null;
    }
    public ImmutableArray<ShapeMaskUpdate> Apply(ushort genderRace, ImmutableArray<ShapeModelState> models)
    {
        var frames = models.ToDictionary(m => m.Slot); var masks = new Dictionary<uint, ShapeMaskUpdate>();
        foreach (var model in models)
        {
            if (model.Shapes.Values.Any(i => i >= 32) || model.Attributes.Values.Any(i => i >= 32)) throw new InvalidDataException("Model mask index exceeds its native width.");
            var shapeMask = model.ShapeMask; var attributeMask = model.AttributeMask; uint shapeSet = 0, attributeClear = 0;
            foreach (var (name, index) in model.Shapes)
                if (IsCustomShape(name) && Shape(name, 0, model.Slot, model.ModelId, genderRace) is true) { shapeMask |= 1u << index; shapeSet |= 1u << index; }
            foreach (var (name, index) in model.Attributes)
                if (IsCustomAttribute(name) && Attribute(name, model.Slot, model.ModelId, genderRace) is false) { attributeMask &= ~(1u << index); attributeClear |= 1u << index; }
            if (model.Slot is >= 5 and <= 9)
            {
                var part = model.Slot switch { 5 => 'e', 6 => 'n', 7 => 'w', _ => 'r' };
                for (var bit = 1; bit < 10; bit++)
                    if ((model.ImcAttributes & (1 << bit)) == 0 && model.Attributes.TryGetValue($"atr_{part}v_{(char)('a' + bit)}", out var index)) { attributeMask &= ~(1u << index); attributeClear |= 1u << index; }
            }
            masks.Add(model.Slot, new(model.Slot, shapeMask, attributeMask, shapeSet, attributeClear));
        }
        Connect(1, 2, "shpx_wr_", 1); Connect(1, 3, "shpx_wa_", 2); Connect(3, 4, "shpx_an_", 3);
        return models.Select(m => masks[m.Slot]).ToImmutableArray();

        void Enable(ShapeModelState model, byte index) => masks[model.Slot] = masks[model.Slot] with { Shapes = masks[model.Slot].Shapes | (1u << index), ShapeSet = masks[model.Slot].ShapeSet | (1u << index) };
        void Connect(uint firstSlot, uint secondSlot, string prefix, byte connector)
        {
            if (!frames.TryGetValue(firstSlot, out var first) || !frames.TryGetValue(secondSlot, out var second)) return;
            var connected = false;
            foreach (var (name, firstIndex) in first.Shapes)
            {
                if (name.Length <= 8 || !IsCustomShape(name) || !name.StartsWith(prefix, StringComparison.Ordinal) || !second.Shapes.TryGetValue(name, out var secondIndex)
                    || Shape(name, 0, firstSlot, first.ModelId, genderRace) is false || Shape(name, 0, secondSlot, second.ModelId, genderRace) is false) continue;
                Enable(first, firstIndex); Enable(second, secondIndex); connected = true;
            }
            if (!connected) return;
            foreach (var name in conditional[connector])
            {
                if (first.Shapes.TryGetValue(name, out var index) && Shape(name, connector, firstSlot, first.ModelId, genderRace) is true) Enable(first, index);
                if (second.Shapes.TryGetValue(name, out index) && Shape(name, connector, secondSlot, second.ModelId, genderRace) is true) Enable(second, index);
            }
        }
    }
}
