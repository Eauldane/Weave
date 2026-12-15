using Weave.Appearance.Core;
using System.Collections.Immutable;
using CommonSync.Contracts;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Weave.Core;

namespace Weave.Appearance;

public sealed class GameItemModels(IDataManager data) : IItemModelSource, IModelCharaSource
{
    private Task<ILookup<string, (string Name, string Kind, uint Icon)>>? animationNames;
    internal bool AnimationNamesReady => animationNames?.IsCompletedSuccessfully == true;

    internal IEnumerable<(string Name, string Kind, uint Icon)> FindAnimations(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension is not (".pap" or ".tmb" or ".avfx" or ".scd")) return [];
        var index = animationNames ??= Task.Run(() => ReadAnimationNames()
            .ToLookup(entry => entry.Path, entry => (entry.Name, entry.Kind, entry.Icon), StringComparer.Ordinal));
        if (index.IsFaulted) _ = index.Exception;
        if (!index.IsCompletedSuccessfully) return [];
        return index.Result[path].Concat(index.Result[Path.GetFileName(path)]).Distinct();
    }

    private IEnumerable<(string Path, string Name, string Kind, uint Icon)> ReadAnimationNames()
    {
        var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var emote in data.GetExcelSheet<Emote>())
        {
            if (emote.Name.IsEmpty) continue;
            var name = emote.Name.ToString();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            foreach (var reference in emote.ActionTimeline)
            {
                if (reference.RowId == 0 || reference.ValueNullable is not { } timeline || timeline.Key.IsEmpty) continue;
                var key = ResourceRequestRouter.Normalize(timeline.Key.ToString());
                yield return (Path.GetFileName(key) + ".pap", name, "Emote", emote.Icon);
                pending.Enqueue("chara/action/" + key + ".tmb");
            }

            while (pending.TryDequeue(out var path))
            {
                if (!visited.Add(path)) continue;
                yield return (path, name, "Emote", emote.Icon);
                if (!dependencies.TryGetValue(path, out var references))
                {
                    try { references = data.GetFile(path) is { } file ? TimelineDependencies.Read(file.Data) : []; }
                    catch (IOException) { references = []; }
                    dependencies.Add(path, references);
                }
                foreach (var resource in references)
                {
                    var target = ResourceRequestRouter.Normalize(resource);
                    if (target.EndsWith(".tmb", StringComparison.Ordinal))
                        pending.Enqueue(target.StartsWith("chara/action/", StringComparison.Ordinal) ? target : "chara/action/" + target);
                    else
                        yield return (target.EndsWith(".pap", StringComparison.Ordinal) ? Path.GetFileName(target) : target, name, "Emote", emote.Icon);
                }
            }
        }

        foreach (var action in data.GetExcelSheet<Lumina.Excel.Sheets.Action>())
        {
            if (action.Name.IsEmpty) continue;
            var name = action.Name.ToString();
            var keys = new[] { action.AnimationStart.ValueNullable?.Name.ValueNullable?.Key.ToString(),
                action.AnimationEnd.ValueNullable?.Key.ToString(), action.ActionTimelineHit.ValueNullable?.Key.ToString() };
            foreach (var key in keys.Where(key => !string.IsNullOrEmpty(key)).Distinct(StringComparer.Ordinal))
            {
                var path = ResourceRequestRouter.Normalize(key!);
                yield return ("chara/action/" + path + ".tmb", name, "Action", action.Icon);
                yield return (Path.GetFileName(path) + ".pap", name, "Action", action.Icon);
            }
        }
    }

    internal readonly record struct EquipmentMatch(uint Id, string Name, byte Slot, byte Variant, uint Icon);
    private ILookup<EquipmentResource, EquipmentMatch>? equipmentResources;

    internal IEnumerable<EquipmentMatch> FindEquipment(ChangedEquipment change)
    {
        equipmentResources ??= ReadEquipmentResources().ToLookup(entry => entry.Resource, entry => entry.Item);
        var matches = equipmentResources[change.Resource];
        return change.Variant is { } variant ? matches.Where(item => item.Variant == variant) : matches;
    }

    private IEnumerable<(EquipmentResource Resource, EquipmentMatch Item)> ReadEquipmentResources()
    {
        foreach (var item in data.GetExcelSheet<Item>())
        {
            if (item.RowId == 0 || item.Name.IsEmpty || item.ModelMain == 0) continue;
            var name = item.Name.ToString();
            for (byte slot = 0; slot < AppearanceModelEncoding.SlotCount; slot++)
                if (GameEquipmentRows.TryResolve(item.EquipSlotCategory.RowId, item.ModelMain, item.ModelSub, slot, out var model)
                    && model.Primary != 0)
                    yield return (EquipmentResource.FromModel(slot, model), new(item.RowId, name, slot, model.Variant, item.Icon));
        }
    }

    private ImmutableDictionary<uint, byte>? modelTypes;
    private ImmutableDictionary<ushort, ItemModel>? glassesModels;
    public sealed record Choice(ulong Id, string Name, uint Icon = 0, uint? Colour = null);
    public uint ItemIcon(ulong id) => id <= uint.MaxValue && data.GetExcelSheet<Item>().TryGetRow((uint)id, out var item) ? (uint)item.Icon : 0u;
    public Choice? StainChoice(byte id) => StainChoices().FirstOrDefault(choice => choice.Id == id);
    public int DyeChannels(ulong id)
    {
        if (id == 0 || id <= uint.MaxValue && uint.MaxValue - (uint)id is >= 128 and <= 639) return 0;
        return id <= uint.MaxValue && data.GetExcelSheet<Item>().TryGetRow((uint)id, out var item) ? Math.Min(2, (int)item.DyeCount) : 2;
    }
    private readonly Dictionary<byte, ImmutableArray<Choice>> equipmentChoices = [];
    private readonly Dictionary<byte, Dictionary<ItemModel, Choice>> modeledEquipment = [];
    private ImmutableArray<Choice> stains;
    private ImmutableArray<Choice> glassesChoices;
    private ImmutableArray<Choice> worlds, jobs;
    public ImmutableArray<Choice> WorldChoices()
        => worlds.IsDefault ? worlds = new[] { new Choice(0, "Any world") }.Concat(data.GetExcelSheet<World>()
            .Where(w => w.RowId is > 0 and <= ushort.MaxValue && !w.Name.IsEmpty).Select(w => new Choice(w.RowId, w.Name.ToString()))
            .OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)).ToImmutableArray() : worlds;
    public ImmutableArray<Choice> JobChoices()
        => jobs.IsDefault ? jobs = new[] { new Choice(0, "Any job") }.Concat(data.GetExcelSheet<ClassJob>()
            .Where(j => j.RowId > 0 && !j.Name.IsEmpty).Select(j => new Choice(j.RowId, j.Name.ToString()))
            .OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase)).ToImmutableArray() : jobs;
    public bool JobGroupMatches(int category, uint job)
        => category > 0 && data.GetExcelSheet<ClassJob>().TryGetRow(job, out var row) && (job == 0 || !row.Abbreviation.IsEmpty)
            && data.GetExcelSheet<ClassJobCategory>().TryGetRow((uint)category, out var group)
            && group.ExcelPage.ReadBool(group.RowOffset + 4 + job);
    public IEnumerable<(uint Id, string Name)> NpcNames(byte kind) => kind switch
    {
        2 => data.GetExcelSheet<BNpcName>().Select(row => (row.RowId, row.Singular.ToString())),
        3 => data.GetExcelSheet<ENpcResident>().Select(row => (row.RowId, row.Singular.ToString())),
        8 => data.GetExcelSheet<Mount>().Select(row => (row.RowId, row.Singular.ToString())),
        9 => data.GetExcelSheet<Companion>().Where(row => row.Order < ushort.MaxValue).Select(row => (row.RowId, row.Singular.ToString())),
        15 => data.GetExcelSheet<Ornament>().Select(row => (row.RowId, row.Singular.ToString())),
        _ => [],
    };
    public ImmutableArray<Choice> GlassesChoices()
    {
        if (!glassesChoices.IsDefault) return glassesChoices;
        return glassesChoices = new[] { new Choice(ItemIdentity.BonusItem(0), "None") }.Concat(data.GetExcelSheet<Glasses>().Where(item => item.RowId is > 0 and <= ushort.MaxValue)
            .Select(item => new Choice(ItemIdentity.BonusItem((ushort)item.RowId), item.Name.ToString())).Where(item => item.Name.Length > 0).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)).ToImmutableArray();
    }
    public string GlassesName(ulong id)
    {
        var identity = ItemIdentity.Decode(id);
        var choices = GlassesChoices();
        if (identity.Kind == ItemIdentityKind.CustomBonus)
        {
            if (identity.PrimaryModel == 0) return "None";
            var model = new ItemModel(identity.PrimaryModel, 0, identity.Variant);
            return choices.FirstOrDefault(choice => TryGetGlasses((ushort)ItemIdentity.Decode(choice.Id).RowId, out var candidate) && candidate == model)?.Name
                ?? "Unknown facewear";
        }
        return choices.FirstOrDefault(choice => choice.Id == id)?.Name ?? "Unknown facewear";
    }
    public ImmutableArray<Choice> EquipmentChoices(byte slot)
    {
        if (equipmentChoices.TryGetValue(slot, out var cached)) return cached;
        var choices = new List<Choice> { new(0, "None") };
        if (slot >= 2) choices.Add(new(ItemIdentity.Smallclothes(GameEquipmentRows.SourceSlot(slot)), "Smallclothes"));
        var models = new Dictionary<ItemModel, Choice>();
        foreach (var item in data.GetExcelSheet<Item>())
        {
            if (item.Name.IsEmpty || !GameEquipmentRows.TryResolve(item.EquipSlotCategory.RowId, item.ModelMain, item.ModelSub, slot, out var model)) continue;
            var choice = new Choice(item.RowId, item.Name.ToString(), item.Icon);
            choices.Add(choice);
            models.TryAdd(model, choice);
        }
        modeledEquipment[slot] = models;
        var firstItem = slot >= 2 ? 2 : 1;
        choices.Sort(firstItem, choices.Count - firstItem, Comparer<Choice>.Create((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name)));
        return equipmentChoices[slot] = choices.ToImmutableArray();
    }
    public ImmutableArray<Choice> StainChoices()
    {
        if (!stains.IsDefault) return stains;
        return stains = new[] { new Choice(0, "Undyed", Colour: 0) }.Concat(data.GetExcelSheet<Stain>().Where(stain => stain.RowId is > 0 and <= byte.MaxValue)
            .Select(stain => new Choice(stain.RowId, stain.Name.ToString(), Colour: stain.Color)).Where(stain => stain.Name.Length > 0).OrderBy(stain => stain.Name, StringComparer.CurrentCultureIgnoreCase)).ToImmutableArray();
    }
    public Choice EquipmentChoice(byte slot, ulong id)
    {
        var identity = ItemIdentity.Decode(id);
        if (identity.Kind == ItemIdentityKind.CustomModel && identity.PrimaryModel != 0)
        {
            _ = EquipmentChoices(slot);
            if (modeledEquipment[slot].TryGetValue(new(identity.PrimaryModel, identity.SecondaryModel, identity.Variant), out var choice))
                return choice with { Id = id };
            return new(id, "Unknown item");
        }
        return new(id, ItemName(id), ItemIcon(id));
    }

    public bool TryGetEquipmentModel(byte slot, ulong id, out ItemModel model)
    {
        var identity = ItemIdentity.Decode(id);
        if (identity.Kind == ItemIdentityKind.CustomModel)
        {
            model = new(identity.PrimaryModel, identity.SecondaryModel, identity.Variant);
            return model.Primary != 0;
        }
        model = default;
        return identity.Kind == ItemIdentityKind.Item && TryGetItem(identity.RowId, slot, out model);
    }

    private string ItemName(ulong id)
    {
        var identity = ItemIdentity.Decode(id);
        if (identity.Kind == ItemIdentityKind.CustomModel) return "None";
        if (id == 0) return "None";
        if (id <= uint.MaxValue)
        {
            var sentinel = uint.MaxValue - (uint)id;
            if (sentinel is >= 128 and < 256 or >= 384 and <= 639) return "None";
            if (sentinel is >= 256 and < 384) return "Smallclothes";
        }
        return id <= uint.MaxValue && data.GetExcelSheet<Item>().TryGetRow((uint)id, out var row) ? row.Name.ToString() : id.ToString();
    }
    public bool ContainsItemModel(byte slot, ItemModel model)
        => data.GetExcelSheet<Item>().Any(item => GameEquipmentRows.TryResolve(item.EquipSlotCategory.RowId, item.ModelMain, item.ModelSub, slot, out var candidate)
            && candidate == model);
    public string StainName(byte id) => StainChoices().FirstOrDefault(choice => choice.Id == id)?.Name ?? id.ToString();
    public sealed record Frozen(ImmutableDictionary<uint, byte> ModelTypes, ImmutableDictionary<ushort, ItemModel> Glasses,
        ImmutableDictionary<(uint Id, byte Slot), ItemModel> Items) : IItemModelSource, IModelCharaSource
    {
        public bool TryGetModelType(uint id, out byte type) => ModelTypes.TryGetValue(id, out type);
        public bool TryGetItem(uint id, byte slot, out ItemModel model) => Items.TryGetValue((id, slot), out model);
        public bool TryGetGlasses(ushort id, out ItemModel model) { model = default; return id == 0 || Glasses.TryGetValue(id, out model); }
    }
    public Frozen Freeze(AppearanceState state)
    {
        modelTypes ??= data.GetExcelSheet<ModelChara>().Where(m => m.Type is >= 1 and <= 3).ToImmutableDictionary(m => m.RowId, m => m.Type);
        glassesModels ??= data.GetExcelSheet<Glasses>().Where(g => g.RowId <= ushort.MaxValue).ToImmutableDictionary(g => (ushort)g.RowId, g => GameEquipmentRows.Armor(g.Model));
        var models = ImmutableDictionary.CreateBuilder<(uint, byte), ItemModel>();
        foreach (var slot in state.Get<EquipmentBody>(ModuleId.Equipment)?.Slots ?? [])
        {
            if (!slot.ApplyItem) continue;
            var identity = ItemIdentity.Decode(slot.ItemId);
            if (identity.Kind == ItemIdentityKind.Item && TryGetItem(identity.RowId, slot.Slot, out var model)) models[(identity.RowId, slot.Slot)] = model;
        }
        return new(modelTypes, glassesModels, models.ToImmutable());
    }
    public bool TryGetModelType(uint modelId, out byte type)
    {
        type = 0; if (!data.GetExcelSheet<ModelChara>().TryGetRow(modelId, out var model)) return false;
        type = model.Type; return type is >= 1 and <= 3;
    }
    public bool TryGetItem(uint rowId, byte slot, out ItemModel model)
    {
        model = default;
        if (!data.GetExcelSheet<Item>().TryGetRow(rowId, out var item)) return false;
        return GameEquipmentRows.TryResolve(item.EquipSlotCategory.RowId, item.ModelMain, item.ModelSub, slot, out model);
    }
    public bool TryGetGlasses(ushort rowId, out ItemModel model)
    {
        model = default; if (rowId == 0) return true;
        if (!data.GetExcelSheet<Glasses>().TryGetRow(rowId, out var glasses)) return false;
        model = GameEquipmentRows.Armor(glasses.Model); return true;
    }
}
