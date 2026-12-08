namespace Weave.Core;

public sealed record ActorCopyLink(ActorResourceActor Copy, ActorResourceActor Source, ActorRuleContext Identity);

public sealed class ActorCopyLinks
{
    private readonly object gate = new();
    private readonly Dictionary<long, ActorCopyLink> links = [];
    public bool Set(ActorResourceActor copy, ActorResourceActor source, ActorRuleContext identity)
    {
        lock (gate)
        {
            if (!copy.IsAlive || !source.IsAlive || copy == source || copy.Identity.Index is < 200 or >= 448) return false;
            for (var current = source; links.TryGetValue(current.Generation, out var parent); current = parent.Source)
                if (parent.Source == copy) return false;
            links[copy.Generation] = new(copy, source, identity); return true;
        }
    }
    public ActorCopyLink? Find(ActorResourceActor copy)
    {
        lock (gate) return copy.IsAlive ? links.GetValueOrDefault(copy.Generation) : null;
    }
    public void Refresh(ActorResourceActor source, ActorRuleContext identity)
    {
        lock (gate)
            foreach (var link in links.Values.Where(link => link.Source == source).ToArray())
                links[link.Copy.Generation] = link with { Identity = identity };
    }
    public ActorRuleContext Context(ActorResourceActor copy, ActorRuleContext current)
    {
        var link = Find(copy);
        return link is null ? current : current with
        {
            Name = link.Identity.Name, World = link.Identity.World, Self = link.Identity.Self, Player = link.Identity.Player,
            Job = current.Job == 0 ? link.Identity.Job : current.Job,
            Race = current.Race == 0 ? link.Identity.Race : current.Race,
            Gender = current.Race == 0 ? link.Identity.Gender : current.Gender,
            Clan = current.Race == 0 ? link.Identity.Clan : current.Clan,
            BodyType = current.Race == 0 ? link.Identity.BodyType : current.BodyType,
            Kind = link.Identity.Kind, DataId = link.Identity.DataId, Retainer = link.Identity.Retainer,
            OwnerName = link.Identity.OwnerName, OwnerWorld = link.Identity.OwnerWorld,
        };
    }
    public void Prune()
    {
        lock (gate) foreach (var key in links.Where(p => !p.Value.Copy.IsAlive).Select(p => p.Key).ToArray()) links.Remove(key);
    }
    public void Clear() { lock (gate) links.Clear(); }
    public ActorCopyLink[] All() { lock (gate) return links.Values.Where(link => link.Copy.IsAlive).ToArray(); }
}
