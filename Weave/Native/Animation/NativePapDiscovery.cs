using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Weave;

internal sealed class NativePapDiscovery : IDisposable
{
    private readonly PEReader image;
    private readonly Entry[] entries;
    private readonly Dictionary<Entry, Entry> roots = [];
    private readonly record struct Entry(int Begin, int End, int Unwind);

    internal NativePapDiscovery(string executable)
    {
        image = new PEReader(File.OpenRead(executable), PEStreamOptions.PrefetchEntireImage);
        try
        {
            var directory = image.PEHeaders.PEHeader?.ExceptionTableDirectory ?? throw new BadImageFormatException("PAP image has no PE header.");
            if (directory.Size == 0 || directory.Size % 12 != 0) throw new BadImageFormatException("PAP image has no runtime function table.");
            var bytes = Read(directory.RelativeVirtualAddress, directory.Size);
            entries = new Entry[bytes.Length / 12];
            for (var i = 0; i < entries.Length; i++) entries[i] = Parse(bytes.AsSpan(i * 12, 12));
        }
        catch { image.Dispose(); throw; }
    }
    internal int[] Find(int entry)
    {
        var containing = entries.FirstOrDefault(e => e.Begin <= entry && entry < e.End);
        if (containing.End == 0) throw new NotSupportedException("PAP loader has no runtime function boundary.");
        var root = Root(containing); var sites = new List<int>();
        foreach (var range in entries.Where(e => Root(e) == root).OrderBy(e => e.Begin))
        {
            var decoder = Decoder.Create(64, new ByteArrayCodeReader(Read(range.Begin, range.End - range.Begin)), (ulong)range.Begin);
            var instructions = new List<Instruction>();
            while (decoder.IP < (ulong)range.End) { decoder.Decode(out var instruction); instructions.Add(instruction); }
            sites.AddRange(FindSites(instructions, entry));
        }
        if (sites.Count == 0) throw new NotSupportedException("PAP acquisition instruction pattern was not found.");
        return sites.Distinct().Order().ToArray();
    }
    internal static int[] FindSites(IReadOnlyList<Instruction> instructions, int entry)
    {
        var sites = new List<int>();
        for (var i = 0; i + 8 < instructions.Count; i++)
        {
            var path = instructions[i]; var text = instructions[i + 1];
            if (path.Code != Code.Lea_r64_m || path.Op0Register != Register.RDX || text.Code != Code.Lea_r64_m || text.Op0Register != Register.RCX) continue;
            if (instructions[i + 2].Mnemonic != Mnemonic.Call || instructions[i + 4].Mnemonic != Mnemonic.Call) continue;
            if (!SameReceiver(text, instructions[i + 3]) || !SameReceiver(text, instructions[i + 5])) continue;
            sites.Add(checked((int)instructions[i + 2].IP - entry));
        }
        return sites.ToArray();
    }
    private static bool SameReceiver(Instruction first, Instruction next)
        => next.Code == Code.Lea_r64_m && next.Op0Register == Register.RCX && first.MemoryBase == next.MemoryBase
            && first.MemoryIndex == next.MemoryIndex && first.MemoryIndexScale == next.MemoryIndexScale && first.MemoryDisplacement64 == next.MemoryDisplacement64;
    private Entry Root(Entry entry)
    {
        if (roots.TryGetValue(entry, out var cached)) return cached;
        var current = entry; var visited = new HashSet<int>();
        while (visited.Add(current.Unwind))
        {
            var header = Read(current.Unwind, 4);
            if ((header[0] >> 3 & 4) == 0) { roots[entry] = current; return current; }
            current = Parse(Read(checked(current.Unwind + 4 + ((header[2] + 1) & ~1) * 2), 12));
        }
        throw new BadImageFormatException("Cyclic PAP unwind chain.");
    }
    private byte[] Read(int rva, int length) => image.GetSectionData(rva).GetContent(0, length).ToArray();
    private static Entry Parse(ReadOnlySpan<byte> bytes) => new(BinaryPrimitives.ReadInt32LittleEndian(bytes), BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]));
    public void Dispose() => image.Dispose();
}
