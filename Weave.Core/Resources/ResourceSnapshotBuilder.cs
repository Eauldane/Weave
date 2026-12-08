using System.Collections.Immutable;
using Blake3;
using CommonSync.Contracts;

namespace Weave.Core;

public static class ResourceSnapshotBuilder
{
    public static async Task<CssDocument> CreateAsync(EffectiveCollection collection, uint role = 0, CancellationToken cancellationToken = default)
    {
        _ = CanonicalCodec.EncodeBody(collection.Metadata);
        var hashes = new Dictionary<string, ContentHash>(StringComparer.Ordinal);
        var bindings = ImmutableArray.CreateBuilder<ResourceBinding>(collection.Files.Length);
        foreach (var redirect in collection.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (redirect.Kind)
            {
                case LocalRedirectKind.SourceFile:
                    if (!Path.IsPathFullyQualified(redirect.Target)) throw new InvalidDataException("Expected an absolute local file path.");
                    if (!hashes.TryGetValue(redirect.Target, out var hash))
                    {
                        await using var stream = new FileStream(redirect.Target, FileMode.Open, FileAccess.Read, FileShare.Read,
                            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        using var hasher = Hasher.New();
                        var buffer = new byte[128 * 1024];
                        int read;
                        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                            hasher.Update(buffer.AsSpan(0, read));
                        hash = new(hasher.Finalize().AsSpan()); hashes.Add(redirect.Target, hash);
                    }
                    bindings.Add(new(redirect.GamePath, new ContentTarget(hash)));
                    break;
                case LocalRedirectKind.GamePathSwap:
                    bindings.Add(new(redirect.GamePath, new SwapTarget(redirect.Target))); break;
                default: throw new InvalidDataException("Unknown local redirect kind.");
            }
        }
        var document = new CssDocument(1, [new(role, [new(new ResourcesBody(bindings.MoveToImmutable())), new(collection.Metadata)])]);
        _ = CanonicalCodec.EncodeDocument(document);
        return document;
    }
}
