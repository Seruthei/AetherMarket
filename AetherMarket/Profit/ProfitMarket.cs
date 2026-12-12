using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket.Profit;

/// <summary>What an item goes for in one place (a world or data center). 0 = nothing listed / nothing sold in 4 days.</summary>
public sealed record Quote(int MinNq, int MinHq, double AvgNq, double AvgHq, double DayNq, double DayHq, DateTime Fetched)
{
    public static readonly Quote None = new(0, 0, 0, 0, 0, 0, DateTime.MinValue);

    /// <summary>
    /// What one would really sell for: the cheaper of undercutting the lowest listing and the recent average sale
    /// (so neither a silly listing nor an old price spike counts). 0 if there's nothing to go on.
    /// </summary>
    public static int Expected(int min, double avg)
    {
        int average = (int)avg;
        if (min > 0 && average > 0) return Math.Max(0, Math.Min(min - 1, average));
        return min > 0 ? min - 1 : Math.Max(0, average);
    }

    public int SaleNq => Expected(MinNq, AvgNq);
    public int SaleHq => Expected(MinHq, AvgHq);
    /// <summary>SaleNq, but only for something that has sold lately (a lone listing proves nothing).</summary>
    public int ProvenNq => DayNq > 0 ? SaleNq : 0;
    public int CheapestAny => MinNq > 0 && MinHq > 0 ? Math.Min(MinNq, MinHq) : Math.Max(MinNq, MinHq);
}

/// <summary>One past sale. The buyer is only used to count how many different people are buying.</summary>
public readonly record struct Sale(int Price, bool Hq, DateTime At, int Quantity = 1, string Buyer = "");

/// <summary>How one quality of an item sold on a world over the last 30 days. The quote only looks at the last 4.</summary>
/// <param name="Sales">How many sales (not units).</param>
/// <param name="GapDays">The longest stretch without one, up to now. 0 when nothing sold at all.</param>
/// <param name="Usual">The middle price.</param>
/// <param name="Recent">How many (units) sold in the last 4 days, the stretch sold/day looks at.</param>
/// <param name="Buyers">How many different people bought those.</param>
/// <param name="Most">The most any one of them bought.</param>
public sealed record SaleMonth(int Sales, double GapDays, int Usual, int Recent = 0, int Buyers = 0, int Most = 0)
{
    public const int Days = 30, RecentDays = 4;
    public static readonly SaleMonth None = new(0, 0, 0);

    /// <param name="complete">The sales go back the whole month, so the time before the first one counts too.</param>
    public static SaleMonth Of(IEnumerable<Sale> all, bool hq, bool complete, DateTime now)
    {
        var start = now.AddDays(-Days);
        var sales = all.Where(s => s.Hq == hq && s.At >= start).OrderBy(s => s.At).ToList();
        if (sales.Count == 0) return None;
        var last = complete ? start : sales[0].At;
        double gap = 0;
        foreach (var at in sales.Select(s => s.At).Append(now))
        {
            gap = Math.Max(gap, (at - last).TotalDays);
            last = at;
        }
        // A sale without a name counts as its own buyer, so a missing name never causes a warning.
        var buyers = sales.Where(s => s.At >= now.AddDays(-RecentDays)).Select((s, i) => (Who: s.Buyer.Length > 0 ? s.Buyer : $"#{i}", s.Quantity))
                          .GroupBy(s => s.Who).Select(g => g.Sum(s => s.Quantity)).ToList();
        return new SaleMonth(sales.Count, gap, sales.Select(s => s.Price).OrderBy(p => p).ElementAt(sales.Count / 2),
                             buyers.Sum(), buyers.Count, buyers.DefaultIfEmpty(0).Max());
    }
}

/// <summary>One item's normal-quality listings and recent sales on a world, each with how many were in the stack.</summary>
public sealed record StackData(List<(int Price, int Quantity)> Listings, List<(int Price, int Quantity, DateTime At)> Sales, DateTime At);

/// <param name="Place">Where it was asked for (a region, data center or world).</param>
public sealed record Offer(uint Item, string World, int Price, int Quantity, bool Hq, string Place = "")
{
    public long Total => (long)Price * Quantity;
}

/// <summary>
/// Prices from Universalis. Sends only a world, data center or region name and item IDs.
///
/// Uses the ordinary endpoint, not /aggregated: on 2026-12-07 most /aggregated replies came back "200 OK" with other
/// items' numbers mixed in. A 4-day window here gives the same averages and sale speeds as its good replies.
/// </summary>
public sealed class ProfitMarket
{
    private const string Api = UniversalisApi.Base;
    private const int Batch = 100, Parallel = 4;
    private const string QuoteQuery = "?listings=1&entries=200&statsWithin=345600000&entriesWithin=345600&fields=" +
        "items.itemID,items.minPriceNQ,items.minPriceHQ,items.averagePriceNQ,items.averagePriceHQ,items.nqSaleVelocity,items.hqSaleVelocity";

    private readonly ConcurrentDictionary<(string, uint), Quote> cache = new();

    /// <summary>For tests: a price as if Universalis had just given it.</summary>
    internal void Seed(string place, uint item, Quote q) => cache[(place, item)] = q with { Fetched = DateTime.Now };

    /// <summary>Null = not known (never asked, or Universalis kept failing).</summary>
    public Quote? Get(string place, uint item) => cache.TryGetValue((place, item), out var q) ? q : null;

    /// <summary>Fetches whatever is missing or older than maxAge. Returns how many items couldn't be priced.</summary>
    public async Task<int> Load(string place, IEnumerable<uint> items, TimeSpan maxAge, Action<int, int>? progress, CancellationToken ct)
    {
        var now = DateTime.Now;
        var want = items.Distinct().Where(i => !cache.TryGetValue((place, i), out var q) || now - q.Fetched > maxAge).ToList();
        int done = 0, failed = 0;
        await Each(want, async ids =>
        {
            using var doc = await Json($"{Api}{Uri.EscapeDataString(place)}/{Ids(ids)}{QuoteQuery}", ct);
            if (doc == null) Interlocked.Add(ref failed, ids.Length);
            else
            {
                var at = DateTime.Now;
                var got = new HashSet<uint>();
                if (doc.RootElement.TryGetProperty("items", out var all) && all.ValueKind == JsonValueKind.Object)
                    foreach (var p in all.EnumerateObject())
                    {
                        if (!uint.TryParse(p.Name, out var id)) continue;
                        var v = p.Value;
                        got.Add(id);
                        cache[(place, id)] = new Quote((int)Num(v, "minPriceNQ"), (int)Num(v, "minPriceHQ"), Num(v, "averagePriceNQ"), Num(v, "averagePriceHQ"),
                                                       Num(v, "nqSaleVelocity"), Num(v, "hqSaleVelocity"), at);
                    }
                foreach (var id in ids.Where(i => !got.Contains(i))) cache[(place, id)] = Quote.None with { Fetched = at }; // Universalis has nothing on it
            }
            progress?.Invoke(Interlocked.Add(ref done, ids.Length), want.Count);
        }, ct);
        return failed;
    }

    private readonly ConcurrentDictionary<(string, uint), (List<Offer> Offers, int PerItem, DateTime At)> stock = new();

    /// <summary>The cheapest listings seen by LoadStock for an item in these places (empty if none, or not asked).</summary>
    public IEnumerable<Offer> Stock(IEnumerable<string> places, uint item)
        => places.SelectMany(p => stock.TryGetValue((p, item), out var s) ? s.Offers : Enumerable.Empty<Offer>())
                 .Where(o => DataCenters.WorldOn(o.World));

    /// <summary>Remembers each item's cheapest listings in a place, to see where to buy it. Returns how many items failed.</summary>
    public async Task<int> LoadStock(string place, IEnumerable<uint> items, int perItem, TimeSpan maxAge, Action<int, int>? progress, CancellationToken ct)
    {
        var now = DateTime.Now;
        var want = items.Distinct().Where(i => !stock.TryGetValue((place, i), out var s) || s.PerItem < perItem || now - s.At > maxAge).ToList();
        int done = 0, failed = 0;
        foreach (var part in want.Chunk(Batch * Parallel))
        {
            // A group at a time, so one that fails doesn't cost the rest.
            if (await Offers(place, part, perItem, ct) is { } got)
            {
                var byItem = got.ToLookup(o => o.Item);
                foreach (var id in part) stock[(place, id)] = (byItem[id].ToList(), perItem, DateTime.Now);
            }
            else failed += part.Length;
            progress?.Invoke(done += part.Length, want.Count);
        }
        return failed;
    }

    /// <summary>Individual listings, cheapest first. perItem 0 = all of them. Null = some requests failed for good.</summary>
    public async Task<List<Offer>?> Offers(string place, IEnumerable<uint> items, int perItem, CancellationToken ct)
    {
        var found = new ConcurrentBag<Offer>();
        bool ok = true;
        var query = (perItem > 0 ? $"?listings={perItem}&" : "?") + "entries=0&fields=" + string.Join(",",
            "items.itemID", "items.listings.pricePerUnit", "items.listings.quantity", "items.listings.hq", "items.listings.worldName");
        await Each(items.Distinct().ToList(), async ids =>
        {
            using var doc = await Json($"{Api}{Uri.EscapeDataString(place)}/{Ids(ids)}{query}", ct);
            if (doc == null) { ok = false; return; }
            if (!doc.RootElement.TryGetProperty("items", out var all) || all.ValueKind != JsonValueKind.Object) return;
            foreach (var p in all.EnumerateObject())
            {
                if (!uint.TryParse(p.Name, out var id) || !p.Value.TryGetProperty("listings", out var ls) || ls.ValueKind != JsonValueKind.Array) continue;
                foreach (var l in ls.EnumerateArray())
                {
                    int price = (int)Num(l, "pricePerUnit");
                    if (price <= 0) continue;
                    found.Add(new Offer(id, l.TryGetProperty("worldName", out var w) ? w.GetString() ?? "" : "", price, Math.Max(1, (int)Num(l, "quantity")),
                                        l.TryGetProperty("hq", out var h) && h.ValueKind == JsonValueKind.True, place));
                }
            }
        }, ct);
        return ok ? found.OrderBy(o => o.Price).ToList() : null;
    }

    // ------------------------------------------------------------------ the last month

    private const int MonthEntries = 300;
    private static readonly string MonthQuery = $"?entriesWithin={SaleMonth.Days * 86400}&entriesToReturn={MonthEntries}&fields=items.entries.timestamp,items.entries.hq,items.entries.pricePerUnit,items.entries.quantity,items.entries.buyerName";
    private readonly ConcurrentDictionary<(string, uint), (SaleMonth Nq, SaleMonth Hq, DateTime At)> months = new();

    /// <summary>How an item sold over the last 30 days. Null = not asked.</summary>
    public SaleMonth? Month(string place, uint item, bool hq) => months.TryGetValue((place, item), out var m) ? hq ? m.Hq : m.Nq : null;

    /// <summary>For tests: as if Universalis had just given these sales.</summary>
    internal void SeedMonth(string place, uint item, List<Sale> sales, bool complete = true)
        => months[(place, item)] = (SaleMonth.Of(sales, false, complete, DateTime.UtcNow), SaleMonth.Of(sales, true, complete, DateTime.UtcNow), DateTime.Now);

    /// <summary>Fetches a month of sales for whatever is missing or older than maxAge. Returns how many items failed.</summary>
    public async Task<int> LoadMonths(string place, IEnumerable<uint> items, TimeSpan maxAge, Action<int, int>? progress, CancellationToken ct)
    {
        var start = DateTime.Now;
        var want = items.Distinct().Where(i => !months.TryGetValue((place, i), out var m) || start - m.At > maxAge).ToList();
        int done = 0, failed = 0;
        await Each(want, async ids =>
        {
            using var doc = await Json($"{Api}history/{Uri.EscapeDataString(place)}/{Ids(ids)}{MonthQuery}", ct);
            if (doc == null) Interlocked.Add(ref failed, ids.Length);
            else
            {
                var got = new HashSet<uint>();
                var now = DateTime.UtcNow;
                if (doc.RootElement.TryGetProperty("items", out var all) && all.ValueKind == JsonValueKind.Object)
                    foreach (var p in all.EnumerateObject())
                    {
                        if (!uint.TryParse(p.Name, out var id) || !p.Value.TryGetProperty("entries", out var es) || es.ValueKind != JsonValueKind.Array) continue;
                        var sales = es.EnumerateArray().Select(e => new Sale((int)Num(e, "pricePerUnit"), e.TryGetProperty("hq", out var h) && h.ValueKind == JsonValueKind.True,
                                                                             DateTimeOffset.FromUnixTimeSeconds((long)Num(e, "timestamp")).UtcDateTime, Math.Max(1, (int)Num(e, "quantity")),
                                                                             e.TryGetProperty("buyerName", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()! : "")).Where(x => x.Price > 0).ToList();
                        // A full reply may have left older sales out, so what's before the first one isn't a gap.
                        bool complete = es.GetArrayLength() < MonthEntries;
                        got.Add(id);
                        months[(place, id)] = (SaleMonth.Of(sales, false, complete, now), SaleMonth.Of(sales, true, complete, now), DateTime.Now);
                    }
                foreach (var id in ids.Where(i => !got.Contains(i))) months[(place, id)] = (SaleMonth.None, SaleMonth.None, DateTime.Now);
            }
            progress?.Invoke(Interlocked.Add(ref done, ids.Length), want.Count);
        }, ct);
        return failed;
    }

    // ------------------------------------------------------------------ stack sizes

    private const string StackQuery = "?listings=40&entries=80&entriesWithin=345600&fields=items.itemID," +
        "items.listings.pricePerUnit,items.listings.quantity,items.listings.hq," +
        "items.recentHistory.pricePerUnit,items.recentHistory.quantity,items.recentHistory.hq,items.recentHistory.timestamp";
    private readonly ConcurrentDictionary<(string, uint), StackData> stacks = new();

    /// <summary>An item's normal-quality listings and its sales of the last 4 days, each with its stack size. Null = not asked.</summary>
    public StackData? Stacks(string place, uint item) => stacks.TryGetValue((place, item), out var s) ? s : null;

    /// <summary>For tests: as if Universalis had just given it.</summary>
    internal void SeedStacks(string place, uint item, StackData d) => stacks[(place, item)] = d with { At = DateTime.Now };

    /// <summary>Fetches listings and recent sales with their quantities. Returns how many items failed.</summary>
    public async Task<int> LoadStacks(string place, IEnumerable<uint> items, TimeSpan maxAge, Action<int, int>? progress, CancellationToken ct)
    {
        var now = DateTime.Now;
        var want = items.Distinct().Where(i => !stacks.TryGetValue((place, i), out var s) || now - s.At > maxAge).ToList();
        int done = 0, failed = 0;
        await Each(want, async ids =>
        {
            using var doc = await Json($"{Api}{Uri.EscapeDataString(place)}/{Ids(ids)}{StackQuery}", ct);
            if (doc == null) Interlocked.Add(ref failed, ids.Length);
            else if (doc.RootElement.TryGetProperty("items", out var all) && all.ValueKind == JsonValueKind.Object)
                foreach (var p in all.EnumerateObject())
                {
                    if (!uint.TryParse(p.Name, out var id)) continue;
                    var listings = new List<(int Price, int Quantity)>();
                    var sales = new List<(int Price, int Quantity, DateTime At)>();
                    foreach (var l in Rows(p.Value, "listings"))
                        if ((int)Num(l, "pricePerUnit") is > 0 and var price) listings.Add((price, Math.Max(1, (int)Num(l, "quantity"))));
                    foreach (var h in Rows(p.Value, "recentHistory"))
                        if ((int)Num(h, "pricePerUnit") is > 0 and var price)
                            sales.Add((price, Math.Max(1, (int)Num(h, "quantity")), DateTimeOffset.FromUnixTimeSeconds((long)Num(h, "timestamp")).LocalDateTime));
                    stacks[(place, id)] = new StackData(listings, sales, DateTime.Now);
                }
            progress?.Invoke(Interlocked.Add(ref done, ids.Length), want.Count);
        }, ct);
        return failed;

        // Normal quality only: materials are what this is for.
        static IEnumerable<JsonElement> Rows(JsonElement item, string name)
            => item.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Where(e => !(e.TryGetProperty("hq", out var h) && h.ValueKind == JsonValueKind.True))
                : Enumerable.Empty<JsonElement>();
    }

    public Task<string?> Text(string url, CancellationToken ct) => UniversalisApi.Text(url, ct);

    private async Task<JsonDocument?> Json(string url, CancellationToken ct)
    {
        var text = await Text(url, ct);
        if (text == null) return null;
        try { return JsonDocument.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static async Task Each(List<uint> items, Func<uint[], Task> work, CancellationToken ct)
        => await System.Threading.Tasks.Parallel.ForEachAsync(items.Chunk(Batch), new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct },
                                                              async (ids, _) => await work(ids));

    private static string Ids(uint[] ids) => UniversalisApi.Ids(ids);

    private static double Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
