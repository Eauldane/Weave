using System.Collections.Immutable;

namespace Weave.Appearance.Core;

public readonly record struct AppearanceParameterWrite(bool Decal, int Offset, float Value);
public sealed class AppearanceParameterPlan
{
    private readonly ImmutableArray<AppearanceParameterWrite> writes;
    internal AppearanceParameterPlan(ImmutableArray<AppearanceParameterWrite> writes) => this.writes = writes;
    public bool HasValues => writes.Length != 0;
    public bool Ready(ReadOnlySpan<float> customize, ReadOnlySpan<float> decal)
    {
        foreach (var write in writes)
            if (write.Decal ? decal.Length < AppearanceParameterBuffer.DecalFloats : customize.Length < AppearanceParameterBuffer.CustomizeFloats) return false;
        return true;
    }
    public bool Matches(ReadOnlySpan<float> customize, ReadOnlySpan<float> decal)
    {
        if (!Ready(customize, decal)) return false;
        foreach (var write in writes)
            if (BitConverter.SingleToInt32Bits((write.Decal ? decal : customize)[write.Offset]) != BitConverter.SingleToInt32Bits(write.Value)) return false;
        return true;
    }
}
