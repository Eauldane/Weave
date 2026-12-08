using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public readonly record struct MaterialAddress(byte DrawObject, byte Slot, byte Material)
{
    public uint Key => (uint)(DrawObject << 24 | Slot << 16 | Material << 8);
}
public readonly record struct MaterialTextureBinding(MaterialAddress Address, nint Model, nint Slot, nint Material, nint Texture, byte Mode)
{
    public bool SameTarget(MaterialTextureBinding other) => Address == other.Address && Model == other.Model && Slot == other.Slot && Material == other.Material && Mode == other.Mode;
}
public interface IMaterialTextureAccess
{
    MaterialTextureBinding Resolve(MaterialAddress address);
    ushort[] Read(nint texture);
    ushort[] Game(MaterialTextureBinding binding);
    nint Create(ReadOnlySpan<ushort> table);
    void AddRef(nint texture);
    void Release(nint texture);
    bool Exchange(MaterialTextureBinding binding, nint expected, nint replacement);
}
public sealed class MaterialPreview(IMaterialTextureAccess textures) : IDisposable
{
    private sealed record Entry(MaterialTextureBinding Binding, nint Original, nint Written, ImmutableDictionary<byte, MaterialRow> Rows);
    private sealed class Stage(Entry entry, nint previous)
    {
        public Entry Entry = entry;
        public nint Previous = previous;
        public bool Committed;
    }
    private readonly Dictionary<MaterialAddress, Entry> entries = [];

    public int Refresh(MaterialsBody materials)
    {
        var pending = ImmutableArray.CreateBuilder<MaterialRow>(); var changed = 0;
        foreach (var group in materials.Rows.Where(r => (r.Flags & 1) != 0).GroupBy(r => new MaterialAddress(r.DrawObject, r.Slot, r.Material)))
        {
            MaterialTextureBinding binding;
            try { binding = textures.Resolve(group.Key); }
            catch (InvalidOperationException)
            {
                if (entries.TryGetValue(group.Key, out var missing)) Forget(missing);
                continue;
            }
            var existing = Existing(binding);
            var compatible = group.Where(r => r.Mode == binding.Mode).ToArray();
            if (compatible.Length == 0 || existing is not null && compatible.All(r => Contains(existing, r))) continue;
            pending.AddRange(compatible); changed++;
        }
        if (pending.Count != 0) Apply(new(pending.ToImmutable()));
        return changed;
    }

    private static bool Contains(Entry entry, MaterialRow requested)
    {
        if ((requested.Flags & 2) != 0) return !entry.Rows.ContainsKey(requested.Row);
        if (!entry.Rows.TryGetValue(requested.Row, out var current) || current.Mode != requested.Mode || (current.ValueMask & requested.ValueMask) != requested.ValueMask
            || requested.SphereMapIndex.HasValue && current.SphereMapIndex != requested.SphereMapIndex) return false;
        var oldIndex = 0; var newIndex = 0;
        for (var field = 0; field < 19; field++)
        {
            var bit = 1u << field;
            if ((requested.ValueMask & bit) != 0 && BitConverter.SingleToInt32Bits(current.Values[oldIndex]) != BitConverter.SingleToInt32Bits(requested.Values[newIndex++])) return false;
            if ((current.ValueMask & bit) != 0) oldIndex++;
        }
        return true;
    }

    public void Apply(MaterialsBody materials)
    {
        MaterialColorTable.Validate(materials);
        var stages = new List<Stage>();
        try
        {
            foreach (var group in materials.Rows.Where(r => (r.Flags & 1) != 0).GroupBy(r => new MaterialAddress(r.DrawObject, r.Slot, r.Material)))
            {
                var binding = textures.Resolve(group.Key);
                var previous = Existing(binding);
                var rows = group.ToArray();
                var current = textures.Read(binding.Texture);
                var game = rows.Any(r => (r.Flags & 2) != 0) ? textures.Game(binding) : [];
                var next = MaterialColorTable.Apply(current, game, rows, binding.Mode);
                var written = textures.Create(next);
                if (written == 0) throw new InvalidOperationException("Color table creation failed.");
                var original = previous?.Original ?? binding.Texture;
                textures.AddRef(original); textures.AddRef(binding.Texture);
                var values = previous?.Rows ?? ImmutableDictionary<byte, MaterialRow>.Empty;
                foreach (var row in rows) values = (row.Flags & 2) != 0 ? values.Remove(row.Row)
                    : values.SetItem(row.Row, values.TryGetValue(row.Row, out var old) ? MaterialColorTable.Merge(old, row) : row);
                stages.Add(new(new(binding, original, written, values), binding.Texture));
            }
            foreach (var stage in stages)
            {
                var entry = stage.Entry; textures.AddRef(entry.Written);
                bool exchanged;
                try { exchanged = textures.Exchange(entry.Binding, stage.Previous, entry.Written); }
                catch { textures.Release(entry.Written); throw; }
                if (!exchanged) { textures.Release(entry.Written); throw new InvalidOperationException("Material changed during preview."); }
                stage.Committed = true; textures.Release(stage.Previous);
            }
        }
        catch (Exception failure)
        {
            var failures = new List<Exception> { failure };
            foreach (var stage in stages.AsEnumerable().Reverse())
            {
                if (stage.Committed)
                {
                    textures.AddRef(stage.Previous);
                    try
                    {
                        if (textures.Exchange(stage.Entry.Binding, stage.Entry.Written, stage.Previous)) textures.Release(stage.Entry.Written);
                        else textures.Release(stage.Previous);
                    }
                    catch (Exception recovery) { textures.Release(stage.Previous); failures.Add(recovery); }
                }
                Release(stage.Entry); textures.Release(stage.Previous);
            }
            if (failures.Count > 1) throw new AggregateException("Material preview and recovery failed.", failures);
            throw;
        }
        foreach (var stage in stages)
        {
            if (entries.Remove(stage.Entry.Binding.Address, out var previous)) Release(previous);
            entries[stage.Entry.Binding.Address] = stage.Entry; textures.Release(stage.Previous);
        }
    }

    public MaterialsBody Capture()
    {
        var rows = new List<MaterialRow>();
        foreach (var entry in entries.Values.ToArray())
        {
            MaterialTextureBinding binding;
            try { binding = textures.Resolve(entry.Binding.Address); }
            catch (InvalidOperationException) { Forget(entry); continue; }
            if (Existing(binding) is { } active) rows.AddRange(active.Rows.Values);
        }
        return new(rows.OrderBy(r => r.Address).ToImmutableArray());
    }

    public void Revert()
    {
        foreach (var entry in entries.Values.ToArray())
        {
            MaterialTextureBinding binding;
            try { binding = textures.Resolve(entry.Binding.Address); }
            catch (InvalidOperationException) { Forget(entry); continue; }
            if (!entry.Binding.SameTarget(binding) || binding.Texture != entry.Written) { Forget(entry); continue; }
            textures.AddRef(entry.Original);
            bool exchanged;
            try { exchanged = textures.Exchange(binding, entry.Written, entry.Original); }
            catch { textures.Release(entry.Original); throw; }
            if (exchanged) textures.Release(entry.Written);
            else textures.Release(entry.Original);
            Forget(entry);
        }
    }

    private Entry? Existing(MaterialTextureBinding binding)
    {
        if (!entries.TryGetValue(binding.Address, out var entry)) return null;
        if (entry.Binding.SameTarget(binding) && entry.Written == binding.Texture) return entry;
        Forget(entry); return null;
    }
    private void Forget(Entry entry) { entries.Remove(entry.Binding.Address); Release(entry); }
    private void Release(Entry entry) { textures.Release(entry.Original); textures.Release(entry.Written); }
    public void Dispose() { foreach (var entry in entries.Values) Release(entry); entries.Clear(); }
}
