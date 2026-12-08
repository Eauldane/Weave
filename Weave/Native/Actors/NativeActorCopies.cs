using System.Collections.Concurrent;
using System.Collections.Immutable;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Weave.Core;

namespace Weave;

internal sealed unsafe partial class NativeActorRouting
{
    private readonly ActorCopyLinks copies = new();
    private readonly ConcurrentDictionary<ActorResourceActor, (string Name, bool IsMannequin)> mannequinNames = [];
    internal ActorRuleContext RuleContext(ActorResourceActor actor)
    {
        var character = (Character*)actor.Identity.Address;
        var context = NativeActorRuleMemory.Read(character, client.IsGPosing,
            (Character*)NativeOwnedActorMemory.Owner((GameObject*)character, manager == null ? null : &manager->Objects, Ownership.IncludeHostiles),
            humanModels.Contains((uint)character->ModelContainer.ModelCharaId));
        if (context.Kind == (byte)ObjectKind.EventNpc && mannequinIds.Contains(context.DataId) && context.Name.Length > 0)
        {
            var known = mannequinNames.GetValueOrDefault(actor);
            if (framework.IsInFrameworkUpdateThread && known.Name != context.Name
                && ((GameObject*)character)->GetName().ToString() is { Length: > 0 } gameName)
                known = mannequinNames[actor] = (context.Name, !context.Name.Equals(gameName, StringComparison.Ordinal));
            if (known.IsMannequin && known.Name == context.Name) context = context with { Retainer = RetainerKind.Mannequin };
        }
        return copies.Context(actor, context);
    }
    internal void RecordCopy(nint targetAddress, nint sourceAddress)
    {
        if (!NativeOwnedActorMemory.Identity((GameObject*)targetAddress, manager == null ? null : &manager->Objects, out var identity)) return;
        var target = Registry.Observe(identity); var source = ObserveNative((GameObject*)sourceAddress);
        if (source is null || !copies.Set(target, source, RuleContext(source))) return;
        UpdateOwnership(target); Observed?.Invoke(target);
        Copied?.Invoke(target.Identity, source.Identity);
    }
    internal ActorCopyLink[] CopyLinks() => copies.All();
    internal nint LocalAddress => manager == null ? 0 : (nint)NativeActorMemory.AtIndex(&manager->Objects, 0);
    internal void RecordConstructed(int index, nint source)
        => RecordCopy((nint)NativeCopyMemory.Constructed(manager == null ? null : &manager->Objects, index), source);
    private void RecoverCopies(ImmutableArray<ActorResourceActor> observed)
    {
        if (!client.IsGPosing) return;
        var originals = observed.Where(a => a.Identity.Index < 200 && IsCurrent(a)).Select(a => (Actor: a, Context: RuleContext(a))).ToArray();
        foreach (var copy in observed.Where(a => a.Identity.Index is >= 200 and < 440 && IsCurrent(a) && copies.Find(a) is null))
        {
            var current = NativeActorRuleMemory.Read((Character*)copy.Identity.Address, true);
            if (current.Name.Length == 0) continue;
            var matches = originals.Where(a => a.Context.Name == current.Name && a.Context.Player == current.Player
                && (current.World == 0 || a.Context.World == current.World)).Take(2).ToArray();
            if (matches.Length == 1) RecordCopy(copy.Identity.Address, matches[0].Actor.Identity.Address);
        }
    }
}
