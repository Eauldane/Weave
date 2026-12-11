using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Weave.Appearance.Core;

public readonly record struct AppearanceWeaponContext(ulong GameMainhand, ulong GameOffhand, ulong DrawnMainhand, bool InGPose);

public sealed class AppearanceIncomingPlan
{
    private readonly ImmutableDictionary<byte, EquipmentChange> armor;
    private readonly ImmutableDictionary<byte, EquipmentChange> bonus;
    private readonly CustomizationBody? customize;
    private readonly VisibilityBody? visibility;
    private readonly ImmutableDictionary<byte, EquipmentChange> weapons;
    private readonly bool implicitOffhand;
    private readonly byte crestMask, crestValues;
    public AppearanceParameterPlan Parameters { get; }
    private AppearanceIncomingPlan(ImmutableDictionary<byte, EquipmentChange> armor, ImmutableDictionary<byte, EquipmentChange> bonus, CustomizationBody? customize, VisibilityBody? visibility,
        ImmutableDictionary<byte, EquipmentChange> weapons, bool implicitOffhand, byte crestMask, byte crestValues, AppearanceParameterPlan parameters)
    { this.armor = armor; this.bonus = bonus; this.customize = customize; this.visibility = visibility; this.weapons = weapons; this.implicitOffhand = implicitOffhand; this.crestMask = crestMask; this.crestValues = crestValues; Parameters = parameters; }
    public byte CrestMask => crestMask;
    public bool HasCrests => crestMask != 0;
    public bool HasCrest(uint slot) => slot is >= 1 and <= 6 && (crestMask & (1 << (int)(slot - 1))) != 0;
    public byte CrestValue(uint slot, byte incoming) => HasCrest(slot) ? (byte)((crestValues >> (int)(slot - 1)) & 1) : incoming;
    public byte CrestFlags(byte incoming) => (byte)((incoming & ~crestMask) | crestValues);
    public bool HasCustomization => customize?.ApplyMask > 0;
    public bool HasVisibility(byte bit) => visibility is { } selected && (selected.Apply & bit) != 0;
    public byte VisibilityValue(byte bit, byte incoming, bool inverted = false)
        => !HasVisibility(bit) ? incoming : (byte)((((visibility!.Values & bit) != 0) != inverted) ? 1 : 0);
    public byte MergeVisibility(byte incoming, byte mask = 31)
        => visibility is { } selected ? (byte)((incoming & ~(selected.Apply & mask)) | (selected.Values & selected.Apply & mask)) : incoming;
    private bool HasHatVisibility => visibility is { Apply: var apply } && (apply & 2) != 0;
    public bool HasEquipment(uint slot, bool isBonus) => slot <= byte.MaxValue && ((isBonus ? bonus : armor).ContainsKey((byte)slot) || !isBonus && slot == 0 && HasHatVisibility);
    public ulong Equipment(uint slot, bool isBonus, ulong incoming, bool hatHidden = false, ulong gameHead = 0, ReadOnlySpan<byte> customize = default)
    {
        if (!isBonus && slot == 0 && HasEquipment(slot, false))
        {
            var visible = visibility is { Apply: var apply } && (apply & 2) != 0 ? (visibility.Values & 2) != 0 : !hatHidden;
            if (!visible) return 0;
            if (hatHidden && incoming == 0) incoming = gameHead;
        }
        var value = slot <= byte.MaxValue && (isBonus ? bonus : armor).TryGetValue((byte)slot, out var change) ? change.Merge(incoming) : incoming;
        return isBonus || slot >= AppearanceModelEncoding.ArmorCount ? value : StarterGear.Resolve(slot + AppearanceModelEncoding.WeaponCount, value, customize);
    }
    public void Customize(Span<byte> incoming)
    {
        if (HasCustomization) HumanCustomizationLayout.Merge(incoming[..HumanCustomizationLayout.NativeByteCount], customize!.Values.AsSpan(), customize.ApplyMask).CopyTo(incoming);
    }
    private ulong Mainhand(AppearanceWeaponContext context)
    {
        var current = context.DrawnMainhand != 0 ? context.DrawnMainhand : context.GameMainhand;
        return weapons.ContainsKey(0) ? Weapon(0, context.GameMainhand, context) : current;
    }
    public bool HasWeapon(uint slot) => slot <= 2 && (weapons.ContainsKey((byte)(slot == 2 ? 0 : slot)) || slot == 1 && weapons.ContainsKey(0));
    public ulong Weapon(uint slot, ulong incoming, AppearanceWeaponContext context)
    {
        if (slot == 2)
        {
            if (incoming == 0 || incoming != context.GameMainhand) return incoming;
            slot = 0;
        }
        if (slot > 1) return incoming;
        var mainhand = slot == 1 ? Mainhand(context) : context.GameMainhand;
        var value = incoming;
        if (slot == 1 && (ushort)mainhand is > 1600 and < 1651 && (byte)(incoming >> 32) == 0 && (ushort)(incoming >> 16) != 0)
            value = (mainhand & ~0xFFFFUL) | (ushort)((ushort)mainhand + 50);
        if (weapons.TryGetValue((byte)slot, out var change))
        {
            if (slot == 1 && implicitOffhand && WeaponModels.Offhand(WeaponModels.Identify((ushort)mainhand)) != 0) return incoming;
            value = (value & ~change.Mask) | (change.Value & change.Mask);
            if ((change.Mask & EquipmentPlan.WeaponItemMask) != 0 && (ushort)value != 0 && !context.InGPose)
            {
                var gameMain = WeaponModels.Identify((ushort)context.GameMainhand); var effectiveMain = WeaponModels.Identify((ushort)mainhand);
                var expected = slot == 0 ? gameMain : gameMain == effectiveMain ? WeaponModels.Identify((ushort)context.GameOffhand) : WeaponModels.Offhand(effectiveMain);
                if (slot == 1 && expected == 0 && gameMain == effectiveMain) expected = WeaponModels.Offhand(gameMain);
                var desired = WeaponModels.Identify((ushort)value);
                if (desired == 0 || expected == 0 || !WeaponModels.Compatible(desired, expected)) value = (value & ~EquipmentPlan.WeaponItemMask) | (incoming & EquipmentPlan.WeaponItemMask);
            }
        }
        return (ushort)value == 0 ? value & ~EquipmentPlan.WeaponStainMask : value;
    }
    public static AppearanceIncomingPlan Create(AppearanceReplayIntent intent, IItemModelSource sources)
    {
        var customization = intent.State.Get<CustomizationBody>(ModuleId.Customization);
        if (customization?.Representation != 0) customization = null;
        var equipment = intent.State.Get<EquipmentBody>(ModuleId.Equipment);
        var armor = ImmutableDictionary<byte, EquipmentChange>.Empty; var bonus = armor; var weapons = armor; var implicitOffhand = false; byte crestMask = 0, crestValues = 0;
        if (equipment is { NonhumanEquipment: null } && intent.Representation != 1)
        {
            var current = new EquipmentSnapshot(ImmutableArray.CreateRange(new ulong[AppearanceModelEncoding.SlotCount]), [0, 0], 0, 0, 0, true);
            var plan = EquipmentPlan.Create(equipment, current, sources);
            armor = plan.Changes.Where(c => !c.Bonus && c.Slot >= 2).ToImmutableDictionary(c => (byte)(c.Slot - 2));
            bonus = plan.Changes.Where(c => c.Bonus).ToImmutableDictionary(c => c.Slot);
            weapons = plan.Changes.Where(c => !c.Bonus && c.Slot < 2).ToImmutableDictionary(c => c.Slot);
            implicitOffhand = weapons.ContainsKey(1) && !equipment.Slots.Any(s => s.Slot == 1 && (s.ApplyItem || s.ApplyStains));
            foreach (var crest in plan.Crests)
            {
                var bit = (byte)(1 << (crest.Slot - 1)); crestMask |= bit; if (crest.Value) crestValues |= bit;
            }
        }
        return new(armor, bonus, customization, intent.State.Get<VisibilityBody>(ModuleId.Visibility), weapons, implicitOffhand, crestMask, crestValues,
            AppearanceParameterBuffer.Prepare(intent.State.Get<ParametersBody>(ModuleId.Parameters) ?? new([])));
    }
}
