namespace Weave.Core;

public readonly record struct TextureChain(uint Width, uint Height, uint Format, int Mips)
{
    public uint Edge => Math.Max(Width, Height);
    public bool Supported => Width is > 0 and <= 16384 && Height is > 0 and <= 16384
        && Mips > 0 && Mips <= 1 + System.Numerics.BitOperations.Log2(Edge) && LevelBytes(0) > 0;

    // FFXIV Kernel.TextureFormat. BC tail smaller than four pixels still takes one block
    public long LevelBytes(int level)
    {
        long w = Math.Max(1u, Width >> level), h = Math.Max(1u, Height >> level);
        return Format switch
        {
            0x3420 or 0x6120 => ((w + 3) / 4) * ((h + 3) / 4) * 8,
            0x3430 or 0x3431 or 0x6230 or 0x6330 or 0x6432 => ((w + 3) / 4) * ((h + 3) / 4) * 16,
            0x1130 or 0x1131 or 0x1132 or 0x1133 => w * h,
            0x1140 or 0x1240 or 0x1440 or 0x1441 or 0x2140 or 0x7140 => w * h * 2,
            0x1150 or 0x1450 or 0x1451 or 0x2150 or 0x2250 or 0x2350 or 0x7250 or 0x7350 or 0x7450 => w * h * 4,
            0x2260 or 0x2460 => w * h * 8,
            0x2470 => w * h * 16,
            _ => 0
        };
    }

    public long BytesBefore(int count)
    {
        long bytes = 0;
        for (var level = 0; level < count; level++) bytes += LevelBytes(level);
        return bytes;
    }

    public int LevelsToSkip(int limit)
    {
        for (var level = 0; level < Mips; level++)
            if ((Edge >> level) <= limit) return level;
        return 0;
    }
}

public readonly record struct TextureHeader(ushort Width, ushort Height, bool ChangeLod, bool Unsupported, bool VanillaCharacter = false);

public sealed class TextureBudget
{
    public long TotalBytes { get; private set; }
    public long CachedBytes { get; private set; }
    public long Save2048 { get; private set; }
    public long Save1024 { get; private set; }
    public long Save512 { get; private set; }
    public long LowerOnlySave1024 { get; private set; }
    public int Unknown { get; private set; }
    public int UnknownCached { get; private set; }
    public int Reduced { get; private set; }
    public int ChangeLod { get; private set; }
    public int Vanilla { get; private set; }
    public int VanillaChangeLod { get; private set; }
    public int VanillaReduced { get; private set; }
    public int SingleMip { get; private set; }
    public int Mixed { get; private set; }
    public int LowerOnly { get; private set; }
    public int[] SourceSizes { get; } = new int[4];
    public int[] AllocatedSizes { get; } = new int[4];
    public Dictionary<uint, int> Formats { get; } = [];

    private static int Bucket(uint size) => size switch { <= 512 => 0, <= 1024 => 1, <= 2048 => 2, _ => 3 };

    internal void Add(TextureObservation texture, byte levels)
    {
        var chain = new TextureChain(texture.Width, texture.Height, texture.Format, texture.Mips);
        var cached = texture.Source != 0;
        var source = texture.Header;
        var reduced = source.Width != 0 && source.Height != 0 && (source.Width > texture.Width || source.Height > texture.Height);
        if (source.VanillaCharacter)
        {
            Vanilla++;
            if (source.ChangeLod) VanillaChangeLod++;
            if (reduced) VanillaReduced++;
        }
        if (texture.Header.Unsupported || !chain.Supported)
        {
            Unknown++;
            if (cached) UnknownCached++;
            return;
        }
        var bytes = chain.BytesBefore(chain.Mips);
        TotalBytes += bytes;
        if (!cached) return;
        CachedBytes += bytes;
        AllocatedSizes[Bucket(chain.Edge)]++;
        Formats[chain.Format] = Formats.GetValueOrDefault(chain.Format) + 1;
        if (source.Width != 0 && source.Height != 0)
        {
            SourceSizes[Bucket(Math.Max(source.Width, source.Height))]++;
            if (reduced) Reduced++;
        }
        if (source.ChangeLod) ChangeLod++;
        if (chain.Mips == 1) SingleMip++;
        var save1024 = chain.BytesBefore(chain.LevelsToSkip(1024));
        Save2048 += chain.BytesBefore(chain.LevelsToSkip(2048));
        Save1024 += save1024;
        Save512 += chain.BytesBefore(chain.LevelsToSkip(512));
        if ((levels & 6) == 0) return;
        if ((levels & 1) != 0) Mixed++;
        else if ((levels & 8) == 0)
        {
            LowerOnly++;
            LowerOnlySave1024 += save1024;
        }
    }
}
