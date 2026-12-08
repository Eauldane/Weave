using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public static class AppearanceParameterBuffer
{
    public const int CustomizeFloats = 28;
    public const int DecalFloats = 4;
    private static readonly (int Offset, int Count, bool Color, bool Decal)[] Fields =
    [
        (0, 3, true, false), (3, 1, false, false), (4, 4, true, false), (8, 3, true, false),
        (12, 3, true, false), (16, 3, true, false), (20, 3, true, false), (24, 3, true, false),
        (11, 1, false, false), (15, 1, false, false), (0, 4, true, true), (19, 1, false, false), (23, 1, false, false),
    ];

    public static AppearanceParameterPlan Prepare(ParametersBody parameters)
    {
        var customize = new float[CustomizeFloats]; var decal = new float[DecalFloats]; Apply(parameters, customize, decal);
        var writes = ImmutableArray.CreateBuilder<AppearanceParameterWrite>();
        foreach (var parameter in parameters.Parameters.Where(p => p.Apply))
        {
            var field = Fields[parameter.Id]; var source = field.Decal ? decal : customize;
            for (var component = 0; component < field.Count; component++) writes.Add(new(field.Decal, field.Offset + component, source[field.Offset + component]));
        }
        return new(writes.ToImmutable());
    }

    public static ParametersBody Capture(ReadOnlySpan<float> customize, ReadOnlySpan<float> decal, bool apply = false)
    {
        Sizes(customize.Length, decal.Length);
        return CaptureAvailable(customize, decal, apply);
    }

    public static ParametersBody CaptureAvailable(ReadOnlySpan<float> customize, ReadOnlySpan<float> decal, bool apply = false)
    {
        AvailableSizes(customize.Length, decal.Length);
        var parameters = ImmutableArray.CreateBuilder<AppearanceParameter>(Fields.Length);
        for (byte id = 0; id < Fields.Length; id++)
        {
            var field = Fields[id]; var source = field.Decal ? decal : customize;
            if (source.IsEmpty) continue;
            var values = ImmutableArray.CreateBuilder<float>(field.Count);
            for (var component = 0; component < field.Count; component++)
            {
                var value = source[field.Offset + component];
                values.Add(field.Color && component < 3 ? Root(value) : value);
            }
            parameters.Add(new(id, apply, values.ToImmutable()));
        }
        var result = new ParametersBody(parameters.ToImmutable()); CanonicalCodec.EncodeBody(result); return result;
    }

    public static void Apply(ParametersBody parameters, Span<float> customize, Span<float> decal)
    {
        AvailableSizes(customize.Length, decal.Length); CanonicalCodec.EncodeBody(parameters);
        Span<float> plannedCustomize = stackalloc float[customize.IsEmpty ? 0 : CustomizeFloats]; Span<float> plannedDecal = stackalloc float[decal.IsEmpty ? 0 : DecalFloats];
        if (!customize.IsEmpty) customize[..CustomizeFloats].CopyTo(plannedCustomize);
        if (!decal.IsEmpty) decal[..DecalFloats].CopyTo(plannedDecal);
        foreach (var parameter in parameters.Parameters)
        {
            if (!parameter.Apply) continue;
            var field = Fields[parameter.Id]; var target = field.Decal ? plannedDecal : plannedCustomize;
            if (target.IsEmpty) throw new InvalidDataException("Appearance parameter buffer is unavailable.");
            for (var component = 0; component < field.Count; component++)
            {
                var value = parameter.Values[component];
                var converted = field.Color && component < 3 ? Square(value) : value;
                if (!float.IsFinite(converted)) throw new InvalidDataException("Appearance parameter exceeds the native range.");
                target[field.Offset + component] = converted;
            }
        }
        plannedCustomize.CopyTo(customize); plannedDecal.CopyTo(decal);
    }

    private static void Sizes(int customize, int decal)
    {
        if (customize < CustomizeFloats || decal < DecalFloats) throw new InvalidDataException("Appearance parameter buffer is unavailable or truncated.");
    }
    private static void AvailableSizes(int customize, int decal)
    {
        if (customize != 0 && customize < CustomizeFloats || decal != 0 && decal < DecalFloats)
            throw new InvalidDataException("Appearance parameter buffer is truncated.");
    }
    private static float Square(float value) => value < 0 ? -value * value : value * value;
    private static float Root(float value) => value < 0 ? -MathF.Sqrt(-value) : MathF.Sqrt(value);
}
