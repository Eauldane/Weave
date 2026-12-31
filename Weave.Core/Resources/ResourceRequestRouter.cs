using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record NativeFileRoute(LocalRedirectKind Kind, string Target, string RequestPath)
{
    public long Revision { get; init; }
    public bool ContextOnly { get; init; }
    public bool Equipment { get; init; }
    public string? PapIdentity { get; init; }
    internal bool SharedAsset => RequestPath.StartsWith("|weave-asset-", StringComparison.Ordinal);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ColourAsset => RequestPath.StartsWith("|weave-asset-colour-", StringComparison.Ordinal);
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SharedIdentity => SharedAsset ? RequestPath : PapIdentity;
}
public sealed record NativeFileSnapshot(Guid Collection, string Name, long Revision, ImmutableDictionary<string, NativeFileRoute> Files)
{
    internal ImmutableDictionary<string, PapCompatibility> BodyAnimations { get; init; }
        = ImmutableDictionary<string, PapCompatibility>.Empty;
    public NativeMetadataPlan? Metadata { get; init; }
    public ImmutableArray<LocalRedirect> LogicalFiles { get; init; } = [];
    public MetadataBody LogicalMetadata { get; init; } = new([]);
}
public sealed class ResourceRequestRouter
{
    private readonly string prefix = $"|weave_{Guid.NewGuid():N}_";
    private readonly string aliasPrefix = $"|w{Guid.NewGuid():N}"[..18] + "|";
    private long revision;
    private readonly ShaderOverrideTracker shaderOverrides = new();
    private NativeFileSnapshot? active;
    private NativeFileSnapshot? interfaceSnapshot;
    private readonly ConcurrentDictionary<long, NativeFileSnapshot> generations = [];
    private readonly ConcurrentDictionary<(string Prefix, long Revision), long> recovered = [];
    private readonly ConcurrentDictionary<long, (string Prefix, long Revision)> recoveredNames = [];
    private readonly object aliasGate = new();
    private readonly Dictionary<string, PapRequirements> papRequirements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeFileRoute> compactRoutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<NativeFileRoute>> aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<long, NativeFileRoute>> sharedAssets = new(StringComparer.Ordinal);
    private readonly Dictionary<long, HashSet<string>> assetNames = [];
    private long aliasId;
    private readonly ThreadLocal<int> suppressed = new(() => 0);
    public ActorResourceActor? CurrentActor => context.Value?.Actor;
    public nint CurrentContainer => context.Value is { Container: true } current ? current.ContainerHandle : 0;
    public Action<AnimationRequest>? AnimationRequested { get; set; }
    public Func<ActorModelCreation, AnimationSkeleton?>? ReadAttachedSkeleton { get; set; }
    private sealed record Context(NativeFileSnapshot? Snapshot, nint ReadHandle = 0, NativeFileSnapshot? ReadSnapshot = null, bool Container = false, uint ContainerType = 0, nint ContainerHandle = 0, ActorResourceActor? Actor = null, ActorModelBinding? Model = null, bool Creating = false, string? ApprovedPap = null);
    private readonly ThreadLocal<Context?> context = new();
    private sealed record PendingPath(string Path, uint Type, ActorResourceSelection Selection);
    private readonly ThreadLocal<PendingPath?> pending = new();
    public ResourceGenerationTracker Lifetimes { get; } = new();
    public TimelineCachePolicy TimelineCache { get; } = new();
    public NativeFileSnapshot? Active => Volatile.Read(ref active);
    public NativeFileSnapshot? Interface => Volatile.Read(ref interfaceSnapshot);
    public ImmutableArray<NativeFileSnapshot> CachedSnapshots => generations.Values.ToImmutableArray();
    public ShaderOverrides ShaderSlots => shaderOverrides.Current;
    public bool HasShaderOverrides => ShaderSlots != ShaderOverrides.None;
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
        pending.Value = new(Normalize(path), type, selection);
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
        if (container) return Enter(current!);
        var selection = current?.Container == true ? new ActorResourceSelection(Active, null)
            : new ActorResourceSelection(Current, current?.Actor) { Model = current?.Model, Creating = current?.Creating == true };
        var animation = type is 0x706170 or 0x736B6C62;
        var decision = AnimationHint.None;
        if (matched)
        {
            var recorded = hint!.Selection;
            decision = animation ? CheckAnimationHint(selection, recorded) : AnimationHint.Accepted;
            if (decision == AnimationHint.Accepted)
            {
                if (recorded.Actor is { } actor && (!actor.IsAlive || isCurrent?.Invoke(actor) == false))
                {
                    selection = default;
                    decision = AnimationHint.Expired;
                }
                else if (animation && selection.Actor != null)
                    selection = selection with { Model = recorded.Model };
                else selection = recorded;
            }
        }
        var snapshot = selection.Snapshot;
        string? approvedPap = null;
        if (animation)
        {
            // Only a known live model owns its base skeleton. Creation and preloads use the incoming assignment.
            if (!selection.Creating && selection.Model is { } model && (type == 0x706170 ||
                model.Creation != null && path != null && IsBaseSkeleton(path)))
                snapshot = model.Expired ? null : model.Snapshot;
            PapDecision? compatibility = null;
            if (type == 0x706170 && path != null && snapshot != null)
            {
                var key = Normalize(path);
                if (snapshot.BodyAnimations.TryGetValue(key, out var pap))
                {
                    compatibility = pap.Check(selection, ReadAttachedSkeleton);
                    if (compatibility.Value.Allowed) approvedPap = key;
                }
                else if (PapCompatibility.IsBody(key) && snapshot.Files.GetValueOrDefault(key)?.Kind == LocalRedirectKind.SourceFile)
                    compatibility = new("", 0, 0, null, "Unconfirmed");
            }
            else if (type == 0x736B6C62 && path != null && IsBaseSkeleton(path)
                && Normalize(path).StartsWith("chara/human/", StringComparison.Ordinal))
                selection.ObserveSkeleton(null);
            if (AnimationRequested is { } trace && path != null)
                trace(new(path, type, selection, snapshot, decision, compatibility));
        }
        return Enter(new(snapshot, current?.ReadHandle ?? 0, current?.ReadSnapshot, Actor: selection.Actor,
            Model: selection.Model, Creating: selection.Creating, ApprovedPap: approvedPap));
    }

    internal static bool IsBaseSkeleton(string path)
        => path.Contains("/skeleton/base/", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\skeleton\base\", StringComparison.OrdinalIgnoreCase);

    private static AnimationHint CheckAnimationHint(ActorResourceSelection current, ActorResourceSelection recorded)
    {
        if (recorded.Model is { Expired: true } || recorded.Actor is { IsAlive: false }) return AnimationHint.Expired;
        if (current.Creating) return AnimationHint.Creation;
        if (current.Actor is null) return AnimationHint.Accepted;
        if (recorded.Actor != current.Actor) return AnimationHint.OtherActor;
        if (current.Model != null && recorded.Model != current.Model) return AnimationHint.OtherModel;
        if (recorded.Model == null && recorded.Snapshot != current.Snapshot) return AnimationHint.OldAssignment;
        return AnimationHint.Accepted;
    }

    private PapRequirements AnalysePap(string hash, string path, CancellationToken token)
    {
        lock (papRequirements)
            if (papRequirements.TryGetValue(hash, out var cached)) return cached;

        using var input = File.OpenRead(path);
        var result = PapBindingReader.Read(input, token);
        lock (papRequirements)
        {
            if (papRequirements.Count >= 4096) papRequirements.Remove(papRequirements.Keys.First());
            papRequirements[hash] = result;
        }
        return result;
    }

    public NativeFileSnapshot Prepare(Guid collection, string name, ImmutableArray<LocalRedirect> files,
        ImmutableArray<ResolvedFile> syncedFiles = default, CancellationToken token = default, bool compressColours = false)
    {
        var immutable = syncedFiles.IsDefaultOrEmpty ? null : syncedFiles
            .Where(file => Path.GetFileNameWithoutExtension(file.AbsoluteLocalPath).Equals(file.Hash.ToString(), StringComparison.OrdinalIgnoreCase))
            .Select(file => Normalize(Path.GetFullPath(file.AbsoluteLocalPath))).ToHashSet(StringComparer.Ordinal);
        var version = Interlocked.Increment(ref revision);
        var routes = ImmutableDictionary.CreateBuilder<string, NativeFileRoute>(StringComparer.Ordinal);
        var papFiles = new List<(NativeFileRoute Route, string Identity)>();
        var animations = ImmutableDictionary.CreateBuilder<string, PapCompatibility>(StringComparer.Ordinal);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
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
            var request = file.Kind == LocalRedirectKind.SourceFile && immutable?.Contains(target) == true && CanShare(path, target)
                ? AssetPath(target, equipment, compressColours && Bc7Texture.IsColour(path)) : $"{prefix}{version:x}_{kind}|{target}";
            var route = new NativeFileRoute(file.Kind, target, request) { Revision = version, ContextOnly = kind == 'c', Equipment = equipment };
            routes.Add(path, route);
            if (path.EndsWith(".pap", StringComparison.Ordinal))
            {
                if (file.Kind == LocalRedirectKind.SourceFile && !hashes.ContainsKey(target))
                {
                    using var input = File.OpenRead(target);
                    hashes.Add(target, Convert.ToHexStringLower(SHA256.HashData(input)));
                }
                var identity = file.Kind == LocalRedirectKind.SourceFile ? hashes[target] : target;
                if (file.Kind == LocalRedirectKind.SourceFile && PapCompatibility.IsBody(path))
                    animations.Add(path, new(identity[..16], AnalysePap(identity, target, token)));
                papFiles.Add((route, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}|{identity}")))));
            }
        }
        var snapshot = new NativeFileSnapshot(collection, name, version, routes.ToImmutable())
        {
            BodyAnimations = animations.ToImmutable(),
            LogicalFiles = routes.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new LocalRedirect(r.Key, r.Value.Kind, r.Value.Target)).ToImmutableArray(),
        };
        lock (aliasGate)
        {
            var preparedAliases = papFiles.Select(file => (Original: file.Route.RequestPath,
                Alias: file.Route with { RequestPath = PapAlias(file.Identity), PapIdentity = file.Identity })).ToArray();
            foreach (var group in preparedAliases.GroupBy(file => file.Alias.RequestPath, StringComparer.Ordinal))
                if (group.Select(file => file.Alias.PapIdentity).Distinct(StringComparer.Ordinal).Skip(1).Any())
                    throw new InvalidDataException("Conflicting PAP aliases in a resource snapshot.");
            foreach (var file in preparedAliases) ValidateAlias(file.Alias);
            Lifetimes.Register(version);
            RegisterAssets(snapshot);
            shaderOverrides.Register(snapshot);
            foreach (var file in preparedAliases) RegisterAlias(file.Original, file.Alias);
        }
        TimelineCache.Observe(routes.Keys);
        return snapshot;
    }

    private static bool CanShare(string path, string target)
        => path.StartsWith("chara/", StringComparison.Ordinal) && Path.GetExtension(path) is ".mdl" or ".tex"
            && Path.GetExtension(path) == Path.GetExtension(target);

    // A shared file used as both colour and data must never share the compressed handle.
    private static string AssetPath(string target, bool equipment, bool colour)
        => $"|weave-asset-{(colour ? "colour-" : "")}{(equipment ? 'e' : 's')}|{target}";

    private void RegisterAssets(NativeFileSnapshot snapshot)
    {
        foreach (var route in snapshot.Files.Values)
        {
            if (!route.SharedAsset) continue;
            if (!assetNames.TryGetValue(route.Revision, out var names)) assetNames.Add(route.Revision, names = []);
            names.Add(route.RequestPath);
            if (!sharedAssets.TryGetValue(route.RequestPath, out var owners)) sharedAssets.Add(route.RequestPath, owners = []);
            owners[route.Revision] = route;
        }
    }

    private static bool ValidAsset(RecoveredResourceRoute file, long revision)
    {
        var route = file.Route;
        var stem = Path.GetFileNameWithoutExtension(route.Target);
        return route.Revision == revision && route.Kind == LocalRedirectKind.SourceFile && !route.ContextOnly
            && route.PapIdentity is null && route.Equipment == IsEquipmentPath(file.GamePath)
            && Path.IsPathFullyQualified(route.Target) && !route.Target.Contains('|') && !route.Target.Contains('\0')
            && stem.Length == 64 && stem.All(char.IsAsciiHexDigitLower) && CanShare(file.GamePath, route.Target)
            && (!route.ColourAsset || Bc7Texture.IsColour(file.GamePath))
            && route.RequestPath == AssetPath(route.Target, route.Equipment, route.ColourAsset);
    }
    public ResourceCacheSnapshot ExportCache(NativeFileSnapshot snapshot)
    {
        var native = recoveredNames.TryGetValue(snapshot.Revision, out var previous) ? previous : (Prefix: prefix, Revision: snapshot.Revision);
        lock (aliasGate)
            return new(native.Prefix, snapshot.Collection, snapshot.Name, native.Revision,
                snapshot.Files.Select(p => new RecoveredResourceRoute(p.Key, p.Value with { Revision = native.Revision })).ToImmutableArray(),
                aliases.Values.SelectMany(routes => routes).Where(r => r.Revision == snapshot.Revision).Select(r => r with { Revision = native.Revision }).ToImmutableArray(), snapshot.Metadata is not null,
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
            if (file.Route.SharedAsset ? !ValidAsset(file, cache.Revision)
                : !Decode(cache.Prefix, file.Route.RequestPath, out var decoded) || decoded.Revision != cache.Revision || decoded != file.Route)
                throw new InvalidDataException("Recovered resource route does not match its identity.");
            routes.Add(file.GamePath, file.Route with { Revision = restoredRevision });
        }
        foreach (var alias in cache.Aliases)
        {
            var original = routes.Values.FirstOrDefault(r => r.Target == alias.Target && r.Kind == alias.Kind &&
                r.ContextOnly == alias.ContextOnly && r.Equipment == alias.Equipment)
                ?? throw new InvalidDataException("Recovered resource alias has no route.");
            if (!alias.RequestPath.StartsWith("|w", StringComparison.Ordinal) || alias.RequestPath.Length < 20 || alias.RequestPath[18] != '|' || alias.Revision != cache.Revision
                || alias.PapIdentity is { } identity && (identity.Length != 64 || !identity.All(char.IsAsciiHexDigitLower) || alias.RequestPath != PapAlias(identity)))
                throw new InvalidDataException("Invalid recovered resource alias.");
            restoredAliases.Add((original.RequestPath, alias with { Revision = restoredRevision }));
        }
        lock (aliasGate)
        {
            if (recovered.ContainsKey((cache.Prefix, cache.Revision)) || restoredAliases.Distinct().Count() != restoredAliases.Count
                || restoredAliases.GroupBy(a => a.Alias.RequestPath, StringComparer.Ordinal).Any(group =>
                    group.Skip(1).Any() && (group.First().Alias.PapIdentity is null
                        || group.Select(a => a.Alias.PapIdentity).Distinct(StringComparer.Ordinal).Skip(1).Any())))
                throw new InvalidDataException("Duplicate recovered resource identity.");
            foreach (var alias in restoredAliases) ValidateAlias(alias.Alias);
            foreach (var alias in restoredAliases) RegisterAlias(alias.Original, alias.Alias);
            Lifetimes.RegisterRecovered(restoredRevision);
            recoveredNames[restoredRevision] = (cache.Prefix, cache.Revision);
            var snapshot = new NativeFileSnapshot(cache.Collection, cache.Name, restoredRevision, routes.ToImmutable())
            { Metadata = plan, LogicalFiles = cache.LogicalFiles, LogicalMetadata = metadata };
            RegisterAssets(snapshot);
            generations[restoredRevision] = snapshot; recovered[(cache.Prefix, cache.Revision)] = restoredRevision;
            shaderOverrides.Register(snapshot);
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
        if (snapshot.Files.TryGetValue(path, out var route))
        {
            if (route.Kind == LocalRedirectKind.SourceFile && PapCompatibility.IsBody(path))
            {
                var request = context.Value;
                if (request?.ApprovedPap != path || request.Model is { Expired: true }) return null;
            }
            return route;
        }
        if (type is not (0x6D74726C or 0x61766678) || path.Contains('|')) return null;
        CanonicalCodec.ValidateResourcePath(path);
        var native = recoveredNames.TryGetValue(snapshot.Revision, out var previous) ? previous : (Prefix: prefix, Revision: snapshot.Revision);
        return new(LocalRedirectKind.GamePathSwap, path, $"{native.Prefix}{native.Revision:x}_c|{path}") { Revision = snapshot.Revision, ContextOnly = true };
    }
    public IDisposable EnterActor(ActorResourceSelection selection)
        => EnterSnapshot(selection, true);
    public IDisposable EnterSnapshot(NativeFileSnapshot? snapshot, bool preserveContainer = false, ActorResourceActor? actor = null)
        => EnterSnapshot(new ActorResourceSelection(snapshot, actor), preserveContainer);
    private IDisposable EnterSnapshot(ActorResourceSelection selection, bool preserveContainer)
    {
        if (preserveContainer && context.Value is { Container: true } container) return Enter(container);
        var snapshot = selection.Snapshot;
        if (snapshot is not null && Lifetimes.IsRetired(snapshot.Revision)) snapshot = null;
        if (snapshot is not null) generations.TryAdd(snapshot.Revision, snapshot);
        return Enter(new(snapshot, context.Value?.ReadHandle ?? 0, context.Value?.ReadSnapshot, Actor: selection.Actor, Model: selection.Model, Creating: selection.Creating));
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
            ValidateAlias(compact);
            RegisterAlias(route.RequestPath, compact);
            return compact;
        }
    }

    private static string PapAlias(string identity) => $"|w{identity[..16]}|p";

    private void ValidateAlias(NativeFileRoute alias)
    {
        if (aliases.TryGetValue(alias.RequestPath, out var existing)
            && (alias.PapIdentity is null || existing[0].PapIdentity != alias.PapIdentity
                || existing[0].Kind != alias.Kind || existing[0].ContextOnly != alias.ContextOnly
                || alias.Kind == LocalRedirectKind.GamePathSwap && existing[0].Target != alias.Target))
            throw new InvalidDataException("Conflicting resource aliases.");
    }

    private void RegisterAlias(string original, NativeFileRoute alias)
    {
        if (!aliases.TryGetValue(alias.RequestPath, out var routes)) aliases.Add(alias.RequestPath, routes = []);
        if (!routes.Contains(alias)) routes.Add(alias);
        compactRoutes[original] = alias;
    }
    public IDisposable EnterRead(string requestPath, nint handle, uint type = 0)
    {
        TryGetSnapshot(requestPath, out var snapshot);
        var actor = context.Value is { } current && current.Snapshot == snapshot ? current.Actor : null;
        return Enter(new(snapshot, handle, snapshot, type is 0 or 0x6D74726C or 0x61766678, type, handle, actor));
    }

    public IDisposable? TryEnterRead(ref NativeFileRoute route, nint handle, uint type)
    {
        if (route.SharedAsset)
        {
            lock (aliasGate)
            {
                if (!sharedAssets.TryGetValue(route.RequestPath, out var owners)) return null;
                if (owners.TryGetValue(route.Revision, out var preferred) && EnterOwnedRead(preferred, handle, type) is { } scope)
                    return scope;
                foreach (var candidate in owners.Values)
                    if (EnterOwnedRead(candidate, handle, type) is { } read)
                    {
                        route = candidate;
                        return read;
                    }
                return null;
            }
        }
        if (route.PapIdentity is null) return EnterOwnedRead(route, handle, type);
        lock (aliasGate)
        {
            if (EnterOwnedRead(route, handle, type) is { } scope) return scope;
            if (!aliases.TryGetValue(route.RequestPath, out var references)) return null;
            foreach (var candidate in references)
                if (EnterOwnedRead(candidate, handle, type) is { } replacement)
                {
                    route = candidate;
                    return replacement;
                }
            return null;
        }
    }

    private IDisposable? EnterOwnedRead(NativeFileRoute route, nint handle, uint type)
    {
        if (Lifetimes.BeginUsage(route.Revision) is not { } usage) return null;
        generations.TryGetValue(route.Revision, out var snapshot);
        var previous = context.Value;
        var actor = previous is not null && previous.Snapshot == snapshot ? previous.Actor : null;
        context.Value = new(snapshot, handle, snapshot, type is 0 or 0x6D74726C or 0x61766678, type, handle, actor);
        return new ContextScope(this, previous, usage);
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
            shaderOverrides.Forget(revision);
            if (assetNames.Remove(revision, out var names))
                foreach (var name in names)
                    if (sharedAssets[name].Remove(revision) && sharedAssets[name].Count == 0) sharedAssets.Remove(name);
            foreach (var entry in compactRoutes.Where(p => p.Value.Revision == revision).ToArray())
            {
                var references = aliases[entry.Value.RequestPath];
                references.Remove(entry.Value);
                if (references.Count == 0) aliases.Remove(entry.Value.RequestPath);
                compactRoutes.Remove(entry.Key);
            }
            return generations.TryRemove(revision, out _) || names is not null;
        }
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
    public bool TryRead(string requestPath, out NativeFileRoute route, NativeFileSnapshot? snapshot = null)
    {
        route = null!;
        if (requestPath.StartsWith("|weave-asset-", StringComparison.Ordinal))
        {
            lock (aliasGate)
            {
                if (!sharedAssets.TryGetValue(requestPath, out var owners)) return false;
                if ((snapshot ?? Current) is { } preferred && owners.TryGetValue(preferred.Revision, out var match)
                    && Lifetimes.CanRead(match.Revision)) { route = match; return true; }
                if (snapshot is not null) return false;
                foreach (var candidate in owners.Values)
                    if (Lifetimes.CanRead(candidate.Revision)) { route = candidate; return true; }
                return false;
            }
        }
        if (!requestPath.StartsWith("|weave_", StringComparison.Ordinal))
        {
            if (!requestPath.StartsWith("|w", StringComparison.Ordinal)) return false;
            lock (aliasGate)
            {
                if (!aliases.TryGetValue(requestPath, out var references)) return false;
                var preferred = Current?.Revision;
                route = (preferred is null ? null : references.Find(candidate => candidate.Revision == preferred && Lifetimes.CanRead(candidate.Revision)))
                    ?? references.Find(candidate => Lifetimes.CanRead(candidate.Revision))!;
                return route is not null;
            }
        }
        if (Decode(prefix, requestPath, out route)) return true;
        if (recovered.IsEmpty || requestPath.Length < 40) return false;
        var oldPrefix = requestPath[..40];
        if (!Decode(oldPrefix, requestPath, out var old) || !recovered.TryGetValue((oldPrefix, old.Revision), out var restored)) return false;
        route = old with { Revision = restored }; return true;
    }
    public bool IsEquipmentRedirected(string requestPath, NativeFileSnapshot snapshot)
    {
        if (!TryRead(requestPath, out var route, snapshot) || route.Revision != snapshot.Revision || route.ContextOnly)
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
