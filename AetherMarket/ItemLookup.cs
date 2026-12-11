using System;
using System.Collections.Generic;
using Lumina.Excel.Sheets;

namespace AetherMarket;

/// <summary>Maps the item name shown in the price window to an item ID.</summary>
public static class ItemLookup
{
    private static Dictionary<string, uint>? byName;
    private static Dictionary<uint, string>? byId;
    private static HashSet<uint>? marketable;

    private static void Build()
    {
        byName = new(StringComparer.OrdinalIgnoreCase);
        byId = new();
        marketable = new();
        var sheet = Services.Data.GetExcelSheet<Item>();
        foreach (var row in sheet)
        {
            var name = Clean(row.Name.ExtractText());
            if (name.Length == 0) continue;
            byName.TryAdd(name, row.RowId);
            byId[row.RowId] = name;
            if (row.ItemSearchCategory.RowId != 0 && !row.IsUntradable) marketable.Add(row.RowId);
            npcPrice[row.RowId] = (int)row.PriceLow;
            category[row.RowId] = row.ItemUICategory.RowId;
        }
    }

    private static readonly Dictionary<uint, int> npcPrice = new();
    private static readonly Dictionary<uint, uint> category = new();

    /// <summary>What an NPC pays for one (0 = it won't buy it).</summary>
    public static int NpcPrice(uint id)
    {
        if (byId == null) Build();
        return npcPrice.GetValueOrDefault(id);
    }

    /// <summary>The item's ItemUICategory (what category rules go by), 0 if unknown.</summary>
    public static uint Category(uint id)
    {
        if (byId == null) Build();
        return category.GetValueOrDefault(id);
    }

    /// <summary>The item can be put up on the market board.</summary>
    public static bool Marketable(uint id)
    {
        if (marketable == null) Build();
        return marketable!.Contains(id);
    }

    public static uint IdFor(string name)
    {
        if (byName == null) Build();
        return byName!.TryGetValue(Clean(name), out var id) ? id : 0;
    }

    /// <summary>
    /// A name the game cut short ("Story-spinner's Headdre…"): the items whose names start with what's shown.
    /// </summary>
    public static List<uint> IdsStartingWith(string prefix)
    {
        if (byId == null) Build();
        var res = new List<uint>();
        if (prefix.Length < 3) return res;
        foreach (var (id, name) in byId!)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) res.Add(id);
        return res;
    }

    /// <summary>
    /// Item names as one plain line. The price window breaks long names over two lines,
    /// so the text read from it can contain line breaks (and the game's soft hyphens).
    /// </summary>
    public static string Clean(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new System.Text.StringBuilder(name.Length);
        bool space = false;
        foreach (var c in name)
        {
            if (c == '­' || c == '​') continue;    // soft hyphen / zero-width space
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string NameFor(uint id)
    {
        if (byId == null) Build();
        return byId!.TryGetValue(id, out var n) ? n : $"Item #{id}";
    }
}
