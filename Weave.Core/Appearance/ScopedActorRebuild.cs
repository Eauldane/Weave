using System.Collections.Immutable;

namespace Weave.Appearance.Core;

public sealed record ActorRebuildInputs(int ModelId, int ModelOverride, ImmutableArray<byte> Customize,
    ImmutableArray<ulong> Armor, ImmutableArray<ulong> Weapons, ushort Glasses, byte Flags1, byte Flags2, byte Crests)
{
    public ushort Glasses2 { get; init; }
}
public interface IActorRebuildTarget
{
    ActorRebuildInputs Read();
    void Write(ActorRebuildInputs inputs);
    void Disable();
    void Enable();
    bool HasModel { get; }
}
public static class ScopedActorRebuild
{
    public static ActorRebuildInputs Inputs(ActorRebuildInputs original, AppearanceRebuildFrame frame)
    {
        if (frame.Customize.Length != HumanCustomizationLayout.NativeByteCount || frame.Equipment.Slots.Length != AppearanceModelEncoding.SlotCount) throw new InvalidDataException("Rebuild input is incomplete.");
        return original with
        {
            ModelId = checked((int)frame.ModelId), ModelOverride = checked((int)frame.ModelId), Customize = frame.Customize,
            Armor = frame.Equipment.Slots.Skip(AppearanceModelEncoding.WeaponCount).ToImmutableArray(), Weapons = frame.Equipment.Slots.Take(AppearanceModelEncoding.WeaponCount).ToImmutableArray(),
            Flags1 = (byte)((original.Flags1 & ~1) | ((frame.Visibility & 2) == 0 ? 1 : 0)),
            Flags2 = (byte)((original.Flags2 & ~49) | ((frame.Visibility & 8) == 0 ? 1 : 0) | ((frame.Visibility & 4) != 0 ? 16 : 0) | ((frame.Visibility & 16) == 0 ? 32 : 0)),
            Crests = (byte)((original.Crests & ~63) | ((frame.Equipment.Crests >> 1) & 63)),
        };
    }
    public static void DuringEnable(IActorRebuildTarget actor, ActorRebuildInputs temporary, Action enable)
    {
        var original = actor.Read();
        try { actor.Write(temporary); enable(); }
        finally { actor.Write(original); }
    }
    public static void Execute(IActorRebuildTarget actor, AppearanceRebuildFrame frame)
    {
        var original = actor.Read();
        var temporary = Inputs(original, frame);
        try
        {
            actor.Disable(); actor.Write(temporary); actor.Enable();
            if (!actor.HasModel) throw new InvalidOperationException("Native model creation failed.");
        }
        catch (Exception failure)
        {
            try { actor.Write(original); actor.Disable(); actor.Enable(); }
            catch (Exception recovery) { throw new AggregateException("Actor rebuild and recovery failed.", failure, recovery); }
            throw;
        }
        finally { actor.Write(original); }
    }
}
