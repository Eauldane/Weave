namespace Weave.Core.Import;

internal static class ImportPath
{
    internal static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static string Child(string root, string relative)
    {
        relative = relative.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':') || relative.Contains('\0'))
            throw new InvalidDataException("A mod path must be relative to its directory.");
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        EnsureInside(root, full); return full;
    }
    internal static void EnsureInside(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        path = Path.GetFullPath(path);
        if (!path.StartsWith(root, Comparison)) throw new InvalidDataException("A mod path escapes its directory.");
    }
    internal static void RejectLinks(string root, string file, bool allowMissing = false)
    {
        var current = Path.GetFullPath(file); var boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        EnsureInside(root, current);
        while (!current.Equals(boundary, Comparison))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Symbolic links inside mod directories are not imported.");
            }
            catch (FileNotFoundException) when (allowMissing) { }
            catch (DirectoryNotFoundException) when (allowMissing) { }
            current = Path.GetDirectoryName(current)!;
        }
    }
}
