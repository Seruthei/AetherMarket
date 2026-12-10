using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace AetherMarket;

/// <summary>Where a recorded sale came from.</summary>
public enum SaleSource
{
    /// <summary>The game's sale notice in chat, or the banner across the screen.</summary>
    Notice,
    /// <summary>A retainer's Sale History window, read on a run.</summary>
    History,
    /// <summary>The listing was gone at the next visit and no run took it off.</summary>
    Gone,
    /// <summary>Universalis' recent sales show a sale at exactly your listing's price and quantity.</summary>
    Universalis,
}

/// <summary>One sale in the ledger.</summary>
public class SaleRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime At { get; set; }
    public uint ItemId { get; set; }
    public bool Hq { get; set; }
    public string Name { get; set; } = "";
    public int Quantity { get; set; } = 1;
    /// <summary>The listing price per unit.</summary>
    public int UnitPrice { get; set; }
    /// <summary>What the retainer got for the whole stack, after the market fee. From Sale History when known.</summary>
    public long Net { get; set; }
    public string Retainer { get; set; } = "";
    public string Character { get; set; } = "";
    public SaleSource Source { get; set; }
    /// <summary>Might not be a sale (a listing that vanished while the item turned up in your bags or the retainer's).</summary>
    public bool Uncertain { get; set; }
    /// <summary>You said: not a sale, leave it out of the totals.</summary>
    public bool Dismissed { get; set; }
    /// <summary>You said: count it, even though it was uncertain.</summary>
    public bool Confirmed { get; set; }
    /// <summary>When the listing was first seen up, if known (for "how long it sat").</summary>
    public DateTime? ListedSince { get; set; }

    public long Gross => (long)UnitPrice * Math.Max(1, Quantity);
    /// <summary>Counts toward the totals, the chart and the hints.</summary>
    public bool Counts => !Dismissed && (!Uncertain || Confirmed);
    /// <summary>Seen as a sale by the game itself (notice or Sale History), not worked out.</summary>
    public bool IsConfirmedSource => Source is SaleSource.Notice or SaleSource.History;
}

/// <summary>
/// The sales ledger, kept on this PC (sales.json in the plugin folder). Fills itself from the game's sale notices,
/// each retainer's Sale History (read on runs), listings found gone between visits, and Universalis' recent sales.
/// The same sale seen two ways is recorded once. Framework thread only.
/// </summary>
public static class Sales
{
    private static Configuration? cfg;
    private static Store? store;
    private static Board? board;
    private static string path = "";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>Newest first.</summary>
    public static List<SaleRecord> All { get; private set; } = new();
    /// <summary>Changes whenever the ledger changes, so pages can cache their sums.</summary>
    public static int Version { get; private set; }

    public static void Init(Configuration c, Store s, Board b, string directory)
    {
        cfg = c;
        store = s;
        board = b;
        path = Path.Combine(directory, "sales.json");
        try
        {
            if (File.Exists(path)) All = JsonSerializer.Deserialize<List<SaleRecord>>(File.ReadAllText(path), Json) ?? new();
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Couldn't read sales.json; it's kept as sales.json.bad and a new ledger starts");
            try { File.Copy(path, path + ".bad", true); } catch { }
            All = new();
        }
        All = All.OrderByDescending(r => r.At).ToList();
        Services.Chat.ChatMessage += OnChat;
        Services.Toasts.Toast += OnToast;
    }

    public static void Dispose()
    {
        Services.Chat.ChatMessage -= OnChat;
        Services.Toasts.Toast -= OnToast;
        SaveNow();
    }

    private static bool dirty;
    private static DateTime dirtySince;

    private static void Changed()
    {
        Version++;
        if (!dirty) dirtySince = DateTime.Now;
        dirty = true;
    }

    /// <summary>About once a second: writes the ledger a few seconds after the last change.</summary>
    public static void Tick()
    {
        if (dirty && (DateTime.Now - dirtySince).TotalSeconds >= 3) SaveNow();
    }

    private static void SaveNow()
    {
        if (!dirty || path.Length == 0) return;
        dirty = false;
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(All, Json));
            File.Move(tmp, path, true);
        }
        catch (Exception ex) { Services.Log.Error(ex, "Couldn't save sales.json"); }
    }

    private static string CharacterName()
    {
        try { return Services.ObjectTable.LocalPlayer?.Name.TextValue ?? ""; }
        catch { return ""; }
    }

    private static string RetainerCharacter(string retainer)
    {
        if (cfg == null) return CharacterName();
        var rid = cfg.RetainerNames.FirstOrDefault(kv => kv.Value == retainer).Key;
        return rid != 0 && cfg.RetainerOwners.TryGetValue(rid, out var owner) && owner.Length > 0 ? owner : CharacterName();
    }

    private static void Add(SaleRecord r)
    {
        if (r.Name.Length == 0) r.Name = ItemLookup.NameFor(r.ItemId);
        if (r.Net <= 0) r.Net = Profit.ProfitTools.AfterTax(r.UnitPrice) * Math.Max(1, r.Quantity);
        if (r.Character.Length == 0) r.Character = RetainerCharacter(r.Retainer);
        All.Insert(0, r);
        if (All.Count > 20_000) All.RemoveRange(20_000, All.Count - 20_000);
        All = All.OrderByDescending(x => x.At).ToList();
        Changed();
        Recorded?.Invoke(r);
    }

    /// <summary>Raised after a sale is added (Autopilot can top a listing back up).</summary>
    public static event Action<SaleRecord>? Recorded;

    // ------------------------------------------------------------------ you said

    public static void SetDismissed(SaleRecord r, bool dismissed)
    {
        r.Dismissed = dismissed;
        if (!dismissed) r.Confirmed = true;
        Changed();
    }

    // ------------------------------------------------------------------ sale notices

    // The same sale shows up twice live (chat line and the banner across the screen): record it once.
    private static (uint ItemId, DateTime At)? lastLive;

    private static void OnToast(ref Dalamud.Game.Text.SeStringHandling.SeString message, ref Dalamud.Game.Gui.Toast.ToastOptions options, ref bool isHandled)
    {
        try
        {
            if (cfg == null) return;
            var text = message.TextValue;
            if (text.IndexOf("sold", StringComparison.OrdinalIgnoreCase) < 0) return;
            var item = message.Payloads.OfType<ItemPayload>().FirstOrDefault();
            uint itemId = item?.ItemId ?? 0;
            bool hq = item?.IsHQ ?? false;
            if (itemId == 0)
            {
                var hit = cfg.Listings.Values.SelectMany(l => l)
                    .Where(l => l.ItemId != 0 && l.Name.Length > 2 && text.Contains(ItemLookup.Clean(l.Name), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(l => l.Name.Length).FirstOrDefault();
                if (hit == null) return;
                itemId = hit.ItemId;
                hq = hit.IsHq;
            }
            RecordLive(itemId, hq, text, "banner");
        }
        catch (Exception ex) { Services.Log.Warning($"Couldn't read the sale banner: {ex.Message}"); }
    }

    private static void OnChat(IHandleableChatMessage m)
    {
        try
        {
            if (m.LogKind != XivChatType.RetainerSale) return;
            var text = m.Message.TextValue;
            var item = m.Message.Payloads.OfType<ItemPayload>().FirstOrDefault();
            if (item == null || item.ItemId == 0) { Services.Log.Information($"Retainer sale message without an item: {text}"); return; }
            RecordLive(item.ItemId, item.IsHQ, text, "chat");
        }
        catch (Exception ex) { Services.Log.Warning($"Couldn't read the retainer sale message: {ex.Message}"); }
    }

    private static void RecordLive(uint itemId, bool hq, string text, string how)
    {
        if (lastLive is { } l && l.ItemId == itemId && (DateTime.Now - l.At).TotalSeconds < 15) return;
        lastLive = (itemId, DateTime.Now);
        Services.Log.Information($"Retainer sale ({how}): {text}");

        var (retainer, listing) = FindListing(itemId, hq);
        int qty = listing?.Quantity ?? 1;
        int unit = listing?.Price ?? 0;
        if (unit == 0 && LargestNumber(text) is long total && total > 0) unit = (int)Math.Max(1, total / Math.Max(1, qty));
        if (retainer != null) board?.DropSold(cfg!, retainer, itemId, hq);
        if (unit == 0) { Services.Log.Information($"Retainer sale with no price to record: {text}"); return; }
        Add(new SaleRecord
        {
            At = DateTime.Now, ItemId = itemId, Hq = hq, Name = listing?.Name ?? "", Quantity = Math.Max(1, qty), UnitPrice = unit,
            Retainer = retainer ?? "", Source = SaleSource.Notice, ListedSince = listing?.FirstSeen,
        });
    }

    /// <summary>Which of your retainers had it up, and at what: the newest look wins.</summary>
    private static (string? Retainer, SavedListing? Listing) FindListing(uint itemId, bool hq)
    {
        if (cfg == null) return (null, null);
        string? retainer = null;
        SavedListing? best = null;
        DateTime bestAt = DateTime.MinValue;
        foreach (var (rid, list) in cfg.Listings)
            foreach (var l in list.Where(x => x.ItemId == itemId && x.IsHq == hq))
            {
                var at = l.LastChecked ?? DateTime.MinValue;
                if (best != null && at <= bestAt) continue;
                best = l; bestAt = at;
                retainer = cfg.RetainerNames.TryGetValue(rid, out var n) ? n : null;
            }

        if (store != null && store.Markets.TryGetValue(Configuration.Key(itemId, hq), out var m) && m.Captured > bestAt)
        {
            var mine = m.Offers.Where(o => o.IsMine && o.IsHq == hq && o.Price > 0).ToList();
            var pick = mine.OrderBy(o => best == null ? 0 : Math.Abs(o.Price - best.Price)).FirstOrDefault();
            if (pick != null)
            {
                var name = pick.RetainerName.Length > 0 ? pick.RetainerName
                         : cfg.RetainerNames.TryGetValue(pick.RetainerId, out var n2) ? n2 : retainer;
                return (name, new SavedListing { Name = best?.Name ?? "", ItemId = itemId, IsHq = hq,
                                                 Quantity = Math.Max(1, pick.Quantity), Price = pick.Price, FirstSeen = best?.FirstSeen });
            }
        }
        return (retainer, best);
    }

    private static long? LargestNumber(string text)
    {
        long? best = null;
        foreach (Match mt in Regex.Matches(text, @"\d[\d,\.]*"))
            if (long.TryParse(mt.Value.Replace(",", "").Replace(".", ""), out var n) && (best == null || n > best)) best = n;
        return best;
    }

    // ------------------------------------------------------------------ Universalis' recent sales

    private static readonly HashSet<string> seenHistory = new();

    /// <summary>
    /// The game doesn't always announce a sale (none come through during duties). Universalis' recent sales on your
    /// world show it anyway: a sale at exactly your listing's price and quantity, after that listing was last seen up,
    /// with your listing no longer among Universalis' listings, is your sale. Returns how many it recorded.
    /// </summary>
    public static int SalesFromHistory(Dictionary<uint, (List<SeenOffer> Offers, List<HistorySale> Sales)> results)
    {
        if (cfg == null) return 0;
        int recorded = 0;
        var rows = cfg.Listings.SelectMany(kv => kv.Value.Select(l => (Rid: kv.Key, L: l))).ToList();
        foreach (var (rid, l) in rows)
        {
            if (l.ItemId == 0 || l.Price <= 0 || !results.TryGetValue(l.ItemId, out var r)) continue;
            var since = l.LastChecked ?? DateTime.Now.AddDays(-3);
            var sale = r.Sales.Where(s => s.Hq == l.IsHq && s.Price == l.Price && s.Quantity == l.Quantity && s.At > since)
                              .OrderBy(s => s.At)
                              .FirstOrDefault(s => !seenHistory.Contains(HistKey(l, s)));
            if (sale == null) continue;
            int saved = rows.Count(x => x.L.ItemId == l.ItemId && x.L.IsHq == l.IsHq && x.L.Price == l.Price && x.L.Quantity == l.Quantity);
            int up = r.Offers.Count(o => o.IsMine && o.IsHq == l.IsHq && o.Price == l.Price && o.Quantity == l.Quantity);
            if (up >= saved) continue;

            seenHistory.Add(HistKey(l, sale));
            var retainer = cfg.RetainerNames.TryGetValue(rid, out var n) ? n : "";
            Services.Log.Information($"Retainer sale (Universalis): {l.Name} on {retainer}, {sale.Quantity} × {l.Price:N0} at {sale.At:g}");
            lastLive = (l.ItemId, DateTime.Now);
            if (retainer.Length > 0) board?.DropSold(cfg, retainer, l.ItemId, l.IsHq);
            if (Merge(l.ItemId, l.IsHq, Math.Max(1, l.Quantity), retainer, sale.At, null)) continue;
            Add(new SaleRecord
            {
                At = sale.At, ItemId = l.ItemId, Hq = l.IsHq, Name = l.Name, Quantity = Math.Max(1, l.Quantity), UnitPrice = l.Price,
                Retainer = retainer, Source = SaleSource.Universalis, ListedSince = l.FirstSeen,
            });
            recorded++;
        }
        return recorded;
    }

    private static string HistKey(SavedListing l, HistorySale s) => $"{l.ItemId}:{l.IsHq}:{s.Price}:{s.At.Ticks}";

    /// <summary>
    /// A sale already in the ledger from another source (same item, quality, stack and retainer, close in time):
    /// the better source takes it over instead of a second record. True if it found one.
    /// </summary>
    private static bool Merge(uint itemId, bool hq, int qty, string retainer, DateTime at, SaleHistoryRow? history)
    {
        var match = All.FirstOrDefault(x => x.ItemId == itemId && x.Hq == hq && x.Quantity == qty &&
                                            (x.Retainer.Length == 0 || retainer.Length == 0 || x.Retainer == retainer) &&
                                            (history == null || x.Source != SaleSource.History) &&
                                            (Math.Abs((x.At - at).TotalMinutes) <= 20 ||
                                             (x.Source == SaleSource.Gone && at <= x.At && at >= (x.ListedSince ?? x.At.AddDays(-30)))));
        if (match == null) return false;
        if (history != null)
        {
            match.Source = SaleSource.History;
            match.At = history.At;
            match.Net = history.Total;
            match.UnitPrice = ListingPrice(history.Total, history.Quantity);
            match.Uncertain = false;
        }
        if (match.Retainer.Length == 0) match.Retainer = retainer;
        Changed();
        return true;
    }

    // ------------------------------------------------------------------ a retainer's Sale History

    /// <summary>
    /// A retainer's Sale History, read on a run. Rows already in the ledger are skipped; rows matching a sale recorded
    /// another way upgrade that record. The window shows what the retainer got after the market fee.
    /// Returns how many new sales it recorded.
    /// </summary>
    public static int RecordHistory(string retainer, IReadOnlyList<SaleHistoryRow> rows)
    {
        int added = 0;
        var cutoff = DateTime.Now.AddDays(-30);
        foreach (var r in rows.Where(r => r.At >= cutoff && r.Total > 0 && r.ItemId != 0))
        {
            bool known = All.Any(x => x.Source == SaleSource.History && x.Retainer == retainer && x.ItemId == r.ItemId && x.Hq == r.Hq &&
                                      x.Quantity == r.Quantity && Math.Abs((x.At - r.At).TotalMinutes) < 1.5);
            if (known) continue;
            if (Merge(r.ItemId, r.Hq, r.Quantity, retainer, r.At, r)) continue;
            Add(new SaleRecord
            {
                At = r.At, ItemId = r.ItemId, Hq = r.Hq, Name = r.Name, Quantity = Math.Max(1, r.Quantity),
                UnitPrice = ListingPrice(r.Total, r.Quantity), Net = r.Total, Retainer = retainer, Source = SaleSource.History,
            });
            added++;
        }
        return added;
    }

    /// <summary>
    /// The listing price per unit that paid this much after the market's fee (proceeds = gross − ⌊gross × 5%⌋).
    /// Tries 5%, then 3% and none, preferring a gross that splits evenly over the stack.
    /// </summary>
    public static int ListingPrice(int received, int qty)
    {
        qty = Math.Max(1, qty);
        foreach (var pct in new[] { 5, 3, 0 })
        {
            long guess = (long)Math.Round(received / (1 - pct / 100.0));
            for (long g = guess - 3; g <= guess + 3; g++)
                if (g > 0 && g - g * pct / 100 == received && g % qty == 0) return (int)(g / qty);
        }
        return (int)Math.Round(received / 0.95 / qty);
    }

    // ------------------------------------------------------------------ gone between visits

    /// <summary>A run found these listings gone from a retainer (sold, or taken down by hand).</summary>
    public static void RecordGone(string retainer, IEnumerable<ListingRow> rows)
    {
        var live = GameUi.RetainerMarketItems()?.Select(i => (i.ItemId, i.Hq)).ToHashSet();
        foreach (var r in rows)
        {
            if (r.ItemId == 0 || r.ShownPrice <= 0) continue;
            if (live != null && live.Contains((r.ItemId, r.IsHq))) continue;
            // A run took it down itself (returned, or made room): not a sale.
            if (TakenDownByRun.Remove((retainer, r.ItemId, r.IsHq))) continue;
            int qty = Math.Max(1, r.Quantity);
            var seen = r.LastChecked ?? DateTime.Now.AddDays(-1);
            if (Merge(r.ItemId, r.IsHq, qty, retainer, seen.AddMinutes(1), null)) continue;
            bool pulled = InBagsOrRetainer(r.ItemId, r.IsHq);
            Add(new SaleRecord
            {
                At = DateTime.Now, ItemId = r.ItemId, Hq = r.IsHq, Name = r.Name, Quantity = qty, UnitPrice = r.ShownPrice,
                Retainer = retainer, Source = SaleSource.Gone, Uncertain = pulled, ListedSince = r.FirstSeen ?? r.LastChecked,
            });
        }
    }

    /// <summary>Listings a run took down on purpose (retainer, item, hq), so they aren't counted as sold.</summary>
    public static readonly HashSet<(string Retainer, uint ItemId, bool Hq)> TakenDownByRun = new();

    private static unsafe bool InBagsOrRetainer(uint itemId, bool hq)
    {
        if (GameUi.FindInBags(itemId, hq) != null) return true;
        var inv = InventoryManager.Instance();
        if (inv == null) return false;
        foreach (var t in new[] { InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
                                  InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7 })
        {
            var c = inv->GetInventoryContainer(t);
            if (c == null) continue;
            for (int i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s != null && s->ItemId == itemId && s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == hq) return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ sums for the Sales page

    public static IEnumerable<SaleRecord> Counted => All.Where(r => r.Counts);

    public static (long Net, int Units, int Listings) Since(DateTime from)
    {
        long net = 0; int units = 0, listings = 0;
        foreach (var r in Counted.Where(r => r.At >= from)) { net += r.Net; units += r.Quantity; listings++; }
        return (net, units, listings);
    }

    /// <summary>Net gil per day for the last <paramref name="days"/> days, oldest first.</summary>
    public static long[] PerDay(int days)
    {
        var a = new long[days];
        var today = DateTime.Today;
        foreach (var r in Counted)
        {
            int i = days - 1 - (int)(today - r.At.Date).TotalDays;
            if (i >= 0 && i < days) a[i] += r.Net;
        }
        return a;
    }

    /// <summary>
    /// Writes every sale to a CSV in the plugin folder, without character or retainer names. Returns the file's path.
    /// </summary>
    public static string ExportCsv(string directory)
    {
        var sb = new StringBuilder("date,item_id,item,hq,quantity,unit_price,after_fees,source,status\n");
        foreach (var r in All.OrderBy(r => r.At))
        {
            var status = r.Dismissed ? "dismissed" : r.Uncertain && !r.Confirmed ? "uncertain" : "counted";
            sb.Append($"{r.At:yyyy-MM-dd HH:mm},{r.ItemId},\"{r.Name.Replace("\"", "\"\"")}\",{(r.Hq ? 1 : 0)},{r.Quantity},{r.UnitPrice},{r.Net},{r.Source},{status}\n");
        }
        var file = Path.Combine(directory, $"sales-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
        return file;
    }
}
