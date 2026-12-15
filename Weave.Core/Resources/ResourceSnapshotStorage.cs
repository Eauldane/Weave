using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record PreparedResourceFiles(ImmutableArray<LocalRedirect> Files, string? Directory);

public sealed class ResourceSnapshotStorage(string rootDirectory)
{
    private readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));

    public PreparedResourceFiles Prepare(EffectiveCollection collection, CompiledCollectionAssets compiled, CancellationToken token = default)
    {
        string? directory = null;
        string DirectoryPath() => directory ??= Path.Combine(root, Guid.NewGuid().ToString("N"));
        var files = ImmutableArray.CreateBuilder<LocalRedirect>();
        var generated = compiled.Files.Select(f => ResourceRequestRouter.Normalize(f.GamePath)).ToHashSet(StringComparer.Ordinal);
        try
        {
            foreach (var file in collection.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = ResourceRequestRouter.Normalize(file.GamePath); CanonicalCodec.ValidateResourcePath(path);
                if (generated.Contains(path)) continue;
                if (file.Kind == LocalRedirectKind.SourceFile && path.EndsWith(".pap", StringComparison.Ordinal))
                {
                    var target = Path.Combine(DirectoryPath(), "pap", path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file.Target, target);
                    files.Add(new(path, file.Kind, target));
                }
                else files.Add(file with { GamePath = path });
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
