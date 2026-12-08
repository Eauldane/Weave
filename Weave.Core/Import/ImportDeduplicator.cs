using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommonSync.Contracts;

namespace Weave.Core.Import;

internal static class ImportDeduplicator
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static bool Apply(ImportedMod mod, List<string> documents, ImportLimits limits, IProgress<ImportProgress>? progress, CancellationToken token)
    {
        var root = mod.Directory;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var excluded = new HashSet<string>(documents, pathComparer);
        excluded.UnionWith(mod.MissingFiles);
        var files = mod.Definition.ResourceFiles().Where(file => file.Kind == LocalRedirectKind.SourceFile).ToArray();
        excluded.UnionWith(files.Where(file => file.GamePath.StartsWith("ui/", StringComparison.Ordinal)).Select(file => file.Target));
        var candidates = files.Select(file => file.Target).Distinct(pathComparer).Where(path => !excluded.Contains(path))
            .Select(path =>
            {
                token.ThrowIfCancellationRequested();
                return new FileInfo(path);
            })
            .GroupBy(file => file.Length).Where(group => group.Count() > 1)
            .SelectMany(group => group).OrderBy(file => file.FullName.Length).ThenBy(file => file.FullName, StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0) return false;

        var duplicates = new Dictionary<string, string>(pathComparer);
        var originals = new Dictionary<(long Length, string Hash), List<string>>();
        var buffer = new byte[128 * 1024];
        var comparisonBuffer = new byte[buffer.Length];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var index = 0; index < candidates.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var file = candidates[index];
            progress?.Report(new("Deduplicating files", index, 0, file.Name) { TotalFiles = candidates.Length });
            using var input = file.OpenRead();
            int read;
            while ((read = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer.AsSpan(0, read));
            }
            var key = (file.Length, Convert.ToHexString(hash.GetHashAndReset()));
            if (!originals.TryGetValue(key, out var matches)) originals.Add(key, matches = []);
            var original = matches.FirstOrDefault(path => SameContents(input, path, buffer, comparisonBuffer, token));
            if (original is null) matches.Add(file.FullName);
            else duplicates.Add(file.FullName, Path.GetRelativePath(root, original).Replace('\\', '/'));
        }
        if (duplicates.Count == 0) return false;

        foreach (var path in documents)
        {
            token.ThrowIfCancellationRequested();
            using var document = ModJson.Read(path, limits);
            var data = JsonObject.Create(document.RootElement)!;
            var name = Path.GetFileName(path);
            var changed = false;
            if (name.Equals("meta.json", StringComparison.OrdinalIgnoreCase))
            {
                if (ModJson.Int(document.RootElement, "FileVersion", 1) < 4) continue;
                changed = Rewrite(data["DefaultData"] as JsonObject);
                if (data["Groups"] is JsonArray groups)
                    foreach (var (group, element) in groups.Zip(ModJson.Array(ModJson.Get(document.RootElement, "Groups"))))
                        if (group is JsonObject value) changed |= RewriteGroup(value, element);
            }
            else if (name.Equals("default_mod.json", StringComparison.OrdinalIgnoreCase)) changed = Rewrite(data);
            else changed = RewriteGroup(data, document.RootElement);
            if (changed) File.WriteAllText(path, data.ToJsonString(Json));
        }
        foreach (var path in duplicates.Keys)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(path);
        }
        return true;

        bool Rewrite(JsonObject? container)
        {
            if (container?["Files"] is not JsonObject redirects) return false;
            var changed = false;
            foreach (var (gamePath, value) in redirects.ToArray())
            {
                if (value is not JsonValue json || !json.TryGetValue<string>(out var target)) continue;
                if (!duplicates.TryGetValue(ImportPath.Child(root, target), out var replacement)) continue;
                redirects[gamePath] = replacement;
                changed = true;
            }
            return changed;
        }

        bool RewriteGroup(JsonObject group, JsonElement element)
        {
            var containers = PenumbraFolderReader.ReadGroupType(ModJson.Get(element, "Type")) switch
            {
                GroupType.Single or GroupType.Multi => group["Options"],
                GroupType.Combining => group["Containers"],
                _ => null,
            };
            var changed = false;
            if (containers is JsonArray array)
                foreach (var container in array.OfType<JsonObject>()) changed |= Rewrite(container);
            return changed;
        }
    }

    private static bool SameContents(Stream input, string path, byte[] buffer, byte[] comparisonBuffer, CancellationToken token)
    {
        input.Position = 0;
        using var other = File.OpenRead(path);
        long remaining = input.Length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(remaining, buffer.Length);
            input.ReadExactly(buffer.AsSpan(0, count));
            other.ReadExactly(comparisonBuffer.AsSpan(0, count));
            if (!buffer.AsSpan(0, count).SequenceEqual(comparisonBuffer.AsSpan(0, count))) return false;
            remaining -= count;
        }
        return true;
    }
}
