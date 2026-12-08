using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using CommonSync.Contracts;

namespace Weave.Core;

public sealed record GeneratedMetadataFile(string GamePath, byte[] Data);
public sealed record CompiledMetadataCollection(NativeMetadataPlan Plan, ImmutableArray<GeneratedMetadataFile> Files);
public static class MetadataCollectionCompiler
{
    public static CompiledMetadataCollection Compile(EffectiveCollection collection, Func<string, byte[]?> readGameFile)
    {
        var redirects = collection.Files.ToDictionary(f => f.GamePath, StringComparer.Ordinal);
        byte[] Read(string path)
        {
            byte[]? bytes;
            if (redirects.TryGetValue(path, out var redirect))
                bytes = redirect.Kind == LocalRedirectKind.SourceFile ? File.ReadAllBytes(redirect.Target) : readGameFile(redirect.Target);
            else bytes = readGameFile(path);
            return bytes ?? throw new FileNotFoundException("Metadata source file is unavailable.", path);
        }
        var eqp = collection.Metadata.Edits.Any(e => e is EqpEdit) ? Read(NativeMetadataPlan.EqpPath) : null;
        var cmp = collection.Metadata.Edits.Any(e => e is RspEdit) ? Read(NativeMetadataPlan.CmpPath) : null;
        var plan = new NativeMetadataPlan(collection.Metadata, eqp, cmp);
        var generated = ImmutableArray.CreateBuilder<GeneratedMetadataFile>();
        foreach (var group in collection.Metadata.Edits.OfType<ImcEdit>().GroupBy(e => GameImcDefaults.GamePath(e.Key)))
            generated.Add(new(group.Key, ApplyImc(Read(group.Key), group)));
        foreach (var group in collection.Metadata.Edits.OfType<AtchEdit>().GroupBy(e => AttachmentFile.GamePath(e.GenderRace)))
            generated.Add(new(group.Key, AttachmentFile.Apply(Read(group.Key), group)));
        return new(plan, generated.ToImmutable());
    }

    public static byte[] ApplyImc(ReadOnlySpan<byte> source, IEnumerable<ImcEdit> edits)
    {
        if (source.Length < 4) throw new InvalidDataException("Truncated IMC header.");
        var oldCount = BinaryPrimitives.ReadUInt16LittleEndian(source); var mask = BinaryPrimitives.ReadUInt16LittleEndian(source[2..]);
        var parts = BitOperations.PopCount(mask); var stride = parts * 6;
        if (parts == 0 || source.Length < 4 + (oldCount + 1) * stride) throw new InvalidDataException("Truncated IMC entries.");
        var rows = edits.ToArray(); var newCount = rows.Length == 0 ? oldCount : Math.Max(oldCount, rows.Max(e => (int)e.Key.Variant));
        var next = new byte[Math.Max(source.Length, 4 + (newCount + 1) * stride)]; source.CopyTo(next);
        BinaryPrimitives.WriteUInt16LittleEndian(next, (ushort)newCount);
        for (var i = oldCount + 1; i <= newCount; i++) source.Slice(4, stride).CopyTo(next.AsSpan(4 + i * stride));
        foreach (var edit in rows)
        {
            var part = edit.Key.EquipSlot switch { 0 or 3 or 9 => 0, 4 or 10 => 1, 5 or 11 => 2, 7 or 12 => 3, 8 or 14 => 4, _ => -1 };
            if (part < 0 || part >= parts || (mask & (1 << part)) == 0 || edit.Value.AttributeMask > 1023 || edit.Value.SoundId > 63)
                throw new InvalidDataException("IMC edit cannot be represented by this file.");
            var target = next.AsSpan(4 + edit.Key.Variant * stride + part * 6, 6);
            target[0] = edit.Value.MaterialId; target[1] = edit.Value.DecalId;
            BinaryPrimitives.WriteUInt16LittleEndian(target[2..], (ushort)(edit.Value.AttributeMask | (edit.Value.SoundId << 10)));
            target[4] = edit.Value.VfxId; target[5] = edit.Value.MaterialAnimationId;
        }
        return next;
    }
}
