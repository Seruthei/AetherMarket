using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace AetherMarket;

/// <summary>Gear that Expert Delivery takes, and what it pays (from the game's own seal table).</summary>
public sealed record GcItem(uint Id, string Name, int Ilvl, int Seals, int Xp);

/// <summary>One market listing of turn-in gear, somewhere in your region.</summary>
public sealed record GcDeal(GcItem Item, string World, string Dc, int Price, int Quantity, bool Hq, string ListingId, DateTime Seen)
{
    public long Total => (long)Price * Quantity;
    public int SealsTotal => Item.Seals * Quantity;
    public double SealsPerGil => Price > 0 ? Item.Seals / (double)Price : Item.Seals;
    public string Key => $"{Item.Id}|{World}|{Price}|{ListingId}";
}

/// <summary>A queued purchase.</summary>
public sealed class GcOrder
{
    public int Id { get; set; }
    public uint ItemId { get; set; }
    public string Name { get; set; } = "";
    public string World { get; set; } = "";
    public string Dc { get; set; } = "";
    public int Price { get; set; }
    public int Quantity { get; set; } = 1;
    public int Seals { get; set; }
    public string DealKey { get; set; } = "";
    /// <summary>queued, claimed, traveling, walking, searching, buying, bought, dry_run, skipped, failed, cancelled.</summary>
    public string Status { get; set; } = "queued";
    public string Note { get; set; } = "";
    public int? Paid { get; set; }
    public bool CancelRequested { get; set; }
    public DateTime Queued { get; set; } = DateTime.Now;
    public DateTime Updated { get; set; } = DateTime.Now;

    public bool Finished => Status is "bought" or "dry_run" or "skipped" or "failed" or "cancelled";
    public bool Waiting => Status == "queued";
}

/// <summary>
/// GC seals: finds cheap gear in your region that turns in for lots of Grand Company seals at Expert Delivery,
/// and keeps a purchase queue that AetherMarket works through (nearest world first, so one world's buys go together).
///
/// What's sent to Universalis: your region's name and item IDs. Nothing else.
/// </summary>
public sealed class GcSeals : IDisposable
{
    private const int Batch = 100;
    private const int ListingsPerItem = 10;

    private readonly Configuration cfg;
    private readonly object gate = new();
    private List<GcItem>? items;
    private Dictionary<string, string>? worldDc;
    private List<GcDeal> deals = new();
    private CancellationTokenSource? scanCts;
    private int scannedMinSeals;

    public bool Scanning { get; private set; }
    public string ScanStatus { get; private set; } = "Not checked yet";
    public DateTime? LastScan { get; private set; }
    public int ItemCount => items?.Count ?? 0;
    public string Region { get; private set; } = "";

    public GcSeals(Configuration cfg)
    {
        this.cfg = cfg;
        // Trips that were under way when the game or plugin stopped won't carry on by themselves.
        foreach (var o in cfg.GcOrders.Where(o => !o.Finished && !o.Waiting))
        {
            o.Status = "queued";
            o.Note = "Back in the queue (AetherMarket restarted mid-trip)";
        }
        // Queued before white gear was (wrongly) let in: Expert Delivery won't take it, so don't buy it.
        var ok = (items = BuildItems()).Select(i => i.Id).ToHashSet();
        foreach (var o in cfg.GcOrders.Where(o => o.Waiting && !ok.Contains(o.ItemId)))
        {
            o.Status = "cancelled";
            o.Note = "Not green or blue: Expert Delivery won't take it";
        }
        cfg.Save();
    }

    public void Dispose() => scanCts?.Cancel();

    // ------------------------------------------------------------------ game data

    /// <summary>
    /// Expert Delivery gear: green or blue equipment you can sell to a vendor and trade on the market (white gear,
    /// crafted included, isn't accepted; repurchasable job-quest gear can't be traded, so it's left out that way).
    /// Seals and GC experience come from the game's GCSupplyDutyReward table by item level; HQ pays the same.
    /// </summary>
    private static List<GcItem> BuildItems()
    {
        var list = new List<GcItem>();
        var rewards = Services.Data.GetExcelSheet<GCSupplyDutyReward>();
        foreach (var it in Services.Data.GetExcelSheet<Item>())
        {
            if (it.IsUntradable || it.ItemSearchCategory.RowId == 0 || it.EquipSlotCategory.RowId == 0) continue;
            if (it.PriceLow == 0) continue;                                  // can't be sold to a vendor
            if (it.Rarity is not (2 or 3)) continue;                         // Expert Delivery takes green and blue only
            if (it.ItemUICategory.RowId == 62) continue;                     // soul crystals
            int ilvl = (int)it.LevelItem.RowId;
            if (ilvl <= 1) continue;
            var r = rewards.GetRowOrDefault((uint)ilvl);
            if (r == null || r.Value.SealsExpertDelivery == 0) continue;
            var name = ItemLookup.Clean(it.Name.ExtractText());
            if (name.Length == 0) continue;
            list.Add(new GcItem(it.RowId, name, ilvl, (int)r.Value.SealsExpertDelivery, (int)r.Value.ExperienceSupply));
        }
        return list;
    }

    private static Dictionary<string, string> BuildWorlds()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in Services.Data.GetExcelSheet<World>())
        {
            if (!w.IsPublic) continue;
            var name = w.Name.ExtractText();
            if (name.Length > 0 && DataCenters.NameOf(name) is { Length: > 0 } dc) d[name] = dc;
        }
        return d;
    }

    /// <summary>Universalis's name for your home world's region.</summary>
    public static string HomeRegion()
    {
        try
        {
            var w = Services.PlayerState.HomeWorld;
            return w.IsValid ? DataCenters.RegionOf(w.Value.Name.ExtractText()) : "";
        }
        catch { return ""; }
    }

    /// <summary>Seals you hold, and the most your rank can hold. Null if not in a Grand Company.</summary>
    public static unsafe (int Have, int Max)? SealRoom()
    {
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        var inv = InventoryManager.Instance();
        if (ps == null || inv == null || ps->GrandCompany == 0) return null;
        return ((int)inv->GetCompanySeals(ps->GrandCompany), (int)inv->GetMaxCompanySeals(ps->GrandCompany));
    }

    // ------------------------------------------------------------------ scanning

    /// <summary>Starts a price check across your region (framework thread).</summary>
    public void Refresh()
    {
        if (Scanning) return;
        items ??= BuildItems();
        worldDc ??= BuildWorlds();
        var region = HomeRegion();
        if (region.Length == 0) { ScanStatus = "Log in first (your region comes from your home world)"; return; }
        Region = region;
        Scanning = true;
        // Gear under your minimum isn't even looked up, which makes the check quicker too.
        scannedMinSeals = cfg.GcMinSeals;
        var snapshot = items.Where(i => i.Seals >= scannedMinSeals).ToList();
        ScanStatus = $"Checking {snapshot.Count:N0} items across {region.Replace('-', ' ')}…";
        scanCts = new CancellationTokenSource();
        var token = scanCts.Token;
        var worlds = worldDc;
        _ = Task.Run(() => Scan(region, snapshot, worlds, token), token);
    }

    /// <summary>Refreshes on its own while the page is being looked at and the prices are older than the setting.</summary>
    public void RefreshIfStale()
    {
        if (Scanning) return;
        // A lower minimum than last time needs items that were skipped then.
        if (LastScan == null || cfg.GcMinSeals < scannedMinSeals || (DateTime.Now - LastScan.Value).TotalMinutes >= Math.Max(2, cfg.GcRefreshMinutes))
            Refresh();
    }

    private async Task Scan(string region, List<GcItem> all, Dictionary<string, string> worlds, CancellationToken ct)
    {
        var found = new List<GcDeal>();
        int failed = 0, done = 0;
        var byId = all.ToDictionary(i => i.Id);
        try
        {
            var batches = all.Select(i => i.Id).Chunk(Batch).ToList();
            foreach (var ids in batches)
            {
                ct.ThrowIfCancellationRequested();
                var json = await Get($"https://universalis.app/api/v2/{region}/{string.Join(",", ids)}?listings={ListingsPerItem}&entries=0", ct);
                done++;
                ScanStatus = $"Checking prices… {done * 100 / batches.Count}%";
                if (json == null) { failed++; continue; }
                Parse(json, byId, worlds, found);
                await Task.Delay(150, ct); // gentle on Universalis
            }
            lock (gate) deals = found;
            LastScan = DateTime.Now;
            ScanStatus = $"{found.Count:N0} listings of {all.Count:N0} turn-in items" +
                         (failed > 0 ? $" · {failed * Batch:N0} items skipped (Universalis kept failing; next refresh tries again)" : "");
        }
        catch (OperationCanceledException) { ScanStatus = "Stopped"; }
        catch (Exception ex)
        {
            Services.Log.Warning(ex, "GC seals price check failed");
            ScanStatus = $"Price check failed: {ex.Message}";
        }
        finally { Scanning = false; }
    }

    private static Task<string?> Get(string url, CancellationToken ct) => UniversalisApi.Text(url, ct, 4);

    private static void Parse(string json, Dictionary<uint, GcItem> byId, Dictionary<string, string> worlds, List<GcDeal> into)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Object) return;
        var now = DateTime.Now;
        foreach (var p in itemsEl.EnumerateObject())
        {
            if (!uint.TryParse(p.Name, out var id) || !byId.TryGetValue(id, out var item)) continue;
            if (!p.Value.TryGetProperty("listings", out var ls) || ls.ValueKind != JsonValueKind.Array) continue;
            foreach (var l in ls.EnumerateArray())
            {
                int price = l.TryGetProperty("pricePerUnit", out var pp) ? pp.GetInt32() : 0;
                if (price <= 0) continue;
                var world = l.TryGetProperty("worldName", out var wn) ? wn.GetString() ?? "" : "";
                if (world.Length == 0) continue;
                int qty = l.TryGetProperty("quantity", out var q) ? Math.Max(1, q.GetInt32()) : 1;
                bool hq = l.TryGetProperty("hq", out var h) && h.ValueKind == JsonValueKind.True;
                var lid = l.TryGetProperty("listingID", out var li) ? li.ToString() : "";
                into.Add(new GcDeal(item, world, worlds.TryGetValue(world, out var dc) ? dc : "", price, qty, hq, lid, now));
            }
        }
    }

    /// <summary>Listings that pass your filters and aren't already queued, best seals per gil first.</summary>
    public List<GcDeal> Deals()
    {
        List<GcDeal> all;
        lock (gate) all = deals;
        var queued = cfg.GcOrders.Where(o => !o.Finished).Select(o => o.DealKey).ToHashSet();
        return all.Where(d => d.Item.Seals >= cfg.GcMinSeals && d.SealsPerGil >= cfg.GcMinSealsPerGil && (cfg.GcMaxPrice <= 0 || d.Price <= cfg.GcMaxPrice) &&
                              !queued.Contains(d.Key) && DataCenters.On(d.Dc))
                  .OrderByDescending(d => d.SealsPerGil).ThenBy(d => d.Price).ToList();
    }

    // ------------------------------------------------------------------ the queue

    public void Queue(GcDeal d)
    {
        if (cfg.GcOrders.Any(o => !o.Finished && o.DealKey == d.Key)) return;
        int id = Math.Min(-1, (cfg.GcOrders.Count == 0 ? 0 : cfg.GcOrders.Min(o => o.Id)) - 1);
        cfg.GcOrders.Add(new GcOrder
        {
            Id = id, ItemId = d.Item.Id, Name = d.Item.Name, World = d.World, Dc = d.Dc, Price = d.Price,
            Quantity = d.Quantity, Seals = d.SealsTotal, DealKey = d.Key, Note = "Waiting its turn",
        });
        cfg.Save();
    }

    public void Cancel(int id)
    {
        var o = cfg.GcOrders.FirstOrDefault(x => x.Id == id);
        if (o == null || o.Finished) return;
        if (o.Waiting) { o.Status = "cancelled"; o.Note = "Cancelled before it started"; }
        else o.CancelRequested = true;                                     // the trip under way stops itself
        o.Updated = DateTime.Now;
        cfg.Save();
    }

    public void ClearFinished()
    {
        cfg.GcOrders.RemoveAll(o => o.Finished);
        cfg.Save();
    }

    /// <summary>Seals one of this item pays at Expert Delivery (0 if it isn't turn-in gear).</summary>
    public int SealsFor(uint itemId)
    {
        items ??= BuildItems();
        return items.FirstOrDefault(i => i.Id == itemId)?.Seals ?? 0;
    }

    public bool AnyQueued => !cfg.GcPaused && cfg.GcOrders.Any(o => o.Waiting);

    public bool IsCancelled(int id) => cfg.GcOrders.FirstOrDefault(o => o.Id == id)?.CancelRequested == true;

    /// <summary>
    /// The nearest queued purchase from where the character stands (same world, then same data center, then the
    /// rest, oldest first among equals), marked claimed. Null when nothing's queued or the queue is paused.
    /// </summary>
    public Purchase? ClaimNearest(string world, string dc)
    {
        if (cfg.GcPaused) return null;
        int Dist(GcOrder o) => string.Equals(o.World, world, StringComparison.OrdinalIgnoreCase) ? 0
                             : string.Equals(o.Dc, dc, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
        var o = cfg.GcOrders.Where(x => x.Waiting).OrderBy(Dist).ThenBy(x => x.Queued).FirstOrDefault();
        if (o == null) return null;
        o.Status = "claimed";
        o.Note = "Starting";
        o.Updated = DateTime.Now;
        cfg.Save();
        return new Purchase(o.Id, o.ItemId, o.Name, false, o.World, o.Dc, o.Price, o.Quantity);
    }

    /// <summary>A step of a queued purchase (from the errand running it).</summary>
    public void Report(int id, string status, string note, int? paid)
    {
        var o = cfg.GcOrders.FirstOrDefault(x => x.Id == id);
        if (o == null) return;
        o.Status = status;
        o.Note = note;
        if (paid != null) o.Paid = paid;
        o.Updated = DateTime.Now;
        if (o.Finished)
        {
            // Bought or gone: that listing comes off the deal list straight away.
            if (status is "bought" or "skipped") lock (gate) deals = deals.Where(d => d.Key != o.DealKey).ToList();
            cfg.Save();
        }
    }
}
