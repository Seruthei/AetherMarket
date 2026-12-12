using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace AetherMarket;

/// <summary>Putting something from your bags up for sale, and taking a listing back down.</summary>
public sealed partial class Runner
{
    /// <summary>Most items a retainer can have on the market at once.</summary>
    public const int RetainerSlots = 20;
    public const string SlotsFull = "not listed: every retainer's market slots are full";

    /// <summary>
    /// One listing of the open sell list → your bags. Null when it's confirmed there, otherwise what went wrong.
    /// <paramref name="why"/> goes in the run's history and in chat.
    /// </summary>
    private async Task<string?> TakeDown(RetainerInfo r, int row, int slot, uint itemId, SellWindowInfo info, string why, CancellationToken ct)
    {
        int OnMarket() => GameUi.RetainerMarketItems()?.Count(i => i.ItemId == itemId && i.Hq == info.IsHq) ?? -1;
        int total = GameUi.RetainerMarketItems()?.Count ?? -1, market = OnMarket(), bags = GameUi.CountInBags(itemId, info.IsHq);
        if (total < 1 || market < 1) return "the list couldn't be read";
        if (GameUi.FreeBagSlots() < 1) return "your bags are full";
        await KeysUp(ct);
        GameUi.OpenListingMenu(row);
        if (!await WaitFor(() => GameUi.ContextMenuTexts().Count > 0, ct)) return "its menu didn't open";
        await Act(ct);
        // The list can shift under us (something sells): the row must still be the same item, in the same slot.
        if (GameUi.PeekListing(row) is not { } now || now.ItemId != itemId || now.Info.IsHq != info.IsHq || GameUi.SellListOrder()?[row] != slot ||
            (GameUi.RetainerMarketItems()?.Count ?? -1) != total) return "the list changed meanwhile";
        if (!GameUi.ClickContextEntry(GameText.ReturnToInventory)) return $"no \"{GameText.Show(GameText.ReturnToInventory)}\" in its menu";
        if (!await WaitFor(() => OnMarket() == market - 1 && GameUi.CountInBags(itemId, info.IsHq) > bags, ct, 6000))
            return GameUi.IsOpen("SelectYesno") ? "the game asked something unexpected" : "it didn't show up in your bags";
        await Act(ct);

        // Off the saved list without counting as a sale.
        Sales.TakenDownByRun.Add((r.Name, itemId, info.IsHq));
        Board.DropSold(cfg, r.Name, itemId, info.IsHq);
        if (OnMarket() == 0) ClearFlagsNotListed(r.Name, new[] { MatchKey(info.Name, info.IsHq) });
        CurrentRun?.Entries.Add(new RunEntry
        {
            Retainer = r.Name, Name = info.Name, ItemId = itemId, IsHq = info.IsHq, Quantity = info.Quantity,
            OldPrice = info.Price, State = RowState.Skipped, Note = why, Time = DateTime.Now,
        });
        Services.Chat.Print($"[AetherMarket] {info.Name}{(info.IsHq ? " (HQ)" : "")} ×{info.Quantity} came back from {r.Name}: {why}.");
        return null;
    }

    /// <summary>
    /// With <paramref name="r"/>'s sell list open: puts one lot of a stack up for sale. The price comes from
    /// <paramref name="price"/>, which sees the item's listings (fetched through the price window). Leaves the sell list
    /// open. Returns the price it went up at, or null with why not.
    /// </summary>
    private async Task<(int? Price, int Stack, string Note)> PutUp(RetainerInfo r, StackAt at, uint itemId, bool hq, string name, int lot,
                                                                  Func<List<SeenOffer>?, int, (int? Price, string Basis)> price, CancellationToken ct)
    {
        if (!GameUi.OpenSellMenuForItem(at.Container, at.Slot) || !await WaitFor(() => GameUi.IsReady("ContextMenu"), ct))
            return (null, 0, "the item's menu didn't open");
        await Act(ct);
        int idx = GameUi.ItemMenuIndexOf(GameText.PutUpForSale);
        if (idx < 0)
        {
            Services.Log.Information($"Listing {name}: menu [{string.Join(" | ", GameUi.ItemMenuLabels())}] has no \"{GameText.Show(GameText.PutUpForSale)}\"");
            GameUi.CloseContextMenu();
            return (null, 0, $"no \"{GameText.Show(GameText.PutUpForSale)}\" in the item's menu");
        }
        GameUi.ClickContextMenu(idx);
        if (!await WaitFor(() => GameUi.ReadSellWindow() != null, ct)) return (null, 0, "the price window didn't open");
        await Act(ct);

        var data = await FetchMarket(itemId, ct);
        var key = Configuration.Key(itemId, hq);
        var offers = data?.Offers.Where(o => !mineIds.Contains(o.RetainerId) && o.Price > 0 && cfg.QualityCounts(key, hq, o.IsHq) && !cfg.IsIgnored(key, o)).ToList();
        if (data != null)
            store.Markets[key] = new ItemMarket
            {
                ItemId = itemId, IsHq = hq, Name = name, Captured = DateTime.Now, Offers = data.Value.Offers, Sales = data.Value.Sales,
            };
        // The highest recent sale of this quality, for when the only other listings are far too high to go by.
        int topSale = data?.Sales.Where(s => s.Price > 0 && cfg.QualityCounts(key, hq, s.IsHq)).Select(s => s.Price).DefaultIfEmpty(0).Max() ?? 0;
        var (p, basis) = price(offers, topSale);
        if (p is not int pr)
        {
            await CloseSellWindow(ct);
            return (null, 0, basis);
        }

        int inStack() => Stock.Read(cfg, true).FirstOrDefault(s => s.ItemId == itemId && s.Hq == hq)?.Stacks
                             .FirstOrDefault(s => s.Container == at.Container && s.Slot == at.Slot).Quantity ?? 0;
        int onMarket() => GameUi.RetainerMarketItems()?.Count ?? -1;
        int before = inStack(), marketBefore = onMarket();
        await WaitFor(() => GameUi.IsReady("RetainerSell"), ct, 3000);
        if (lot > 0) GameUi.CapQuantity(lot);
        int qty = GameUi.ReadSellWindow()?.Quantity ?? lot;
        bool listed = false;
        for (int attempt = 1; attempt <= 2 && !listed; attempt++)
        {
            GameUi.SetPriceAndConfirm(pr);
            await WaitFor(() => !GameUi.IsOpen("RetainerSell"), ct, 3000);
            listed = await WaitFor(() => inStack() < before || (marketBefore >= 0 && onMarket() > marketBefore), ct, 3000);
        }
        if (GameUi.IsOpen("RetainerSell")) await CloseSellWindow(ct);
        await Act(ct);
        if (!listed) return (null, 0, "the game didn't take the listing");

        int stack = Math.Max(1, Math.Min(qty, before - inStack() is var d && d > 0 ? d : qty));
        if (!cfg.Listings.TryGetValue(r.Id, out var saved)) cfg.Listings[r.Id] = saved = new();
        saved.Add(new SavedListing
        {
            Name = name, ItemId = itemId, IsHq = hq, Quantity = stack, Price = pr, LastChecked = DateTime.Now, FirstSeen = DateTime.Now,
            LastNote = $"Listed: {basis}",
        });
        cfg.Save();
        CurrentRun?.Entries.Add(new RunEntry
        {
            Retainer = r.Name, Name = name, ItemId = itemId, IsHq = hq, Quantity = stack,
            OldPrice = 0, NewPrice = pr, State = RowState.Repriced, Note = $"New listing: {basis}", Time = DateTime.Now,
        });
        return (pr, stack, basis);
    }

    /// <summary>
    /// After Gather &amp; Chill brought a map: put it (in your bags) up for sale. The summoning bell's list must be open.
    /// Uses the last retainer with a free slot, working up the list. Priced at the lowest listing that counts (same
    /// quality and ignore rules as runs) minus your undercut; with no other sellers, at <paramref name="fallbackPrice"/>.
    /// Never below <paramref name="floorPrice"/>. Returns a short note of what happened. Runs on the framework thread.
    /// </summary>
    public async Task<string> ListFromBags(uint itemId, bool hq, string name, int floorPrice, int? fallbackPrice, CancellationToken ct)
    {
        if (Running) return "not listed: a run is going";
        Running = true;
        DoMarket = false; DoVentures = false; DoHistory = false; DoSell = false; Targets = null; OnlyRetainer = null;
        Paused = false;
        marketGap = Math.Max(cfg.MarketRequestGapMs, throttleFloor);
        CurrentRun = store.BeginRun();
        string result = "not listed";
        try
        {
            var retainers = GameUi.GetRetainers();
            mineIds = retainers.Select(r => r.Id).ToHashSet();
            if (!GameUi.IsReady("RetainerList")) return result = "not listed: the summoning bell isn't open";
            var pick = retainers.AsEnumerable().Reverse().FirstOrDefault(r => r.Available && r.MarketCount < RetainerSlots && !cfg.RetainersOff.Contains(r.Id));
            if (pick.Id == 0) return result = SlotsFull;
            var bag = GameUi.FindInBags(itemId, hq);
            if (bag == null) return result = "not listed: couldn't find it in your bags";
            Status = $"Listing {name} · opening {pick.Name}";
            if (!await OpenRetainerMenu(pick, ct) || !await OpenSellList(pick, ct))
            {
                await RecoverToBell(ct);
                return result = $"not listed: couldn't open {pick.Name}'s sell list";
            }
            Status = $"Listing {name} on {pick.Name}";
            var (price, _, note) = await PutUp(pick, new StackAt(bag.Value.Bag, bag.Value.Slot, bag.Value.Quantity), itemId, hq, name, 0, (offers, topSale) =>
            {
                if (offers == null) return (null, "no market data came back");
                // Same rules as a new lot from the Sell list: no bait, and nothing far above the expected price.
                var lowest = SellPlan.LowestForNew(cfg, offers.Select(o => o.Price), fallbackPrice ?? (topSale > 0 ? topSale : null), out int tooHigh);
                int? p; string basis;
                if (lowest is int lo) { p = Math.Max(1, lo - Math.Max(1, cfg.UndercutAmount)); basis = $"lowest is {lo:N0}"; }
                else if (tooHigh > 0 && topSale > 0)
                {
                    p = (int)Math.Min(999_999_999, topSale * (1 + Math.Max(0, cfg.OverTopSalePercent) / 100.0));
                    basis = $"the other listings are far too high; {cfg.OverTopSalePercent}% over the highest recent sale ({topSale:N0})";
                }
                else { p = fallbackPrice; basis = tooHigh > 0 ? "the other listings are far above the expected price" : "nobody else is selling it"; }
                if (p == null) return (null, $"{basis}: kept in your bags");
                if (p < floorPrice) return (null, $"{basis}, {p:N0} is too low: kept in your bags");
                return (p, basis);
            }, ct);
            await CloseRetainer(ct);
            return result = price is int pr ? $"listed on {pick.Name} at {pr:N0} ({note})" : $"not listed: {note}";
        }
        catch (OperationCanceledException)
        {
            GameUi.CloseTransient();
            return result = "not listed: stopped";
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Listing an item failed");
            GameUi.CloseTransient();
            return result = $"not listed: {ex.Message}";
        }
        finally
        {
            capture.Disarm();
            Status = $"{name}: {result}";
            store.EndRun(CurrentRun!, Status, Math.Max(1, cfg.HistoryRunsToKeep));
            CurrentRun = null;
            Running = false;
            cfg.Save();
        }
    }

    public void Stop()
    {
        cts?.Cancel();
        if (Paused) Paused = false;
    }

    /// <summary>Refresh the board from saved data without running (e.g. when the bell opens).</summary>
    public void Preview()
    {
        if (Running) return;
        var rs = GameUi.GetRetainers();
        if (rs.Count > 0) Board.LoadSaved(cfg, rs);
    }
}
