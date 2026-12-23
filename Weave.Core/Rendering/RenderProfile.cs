namespace Weave.Core;

public readonly record struct MeshRange(nint Resource, ushort Mesh, uint Vertices, uint Start, uint Indices, uint Pass);
public readonly record struct MeshObservation(MeshRange Range, nint Model, nint Material, nint Skeleton,
    uint Attributes, uint Shapes, byte Instances, ulong Source = 0, byte Lod = 0, bool SharedLod = false, long SavedIndices = 0,
    bool Vanilla = false);
public readonly record struct LodCounts(int Level0, int Level1, int Level2);
public sealed record LocalLodMeasurement(int View, float Distance, float Radius, int Percent, bool KeepSelfNative,
    int VanillaPercent = LodDistance.Native);
public readonly record struct TextureObservation(nint Texture, uint Width, uint Height, uint Format, byte Mips, ulong Source,
    nint Material = 0, TextureHeader Header = default, TextureBinding Binding = default);

public sealed record RenderProfile(int MeshCalls, long Indices, int InstancedCalls, int Models, int ModelResources,
    int RepeatedRanges, int MatchingState, int Materials, int Textures, int LargeTextures, int DuplicateTextures,
    int Dropped, int Unmatched, int CachedModels, int DuplicateModels, int CachedTextures,
    LodCounts AllLevels, LodCounts SharedLevels, LodCounts SharedCacheLevels, long EstimatedTrianglesSaved = 0,
    LocalLodMeasurement? LocalLod = null, LodCounts VanillaLevels = default, long VanillaIndices = 0,
    TextureBudget? TextureBudget = null, TextureReport? TextureReport = null);

public sealed class RenderSampleBuffer(int capacity = 32768)
{
    internal readonly MeshObservation[] Meshes = new MeshObservation[capacity];
    internal readonly TextureObservation[] Textures = new TextureObservation[capacity];
    internal readonly nint[] Materials = new nint[8192];
    internal readonly RenderTotals Totals = new();
}

public sealed class RenderSample(RenderSampleBuffer buffer, TextureTrace? trace = null)
{
    public TextureTrace? Trace { get; } = trace;
    private int writers, meshes, textures, dropped, unmatched;
    private LocalLodMeasurement? localLod;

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

    public void RecordLocalLod(int view, float distanceSquared, float radius, LodDistance policy)
    {
        if (!float.IsFinite(distanceSquared) || distanceSquared < 0 || !float.IsFinite(radius) || radius < 0
            || !TryEnter()) return;
        try
        {
            var measurement = new LocalLodMeasurement(view, MathF.Sqrt(distanceSquared), radius, policy.Percent, policy.KeepSelfNative, policy.VanillaPercent);
            if (view == 30) Volatile.Write(ref localLod, measurement);
            else Interlocked.CompareExchange(ref localLod, measurement, null);
        }
        finally { Exit(); }
    }
    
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
        var observed = buffer.Textures.AsSpan(0, Math.Min(textures, buffer.Textures.Length));
        var report = buffer.Totals.Count(buffer.Meshes.AsSpan(0, Math.Min(meshes, buffer.Meshes.Length)),
            observed, dropped, unmatched, localLod, Trace?.Summarize(observed));
        observed.Clear();
        return report;
    }
}

internal sealed class RenderTotals
{
    private readonly HashSet<(nint Model, byte Level)> levels = [];
    private readonly HashSet<nint> models = [], resources = [];
    private readonly Dictionary<nint, byte> materialLevels = [];
    private readonly Dictionary<nint, (TextureObservation Info, byte Levels)> allocations = [];
    private readonly HashSet<MeshRange> ranges = [];
    private readonly HashSet<(MeshRange, nint)> perModel = [];
    private readonly HashSet<(MeshRange, nint, nint, uint, uint)> states = [];
    private readonly HashSet<MeshObservation> perState = [];
    private readonly HashSet<ulong> modelSources = [];
    private readonly HashSet<TextureObservation> textureSources = [];

    internal RenderProfile Count(ReadOnlySpan<MeshObservation> meshes, ReadOnlySpan<TextureObservation> textures, int dropped, int unmatched,
        LocalLodMeasurement? localLod, TextureReport? textureReport)
    {
        models.Clear(); resources.Clear(); materialLevels.Clear(); allocations.Clear();
        ranges.Clear(); perModel.Clear(); states.Clear(); perState.Clear();
        modelSources.Clear(); textureSources.Clear();
        levels.Clear();
        Span<int> all = stackalloc int[3], shared = stackalloc int[3], cached = stackalloc int[3];
        Span<int> vanilla = stackalloc int[3];
        all.Clear(); shared.Clear(); cached.Clear(); vanilla.Clear();
        long indices = 0, saved = 0, vanillaIndices = 0;
        int instanced = 0, repeated = 0, matching = 0, cachedModels = 0;
        foreach (var mesh in meshes)
        {
            models.Add(mesh.Model);
            if (mesh.Lod < 3 && levels.Add((mesh.Model, mesh.Lod)))
            {
                all[mesh.Lod]++;
                if (mesh.SharedLod)
                {
                    shared[mesh.Lod]++;
                    if (mesh.Source != 0) cached[mesh.Lod]++;
                }
                else if (mesh.Vanilla) vanilla[mesh.Lod]++;
            }
            if (resources.Add(mesh.Range.Resource) && mesh.Source != 0)
            {
                ++cachedModels;
                modelSources.Add(mesh.Source);
            }
            var drawn = (long)mesh.Range.Indices * Math.Max(1, (int)mesh.Instances);
            indices += drawn;
            if (mesh.Vanilla && !mesh.SharedLod) vanillaIndices += drawn;
            saved += mesh.SavedIndices * Math.Max(1, (int)mesh.Instances);
            if (mesh.Material != 0)
            {
                var bit = mesh.Lod < 3 ? 1 << mesh.Lod : 8;
                materialLevels[mesh.Material] = (byte)(materialLevels.GetValueOrDefault(mesh.Material) | bit);
            }
            if (mesh.Instances > 1) { ++instanced; continue; }
            if (perModel.Add((mesh.Range, mesh.Model)) && !ranges.Add(mesh.Range)) ++repeated;
            if (mesh.Material != 0 && perState.Add(mesh with { Instances = 1 })
                && !states.Add((mesh.Range, mesh.Material, mesh.Skeleton, mesh.Attributes, mesh.Shapes))) ++matching;
        }
        int large = 0, cachedTextures = 0;
        var budget = new TextureBudget();
        foreach (var texture in textures)
        {
            var use = materialLevels.GetValueOrDefault(texture.Material, (byte)8);
            var prior = allocations.GetValueOrDefault(texture.Texture);
            allocations[texture.Texture] = (prior.Info.Source == 0 ? texture : prior.Info, (byte)(prior.Levels | use));
        }
        foreach (var (texture, use) in allocations.Values)
        {
            budget.Add(texture, use);
            if (Math.Max(texture.Width, texture.Height) >= 2048) ++large;
            if (texture.Source == 0) continue;
            ++cachedTextures;
            textureSources.Add(texture with { Texture = 0, Material = 0, Header = default, Binding = default });
        }
        return new(meshes.Length, indices, instanced, models.Count, resources.Count, repeated, matching,
            materialLevels.Count, allocations.Count, large, cachedTextures - textureSources.Count, dropped, unmatched,
            cachedModels, cachedModels - modelSources.Count, cachedTextures, new(all[0], all[1], all[2]),
            new(shared[0], shared[1], shared[2]), new(cached[0], cached[1], cached[2]), saved / 3, localLod,
            new(vanilla[0], vanilla[1], vanilla[2]), vanillaIndices, budget, textureReport);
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
