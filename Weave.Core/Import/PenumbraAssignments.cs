using System.Collections.Immutable;
using System.Text.Json;

namespace Weave.Core.Import;

public sealed partial class PenumbraLibraryImporter
{
    private static readonly string[] PenumbraClans = ["Midlander", "Highlander", "Wildwood", "Duskwight", "Plainsfolk", "Dunesfolk",
        "SeekerOfTheSun", "KeeperOfTheMoon", "Seawolf", "Hellsguard", "Raen", "Xaela", "Helion", "Lost", "Rava", "Veena"];

    private LibraryState ImportAssignments(string directory, List<SourceCollection> sources, LibraryState library,
        ImmutableArray<string>.Builder warnings, CancellationToken token)
    {
        var path = Path.Combine(directory, "active_collections.json");
        if (!File.Exists(path)) return library;
        try
        {
            using var json = ModJson.Read(path, limits);
            var root = json.RootElement;
            var version = ModJson.Int(root, "Version");
            if (version is < 0 or > 2) throw new InvalidDataException($"Unsupported assignment format {version}.");
            Guid? Find(string key, string context)
            {
                if (key.Length == 0 || key.Equals("None", StringComparison.OrdinalIgnoreCase)) return Guid.Empty;
                var byId = Guid.TryParse(key, out var guid);
                if (byId && guid == Guid.Empty) return Guid.Empty;
                var matches = sources.Where(source => byId ? source.Id == guid.ToString() : source.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length == 1) return matches[0].Collection.Id;
                warnings.Add($"{context}: collection {key} unavailable or ambiguous.");
                return null;
            }
            var defaults = ModJson.Text(root, "Default");
            var defaultId = Find(defaults, "Default");
            var interfaceId = Find(ModJson.Text(root, "Interface", defaults), "Interface");
            var currentId = Find(ModJson.Text(root, "Current", defaults), "Current");
            var rules = library.Assignments.ToBuilder();
            var npcTables = new Dictionary<byte, (uint Id, string Name)[]>();
            (uint Id, string Name)[] Npcs(byte kind)
            {
                if (!npcTables.TryGetValue(kind, out var table))
                    npcTables[kind] = table = npcNames?.Invoke(kind).Where(entry => entry.Name.Length != 0).ToArray() ?? [];
                return table;
            }
            void Add(string name, string collection, ActorRuleTarget target, int priority)
            {
                if (Find(collection, name) is not { } id || rules.Any(rule => (rule.Target with { NpcAliases = [] }) == target)) return;
                if (target.DataId != 0)
                {
                    var table = Npcs(target.Kind);
                    var npc = table.FirstOrDefault(entry => entry.Id == target.DataId).Name;
                    if (npc is not null)
                        target = target with { NpcAliases = table.Where(entry => entry.Id != target.DataId && entry.Name == npc).Select(entry => entry.Id).ToImmutableArray() };
                    else if (npcNames is not null) warnings.Add($"{name}: NPC name unavailable; kept the saved ID.");
                }
                rules.Add(new(Guid.NewGuid(), name, target, id == Guid.Empty ? null : id, priority));
            }
            foreach (var entry in root.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (entry.Value.ValueKind != JsonValueKind.String || entry.Name is "Default" or "Interface" or "Current") continue;
                var collection = entry.Value.GetString()!;
                if (SpecialAssignment(entry.Name) is { } special)
                    Add(entry.Name, collection, special.Target, special.Priority);
                else if (version == 0)
                    foreach (var gender in new[] { "Male", "Female" })
                        if (ModJson.Get(root, gender + entry.Name).ValueKind == JsonValueKind.Undefined && SpecialAssignment(gender + entry.Name) is { } legacy)
                            Add(gender + entry.Name, collection, legacy.Target, legacy.Priority);
            }
            foreach (var entry in ModJson.Array(ModJson.Get(root, "Individuals")))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var target = IndividualAssignment(entry);
                    var name = ModJson.Text(entry, "Display", ModJson.Text(entry, "PlayerName", "Individual assignment"));
                    if (target is null) { warnings.Add($"{name}: unsupported actor identifier."); continue; }
                    var priority = target.World != 0 || target.OwnerWorld != 0 || target.Index is not null ? 101 : 100;
                    Add(name, ModJson.Text(entry, "Collection"), target, priority);
                }
                catch (Exception error) when (error is InvalidDataException or InvalidOperationException or FormatException or OverflowException)
                { warnings.Add($"Invalid individual assignment: {error.Message}"); }
            }
            if (version == 0 && ModJson.Get(root, "Characters") is { ValueKind: JsonValueKind.Object } characters)
                foreach (var entry in characters.EnumerateObject())
                {
                    ActorRuleTarget? target = null;
                    foreach (byte kind in new byte[] { 9, 8, 2, 3 })
                    {
                        var npc = Npcs(kind).FirstOrDefault(npc => npc.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase));
                        if (npc.Id == 0) continue;
                        target = new(ActorRuleScope.Npcs) { Kind = kind, DataId = npc.Id }; break;
                    }
                    if (target is null) warnings.Add($"{entry.Name}: legacy assignment uses the saved name without a world or NPC ID.");
                    Add(entry.Name, entry.Value.GetString() ?? string.Empty, target ?? new(ActorRuleScope.Character, entry.Name), 100);
                }
            var behavior = ReadAssignmentBehavior(directory, library, warnings);
            return library with
            {
                DefaultAssignment = defaultId == Guid.Empty ? null : defaultId is { } id ? new(id) : library.DefaultAssignment,
                InterfaceCollection = interfaceId ?? library.InterfaceCollection,
                SelectedCollection = currentId is { } current && current != Guid.Empty ? current : library.SelectedCollection,
                Assignments = rules.ToImmutable(),
                Ownership = behavior.Ownership,
                Screens = behavior.Screens,
            };
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or InvalidDataException)
        {
            warnings.Add($"Active collections: {error.Message}");
            return library;
        }
    }

    private (CollectionOwnership Ownership, ScreenCollectionPolicy Screens) ReadAssignmentBehavior(string directory, LibraryState current, ImmutableArray<string>.Builder warnings)
    {
        var path = Path.Combine(directory, "config", "behavior.json");
        var modern = File.Exists(path);
        if (!modern) path = directory + ".json";
        if (!File.Exists(path)) return (current.Ownership, current.Screens);
        try
        {
            using var json = ModJson.Read(path, limits);
            var association = modern ? ModJson.Get(json.RootElement, "CollectionAssociation") : json.RootElement;
            var application = modern ? ModJson.Get(json.RootElement, "ModApplication") : json.RootElement;
            return (new(ModJson.Bool(association, "UseOwnerNameForCharacterCollection", true), ModJson.Bool(association, "UseOwnerForHostiles")),
                new(ModJson.Bool(application, "ShowModsInLobby", true), ModJson.Bool(association, "UseCharacterCollectionInMainWindow", true),
                    ModJson.Bool(association, "UseCharacterCollectionInTryOn", true), ModJson.Bool(association, "UseCharacterCollectionsInCards", true),
                    ModJson.Bool(association, "UseCharacterCollectionInInspect", true), ModJson.Bool(application, "UseNoModsInInspect")));
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or InvalidDataException)
        {
            warnings.Add($"Collection behavior: {error.Message}");
            return (current.Ownership, current.Screens);
        }
    }

    private static (ActorRuleTarget Target, int Priority)? SpecialAssignment(string key)
    {
        if (key == "Yourself") return (new(ActorRuleScope.Self), 90);
        if (key == "NonPlayerChild") return (new(ActorRuleScope.Npcs) { BodyType = 4 }, 80);
        if (key == "NonPlayerElderly") return (new(ActorRuleScope.Npcs) { BodyType = 3 }, 80);
        byte gender = key.StartsWith("Male", StringComparison.Ordinal) ? (byte)1 : key.StartsWith("Female", StringComparison.Ordinal) ? (byte)2 : (byte)0;
        if (gender == 0) return null;
        var name = key[(gender == 1 ? 4 : 6)..];
        if (name == "PlayerCharacter") return (new(ActorRuleScope.Players, Gender: gender), 60);
        if (name == "NonPlayerCharacter") return (new(ActorRuleScope.Npcs, Gender: gender), 60);
        var npc = name.EndsWith("Npc", StringComparison.Ordinal);
        var clan = Array.IndexOf(PenumbraClans, npc ? name[..^3] : name) + 1;
        return clan == 0 ? null : (new ActorRuleTarget(npc ? ActorRuleScope.Npcs : ActorRuleScope.Players, Gender: gender) { Clan = (byte)clan }, 70);
    }

    private static ActorRuleTarget? IndividualAssignment(JsonElement entry)
    {
        static string EnumName(JsonElement value, string[] names)
            => value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty
                : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var id) && id >= 0 && id < names.Length ? names[id] : string.Empty;
        var name = ModJson.Text(entry, "PlayerName");
        var type = EnumName(ModJson.Get(entry, "Type"), ["Invalid", "Player", "Owned", "Special", "Npc", "Retainer", "UnkObject"]);
        var world = checked((ushort)ModJson.UInt(entry, "HomeWorld"));
        if (world == ushort.MaxValue) world = 0;
        if (type == "Player" && !string.IsNullOrWhiteSpace(name)) return new(ActorRuleScope.Character, name, world) { PlayerNameOnly = true };
        if (type == "Retainer" && !string.IsNullOrWhiteSpace(name))
        {
            var retainer = EnumName(ModJson.Get(entry, "Retainer"), ["Both", "Bell", "Mannequin"]);
            return new ActorRuleTarget(ActorRuleScope.Retainers, name)
            { Retainer = retainer switch { "Bell" => RetainerKind.Bell, "Mannequin" => RetainerKind.Mannequin, _ => RetainerKind.Any } };
        }
        if (type == "Special")
        {
            string[] screens = ["CharacterScreen", "ExamineScreen", "FittingRoom", "DyePreview", "Portrait", "Card6", "Card7", "Card8"];
            var value = ModJson.Get(entry, "Special");
            var index = value.ValueKind == JsonValueKind.Number ? value.GetInt32()
                : value.ValueKind != JsonValueKind.String ? -1
                : value.GetString() == "GPosePlayer" ? 201 : 440 + Array.IndexOf(screens, value.GetString());
            return index is 201 or (>= 440 and < 448) ? new ActorRuleTarget(index == 201 ? ActorRuleScope.GPose : ActorRuleScope.Screen) { Index = (ushort)index } : null;
        }
        if (type is not ("Npc" or "Owned")) return null;
        var kind = EnumName(ModJson.Get(entry, "Kind"), ["", "Pc", "BattleNpc", "EventNpc", "", "", "", "", "Mount", "Companion", "", "", "", "", "", "Ornament"]);
        var nativeKind = kind switch { "BattleNpc" => 2, "EventNpc" => 3, "Mount" => 8, "Companion" => 9, "Ornament" => 15, _ => 0 };
        var dataId = checked((uint)ModJson.UInt(entry, "DataId"));
        var objectIndex = checked((ushort)ModJson.UInt(entry, "Index", ushort.MaxValue));
        if (nativeKind == 0 || dataId is 0 or uint.MaxValue || type == "Owned" && string.IsNullOrWhiteSpace(name)) return null;
        return new ActorRuleTarget(type == "Owned" ? ActorRuleScope.Owned : ActorRuleScope.Npcs)
        {
            Kind = (byte)nativeKind, DataId = dataId, Index = objectIndex == ushort.MaxValue ? null : objectIndex,
            OwnerName = type == "Owned" ? name : null, OwnerWorld = type == "Owned" ? world : (ushort)0,
        };
    }
}
