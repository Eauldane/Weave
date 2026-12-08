using System.Collections.Immutable;
using System.Text.Json;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using CommonSync.Contracts;
using Weave.Appearance;
using Weave.Appearance.Core;
using Weave.Core;

namespace Weave;

internal sealed unsafe class AutomationUnlocks(IDataManager data, string directory, IPluginLog log)
{
    private readonly record struct ShopRequirement(uint First, uint Second, uint Shop, uint Achievement);
    private static readonly InventoryType[] Inventories =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4, InventoryType.EquippedItems,
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck, InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings, InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2,
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4, InventoryType.RetainerPage5,
        InventoryType.RetainerPage6, InventoryType.RetainerPage7, InventoryType.RetainerEquippedItems, InventoryType.RetainerMarket,
    ];
    private readonly HashSet<uint> observed = [];
    private readonly HashSet<uint> nonEquipment = [];
    private readonly HashSet<(byte Slot, ItemModel Model)> observedModels = [];
    private ILookup<uint, uint>? cabinet;
    private ILookup<uint, ShopRequirement>? shops;
    private ulong character;
    private long nextScan;
    private string? historyFile;
    private bool historyWritable;

    public void Scan(NativeActor? player)
    {
        var current = player is null ? 0 : ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address)->ContentId;
        if (current != character)
        {
            character = current; nextScan = 0; observed.Clear(); observedModels.Clear();
            historyFile = current == 0 ? null : Path.Combine(directory, $"appearance-unlocks-{current:x16}.json");
            historyWritable = LoadHistory();
        }
        if (character == 0 || Environment.TickCount64 < nextScan) return;
        nextScan = Environment.TickCount64 + 2000;
        var before = observed.Count;
        void Observe(uint id)
        {
            if (id == 0) return;
            ObserveItem(id > 1000000u ? id - 1000000u : id > 500000u ? id - 500000u : id);
        }
        var inventory = InventoryManager.Instance();
        if (inventory != null)
            foreach (var type in Inventories)
            {
                var container = inventory->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded) continue;
                for (var index = 0; index < container->Size; index++)
                {
                    var item = container->GetInventorySlot(index);
                    if (item != null) { Observe(item->ItemId); Observe(item->GlamourId); }
                }
            }
        var mirage = MirageManager.Instance();
        if (mirage != null && mirage->PrismBoxLoaded)
            foreach (var id in mirage->PrismBoxItemIds) Observe(id);
        if (mirage != null && mirage->GlamourPlatesLoaded)
            foreach (var plate in mirage->GlamourPlates)
                foreach (var id in plate.ItemIds) Observe(id);
        if (observed.Count != before) SaveHistory();
    }

    private void ObserveItem(uint id)
    {
        if (observed.Contains(id) || nonEquipment.Contains(id)) return;
        if (data.GetExcelSheet<Item>().TryGetRow(id, out var item))
            for (byte slot = 0; slot < AppearanceModelEncoding.SlotCount; slot++)
                if (GameEquipmentRows.TryResolve(item.EquipSlotCategory.RowId, item.ModelMain, item.ModelSub, slot, out var model)
                    && model.Primary != 0)
                { observed.Add(id); observedModels.Add((slot, model)); }
        if (!observed.Contains(id)) nonEquipment.Add(id);
    }

    private bool LoadHistory()
    {
        if (historyFile is not { } path || !File.Exists(path)) return true;
        try
        {
            if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("Appearance unlock history exceeds the size limit.");
            foreach (var id in JsonSerializer.Deserialize<uint[]>(File.ReadAllBytes(path)) ?? []) ObserveItem(id);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            log.Warning(exception, "Could not read the character's appearance unlock history.");
            return false;
        }
    }

    private void SaveHistory()
    {
        if (!historyWritable || historyFile is not { } path) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(observed.Order()));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            historyWritable = false;
            log.Warning(exception, "Could not save the character's appearance unlock history.");
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { log.Debug(exception, "Could not remove a temporary appearance unlock file."); }
        }
    }

    private bool ItemUnlocked(byte slot, ulong identity)
    {
        if (ItemIdentity.Decode(identity) is not { Kind: ItemIdentityKind.Item } item) return true;
        var id = item.RowId;
        if (observed.Contains(id) || data.GetExcelSheet<Item>().TryGetRow(id, out var row)
            && GameEquipmentRows.TryResolve(row.EquipSlotCategory.RowId, row.ModelMain, row.ModelSub, slot, out var model)
            && observedModels.Contains((slot, model))) return true;
        var ui = UIState.Instance();
        if (character == 0 || ui == null) return false;
        cabinet ??= data.GetExcelSheet<Lumina.Excel.Sheets.Cabinet>().ToLookup(row => row.Item.RowId, row => row.RowId);
        if (ui->Cabinet.IsCabinetLoaded())
            foreach (var cabinetRow in cabinet[id])
                if (ui->Cabinet.IsItemInCabinet(cabinetRow)) return true;
        if (shops is null)
        {
            var gilShops = data.GetExcelSheet<GilShop>();
            shops = data.GetSubrowExcelSheet<GilShopItem>().SelectMany(rows => rows).ToLookup(row => row.Item.RowId,
                row => new ShopRequirement(row.QuestRequired[0].RowId, row.QuestRequired[1].RowId,
                    gilShops.TryGetRow(row.RowId, out var shop) ? shop.Quest.RowId : 0, row.AchievementRequired.RowId));
        }
        bool Quest(uint quest) => quest == 0 || ui->IsUnlockLinkUnlockedOrQuestCompleted(quest);
        foreach (var gate in shops[id])
            if (Quest(gate.First) && Quest(gate.Second) && Quest(gate.Shop)
                && (gate.Achievement == 0 || ui->Achievement.IsLoaded() && ui->Achievement.IsComplete((int)gate.Achievement))) return true;
        return false;
    }

    public AppearanceState Filter(AppearanceState state, ActorRuleContext actor, AppearancePanel designs)
    {
        if (state.Get<EquipmentBody>(ModuleId.Equipment) is { } equipment)
            state = state.With(equipment with
            {
                Slots = equipment.Slots.Select(slot => slot.ApplyItem && !ItemUnlocked(slot.Slot, slot.ItemId) ? slot with { Flags = (byte)(slot.Flags & ~1) } : slot).ToImmutableArray(),
            });
        if (state.Get<CustomizationBody>(ModuleId.Customization) is not { Representation: 0 } customize) return state;
        var selected = customize.ApplyMask;
        var ui = UIState.Instance();
        foreach (var field in new[] { 6, 33 })
            if ((selected & (1UL << field)) != 0 && designs.CustomizationUnlockLink(customize, actor.Gender, actor.Clan, actor.Face, field) is > 0 and var link
                && (character == 0 || ui == null || !ui->IsUnlockLinkUnlocked(link))) selected &= ~(1UL << field);
        return state.With(customize with { ApplyMask = selected });
    }
}
