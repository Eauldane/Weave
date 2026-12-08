using System.Buffers.Binary;
using System.Collections.Immutable;
using CommonSync.Contracts;
using Weave.Core.Import;

namespace Weave.Core;

public sealed record GeneratedCollectionAsset(string GamePath, byte[] Data);
public sealed record CompiledCollectionAssets(NativeMetadataPlan Plan, ImmutableArray<GeneratedCollectionAsset> Files);

public static class CollectionAssetCompiler
{
    public static CompiledCollectionAssets Compile(EffectiveCollection collection, Func<string, byte[]?> readGameFile, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var metadata = MetadataCollectionCompiler.Compile(collection, readGameFile);
        var files = metadata.Files.Select(f => new GeneratedCollectionAsset(f.GamePath, f.Data)).ToImmutableArray().ToBuilder();
        var converted = new Dictionary<string, byte[]?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var file in collection.Files)
        {
            token.ThrowIfCancellationRequested();
            var path = ResourceRequestRouter.Normalize(file.GamePath);
            if (file.Kind != LocalRedirectKind.SourceFile || !path.EndsWith(".mdl", StringComparison.Ordinal)) continue;
            CanonicalCodec.ValidateResourcePath(path);
            if (!Path.IsPathFullyQualified(file.Target)) throw new InvalidDataException("Expected an absolute source path.");
            var source = Path.GetFullPath(file.Target);
            if (!converted.TryGetValue(source, out var bytes))
            {
                using var input = File.OpenRead(source); var header = new byte[4];
                if (input.Length >= 4) input.ReadExactly(header);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) is 5 or 0x01000005)
                {
                    using var output = new MemoryStream(); input.Position = 0; input.CopyTo(output);
                    token.ThrowIfCancellationRequested(); LegacyAssetRepair.ModelLods(output); LegacyModelConverter.Convert(output); bytes = output.ToArray();
                }
                converted.Add(source, bytes);
            }
            if (bytes is not null) files.Add(new(path, bytes));
        }
        token.ThrowIfCancellationRequested(); return new(metadata.Plan, files.ToImmutable());
    }
}
