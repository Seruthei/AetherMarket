using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>
/// Every few minutes, asks Universalis (universalis.app) for the current listings of the items
/// you have on the market, so undercuts show up without a run or a market board visit.
///
/// What's sent: your home world's name and the item IDs you sell. Nothing else. Your own
/// listings are recognised by retainer ID when Universalis gives one, otherwise by retainer name.
/// Newer data from runs or your own market board views is never overwritten by older Universalis data.
/// </summary>
public sealed class UniversalisWatcher : IDisposable
{
    private const int BatchSize = 100;
    private const int ListingsPerItem = 50;
    private const int HistoryPerItem = 10;

    private readonly Configuration cfg;
    private readonly Store store;
    private readonly Undercuts undercuts;
    private readonly CancellationTokenSource cts = new();
    private DateTime next = DateTime.Now.AddSeconds(20); // let the game settle after login / reload
    private bool busy;
    /// <summary>Your retainer IDs, captured on the framework thread before each check.</summary>
    private static HashSet<ulong> MyIds = new();

    public DateTime? LastCheck { get; private set; }
    public string LastResult { get; private set; } = "Not checked yet";
    public bool Busy => busy;

    public UniversalisWatcher(Configuration cfg, Store store, Undercuts undercuts)
    {
        this.cfg = cfg;
        this.store = store;
        this.undercuts = undercuts;
    }

    public void Dispose() => cts.Cancel();

    /// <summary>Check as soon as possible (Settings → "Check now").</summary>
    public void CheckNow() => next = DateTime.MinValue;

    /// <summary>Call from the framework thread about once a second.</summary>
    public void Tick(bool runActive)
    {
        if (!cfg.UseUniversalis || busy || runActive || DateTime.Now < next) return;
        if (!Services.ClientState.IsLoggedIn) return;

        var world = HomeWorld();
        if (string.IsNullOrEmpty(world)) return;

        // Items you have listed, and your retainers' names (to spot your own listings).
        var listings = cfg.Listings.SelectMany(kv => kv.Value.Select(l => (Ret: kv.Key, L: l)))
                                   .Where(x => x.L.ItemId != 0).ToList();
        next = DateTime.Now.AddMinutes(Math.Max(2, cfg.UniversalisMinutes));
        if (listings.Count == 0) { LastResult = "Nothing listed to check"; return; }

        var ids = listings.Select(x => x.L.ItemId).Distinct().ToList();
        var myNames = cfg.RetainerNames.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        MyIds = cfg.Listings.Keys.Concat(cfg.RetainerNames.Keys).ToHashSet();
        busy = true;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var results = new Dictionary<uint, (DateTime Updated, List<SeenOffer> Offers, List<HistorySale> Sales)>();
                int missed = 0;
                Exception? last = null;
                foreach (var batch in ids.Chunk(BatchSize))
                {
                    token.ThrowIfCancellationRequested();
                    // One group that keeps failing doesn't cost the others.
                    try { await Fetch(world, batch, myNames, results, token); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        missed += batch.Length;
                        last = ex;
                    }
                }
                if (results.Count == 0 && last != null) throw last;
                await Services.Framework.RunOnFrameworkThread(() => Apply(listings, results, missed));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Services.Log.Warning(ex, "Universalis check failed");
                await Services.Framework.RunOnFrameworkThread(() =>
                {
                    LastCheck = DateTime.Now;
                    LastResult = $"Failed: {ex.Message}";
                    // Not the whole wait again: Universalis is usually back within a minute or two.
                    var soon = DateTime.Now.AddMinutes(1);
                    if (next > soon) next = soon;
                });
            }
            finally
            {
                busy = false;
            }
        }, token);
    }

    private static string? HomeWorld()
    {
        try
        {
            var hw = Services.PlayerState.HomeWorld;
            return hw.IsValid ? hw.Value.Name.ExtractText() : null;
        }
        catch
        {
            return null;
        }
    }

    // Only what Parse reads: the full reply is several times the size.
    private const string Fields = "&fields=" +
        "items.lastUploadTime,items.listings.retainerName,items.listings.retainerID,items.listings.pricePerUnit,items.listings.quantity,items.listings.hq," +
        "items.recentHistory.timestamp,items.recentHistory.pricePerUnit,items.recentHistory.quantity,items.recentHistory.hq";

    /// <summary>One group of items. Throws when Universalis kept failing (the shared client has already tried three times).</summary>
    private static async Task Fetch(string world, uint[] ids, HashSet<string> myNames,
                                    Dictionary<uint, (DateTime, List<SeenOffer>, List<HistorySale>)> results, CancellationToken ct)
    {
        // A few recent sales too: your listing turning up there means it sold (the game doesn't always say so).
        var url = $"{UniversalisApi.Base}{Uri.EscapeDataString(world)}/{UniversalisApi.Ids(ids)}" +
                  $"?listings={ListingsPerItem}&entries={HistoryPerItem}{Fields}";
        var text = await UniversalisApi.Text(url, ct) ?? throw new HttpRequestException("Universalis didn't answer");
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object) return;
        foreach (var p in items.EnumerateObject())
            if (uint.TryParse(p.Name, out var id) && Array.IndexOf(ids, id) >= 0) results[id] = Parse(p.Value, myNames);
    }

    private static (DateTime, List<SeenOffer>, List<HistorySale>) Parse(JsonElement item, HashSet<string> myNames)
    {
        var sales = new List<HistorySale>();
        if (item.TryGetProperty("recentHistory", out var hs) && hs.ValueKind == JsonValueKind.Array)
            foreach (var h in hs.EnumerateArray())
            {
                if (!h.TryGetProperty("timestamp", out var ts) || !ts.TryGetInt64(out var sec)) continue;
                sales.Add(new HistorySale(
                    h.TryGetProperty("pricePerUnit", out var hp) && hp.TryGetInt32(out var hpv) ? hpv : 0,
                    h.TryGetProperty("quantity", out var hq0) && hq0.TryGetInt32(out var hqv) ? hqv : 0,
                    h.TryGetProperty("hq", out var hh) && hh.ValueKind == JsonValueKind.True,
                    DateTimeOffset.FromUnixTimeSeconds(sec).LocalDateTime));
            }

        var updated = DateTime.MinValue;
        if (item.TryGetProperty("lastUploadTime", out var lu) && lu.TryGetInt64(out var ms) && ms > 0)
            updated = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;

        var offers = new List<SeenOffer>();
        if (item.TryGetProperty("listings", out var ls) && ls.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in ls.EnumerateArray())
            {
                var name = l.TryGetProperty("retainerName", out var rn) ? rn.GetString() ?? "" : "";
                // Use the retainer ID when Universalis gives a plain number; otherwise names identify sellers.
                ulong rid = 0;
                if (l.TryGetProperty("retainerID", out var ri))
                {
                    if (ri.ValueKind == JsonValueKind.String) ulong.TryParse(ri.GetString(), out rid);
                    else if (ri.ValueKind == JsonValueKind.Number) ri.TryGetUInt64(out rid);
                }
                offers.Add(new SeenOffer
                {
                    RetainerId = rid,
                    RetainerName = name,
                    Price = l.TryGetProperty("pricePerUnit", out var pp) && pp.TryGetInt32(out var p) ? p : 0,
                    Quantity = l.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var qq) ? qq : 0,
                    IsHq = l.TryGetProperty("hq", out var hq) && hq.ValueKind == JsonValueKind.True,
                    IsMine = (name.Length > 0 && myNames.Contains(name)) || (rid != 0 && MyIds.Contains(rid)),
                });
            }
        }
        return (updated, offers, sales);
    }

    /// <summary>
    /// The sales the floor guard goes by. What the game itself showed wins; but when that's too few for a floor
    /// (an item never opened on a run, say) and Universalis knows of more, its recent sales are used instead.
    /// </summary>
    internal static List<SeenSale> SalesForFloor(List<SeenSale>? seen, List<HistorySale> history, int needed)
    {
        seen ??= new();
        if (seen.Count >= needed) return seen;
        var theirs = history.Where(h => h.Price > 0).Select(h => new SeenSale { Price = h.Price, IsHq = h.Hq, At = h.At }).ToList();
        return theirs.Count > seen.Count ? theirs : seen;
    }

    private void Apply(List<(ulong Ret, SavedListing L)> listings,
                       Dictionary<uint, (DateTime Updated, List<SeenOffer> Offers, List<HistorySale> Sales)> results, int missed = 0)
    {
        int sold = 0;
        try { sold = Sales.SalesFromHistory(results.ToDictionary(kv => kv.Key, kv => (kv.Value.Offers, kv.Value.Sales))); }
        catch (Exception ex) { Services.Log.Warning($"Couldn't compare Universalis' sale history: {ex.Message}"); }

        int updated = 0;
        foreach (var (itemId, (when, offers, history)) in results)
        {
            if (when == DateTime.MinValue) continue;
            foreach (var hq in new[] { false, true })
            {
                var mine = listings.FirstOrDefault(x => x.L.ItemId == itemId && x.L.IsHq == hq);
                if (mine.L == null) continue;
                var key = Configuration.Key(itemId, hq);
                store.Markets.TryGetValue(key, out var old);
                if (old != null && old.Captured >= when) continue; // what we have is newer

                store.RecordMarket(key, new ItemMarket
                {
                    ItemId = itemId, IsHq = hq, Name = mine.L.Name,
                    Retainer = cfg.RetainerNames.TryGetValue(mine.Ret, out var rn) ? rn : old?.Retainer ?? "",
                    MyPrice = mine.L.Price, MyQuantity = mine.L.Quantity, Captured = when,
                    Offers = offers.Select(o => new SeenOffer
                    {
                        RetainerId = o.RetainerId, RetainerName = o.RetainerName, Price = o.Price,
                        Quantity = o.Quantity, IsHq = o.IsHq, IsMine = o.IsMine,
                    }).ToList(),
                    Sales = SalesForFloor(old?.Sales, history, cfg.MinHistoryForFloor),
                    FromUniversalis = true,
                });
                updated++;
            }
        }
        if (updated > 0)
        {
            store.SaveMarketsSoon();
            undercuts.Invalidate();
        }
        LastCheck = DateTime.Now;
        LastResult = $"{results.Count} items checked, {updated} had newer data" + (sold > 0 ? $", {sold} sold" : "") +
                     (missed > 0 ? $", {missed} couldn't be checked (Universalis didn't answer)" : "");
    }
}

/// <summary>One sale from Universalis' recent history of an item on your world.</summary>
public sealed record HistorySale(int Price, int Quantity, bool Hq, DateTime At);
