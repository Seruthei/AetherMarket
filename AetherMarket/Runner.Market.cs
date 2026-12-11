using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>Asking the game for an item's listings (Compare Prices), paced to the server's limit.</summary>
public sealed partial class Runner
{
    // ---------------- market data ----------------

    private async Task<(System.Collections.Generic.List<SeenOffer> Offers,
                        System.Collections.Generic.List<SeenSale> Sales)?> FetchMarket(uint itemId, CancellationToken ct, bool acceptEmpty = false)
    {
        // An empty listing result is not trusted on the first try: when the server throttles
        // Compare Prices it can still deliver an empty page (with the "please wait" text showing
        // a moment later), which used to read as "nobody else is selling this".
        int empties = 0, needed = Math.Clamp(cfg.EmptyChecks, 1, 5);
        int silent = 0;
        for (int attempt = 0; attempt < Math.Max(4, needed + 2); attempt++)
        {
            // A results list the run didn't ask for: right after a price is set, the game can open the last Compare
            // Prices list again by itself, empty. Left there it sat open through the pause below and looked stuck.
            if (GameUi.IsOpen("ItemSearchResult"))
            {
                GameUi.CloseItemSearch();
                await WaitFor(() => !GameUi.IsOpen("ItemSearchResult"), ct, 2000);
            }

            // Respect the server's request rate; back off if it threw us out.
            if (sinceMarketRequest.IsRunning && sinceMarketRequest.ElapsedMilliseconds < marketGap)
            {
                var before = Status;
                if (marketGap - sinceMarketRequest.ElapsedMilliseconds > 400)
                    Status = $"{before} · pacing price checks ({marketGap / 1000.0:0.#}s apart, the server's limit)";
                await WaitFor(() => sinceMarketRequest.ElapsedMilliseconds >= marketGap, ct, 15000);
                Status = before;
            }
            int gapUsed = marketGap;

            capture.Arm(itemId);
            GameUi.ClickComparePrices();
            sinceMarketRequest.Restart();

            // Done when the first listing page lands, or as soon as the game says it's throttled.
            bool throttled = false;
            bool got = await WaitFor(() =>
            {
                if (capture.HasFirstPage) return true;
                if (GameUi.ShowsText("ItemSearchResult", GameText.Throttle)) { throttled = true; return true; }
                return false;
            }, ct, Math.Min(cfg.StepTimeoutMs, 4000));
            if (throttled) got = false;
            if (got)
            {
                // Let any further pages land.
                await WaitFor(() => capture.MsSinceLastPage >= cfg.ListingSettleMs, ct);
                var snap = capture.Snapshot();

                bool suspicious = false;
                if (snap.Offers.Count == 0)
                {
                    // Give the throttle message, late pages and the sale history a moment to show up.
                    await WaitFor(() => GameUi.ShowsText("ItemSearchResult", GameText.Throttle) ||
                                        capture.Snapshot().Offers.Count > 0 || capture.HasHistory, ct, 1500);
                    if (capture.HasHistory && capture.Snapshot().Offers.Count == 0)
                        await WaitFor(() => capture.Snapshot().Offers.Count > 0, ct, 400); // pages can trail the history
                    if (GameUi.ShowsText("ItemSearchResult", GameText.Throttle)) throttled = true;
                    else
                    {
                        snap = capture.Snapshot();
                        if (snap.Offers.Count == 0)
                        {
                            // An empty page has no item ID, so it may be a throttle or leftover reply.
                            // Only believe "nobody sells this" once that many requests in a row said so (Settings → Runs).
                            // (Items you've marked as having no other sellers skip this: empty is the expected answer.)
                            // It used to ask up to four times, and never believed it at all for an item with no
                            // sale history, so being the only seller meant a long wait and then nothing listed.
                            if (!acceptEmpty && ++empties < needed) suspicious = true;
                        }
                    }
                }

                if (!throttled && !suspicious)
                {
                    capture.Disarm();
                    GameUi.CloseItemSearch();
                    await WaitFor(() => !GameUi.IsOpen("ItemSearchResult"), ct);
                    await Act(ct);
                    // Back down quickly, but not below where the server last threw us out (that floor eases off
                    // slowly, so it's tried again now and then).
                    throttleFloor = Math.Max(0, throttleFloor - 15);
                    marketGap = Math.Max(Math.Max(cfg.MarketRequestGapMs, throttleFloor), marketGap - 400);
                    return snap;
                }
            }

            capture.Disarm();
            GameUi.CloseItemSearch();
            // Remember how close together was too close: later checks stay a bit above it, instead of creeping back
            // down until the next throttle (each one costs a wasted request and a long wait).
            if (throttled)
            {
                throttleFloor = Math.Min(MaxThrottleFloor, Math.Max(throttleFloor, gapUsed + 300));
                // Remembered for next time, so a run after a restart doesn't have to find the limit again.
                cfg.LearnedGapMs = throttleFloor;
                cfg.Save();
            }
            // Nothing at all came back (no listings, no "please wait"): after a hundred or so checks the server stops
            // answering for 20 to 30 seconds. Asking again straight away fails again, and so does the next item, and
            // the one after (six in a row once). So the pace stays as it is and the run sits it out.
            bool nothing = !throttled && !got;
            marketGap = throttled ? Math.Min(6000, Math.Max(marketGap * 2, 1500))
                      : nothing ? Math.Max(marketGap, 1500) // silent: re-ask after a calmer gap
                      : marketGap;                          // an empty page: re-ask at the usual pace
            Services.Log.Warning($"{(throttled ? "Throttled" : got ? (capture.HasHistory ? "Empty listings, asking again" : "Empty listings and no sale history, asking again") : "No market data")} (attempt {attempt + 1}); gap now {marketGap}ms");
            await WaitFor(() => !GameUi.IsOpen("ItemSearchResult") && GameUi.IsReady("RetainerSell"), ct);
            if (!nothing) { silent = 0; continue; }
            if (++silent >= 3) break;
            int rest = silent == 1 ? 10 : 15;
            var was = Status;
            Status = $"{was} · the server has stopped answering price checks, trying again in {rest}s";
            await WaitFor(() => false, ct, rest * 1000);
            Status = was;
        }
        return null;
    }
}
