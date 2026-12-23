namespace Weave.Core;

[Flags]
public enum ShaderOverrides
{
    None = 0,
    Skin = 1,
    Stockings = 2,
    Legacy = 4,
    Iris = 8,
    Glass = 16,
    Transparency = 32,
    Tattoo = 64,
    Mask = 128,
    Other = 256,
    MaterialPass = Glass | Transparency | Tattoo | Mask,
    MeshPass = Iris | Stockings | Mask,
}

internal sealed class ShaderOverrideTracker
{
    private readonly Dictionary<long, ShaderOverrides> retained = [];
    private volatile ShaderOverrides current;
    internal ShaderOverrides Current => current;

    internal void Register(NativeFileSnapshot snapshot)
    {
        var slots = ShaderOverrides.None;
        foreach (var path in snapshot.Files.Keys)
        {
            if (!path.EndsWith(".shpk", StringComparison.Ordinal)) continue;
            slots |= Path.GetFileName(path) switch
            {
                "skin.shpk" => ShaderOverrides.Skin,
                "characterstockings.shpk" => ShaderOverrides.Stockings,
                "characterlegacy.shpk" => ShaderOverrides.Legacy,
                "iris.shpk" => ShaderOverrides.Iris,
                "characterglass.shpk" => ShaderOverrides.Glass,
                "charactertransparency.shpk" => ShaderOverrides.Transparency,
                "charactertattoo.shpk" => ShaderOverrides.Tattoo,
                "characterocclusion.shpk" or "hairmask.shpk" => ShaderOverrides.Mask,
                _ => ShaderOverrides.Other,
            };
        }
        if (slots == ShaderOverrides.None) return;
        retained.Add(snapshot.Revision, slots);
        current |= slots;
    }

    internal void Forget(long revision)
    {
        if (!retained.Remove(revision)) return;
        var slots = ShaderOverrides.None;
        foreach (var value in retained.Values) slots |= value;
        current = slots;
    }
}
