using Blake3;
using CommonSync.Contracts;
using Weave.Core.Import;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Weave.Core;

public sealed record ModTextureCandidate(string Mod, string RelativePath, string Path, string Hash,
    uint Width, uint Height, long Savings, string Role, string? SkipReason = null);

public static class ModTextureEdit
{
    public static HashSet<string> Eligible(IEnumerable<ImportedMod> mods, IEnumerable<string> selected, CancellationToken token = default)
        => TextureFiles(mods, selected.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase), token)
            .Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, (ImportedMod Mod, string Role)> TextureFiles(IEnumerable<ImportedMod> mods,
        HashSet<string>? requested, CancellationToken token)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, (ImportedMod Mod, string Role)>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods)
        {
            foreach (var file in mod.Definition.ResourceFiles())
            {
                token.ThrowIfCancellationRequested();
                if (file.Kind != LocalRedirectKind.SourceFile || !file.Target.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) continue;
                var path = Path.GetFullPath(file.Target);
                if ((requested != null && !requested.Contains(path)) || excluded.Contains(path)) continue;
                var existing = files.TryGetValue(path, out var previous);
                if ((!existing || previous.Mod.Id != mod.Id) && !IsRegularFile(mod.Directory, path))
                {
                    excluded.Add(path);
                    files.Remove(path);
                    continue;
                }
                var role = Bc7Texture.IsColour(file.GamePath) ? "Colour" : TextureRole(file.GamePath);
                files[path] = (mod, existing && previous.Role != role ? "Mixed" : role);
            }
        }
        return files;
    }

    private static string TextureRole(string gamePath)
    {
        var tags = Path.GetFileNameWithoutExtension(gamePath).ToLowerInvariant().Split('_');
        return tags switch
        {
            [.., "norm" or "n"] or [.., "norm" or "n", _] => "Normal map",
            [.., "mask" or "m"] or [.., "mask" or "m", _] => "Mask",
            [.., "id"] or [.., "id", _] => "ID map",
            [.., "s"] => "Specular",
            _ => "Other role",
        };
    }

    public static ModTextureCandidate[] Scan(IEnumerable<ImportedMod> mods, Func<string, bool> renderOnly, CancellationToken token,
        bool includeSkipped = false)
    {
        var candidates = new List<ModTextureCandidate>();
        var buffer = new byte[128 * 1024];
        foreach (var (path, entry) in TextureFiles(mods, null, token))
        {
            token.ThrowIfCancellationRequested();
            if (renderOnly(path)) continue;
            var mod = entry.Mod;
            try
            {
                using var input = File.OpenRead(path);
                var header = buffer.AsSpan(0, Bc7Texture.HeaderSize);
                if (input.Length < header.Length) continue;
                input.ReadExactly(header);
                if (!Bc7Texture.IsUncompressed(ReadUInt32LittleEndian(header[4..]))) continue;
                var width = ReadUInt16LittleEndian(header[8..]);
                var height = ReadUInt16LittleEndian(header[10..]);
                void Skip(string reason)
                {
                    if (includeSkipped)
                        candidates.Add(new(mod.Definition.Name, Path.GetRelativePath(mod.Directory, path), path,
                            string.Empty, width, height, 0, entry.Role, reason));
                }
                if (!Bc7Texture.TryLayout(header, input.Length, false, out var source, out var padding))
                {
                    Skip("Size or mips");
                    continue;
                }
                var compressed = source with { Format = 0x6432 };
                var savings = source.BytesBefore(source.Mips) - compressed.BytesBefore(source.Mips);
                using var hasher = Hasher.New();
                hasher.Update(header);
                var remaining = input.Length - input.Position - padding;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var read = (int)Math.Min(remaining, buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0, read));
                    hasher.Update(buffer.AsSpan(0, read));
                    remaining -= read;
                }
                var hash = Bc7Texture.FinishHash(input, hasher, padding);
                if (hash == null) { Skip("Extra data"); continue; }
                candidates.Add(new(mod.Definition.Name, Path.GetRelativePath(mod.Directory, path), path,
                    hash, source.Width, source.Height, savings, entry.Role));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return candidates.OrderByDescending(c => c.Savings).ThenBy(c => c.Mod).ThenBy(c => c.RelativePath).ToArray();
    }

    private static bool IsRegularFile(string root, string path)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(directory, StringComparison.OrdinalIgnoreCase) || path.AsSpan(directory.Length).Contains(':')
            || !File.Exists(path)) return false;
        try
        {
            for (string? part = path; part != null; part = Path.GetDirectoryName(part))
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    public static bool ConvertFile(string path, string hash, Func<byte[], byte[]?> encode, CancellationToken token)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        var backup = path + $".{Guid.NewGuid():N}.bak";
        try
        {
            using (var input = File.OpenRead(path))
            {
                var source = Bc7Texture.Read(input, hash, false, token);
                if (source == null || encode(source) is not { } output) return false;
                if (!Bc7Texture.Matches(source, output)) return false;
                token.ThrowIfCancellationRequested();
                Bc7Texture.WriteVerified(temporary, output);
            }
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, path, backup);
            return true;
        }
        finally { File.Delete(temporary); }
    }
}
