using System.Collections.Immutable;

namespace Weave.Core.Import;

public sealed record ImportLimits(int MaxFiles = 200000, long MaxExpandedBytes = 64L * 1024 * 1024 * 1024,
    long MaxAssetBytes = 2L * 1024 * 1024 * 1024, int MaxJsonBytes = 64 * 1024 * 1024);
public sealed record ModInfo(string Author, string Version, string Description, string Website);
public sealed record ImportedMod(Guid Id, string Directory, ModDefinition Definition, ModInfo Info)
{
    public string? ArchiveDirectory { get; init; }
    public ImmutableArray<string> MissingFiles { get; init; } = [];
}
public sealed record ImportProgress(string Stage, int Files, long Bytes, string CurrentFile)
{
    public int? TotalFiles { get; init; }
}
