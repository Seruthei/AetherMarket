using System;
using System.Collections.Generic;
using System.Linq;

namespace AetherMarket;

public enum SellKind
{
    /// <summary>Put up new listings of it.</summary>
    List,
    /// <summary>Sell it to an NPC through a retainer.</summary>
    Vendor,
    /// <summary>A rule wants it sold, but something holds it back (the Blocked tab says what).</summary>
    Wait,
}

/// <summary>What the sell rules want done with one item you carry.</summary>
public sealed record SellAction(SellKind Kind, StockItem Item, int Quantity, int Lot, int NewListings, ulong Preferred,
                                SellRule? Rule, CategoryRule? Category, string Why)
{
    public int Floor => Rule?.Floor ?? 0;
    public int Ceiling => Rule?.Ceiling ?? 0;
    public int Fixed => Rule?.Fixed ?? 0;
}

/// <summary>
/// The sell rules, worked out: which items in your bags to list, how many lots, which to vendor and which wait (and why).
/// No game calls here, so it can be tested; the run (Runner.Selling) carries it out.
/// </summary>
public static class SellPlan
{
    /// <summary>Runs have selling to do at all.</summary>
    public static bool Any(Configuration cfg) =>
        cfg.SellOnRuns && (cfg.SellList.Any(r => r.Active) || cfg.CategoryRules.Any(c => c.Active) || cfg.VendorJunk);

    /// <summary>Listings of this item (this quality) up right now, over all retainers.</summary>
    public static int ListingsUp(Configuration cfg, uint itemId, bool hq) =>
        cfg.Listings.Values.Sum(list => list.Count(l => l.ItemId == itemId && l.IsHq == hq));

    public static List<SellAction> Make(Configuration cfg, IReadOnlyList<StockItem> stock, Func<uint, Worth?> worth, Func<uint, int> seals)
    {
        var plan = new List<SellAction>();
        foreach (var item in stock)
        {
            var rule = cfg.RuleFor(item.ItemId, item.Hq);
            var cat = rule == null ? cfg.CategoryRules.FirstOrDefault(c => c.Active && c.Category == item.Category && c.Category != 0) : null;
            bool vendorPick = cfg.VendorJunk && item.NpcPrice > 0 && (!cfg.VendorOnlyListed || cfg.VendorList.Contains(item.ItemId));
            if (rule == null && cat == null && !vendorPick) continue;

            SellAction Wait(string why) => new(SellKind.Wait, item, 0, 0, 0, 0, rule, cat, why);

            if (cfg.NeverSell.Contains(item.ItemId)) { plan.Add(Wait("You marked it never to sell")); continue; }
            // Stock protection guards against the broad rules; an item you put on the sell list yourself is meant to go.
            if (rule == null)
            {
                if (cfg.KeepCrafted && item.Crafted) { plan.Add(Wait("Kept: you crafted it (Stock protection)")); continue; }
                if (cfg.KeepGearsetItems && item.InGearset) { plan.Add(Wait("Kept: it's in one of your gear sets")); continue; }
                if (cfg.KeepGearSeals > 0 && item.IsGear && seals(item.ItemId) is var s && s >= cfg.KeepGearSeals)
                {
                    plan.Add(Wait($"Kept: worth {s:N0} GC seals (Stock protection)"));
                    continue;
                }
            }
            if (Stock.IsSaddlebag(item.Stacks[0].Container) && !cfg.SellFromSaddlebag) continue;

            if (rule != null || cat != null)
            {
                if (!item.Marketable) { plan.Add(Wait("Can't be sold on the market board")); continue; }
                int keep = rule?.Keep ?? cat!.Keep;
                int available = item.Quantity - keep;
                if (available <= 0) { plan.Add(Wait(keep > 0 ? $"Keeping {keep} (you have {item.Quantity})" : "None left")); continue; }
                if (cat != null)
                {
                    var w = worth(item.ItemId)?.For(item.Hq);
                    if (w == null) { plan.Add(Wait("Waiting for a price from Universalis")); continue; }
                    if (w < cat.MinReference) continue;                         // not worth listing: not part of the category rule
                }
                // Too cheap to be worth a market slot: to the NPC instead. Not with a fixed price or a Keep of your own.
                if (keep == 0 && rule?.Fixed is not > 0 && TooCheap(cfg, worth(item.ItemId)?.For(item.Hq), item.NpcPrice, out var cheap))
                {
                    plan.Add(new SellAction(SellKind.Vendor, item, item.Quantity, item.Quantity, 0, 0, rule, cat, cheap));
                    continue;
                }
                int wantUp = Math.Clamp(rule?.ListingsUp ?? cat!.ListingsUp, 1, 20);
                int up = ListingsUp(cfg, item.ItemId, item.Hq);
                if (up >= wantUp) { plan.Add(Wait($"Already {up} listing{(up == 1 ? "" : "s")} up (you want {wantUp})")); continue; }
                int lotSize = rule?.LotSize ?? cat!.LotSize;
                int lot = Math.Min(available, Math.Min(item.StackSize, lotSize > 0 ? lotSize : 9999));
                int lots = Math.Max(1, Math.Min(wantUp - up, available / Math.Max(1, lot)));
                plan.Add(new SellAction(SellKind.List, item, Math.Min(available, lot * lots), lot, lots, rule?.PreferredRetainer ?? 0, rule, cat,
                                        $"{lots} new listing{(lots == 1 ? "" : "s")} of {lot}"));
                continue;
            }

            // Vendor junk.
            if (!cfg.VendorOnlyListed && item.Marketable)
            {
                var w = worth(item.ItemId)?.For(item.Hq);
                if (w == null) { plan.Add(Wait("Waiting for a price from Universalis before vendoring")); continue; }
                if (w >= cfg.VendorUnder) continue;
            }
            plan.Add(new SellAction(SellKind.Vendor, item, item.Quantity, item.Quantity, 0, 0, null, null,
                                    $"To the NPC for {item.NpcPrice * item.Quantity:N0} gil"));
        }
        return plan;
    }

    /// <summary>
    /// The lowest listing a new lot goes under. With guards on, bait (a cheapest listing far under the next one) is
    /// left out, the same way repricing leaves it out.
    /// </summary>
    public static int? LowestForNew(Configuration cfg, IEnumerable<int> prices)
    {
        var p = prices.Where(x => x > 0).OrderBy(x => x).ToList();
        if (cfg.GuardsEnabled && cfg.BaitPercent > 0)
            while (p.Count >= 2 && p[0] < p[1] * (1 - cfg.BaitPercent / 100.0)) p.RemoveAt(0);
        return p.Count > 0 ? p[0] : null;
    }

    /// <summary>
    /// The highest a listing can be and still count as a price for a new lot: what the item usually sells for (or, without
    /// that, its highest recent sale) plus the raise limit, the same size of jump a run flags on a raise. Null when there's
    /// nothing to measure against.
    /// </summary>
    public static int? TooHighAbove(Configuration cfg, int? expected)
    {
        if (expected is not > 0) return null;
        double factor = cfg.RaiseLimitPercent > 0 ? 1 + cfg.RaiseLimitPercent / 100.0 : 3;
        return (int)Math.Min(int.MaxValue, expected.Value * factor);
    }

    /// <summary>
    /// The lowest listing for a new lot, leaving out bait and listings far too high to be a real price (999,999,999 and
    /// the like). <paramref name="tooHigh"/> says how many were left out for being too high.
    /// </summary>
    public static int? LowestForNew(Configuration cfg, IEnumerable<int> prices, int? expected, out int tooHigh)
    {
        var p = prices.Where(x => x > 0).ToList();
        tooHigh = 0;
        if (TooHighAbove(cfg, expected) is int cap)
        {
            tooHigh = p.Count(x => x > cap);
            p.RemoveAll(x => x > cap);
        }
        return LowestForNew(cfg, p);
    }

    /// <summary>A new lot's price: your fixed price, else just under the lowest listing, kept within floor and ceiling.</summary>
    /// <param name="tooHigh">Listings left out for being far too high (see <see cref="LowestForNew(Configuration, IEnumerable{int}, int?, out int)"/>).</param>
    /// <param name="topSale">The highest recent sale, for pricing when those were the only listings.</param>
    public static (int? Price, string Basis) PriceNew(Configuration cfg, SellAction a, int? lowest, int? estimate, int tooHigh = 0, int topSale = 0)
    {
        if (a.Fixed > 0) return (a.Fixed, "your fixed price");
        int? p; string basis;
        if (lowest == null && tooHigh > 0 && topSale > 0)
        {
            // Only silly listings: a little over the highest recent sale, rather than just under them.
            p = (int)Math.Min(999_999_999, topSale * (1 + Math.Max(0, cfg.OverTopSalePercent) / 100.0));
            basis = $"the {tooHigh} other listing{(tooHigh == 1 ? " is" : "s are")} far too high; {cfg.OverTopSalePercent}% over the highest recent sale ({topSale:N0})";
        }
        else if (lowest is int lo)
        {
            p = Math.Max(1, lo - Math.Max(1, cfg.UndercutAmount));
            basis = $"lowest is {lo:N0}";
            // No floor of your own: the guards' floor stands in, so one silly listing can't drag a new lot down with it.
            // A category rule can set its own share of the usual price; otherwise it's the guards' floor.
            int pct = a.Category is { FloorPercent: > 0 } cat ? cat.FloorPercent : cfg.GuardsEnabled ? cfg.FloorPercent : 0;
            if (pct > 0 && a.Floor == 0 && estimate is int usual && p < Math.Ceiling(usual * pct / 100.0))
                return (null, $"{basis}, under {pct}% of the {usual:N0} it usually sells for; kept");
        }
        else
        {
            string who = tooHigh > 0 ? "the other listings are far too high" : "nobody else sells it";
            if (a.Ceiling > 0) { p = a.Ceiling; basis = $"{who}: your ceiling"; }
            else if (estimate is int e) { p = e; basis = $"{who}: recent sales"; }
            else return (null, $"{who} and there are no recent sales to go by");
        }
        if (a.Ceiling > 0 && p > a.Ceiling) { p = a.Ceiling; basis += ", held at your ceiling"; }
        if (a.Floor > 0 && p < a.Floor)
        {
            if (cfg.NewBelowFloor == BelowFloor.Keep) return (null, $"{basis}; {p:N0} is under your floor of {a.Floor:N0}, kept");
            p = a.Floor;
            basis += ", listed at your floor";
        }
        return (p, basis);
    }

    /// <summary>Your sell list's fixed price, floor and ceiling, applied on top of a reprice decision.</summary>
    public static PriceDecision ApplyRule(Configuration cfg, uint itemId, bool hq, PriceDecision d)
    {
        if (itemId == 0 || cfg.RuleFor(itemId, hq) is not { } r) return d;
        if (r.Fixed > 0)
            return d.CurrentPrice == r.Fixed
                ? d with { Verdict = Verdict.AlreadyCheapest, NewPrice = null, Reason = $"Fixed price of {r.Fixed:N0}" }
                : d with { Verdict = Verdict.Undercut, NewPrice = r.Fixed, Reason = $"Set to your fixed price of {r.Fixed:N0}" };
        var target = d.NewPrice;
        if (r.Floor > 0 && target is int t && t < r.Floor)
        {
            if (!cfg.DropToFloor)
                return d with { Verdict = Verdict.Flagged, NewPrice = null, Reason = $"{d.Reason}; {t:N0} is under your floor of {r.Floor:N0}" };
            return d.CurrentPrice == r.Floor
                ? d with { Verdict = Verdict.AlreadyCheapest, NewPrice = null, Reason = $"Market is under your floor; staying at {r.Floor:N0}" }
                : d with { Verdict = Verdict.Undercut, NewPrice = r.Floor, Reason = $"Market is under your floor; down to the floor of {r.Floor:N0}" };
        }
        if (r.Ceiling > 0 && (target ?? d.CurrentPrice) > r.Ceiling)
            return d.CurrentPrice == r.Ceiling
                ? d with { Verdict = Verdict.AlreadyCheapest, NewPrice = null, Reason = $"Staying at your ceiling of {r.Ceiling:N0}" }
                : d with { Verdict = Verdict.Undercut, NewPrice = r.Ceiling, Reason = $"{d.Reason}; held at your ceiling of {r.Ceiling:N0}" };
        return d;
    }

    /// <summary>
    /// With "Too cheap to list" on: one sells for so little (or so little over the NPC price) that an NPC should have it.
    /// Never for an item an NPC won't buy, or one with no known price. <paramref name="why"/> says so in words.
    /// </summary>
    public static bool TooCheap(Configuration cfg, int? worth, int npcPrice, out string why)
    {
        why = "";
        if (!cfg.CheapToNpc || npcPrice <= 0 || worth is not int w) return false;
        int measure = cfg.CheapByProfit ? w - npcPrice : w;
        if (measure >= cfg.CheapUnder) return false;
        why = cfg.CheapByProfit
            ? $"Sells for {w:N0}, only {measure:N0} more than an NPC pays ({npcPrice:N0}): to the NPC"
            : $"Sells for only {w:N0}: to the NPC for {npcPrice:N0} each";
        return true;
    }

    /// <summary>
    /// A listing your sell rules put up that's now too cheap (see <see cref="TooCheap"/>): it comes down and goes to an NPC.
    /// Goes by what the item usually sells for, or by the listing's own price when that isn't known. Listings of items
    /// no rule covers, with a fixed price, or with a Keep are left alone.
    /// </summary>
    public static bool CheapListing(Configuration cfg, SavedListing l, int? usual, int npcPrice, uint category, out string why)
    {
        why = "";
        if (!cfg.CheapToNpc || cfg.NeverSell.Contains(l.ItemId)) return false;
        var rule = cfg.RuleFor(l.ItemId, l.IsHq);
        if (rule != null) { if (rule.Fixed > 0 || rule.Keep > 0) return false; }
        else if (category == 0 || cfg.CategoryRules.FirstOrDefault(c => c.Active && c.Category == category) is not { Keep: 0 }) return false;
        return TooCheap(cfg, usual ?? l.Price, npcPrice, out why);
    }

    private static string FloorKey(ulong retainer, uint itemId, bool hq) => $"{retainer}:{itemId}:{(hq ? 1 : 0)}";

    /// <summary>Remembers since when an item's market has been under its floor (for returning it after a while).</summary>
    public static void NoteFloor(Configuration cfg, ulong retainer, uint itemId, bool hq, int? lowest)
    {
        var key = FloorKey(retainer, itemId, hq);
        bool under = cfg.RuleFor(itemId, hq) is { Floor: > 0 } r && lowest is int lo && lo < r.Floor;
        if (under) { if (cfg.BelowFloorSince.TryAdd(key, DateTime.Now)) cfg.Save(); }
        else if (cfg.BelowFloorSince.Remove(key)) cfg.Save();
    }

    /// <summary>The market has been under this listing's floor for longer than your return setting.</summary>
    public static bool DueForReturn(Configuration cfg, ulong retainer, SavedListing l) =>
        cfg.ReturnAfterDays > 0 && cfg.BelowFloorSince.TryGetValue(FloorKey(retainer, l.ItemId, l.IsHq), out var since) &&
        DateTime.Now - since >= TimeSpan.FromDays(cfg.ReturnAfterDays);

    public static void ForgetFloor(Configuration cfg, ulong retainer, uint itemId, bool hq) =>
        cfg.BelowFloorSince.Remove(FloorKey(retainer, itemId, hq));
}
