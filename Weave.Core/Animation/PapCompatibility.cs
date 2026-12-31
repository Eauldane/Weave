using System.Collections.Immutable;

namespace Weave.Core;

public readonly record struct AnimationMapper(uint ModelId, int Dictionary, int Bones);
public sealed record AnimationSkeleton(uint ModelId, int Bones, ImmutableArray<AnimationMapper> Mappers)
{
    internal int? Capacity(uint source)
    {
        if (source == ModelId) return Bones;
        int? capacity = null;
        foreach (var mapper in Mappers)
            if (mapper.ModelId == source)
                capacity = Math.Min(capacity ?? int.MaxValue, mapper.Bones);
        return capacity;
    }
}

public readonly record struct PapDecision(string Content, ushort ModelId, int RequiredBones, int? AvailableBones, string Result)
{
    internal bool Allowed => Result is "Fits" or "Standard";
}

internal sealed record PapCompatibility(string Content, PapRequirements Requirements)
{
    internal static bool IsBody(string path)
        => path.EndsWith(".pap", StringComparison.Ordinal)
            && path.StartsWith("chara/human/", StringComparison.Ordinal)
            && path.Contains("/animation/a", StringComparison.Ordinal);

    internal PapDecision Check(ActorResourceSelection selection, Func<ActorModelCreation, AnimationSkeleton?>? readAttachedSkeleton)
    {
        var (id, required) = Requirements;
        AnimationSkeleton? skeleton = null;
        if (!selection.Creating && selection.Model is { Expired: false, Creation: { } creation, Actor.IsAlive: true } model)
        {
            skeleton = model.Skeleton;
            if (skeleton == null && required > StandardCapacity(id))
                skeleton = readAttachedSkeleton?.Invoke(creation);
        }
        var available = skeleton?.Capacity(id);
        string result;
        if (required <= 0) result = "Unreadable";
        else if (available.HasValue) result = required <= available.Value ? "Fits" : "TooSmall";
        else if (skeleton != null) result = "MissingMapper";
        else result = required <= StandardCapacity(id) ? "Standard" : "Unconfirmed";
        return new(Content, id, required, available, result);
    }
    
    private static int StandardCapacity(ushort id) => id switch
    {
        101 or 201 or 501 or 601 or 701 or 801 or 901 or 1301 or 1401 or 1501 or 1601 => 105,
        301 or 401 or 1001 or 1101 or 1201 or 1701 or 1801 => 101,
        _ => 0,
    };
}
