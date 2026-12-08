using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Core;

public static class WeaveProviderManifest
{
    public const string Prefix = "Weave.CommonSync";
    public static ProviderManifest Create(string version) => new(1, 0, Prefix, version, [1], 1,
        [new("resources", [6, 7], true, "resources")],
        [Module(6, [1, 2]), Module(7, Enumerable.Range(1, 10).Select(i => (ushort)i).ToImmutableArray())]);
    private static ProviderModule Module(ushort id, ImmutableArray<ushort> features)
        => new(id, [new(1, 0, 0)], new(1, 0), true, true, true, [0, 1, 2, 3, 4], true, features);
}
