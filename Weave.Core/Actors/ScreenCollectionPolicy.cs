namespace Weave.Core;

public enum ScreenCollectionContext { None, Lobby, Character, TryOn, Portrait, Card, Inspect, ExamineCard }
public readonly record struct ScreenCharacter(ScreenCollectionContext Context, string? Name = null, ushort World = 0, bool Self = false);

public sealed record ScreenCollectionPolicy(bool Lobby = true, bool CharacterWindow = true, bool TryOn = true, bool Cards = true,
    bool Inspect = true, bool VanillaInspect = false)
{
    public (ActorRuleContext Context, bool Vanilla) Resolve(ActorRuleContext actor, ScreenCharacter screen)
    {
        if (screen.Context == ScreenCollectionContext.Lobby && !Lobby || screen.Context == ScreenCollectionContext.Inspect && VanillaInspect)
            return (actor, true);
        var route = screen.Context switch
        {
            ScreenCollectionContext.Lobby => Lobby, ScreenCollectionContext.Character => CharacterWindow,
            ScreenCollectionContext.TryOn => TryOn, ScreenCollectionContext.Portrait or ScreenCollectionContext.Card => Cards,
            ScreenCollectionContext.Inspect or ScreenCollectionContext.ExamineCard => Inspect, _ => false,
        };
        if (!route) return (actor, false);
        if (!string.IsNullOrWhiteSpace(screen.Name))
            return (actor with { Name = screen.Name, World = screen.World, Player = true, Self = screen.Self }, false);
        return (actor with { Self = screen.Self }, false);
    }
}
