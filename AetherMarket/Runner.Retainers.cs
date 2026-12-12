using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>A retainer's menu: opening and closing it, sale history, gil and ventures.</summary>
public sealed partial class Runner
{
    // ---------------- retainer open / close ----------------

    /// <summary>The retainer's main menu (the one with "Sell items on the market") is up.</summary>
    private bool AtRetainerMenu() => GameUi.SelectStringHas(GameText.Sell) || GameUi.SelectStringHas(GameText.Quit) && !GameUi.SelectStringHas(GameText.QuickVenture);

    /// <summary>Picks the retainer on the bell list and waits for its main menu.</summary>
    private async Task<bool> OpenRetainerMenu(RetainerInfo r, CancellationToken ct)
    {
        GameUi.SelectRetainer(r.ListIndex);
        if (!await WaitWithTalk(AtRetainerMenu, ct)) return false;
        await Act(ct);
        return GameUi.ActiveRetainer()?.Id == r.Id;
    }

    private async Task<bool> OpenSellList(RetainerInfo r, CancellationToken ct)
    {
        if (!GameUi.SelectStringContaining(GameText.Sell)) return false;
        if (!await WaitFor(() => GameUi.IsReady("RetainerSellList"), ct)) return false;
        await Act(ct);
        if (GameUi.SellListOrder() == null)
            UiTrace.Click("sell list order unreadable (opening rows to find items): " +
                          string.Join(" ; ", GameUi.DumpAtkValues("RetainerSellList", 40)));
        return GameUi.ActiveRetainer()?.Id == r.Id;
    }

    /// <summary>From the retainer menu back to the bell list.</summary>
    private async Task QuitRetainer(CancellationToken ct)
    {
        GameUi.SelectStringContaining(GameText.Quit);
        await WaitWithTalk(() => GameUi.IsReady("RetainerList"), ct);
        await Act(ct);
    }

    // ---------------- sale history ----------------

    // Logged the window's rows once per session, so a layout we don't read right can be fixed from the log.
    private bool historyDumped;
    // The last retainer's rows as read (to spot the window still showing them), and the window's values traced once.
    private string lastRetainerHistory = "";
    private bool historyValuesTraced;

    /// <summary>
    /// At the retainer's menu: opens Sale History, reads its rows into the sales ledger, closes it. Ends back
    /// at the retainer's menu; false if it didn't get there cleanly.
    /// </summary>
    private async Task<bool> DoSaleHistory(RetainerInfo r, CancellationToken ct)
    {
        if (!GameUi.SelectStringContaining(GameText.SaleHistory))
        {
            Services.Log.Warning($"{r.Name}: no \"{GameText.Show(GameText.SaleHistory)}\" in the retainer menu");
            return AtRetainerMenu();
        }
        string? addon = null;
        if (!await WaitWithTalk(() => (addon = GameUi.SaleHistoryAddon(GameText.Buyer, GameText.DateTimeHeader)) != null, ct))
        {
            Services.Log.Warning($"{r.Name}: the sale history window didn't open");
            return false;
        }

        // A name the window cut short can fit several items: the ones on this retainer first, then one this retainer
        // sold before. One listed elsewhere can't have sold from here, so it's never the guess.
        // Nothing left: the row is skipped rather than guessed.
        var here = cfg.Listings.TryGetValue(r.Id, out var hl) ? hl.Select(l => l.ItemId).ToHashSet() : new HashSet<uint>();
        var elsewhere = cfg.Listings.Where(kv => kv.Key != r.Id).SelectMany(kv => kv.Value).Select(l => l.ItemId).ToHashSet();
        var soldHere = Sales.All.Where(s => s.Retainer == r.Name).Select(s => s.ItemId).ToHashSet();
        int Prefer(uint id) => here.Contains(id) ? 3 : !elsewhere.Contains(id) && soldHere.Contains(id) ? 1 : 0;

        // The window is reused: right after it opens it can still show the last retainer's rows until this one's
        // arrive from the server. Read once it shows this retainer's name and the rows have stopped changing.
        // The window can also open showing the previous retainer's rows (with this one's name) until the server's
        // answer lands: those looked steady, were read as this retainer's, and its real sales waited for the next
        // run. So rows identical to the last retainer's aren't taken until well after it opens.
        var rows = new List<SaleHistoryRow>();
        string debug = "", lastDebug = "";
        var sw = Stopwatch.StartNew();
        int same = 0;
        await WaitFor(() => GameUi.ShowsText(addon!, r.Name), ct, 3000);
        while (sw.ElapsedMilliseconds < 6000)
        {
            await Services.Framework.DelayTicks(15, ct);
            var now = GameUi.ReadSaleHistory(addon!, Prefer, out debug);
            bool leftover = debug.Length > 0 && debug == lastRetainerHistory && sw.ElapsedMilliseconds < 3500;
            if (now.Count > 0 && debug == lastDebug && sw.ElapsedMilliseconds >= 1500 && !leftover) { if (++same >= 2) { rows = now; break; } }
            else same = 0;
            lastDebug = debug;
            rows = now;
        }
        if (rows.Count > 0) lastRetainerHistory = debug;
        UiTrace.Click($"history: {rows.Count} row(s) after {sw.ElapsedMilliseconds} ms" +
                      (rows.Count > 0 ? $", newest {rows.Max(x => x.At):g}, oldest {rows.Min(x => x.At):g}" : ""));
        if (!historyValuesTraced)
        {
            historyValuesTraced = true;
            UiTrace.Click($"history window values: {string.Join(" ; ", GameUi.DumpAtkValues(addon!, 160))}");
        }
        if (!historyDumped || rows.Count == 0)
        {
            historyDumped = true;
            Services.Log.Information($"{r.Name}: sale history ({addon}) read {rows.Count} row(s):\n{debug}");
        }
        else Services.Log.Debug($"{r.Name}: sale history read {rows.Count} row(s):\n{debug}");
        int added = rows.Count > 0 ? Sales.RecordHistory(r.Name, rows) : 0;
        CurrentRun?.SaleHistory.Add(new HistoryCheck
        {
            Retainer = r.Name, Rows = rows.Count, NewSales = added, Time = DateTime.Now,
            Items = rows.OrderByDescending(x => x.At).Select(x => x.Quantity > 1 ? $"{x.Name} ×{x.Quantity}" : x.Name).Take(4).ToList(),
        });
        historyRetainers++;
        historySales += added;

        GameUi.CloseAddon(addon!);
        if (!await WaitWithTalk(AtRetainerMenu, ct)) return false;
        await Act(ct);
        return true;
    }

    // ---------------- gil ----------------

    private long gilWithdrawn;

    /// <summary>
    /// At the retainer's menu: takes all the retainer's gil (Entrust or withdraw gil → full amount → Proceed).
    /// The window opens in withdraw mode; it only proceeds if the amount matches what the retainer holds, and
    /// checks your own gil went up by it. Ends back at the retainer's menu; false if it didn't get there cleanly.
    /// </summary>
    private async Task<bool> WithdrawGil(RetainerInfo r, CancellationToken ct)
    {
        // The menu's own figure is live; the retainer list's (ActiveRetainerGil) is from when the bell was opened, so
        // gil from sales since then didn't count and the retainer was skipped until the next run.
        var menuGil = GameUi.MenuRetainerGil(GameText.WithdrawGil);
        uint listed = GameUi.ActiveRetainerGil();
        UiTrace.Click($"gil: menu says {menuGil?.ToString("N0") ?? "?"}, retainer list says {listed:N0}");
        if (menuGil == 0 || (menuGil == null && listed == 0)) return true;
        if (!GameUi.SelectStringContaining(GameText.WithdrawGil))
        {
            Services.Log.Warning($"{r.Name}: no \"{GameText.Show(GameText.WithdrawGil)}\" in the retainer menu");
            return AtRetainerMenu();
        }
        if (!await WaitWithTalk(() => GameUi.ReadBank() != null, ct))
        {
            Services.Log.Warning($"{r.Name}: the gil window didn't open");
            return false;
        }
        await Act(ct);
        int before = GameUi.PlayerGil();
        var bank = GameUi.ReadBank();
        // The window's own count of the retainer's gil should match what the menu said; if not, it's not the window
        // (or mode) we expect, so leave it alone. (Without the menu's figure, the window's own count is used.)
        uint held = (uint)(menuGil ?? bank?.RetainerGil ?? 0);
        if (bank is not { } b || b.RetainerGil != (int)held || held == 0)
        {
            Services.Log.Warning($"{r.Name}: gil window shows {bank?.RetainerGil.ToString() ?? "?"}, menu said {menuGil?.ToString() ?? "?"}: not withdrawing");
            UiTrace.Click($"gil: not withdrawing (window {bank?.RetainerGil.ToString() ?? "?"}, menu {menuGil?.ToString() ?? "?"})");
            GameUi.BankCancel();
        }
        else
        {
            long room = 999_999_999L - before;
            uint amount = (uint)Math.Min(held, Math.Max(0, room));
            if (amount == 0) { Services.Log.Warning($"{r.Name}: you're at the gil cap, not withdrawing"); GameUi.BankCancel(); }
            else
            {
                GameUi.SetBankAmount(amount);
                await WaitFor(() => GameUi.ReadBank() is { Amount: var a, CanProceed: true } && a == (int)amount, ct, 2000);
                if (GameUi.ReadBank() is { Amount: var typed, CanProceed: true } && typed == (int)amount)
                {
                    GameUi.BankProceed();
                    if (await WaitFor(() => GameUi.PlayerGil() >= before + (int)amount, ct, 4000))
                    {
                        gilWithdrawn += amount;
                        CurrentRun?.Gil.Add(new GilEntry { Retainer = r.Name, Amount = amount, Time = DateTime.Now });
                        Services.Log.Information($"{r.Name}: withdrew {amount:N0} gil");
                        UiTrace.Click($"gil: withdrew {amount:N0}");
                    }
                    else Services.Log.Warning($"{r.Name}: withdrew? your gil went {before:N0} → {GameUi.PlayerGil():N0} (expected +{amount:N0})");
                }
                else { Services.Log.Warning($"{r.Name}: couldn't set the gil amount, not withdrawing"); GameUi.BankCancel(); }
            }
        }
        if (GameUi.IsOpen("Bank")) { await Act(ct); GameUi.BankCancel(); }
        if (!await WaitWithTalk(AtRetainerMenu, ct)) return false;
        await Act(ct);
        return true;
    }

    // ---------------- ventures ----------------

    /// <summary>
    /// At the retainer's menu: collect a finished venture and send the retainer on the one you chose for it, or a
    /// Quick Exploration (or just send an idle retainer out). Ends back at the retainer's menu. Returns false if it
    /// didn't get there cleanly.
    /// </summary>
    private async Task<bool> DoVenture(RetainerInfo r, CancellationToken ct)
    {
        bool collected = false;
        uint want = ChosenVenture(r);
        if (r.VentureReady)
        {
            if (!GameUi.SelectStringContaining(GameText.VentureReport)) return VentureNote(r, false, "Couldn't find \"View venture report\" in the menu");
            if (!await WaitWithTalk(() => GameUi.IsReady("RetainerTaskResult"), ct)) return VentureNote(r, false, "The venture report didn't open");
            await Act(ct);

            if (want == 0 ? GameUi.IsQuickVenture(r.VentureId) : r.VentureId == want)
            {
                // The same venture again: Reassign is the short way.
                GameUi.ClickVentureReassign();
                if (!await WaitWithTalk(() => GameUi.IsReady("RetainerTaskAsk"), ct))
                    return VentureNote(r, false, "Collected, but the reassign window didn't open");
                await Act(ct);
                return await AssignAndBack(r, ct, collected: true, want);
            }

            // A different venture last time: collect, then pick the new one ourselves.
            GameUi.ClickVentureComplete();
            collected = true;
            if (!await WaitWithTalk(AtRetainerMenu, ct)) return VentureNote(r, false, "Collected, but didn't get back to the menu");
            await Act(ct);
        }

        if (!GameUi.SelectStringContaining(GameText.AssignVenture))
            return VentureNote(r, collected, collected ? "Collected; couldn't find \"Assign venture\"" : "Couldn't find \"Assign venture\" in the menu");
        if (!await WaitWithTalk(() => GameUi.SelectStringHas(GameText.QuickVenture), ct))
            return VentureNote(r, false, "The venture list didn't show Quick Exploration");
        await Act(ct);
        if (want != 0)
        {
            if (await PickVenture(want, ct) is { } problem) return VentureNote(r, false, $"{(collected ? "Collected, but not sent out" : "Not sent out")}: {problem}");
        }
        else
        {
            GameUi.SelectStringContaining(GameText.QuickVenture);
            if (!await WaitWithTalk(() => GameUi.IsReady("RetainerTaskAsk"), ct))
                return VentureNote(r, false, "The venture confirmation didn't open");
        }
        await Act(ct);
        return await AssignAndBack(r, ct, collected, want);
    }

    /// <summary>The venture you chose for this retainer. 0 (Quick Exploration) without one, or when its class or level no longer fits.</summary>
    private uint ChosenVenture(RetainerInfo r)
    {
        if (!cfg.RetainerVentures.TryGetValue(r.Id, out var id) || GameUi.PickedVenture(id) is not { } v) return 0;
        if (!cfg.RetainerStats.TryGetValue(r.Id, out var s)) return id;
        var kind = s.ClassJob switch { 16 => Profit.RetainerKind.Miner, 17 => Profit.RetainerKind.Botanist, 18 => Profit.RetainerKind.Fisher, _ => Profit.RetainerKind.Combat };
        if (kind == v.Kind && s.Level >= v.Level) return id;
        Services.Log.Warning($"{r.Name} can't go for {GameUi.VentureName(id)} any more (its class or level doesn't fit): Quick Exploration instead");
        return 0;
    }

    /// <summary>From the venture menu to the confirmation for one chosen venture. Null when it's up, else what went wrong.</summary>
    private async Task<string?> PickVenture(uint id, CancellationToken ct)
    {
        if (GameUi.PickedVenture(id) is not { } v) return "that venture doesn't exist any more";
        string name = GameUi.VentureName(id), menu = GameText.PickVenture(v.Kind);
        if (!GameUi.SelectStringContaining(menu)) return $"no \"{GameText.Show(menu)}\" in the venture menu";
        if (!await WaitWithTalk(() => GameUi.IsReady("RetainerTaskSupply"), ct)) return "the venture list didn't open";
        await Act(ct);
        // It opens on one level range, so the right one may need opening first. A click can land while it's still filling.
        for (int attempt = 0; attempt < 3 && GameUi.VentureRow(id) < 0; attempt++)
        {
            GameUi.ClickVentureRange(v.Level);
            await WaitFor(() => GameUi.VentureRow(id) >= 0, ct, 2000);
        }
        if (GameUi.VentureRow(id) < 0)
        {
            Services.Log.Warning($"Venture {id} (level {v.Level}) not found in the list: {GameUi.DescribeVentureList()}");
            return $"{name} isn't in the venture list";
        }
        await Act(ct);
        GameUi.ClickVentureRow(GameUi.VentureRow(id));
        if (!await WaitWithTalk(() => GameUi.IsReady("RetainerTaskAsk"), ct)) return $"the confirmation for {name} didn't open";
        // Never pay for another one by mistake.
        return await WaitFor(() => GameUi.AsksFor(id), ct, 1500) ? null : $"the confirmation wasn't for {name}";
    }

    /// <summary>Clicks Assign on the confirmation and waits to be back on the retainer menu.</summary>
    private async Task<bool> AssignAndBack(RetainerInfo r, CancellationToken ct, bool collected, uint venture)
    {
        string name = GameUi.VentureName(venture);
        GameUi.ClickVentureAssign();
        // If Assign is greyed out (not enough venture tokens) the window just stays open.
        if (!await WaitFor(() => !GameUi.IsOpen("RetainerTaskAsk"), ct, 2000))
        {
            GameUi.ClickVentureReturn();
            return VentureNote(r, false, (collected ? "Collected, but couldn't" : "Couldn't") + $" assign {name} (out of venture tokens{(venture == 0 ? "" : ", or its gear isn't good enough")}?)");
        }
        if (!await WaitWithTalk(AtRetainerMenu, ct)) return VentureNote(r, false, "Assigned, but didn't get back to the menu");
        await Act(ct);
        venturesDone++;
        return VentureNote(r, true, (collected ? "Collected, sent " : "Sent ") + (venture == 0 ? "on Quick Exploration" : $"for {name}"));
    }

    private bool VentureNote(RetainerInfo r, bool ok, string text)
    {
        CurrentRun?.Ventures.Add(new VentureEntry { Retainer = r.Name, Ok = ok, Result = text, Time = DateTime.Now });
        if (!ok) Services.Log.Warning($"Venture on {r.Name}: {text}");
        return ok;
    }

    /// <summary>After a venture hiccup: close venture windows and get back to this retainer's menu.</summary>
    private async Task<bool> BackToRetainerMenu(RetainerInfo r, CancellationToken ct)
    {
        await CloseVentureList(ct);
        if (GameUi.IsReady("RetainerTaskResult")) GameUi.ClickVentureComplete();
        if (GameUi.SelectStringHas(GameText.QuickVenture)) GameUi.CloseAddon("SelectString"); // venture list
        await WaitWithTalk(() => AtRetainerMenu() || GameUi.IsReady("RetainerList"), ct);
        await Act(ct);
        if (AtRetainerMenu()) return true;
        if (GameUi.IsReady("RetainerList")) return await OpenRetainerMenu(r, ct);
        return false;
    }

    /// <summary>Backs out of the venture confirmation, and the list behind it when one was being picked.</summary>
    private async Task CloseVentureList(CancellationToken ct)
    {
        if (GameUi.ClickVentureReturn()) await WaitFor(() => !GameUi.IsOpen("RetainerTaskAsk"), ct, 1500);
        if (!GameUi.IsOpen("RetainerTaskSupply")) return;
        GameUi.CloseAddon("RetainerTaskSupply");
        await WaitFor(() => !GameUi.IsOpen("RetainerTaskSupply"), ct, 2000);
    }

    private async Task CloseRetainer(CancellationToken ct)
    {
        GameUi.CloseSellList();
        await WaitWithTalk(() => GameUi.IsReady("SelectString"), ct);
        await Act(ct);
        GameUi.SelectStringContaining(GameText.Quit);
        await WaitWithTalk(() => GameUi.IsReady("RetainerList"), ct);
        await Act(ct);
    }

    /// <summary>At a summoning bell: its list, or inside one of the retainers (a run can start either way).</summary>
    public static bool AtBell =>
        Services.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell] ||
        GameUi.IsReady("RetainerList") || GameUi.IsReady("RetainerSellList");

    /// <summary>A retainer is open: its sell list, its menu, or a price window on it.</summary>
    private bool InsideRetainer() =>
        GameUi.IsOpen("RetainerSellList") || GameUi.IsOpen("RetainerSell") || AtRetainerMenu();

    /// <summary>The sell list that's open is the only retainer this run needs (so no need to leave it).</summary>
    private bool OpenSellListServesRun()
    {
        if (!DoMarket || DoVentures || !GameUi.IsReady("RetainerSellList") || GameUi.IsOpen("RetainerSell")) return false;
        var act = GameUi.ActiveRetainer();
        if (act == null) return false;
        if (OnlyRetainer is ulong want) return act.Value.Id == want;
        if (Targets != null) return Targets.Keys.All(k => string.Equals(k, act.Value.Name, StringComparison.OrdinalIgnoreCase));
        return true; // "Run" with one sell list open has always meant just that retainer
    }

    /// <summary>Closes whatever is open on the current retainer and gets back to the bell's list.</summary>
    private async Task<bool> BackOutToBell(CancellationToken ct)
    {
        GameUi.CloseTransient();
        await WaitFor(() => !GameUi.IsOpen("RetainerSell") && !GameUi.IsOpen("ContextMenu") && !GameUi.IsOpen("ItemSearchResult"), ct, 3000);
        await Act(ct);
        await RecoverToBell(ct);
        await Act(ct);
        return GameUi.IsReady("RetainerList");
    }

    private async Task RecoverToBell(CancellationToken ct)
    {
        GameUi.CloseTransient();
        if (GameUi.IsOpen("RetainerSellList")) GameUi.CloseSellList();
        await CloseVentureList(ct);
        if (GameUi.SelectStringHas(GameText.QuickVenture)) GameUi.CloseAddon("SelectString");
        await WaitWithTalk(() => GameUi.IsReady("SelectString") || GameUi.IsReady("RetainerList"), ct);
        if (GameUi.IsReady("SelectString"))
        {
            GameUi.SelectStringContaining(GameText.Quit);
            await WaitWithTalk(() => GameUi.IsReady("RetainerList"), ct);
        }
    }

    private async Task CloseSellWindow(CancellationToken ct)
    {
        GameUi.CancelSellWindow();
        await WaitFor(() => !GameUi.IsOpen("RetainerSell"), ct);
        await Act(ct);
    }

    private async Task FailSlot(RetainerSection sec, int slot, string why)
    {
        GameUi.CloseTransient();
        var row = slot < sec.Rows.Count ? sec.Rows[slot] : null;
        Services.Log.Warning($"{sec.Name} slot {slot + 1}: {why} (saved row: {row?.Name ?? "none"}, " +
                             $"game lists {GameUi.RetainerMarketItems()?.Count.ToString() ?? "?"} item(s))");
        if (row != null && row.State == RowState.Checking)
        {
            row.TouchedThisRun = true;
            Finish(sec, row, RowState.Error, why, checkedMarket: false);
        }
        await Task.CompletedTask;
    }
}
