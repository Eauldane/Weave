using System.Collections.Immutable;
using System.Text.Json;

namespace Weave.Appearance.Core;

public sealed record GlamourerLibraryImport(ImmutableArray<SavedDesign> Designs, int Skipped, ImmutableArray<string> Warnings);

public static class GlamourerLibraryImporter
{
    public static GlamourerLibraryImport Read(string directory, ImmutableArray<SavedDesign> existing, CancellationToken cancellationToken = default)
    {
        var path = Path.GetFullPath(directory);
        if (Directory.Exists(Path.Combine(path, "designs"))) path = Path.Combine(path, "designs");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("Glamourer design folder was not found.");
        var ids = existing.Where(design => design.SourceId.HasValue).Select(design => design.SourceId!.Value).ToHashSet();
        var designs = ImmutableArray.CreateBuilder<SavedDesign>();
        var warnings = ImmutableArray.CreateBuilder<string>();
        var skipped = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var stream = File.OpenRead(file);
                if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("File exceeds the document limit.");
                var bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
                var imported = AppearanceImport.Read(bytes, Path.GetFileNameWithoutExtension(file));
                if (imported.SourceId is { } source && ids.Contains(source)) { skipped++; continue; }
                var design = imported.Save();
                _ = design.Read();
                designs.Add(design);
                if (design.SourceId is { } id) ids.Add(id);
                warnings.AddRange(imported.Warnings.Select(warning => $"{Path.GetFileName(file)}: {warning}"));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or FormatException
                or InvalidOperationException or ArgumentException or OverflowException or NotSupportedException)
            {
                warnings.Add($"{Path.GetFileName(file)}: {error.Message}");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(designs.ToImmutable(), skipped, warnings.ToImmutable());
    }
}
