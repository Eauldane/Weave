using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public sealed record AppearanceState(uint Role, ImmutableDictionary<ModuleId, CssModule> Modules)
{
    public static AppearanceState CreateDraft()
    {
        byte[] customize = new byte[HumanCustomizationLayout.FieldCount];
        customize[0] = 1; customize[2] = 1; customize[3] = 50; customize[4] = 1; customize[5] = 1; customize[6] = 1;
        ModuleBody[] modules = [new CustomizationBody(0, 0, customize.ToImmutableArray(), 0),
            new EquipmentBody(Enumerable.Range(0, AppearanceModelEncoding.SlotCount).Select(i => new EquipmentSlot((byte)i, 0, 0, 0, 0)).ToImmutableArray(), [], null),
            new VisibilityBody(0, 0), new ParametersBody(new int[] { 3, 1, 4, 3, 3, 3, 3, 3, 1, 1, 4, 1, 1 }
                .Select((arity, id) => new AppearanceParameter((byte)id, false, new float[arity].ToImmutableArray())).ToImmutableArray()), new MaterialsBody([])];
        return new(0, modules.ToImmutableDictionary(m => m.Id, m => new CssModule(m)));
    }

    public static AppearanceState Decode(ReadOnlyMemory<byte> bytes)
    {
        var document = CanonicalCodec.DecodeDocument(bytes);
        if (document.Actors.Length != 1) throw new InvalidDataException("An appearance state requires one actor.");
        var actor = document.Actors[0];
        if (actor.Modules.Any(m => m.Id is < ModuleId.Customization or > ModuleId.Materials))
            throw new InvalidDataException("An appearance state contains another domain.");
        return new(actor.Role, actor.Modules.ToImmutableDictionary(m => m.Id));
    }

    public AppearanceState With(ModuleBody body)
    {
        if (body.Id is < ModuleId.Customization or > ModuleId.Materials) throw new ArgumentException("Module is outside the appearance domain.");
        _ = CanonicalCodec.EncodeBody(body);
        return this with { Modules = Modules.SetItem(body.Id, new(body)) };
    }
    public T? Get<T>(ModuleId id) where T : ModuleBody => Modules.TryGetValue(id, out var module) ? module.Body as T : null;
    public AppearanceState SelectApplyFields(bool selected, ModuleId? module = null)
    {
        var result = this;
        foreach (var entry in Modules.Values.Where(m => module is null || m.Id == module))
        {
            ModuleBody body = entry.Body switch
            {
                CustomizationBody c => c with { ApplyMask = selected ? (c.Representation == 0 ? HumanCustomization.AllFields : (1UL << HumanCustomizationLayout.RawRepresentationLength) - 1) : 0 },
                EquipmentBody e => e with
                {
                    Slots = e.Slots.Select(s => s with { Flags = (byte)((s.Flags & ~11) | (selected ? 3 | (s.Slot is >= 1 and <= 6 ? 8 : 0) : 0)) }).ToImmutableArray(),
                    Bonus = e.Bonus.Select(b => b with { Apply = selected }).ToImmutableArray(),
                },
                VisibilityBody v => v with { Apply = selected ? (byte)31 : (byte)0 },
                ParametersBody p => p with { Parameters = p.Parameters.Select(p => p with { Apply = selected }).ToImmutableArray() },
                MaterialsBody m => m with { Rows = m.Rows.Select(r => r with { Flags = (byte)((r.Flags & ~1) | (selected ? 1 : 0)) }).ToImmutableArray() },
                _ => entry.Body,
            };
            result = result.With(body);
        }
        return result;
    }
    public AppearanceState SelectEquipmentFields(bool? items, bool? dyes)
    {
        var equipment = Get<EquipmentBody>(ModuleId.Equipment);
        return equipment is null ? this : With(equipment with
        {
            Slots = equipment.Slots.Select(slot => slot with { Flags = (byte)((slot.Flags & ~(items.HasValue ? 1 : 0) & ~(dyes.HasValue ? 2 : 0)) | (items == true ? 1 : 0) | (dyes == true ? 2 : 0)) }).ToImmutableArray(),
            Bonus = items.HasValue ? equipment.Bonus.Select(bonus => bonus with { Apply = items.Value }).ToImmutableArray() : equipment.Bonus,
        });
    }
    public AppearanceState ChangeModel(uint modelId, byte representation)
    {
        var current = Get<CustomizationBody>(ModuleId.Customization) ?? throw new InvalidDataException("Customization is absent.");
        if (representation > 1) throw new InvalidDataException("Unknown customization representation.");
        if (representation == current.Representation) return With(current with { ModelId = modelId });
        var values = representation == 0 ? HumanCustomization.Expand(current.Values.AsSpan())
            : HumanCustomization.Merge(new byte[HumanCustomizationLayout.NativeByteCount], current.Values.AsSpan(), HumanCustomization.AllFields).ToImmutableArray();
        var next = With(current with { ModelId = modelId, Representation = representation, Values = values, ApplyMask = 0 });
        if (Get<EquipmentBody>(ModuleId.Equipment) is { } equipment)
        {
            var slots = equipment.Slots.Select(s => s with { Flags = (byte)(s.Flags & 4) }).ToImmutableArray();
            if (representation == 0 && equipment.NonhumanEquipment is { } raw)
            {
                slots = slots.Where(s => s.Slot < AppearanceModelEncoding.WeaponCount).Concat(AppearanceModelEncoding.ArmorWords(raw.AsSpan())
                    .Select((word, index) => AppearanceModelEncoding.Armor((byte)(index + AppearanceModelEncoding.WeaponCount), word, false))).ToImmutableArray();
            }
            next = next.With(equipment with { Slots = slots, Bonus = equipment.Bonus.Select(b => b with { Apply = false }).ToImmutableArray(), NonhumanEquipment = null });
        }
        if (Get<ParametersBody>(ModuleId.Parameters) is { } parameters)
            next = next.With(parameters with { Parameters = parameters.Parameters.Select(p => p with { Apply = false }).ToImmutableArray() });
        if (Get<MaterialsBody>(ModuleId.Materials) is { } materials)
            next = next.With(materials with { Rows = materials.Rows.Select(r => r with { Flags = (byte)(r.Flags & ~1) }).ToImmutableArray() });
        return next;
    }
    public CssDocument ToDocument() => new(1, [new(Role, Modules.Values.OrderBy(m => m.Id).ToImmutableArray())]);
    public byte[] Encode(bool compress = true) => CanonicalCodec.EncodeDocument(ToDocument(), compress);
}
