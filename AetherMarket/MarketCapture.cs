using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dalamud.Game.Network.Structures;

namespace AetherMarket;

/// <summary>
/// Collects the listing pages and sale history the game receives when
/// "Compare Prices" is opened. Events can arrive off the framework thread, so
/// everything is behind a lock.
/// </summary>
public sealed class MarketCapture : IDisposable
{
    private readonly object gate = new();
    private readonly List<(uint ItemId, SeenOffer Offer)> offers = new();
    private readonly List<(uint ItemId, SeenSale Sale)> sales = new();
    private readonly Stopwatch sinceLastPage = new();
    private uint expectedItemId; // 0 = accept the first item that arrives
    private uint lockedItemId;
    private bool armed;

    public MarketCapture()
    {
        Services.MarketBoard.OfferingsReceived += OnOfferings;
        Services.MarketBoard.HistoryReceived += OnHistory;
    }

    public void Dispose()
    {
        Services.MarketBoard.OfferingsReceived -= OnOfferings;
        Services.MarketBoard.HistoryReceived -= OnHistory;
    }

    public void Arm(uint expectedItemId)
    {
        lock (gate)
        {
            offers.Clear();
            sales.Clear();
            this.expectedItemId = expectedItemId;
            lockedItemId = expectedItemId;
            sinceLastPage.Reset();
            gotHistory = false;
            armed = true;
        }
    }

    public void Disarm()
    {
        lock (gate) armed = false;
    }

    public bool HasFirstPage
    {
        get { lock (gate) return sinceLastPage.IsRunning; }
    }

    public long MsSinceLastPage
    {
        get { lock (gate) return sinceLastPage.IsRunning ? sinceLastPage.ElapsedMilliseconds : 0; }
    }

    /// <summary>
    /// The sale history for the armed item arrived (even if it lists no sales). An empty listing page
    /// carries no item ID, so this is the proof the server really answered for this item.
    /// </summary>
    public bool HasHistory
    {
        get { lock (gate) return gotHistory; }
    }
    private bool gotHistory;

    public uint ItemId
    {
        get { lock (gate) return lockedItemId; }
    }

    public (List<SeenOffer> Offers, List<SeenSale> Sales) Snapshot()
    {
        lock (gate)
        {
            var id = lockedItemId;
            return (
                offers.Where(o => id == 0 || o.ItemId == id).Select(o => o.Offer).ToList(),
                sales.Where(s => id == 0 || s.ItemId == id).Select(s => s.Sale).ToList());
        }
    }

    // ---- passive: market board pages the player opens themselves ----
    private uint passiveItem;
    private readonly List<SeenOffer> passive = new();
    private readonly Stopwatch sincePassive = new();

    /// <summary>
    /// Raised on the framework thread with everything seen so far for an item the player is
    /// looking at on the market board (pages accumulate while they keep arriving).
    /// </summary>
    public event Action<uint, List<SeenOffer>>? Viewed;

    private void OnPassivePage(IMarketBoardCurrentOfferings data)
    {
        var first = data.ItemListings.FirstOrDefault();
        if (first == null) return; // an empty page can't be tied to an item
        uint id = first.ItemId;
        List<SeenOffer> copy;
        lock (gate)
        {
            if (id != passiveItem || !sincePassive.IsRunning || sincePassive.ElapsedMilliseconds > 2000)
            {
                passive.Clear();
                passiveItem = id;
            }
            foreach (var l in data.ItemListings)
            {
                if (l.ItemId != id) continue;
                passive.Add(new SeenOffer
                {
                    ListingId = l.ListingId, RetainerId = l.RetainerId, RetainerName = l.RetainerName ?? "",
                    Price = (int)l.PricePerUnit, Quantity = (int)l.ItemQuantity, IsHq = l.IsHq,
                });
            }
            sincePassive.Restart();
            copy = passive.Select(o => new SeenOffer
            {
                ListingId = o.ListingId, RetainerId = o.RetainerId, RetainerName = o.RetainerName,
                Price = o.Price, Quantity = o.Quantity, IsHq = o.IsHq,
            }).ToList();
        }
        Services.Framework.RunOnFrameworkThread(() => Viewed?.Invoke(id, copy));
    }

    private void OnOfferings(IMarketBoardCurrentOfferings data)
    {
        try
        {
            bool isArmed;
            lock (gate) isArmed = armed;
            if (!isArmed)
            {
                OnPassivePage(data);
                return;
            }
            lock (gate)
            {
                if (!armed) return;
                foreach (var l in data.ItemListings)
                {
                    if (lockedItemId == 0) lockedItemId = l.ItemId;
                    if (l.ItemId != lockedItemId) continue;
                    offers.Add((l.ItemId, new SeenOffer
                    {
                        ListingId = l.ListingId,
                        RetainerId = l.RetainerId,
                        RetainerName = l.RetainerName ?? "",
                        Price = (int)l.PricePerUnit,
                        Quantity = (int)l.ItemQuantity,
                        IsHq = l.IsHq,
                    }));
                }
                // An empty page still counts: it means "no listings".
                sinceLastPage.Restart();
            }
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Offerings handler failed");
        }
    }

    private void OnHistory(IMarketBoardHistory data)
    {
        try
        {
            lock (gate)
            {
                if (!armed) return;
                if (lockedItemId != 0 && data.ItemId != lockedItemId) return;
                gotHistory = true;
                foreach (var h in data.HistoryListings)
                    sales.Add((data.ItemId, new SeenSale { Price = (int)h.SalePrice, IsHq = h.IsHq, At = h.PurchaseTime.ToLocalTime() }));
            }
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "History handler failed");
        }
    }
}
