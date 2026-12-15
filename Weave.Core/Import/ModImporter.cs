using System.Collections.Immutable;
using SharpCompress.Archives;
using SharpCompress.Readers;
using SharpCompress.Common;
using CommonSync.Contracts;

namespace Weave.Core.Import;

public sealed class ModImporter
{
    private const string InstallMarker = ".weave-install";
    private readonly string defaultRoot;
    private readonly ImportLimits limits;
    private readonly PenumbraFolderReader reader;

    public ModImporter(string libraryDirectory, ImportLimits? limits = null, string? storageDirectory = null)
    {
        defaultRoot = Path.GetFullPath(Path.Combine(libraryDirectory, "mods"));
        StorageDirectory = storageDirectory is null ? defaultRoot : Path.TrimEndingDirectorySeparator(Path.GetFullPath(storageDirectory));
        this.limits = limits ?? new(); reader = new(this.limits, requireAssets: false);
        if (storageDirectory is null) Directory.CreateDirectory(defaultRoot);
    }

    public string StorageDirectory { get; }

    public void CreateStorageDirectory()
    {
        RejectLinkedDirectories(StorageDirectory, allowMissing: true);
        Directory.CreateDirectory(StorageDirectory);
    }

    public string? GetArchiveDirectory(ModReference reference)
    {
        if (reference.ArchiveDirectory is { } stored)
            return IsArchiveDirectory(stored, reference.Directory) ? stored : null;
        var legacy = Path.Combine(defaultRoot, reference.Id.ToString("N"));
        return IsArchiveDirectory(legacy, reference.Directory) ? legacy : null;
    }

    internal static bool IsArchiveDirectory(string archive, string modDirectory)
        => Path.IsPathFullyQualified(archive) && Path.IsPathFullyQualified(modDirectory)
           && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(archive)) is not null
           && ContainsDirectoryPath(archive, modDirectory);

    private static bool IsOwnedInstall(string directory, Guid id)
    {
        if (Guid.TryParseExact(Path.GetFileName(directory), "N", out var legacyId) && legacyId != Guid.Empty)
            return true;
        if (!Directory.Exists(directory)) return !File.Exists(directory);
        var marker = Path.Combine(directory, InstallMarker);
        var file = new FileInfo(marker);
        if (!file.Exists || file.Length != 32 || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return Guid.TryParseExact(File.ReadAllText(marker), "N", out var owner) && owner == id;
    }

    public static bool ContainsDirectoryPath(string directory, string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return path.Equals(full, ImportPath.Comparison)
            || path.StartsWith(full + Path.DirectorySeparatorChar, ImportPath.Comparison);
    }

    public static string GetUninstallDirectory(ModReference reference)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(reference.ArchiveDirectory
            ?? throw new InvalidDataException("Mod has no installation folder.")));

    internal static bool IsValidUninstallReference(ModReference reference)
        => reference.Id != Guid.Empty && reference.ArchiveDirectory is { } archive && IsArchiveDirectory(archive, reference.Directory);

    public void ValidateUninstallTarget(ModReference reference)
    {
        if (!IsValidUninstallReference(reference)) throw new InvalidDataException("Invalid mod folder.");
        var directory = GetUninstallDirectory(reference);
        if (ContainsDirectoryPath(directory, Path.GetDirectoryName(defaultRoot)!)
            || ContainsDirectoryPath(directory, StorageDirectory))
            throw new InvalidOperationException("The folder contains Weave's library or mod storage.");
        RejectLinkedDirectories(directory, allowMissing: true);
        if (!IsOwnedInstall(directory, reference.Id)) throw new InvalidDataException("Invalid mod folder ownership.");
    }

    public void DeleteUninstalledMod(ModReference reference)
    {
        ValidateUninstallTarget(reference);
        var directory = GetUninstallDirectory(reference);
        try { Directory.Delete(directory, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    private static void RejectLinkedDirectories(string directory, bool allowMissing)
    {
        for (string? path = directory; path is not null; path = Path.GetDirectoryName(path))
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Linked directory: {path}");
            }
            catch (FileNotFoundException) when (allowMissing) { }
            catch (DirectoryNotFoundException) when (allowMissing) { }
        }
    }

    public ImportedMod ReadInstalledMod(ModReference reference)
    {
        var archive = GetArchiveDirectory(reference) ?? throw new InvalidDataException("Mod has no installation folder.");
        RejectLinkedDirectories(reference.Directory, allowMissing: false);
        if (!IsOwnedInstall(archive, reference.Id)) throw new InvalidDataException("Invalid mod folder ownership.");
        return reader.Read(reference.Directory, reference.Id) with { ArchiveDirectory = archive };
    }

    public ImportedMod InstallFolder(string source, Guid? assignedId = null, IProgress<ImportProgress>? progress = null,
        CancellationToken token = default, bool deduplicate = true)
    {
        token.ThrowIfCancellationRequested();
        if (assignedId == Guid.Empty) throw new ArgumentException("Mod identity is empty.", nameof(assignedId));
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        if (Path.GetDirectoryName(source) is null || ContainsDirectoryPath(source, StorageDirectory))
            throw new InvalidDataException("The source folder contains Weave's mod storage.");
        RejectLinkedDirectories(source, allowMissing: false);
        CreateStorageDirectory();
        var packageId = Guid.NewGuid();
        var staging = ImportPath.Child(StorageDirectory, ".import-" + packageId.ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            progress?.Report(new("Scanning folder", 0, 0, string.Empty));
            var directories = new Stack<string>();
            directories.Push(source);
            var files = new List<string>();
            var count = 0;
            while (directories.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > limits.MaxFiles) throw new InvalidDataException("Folder exceeds the entry-count limit.");
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"Linked mod entry: {entry}");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        Directory.CreateDirectory(ImportPath.Child(staging, Path.GetRelativePath(source, entry)));
                        directories.Push(entry);
                    }
                    else files.Add(entry);
                }
            }

            long total = 0;
            var buffer = new byte[128 * 1024];
            for (var index = 0; index < files.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var entry = files[index];
                var relative = Path.GetRelativePath(source, entry);
                progress?.Report(new("Copying mod files", index, total, relative) { TotalFiles = files.Count });
                ImportPath.RejectLinks(source, entry);
                var target = ImportPath.Child(staging, relative);
                using var input = File.OpenRead(entry);
                if (input.Length > limits.MaxAssetBytes || input.Length > limits.MaxExpandedBytes - total)
                    throw new InvalidDataException("Folder exceeds the import size limit.");
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long copied = 0;
                int read;
                while ((read = input.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    copied += read;
                    total += read;
                    if (copied > limits.MaxAssetBytes || total > limits.MaxExpandedBytes)
                        throw new InvalidDataException("Folder exceeds the import size limit.");
                    output.Write(buffer, 0, read);
                }
            }

            return FinishImport(reader, staging, assignedId ?? packageId, deduplicate, progress, token);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public async Task<ImportedMod> ImportArchiveAsync(string archivePath, IProgress<ImportProgress>? progress = null,
        string? password = null, CancellationToken cancellationToken = default, Guid? assignedId = null, bool deduplicate = true)
    {
        if (assignedId == Guid.Empty) throw new ArgumentException("Mod identity is empty.", nameof(assignedId));
        CreateStorageDirectory();
        var ownedRoot = StorageDirectory;
        var importId = Guid.NewGuid(); var id = assignedId ?? importId;
        var staging = ImportPath.Child(ownedRoot, ".import-" + importId.ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var expandedBytes = await ExtractAsync(archivePath, staging, password, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new("Reading archive", 0, 0, string.Empty));
            var root = FindModRoot(staging);
            if (root is not null) return FinishImport(reader, root, id, deduplicate, progress, cancellationToken);
            var converted = new TexToolsConverter(limits).Convert(staging, id, Path.GetFileNameWithoutExtension(archivePath),
                limits.MaxExpandedBytes - expandedBytes, progress, cancellationToken);
            return FinishImport(new PenumbraFolderReader(limits), converted, id, deduplicate, progress, cancellationToken);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                ImportPath.EnsureInside(ownedRoot, staging);
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private ImportedMod FinishImport(PenumbraFolderReader folderReader, string directory, Guid id, bool deduplicate,
        IProgress<ImportProgress>? progress, CancellationToken token)
    {
        progress?.Report(new("Reading mod", 0, 0, string.Empty));
        var documents = deduplicate ? new List<string>() : null;
        var mod = folderReader.Read(directory, id, documents);
        progress?.Report(new("Repairing assets", 0, 0, string.Empty));
        RepairAssets(mod, token);
        if (documents is not null && ImportDeduplicator.Apply(mod, documents, limits, progress, token))
        {
            var reread = folderReader.Read(directory, id);
            if (reread.MissingFiles.Except(mod.MissingFiles, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Any())
                throw new InvalidDataException("Deduplication left a missing mod asset.");
            mod = reread;
        }

        progress?.Report(new("Installing mod", 0, 0, mod.Definition.Name));
        var marker = ImportPath.Child(directory, InstallMarker);
        if (mod.Definition.ResourceFiles().Any(file => file.Kind == LocalRedirectKind.SourceFile && file.Target.Equals(marker, ImportPath.Comparison)))
            throw new InvalidDataException("A mod asset uses the reserved installation marker path.");
        File.WriteAllText(marker, id.ToString("N"));
        var name = InstallFolderName(mod.Definition.Name);
        for (var suffix = 1; ; suffix++)
        {
            token.ThrowIfCancellationRequested();
            var destination = ImportPath.Child(StorageDirectory, suffix == 1 ? name : $"{name} ({suffix})");
            if (Path.Exists(destination)) continue;
            var installed = Relocate(mod, destination) with { ArchiveDirectory = destination };
            try { Directory.Move(directory, destination); }
            catch (IOException) when (Path.Exists(destination)) { continue; }
            return installed;
        }
    }

    private static string InstallFolderName(string name)
    {
        const string invalid = "<>:\"/\\|?*";
        name = string.Concat(name.Trim().Select(character => char.IsControl(character) || invalid.Contains(character) ? '_' : character));
        if (name.Length > 180)
            name = name[..(char.IsHighSurrogate(name[179]) ? 179 : 180)];
        name = name.TrimEnd('.', ' ');
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (name.Length == 0) return "_";
        if (name.StartsWith(".import-", StringComparison.OrdinalIgnoreCase) || Guid.TryParseExact(name, "N", out _)
            || stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(stem[3]))
            return "_" + name;
        return name;
    }

    private static void RepairAssets(ImportedMod mod, CancellationToken token)
    {
        var files = mod.Definition.ResourceFiles();
        var missing = mod.MissingFiles.ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var seen = new HashSet<(string Path, string Extension)>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(file.GamePath);
            if (file.Kind != LocalRedirectKind.SourceFile || extension is not (".tex" or ".mdl") || missing.Contains(file.Target) || !seen.Add((file.Target, extension))) continue;
            ImportPath.EnsureInside(mod.Directory, file.Target);
            using var stream = new FileStream(file.Target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (extension == ".tex") LegacyAssetRepair.Texture(stream);
            else { LegacyAssetRepair.ModelLods(stream); LegacyModelConverter.Convert(stream); }
        }
    }

    private async Task<long> ExtractAsync(string path, string staging, string? password, IProgress<ImportProgress>? progress, CancellationToken token)
    {
        progress?.Report(new("Reading archive", 0, 0, string.Empty));
        using var source = File.OpenRead(path);
        var options = new ReaderOptions { Password = password, LeaveStreamOpen = true };
        using var archive = ArchiveFactory.OpenArchive(source, options);
        var totalFiles = progress is null ? 0 : archive.Entries.Take(limits.MaxFiles).Count(entry => !entry.IsDirectory);
        using var entries = OpenEntries(archive, source, options);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var count = 0; var extracted = 0; long total = 0;
        var buffer = new byte[128 * 1024];
        while (entries.MoveToNextEntry())
        {
            token.ThrowIfCancellationRequested();
            var entry = entries.Entry;
            if (++count > limits.MaxFiles) throw new InvalidDataException("Archive exceeds the entry-count limit.");
            if (!string.IsNullOrEmpty(entry.LinkTarget)) throw new InvalidDataException("Archive symbolic links are not imported.");
            if (entry.IsDirectory) continue;
            var target = ImportPath.Child(staging, entry.Key ?? throw new InvalidDataException("Archive entry name is absent."));
            if (!seen.Add(target)) throw new InvalidDataException("Duplicate archive entry.");
            var maxFileBytes = Path.GetFileName(target).Equals("TTMPD.mpd", StringComparison.OrdinalIgnoreCase) ? limits.MaxExpandedBytes : limits.MaxAssetBytes;
            if (entry.Size > maxFileBytes) throw new InvalidDataException("Archive asset exceeds the size limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            progress?.Report(new("Extracting", extracted, total, entry.Key!) { TotalFiles = totalFiles });
            using var input = entries.OpenEntryStream();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.Asynchronous);
            long fileBytes = 0; int read;
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                fileBytes = checked(fileBytes + read); total = checked(total + read);
                if (fileBytes > maxFileBytes || total > limits.MaxExpandedBytes) throw new InvalidDataException("Archive exceeds the expanded-size limit.");
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            extracted++;
        }
        return total;
    }

    private static IReader OpenEntries(IArchive archive, Stream source, ReaderOptions options)
    {
        if (archive.IsSolid || archive.Type == ArchiveType.SevenZip) return archive.ExtractAllEntries();
        source.Position = 0;
        return ReaderFactory.OpenReader(source, options);
    }

    private static string? FindModRoot(string staging)
    {
        var direct = Directory.EnumerateFiles(staging).FirstOrDefault(p => Path.GetFileName(p).Equals("meta.json", StringComparison.OrdinalIgnoreCase));
        if (direct is not null) return staging;
        var metas = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p).Equals("meta.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (metas.Length == 1) return Path.GetDirectoryName(metas[0])!;
        if (Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any(p => Path.GetFileName(p).Equals("TTMPL.mpl", StringComparison.OrdinalIgnoreCase)))
            return null;
        throw new InvalidDataException("An archive requires one Penumbra mod directory.");
    }

    private static ImportedMod Relocate(ImportedMod mod, string destination)
    {
        ModData Data(ModData data) => data with
        {
            Files = data.Files.Select(file => file.Kind == LocalRedirectKind.SourceFile
                ? file with { Target = ImportPath.Child(destination, Path.GetRelativePath(mod.Directory, file.Target)) } : file).ToImmutableArray(),
        };
        var definition = mod.Definition with
        {
            Default = Data(mod.Definition.Default),
            Groups = mod.Definition.Groups.Select(g => g with
            {
                Options = g.Options.Select(o => o with { Data = Data(o.Data) }).ToImmutableArray(),
                Combinations = g.Combinations.Select(Data).ToImmutableArray(),
            }).ToImmutableArray(),
        };
        return mod with
        {
            Directory = destination,
            Definition = definition,
            MissingFiles = mod.MissingFiles.Select(path => ImportPath.Child(destination, Path.GetRelativePath(mod.Directory, path))).ToImmutableArray(),
        };
    }
}
