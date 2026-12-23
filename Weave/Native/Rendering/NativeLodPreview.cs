namespace Weave;

internal sealed class NativeLodPreview(NativeLodPrototype lods, NativeLodPrototype.LoadedModel? load, byte level) : IDisposable
{
    internal volatile byte Level = level;
    internal bool Active => load != null && load == lods.CurrentLoad && lods.Enabled && Level != 0;
    internal bool Matches(nint handle) => load?.Handle == handle && Active;

    public void Dispose()
    {
        Level = 0;
        lods.Distances.EndPreview(this);
    }
}
