namespace Weave.Core;

public readonly record struct MeshRange(nint Resource, ushort Mesh, uint Vertices, uint Start, uint Indices, uint Pass);
public readonly record struct MeshObservation(MeshRange Range, nint Model, nint Material, nint Skeleton,
    uint Attributes, uint Shapes, byte Instances, ulong Source = 0);
public readonly record struct TextureObservation(nint Texture, uint Width, uint Height, uint Format, byte Mips, ulong Source);

public sealed record RenderProfile(int MeshCalls, long Indices, int InstancedCalls, int Models, int ModelResources,
    int RepeatedRanges, int MatchingState, int Materials, int Textures, int LargeTextures, int DuplicateTextures,
    int Dropped, int Unmatched, int CachedModels, int DuplicateModels, int CachedTextures);

// IDs are opaque, only use for ocmparisons within samples
public sealed class RenderSampleBuffer(int capacity = 32768)
{
    internal readonly MeshObservation[] Meshes = new MeshObservation[capacity];
    internal readonly TextureObservation[] Textures = new TextureObservation[capacity];
    internal readonly nint[] Materials = new nint[8192];
    internal readonly RenderTotals Totals = new();
}

public sealed class RenderSample(RenderSampleBuffer buffer)
{
    private int writers, meshes, textures, dropped, unmatched;

    public bool TryEnter()
    {
        int current;
        do
        {
            current = Volatile.Read(ref writers);
            if (current < 0) return false;
        } while (Interlocked.CompareExchange(ref writers, current + 1, current) != current);
        return true;
    }

    public void Exit() => Interlocked.Decrement(ref writers);
    public void Seal() => Interlocked.Or(ref writers, int.MinValue);
    public bool Ready => Volatile.Read(ref writers) == int.MinValue;
    public void Miss() => Interlocked.Increment(ref unmatched);
    
    public bool Record(MeshObservation mesh)
    {
        var index = Interlocked.Increment(ref meshes) - 1;
        if ((uint)index >= buffer.Meshes.Length) { Interlocked.Increment(ref dropped); return false; }
        buffer.Meshes[index] = mesh;
        if (mesh.Material == 0) { Miss(); return false; }
        var slot = (int)((mesh.Material >> 4) & (buffer.Materials.Length - 1));
        return Interlocked.Exchange(ref buffer.Materials[slot], mesh.Material) != mesh.Material;
    }

    public void RecordTexture(TextureObservation texture)
    {
        var index = Interlocked.Increment(ref textures) - 1;
        if ((uint)index < buffer.Textures.Length) buffer.Textures[index] = texture;
        else Interlocked.Increment(ref dropped);
    }

    public RenderProfile Summarize()
    {
        if (!Ready) throw new InvalidOperationException("Render sample is still being written.");
        Array.Clear(buffer.Materials);
        return buffer.Totals.Count(buffer.Meshes.AsSpan(0, Math.Min(meshes, buffer.Meshes.Length)),
            buffer.Textures.AsSpan(0, Math.Min(textures, buffer.Textures.Length)), dropped, unmatched);
    }
}

internal sealed class RenderTotals
{
    private readonly HashSet<nint> models = [], resources = [], materials = [], ids = [];
    private readonly HashSet<MeshRange> ranges = [];
    private readonly HashSet<(MeshRange, nint)> perModel = [];
    private readonly HashSet<(MeshRange, nint, nint, uint, uint)> states = [];
    private readonly HashSet<MeshObservation> perState = [];
    private readonly HashSet<ulong> modelSources = [];
    private readonly HashSet<TextureObservation> textureSources = [];

    internal RenderProfile Count(ReadOnlySpan<MeshObservation> meshes, ReadOnlySpan<TextureObservation> textures, int dropped, int unmatched)
    {
        models.Clear(); resources.Clear(); materials.Clear(); ids.Clear();
        ranges.Clear(); perModel.Clear(); states.Clear(); perState.Clear();
        modelSources.Clear(); textureSources.Clear();
        long indices = 0;
        int instanced = 0, repeated = 0, matching = 0, cachedModels = 0;
        foreach (var mesh in meshes)
        {
            models.Add(mesh.Model);
            if (resources.Add(mesh.Range.Resource) && mesh.Source != 0)
            {
                ++cachedModels;
                modelSources.Add(mesh.Source);
            }
            indices += (long)mesh.Range.Indices * Math.Max(1, (int)mesh.Instances);
            if (mesh.Material != 0) materials.Add(mesh.Material);
            if (mesh.Instances > 1) { ++instanced; continue; }
            if (perModel.Add((mesh.Range, mesh.Model)) && !ranges.Add(mesh.Range)) ++repeated;
            if (mesh.Material != 0 && perState.Add(mesh with { Instances = 1 })
                && !states.Add((mesh.Range, mesh.Material, mesh.Skeleton, mesh.Attributes, mesh.Shapes))) ++matching;
        }
        int large = 0, cachedTextures = 0;
        foreach (var texture in textures)
        {
            if (!ids.Add(texture.Texture)) continue;
            if (Math.Max(texture.Width, texture.Height) >= 2048) ++large;
            if (texture.Source == 0) continue;
            ++cachedTextures;
            textureSources.Add(texture with { Texture = 0 });
        }
        return new(meshes.Length, indices, instanced, models.Count, resources.Count, repeated, matching,
            materials.Count, ids.Count, large, cachedTextures - textureSources.Count, dropped, unmatched,
            cachedModels, cachedModels - modelSources.Count, cachedTextures);
    }
}

public sealed class FrameTimes
{
    private readonly double[] times = new double[240];
    private readonly double[] sorted = new double[240];
    private int position;
    public int Count { get; private set; }

    public void Add(double milliseconds)
    {
        times[position] = milliseconds;
        position = (position + 1) % times.Length;
        Count = Math.Min(Count + 1, times.Length);
    }

    public (double Median, double P95, double Worst) Read()
    {
        if (Count == 0) return default;
        Array.Copy(times, sorted, Count);
        Array.Sort(sorted, 0, Count);
        return ((sorted[(Count - 1) / 2] + sorted[Count / 2]) / 2, sorted[(Count * 95 + 99) / 100 - 1], sorted[Count - 1]);
    }
}
