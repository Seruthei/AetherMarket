using System;
using System.Collections.Generic;
using System.Linq;

namespace AetherMarket;

/// <summary>One competing listing as the pricing logic sees it.</summary>
public readonly record struct Offer(int Price, bool IsHq, bool IsMine);

public enum Verdict
{
    Undercut,        // price changes to NewPrice
    AlreadyCheapest, // nothing to do
    NoCompetition,   // nobody else sells it
    Flagged,         // a guard tripped (NewPrice may still be set if DropToLimit)
}

public sealed record PriceDecision(
    Verdict Verdict,
    int CurrentPrice,
    int? NewPrice,
    int? Lowest,
    int? Reference,
    int BaitsSkipped,
    string Reason);

/// <summary>Pure pricing logic: no game calls, so it can be unit tested.</summary>
public static class Pricing
{
    /// <summary>
    /// You're already the cheapest. With raising on, go up to just under the next seller that counts
    /// (ignored and bait listings already left out). A raise bigger than the raise limit is flagged
    /// for approval, the same way a big drop is.
    /// </summary>
    private static PriceDecision DecideRaise(int currentPrice, int lowest, int? reference, int baits,
                                             Configuration cfg, bool guards, bool trusted, int? approvedTo)
    {
        int raiseTo = Math.Max(1, lowest - Math.Max(1, cfg.UndercutAmount));
        if (!cfg.RaiseWhenCheapest || raiseTo <= currentPrice)
            return new(Verdict.AlreadyCheapest, currentPrice, null, lowest, reference, baits,
                "Already the lowest price, left as is");

        string baitNote = "";
        double upPct = 100.0 * (raiseTo - currentPrice) / currentPrice;
        bool overLimit = guards && cfg.RaiseLimitPercent > 0 && upPct > cfg.RaiseLimitPercent;
        if (!overLimit)
            return new(Verdict.Undercut, currentPrice, raiseTo, lowest, reference, baits,
                (trusted ? "Trusted item: " : "") + $"You were the cheapest; next seller is at {lowest:N0}, yours goes up to {raiseTo:N0}{baitNote}");

        if (approvedTo is int ok && raiseTo <= ok)
            return new(Verdict.Undercut, currentPrice, raiseTo, lowest, reference, baits,
                $"You approved this raise: next seller is at {lowest:N0}, yours goes up to {raiseTo:N0}");

        string why = $"Raise of {upPct:0.#}% is over the {cfg.RaiseLimitPercent}% raise limit (next seller at {lowest:N0})";
        if (approvedTo is int ok2) why += $"; the market went above the {ok2:N0} you approved, so it needs approving again";
        int? newPrice = null;
        if (cfg.OnGuardTrip == GuardAction.DropToLimitAndFlag)
        {
            int allowed = (int)Math.Floor(currentPrice * (1 + cfg.RaiseLimitPercent / 100.0));
            if (allowed > currentPrice && allowed < raiseTo)
            {
                newPrice = allowed;
                why += $". Raised to {allowed:N0} only";
            }
        }
        return new(Verdict.Flagged, currentPrice, newPrice, lowest, reference, baits, why);
    }

    public static int? Median(IReadOnlyList<int> values)
    {
        if (values.Count == 0) return null;
        var s = values.OrderBy(v => v).ToArray();
        int mid = s.Length / 2;
        return s.Length % 2 == 1 ? s[mid] : (int)Math.Round((s[mid - 1] + (long)s[mid]) / 2.0);
    }

    /// <summary>
    /// Decide from saved/captured market data, leaving out the listings you chose to ignore
    /// for this item. Used both by the run and by the item page's preview, so they always agree.
    /// </summary>
    public static PriceDecision DecideFor(int currentPrice, bool myIsHq, IReadOnlyList<SeenOffer> offers,
                                          IReadOnlyList<SeenSale> sales, string key, Configuration cfg, bool trusted,
                                          int? approvedTo = null) =>
        Decide(currentPrice, myIsHq,
               offers.Where(o => o.IsMine || !cfg.IsIgnored(key, o)).Select(o => new Offer(o.Price, o.IsHq, o.IsMine)),
               sales.Where(s => cfg.QualityCounts(key, myIsHq, s.IsHq)).Select(s => s.Price).ToList(),
               cfg, trusted, approvedTo, cfg.SameQualityOnly(key));

    /// <summary>What each listing on the item page counts as.</summary>
    public enum OfferRole { Lowest, Competitor, Bait, Ignored, OtherQuality, Mine }

    /// <summary>Decision plus a role for every listing, cheapest first.</summary>
    public static (PriceDecision Decision, List<(SeenOffer Offer, OfferRole Role)> Rows) Explain(
        ItemMarket m, int currentPrice, string key, Configuration cfg, bool trusted, int? approvedTo = null)
    {
        var d = DecideFor(currentPrice, m.IsHq, m.Offers, m.Sales, key, cfg, trusted, approvedTo);
        var rows = new List<(SeenOffer, OfferRole)>();
        int baitsLeft = d.BaitsSkipped;
        bool lowestMarked = false;
        foreach (var o in m.Offers.OrderBy(o => o.Price))
        {
            OfferRole role;
            if (o.IsMine) role = OfferRole.Mine;
            else if (!cfg.QualityCounts(key, m.IsHq, o.IsHq)) role = OfferRole.OtherQuality;
            else if (cfg.IsIgnored(key, o)) role = OfferRole.Ignored;
            else if (o.Price <= 0) role = OfferRole.OtherQuality;
            else if (baitsLeft > 0) { role = OfferRole.Bait; baitsLeft--; }
            else if (!lowestMarked) { role = OfferRole.Lowest; lowestMarked = true; }
            else role = OfferRole.Competitor;
            rows.Add((o, role));
        }
        return (d, rows);
    }

    /// <summary>The listing "Ignore lowest" would hide: the cheapest one that currently counts (baits included).</summary>
    public static SeenOffer? LowestCounted(ItemMarket m, string key, Configuration cfg) =>
        m.Offers.Where(o => !o.IsMine && o.Price > 0 && cfg.QualityCounts(key, m.IsHq, o.IsHq) && !cfg.IsIgnored(key, o))
                .OrderBy(o => o.Price).FirstOrDefault();

    public static PriceDecision Decide(
        int currentPrice,
        bool myIsHq,
        IEnumerable<Offer> offers,
        IReadOnlyList<int> recentSales,
        Configuration cfg,
        bool trusted,
        int? approvedTo = null,
        bool? sameQualityOnly = null)
    {
        bool sameQ = sameQualityOnly ?? cfg.MatchQuality;
        var competitors = offers
            .Where(o => !o.IsMine)
            .Where(o => !sameQ || o.IsHq == myIsHq)
            .Select(o => o.Price)
            .Where(p => p > 0)
            .OrderBy(p => p)
            .ToList();

        int? reference = recentSales.Count >= cfg.MinHistoryForFloor ? Median(recentSales) : null;
        bool guards = cfg.GuardsEnabled && !trusted;

        // Raises never go above a real seller, bait or not, so remember the true lowest first.
        int? trueLowest = competitors.Count > 0 ? competitors[0] : null;

        // Bait filter: drop a cheapest listing that sits far below the next one, and far below your own
        // price too. One close to yours isn't a trap: matching it is a small move (e.g. someone 1 gil under
        // you, with the next seller ignored or much higher, used to count as bait and was never undercut).
        int baits = 0;
        if (guards && cfg.BaitPercent > 0)
        {
            double keep = 1 - cfg.BaitPercent / 100.0;
            while (competitors.Count >= 2 &&
                   competitors[0] < competitors[1] * keep &&
                   competitors[0] < currentPrice * keep)
            {
                competitors.RemoveAt(0);
                baits++;
            }
        }

        if (competitors.Count == 0)
            return new(Verdict.NoCompetition, currentPrice, null, null, reference, baits,
                "Nobody else is selling this, kept");

        int lowest = competitors[0];
        if (currentPrice < (trueLowest ?? lowest))
            return DecideRaise(currentPrice, trueLowest ?? lowest, reference, baits, cfg, guards, trusted, approvedTo);
        if (currentPrice < lowest)
            return new(Verdict.AlreadyCheapest, currentPrice, null, lowest, reference, baits,
                $"Only bait below you (cheapest at {trueLowest:N0}, far under everyone else), kept");

        int target = Math.Max(1, lowest - Math.Max(1, cfg.UndercutAmount));
        if (target >= currentPrice)
            return new(Verdict.AlreadyCheapest, currentPrice, null, lowest, reference, baits,
                "Already the lowest price, left as is");

        if (!guards)
            return new(Verdict.Undercut, currentPrice, target, lowest, reference, baits,
                trusted ? $"Trusted item, undercut to {target:N0}" : $"Someone sells at {lowest:N0}, yours goes to {target:N0}");

        // Guards: compute the lowest price each guard allows.
        var reasons = new List<string>();
        int allowed = 1;

        // Cheap-item rule: under the gil amount, the step limit and the floor stand aside. The price just follows
        // the market, unless that would take it below the set share of its current price.
        bool cheap = cfg.CheapRuleEnabled && currentPrice < cfg.CheapRuleUnder;
        if (cheap)
        {
            int cheapMin = Math.Max(1, (int)Math.Ceiling(currentPrice * cfg.CheapRuleMinPercent / 100.0));
            if (target < cheapMin)
            {
                reasons.Add($"{target:N0} is below {cfg.CheapRuleMinPercent}% of your {currentPrice:N0} (cheap-item rule, under {cfg.CheapRuleUnder:N0})");
                allowed = cheapMin;
            }
            else
            {
                string bn = baits > 0 ? $" (skipped {baits} bait listing{(baits > 1 ? "s" : "")})" : "";
                return new(Verdict.Undercut, currentPrice, target, lowest, reference, baits,
                    $"Someone sells at {lowest:N0}, yours goes to {target:N0} (under {cfg.CheapRuleUnder:N0}: no flag){bn}");
            }
        }

        int stepMin = (int)Math.Ceiling(currentPrice * (1 - cfg.StepLimitPercent / 100.0));
        if (!cheap && target < stepMin)
        {
            double dropPct = 100.0 * (currentPrice - target) / currentPrice;
            reasons.Add($"drop of {dropPct:0.#}% is over the {cfg.StepLimitPercent}% step limit");
            allowed = Math.Max(allowed, stepMin);
        }

        if (!cheap && reference is int r)
        {
            int floor = (int)Math.Ceiling(r * cfg.FloorPercent / 100.0);
            if (target < floor)
            {
                reasons.Add($"{target:N0} is below the floor of {floor:N0} ({cfg.FloorPercent}% of {r:N0} recent median)");
                allowed = Math.Max(allowed, floor);
            }
        }

        if (reasons.Count == 0)
        {
            string note = baits > 0 ? $" (skipped {baits} bait listing{(baits > 1 ? "s" : "")})" : "";
            return new(Verdict.Undercut, currentPrice, target, lowest, reference, baits,
                $"Someone sells at {lowest:N0}, yours goes to {target:N0}{note}");
        }

        string why = string.Join("; ", reasons);

        // A one-time approval lets this exact drop through, but not a deeper one.
        if (approvedTo is int ok)
        {
            if (target >= ok)
                return new(Verdict.Undercut, currentPrice, target, lowest, reference, baits,
                    $"You approved this drop: someone sells at {lowest:N0}, yours goes to {target:N0}");
            why += $"; the market fell below the {ok:N0} you approved, so it needs approving again";
        }

        int? newPrice = null;
        if (cfg.OnGuardTrip == GuardAction.DropToLimitAndFlag && allowed < currentPrice)
        {
            newPrice = allowed;
            why += $". Dropped to {allowed:N0} only";
        }
        return new(Verdict.Flagged, currentPrice, newPrice, lowest, reference, baits, char.ToUpper(why[0]) + why[1..]);
    }
}
