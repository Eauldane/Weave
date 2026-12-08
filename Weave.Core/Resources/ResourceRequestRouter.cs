using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record NativeFileRoute(LocalRedirectKind Kind, string Target, string RequestPath)
{
    public long Revision { get; init; }
    public bool ContextOnly { get; init; }
    public bool Equipment { get; init; }
}
public sealed record NativeFileSnapshot(Guid Collection, string Name, long Revision, ImmutableDictionary<string, NativeFileRoute> Files)
{
    public NativeMetadataPlan? Metadata { get; init; }
    public ImmutableArray<LocalRedirect> LogicalFiles { get; init; } = [];
    public MetadataBody LogicalMetadata { get; init; } = new([]);
}
public sealed class ResourceRequestRouter
{
    private readonly string prefix = $"|weave_{Guid.NewGuid():N}_";
    private readonly string aliasPrefix = $"|w{Guid.NewGuid():N}"[..18] + "|";
    private long revision;
    private int shaderOverrides;
    private NativeFileSnapshot? active;
    private NativeFileSnapshot? interfaceSnapshot;
    private readonly ConcurrentDictionary<long, NativeFileSnapshot> generations = [];
    private readonly ConcurrentDictionary<(string Prefix, long Revision), long> recovered = [];
    private readonly ConcurrentDictionary<long, (string Prefix, long Revision)> recoveredNames = [];
    private readonly object aliasGate = new();
    private readonly Dictionary<string, NativeFileRoute> compactRoutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeFileRoute> aliases = new(StringComparer.Ordinal);
    private long aliasId;
    private readonly ThreadLocal<int> suppressed = new(() => 0);
    public ActorResourceActor? CurrentActor => context.Value?.Actor;
    public nint CurrentContainer => context.Value is { Container: true } current ? current.ContainerHandle : 0;
    private sealed record Context(NativeFileSnapshot? Snapshot, nint ReadHandle = 0, NativeFileSnapshot? ReadSnapshot = null, bool Container = false, uint ContainerType = 0, nint ContainerHandle = 0, ActorResourceActor? Actor = null);
    private readonly ThreadLocal<Context?> context = new();
    private sealed record PendingPath(string Path, uint Type, NativeFileSnapshot? Snapshot, ActorResourceActor? Actor);
    private readonly ThreadLocal<PendingPath?> pending = new();
    public ResourceGenerationTracker Lifetimes { get; } = new();
    public TimelineCachePolicy TimelineCache { get; } = new();
    public NativeFileSnapshot? Active => Volatile.Read(ref active);
    public NativeFileSnapshot? Interface => Volatile.Read(ref interfaceSnapshot);
    public ImmutableArray<NativeFileSnapshot> CachedSnapshots => generations.Values.ToImmutableArray();
    public bool HasShaderOverrides => Volatile.Read(ref shaderOverrides) != 0;
    public NativeFileSnapshot? Current
    {
        get
        {
            var selected = context.Value is { } current ? current.Snapshot : Active;
            return selected is not null && Lifetimes.IsRetired(selected.Revision) ? null : selected;
        }
    }
    public void RecordPath(string? path, uint type, ActorResourceSelection selection)
    {
        if (suppressed.Value != 0) return;
        if (string.IsNullOrEmpty(path)) { pending.Value = null; return; }
        if (selection.Snapshot is not null && !Lifetimes.IsRetired(selection.Snapshot.Revision)) generations.TryAdd(selection.Snapshot.Revision, selection.Snapshot);
        pending.Value = new(Normalize(path), type, selection.Snapshot, selection.Actor);
    }
    public IDisposable EnterRequest(string? path, uint type, uint? category = null, Func<ActorResourceActor, bool>? isCurrent = null)
    {
        var index = category & 0xFFFF;
        if (index == 6 || index == 0 && path?.StartsWith("common/font/", StringComparison.OrdinalIgnoreCase) == true)
            return Enter(new(Interface ?? Active));
        if (category is { } value && (value & 0xFFFF) is not (4 or 5 or 7 or 8)) return Enter(new(Active));
        var current = context.Value; var hint = pending.Value;
        if (suppressed.Value != 0) return Enter(current ?? new(Active));
        var matched = hint is not null && path is not null && hint.Type == type && hint.Path == Normalize(path);
        if (matched) pending.Value = null;
        var container = current?.Container == true && (current.ContainerType == 0 ||
            current.ContainerType == 0x6D74726C && type is 0x746578 or 0x7368706B || current.ContainerType == 0x61766678 && type is 0x736364 or 0x61746578);
        var valid = !matched || hint!.Actor is not { } actor || actor.IsAlive && (isCurrent?.Invoke(actor) ?? true);
        var snapshot = container ? current!.Snapshot : matched ? valid ? hint!.Snapshot : null
            : current?.Container == true ? Active : Current;
        var requestActor = container ? current!.Actor : matched ? valid ? hint!.Actor : null : current?.Container == true ? null : current?.Actor;
        return Enter(new(snapshot, current?.ReadHandle ?? 0, current?.ReadSnapshot, container, current?.ContainerType ?? 0, container ? current!.ContainerHandle : 0, requestActor));
    }

    public NativeFileSnapshot Prepare(Guid collection, string name, ImmutableArray<LocalRedirect> files)
    {
        var version = Interlocked.Increment(ref revision);
        var routes = ImmutableDictionary.CreateBuilder<string, NativeFileRoute>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var path = Normalize(file.GamePath); CanonicalCodec.ValidateResourcePath(path);
            string target; char kind;
            switch (file.Kind)
            {
                case LocalRedirectKind.SourceFile:
                    if (!Path.IsPathFullyQualified(file.Target)) throw new InvalidDataException("Expected an absolute source path.");
                    target = Normalize(Path.GetFullPath(file.Target)); kind = 'l';
                    if (!File.Exists(target)) throw new FileNotFoundException($"Source file is unavailable: {target}", target);
                    break;
                case LocalRedirectKind.GamePathSwap:
                    target = Normalize(file.Target); CanonicalCodec.ValidateResourcePath(target); kind = path == target ? 'c' : 's'; break;
                default: throw new InvalidDataException("Unknown redirect kind.");
            }
            if (target.Contains('|') || target.Contains('\0')) throw new InvalidDataException("Invalid native resource path.");
            var equipment = kind != 'c' && IsEquipmentPath(path);
            if (equipment) kind = char.ToUpperInvariant(kind);
            var request = $"{prefix}{version:x}_{kind}|{target}";
            routes.Add(path, new(file.Kind, target, request) { Revision = version, ContextOnly = kind == 'c', Equipment = equipment });
        }
        Lifetimes.Register(version);
        if (routes.Keys.Any(path => path.EndsWith(".shpk", StringComparison.Ordinal))) Volatile.Write(ref shaderOverrides, 1);
        TimelineCache.Observe(routes.Keys);
        var snapshot = new NativeFileSnapshot(collection, name, version, routes.ToImmutable())
        {
            LogicalFiles = routes.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new LocalRedirect(r.Key, r.Value.Kind, r.Value.Target)).ToImmutableArray(),
        };
        foreach (var route in routes.Where(r => r.Key.EndsWith(".pap", StringComparison.Ordinal)).Select(r => r.Value)) Compact(route);
        return snapshot;
    }
    public ResourceCacheSnapshot ExportCache(NativeFileSnapshot snapshot)
    {
        var native = recoveredNames.TryGetValue(snapshot.Revision, out var previous) ? previous : (Prefix: prefix, Revision: snapshot.Revision);
        lock (aliasGate)
            return new(native.Prefix, snapshot.Collection, snapshot.Name, native.Revision,
                snapshot.Files.Select(p => new RecoveredResourceRoute(p.Key, p.Value with { Revision = native.Revision })).ToImmutableArray(),
                aliases.Values.Where(r => r.Revision == snapshot.Revision).Select(r => r with { Revision = native.Revision }).ToImmutableArray(), snapshot.Metadata is not null,
                CanonicalCodec.EncodeBody(snapshot.LogicalMetadata), snapshot.Metadata?.CopyEqpDefaults() ?? [], snapshot.Metadata?.CopyCmpDefaults() ?? [], snapshot.LogicalFiles);
    }
    public NativeFileSnapshot RestoreCache(ResourceCacheSnapshot cache)
    {
        if (!ResourceCacheRecovery.ValidPrefix(cache.Prefix) || cache.Revision <= 0 || cache.Prefix == prefix) throw new InvalidDataException("Invalid recovered resource identity.");
        var metadata = (MetadataBody)CanonicalCodec.DecodeBody(ModuleId.Metadata, cache.Metadata);
        var plan = cache.HasMetadata ? new NativeMetadataPlan(metadata, cache.EqpDefaults, cache.CmpDefaults) : null;
        var restoredRevision = Interlocked.Increment(ref revision); var routes = ImmutableDictionary.CreateBuilder<string, NativeFileRoute>(StringComparer.Ordinal);
        var restoredAliases = new List<(string Original, NativeFileRoute Alias)>();
        foreach (var file in cache.Files)
        {
            CanonicalCodec.ValidateResourcePath(file.GamePath);
            if (!Decode(cache.Prefix, file.Route.RequestPath, out var decoded) || decoded.Revision != cache.Revision || decoded != file.Route)
                throw new InvalidDataException("Recovered resource route does not match its identity.");
            routes.Add(file.GamePath, file.Route with { Revision = restoredRevision });
        }
        foreach (var alias in cache.Aliases)
        {
            var original = routes.Values.FirstOrDefault(r => r.Target == alias.Target && r.Kind == alias.Kind &&
                r.ContextOnly == alias.ContextOnly && r.Equipment == alias.Equipment)
                ?? throw new InvalidDataException("Recovered resource alias has no route.");
            if (!alias.RequestPath.StartsWith("|w", StringComparison.Ordinal) || alias.RequestPath.Length < 20 || alias.RequestPath[18] != '|' || alias.Revision != cache.Revision)
                throw new InvalidDataException("Invalid recovered resource alias.");
            restoredAliases.Add((original.RequestPath, alias with { Revision = restoredRevision }));
        }
        lock (aliasGate)
        {
            if (recovered.ContainsKey((cache.Prefix, cache.Revision)) || restoredAliases.Select(a => a.Alias.RequestPath).Distinct(StringComparer.Ordinal).Count() != restoredAliases.Count
                || restoredAliases.Any(a => aliases.ContainsKey(a.Alias.RequestPath)))
                throw new InvalidDataException("Duplicate recovered resource identity.");
            foreach (var alias in restoredAliases) { aliases.Add(alias.Alias.RequestPath, alias.Alias); compactRoutes[alias.Original] = alias.Alias; }
            Lifetimes.RegisterRecovered(restoredRevision);
            recoveredNames[restoredRevision] = (cache.Prefix, cache.Revision);
            var snapshot = new NativeFileSnapshot(cache.Collection, cache.Name, restoredRevision, routes.ToImmutable())
            { Metadata = plan, LogicalFiles = cache.LogicalFiles, LogicalMetadata = metadata };
            generations[restoredRevision] = snapshot; recovered[(cache.Prefix, cache.Revision)] = restoredRevision;
            if (routes.Keys.Any(path => path.EndsWith(".shpk", StringComparison.Ordinal))) Volatile.Write(ref shaderOverrides, 1);
            TimelineCache.Observe(routes.Keys); return snapshot;
        }
    }
    public void Publish(NativeFileSnapshot snapshot)
    {
        RegisterPublished(snapshot);
        Volatile.Write(ref active, snapshot);
    }
    public void SetInterface(NativeFileSnapshot? snapshot)
    {
        if (snapshot is not null) RegisterPublished(snapshot);
        Volatile.Write(ref interfaceSnapshot, snapshot);
    }
    private void RegisterPublished(NativeFileSnapshot snapshot)
    {
        if (Lifetimes.IsRetired(snapshot.Revision)) throw new InvalidOperationException("Resource generation is retired.");
        Lifetimes.Register(snapshot.Revision); generations[snapshot.Revision] = snapshot;
    }
    public void Clear() => Volatile.Write(ref active, null);
    public NativeFileRoute? Resolve(string gamePath, uint type = 0)
    {
        if (suppressed.Value != 0 || Current is not { } snapshot || Lifetimes.IsRetired(snapshot.Revision)) return null;
        var path = Normalize(gamePath);
        if (snapshot.Files.TryGetValue(path, out var route)) return route;
        if (type is not (0x6D74726C or 0x61766678) || path.Contains('|')) return null;
        CanonicalCodec.ValidateResourcePath(path);
        var native = recoveredNames.TryGetValue(snapshot.Revision, out var previous) ? previous : (Prefix: prefix, Revision: snapshot.Revision);
        return new(LocalRedirectKind.GamePathSwap, path, $"{native.Prefix}{native.Revision:x}_c|{path}") { Revision = snapshot.Revision, ContextOnly = true };
    }
    public IDisposable EnterSnapshot(NativeFileSnapshot? snapshot, bool preserveContainer = false, ActorResourceActor? actor = null)
    {
        if (preserveContainer && context.Value is { Container: true } container) return Enter(container);
        if (snapshot is not null && Lifetimes.IsRetired(snapshot.Revision)) snapshot = null;
        if (snapshot is not null) generations.TryAdd(snapshot.Revision, snapshot);
        return Enter(new(snapshot, context.Value?.ReadHandle ?? 0, context.Value?.ReadSnapshot, Actor: actor));
    }
    public NativeFileRoute Compact(NativeFileRoute route)
    {
        lock (aliasGate)
        {
            if (!TryRead(route.RequestPath, out var decoded) || decoded != route) throw new InvalidDataException("Resource route belongs to another router.");
            if (!Lifetimes.CanRead(route.Revision)) throw new InvalidOperationException("Resource generation is unavailable.");
            if (compactRoutes.TryGetValue(route.RequestPath, out var existing)) return existing;
            var path = $"{aliasPrefix}{++aliasId:x}";
            var compact = route with { RequestPath = path };
            aliases.Add(path, compact); compactRoutes.Add(route.RequestPath, compact); return compact;
        }
    }
    public IDisposable EnterRead(string requestPath, nint handle, uint type = 0)
    {
        TryGetSnapshot(requestPath, out var snapshot);
        var actor = context.Value is { } current && current.Snapshot == snapshot ? current.Actor : null;
        return Enter(new(snapshot, handle, snapshot, type is 0 or 0x6D74726C or 0x61766678, type, handle, actor));
    }
    public IDisposable EnterContainer(string? requestPath, nint handle, uint type = 0)
    {
        NativeFileSnapshot? snapshot = null;
        if (requestPath is not null) TryGetSnapshot(requestPath, out snapshot);
        if (snapshot is null && handle != 0 && context.Value is { } current && current.ReadHandle == handle) snapshot = current.ReadSnapshot;
        if (snapshot is null && handle != 0 && context.Value is { Container: true } parent && parent.ContainerHandle == handle && parent.ContainerType == type) snapshot = parent.Snapshot;
        var actor = context.Value is { } scoped && scoped.Snapshot == snapshot ? scoped.Actor : null;
        return Enter(new(snapshot, context.Value?.ReadHandle ?? 0, context.Value?.ReadSnapshot, true, type, handle, actor));
    }
    public bool TryGetSnapshot(string requestPath, out NativeFileSnapshot? snapshot)
    {
        snapshot = null; return TryRead(requestPath, out var route) && !Lifetimes.IsRetired(route.Revision) && generations.TryGetValue(route.Revision, out snapshot);
    }
    public bool ForgetGeneration(long revision)
    {
        if (!Lifetimes.IsRetired(revision) || Active?.Revision == revision) return false;
        lock (aliasGate)
        {
            foreach (var entry in compactRoutes.Where(p => p.Value.Revision == revision).ToArray())
            {
                aliases.Remove(entry.Value.RequestPath); compactRoutes.Remove(entry.Key);
            }
        }
        return generations.TryRemove(revision, out _);
    }
    private IDisposable Enter(Context next)
    {
        var usage = next.Snapshot is { } snapshot ? Lifetimes.BeginUsage(snapshot.Revision) : null;
        if (next.Snapshot is not null && usage is null) next = next with { Snapshot = null };
        var previous = context.Value; context.Value = next; return new ContextScope(this, previous, usage);
    }
    private sealed class ContextScope(ResourceRequestRouter owner, Context? previous, ResourceGenerationTracker.Usage? usage) : IDisposable
    {
        private bool disposed;
        public void Dispose() { if (disposed) return; disposed = true; owner.context.Value = previous; usage?.Dispose(); }
    }
    public IDisposable SuppressResolution() { suppressed.Value++; return new ResolutionScope(this); }
    private sealed class ResolutionScope(ResourceRequestRouter owner) : IDisposable
    {
        private bool disposed;
        public void Dispose() { if (disposed) return; disposed = true; owner.suppressed.Value--; }
    }
    public bool TryRead(string requestPath, out NativeFileRoute route)
    {
        route = null!;
        if (!requestPath.StartsWith("|weave_", StringComparison.Ordinal))
        {
            if (!requestPath.StartsWith("|w", StringComparison.Ordinal)) return false;
            lock (aliasGate) return aliases.TryGetValue(requestPath, out route!);
        }
        if (Decode(prefix, requestPath, out route)) return true;
        if (recovered.IsEmpty || requestPath.Length < 40) return false;
        var oldPrefix = requestPath[..40];
        if (!Decode(oldPrefix, requestPath, out var old) || !recovered.TryGetValue((oldPrefix, old.Revision), out var restored)) return false;
        route = old with { Revision = restored }; return true;
    }
    public bool IsEquipmentRedirected(string requestPath, NativeFileSnapshot snapshot)
    {
        if (!TryRead(requestPath, out var route) || route.Revision != snapshot.Revision || route.ContextOnly)
            return false;
        if (route.Equipment) return true;
        if (!recoveredNames.ContainsKey(route.Revision)) return false;

        var equipment = false;
        foreach (var (path, binding) in snapshot.Files)
        {
            if (binding.Kind != route.Kind || binding.Target != route.Target || binding.Equipment || binding.ContextOnly || path == route.Target)
                continue;
            if (!IsEquipmentPath(path)) return false;
            equipment = true;
        }
        return equipment;
    }

    private static bool IsEquipmentPath(string path) =>
        Path.GetExtension(path.AsSpan()) is ".mdl" or ".mtrl" or ".tex" &&
        (path.StartsWith("chara/equipment/", StringComparison.Ordinal) || path.StartsWith("chara/accessory/", StringComparison.Ordinal) ||
         path.StartsWith("chara/weapon/", StringComparison.Ordinal) ||
         path.StartsWith("chara/demihuman/", StringComparison.Ordinal) && path.Contains("/obj/equipment/", StringComparison.Ordinal));

    private static bool Decode(string prefix, string requestPath, out NativeFileRoute route)
    {
        route = null!;
        if (!requestPath.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var end = requestPath.IndexOf('|', prefix.Length);
        if (end < prefix.Length + 3 || requestPath[end - 2] != '_' || end + 1 == requestPath.Length) return false;
        if (!long.TryParse(requestPath.AsSpan(prefix.Length, end - prefix.Length - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var version) || version <= 0) return false;
        var target = requestPath[(end + 1)..];
        var marker = requestPath[end - 1];
        var kind = marker switch { 'l' or 'L' => LocalRedirectKind.SourceFile, 's' or 'S' or 'c' => LocalRedirectKind.GamePathSwap, _ => (LocalRedirectKind)255 };
        if (kind is not LocalRedirectKind.SourceFile and not LocalRedirectKind.GamePathSwap) return false;
        route = new(kind, target, requestPath) { Revision = version, ContextOnly = marker == 'c', Equipment = marker is 'L' or 'S' }; return true;
    }
    public static string Normalize(string value) => string.Concat(value.Replace('\\', '/').Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c));
}

public static class NativeResourceHash
{
    private static readonly uint[] Table = CreateTable();
    public static uint Request(string path, uint segmentOffset = 0, uint segmentLength = 0)
    {
        if (segmentLength != 0) path = $"{path}.{segmentOffset:x}.{segmentLength:x}";
        return ~Raw(Encoding.UTF8.GetBytes(ResourceRequestRouter.Normalize(path)));
    }
    public static ulong FileState(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(ResourceRequestRouter.Normalize(path));
        var slash = bytes.AsSpan().LastIndexOf((byte)'/');
        return slash < 0 ? ((ulong)Raw(bytes) << 32) | Raw(bytes) : ((ulong)Raw(bytes.AsSpan(0, slash)) << 32) | Raw(bytes.AsSpan(slash + 1));
    }
    private static uint Raw(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes) crc = Table[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc;
    }
    private static uint[] CreateTable()
    {
        var result = new uint[256];
        for (uint i = 0; i < result.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            result[i] = value;
        }
        return result;
    }
}
