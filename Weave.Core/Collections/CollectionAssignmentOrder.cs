namespace Weave.Core;

public static class CollectionAssignmentOrder
{
    public static bool IsIndividual(this ActorRuleTarget target)
        => target.Scope == ActorRuleScope.Character || target.DataId != 0 || target.Index is not null
            || target.Scope == ActorRuleScope.Retainers && target.Name.Length != 0;

    public static IOrderedEnumerable<CollectionRule> InAssignmentOrder(this IEnumerable<CollectionRule> rules)
        => rules.OrderByDescending(rule => Rank(rule.Target))
            .ThenByDescending(rule => rule.Target.World != 0 || rule.Target.OwnerWorld != 0).ThenByDescending(rule => rule.Priority);

    private static int Rank(ActorRuleTarget target)
        => target.IsIndividual() ? 100 : target.Scope == ActorRuleScope.Self ? 90
            : target.BodyType != 0 ? 80 : target.Clan != 0 || target.Race != 0 ? 70
            : target.Scope == ActorRuleScope.All ? 0 : 60;
}
