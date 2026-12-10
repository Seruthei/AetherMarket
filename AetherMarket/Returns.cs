using System;
using System.Collections.Generic;
using System.Linq;

namespace AetherMarket;

/// <summary>Something that has been up for sale a long time.</summary>
/// <param name="Since">When it was first seen listed.</param>
public sealed record DeadRow(string Retainer, SavedListing Listing, DateTime? Since, double Days, string Advice);

/// <summary>An item that keeps getting undercut again right after it's repriced.</summary>
public sealed record WarRow(string Retainer, uint ItemId, bool Hq, string Name, int Looks, int Repriced, int FirstPrice, int LastPrice)
{
    public double DropPct => FirstPrice > 0 ? 100.0 * (FirstPrice - LastPrice) / FirstPrice : 0;
}

/// <summary>
/// The sums behind the Slow sellers page: what has sat too long, and which items are being fought over. Plain
/// functions of saved data, so they can be checked outside the game.
/// </summary>
public static class Returns
{
    /// <summary>
    /// Listings that have been up for at least <paramref name="minDays"/>, longest first. How long: when the listing was
    /// first seen, or else the unbroken stretch of runs that found it on that retainer.
    /// </summary>
    public static List<DeadRow> DeadStock(IReadOnlyDictionary<ulong, List<SavedListing>> listings, IReadOnlyDictionary<ulong, string> names,
                                          IReadOnlyList<RunRecord> runs, DateTime now, double minDays)
    {
        var rows = new List<DeadRow>();
        foreach (var (rid, list) in listings)
        {
            var retainer = names.TryGetValue(rid, out var n) ? n : "Retainer";
            foreach (var l in list.Where(l => l.ItemId != 0 && l.Price > 0))
            {
                var since = l.FirstSeen;
                var (fromRuns, _) = ListedSince(runs, retainer, l.ItemId, l.IsHq);
                if (since == null || (fromRuns != null && fromRuns < since)) since = fromRuns;
                double days = since is { } s ? (now - s).TotalDays : 0;
                if (since == null || days < minDays) continue;

                string advice = l.Lowest is int low && low > 0 && low < l.Price
                    ? $"Undercut at {low:N0}. The next run reprices it."
                    : "Cheapest on the board and still not selling: demand is slow. Lower the price, or take it down and use the slot for something faster.";
                rows.Add(new DeadRow(retainer, l, since, days, advice));
            }
        }
        return rows.OrderByDescending(r => r.Days).ToList();
    }

    /// <summary>
    /// When this retainer's listing was first seen in the unbroken stretch of runs leading up to now. WholeHistory:
    /// it was there in the oldest run kept too, so it may have been up longer than that.
    /// </summary>
    internal static (DateTime? Since, bool WholeHistory) ListedSince(IReadOnlyList<RunRecord> runs, string retainer, uint itemId, bool hq)
    {
        DateTime? since = null;
        bool whole = false;
        foreach (var run in runs)                                             // newest first
        {
            var mine = run.Entries.Where(e => e.Retainer == retainer).ToList();
            if (mine.Count == 0) continue;                                    // that run didn't visit this retainer
            var hit = mine.FirstOrDefault(e => e.ItemId == itemId && e.IsHq == hq && e.State != RowState.Gone);
            if (hit != null) { since = hit.Time; whole = true; continue; }
            if (mine.Count < 3) continue;                                     // a re-check of a few items: proves nothing
            whole = false;                                                    // a full pass without it: the stretch ends here
            break;
        }
        return (since, whole && since != null);
    }

    /// <summary>
    /// Items still listed that were repriced on most of the recent runs that looked at them: someone (often a bot)
    /// undercuts again each time. At least <paramref name="minLooks"/> looks, and repriced on 60% of them or more.
    /// </summary>
    public static List<WarRow> PriceWars(IReadOnlyList<RunRecord> runs, IReadOnlyDictionary<ulong, List<SavedListing>> listings,
                                         IReadOnlyDictionary<ulong, string> names, int lastLooks = 8, int minLooks = 4)
    {
        var listed = new HashSet<(string, uint, bool)>();
        foreach (var (rid, list) in listings)
            foreach (var l in list) listed.Add((names.TryGetValue(rid, out var n) ? n : "Retainer", l.ItemId, l.IsHq));

        var rows = new List<WarRow>();
        var looks = runs.SelectMany(r => r.Entries)
                        .Where(e => e.ItemId != 0 && e.State is RowState.Repriced or RowState.Cheapest or RowState.NoCompetition or RowState.Flagged)
                        .GroupBy(e => (e.Retainer, e.ItemId, e.IsHq));
        foreach (var g in looks)
        {
            if (!listed.Contains(g.Key)) continue;
            var recent = g.OrderByDescending(e => e.Time).Take(lastLooks).ToList();   // newest first
            int repriced = recent.Count(e => e.Changed);
            if (recent.Count < minLooks || repriced < Math.Ceiling(recent.Count * 0.6)) continue;
            var newest = recent[0];
            rows.Add(new WarRow(g.Key.Retainer, g.Key.ItemId, g.Key.IsHq, newest.Name, recent.Count, repriced,
                                recent[^1].OldPrice, newest.NewPrice ?? newest.OldPrice));
        }
        return rows.OrderByDescending(r => (double)r.Repriced / r.Looks).ThenByDescending(r => r.DropPct).ToList();
    }
}
