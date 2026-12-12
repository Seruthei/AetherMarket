using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>
/// The selling part of a run, at each retainer after its listings are repriced: listings whose market sat under their
/// floor too long come back to your bags, junk goes to the NPC, and new lots from your sell list go up.
/// </summary>
public sealed partial class Runner
{
    /// <summary>GC seals one of an item is worth (set by the plugin; used by Stock protection).</summary>
    public static Func<uint, int> SealsFor { get; set; } = _ => 0;

    /// <summary>What's still to list this run: item/quality → lots left.</summary>
    private readonly Dictionary<(uint ItemId, bool Hq), int> lotsLeft = new();
    private List<SellAction> sellPlan = new();
    private int listedNew, vendored, vendorGil, returnedCount;

    /// <summary>The plan the Sell page shows (what a run would do now), refreshed when asked.</summary>
    public List<SellAction> LastPlan { get; private set; } = new();

    /// <summary>Works out the plan from what you carry. Also moves saddlebag stacks to your bags when that's on.</summary>
    public List<SellAction> PlanNow(bool forRun = false)
    {
        var stock = Stock.Read(cfg);
        PriceBook.Want(stock.Where(s => s.Marketable).Select(s => s.ItemId));
        LastPlan = SellPlan.Make(cfg, stock, PriceBook.Get, SealsFor);
        if (forRun && cfg.SellFromSaddlebag)
            foreach (var a in LastPlan.Where(a => a.Kind == SellKind.List))
                foreach (var s in a.Item.Stacks.Where(s => Stock.IsSaddlebag(s.Container)).ToList())
                    if (!Stock.MoveToBags(s)) break;
        return LastPlan;
    }

    private void BeginSelling()
    {
        lotsLeft.Clear();
        listedNew = vendored = vendorGil = returnedCount = 0;
        // What "Everything else" put up that isn't listed any more: the next one up may be yours.
        cfg.ElseListed.RemoveWhere(k => !cfg.Listings.Values.Any(list => list.Any(l => Configuration.Key(l.ItemId, l.IsHq) == k)));
        sellPlan = DoSell ? PlanNow(forRun: true) : new();
        foreach (var a in sellPlan.Where(a => a.Kind == SellKind.List))
            lotsLeft[(a.Item.ItemId, a.Item.Hq)] = a.NewListings;
    }

    private bool VendorPending => sellPlan.Any(a => a.Kind == SellKind.Vendor) && vendored < cfg.VendorCapPerRun;

    /// <summary>This retainer has selling to do: a lot to take, junk to vendor, or a listing due back.</summary>
    private bool SellWorkFor(RetainerInfo r)
    {
        if (!DoSell) return false;
        if (cfg.Listings.TryGetValue(r.Id, out var list) && list.Any(l => SellPlan.DueForReturn(cfg, r.Id, l) || IsCheap(l, out _))) return true;
        if (VendorPending) return true;
        return r.MarketCount < RetainerSlots && listedNew < cfg.MaxNewListingsPerRun && ListFor(r).Any();
    }

    /// <summary>List actions this retainer may take: its own preferred items, and items with no preference.</summary>
    private IEnumerable<SellAction> ListFor(RetainerInfo r)
    {
        var all = GameUi.GetRetainers();
        // A preferred retainer that's switched off, away or full doesn't hold its items back: any retainer takes them.
        bool CanTake(ulong id) => !cfg.RetainersOff.Contains(id) && all.Any(x => x.Id == id && x.Available && x.MarketCount < RetainerSlots);
        return sellPlan.Where(a => a.Kind == SellKind.List && lotsLeft.GetValueOrDefault((a.Item.ItemId, a.Item.Hq)) > 0 &&
                                   (a.Preferred == 0 || a.Preferred == r.Id || !CanTake(a.Preferred)))
                       .OrderByDescending(a => a.Preferred == r.Id);
    }

    /// <summary>At a retainer with its sell list open: returns, vendoring, then new lots.</summary>
    private async Task SellAt(RetainerInfo r, RetainerSection sec, HashSet<ulong> mine, CancellationToken ct, string prefix)
    {
        await ReturnStale(r, ct, prefix);
        if (VendorPending) await VendorJunk(r, ct, prefix);

        foreach (var a in ListFor(r).ToList())
        {
            var k = (a.Item.ItemId, a.Item.Hq);
            while (lotsLeft.GetValueOrDefault(k) > 0)
            {
                ct.ThrowIfCancellationRequested();
                await WaitWhilePaused(ct);
                if (listedNew >= cfg.MaxNewListingsPerRun) return;
                if ((GameUi.RetainerMarketItems()?.Count ?? RetainerSlots) >= RetainerSlots) return;
                var stack = Stock.Read(cfg).FirstOrDefault(s => s.ItemId == a.Item.ItemId && s.Hq == a.Item.Hq)?
                                 .Stacks.Where(s => !Stock.IsSaddlebag(s.Container)).OrderByDescending(s => s.Quantity).FirstOrDefault();
                if (stack is not { Quantity: > 0 } at) { lotsLeft[k] = 0; break; }
                Status = $"{prefix}{r.Name} · listing {a.Item.Name}";
                string cheapNow = "";
                var (price, _, note) = await PutUp(r, at, a.Item.ItemId, a.Item.Hq, a.Item.Name, a.Lot,
                                                   (offers, topSale) =>
                                                   {
                                                       if (offers == null) return (null, "the market board didn't answer");
                                                       var usual = PriceBook.Get(a.Item.ItemId)?.For(a.Item.Hq);
                                                       var lowest = SellPlan.LowestForNew(cfg, offers.Select(o => o.Price), usual ?? (topSale > 0 ? topSale : null), out int tooHigh);
                                                       // Before the guards: what they'd keep in your bags for being this cheap goes too.
                                                       var sells = usual ?? (topSale > 0 ? topSale : null);
                                                       if (SellPlan.NewLotTooCheapNow(cfg, a, sells, lowest, out cheapNow)) return (null, cheapNow);
                                                       var lastSold = store.Markets.TryGetValue(Configuration.Key(a.Item.ItemId, a.Item.Hq), out var m) ? m.Sales.Max(s => s.At) : null;
                                                       if (SellPlan.NewLotTooSlow(cfg, a, sells, lastSold, out cheapNow)) return (null, cheapNow);
                                                       return SellPlan.PriceNew(cfg, a, lowest, usual, tooHigh, topSale);
                                                   }, ct);
                if (price == null)
                {
                    lotsLeft[k] = 0;
                    if (cheapNow.Length > 0 && vendored < cfg.VendorCapPerRun &&
                        Stock.Read(cfg).FirstOrDefault(s => s.ItemId == a.Item.ItemId && s.Hq == a.Item.Hq) is { } left)
                    {
                        Services.Log.Information($"{r.Name}: {a.Item.Name} not listed: {cheapNow}");
                        sellPlan.Add(new SellAction(SellKind.Vendor, left, left.Quantity, left.Quantity, 0, 0, a.Rule, a.Category, cheapNow));
                        await VendorJunk(r, ct, prefix);
                        break;
                    }
                    Services.Log.Information($"{r.Name}: {a.Item.Name} not listed: {note}");
                    CurrentRun?.Entries.Add(new RunEntry
                    {
                        Retainer = r.Name, Name = a.Item.Name, ItemId = a.Item.ItemId, IsHq = a.Item.Hq, Quantity = a.Lot,
                        State = RowState.Skipped, Note = $"Not listed: {note}", Time = DateTime.Now,
                    });
                    break;
                }
                if (ReferenceEquals(a.Category, cfg.EverythingElse) && cfg.ElseListed.Add(Configuration.Key(a.Item.ItemId, a.Item.Hq))) cfg.Save();
                lotsLeft[k]--;
                listedNew++;
            }
        }
    }

    /// <summary>A listing that "Too cheap to list" sends to the NPC.</summary>
    private bool IsCheap(SavedListing l, out string why)
    {
        why = "";
        if (!cfg.CheapToNpc) return false;
        var w = PriceBook.Get(l.ItemId);
        return SellPlan.CheapListing(cfg, l, w?.For(l.IsHq), ItemLookup.NpcPrice(l.ItemId), ItemLookup.Category(l.ItemId), out why, w?.LastSold, w?.Seen);
    }

    /// <summary>Your listings a run would take down and sell to the NPC, and why (for the Sell page).</summary>
    public List<(string Name, string Why)> ListingsToNpc() =>
        cfg.Listings.Values.SelectMany(l => l).Select(l => (l.Name, Why: IsCheap(l, out var why) ? why : "")).Where(x => x.Why.Length > 0).ToList();

    /// <summary>
    /// Listings on this retainer whose market sat under their floor too long go back to your bags. Listings too cheap to
    /// be worth a slot come down too, and are handed to the vendoring that follows.
    /// </summary>
    private async Task ReturnStale(RetainerInfo r, CancellationToken ct, string prefix)
    {
        if (!cfg.Listings.TryGetValue(r.Id, out var list)) return;
        foreach (var l in list.Where(l => SellPlan.DueForReturn(cfg, r.Id, l) || IsCheap(l, out _)).ToList())
        {
            bool cheap = IsCheap(l, out var cheapWhy);
            // No NPC sales left this run: it stays up until the next one, rather than sit in your bags and be listed again.
            if (cheap && vendored + sellPlan.Where(a => a.Kind == SellKind.Vendor).Sum(a => a.Item.Stacks.Count) >= cfg.VendorCapPerRun) continue;
            await WaitFor(() => GameUi.SellListOrder() is { Count: > 0 }, ct, 2000);
            var order = GameUi.SellListOrder();
            if (order == null) return;
            // This very listing if its price tells it apart (the same item can be up at several).
            int Row(bool samePrice) => Enumerable.Range(0, order.Count).FirstOrDefault(i => GameUi.PeekListing(i) is { } p && p.ItemId == l.ItemId &&
                                                                                            p.Info.IsHq == l.IsHq && (!samePrice || p.Info.Price == l.Price), -1);
            int row = Row(true);
            if (row < 0) row = Row(false);
            if (row < 0) { SellPlan.ForgetFloor(cfg, r.Id, l.ItemId, l.IsHq); continue; }
            var peek = GameUi.PeekListing(row)!.Value;
            Status = $"{prefix}{r.Name} · returning {peek.Info.Name}";
            var problem = await TakeDown(r, row, order[row], l.ItemId, peek.Info,
                                         cheap ? $"not worth a market slot ({cheapWhy.Split(": to the NPC")[0]})"
                                               : $"the market sat under your floor for {cfg.ReturnAfterDays} days", ct);
            if (problem != null)
            {
                Services.Log.Warning($"{r.Name}: couldn't return {peek.Info.Name}: {problem}");
                GameUi.CloseContextMenu();
                await Act(ct);
                return;
            }
            SellPlan.ForgetFloor(cfg, r.Id, l.ItemId, l.IsHq);
            returnedCount++;
            if (!cheap) continue;
            // Now in your bags: to the NPC next, and never back up on the market this run.
            lotsLeft[(l.ItemId, l.IsHq)] = 0;
            var item = Stock.Read(cfg).FirstOrDefault(s => s.ItemId == l.ItemId && s.Hq == l.IsHq);
            // Whether you crafted it only shows once it's back: Stock protection holds here too.
            if (item != null && cfg.RuleFor(l.ItemId, l.IsHq) == null && SellPlan.Protected(cfg, item, SealsFor, out var kept))
            {
                Services.Log.Information($"{r.Name}: {l.Name} not sold to the NPC. {kept}");
                continue;
            }
            if (item != null && !sellPlan.Any(a => a.Kind == SellKind.Vendor && a.Item.ItemId == l.ItemId && a.Item.Hq == l.IsHq))
                sellPlan.Add(new SellAction(SellKind.Vendor, item, item.Quantity, item.Quantity, 0, 0, cfg.RuleFor(l.ItemId, l.IsHq), null, cheapWhy));
        }
    }

    /// <summary>Sells junk to the NPC through this retainer ("Have Retainer Sell Items").</summary>
    private async Task VendorJunk(RetainerInfo r, CancellationToken ct, string prefix)
    {
        foreach (var a in sellPlan.Where(a => a.Kind == SellKind.Vendor).ToList())
        {
            foreach (var s in a.Item.Stacks.Where(s => !Stock.IsSaddlebag(s.Container)))
            {
                ct.ThrowIfCancellationRequested();
                if (vendored >= cfg.VendorCapPerRun) return;
                // Selling to the NPC can't be undone: the slot must still hold what the plan saw there.
                if (!Stock.Holds(s, a.Item.ItemId, a.Item.Hq)) continue;
                Status = $"{prefix}{r.Name} · vendoring {a.Item.Name}";
                int before = GameUi.PlayerGil();
                if (!GameUi.OpenSellMenuForItem(s.Container, s.Slot) || !await WaitFor(() => GameUi.IsReady("ContextMenu"), ct)) continue;
                await Act(ct);
                int idx = GameUi.ItemMenuIndexOf(cfg.VendorMenuText);
                if (idx < 0)
                {
                    Services.Log.Information($"Vendor: menu [{string.Join(" | ", GameUi.ItemMenuLabels())}] has no \"{cfg.VendorMenuText}\"");
                    GameUi.CloseContextMenu();
                    await Act(ct);
                    sellPlan.RemoveAll(x => x.Kind == SellKind.Vendor);                // wrong text: don't try the rest
                    return;
                }
                GameUi.ClickContextMenu(idx);
                await WaitFor(() => GameUi.IsReady("SelectYesno") || GameUi.PlayerGil() > before, ct, 3000);
                if (GameUi.IsReady("SelectYesno")) { GameUi.AnswerYes(""); await WaitFor(() => GameUi.PlayerGil() > before, ct, 3000); }
                await Act(ct);
                int got = GameUi.PlayerGil() - before;
                if (got <= 0) continue;
                vendored++;
                vendorGil += got;
                CurrentRun?.Entries.Add(new RunEntry
                {
                    Retainer = r.Name, Name = a.Item.Name, ItemId = a.Item.ItemId, IsHq = a.Item.Hq, Quantity = s.Quantity,
                    NewPrice = got, State = RowState.Repriced, Note = $"Sold to the NPC for {got:N0} gil", Time = DateTime.Now,
                });
            }
            sellPlan.Remove(a);
        }
    }

    /// <summary>Read-only visit: takes in what's listed without touching anything (for the Listings page).</summary>
    private async Task ReadSellList(RetainerSection sec, int count, CancellationToken ct)
    {
        await WaitFor(() => GameUi.SellListOrder() is { } o && o.Count >= count, ct, 3000);
        var order = GameUi.SellListOrder();
        if (order == null) { Board.Skip(sec, "Couldn't read the sell list"); return; }
        cfg.Listings.TryGetValue(sec.Id, out var old);
        var now = new List<SavedListing>();
        for (int i = 0; i < order.Count; i++)
        {
            if (GameUi.PeekListing(i) is not { } p || p.ItemId == 0) continue;
            var was = old?.FirstOrDefault(l => l.ItemId == p.ItemId && l.IsHq == p.Info.IsHq && !now.Contains(l));
            now.Add(new SavedListing
            {
                Name = p.Info.Name, ItemId = p.ItemId, IsHq = p.Info.IsHq, Quantity = p.Info.Quantity, Price = p.Info.Price,
                Lowest = was?.Lowest, LastChecked = was?.LastChecked, LastRepriced = was?.LastRepriced, LastNote = was?.LastNote ?? "",
                FirstSeen = was?.FirstSeen ?? DateTime.Now,
            });
        }
        var gone = old?.Where(l => !now.Any(n => n.ItemId == l.ItemId && n.IsHq == l.IsHq)).ToList() ?? new();
        cfg.Listings[sec.Id] = now;
        cfg.Save();
        if (gone.Count > 0) Sales.RecordGone(sec.Name, gone.Select(l => ListingRow.FromSaved(l, 0)));
        Board.Skip(sec, $"Read {now.Count} listing{(now.Count == 1 ? "" : "s")} (nothing changed)");
    }

    private string SellSummary()
    {
        var parts = new List<string>();
        if (listedNew > 0) parts.Add($"{listedNew} new listing{(listedNew == 1 ? "" : "s")}");
        if (vendored > 0) parts.Add($"{vendored} vendored for {vendorGil:N0} gil");
        if (returnedCount > 0) parts.Add($"{returnedCount} returned to your bags");
        return parts.Count == 0 ? "" : " · " + string.Join(", ", parts);
    }
}
