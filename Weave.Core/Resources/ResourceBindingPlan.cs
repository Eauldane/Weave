using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record ResourceBindingPlan(ulong RequestId, ulong ResolutionGeneration, uint Role, ImmutableArray<byte> Identity,
    ImmutableArray<ResolvedFile> ResolvedFiles, EffectiveCollection Collection)
{
    public static ResourceBindingPlan Create(LocalResourceBinding binding)
    {
        _ = ProviderCodec.Encode(binding);
        var document = CanonicalCodec.DecodeDocument(binding.Document.AsMemory());
        var identity = DomainIdentity(document);
        var actor = document.Actors[0];
        var resources = (ResourcesBody)actor.Modules.Single(m => m.Id == ModuleId.Resources).Body;
        var metadata = (MetadataBody)actor.Modules.Single(m => m.Id == ModuleId.Metadata).Body;
        var resolved = binding.Files.ToDictionary(f => f.Hash, f => f.AbsoluteLocalPath);
        var files = ImmutableArray.CreateBuilder<LocalRedirect>();
        foreach (var resource in resources.Bindings)
        {
            var (kind, target) = resource.Target switch
            {
                ContentTarget content => (LocalRedirectKind.SourceFile, resolved[content.Hash]),
                SwapTarget swap => (LocalRedirectKind.GamePathSwap, swap.GamePath),
                _ => throw new InvalidDataException("Resource target is unavailable."),
            };
            files.Add(new(resource.GamePath, kind, target));
        }
        return new(binding.RequestId, binding.ResolutionGeneration, actor.Role, identity, binding.Files,
            new(files.OrderBy(f => f.GamePath, StringComparer.Ordinal).ToImmutableArray(), metadata, []));
    }
    public static ImmutableArray<byte> DomainIdentity(CssDocument document)
    {
        ProviderDomainDocument.Require(document, [ModuleId.Resources, ModuleId.Metadata]);
        return CanonicalCodec.EncodeDocument(document, false).ToImmutableArray();
    }
    public bool Matches(LocalApply apply) => Identity.AsSpan().SequenceEqual(DomainIdentity(CanonicalCodec.DecodeDocument(apply.Document.AsMemory())).AsSpan());
    public void CheckFiles()
    {
        foreach (var file in ResolvedFiles)
        {
            using var stream = new FileStream(file.AbsoluteLocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
    }
}
