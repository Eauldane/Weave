using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class AppearanceProviderManifest
{
    public const string Prefix = "Weave.Appearance.CommonSync";
    public static ProviderManifest Create(string version) => new(1, 0, Prefix, version, [1], 0,
        [new("appearance", [1, 2, 3, 4, 5], true, "appearance")],
        [Module(1, 2), Module(2, 5), Module(3, 5), Module(4, 13), Module(5, 4)]);
    private static ProviderModule Module(ushort id, int count)
        => new(id, [new(1, 0, 0)], new(1, 0), true, true, true, [0, 1, 2, 3, 4], true, Enumerable.Range(1, count).Select(i => (ushort)i).ToImmutableArray());
}
