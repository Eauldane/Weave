using System.Runtime.CompilerServices;

namespace Weave.Core;

public sealed class LodDistance(int percent = LodDistance.Balanced, bool keepSelfNative = true, int vanillaPercent = LodDistance.Native)
{
    public const int Minimum = 20, Balanced = 60, Native = 100;
    public int Percent { get; } = Math.Clamp(percent, Minimum, Native);
    public int VanillaPercent { get; } = Math.Clamp(vanillaPercent, Minimum, Native);
    public bool KeepSelfNative { get; } = keepSelfNative;

    private sealed class History { internal volatile byte Level, VanillaLevel; }
    private readonly ConditionalWeakTable<ActorResourceActor, History> history = new();

    public static bool IsVanillaModelPath(ReadOnlySpan<byte> path)
        => (path.StartsWith("chara/human/c"u8) || path.StartsWith("chara/equipment/e"u8) || path.StartsWith("chara/accessory/a"u8))
            && path.EndsWith(".mdl"u8) && path.IndexOf("/model/"u8) >= 0;

    public static (float First, float Second) Thresholds(float radius, int percent)
    {
        var scale = (1 + radius) * percent / 100;
        return (7.5f * scale, 25f * scale);
    }

    public byte Select(ActorResourceActor? actor, float distanceSquared, float radius, byte native, bool vanilla = false)
    {
        var distancePercent = vanilla ? VanillaPercent : Percent;
        if (distancePercent == Native || native >= 2 || actor is not { IsAlive: true }
            || actor.Identity.Index is < 0 or >= 200 || (KeepSelfNative && actor.Identity.Index == 0)
            || !float.IsFinite(distanceSquared) || distanceSquared < 0 || !float.IsFinite(radius) || radius < 0)
            return native;

        var state = history.GetValue(actor, static _ => new());
        var previous = vanilla ? state.VanillaLevel : state.Level;
        var (first, second) = Thresholds(radius, distancePercent);
        // Move 5% closer before restoring detail to avoid flicker at either boundary
        if (previous >= 1) first *= 0.95f;
        if (previous >= 2) second *= 0.95f;
        var level = distanceSquared > second * second ? (byte)2 : distanceSquared > first * first ? (byte)1 : (byte)0;
        if (vanilla) state.VanillaLevel = level;
        else state.Level = level;
        return Math.Max(native, level);
    }
}
