using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record PreparedResourceFiles(ImmutableArray<LocalRedirect> Files, string? Directory);

public sealed class ResourceSnapshotStorage(string rootDirectory)
{
    private readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));

    public PreparedResourceFiles Prepare(EffectiveCollection collection, CompiledCollectionAssets compiled, bool ownSources, CancellationToken token = default)
    {
        string? directory = null;
        string DirectoryPath() => directory ??= Path.Combine(root, Guid.NewGuid().ToString("N"));
        var files = ImmutableArray.CreateBuilder<LocalRedirect>();
        var generated = compiled.Files.Select(f => ResourceRequestRouter.Normalize(f.GamePath)).ToHashSet(StringComparer.Ordinal);
        var copies = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        byte[]? buffer = null;
        try
        {
            foreach (var file in collection.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = ResourceRequestRouter.Normalize(file.GamePath); CanonicalCodec.ValidateResourcePath(path);
                if (generated.Contains(path)) continue;
                var prepared = file with { GamePath = path };
                if (ownSources && file.Kind == LocalRedirectKind.SourceFile)
                {
                    if (!Path.IsPathFullyQualified(file.Target)) throw new InvalidDataException("Expected an absolute source path.");
                    var source = Path.GetFullPath(file.Target);
                    if (!copies.TryGetValue(source, out var target))
                    {
                        target = Path.Combine(DirectoryPath(), "sources", copies.Count.ToString("x"));
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        buffer ??= new byte[128 * 1024]; int read;
                        while ((read = input.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); output.Write(buffer, 0, read); }
                        copies.Add(source, target);
                    }
                    prepared = prepared with { Target = target };
                }
                files.Add(prepared);
            }
            foreach (var file in compiled.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = ResourceRequestRouter.Normalize(file.GamePath); CanonicalCodec.ValidateResourcePath(path);
                var target = Path.Combine(DirectoryPath(), "generated", path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, file.Data);
                files.Add(new(path, LocalRedirectKind.SourceFile, target));
            }
            token.ThrowIfCancellationRequested(); return new(files.ToImmutable(), directory);
        }
        catch { if (directory is not null) Delete(directory); throw; }
    }

    public void Delete(string directory)
    {
        var target = Path.GetFullPath(directory);
        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Generated resource path is outside the owned directory.");
        if (Directory.Exists(target)) Directory.Delete(target, true);
    }
}
