using System;
using System.Collections.Generic;
using System.Linq;
using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;

namespace AetherMarket.Profit;

/// <summary>Somewhere on a map: an NPC, a gathering node or a monster. X/Y are the coordinates the game shows.</summary>
public sealed record Spot(string Who, string Zone, uint Territory, uint Map, float X, float Y, bool Tribe = false);

public sealed record RecipeInfo(uint Id, uint Result, int Amount, int Job, int Level, int Stars, bool CanHq, (uint Item, int Count)[] Parts);
/// <summary>An item a vendor sells for gil. Gated = every shop selling it wants a quest or achievement first.</summary>
public sealed record VendorInfo(uint Item, int Price, bool Gated, List<Spot> Spots);
public sealed record GatherInfo(uint Item, bool Miner, int Level, bool Timed, List<Spot> Spots);
public enum ItemGroup { Materials, Food, Housing, Gear, Minions, Other }
public enum RetainerKind { Combat, Miner, Botanist, Fisher }
public sealed record VentureInfo(uint Id, uint Item, RetainerKind Kind, int Level, int Cost, int Minutes, int Required, int[] Quantity, int[] Threshold);
public sealed record LeveInfo(uint Id, string Name, uint Item, int Count, int Repeats, bool MultiItem, int Job, int Level, int Gil, int Exp, string Place);
public sealed record SealInfo(uint Item, int Cost, int Rank, HashSet<int> Companies);
/// <summary>An item bought with something other than gil. Also = other things the same trade wants.</summary>
public sealed record TradeInfo(uint Currency, uint Item, int Count, int Cost, string Also, List<Spot> Spots);

/// <summary>
/// What the money-making tools need from the game's own files: recipes, shops and where they are, gathering nodes,
/// ventures, leves and currency exchanges. Reading it here (rather than from a website) keeps it right after patches.
/// Has no Dalamud dependency. Build() takes a few seconds, so call it off the game's thread.
/// </summary>
public sealed class ProfitData
{
    public static readonly string[] CraftJobs = { "Carpenter", "Blacksmith", "Armorer", "Goldsmith", "Leatherworker", "Weaver", "Alchemist", "Culinarian" };

    public readonly Dictionary<uint, string> Names = new();
    public readonly HashSet<uint> Marketable = new();
    /// <summary>Things that go in stacks of more than one.</summary>
    public readonly HashSet<uint> Stackable = new();
    public readonly Dictionary<uint, int> VendorBuys = new();
    public readonly Dictionary<uint, string> Category = new();
    public readonly Dictionary<uint, uint> Icons = new();
    public readonly Dictionary<uint, uint> EquipSlot = new();
    public readonly Dictionary<uint, ItemGroup> Groups = new();
    /// <summary>Coffers whose pieces can be told from their English names ("Star Pilot Attire Coffer" → "Star Pilot Helm", …).</summary>
    public readonly Dictionary<uint, List<uint>> NamedCoffers = new();
    public readonly List<RecipeInfo> Recipes = new();
    public readonly Dictionary<uint, VendorInfo> Vendors = new();
    public readonly List<GatherInfo> Gathering = new();
    public readonly List<VentureInfo> Ventures = new();
    public readonly List<LeveInfo> Leves = new();
    public readonly List<SealInfo> Seals = new();
    public readonly List<TradeInfo> Trades = new();
    public readonly List<uint> TreasureMaps = new();
    /// <summary>The maps miners and botanists can find, one per allowance, with the level each takes. No sheet says at which nodes.</summary>
    public readonly Dictionary<uint, int> GatheredMaps = new();
    public readonly List<uint> Tomestones = new();

    private readonly GameData game;
    private readonly Dictionary<uint, List<Spot>> npcSpots = new();
    private readonly Dictionary<uint, List<Spot>> shopSpots = new();

    public string Name(uint item) => Names.TryGetValue(item, out var n) ? n : $"Item {item}";

    private ProfitData(GameData game) => this.game = game;

    /// <summary>For tests: an empty one to fill in by hand (nothing is read from the game).</summary>
    internal static ProfitData Empty() => new(null!);

    public static ProfitData Build(GameData game)
    {
        var d = new ProfitData(game);
        d.ReadItems();
        d.ReadNpcPlaces();
        d.ReadShopOwners();
        d.ReadRecipes();
        d.ReadVendors();
        d.ReadGathering();
        d.ReadVentures();
        d.ReadLeves();
        d.ReadSeals();
        d.ReadTrades();
        return d;
    }

    private Lumina.Excel.ExcelSheet<T> Sheet<T>() where T : struct, Lumina.Excel.IExcelRow<T> => game.GetExcelSheet<T>()!;
    private Lumina.Excel.SubrowExcelSheet<T> Subrows<T>() where T : struct, Lumina.Excel.IExcelSubrow<T> => game.GetSubrowExcelSheet<T>()!;

    /// <summary>Item names without the soft hyphens and icon characters the game mixes in.</summary>
    private static string Clean(string s) => new(s.Where(c => c != '­' && (c < '' || c > '')).ToArray());

    private void ReadItems()
    {
        foreach (var it in Sheet<Item>())
        {
            var name = Clean(it.Name.ExtractText());
            if (name.Length == 0) continue;
            Names[it.RowId] = name;
            if (it.ItemSearchCategory.RowId != 0 && !it.IsUntradable) Marketable.Add(it.RowId);
            if (it.StackSize > 1) Stackable.Add(it.RowId);
            if (it.PriceLow > 0) VendorBuys[it.RowId] = (int)it.PriceLow;
            Category[it.RowId] = it.ItemUICategory.ValueNullable?.Name.ExtractText() ?? "";
            Icons[it.RowId] = it.Icon;
            if (it.EquipSlotCategory.RowId != 0) EquipSlot[it.RowId] = it.EquipSlotCategory.RowId;
            Groups[it.RowId] = it.ItemUICategory.RowId switch
            {
                81 => ItemGroup.Minions,
                44 or 45 or 46 or 47 => ItemGroup.Food,
                >= 48 and <= 56 => ItemGroup.Materials,
                _ => it.ItemSearchCategory.ValueNullable?.Category switch { 1 or 2 => ItemGroup.Gear, 4 => ItemGroup.Housing, _ => ItemGroup.Other },
            };
            // Timeworn maps are the "treasure map" item action; the English name check would miss other languages.
            if (it.FilterGroup == 18 && Marketable.Contains(it.RowId)) TreasureMaps.Add(it.RowId);
        }
        foreach (var t in Sheet<TomestonesItem>().Where(t => t.Tomestones.RowId > 0 && t.Item.RowId > 0).OrderBy(t => t.Tomestones.RowId))
            if (!Tomestones.Contains(t.Item.RowId)) Tomestones.Add(t.Item.RowId);

        // Coffer contents aren't in the game's files, but the pieces share the coffer's name.
        var english = new List<(uint Id, string Name)>();
        foreach (var it in game.GetExcelSheet<Item>(Lumina.Data.Language.English)!)
            if (Marketable.Contains(it.RowId)) english.Add((it.RowId, Clean(it.Name.ExtractText())));
        foreach (var (id, name) in english)
        {
            var set = name.EndsWith(" Attire Coffer", StringComparison.Ordinal) ? name[..^14] : name.EndsWith(" Coffer", StringComparison.Ordinal) ? name[..^7] : "";
            if (set.Length < 4 || EquipSlot.ContainsKey(id)) continue;
            var pieces = english.Where(e => EquipSlot.ContainsKey(e.Id) && (e.Name == set || e.Name.StartsWith(set + " ", StringComparison.Ordinal))).Select(e => e.Id).ToList();
            if (pieces.Count >= 2) NamedCoffers[id] = pieces;
        }
    }

    /// <summary>A named spot from map coordinates (monsters). Null if the map isn't a real place.</summary>
    public Spot? SpotOnMap(string who, uint map, float x, float y)
        => Sheet<Map>().GetRowOrDefault(map) is { } m && m.PlaceName.ValueNullable?.Name.ExtractText() is { Length: > 0 } zone
            ? new Spot(who, zone, m.TerritoryType.RowId, map, x, y) : null;

    public string MonsterName(uint id)
    {
        var n = Sheet<BNpcName>().GetRowOrDefault(id)?.Singular.ExtractText() ?? "";
        return n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..] : $"Monster {id}";
    }

    // ------------------------------------------------------------------ where things are

    public static float MapCoord(float world, int offset, int sizeFactor)
    {
        float c = sizeFactor / 100f;
        return 41f / c * (((world + offset) * c + 1024f) / 2048f) + 1f;
    }

    private Spot? MakeSpot(string who, uint territory, uint map, float worldX, float worldZ)
    {
        if (Sheet<Map>().GetRowOrDefault(map) is not { } m || m.SizeFactor == 0) return null;
        var zone = m.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
        if (zone.Length == 0) return null;
        return new Spot(who, zone, territory, map, MapCoord(worldX, m.OffsetX, m.SizeFactor), MapCoord(worldZ, m.OffsetY, m.SizeFactor));
    }

    /// <summary>Every always-present NPC's position, from the zones' layout files (seasonal-event layers are left out).</summary>
    private void ReadNpcPlaces()
    {
        var residents = Sheet<ENpcResident>();
        // Allied society vendors want reputation first, and say whose they are in their name or title.
        var tribes = Sheet<BeastTribe>().Select(t => t.Name.ExtractText()).Where(n => n.Length >= 4)
                                        .Select(n => n.EndsWith('s') ? n[..^1] : n).Distinct().ToList();
        void Add(uint npc, uint territory, uint map, float x, float z)
        {
            if (residents.GetRowOrDefault(npc) is not { } r) return;
            var name = r.Singular.ExtractText();
            if (name.Length == 0 || MakeSpot(name, territory, map, x, z) is not { } spot) return;
            if (!npcSpots.TryGetValue(npc, out var list)) npcSpots[npc] = list = new();
            if (list.Any(s => s.Territory == territory)) return;
            var about = $"{name} {r.Title.ExtractText()}";
            list.Add(spot with { Tribe = tribes.Any(t => about.Contains(t, StringComparison.OrdinalIgnoreCase)) });
        }

        var seen = new HashSet<string>();
        foreach (var t in Sheet<TerritoryType>())
        {
            var bg = t.Bg.ExtractText();
            int cut = bg.IndexOf("/level/", StringComparison.Ordinal);
            if (cut < 0 || t.Map.RowId == 0 || !seen.Add(bg)) continue;
            LgbFile? lgb;
            try { lgb = game.GetFile<LgbFile>($"bg/{bg[..cut]}/level/planevent.lgb"); }
            catch { continue; }                                              // a layout this Lumina can't read: skip the zone
            if (lgb == null) continue;
            foreach (var layer in lgb.Layers)
            {
                if (layer.FestivalID != 0) continue;
                foreach (var o in layer.InstanceObjects)
                    if (o.AssetType == LayerEntryType.EventNPC && o.Object is LayerCommon.ENPCInstanceObject npc)
                        Add(npc.ParentData.ParentData.BaseId, t.RowId, t.Map.RowId, o.Transform.Translation.X, o.Transform.Translation.Z);
            }
        }
        foreach (var l in Sheet<Level>())
            if (l.Type == 8 && !npcSpots.ContainsKey(l.Object.RowId))
                Add(l.Object.RowId, l.Territory.RowId, l.Map.RowId, l.X, l.Z);
    }

    /// <summary>Which shops each placed NPC opens, following its menus. Shop ids carry their type in the top 16 bits.</summary>
    private void ReadShopOwners()
    {
        var topics = Sheet<TopicSelect>();
        var pre = Sheet<PreHandler>();
        var talks = Sheet<CustomTalk>();
        var inclusion = Sheet<InclusionShop>();
        var series = Subrows<InclusionShopSeries>();

        void Walk(uint id, List<Spot> spots, int depth)
        {
            if (id == 0 || depth > 5) return;
            switch (id >> 16)
            {
                case 0x04 or 0x1B:
                    if (!shopSpots.TryGetValue(id, out var list)) shopSpots[id] = list = new();
                    foreach (var s in spots)
                        if (!list.Any(x => x.Territory == s.Territory && x.Who == s.Who)) list.Add(s);
                    break;
                case 0x32 when topics.GetRowOrDefault(id) is { } t:
                    foreach (var s in t.Shop) Walk(s.RowId, spots, depth + 1);
                    break;
                case 0x36 when pre.GetRowOrDefault(id) is { } p:
                    Walk(p.Target.RowId, spots, depth + 1);
                    break;
                case 0x0B when talks.GetRowOrDefault(id) is { } c:
                    foreach (var s in c.Script) Walk(s.ScriptArg, spots, depth + 1);
                    Walk(c.SpecialLinks.RowId, spots, depth + 1);
                    break;
                case 0x3A when inclusion.GetRowOrDefault(id) is { } inc:
                    foreach (var cat in inc.Category)
                        if (cat.RowId != 0 && cat.ValueNullable is { } cv && series.GetRowOrDefault(cv.InclusionShopSeries.RowId) is { } rows)
                            foreach (var row in rows) Walk(row.SpecialShop.RowId, spots, depth + 1);
                    break;
            }
        }

        var npcs = Sheet<ENpcBase>();
        var fate = Sheet<FateShop>();
        foreach (var (npc, spots) in npcSpots)
        {
            if (npcs.GetRowOrDefault(npc) is { } b)
                foreach (var d in b.ENpcData) Walk(d.RowId, spots, 0);
            if (fate.GetRowOrDefault(npc) is { } f)                          // gemstone traders are keyed by the NPC itself
                foreach (var s in f.SpecialShop) Walk(s.RowId, spots, 0);
            if (ShadowbringersTraders.TryGetValue(npc, out var shop)) Walk(shop, spots, 0);
        }
    }

    /// <summary>The Shadowbringers gemstone traders' shops: the game opens these from a script, so no sheet links them.</summary>
    private static readonly Dictionary<uint, uint> ShadowbringersTraders = new()
    {
        [1027998] = 1769957, [1027538] = 1769958, [1027385] = 1769959, [1027497] = 1769960,
        [1027892] = 1769961, [1027665] = 1769962, [1027709] = 1769963, [1027766] = 1769964,
    };

    /// <summary>Two scrip shops marked as tomestone shops in the sheet.</summary>
    private static readonly HashSet<uint> MislabelledScripShops = new() { 1770637, 1770638 };

    // ------------------------------------------------------------------ what there is to do

    private void ReadRecipes()
    {
        foreach (var r in Sheet<Recipe>())
        {
            uint result = r.ItemResult.RowId;
            if (result == 0 || !Marketable.Contains(result) || r.AmountResult == 0) continue;
            if (r.RecipeLevelTable.ValueNullable is not { } lvl) continue;
            var parts = new List<(uint, int)>();
            for (int i = 0; i < r.Ingredient.Count; i++)
                if (r.Ingredient[i].RowId is > 0 and < uint.MaxValue && r.AmountIngredient[i] > 0) parts.Add((r.Ingredient[i].RowId, r.AmountIngredient[i]));
            if (parts.Count > 0)
                Recipes.Add(new RecipeInfo(r.RowId, result, r.AmountResult, (int)r.CraftType.RowId, lvl.ClassJobLevel, lvl.Stars, r.CanHq, parts.ToArray()));
        }
    }

    private void ReadVendors()
    {
        var items = Sheet<Item>();
        var shops = Sheet<GilShop>();
        var open = new Dictionary<uint, List<Spot>>();
        var gated = new Dictionary<uint, List<Spot>>();
        foreach (var rows in Subrows<GilShopItem>())
        {
            if (!shopSpots.TryGetValue(rows.RowId, out var spots)) continue; // nobody you can walk up to sells it
            if (shops.GetRowOrDefault(rows.RowId) is not { } shop || shop.FestivalId != 0) continue;
            foreach (var r in rows)
            {
                if (r.Item.RowId == 0) continue;
                bool locked = shop.Quest.RowId != 0 || r.AchievementRequired.RowId != 0 || r.QuestRequired.Any(q => q.RowId != 0);
                foreach (var s in spots)
                {
                    var into = locked || s.Tribe ? gated : open;
                    if (!into.TryGetValue(r.Item.RowId, out var list)) into[r.Item.RowId] = list = new();
                    if (!list.Contains(s)) list.Add(s);
                }
            }
        }
        foreach (var id in open.Keys.Union(gated.Keys))
            if (items.GetRowOrDefault(id) is { PriceMid: > 0 } it)
                Vendors[id] = new VendorInfo(id, (int)it.PriceMid, !open.ContainsKey(id), open.TryGetValue(id, out var o) ? o : gated[id]);
    }

    private void ReadGathering()
    {
        var gatherItems = Sheet<GatheringItem>();
        var exported = Sheet<ExportedGatheringPoint>();
        var transient = Sheet<GatheringPointTransient>();
        var places = new Dictionary<uint, (List<Spot> Spots, bool Timed)>();
        foreach (var p in Sheet<GatheringPoint>())
        {
            uint b = p.GatheringPointBase.RowId;
            if (b == 0 || p.TerritoryType.RowId <= 1 || p.TerritoryType.ValueNullable is not { } terr) continue;
            if (exported.GetRowOrDefault(b) is not { } e || (e.X == 0 && e.Y == 0)) continue;
            if (MakeSpot(p.PlaceName.ValueNullable?.Name.ExtractText() ?? "", terr.RowId, terr.Map.RowId, e.X, e.Y) is not { } spot) continue;
            bool timed = transient.GetRowOrDefault(p.RowId) is { } t &&
                         (t.GatheringRarePopTimeTable.RowId != 0 || (t.EphemeralStartTime != 65535 && t.EphemeralStartTime != t.EphemeralEndTime));
            if (!places.TryGetValue(b, out var have)) have = (new(), true);
            if (!have.Spots.Any(s => s.Territory == spot.Territory)) have.Spots.Add(spot);
            places[b] = (have.Spots, have.Timed && timed);
        }

        var found = new Dictionary<(uint, bool), GatherInfo>();
        foreach (var b in Sheet<GatheringPointBase>())
        {
            uint type = b.GatheringType.RowId;                               // 0 mining, 1 quarrying, 2 logging, 3 harvesting
            if (type > 3 || !places.TryGetValue(b.RowId, out var place)) continue;
            foreach (var g in b.Item)
            {
                if (g.RowId == 0 || gatherItems.GetRowOrDefault(g.RowId) is not { } gi || !Marketable.Contains(gi.Item.RowId)) continue;
                int level = gi.GatheringItemLevel.ValueNullable?.GatheringItemLevel ?? b.GatheringLevel;
                var key = (gi.Item.RowId, type < 2);
                if (!found.TryGetValue(key, out var old)) found[key] = new GatherInfo(gi.Item.RowId, type < 2, level, place.Timed, place.Spots.ToList());
                else
                {
                    foreach (var s in place.Spots) if (!old.Spots.Any(x => x.Territory == s.Territory)) old.Spots.Add(s);
                    found[key] = old with { Timed = old.Timed && place.Timed, Level = Math.Min(old.Level, level) };
                }
            }
        }
        Gathering.AddRange(found.Values);

        foreach (var g in gatherItems)
            if (TreasureMaps.Contains(g.Item.RowId)) GatheredMaps[g.Item.RowId] = g.GatheringItemLevel.ValueNullable?.GatheringItemLevel ?? 0;
    }

    private void ReadVentures()
    {
        var normal = Sheet<RetainerTaskNormal>();
        foreach (var t in Sheet<RetainerTask>())
        {
            if (t.IsRandom || t.Task.RowId == 0 || t.RetainerLevel == 0) continue;
            RetainerKind? kind = t.ClassJobCategory.RowId switch { 34 => RetainerKind.Combat, 17 => RetainerKind.Miner, 18 => RetainerKind.Botanist, 19 => RetainerKind.Fisher, _ => null };
            if (kind is not { } k || normal.GetRowOrDefault(t.Task.RowId) is not { } n || !Marketable.Contains(n.Item.RowId)) continue;
            if (t.RetainerTaskParameter.ValueNullable is not { } p) continue;
            var steps = k switch { RetainerKind.Combat => p.ItemLevelDoW, RetainerKind.Fisher => p.PerceptionFSH, _ => p.PerceptionDoL };
            Ventures.Add(new VentureInfo(t.RowId, n.Item.RowId, k, t.RetainerLevel, t.VentureCost, t.MaxTimemin,
                                         k == RetainerKind.Combat ? t.RequiredItemLevel : t.RequiredGathering,
                                         n.Quantity.Select(q => (int)q).ToArray(), new[] { 0 }.Concat(steps.Select(s => (int)s)).ToArray()));
        }
    }

    private void ReadLeves()
    {
        foreach (var c in Sheet<CraftLeve>())
        {
            if (c.Leve.RowId == 0 || c.Leve.ValueNullable is not { } l || l.ClassJobLevel == 0) continue;
            var items = Enumerable.Range(0, c.Item.Count).Where(i => c.Item[i].RowId != 0 && c.ItemCount[i] > 0).ToList();
            if (items.Count == 0 || !Marketable.Contains(c.Item[items[0]].RowId)) continue;
            int job = (int)l.LeveAssignmentType.RowId - 5;                   // 5 = carpenter … 12 = culinarian
            if (job is < 0 or > 7) continue;
            Leves.Add(new LeveInfo(l.RowId, l.Name.ExtractText(), c.Item[items[0]].RowId, c.ItemCount[items[0]], c.Repeats, items.Count > 1, job,
                                   l.ClassJobLevel, (int)l.GilReward, (int)l.ExpReward, l.PlaceNameIssued.ValueNullable?.Name.ExtractText() ?? ""));
        }
    }

    private void ReadSeals()
    {
        var cats = Sheet<GCScripShopCategory>();
        var found = new Dictionary<(uint, int), SealInfo>();
        foreach (var rows in Subrows<GCScripShopItem>())
        {
            if (cats.GetRowOrDefault(rows.RowId) is not { } cat || cat.GrandCompany.RowId is 0 or > 3) continue;
            foreach (var r in rows)
            {
                if (r.CostGCSeals == 0 || !Marketable.Contains(r.Item.RowId)) continue;
                var key = (r.Item.RowId, (int)r.CostGCSeals);
                if (!found.TryGetValue(key, out var s)) found[key] = s = new SealInfo(r.Item.RowId, (int)r.CostGCSeals, (int)r.RequiredGrandCompanyRank.RowId, new());
                s.Companies.Add((int)cat.GrandCompany.RowId);
            }
        }
        Seals.AddRange(found.Values);
    }

    /// <summary>Scrip shops store a small index instead of the currency's item id.</summary>
    private static readonly Dictionary<uint, uint> ScripIndex = new() { [1] = 28, [2] = 33913, [4] = 33914, [6] = 41784, [7] = 41785 };

    private void ReadTrades()
    {
        var tomes = new Dictionary<uint, uint>();
        foreach (var t in Sheet<TomestonesItem>())
            if (t.Tomestones.RowId > 0 && t.Item.RowId > 0) tomes[t.Tomestones.RowId] = t.Item.RowId;

        uint Currency(uint id, byte type) => id is 0 or >= 8 ? id : type switch
        {
            16 => ScripIndex.TryGetValue(id, out var s) ? s : 0,
            8 => 1,
            4 => tomes.TryGetValue(id, out var t) ? t : 0,
            2 when tomes.ContainsKey(id) => tomes[id],
            _ => id,
        };

        var found = new Dictionary<(uint, uint, int, int, string), TradeInfo>();
        foreach (var shop in Sheet<SpecialShop>())
        {
            if (!shopSpots.TryGetValue(shop.RowId, out var spots) || shop.RequiredFestival.RowId != 0) continue;
            byte kind = MislabelledScripShops.Contains(shop.RowId) ? (byte)16 : shop.UseCurrencyType;
            foreach (var row in shop.Item)
            {
                var costs = row.ItemCosts.Where(c => c.ItemCost.RowId != 0 && c.CurrencyCost > 0)
                               .Select(c => (Id: Currency(c.ItemCost.RowId, kind), Cost: (int)c.CurrencyCost)).Where(c => c.Id != 0).ToList();
                if (costs.Count == 0) continue;
                foreach (var get in row.ReceiveItems)
                {
                    if (get.Item.RowId == 0 || get.ReceiveCount == 0 || !Marketable.Contains(get.Item.RowId)) continue;
                    foreach (var c in costs)
                    {
                        var also = string.Join(", ", costs.Where(o => o.Id != c.Id).Select(o => $"{o.Cost:N0} {Name(o.Id)}"));
                        var key = (c.Id, get.Item.RowId, (int)get.ReceiveCount, c.Cost, also);
                        if (!found.TryGetValue(key, out var t)) found[key] = t = new TradeInfo(c.Id, get.Item.RowId, (int)get.ReceiveCount, c.Cost, also, new());
                        foreach (var s in spots) if (!t.Spots.Contains(s)) t.Spots.Add(s);
                    }
                }
            }
        }
        Trades.AddRange(found.Values);
    }
}
