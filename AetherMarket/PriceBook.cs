using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>What Universalis says an item goes for on your home world.</summary>
/// <param name="LastSold">The newest sale Universalis knows of, either quality.</param>
/// <param name="Seen">When somebody last sent Universalis this item's market: what it says about sales is only good up to then.</param>
public sealed record Worth(int? LowestNq, int? LowestHq, int? AverageNq, int? AverageHq, double SalesPerDay, DateTime At,
                           DateTime? LastSold = null, DateTime? Seen = null)
{
    /// <summary>The best guess at what one sells for: recent average sale, else the lowest listing.</summary>
    public int? For(bool hq) => hq ? AverageHq ?? LowestHq ?? AverageNq ?? LowestNq : AverageNq ?? LowestNq;
    public int? Lowest(bool hq) => hq ? LowestHq ?? LowestNq : LowestNq;
}

/// <summary>
/// Worth estimates from Universalis for the Sell page and the sell rules (category minimums, vendor junk). Asked in
/// batches, kept for 30 minutes. Never used to set a listing's price: runs read the market board itself for that.
/// </summary>
public static class PriceBook
{
    private static readonly ConcurrentDictionary<uint, Worth> known = new();
    private static readonly ConcurrentDictionary<uint, byte> wanted = new();
    private static Task? asking;
    private static string world = "";
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);

    public static Worth? Get(uint itemId)
    {
        if (known.TryGetValue(itemId, out var w) && DateTime.Now - w.At < KeepFor) return w;
        wanted.TryAdd(itemId, 0);
        return w;                                                            // a stale one is better than none meanwhile
    }

    /// <summary>Asks for several at once (the Sell page asks for everything it shows).</summary>
    public static void Want(IEnumerable<uint> ids)
    {
        foreach (var id in ids)
            if (!known.TryGetValue(id, out var w) || DateTime.Now - w.At >= KeepFor) wanted.TryAdd(id, 0);
    }

    public static bool Busy => asking is { IsCompleted: false };

    /// <summary>Framework thread, once a second: sends what's been asked for.</summary>
    public static void Tick()
    {
        if (Busy || wanted.IsEmpty || !Services.ClientState.IsLoggedIn) return;
        world = Errands.WorldName(true);
        if (world.Length == 0) return;
        var ids = wanted.Keys.Take(100).ToArray();
        foreach (var id in ids) wanted.TryRemove(id, out _);
        var w = world;
        asking = Task.Run(() => Fetch(w, ids, CancellationToken.None));
    }

    private static async Task Fetch(string world, uint[] ids, CancellationToken ct)
    {
        try
        {
            var text = await UniversalisApi.Text($"{UniversalisApi.Base}{Uri.EscapeDataString(world)}/{UniversalisApi.Ids(ids)}?listings=10&entries=20", ct);
            if (text == null) return;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("items", out var items))
                foreach (var p in items.EnumerateObject())
                {
                    if (!uint.TryParse(p.Name, out var id)) continue;
                    known[id] = Read(p.Value);
                }
            // Items Universalis doesn't know (not sold on the board) get an empty answer, so they aren't asked for again
            // every few seconds while the Sell page is open.
            foreach (var id in ids) known.TryAdd(id, new Worth(null, null, null, null, 0, DateTime.Now));
        }
        catch (Exception ex) { Services.Log.Debug($"PriceBook: {ex.Message}"); }
    }

    internal static Worth Read(JsonElement e)
    {
        DateTime? lastSold = null;
        var lnq = new List<int>(); var lhq = new List<int>();
        var snq = new List<int>(); var shq = new List<int>();
        if (e.TryGetProperty("listings", out var ls))
            foreach (var l in ls.EnumerateArray())
                (l.GetProperty("hq").GetBoolean() ? lhq : lnq).Add(l.GetProperty("pricePerUnit").GetInt32());
        if (e.TryGetProperty("recentHistory", out var hs))
            foreach (var h in hs.EnumerateArray())
            {
                (h.GetProperty("hq").GetBoolean() ? shq : snq).Add(h.GetProperty("pricePerUnit").GetInt32());
                if (!h.TryGetProperty("timestamp", out var ts) || !ts.TryGetInt64(out var sec)) continue;
                var sold = DateTimeOffset.FromUnixTimeSeconds(sec).LocalDateTime;
                if (lastSold == null || sold > lastSold) lastSold = sold;
            }
        DateTime? seen = e.TryGetProperty("lastUploadTime", out var lu) && lu.TryGetInt64(out var ms) && ms > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : null;
        double velocity = e.TryGetProperty("regularSaleVelocity", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        return new Worth(lnq.Count > 0 ? lnq.Min() : null, lhq.Count > 0 ? lhq.Min() : null,
                         Pricing.Median(snq), Pricing.Median(shq), velocity, DateTime.Now, lastSold, seen);
    }
}
