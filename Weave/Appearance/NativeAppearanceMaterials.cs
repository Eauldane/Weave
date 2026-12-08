using System.Collections.Immutable;
using Weave.Appearance.Core;
using CommonSync.Contracts;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace Weave.Appearance;

public sealed unsafe partial class NativeAppearanceService
{
    private sealed record MaterialEntry(NativeActor Actor, MaterialPreview Preview, AppearanceModel Model);
    private readonly Dictionary<int, MaterialEntry> materialPreviews = [];

    public Task<MaterialRow> ReadMaterial(NativeActor actor, MaterialRow row, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        Check(token); var textures = new MaterialAccess(this, actor);
        var binding = textures.Resolve(new(row.DrawObject, row.Slot, row.Material));
        return MaterialColorTable.Capture(textures.Read(binding.Texture), row.DrawObject, row.Slot, row.Material, row.Row, binding.Mode);
    });

    public Task PreviewMaterials(NativeActor actor, MaterialsBody materials, CancellationToken token) => framework.RunOnFrameworkThread(() =>
    {
        Check(token); MaterialColorTable.Validate(materials);
        if (materials.Rows.All(r => (r.Flags & 1) == 0)) throw new InvalidOperationException("No material rows enabled.");
        var state = new AppearanceState(0, ImmutableDictionary<ModuleId, CssModule>.Empty).With(materials);
        if (RetainLocalDuringLease(actor, state, false)) return;
        if (GameTransformed(Character(actor))) throw new AppearanceBusyException("Actor is transformed.");
        var retained = PrepareReplay(actor, state, false);
        ApplyMaterials(actor, materials);
        Retain(actor, retained);
        localAppearanceChanges.Add(actor.Generation);
    });
    private void ApplyMaterials(NativeActor actor, MaterialsBody materials)
    {
        var entry = ExistingMaterials(actor);
        if (entry is null) { entry = new(actor, new(new MaterialAccess(this, actor)), TrackModel(actor, (nint)Model(Character(actor)))); materialPreviews[actor.Index] = entry; }
        entry.Preview.Apply(materials);
    }

    private MaterialEntry? ExistingMaterials(NativeActor actor)
    {
        if (!materialPreviews.TryGetValue(actor.Index, out var entry)) return null;
        if (SameActor(entry.Actor, actor) && replay.IsCurrent(entry.Model)) return entry;
        entry.Preview.Dispose(); materialPreviews.Remove(actor.Index); return null;
    }
    private MaterialsBody CaptureMaterials(NativeActor actor)
        => ExistingMaterials(actor)?.Preview.Capture() is { } captured ? new(captured.Rows.Select(r => r with { Flags = (byte)(r.Flags & ~1) }).ToImmutableArray()) : new([]);
    private void RestoreMaterials(NativeActor actor)
    {
        var entry = ExistingMaterials(actor); if (entry is null) return;
        entry.Preview.Revert(); entry.Preview.Dispose(); materialPreviews.Remove(actor.Index);
    }
    private sealed class MaterialAccess(NativeAppearanceService service, NativeActor actor) : IMaterialTextureAccess
    {
        public MaterialTextureBinding Resolve(MaterialAddress address)
        {
            var character = service.Character(actor); var main = Model(character);
            if (!IsHuman(main)) throw new InvalidOperationException("Human material model is unavailable.");
            if (address.DrawObject is < 1 or > 3 || address.Material >= 10 || (address.DrawObject == 1 ? address.Slot >= 18 : address.Slot != 0))
                throw new InvalidOperationException("Material address is unavailable.");
            var model = address.DrawObject == 1 ? main : (CharacterBase*)character->DrawData.WeaponData[address.DrawObject - 2].Weapon;
            if (model == null || address.DrawObject != 1 && !IsWeapon(model) || address.Slot >= model->SlotCount || model->ColorTableTextures == null || model->Materials == null)
                throw new InvalidOperationException("Material model is unavailable.");
            var index = address.Slot * CharacterBase.MaterialsPerSlot + address.Material;
            var material = model->Materials[index]; var slot = model->ColorTableTextures + index;
            if (material == null || material->Strings == null || *slot == null) throw new InvalidOperationException("Material texture is unavailable.");
            var mode = material->ShpkName.AsSpan().SequenceEqual("characterlegacy.shpk"u8) ? (byte)0 : (byte)1;
            return new(address, (nint)model, (nint)slot, (nint)material, (nint)(*slot), mode);
        }
        public ushort[] Read(nint texture) => NativeMaterialTextures.Read((Texture*)texture);
        public nint Create(ReadOnlySpan<ushort> table) => (nint)NativeMaterialTextures.Create(table);
        public void AddRef(nint texture) => ((Texture*)texture)->IncRef();
        public void Release(nint texture) => ((Texture*)texture)->DecRef();
        public bool Exchange(MaterialTextureBinding binding, nint expected, nint replacement)
        {
            var current = Resolve(binding.Address);
            return current.SameTarget(binding) && Interlocked.CompareExchange(ref *(nint*)current.Slot, replacement, expected) == expected;
        }
        public ushort[] Game(MaterialTextureBinding binding)
        {
            var current = Resolve(binding.Address);
            if (!current.SameTarget(binding) || current.Texture != binding.Texture) throw new InvalidOperationException("Material changed during preview.");
            if (MaterialResourceHandle.MemberFunctionPointers.PrepareColorTable == null) throw new InvalidOperationException("Game color table binding is unavailable.");
            _ = service.Character(actor); byte stain0 = 0, stain1 = 0;
            if (binding.Address.DrawObject == 1 && binding.Address.Slot < 10)
            {
                var equipment = ((Human*)current.Model)->EquipmentModels[binding.Address.Slot]; stain0 = equipment.Stain0; stain1 = equipment.Stain1;
            }
            else if (binding.Address.DrawObject != 1)
            {
                var weapon = (Weapon*)current.Model; stain0 = weapon->Stain0; stain1 = weapon->Stain1;
            }
            var texture = ((MaterialResourceHandle*)current.Material)->PrepareColorTable(stain0, stain1);
            if (texture == null) throw new InvalidOperationException("Game color table is unavailable.");
            try { return NativeMaterialTextures.Read(texture); }
            finally { texture->DecRef(); }
        }
    }
}
