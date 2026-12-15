using System.Text.Json;
using CommonSync.Contracts;

namespace Weave.Core.Import;

internal static class TexToolsModWriter
{
    internal static void Write(ImportedMod mod)
    {
        using var stream = new FileStream(Path.Combine(mod.Directory, "meta.json"), FileMode.CreateNew, FileAccess.Write);
        using var writer = new Utf8JsonWriter(stream, new() { Indented = true });
        writer.WriteStartObject(); writer.WriteNumber("FileVersion", 4); writer.WriteString("Identifier", mod.Id); writer.WriteString("Name", mod.Definition.Name);
        writer.WriteString("Author", mod.Info.Author); writer.WriteString("Version", mod.Info.Version); writer.WriteString("Description", mod.Info.Description); writer.WriteString("Website", mod.Info.Website);
        writer.WritePropertyName("DefaultData"); Data(writer, mod.Definition.Default, mod.Directory);
        writer.WriteStartArray("Groups");
        foreach (var group in mod.Definition.Groups)
        {
            if (group.Type is not (GroupType.Single or GroupType.Multi)) throw new InvalidDataException("Unsupported TexTools option group.");
            writer.WriteStartObject(); writer.WriteString("Id", group.Id); writer.WriteString("Name", group.Name); writer.WriteString("Type", group.Type.ToString());
            writer.WriteString("Description", group.Description);
            writer.WriteNumber("Priority", group.Priority); writer.WriteNumber("DefaultSettings", group.DefaultSelection); writer.WriteStartArray("Options");
            foreach (var option in group.Options)
            {
                writer.WriteStartObject(); writer.WriteString("Id", option.Id); writer.WriteString("Name", option.Name); writer.WriteNumber("Priority", option.Priority);
                writer.WriteString("Description", option.Description);
                DataFields(writer, option.Data, mod.Directory); writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteEndObject();
        }
        writer.WriteEndArray(); writer.WriteEndObject();
    }

    private static void Data(Utf8JsonWriter writer, ModData data, string root)
    {
        writer.WriteStartObject(); DataFields(writer, data, root); writer.WriteEndObject();
    }
    private static void DataFields(Utf8JsonWriter writer, ModData data, string root)
    {
        writer.WriteStartObject("Files");
        foreach (var file in data.Files)
        {
            if (file.Kind != LocalRedirectKind.SourceFile) throw new InvalidDataException("Unexpected TexTools file swap.");
            ImportPath.EnsureInside(root, file.Target); writer.WriteString(file.GamePath, Path.GetRelativePath(root, file.Target).Replace('\\', '/'));
        }
        writer.WriteEndObject(); writer.WriteStartArray("Manipulations");
        foreach (var edit in data.Metadata) Metadata(writer, edit);
        writer.WriteEndArray();
    }
    private static void Metadata(Utf8JsonWriter w, MetadataEdit edit)
    {
        w.WriteStartObject(); w.WriteNumber("Type", edit.Type); w.WriteStartObject("Manipulation");
        switch (edit)
        {
            case ImcEdit e:
                w.WriteNumber("PrimaryId", e.Key.PrimaryId); w.WriteNumber("SecondaryId", e.Key.SecondaryId); w.WriteNumber("Variant", e.Key.Variant);
                w.WriteNumber("ObjectType", e.Key.ObjectType); w.WriteNumber("EquipSlot", e.Key.EquipSlot); w.WriteNumber("BodySlot", e.Key.BodySlot);
                w.WriteStartObject("Entry"); w.WriteNumber("MaterialId", e.Value.MaterialId); w.WriteNumber("DecalId", e.Value.DecalId);
                w.WriteNumber("AttributeMask", e.Value.AttributeMask); w.WriteNumber("SoundId", e.Value.SoundId); w.WriteNumber("VfxId", e.Value.VfxId);
                w.WriteNumber("MaterialAnimationId", e.Value.MaterialAnimationId); w.WriteEndObject(); break;
            case EqdpEdit e:
                w.WriteNumber("SetId", e.SetId); w.WriteNumber("Slot", e.EquipSlot); Race(w, e.GenderRace);
                var shift = e.EquipSlot switch { 3 or 9 => 0, 4 or 10 => 2, 5 or 11 => 4, 7 or 12 => 6, 8 or 14 => 8, _ => throw new InvalidDataException("Invalid EQDP slot.") };
                w.WriteNumber("Entry", ((e.Material ? 1 : 0) | (e.Model ? 2 : 0)) << shift); break;
            case EqpEdit e:
                w.WriteNumber("SetId", e.SetId); w.WriteNumber("Slot", e.EquipSlot); w.WriteNumber("Entry", e.Value); break;
            case EstEdit e:
                w.WriteNumber("SetId", e.SetId); w.WriteNumber("Slot", e.EstType); Race(w, e.GenderRace); w.WriteNumber("Entry", e.SkeletonId); break;
            case GmpEdit e:
                w.WriteNumber("SetId", e.SetId); w.WriteStartObject("Entry"); w.WriteBoolean("Enabled", e.Enabled); w.WriteBoolean("Animated", e.Animated);
                w.WriteNumber("RotationA", e.RotationA); w.WriteNumber("RotationB", e.RotationB); w.WriteNumber("RotationC", e.RotationC);
                w.WriteNumber("UnknownA", e.UnknownA); w.WriteNumber("UnknownB", e.UnknownB); w.WriteEndObject(); break;
            case RspEdit e:
                w.WriteNumber("SubRace", e.SubRace); w.WriteNumber("Attribute", e.Attribute); w.WriteNumber("Entry", e.Value); break;
            default: throw new InvalidDataException("Unexpected TexTools metadata family.");
        }
        w.WriteEndObject(); w.WriteEndObject();
    }
    private static void Race(Utf8JsonWriter w, ushort code)
    {
        var baseRace = code / 100;
        var gender = (baseRace % 2 == 0 ? 2 : 1) + (code % 100 == 4 ? 2 : 0);
        var race = baseRace is 91 or 92 ? 0 : (baseRace + 1) / 2;
        w.WriteNumber("Gender", gender); w.WriteNumber("Race", race);
    }
}
