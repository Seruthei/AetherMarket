using System;
using System.Collections.Generic;
using System.Linq;

namespace AetherMarket;

/// <summary>One of your listings with someone cheaper than you.</summary>
public sealed record Undercut(
    ulong RetainerId,
    string Retainer,
    string Key,
    uint ItemId,
    string Name,
    bool IsHq,
    int Quantity,
    int MyPrice,
    int Lowest,
    IReadOnlyList<SeenOffer> Cheaper,
    DateTime SeenAt,
    PriceDecision? Decision = null)
{
    /// <summary>A guard would stop this one: it's on the Flags page too.</summary>
    public bool WouldFlag => Decision?.Verdict == Verdict.Flagged;
    public int Gap => MyPrice - Lowest;
    public SeenOffer By => Cheaper[0];
}

/// <summary>
/// Works out which of your listings are undercut, from your saved listings and the newest
/// market data seen for each item (from runs, or market board pages you opened yourself).
/// Listings you ignored and muted items don't count. Cached for a second, since it's drawn every frame.
/// </summary>
public sealed class Undercuts
{
    private readonly Configuration cfg;
    private readonly Store store;
    private List<Undercut> cached = new();
    private DateTime computedAt = DateTime.MinValue;

    public Undercuts(Configuration cfg, Store store)
    {
        this.cfg = cfg;
        this.store = store;
    }

    /// <summary>Force a recompute on the next read (after an ignore / mute / new data).</summary>
    public void Invalidate() => computedAt = DateTime.MinValue;

    public IReadOnlyList<Undercut> All
    {
        get
        {
            if ((DateTime.Now - computedAt).TotalSeconds >= 1) { cached = Compute(); computedAt = DateTime.Now; }
            return cached;
        }
    }

    public int CountFor(ulong retainerId) => All.Count(u => u.RetainerId == retainerId);

    /// <summary>Undercut items grouped by retainer, in the shape Runner.Start(targets:) wants.</summary>
    public Dictionary<string, HashSet<string>> Targets(ulong? retainerId = null) =>
        All.Where(u => u.Retainer.Length > 0 && (retainerId == null || u.RetainerId == retainerId))
           .GroupBy(u => u.Retainer)
           .ToDictionary(g => g.Key, g => g.Select(u => Runner.MatchKey(u.Name, u.IsHq)).ToHashSet());

    /// <summary>"Ignore this undercut": leave out every listing that's currently cheaper than yours.</summary>
    public void Ignore(Undercut u)
    {
        foreach (var o in u.Cheaper) cfg.IgnoreOffer(u.Key, o);
        Invalidate();
    }

    public void Mute(string key)
    {
        cfg.MutedUndercuts.Add(key);
        cfg.Save();
        Invalidate();
    }

    public void Unmute(string key)
    {
        cfg.MutedUndercuts.Remove(key);
        cfg.Save();
        Invalidate();
    }

    public static string Gil(long v) => v >= 10_000_000 ? $"{v / 1_000_000.0:0.#}M" : v >= 100_000 ? $"{v / 1000.0:0}k" : $"{v:N0}";

    /// <summary>Gil value of everything listed (price × quantity), from saved listings.</summary>
    public long ListedValue() =>
        cfg.Listings.Values.SelectMany(l => l).Sum(l => (long)l.Price * Math.Max(1, l.Quantity));

    public long ListedValue(ulong retainerId) =>
        cfg.Listings.TryGetValue(retainerId, out var l) ? l.Sum(x => (long)x.Price * Math.Max(1, x.Quantity)) : 0;

    private List<Undercut> Compute()
    {
        var list = new List<Undercut>();
        foreach (var (retId, listings) in cfg.Listings)
        {
            cfg.RetainerNames.TryGetValue(retId, out var retName);
            foreach (var l in listings)
            {
                if (l.ItemId == 0) continue;
                var key = Configuration.Key(l.ItemId, l.IsHq);
                if (cfg.MutedUndercuts.Contains(key)) continue;
                if (cfg.Rules.TryGetValue(key, out var rule) && rule.Holds(DateTime.Now)) continue;
                if (!store.Markets.TryGetValue(key, out var m)) continue;

                // Your price: the saved one, unless the market data is newer and shows this retainer's listing.
                int myPrice = l.Price;
                if (m.Captured > (l.LastChecked ?? DateTime.MinValue))
                {
                    var mine = m.Offers.Where(o => o.IsMine && o.IsHq == l.IsHq &&
                                                   (o.RetainerId == retId ||
                                                    (retName != null &&
                                                     string.Equals(o.RetainerName, retName, StringComparison.OrdinalIgnoreCase))))
                                       .ToList();
                    if (mine.Count > 0) myPrice = mine.Min(o => o.Price);
                }
                if (myPrice <= 0) continue;

                var cheaper = m.Offers
                    .Where(o => !o.IsMine && o.Price > 0 && o.Price < myPrice)
                    .Where(o => cfg.QualityCounts(key, l.IsHq, o.IsHq))
                    .Where(o => !cfg.IsIgnored(key, o))
                    .OrderBy(o => o.Price)
                    .ToList();
                if (cheaper.Count == 0) continue;

                // What a check would do with this data (same logic as runs): only real undercuts are listed here.
                // Bait or otherwise not-counting cheaper listings drop out; a guard trip also goes on the Flags page.
                int? approvedTo = cfg.Approvals.TryGetValue(key, out var ap) ? ap.Price : null;
                var d = Pricing.DecideFor(myPrice, l.IsHq, m.Offers, m.Sales, key, cfg,
                                          trusted: rule?.Kind == ItemRuleKind.Trust, approvedTo: approvedTo);
                if (d.Verdict is not (Verdict.Undercut or Verdict.Flagged)) continue;

                list.Add(new Undercut(retId, retName ?? m.Retainer, key, l.ItemId, l.Name, l.IsHq, l.Quantity,
                                      myPrice, cheaper[0].Price, cheaper, m.Captured, d));
            }
        }
        SyncFlags(list);
        return list.OrderBy(u => u.Retainer).ThenByDescending(u => (double)u.Gap / Math.Max(1, u.MyPrice)).ToList();
    }

    /// <summary>
    /// Undercuts a guard would stop show up on the Flags page now, instead of after a re-check finds them.
    /// Flags raised this way go away by themselves once newer data no longer trips a guard.
    /// </summary>
    private void SyncFlags(List<Undercut> list)
    {
        bool changed = false;
        // One flag per item, like runs (several stacks or retainers can list the same item): the biggest drop.
        var flagged = list.Where(u => u.WouldFlag).GroupBy(u => u.Key)
                          .ToDictionary(g => g.Key, g => g.OrderByDescending(u => u.MyPrice).First());
        foreach (var (key, u) in flagged)
        {
            var d = u.Decision!;
            if (cfg.Flags.TryGetValue(key, out var f) && !f.FromMarketData) continue; // a check in game owns it
            int want = Math.Max(1, (d.Lowest ?? d.CurrentPrice) - cfg.UndercutAmount);
            if (f != null && f.CurrentPrice == d.CurrentPrice && f.WantedPrice == want && f.Reason == d.Reason) continue;
            cfg.Flags[key] = new OpenFlag
            {
                ItemId = u.ItemId, IsHq = u.IsHq, Name = u.Name, Retainer = u.Retainer, CurrentPrice = d.CurrentPrice,
                WantedPrice = want, Lowest = d.Lowest ?? 0, Reason = d.Reason, LastSeen = u.SeenAt, FromMarketData = true,
            };
            changed = true;
        }
        foreach (var (key, f) in cfg.Flags.ToList())
            if (f.FromMarketData && !flagged.ContainsKey(key)) { cfg.Flags.Remove(key); changed = true; }
        if (changed) cfg.Save();
    }
}
