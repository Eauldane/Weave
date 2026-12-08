using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed class NativeMetadataPlan
{
    public const string EqpPath = "chara/xls/equipmentparameter/equipmentparameter.eqp";
    public const string CmpPath = "chara/xls/charamake/human.cmp";
    public const ulong DefaultEqp = 0x003FE00070603F00;
    private readonly ImmutableDictionary<(ushort Set, byte Slot), ulong> eqp;
    private readonly ImmutableDictionary<(ushort Set, ushort Race, bool Accessory), (ushort Mask, ushort Value)> eqdp;
    private readonly ImmutableDictionary<(ushort Set, byte Type, ushort Race), ushort> est;
    private readonly ImmutableDictionary<ushort, ulong> gmp;
    private readonly ImmutableDictionary<(byte Clan, byte Attribute), float> rsp;
    private readonly ImmutableArray<GlobalEqpEdit> globals;
    private readonly byte[] eqpDefaults;
    private readonly byte[] cmpDefaults;
    internal byte[] CopyEqpDefaults() => eqpDefaults.ToArray();
    internal byte[] CopyCmpDefaults() => cmpDefaults.ToArray();
    public int Count { get; }
    public bool HasEqp => eqp.Count != 0;
    public bool HasGlobalEqp => !globals.IsEmpty;
    public bool HasRsp => rsp.Count != 0;
    public ShapeAttributePlan ShapeAttributes { get; }

    public NativeMetadataPlan(MetadataBody metadata, byte[]? eqpDefaults = null, byte[]? cmpDefaults = null)
    {
        _ = CanonicalCodec.EncodeBody(metadata); Count = metadata.Edits.Length;
        ShapeAttributes = new(metadata.Edits.OfType<ShpEdit>().ToImmutableArray(), metadata.Edits.OfType<AtrEdit>().ToImmutableArray());
        this.eqpDefaults = eqpDefaults?.ToArray() ?? []; this.cmpDefaults = cmpDefaults?.ToArray() ?? [];
        var equipment = ImmutableDictionary.CreateBuilder<(ushort, byte), ulong>();
        var deformers = new Dictionary<(ushort, ushort, bool), (ushort Mask, ushort Value)>();
        var skeletons = ImmutableDictionary.CreateBuilder<(ushort, byte, ushort), ushort>();
        var gimmicks = ImmutableDictionary.CreateBuilder<ushort, ulong>();
        var scales = ImmutableDictionary.CreateBuilder<(byte, byte), float>();
        var global = ImmutableArray.CreateBuilder<GlobalEqpEdit>();
        foreach (var edit in metadata.Edits)
        {
            switch (edit)
            {
                case ImcEdit: break;
                case EqpEdit e:
                    var mask = EqpMask(e.EquipSlot);
                    if (mask == 0 || (e.Value & ~mask) != 0 || e.SetId >= 10240) throw new InvalidDataException("Invalid EQP edit.");
                    equipment.Add((e.SetId, e.EquipSlot), e.Value); break;
                case EqdpEdit e:
                    var (part, accessory) = EqdpPart(e.EquipSlot); Race(e.GenderRace);
                    var key = (e.SetId, e.GenderRace, accessory); var previous = deformers.GetValueOrDefault(key);
                    var bits = (ushort)(3 << (part * 2)); var value = (ushort)(((e.Material ? 1 : 0) | (e.Model ? 2 : 0)) << (part * 2));
                    deformers[key] = ((ushort)(previous.Mask | bits), (ushort)((previous.Value & ~bits) | value)); break;
                case EstEdit e:
                    if (e.EstType is < 72 or > 75) throw new InvalidDataException("Invalid EST type.");
                    Race(e.GenderRace); skeletons.Add((e.SetId, e.EstType, e.GenderRace), e.SkeletonId); break;
                case GmpEdit e:
                    if (e.SetId >= 10240 || e.RotationA > 1023 || e.RotationB > 1023 || e.RotationC > 1023 || e.UnknownA > 15 || e.UnknownB > 15)
                        throw new InvalidDataException("Invalid GMP edit.");
                    gimmicks.Add(e.SetId, e.Enabled ? 1UL | (e.Animated ? 2UL : 0) | ((ulong)e.RotationA << 2) | ((ulong)e.RotationB << 12)
                        | ((ulong)e.RotationC << 22) | ((ulong)e.UnknownA << 32) | ((ulong)e.UnknownB << 36) : 0); break;
                case RspEdit e:
                    if (e.SubRace is < 1 or > 16 || e.Attribute >= 14 || !float.IsFinite(e.Value)) throw new InvalidDataException("Invalid RSP edit.");
                    scales.Add((e.SubRace, e.Attribute), e.Value); break;
                case GlobalEqpEdit e:
                    if (e.Operation > 9 || (e.Operation < 5 ? e.ConditionSetId == 0 : e.ConditionSetId != 0)) throw new InvalidDataException("Invalid global EQP edit.");
                    global.Add(e); break;
                case AtchEdit e: AttachmentFile.Validate(e); break;
                case ShpEdit or AtrEdit: break;
                default: throw new NotSupportedException("Metadata application is unavailable.");
            }
        }
        eqp = equipment.ToImmutable(); eqdp = deformers.ToImmutableDictionary(); est = skeletons.ToImmutable();
        gmp = gimmicks.ToImmutable(); rsp = scales.ToImmutable(); globals = global.ToImmutable();
        if (HasEqp)
        {
            if (this.eqpDefaults.Length < 8) throw new InvalidDataException("EQP defaults are unavailable.");
            var control = BinaryPrimitives.ReadUInt64LittleEndian(this.eqpDefaults);
            if (this.eqpDefaults.Length < BitOperations.PopCount(control) * 160 * 8) throw new InvalidDataException("Truncated EQP defaults.");
        }
        if (HasRsp && this.cmpDefaults.Length < 0x2C800 + 80 * 0x38) throw new InvalidDataException("CMP defaults are unavailable.");
        foreach (var (clan, attribute) in rsp.Keys)
        {
            var first = attribute < 8 ? (byte)(attribute & ~1) : attribute < 11 ? attribute : (byte)(attribute - 3);
            var last = (byte)(first + (first < 8 ? 1 : 3)); var minimum = Scale(clan, first); var maximum = Scale(clan, last);
            var difference = maximum - minimum;
            var endpoint = difference * (first is 0 or 4 ? 1 : 2.55f) + minimum;
            if (!float.IsFinite(minimum) || !float.IsFinite(maximum) || !float.IsFinite(difference) || !float.IsFinite(endpoint))
                throw new InvalidDataException("RSP range exceeds native float limits.");
        }
    }

    private static void Race(ushort race)
    {
        if (race == 0 || !GameProfile1.IsDefined("GenderRace", race)) throw new InvalidDataException("Invalid gender/race.");
    }
    public static ulong EqpMask(byte slot) => slot switch { 3 => 0xFFFFFF0000000000, 4 => 0xFFFF, 5 => 0xFF000000, 7 => 0xFF0000, 8 => 0xFF00000000, _ => 0 };
    public static (int Part, bool Accessory) EqdpPart(byte slot) => slot switch
    {
        3 => (0, false), 4 => (1, false), 5 => (2, false), 7 => (3, false), 8 => (4, false),
        9 => (0, true), 10 => (1, true), 11 => (2, true), 12 => (3, true), 14 => (4, true),
        _ => throw new InvalidDataException("Invalid EQDP slot."),
    };
    public ushort ApplyEqdp(ushort original, ushort set, ushort race, bool accessory)
        => eqdp.TryGetValue((set, race, accessory), out var edit) ? (ushort)((original & ~edit.Mask) | edit.Value) : original;
    public bool TryEst(ushort set, byte type, ushort race, out ushort value) => est.TryGetValue((set, type, race), out value);
    public bool TryGmp(ushort set, out ulong value) => gmp.TryGetValue(set, out value);
    private ulong EqpValue(ushort set, byte slot)
    {
        if (eqp.TryGetValue((set, slot), out var value)) return value;
        var id = Math.Max(1, (int)set); var block = id / 160;
        if (block >= 64) return DefaultEqp & EqpMask(slot);
        var control = BinaryPrimitives.ReadUInt64LittleEndian(eqpDefaults); var bit = 1UL << block;
        if ((control & bit) == 0) return DefaultEqp & EqpMask(slot);
        var index = BitOperations.PopCount(control & (bit - 1)) * 160 + id % 160;
        return BinaryPrimitives.ReadUInt64LittleEndian(eqpDefaults.AsSpan(index * 8)) & EqpMask(slot);
    }
    public ulong ComposeEqp(ReadOnlySpan<ushort> sets)
    {
        if (sets.Length < 10 || !HasEqp) throw new InvalidOperationException("EQP composition inputs are unavailable.");
        var body = EqpValue(sets[1], 4);
        var head = EqpValue(sets[(body & 0x400) != 0 ? 0 : 1], 3);
        var hands = EqpValue(sets[(body & 0x200) != 0 ? 2 : 1], 5);
        var legsIndex = (body & 0x100) != 0 ? 3 : 1; var legs = EqpValue(sets[legsIndex], 7);
        var feet = EqpValue(sets[(legs & 0x200000) != 0 ? 4 : legsIndex], 8);
        var result = body | head | hands | legs | feet;
        if ((result & 0x04000000) != 0)
        {
            var hide = (result & 0x02000000) != 0 ? (result & 0x40) != 0 : (result & 0x20) != 0;
            result = hide ? (result | 0x10) & ~8UL : result & ~0x18UL;
        }
        if ((result & 0x0400000000) != 0)
            result = (result & 0x0200000000) != 0 || (result & 0x100000) == 0 ? result & ~0xC0000UL : (result | 0x80000) & ~0x40000UL;
        return result;
    }
    public ulong ApplyGlobalEqp(ulong original, ReadOnlySpan<ushort> sets)
    {
        if (sets.Length < 10) throw new InvalidDataException("Equipment slots are incomplete.");
        foreach (var edit in globals)
        {
            var matches = edit.Operation >= 5 || sets[edit.Operation + 5] == edit.ConditionSetId;
            if (!matches) continue;
            original = edit.Operation switch
            {
                0 => original | (0x3C0UL << 40), 1 => original | 0x800UL | (0x20UL << 40),
                2 => original | 0x1000UL | (0x10UL << 24), 3 => original | (0x40UL << 24), 4 => original | (0x20UL << 24),
                5 => original | (0x10000UL << 40), 6 => original | (0x20000UL << 40),
                7 => original & ~(0x1000UL << 40), 8 => original & ~(0x2000UL << 40), 9 => original & ~(0x800UL << 40), _ => original,
            };
        }
        return original;
    }

    private bool HasRange(byte clan, byte first, byte second) => rsp.ContainsKey((clan, first)) || rsp.ContainsKey((clan, second));
    private float Scale(byte clan, byte attribute) => rsp.TryGetValue((clan, attribute), out var value) ? value : BinaryPrimitives.ReadSingleLittleEndian(cmpDefaults.AsSpan(0x2C800 + (((clan - 1) / 2) * 10 + ((clan - 1) & 1)) * 0x38 + attribute * 4));
    private float Range(byte clan, byte min, byte max, uint percent)
    {
        var minimum = Scale(clan, min); var ratio = percent / 100f;
        return (Scale(clan, max) - minimum) * ratio + minimum;
    }
    public bool TryHeight(uint clan, uint gender, uint body, uint height, out float value)
    {
        value = 0; var min = (gender & 1) == 0 ? (byte)0 : (byte)4;
        if (body >= 2 || clan is < 1 or > 16 || !HasRange((byte)clan, min, (byte)(min + 1))) return false;
        value = height == 255 ? 1 : Range((byte)clan, min, (byte)(min + 1), height > 100 ? 0 : height); return true;
    }
    public bool TryTail(uint race, uint gender, uint secondClan, uint body, uint length, out float value)
    {
        value = 0;
        if (race is < 1 or > 8 || body >= 2) return false;
        var clan = (byte)((race - 1) * 2 + 1 + (secondClan < 2 ? secondClan : 0)); var min = (gender & 1) == 0 ? (byte)2 : (byte)6;
        if (!HasRange(clan, min, (byte)(min + 1))) return false;
        value = Range(clan, min, (byte)(min + 1), length); return true;
    }
    public bool TryBust(uint clan, byte gender, uint body, uint size, Span<float> output)
    {
        if (body >= 2 || clan is < 1 or > 16 || (gender & 1) == 0) return false;
        var selected = false;
        for (byte i = 8; i < 14; i++) selected |= rsp.ContainsKey(((byte)clan, i));
        if (!selected) return false;
        if (output.Length < 3) throw new InvalidDataException("Bust output is incomplete.");
        for (byte i = 0; i < 3; i++) output[i] = Range((byte)clan, (byte)(8 + i), (byte)(11 + i), size);
        return true;
    }
}
