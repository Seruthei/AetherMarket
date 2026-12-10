using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace AetherMarket;

/// <summary>Where a stack is: which container, which slot, how many.</summary>
public readonly record struct StackAt(InventoryType Container, int Slot, int Quantity);

/// <summary>Everything of one item (one quality) you carry, with what the sell rules need to know about it.</summary>
public sealed class StockItem
{
    public uint ItemId { get; init; }
    public bool Hq { get; init; }
    public string Name { get; init; } = "";
    public string Source { get; set; } = "Bags";
    public List<StackAt> Stacks { get; } = new();
    public int Quantity => Stacks.Sum(s => s.Quantity);
    /// <summary>Can go on the market board.</summary>
    public bool Marketable { get; init; }
    /// <summary>What an NPC pays for one (0 = it can't be sold to one).</summary>
    public int NpcPrice { get; init; }
    public uint Category { get; init; }
    public string CategoryName { get; init; } = "";
    public bool Crafted { get; set; }
    public bool InGearset { get; set; }
    public bool IsGear { get; init; }
    public int StackSize { get; init; } = 1;
}

/// <summary>Reads your bags (and, as set, armoury chest, crystals and saddlebag) for the sell rules.</summary>
public static unsafe class Stock
{
    public static readonly InventoryType[] Bags =
        { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 };

    private static readonly InventoryType[] Armoury =
    {
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    };

    private static readonly InventoryType[] Saddlebag =
        { InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2 };

    /// <summary>All you carry that the sell rules may look at, one entry per item and quality.</summary>
    public static List<StockItem> Read(Configuration cfg, bool withSaddlebag = false)
    {
        var found = new Dictionary<(uint, bool), StockItem>();
        var inv = InventoryManager.Instance();
        if (inv == null) return new();
        var gearset = cfg.KeepGearsetItems ? GearsetItems() : new HashSet<uint>();

        void Scan(InventoryType type, string source)
        {
            var c = inv->GetInventoryContainer(type);
            if (c == null || !c->IsLoaded) return;
            for (int i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s == null || s->ItemId == 0 || s->Quantity == 0) continue;
                if (s->Flags.HasFlag(InventoryItem.ItemFlags.Collectable)) continue;      // can't be listed
                bool hq = s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
                var key = (s->ItemId, hq);
                if (!found.TryGetValue(key, out var item))
                {
                    item = Describe(s->ItemId, hq);
                    if (item == null) continue;
                    item.Source = source;
                    found[key] = item;
                }
                item.Stacks.Add(new StackAt(type, i, (int)s->Quantity));
                if (s->CrafterContentId != 0) item.Crafted = true;
                if (gearset.Contains(s->ItemId)) item.InGearset = true;
            }
        }

        foreach (var b in Bags) Scan(b, "Bags");
        if (cfg.SellCrystals) Scan(InventoryType.Crystals, "Crystals");
        if (cfg.SellFromArmoury) foreach (var a in Armoury) Scan(a, "Armoury");
        if (withSaddlebag || cfg.SellFromSaddlebag) foreach (var s in Saddlebag) Scan(s, "Saddlebag");
        return found.Values.OrderBy(i => i.Name).ToList();
    }

    /// <summary>The item sheet's facts about an item. Null for one that can never be traded.</summary>
    private static StockItem? Describe(uint itemId, bool hq)
    {
        var row = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId);
        if (row is not { } it || it.IsUntradable) return null;
        return new StockItem
        {
            ItemId = itemId, Hq = hq, Name = it.Name.ExtractText(),
            Marketable = it.ItemSearchCategory.RowId != 0,
            NpcPrice = (int)it.PriceLow,
            Category = it.ItemUICategory.RowId,
            CategoryName = it.ItemUICategory.ValueNullable?.Name.ExtractText() ?? "",
            IsGear = it.EquipSlotCategory.RowId != 0,
            StackSize = (int)Math.Max(1, it.StackSize),
        };
    }

    /// <summary>Items in any of your gear sets.</summary>
    private static HashSet<uint> GearsetItems()
    {
        var set = new HashSet<uint>();
        var m = RaptureGearsetModule.Instance();
        if (m == null) return set;
        for (int i = 0; i < 100; i++)
        {
            var e = m->GetGearset(i);
            if (e == null || !e->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.Exists)) continue;
            foreach (ref var g in e->Items) if (g.ItemId != 0) set.Add(g.ItemId % 1_000_000);
        }
        return set;
    }

    /// <summary>
    /// Moves one stack from the saddlebag to the first free slot in your bags. The saddlebag's contents are only known
    /// once it has been opened this session. False when it couldn't.
    /// </summary>
    public static bool MoveToBags(StackAt from)
    {
        var inv = InventoryManager.Instance();
        if (inv == null || !Saddlebag.Contains(from.Container)) return false;
        foreach (var b in Bags)
        {
            var c = inv->GetInventoryContainer(b);
            if (c == null) continue;
            for (int i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s != null && s->ItemId != 0) continue;
                inv->MoveItemSlot(from.Container, (ushort)from.Slot, b, (ushort)i, true);
                return true;
            }
        }
        return false;
    }

    public static bool IsSaddlebag(InventoryType t) => Saddlebag.Contains(t);

    /// <summary>That slot still holds this item, in this quality.</summary>
    public static bool Holds(StackAt at, uint itemId, bool hq)
    {
        var inv = InventoryManager.Instance();
        var c = inv == null ? null : inv->GetInventoryContainer(at.Container);
        var s = c == null ? null : c->GetInventorySlot(at.Slot);
        return s != null && s->ItemId == itemId && s->Quantity > 0 && s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == hq;
    }
}
