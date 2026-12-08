using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Weave.Appearance.Core;
using Weave.Core;

namespace Weave;

internal sealed unsafe partial class NativeActorRouting
{
    internal IGameGui? ScreenGui { private get; set; }

    internal ScreenCharacter ScreenCollectionCharacter(ActorResourceActor actor)
    {
        var index = actor.Identity.Index;
        if (!framework.IsInFrameworkUpdateThread) return default;
        var native = (GameObject*)actor.Identity.Address;
        if (!client.IsLoggedIn && index is >= 200 and < 208 && native->NameString.Length == 0) return FindLobbyCharacter(index - 200);
        if (index is < 440 or >= 448) return default;

        var agents = AgentModule.Instance();
        if (agents != null)
        {
            foreach (var id in new[] { AgentId.BannerParty, AgentId.BannerMIP })
            {
                var agent = (AgentBannerInterface*)agents->GetAgentByInternalId(id);
                if (agent == null || !agent->AgentInterface.IsAgentActive()) continue;
                if (agent->Data == null) return new(ScreenCollectionContext.Card);
                ref var entry = ref agent->Data->Characters[index - 440];
                return ScreenPlayer(ScreenCollectionContext.Card, entry.Name1.ToString(), entry.WorldId);
            }
        }
        if (client.IsPvPExcludingDen && ScreenGui?.GetAddonByName("PvPMap").Address is { } pvp && pvp != 0 && !((AtkUnitBase*)pvp)->IsVisible)
            return index < 445 ? MatchScreenCustomization((Character*)native, Enumerable.Range(0, 100).Select(slot => slot * 2)) : new(ScreenCollectionContext.Card);
        if (client.TerritoryType == 831 || (ScreenGui?.GetAddonByName("EmjIntro").Address ?? 0) != 0)
            return index == 440 ? FindCurrentScreenPlayer(ScreenCollectionContext.Card)
                : index is <= 443 ? MatchScreenCustomization((Character*)native, [2, 4, 6]) : new(ScreenCollectionContext.Card);

        if (index == 440) return FindCurrentScreenPlayer(ScreenCollectionContext.Character);
        if (index is 442 or 443) return FindCurrentScreenPlayer(ScreenCollectionContext.TryOn);
        if (index == 444) return FindCurrentScreenPlayer(ScreenCollectionContext.Portrait);
        if (index != 441) return default;
        var inspect = AgentInspect.Instance();
        var ui = UIState.Instance();
        if (inspect != null && inspect->CharaView.State != 0 && ui != null)
        {
            var actual = ScreenPlayer(ScreenCollectionContext.Inspect, ui->Inspect.NameString, ui->Inspect.WorldId);
            if (actual.Name is not null) return actual;
        }
        var card = AgentCharaCard.Instance();
        if (card != null && card->AgentInterface.IsAgentActive() && card->Data != null)
        {
            var actual = ScreenPlayer(ScreenCollectionContext.ExamineCard, card->Data->Name.ToString(), card->Data->WorldId);
            if (actual.Name is not null) return actual;
        }
        return (ScreenGui?.GetAddonByName("MiragePrismMiragePlate").Address ?? 0) != 0
            ? FindCurrentScreenPlayer(ScreenCollectionContext.TryOn) : default;
    }

    private static ScreenCharacter FindLobbyCharacter(int index)
    {
        var lobby = AgentLobby.Instance();
        var list = CharaSelectCharacterList.Instance();
        if (lobby != null && list != null)
            foreach (var mapping in list->CharacterMapping)
            {
                if (mapping.ClientObjectIndex != index || mapping.ContentId == 0) continue;
                foreach (var pointer in lobby->LobbyData.CharaSelectEntries)
                {
                    var entry = pointer.Value;
                    if (entry == null || entry->ContentId != mapping.ContentId) continue;
                    return ScreenPlayer(ScreenCollectionContext.Lobby, entry->NameString, entry->HomeWorldId, true);
                }
            }
        return new(ScreenCollectionContext.Lobby, Self: true);
    }

    private ScreenCharacter FindCurrentScreenPlayer(ScreenCollectionContext context)
        => LocalAddress == 0 ? new(context, Self: true) : FromPlayer(context, (Character*)LocalAddress, true);

    private ScreenCharacter MatchScreenCustomization(Character* screen, IEnumerable<int> indices)
    {
        if (manager == null) return new(ScreenCollectionContext.Card);
        ScreenCharacter? match = null;
        var target = new ReadOnlySpan<byte>(&screen->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount);
        if (target[0] == 0) return new(ScreenCollectionContext.Card);
        foreach (var index in indices)
        {
            var candidate = NativeActorMemory.AtIndex(&manager->Objects, index);
            if (candidate == null || candidate->ObjectKind != ObjectKind.Pc) continue;
            var player = (Character*)candidate;
            var values = new ReadOnlySpan<byte>(&player->DrawData.CustomizeData, HumanCustomizationLayout.NativeByteCount);
            if (target[1] != values[1] || !target[4..].SequenceEqual(values[4..])) continue;
            var identity = FromPlayer(ScreenCollectionContext.Card, player, index == 0);
            if (identity.Name is null) continue;
            if (match is { } previous && (previous.World != identity.World || previous.Name != identity.Name))
                return new(ScreenCollectionContext.Card);
            match = identity;
        }
        return match ?? new(ScreenCollectionContext.Card);
    }

    private static ScreenCharacter FromPlayer(ScreenCollectionContext context, Character* player, bool self)
        => ScreenPlayer(context, ((GameObject*)player)->NameString, player->HomeWorld, self);

    private static ScreenCharacter ScreenPlayer(ScreenCollectionContext context, string? name, uint world, bool self = false)
        => world is > 0 and < ushort.MaxValue && !string.IsNullOrWhiteSpace(name)
            ? new(context, name, (ushort)world, self) : new(context, Self: self);
}
