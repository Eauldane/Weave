using System.Collections.Immutable;

namespace Weave.Core;

public enum ActorRuleScope { Character, Self, Players, Npcs, Owned, GPose, Screen, All, Retainers }
public enum RetainerKind : byte { Any, Bell, Mannequin }
public readonly record struct ActorRuleContext(string Name, ushort World, uint Job, bool Self, bool Player, bool Owned, bool GPose, bool Screen, byte Gender, byte Race)
{
    public byte Clan { get; init; }
    public byte BodyType { get; init; }
    public byte Face { get; init; }
    public byte Kind { get; init; }
    public uint DataId { get; init; }
    public ushort Index { get; init; }
    public string? OwnerName { get; init; }
    public ushort OwnerWorld { get; init; }
    public RetainerKind Retainer { get; init; }
}
public sealed record ActorRuleTarget(ActorRuleScope Scope, string Name = "", ushort World = 0, uint Job = 0, byte Gender = 0, byte Race = 0)
{
    public byte Clan { get; init; }
    public byte BodyType { get; init; }
    public byte Kind { get; init; }
    public uint DataId { get; init; }
    public ImmutableArray<uint> NpcAliases { get; init; } = [];
    public ushort? Index { get; init; }
    public string? OwnerName { get; init; }
    public ushort OwnerWorld { get; init; }
    public bool PlayerNameOnly { get; init; }
    public RetainerKind Retainer { get; init; }
    public bool Matches(ActorRuleContext actor)
        => (Scope switch
        {
            ActorRuleScope.Character => (!PlayerNameOnly || actor.Player) && Name.Length > 0 && Name.Equals(actor.Name, StringComparison.OrdinalIgnoreCase),
            ActorRuleScope.Self => actor.Self, ActorRuleScope.Players => actor.Player, ActorRuleScope.Npcs => !actor.Player,
            ActorRuleScope.Owned => actor.Owned, ActorRuleScope.GPose => actor.GPose, ActorRuleScope.Screen => actor.Screen,
            ActorRuleScope.Retainers => actor.Retainer != RetainerKind.Any && (Retainer == RetainerKind.Any || Retainer == actor.Retainer)
                && (Name.Length == 0 || Name.Equals(actor.Name, StringComparison.OrdinalIgnoreCase)),
            ActorRuleScope.All => true, _ => false,
        }) && (World == 0 || World == actor.World) && (Job == 0 || Job == actor.Job)
           && (Gender == 0 || actor.Race != 0 && Gender == actor.Gender + 1) && (Race == 0 || Race == actor.Race)
           && (Clan == 0 || Clan == actor.Clan) && (BodyType == 0 || BodyType == actor.BodyType)
           && (Kind == 0 || Kind == actor.Kind) && (DataId == 0 || DataId == actor.DataId || NpcAliases.Contains(actor.DataId))
           && (Index is null || Index == actor.Index)
           && (OwnerName is null || OwnerName.Equals(actor.OwnerName, StringComparison.OrdinalIgnoreCase))
           && (OwnerWorld == 0 || OwnerWorld == actor.OwnerWorld);
}
public sealed record CollectionRule(Guid Id, string Name, ActorRuleTarget Target, Guid? Collection, int Priority = 0, bool Enabled = true);
public static class AutomationDesign
{
    public static readonly Guid Game = new("dd398cf9-0175-4591-95c3-5988984e1858");
    public static readonly Guid Quick = new("5f8bddab-c0df-4623-9fed-f3c99010eeec");
    public static readonly Guid Random = new("836e5ff7-ca08-4bd9-bbf3-8f964f1d9a40");
    public static string? Name(Guid id) => id == Game ? "Game appearance" : id == Quick ? "Quick design" : id == Random ? "Random design" : null;
}
public sealed record DesignRuleEntry(byte Fields = 31, uint Job = 0, int? Gearset = null)
{
    public string RandomFilter { get; init; } = string.Empty;
    public bool RerollOnRedraw { get; init; }
    public bool AvoidRepeats { get; init; } = true;
    public bool Matches(ActorRuleContext actor, int? gearset)
        => Fields != 0 && (Gearset is { } gear ? actor.Self && gear == gearset : Job == 0 || Job == actor.Job);
}
public sealed record DesignRule(Guid Id, string Name, ActorRuleTarget Target, ImmutableArray<Guid> Designs, int Priority = 0, bool Enabled = true, bool RevertOnExit = true)
{
    public ImmutableArray<uint> Jobs { get; init; } = [];
    public int? Gearset { get; init; }
    public ImmutableDictionary<Guid, DesignRuleEntry> Entries { get; init; } = ImmutableDictionary<Guid, DesignRuleEntry>.Empty;
    public bool RespectManual { get; init; } = true;
    public bool UnlockedOnly { get; init; }
    public bool Matches(ActorRuleContext actor, int? gearset) => Target.Matches(actor)
        && (Jobs.IsDefaultOrEmpty || Jobs.Contains(actor.Job))
        && (Gearset is null || actor.Self && Gearset == gearset);
}
