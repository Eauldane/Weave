using System.Text.Json;
using System.Text.Json.Nodes;

namespace Weave.Core.Import;

public static class ModAuthoring
{
    public static ImportedMod Create(ModImporter importer, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("A mod requires a name.");
        importer.CreateStorageDirectory();
        var id = Guid.NewGuid();
        var directory = Path.Combine(importer.StorageDirectory, id.ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "meta.json"), new JsonObject
            {
                ["FileVersion"] = 3, ["Name"] = name.Trim(), ["Author"] = "", ["Version"] = "1.0",
                ["Description"] = "", ["Website"] = ""
            }.ToJsonString());
            File.WriteAllText(Path.Combine(directory, "default_mod.json"), EmptyData().ToJsonString());
            return importer.ReadInstalledMod(new(id, directory) { ArchiveDirectory = directory });
        }
        catch { Directory.Delete(directory, true); throw; }
    }

    public static JsonObject EmptyData() => new() { ["Files"] = new JsonObject(), ["FileSwaps"] = new JsonObject(), ["Manipulations"] = new JsonArray() };

    public static string[] Documents(string directory) => Directory.EnumerateFiles(directory)
        .Where(p => Path.GetFileName(p).Equals("meta.json", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(p) == "default_mod.json" || Path.GetFileName(p).StartsWith("group_", StringComparison.Ordinal) && Path.GetExtension(p) == ".json")
        .Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray();

    public static string Read(string directory, string document)
    {
        var path = DocumentPath(directory, document);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    public static ImportedMod Save(string directory, Guid id, string document, string original, string contents)
    {
        var path = DocumentPath(directory, document);
        using (var json = JsonDocument.Parse(contents, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a JSON object.");
        if (Read(directory, document) != original) throw new IOException("The file changed on disk. Reload before saving.");
        var existed = File.Exists(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, true);
            try { return new PenumbraFolderReader(requireAssets: false).Read(directory, id); }
            catch
            {
                if (existed) { File.WriteAllText(temporary, original); File.Move(temporary, path, true); }
                else File.Delete(path);
                throw;
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string CopyAsset(string directory, string source)
    {
        var relative = "assets/" + Guid.NewGuid().ToString("N") + Path.GetExtension(source);
        var target = ImportPath.Child(directory, relative);
        ImportPath.RejectLinks(directory, target, allowMissing: true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target);
        return relative;
    }

    private static string DocumentPath(string directory, string document)
    {
        if (Path.GetFileName(document) != document || document != "meta.json" && document != "default_mod.json"
            && !(document.StartsWith("group_", StringComparison.Ordinal) && document.EndsWith(".json", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid mod document.");
        var path = ImportPath.Child(directory, document);
        ImportPath.RejectLinks(directory, path, allowMissing: true);
        return path;
    }
}
