using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>
/// Walks the retainers with event-driven waits: each step continues the frame
/// the next window is ready, rather than sleeping a fixed amount.
/// </summary>
public sealed partial class Runner : IDisposable
{
    private readonly Configuration cfg;
    private readonly MarketCapture capture;
    private readonly Store store;
    public Board Board { get; } = new();
    public Store Store => store;
    /// <summary>The history record being written while a run is going.</summary>
    public RunRecord? CurrentRun { get; private set; }

    private CancellationTokenSource? cts;
    private readonly Stopwatch sinceMarketRequest = new();
    private int marketGap;
    /// <summary>Just above the gap the server last throttled at; kept between runs, eases off slowly.</summary>
    private int throttleFloor;
    /// <summary>
    /// The server throttles now and then at any pace between 1.7 and 2.5 seconds, so going slower than this buys
    /// nothing: it only makes every check slower.
    /// </summary>
    private const int MaxThrottleFloor = 2200;
    private int repricesThisRun;
    private int venturesDone;

    /// <summary>
    /// Market data already fetched this run, by item ID. A second stack of the same item (same or
    /// another retainer) reuses it instead of asking again: asking twice in a row for the same item
    /// let late pages from the first request leak into the second, which then missed the cheapest listings.
    /// </summary>
    private readonly Dictionary<uint, (DateTime At, List<SeenOffer> Offers, List<SeenSale> Sales, bool Uni)> runMarketCache = new();
    /// <summary>
    /// How long an item's listings stand in for asking again. The server only answers a price check every two to
    /// three seconds however they're paced, so a run is as quick as the number of questions it has to ask.
    /// </summary>
    private double ReuseMarketSeconds => Math.Max(180, cfg.SkipFreshMinutes * 60);
    /// <summary>Listings settled this run from what was seen before it started, without asking the server.</summary>
    private int notAskedAgain;
    // Reading listings from the game's market data instead of opening each price window: only once a price window
    // has matched that data this run, and never again this run if one didn't.
    private bool peekMatched, peekBroken;

    /// <summary>Items flagged earlier in this run: a later stack of the same item doesn't clear the flag.</summary>
    private readonly HashSet<string> flaggedThisRun = new();
    /// <summary>Approvals used this run, so every stack of the approved item gets the same OK (not just the first).</summary>
    private readonly Dictionary<string, int> approvedThisRun = new();

    public bool Running { get; private set; }
    public bool Paused { get; set; }
    public string Status { get; private set; } = "Idle. Press Run (it walks to a summoning bell if you're not at one).";
    public Stopwatch Elapsed { get; } = new();

    public Runner(Configuration cfg, MarketCapture capture, Store store)
    {
        this.cfg = cfg;
        this.capture = capture;
        this.store = store;
        throttleFloor = Math.Clamp(cfg.LearnedGapMs, 0, MaxThrottleFloor);
        cfg.Approved += OnApproved;
    }

    public void Dispose()
    {
        cfg.Approved -= OnApproved;
        Stop();
    }

    // ---------------- approvals given during a run ----------------

    /// <summary>
    /// Items approved while a run is going: retainer name → (match key → item key). The retainer
    /// being worked on picks its own up at the end of its list; the rest get a short pass at the end of the run.
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, string>> pendingRechecks = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Retainers that joined the run through a queued re-check (so they count as part of it).</summary>
    private readonly HashSet<string> joinedRetainers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many approved items are waiting for their re-check in this run.</summary>
    public int PendingRecheckCount { get { lock (pendingRechecks) return pendingRechecks.Values.Sum(d => d.Count); } }

    /// <summary>True if this item is queued for a re-check later in the run.</summary>
    public bool IsRecheckQueued(string retainer, string name, bool hq)
    {
        lock (pendingRechecks)
            return pendingRechecks.TryGetValue(retainer, out var d) && d.ContainsKey(MatchKey(name, hq));
    }

    /// <summary>Approved during a run: check it next, so you see the result right away.</summary>
    private void OnApproved(Approval a) => Prioritize(a.Retainer, a.Name, a.ItemId, a.IsHq);

    // ---------------- "check next": jump the queue ----------------

    /// <summary>Items to check before anything else, in the order asked (retainer, name, hq, itemId).</summary>
    private readonly List<(string Retainer, string Name, bool Hq, uint ItemId)> priority = new();
    /// <summary>The bell's retainers for this run (null when started from one open sell list).</summary>
    private List<RetainerInfo>? bellRetainers;
    private HashSet<ulong> mineIds = new();
    /// <summary>A detour couldn't get back to the retainer it left (we're at the bell instead).</summary>
    private bool lostRetainer;
    /// <summary>Items that already got their automatic retry after an error this run ("retainer|matchKey").</summary>
    private readonly HashSet<string> errorRetried = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Check this item next, then carry on where the run was. On another retainer that means a short
    /// detour there and back. Not running: starts a run for just this item.
    /// </summary>
    public string CheckNext(string retainer, string name, uint itemId, bool hq)
    {
        if (!Running || !DoMarket)
        {
            Start(targets: new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
                           { [retainer] = new() { MatchKey(name, hq) } });
            return "checking now";
        }
        Prioritize(retainer, name, itemId, hq);
        return "checking next";
    }

    /// <summary>Puts an item at the front of this run's queue (false when no market run is going).</summary>
    private bool Prioritize(string retainer, string name, uint itemId, bool hq)
    {
        if (!Running || !DoMarket || string.IsNullOrEmpty(retainer)) return false;
        lock (priority)
        {
            if (!priority.Exists(p => p.Name == name && p.Hq == hq && string.Equals(p.Retainer, retainer, StringComparison.OrdinalIgnoreCase)))
                priority.Add((retainer, name, hq, itemId));
        }
        return true;
    }

    public bool IsCheckNextQueued(string retainer, string name, bool hq)
    {
        lock (priority)
            return priority.Exists(p => p.Name == name && p.Hq == hq && string.Equals(p.Retainer, retainer, StringComparison.OrdinalIgnoreCase));
    }

    private (string Retainer, string Name, bool Hq, uint ItemId)? TakePriority()
    {
        lock (priority)
        {
            if (priority.Count == 0) return null;
            var p = priority[0];
            priority.RemoveAt(0);
            return p;
        }
    }

    /// <summary>
    /// Between two slots: handle "check next" items. Same retainer: check it right here. Another retainer
    /// (bell runs only): close this one, check it there, come back and reopen this sell list.
    /// Returns false if it couldn't get back to this retainer's sell list.
    /// </summary>
    private async Task<bool> HandlePriority(RetainerSection sec, int count, CancellationToken ct, string prefix)
    {
        while (TakePriority() is { } p)
        {
            ct.ThrowIfCancellationRequested();
            var want = new HashSet<string> { MatchKey(p.Name, p.Hq) };
            if (string.Equals(p.Retainer, sec.Name, StringComparison.OrdinalIgnoreCase))
            {
                flaggedThisRun.Remove(Configuration.Key(p.ItemId, p.Hq));
                await ScanSlots(sec, count, mineIds, ct, prefix, want, "checking next");
                continue;
            }

            var here = bellRetainers?.FirstOrDefault(r => r.Id == sec.Id);
            var there = bellRetainers?.FirstOrDefault(r => string.Equals(r.Name, p.Retainer, StringComparison.OrdinalIgnoreCase));
            if (here == null || there == null || there.Value.Id == 0 || here.Value.Id == 0 || !there.Value.Available)
            {
                QueueRecheck(p.Retainer, p.Name, p.ItemId, p.Hq); // can't detour from here: check it at the end instead
                continue;
            }

            // Detour: this retainer → bell → the other retainer → back.
            var other = there.Value;
            Status = $"Check next · {other.Name} · opening";
            await CloseRetainer(ct);
            if (await OpenRetainerMenu(other, ct) && await OpenSellList(other, ct))
            {
                joinedRetainers.Add(other.Name);
                var osec = Board.Section(other.Id, other.Name);
                var ocount = GameUi.ActiveRetainer()?.MarketCount ?? other.MarketCount;
                var prevState = osec.State;
                Board.SetActive(osec, ocount);
                flaggedThisRun.Remove(Configuration.Key(p.ItemId, p.Hq));
                await ScanSlots(osec, ocount, mineIds, ct, "Check next · ", want, "checking next");
                Board.CompleteSection(osec, cfg, false, GameUi.OpenSellListItems());
                if (prevState == SectionState.Waiting) lock (Board.Lock) osec.State = SectionState.Waiting; // its turn is still to come
                await CloseRetainer(ct);
            }
            else
            {
                QueueRecheck(p.Retainer, p.Name, p.ItemId, p.Hq);
                await RecoverToBell(ct);
            }

            Status = $"{prefix}{sec.Name} · going back";
            if (!await OpenRetainerMenu(here.Value, ct) || !await OpenSellList(here.Value, ct))
            {
                await RecoverToBell(ct);
                return false;
            }
            Board.SetActive(sec, count);
        }
        return true;
    }

    private bool QueueRecheck(string retainer, string name, uint itemId, bool hq)
    {
        if (!Running || !DoMarket || string.IsNullOrEmpty(retainer)) return false;
        lock (pendingRechecks)
        {
            if (!pendingRechecks.TryGetValue(retainer, out var d)) pendingRechecks[retainer] = d = new();
            d[MatchKey(name, hq)] = Configuration.Key(itemId, hq);
        }
        return true;
    }

    /// <summary>
    /// Item keys whose next check may reuse the saved listings instead of asking the market again
    /// (a flag you settled by ignoring a listing: the market was just looked at).
    /// </summary>
    private readonly HashSet<string> useSavedMarket = new();
    private const int SavedMarketMinutes = 15;

    /// <summary>
    /// A flag was settled and the price should change. During a run it's queued like an approval;
    /// otherwise, at the bell (or that retainer's sell list), a quick run applies just that item.
    /// Either way it uses the listings already saved, with no new market request.
    /// Returns what happens, for the status line.
    /// </summary>
    public string ApplySettled(string retainer, string name, uint itemId, bool hq)
    {
        var key = Configuration.Key(itemId, hq);
        lock (useSavedMarket) useSavedMarket.Add(key);
        if (Running)
            return Prioritize(retainer, name, itemId, hq) ? "checking next" : "applies on the next run";
        bool sellListOpen = GameUi.IsReady("RetainerSellList") &&
                            string.Equals(GameUi.ActiveRetainer()?.Name, retainer, StringComparison.OrdinalIgnoreCase);
        if (sellListOpen || GameUi.IsReady("RetainerList"))
        {
            Start(targets: new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
                           { [retainer] = new() { MatchKey(name, hq) } });
            return "applying now";
        }
        return "applies on the next run";
    }

    /// <summary>Takes the queued items for one retainer (null if none) and lets their flags clear again.</summary>
    private HashSet<string>? TakeRechecks(string retainer)
    {
        Dictionary<string, string>? d;
        lock (pendingRechecks)
        {
            if (!pendingRechecks.Remove(retainer, out d) || d.Count == 0) return null;
        }
        foreach (var itemKey in d.Values) flaggedThisRun.Remove(itemKey);
        return d.Keys.ToHashSet();
    }

    private List<string> RecheckRetainers()
    {
        lock (pendingRechecks) return pendingRechecks.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).ToList();
    }

    // ---------------- control ----------------

    /// <summary>Retainer this run is limited to, or null for all of them.</summary>
    public ulong? OnlyRetainer { get; private set; }

    /// <summary>
    /// When set, the run only re-checks these items: retainer name → item match keys (see MatchKey).
    /// Retainers not in it are skipped, and on the ones in it only the matching items get a price check.
    /// </summary>
    public Dictionary<string, HashSet<string>>? Targets { get; private set; }

    public static string MatchKey(string name, bool hq) => $"{ItemLookup.Clean(name).ToLowerInvariant()}|{(hq ? 1 : 0)}";

    /// <summary>This run reprices listings.</summary>
    public bool DoMarket { get; private set; } = true;
    /// <summary>This run collects finished ventures and sends retainers on a Quick Exploration.</summary>
    public bool DoVentures { get; private set; }
    /// <summary>This run opens each retainer's Sale History and records its sales.</summary>
    public bool DoHistory { get; private set; }
    /// <summary>This run also lists new lots, returns stale listings and vendors junk (your Sell rules).</summary>
    public bool DoSell { get; private set; }
    /// <summary>Skips retainers with nothing undercut, nothing to list and no venture due.</summary>
    public bool OnlyNeeded { get; private set; }
    /// <summary>Only reads each sell list (to fill the Listings page); changes nothing.</summary>
    public bool ReadOnly { get; private set; }
    private int historyRetainers, historySales;

    /// <summary>True if the section is part of the run that's going (or the last one).</summary>
    public bool InRun(RetainerSection s) =>
        DoMarket && (joinedRetainers.Contains(s.Name) ||
                     ((OnlyRetainer == null || s.Id == OnlyRetainer) && (Targets == null || Targets.ContainsKey(s.Name))));

    /// <summary>
    /// Runs every retainer, just one, or (with targets) just specific items.
    /// ventures: also handle ventures at each stop. market=false: ventures only.
    /// historyOnly: just read every retainer's Sale History (no repricing, no ventures).
    /// history: read Sale History at each stop too, whatever the setting for full runs says.
    /// sell: also list and vendor what your Sell rules pick, after repricing (see Runner.Selling).
    /// </summary>
    public void Start(ulong? onlyRetainer = null, Dictionary<string, HashSet<string>>? targets = null,
                      bool ventures = false, bool market = true, bool historyOnly = false, bool history = false, bool? sell = null,
                      bool onlyNeeded = false, bool readOnly = false)
    {
        if (Running) return;
        if (Errands.Active)
        {
            Status = "An errand is going (a GC purchase or a map listing). Stop it first or wait for it to finish.";
            return;
        }
        if (WhyNotStart() is { } why)
        {
            Status = why;
            Services.Chat.Print($"[AetherMarket] Start refused: {why}");
            return;
        }
        if (targets != null && targets.Count == 0)
        {
            Status = "Nothing to re-check.";
            return;
        }
        OnlyRetainer = onlyRetainer;
        Targets = targets;
        DoVentures = ventures && !historyOnly;
        DoMarket = market && !historyOnly;
        // Full runs check it when that setting is on; re-checks of a few items never do.
        DoHistory = !readOnly && (historyOnly || history || (DoMarket && cfg.CheckSaleHistory && targets == null));
        DoSell = !readOnly && !historyOnly && targets == null && (sell ?? (market && SellPlan.Any(cfg)));
        OnlyNeeded = onlyNeeded && targets == null && onlyRetainer == null;
        ReadOnly = readOnly;
        BeginSelling();
        venturesDone = 0;
        retainersVisited = 0;
        finishedCleanly = false;
        historyRetainers = historySales = 0;
        gilWithdrawn = 0;
        runMarketCache.Clear();
        notAskedAgain = 0;
        peekMatched = peekBroken = false;
        flaggedThisRun.Clear();
        approvedThisRun.Clear();
        joinedRetainers.Clear();
        errorRetried.Clear();
        lostRetainer = false;
        bellRetainers = null;
        lock (pendingRechecks) pendingRechecks.Clear();
        lock (priority) priority.Clear();
        cts = new CancellationTokenSource();
        Running = true;
        Paused = false;
        marketGap = Math.Max(cfg.MarketRequestGapMs, throttleFloor);
        repricesThisRun = 0;
        Elapsed.Restart();
        var token = cts.Token;
        _ = Services.Framework.Run(() => RunAsync(token), token);
    }

    // ---------------- main flow ----------------

    private async Task RunAsync(CancellationToken ct)
    {
        CurrentRun = store.BeginRun();
        try
        {
            // Started away from the bell: walk to the nearest one (teleporting to a city with one if needed).
            if (!AtBell && !InsideRetainer())
            {
                Status = "Heading to a summoning bell";
                await Humanize(cfg.HumanMoveOffMin, cfg.HumanMoveOffMax, ct);
                var why = await Errands.GoToBell(cfg, s => Status = s, ct);
                if (why != null) { Status = $"Couldn't get to a summoning bell: {why}"; return; }
                await WaitFor(() => GameUi.GetRetainers().Count > 0, ct, 3000);
            }

            var retainers = GameUi.GetRetainers();
            // A one-retainer or targeted run keeps the other results from the last run on screen.
            if ((OnlyRetainer == null && Targets == null) || Board.Sections.Count == 0) Board.LoadSaved(cfg, retainers);
            Board.BeginRun(InRun, keepResults: Targets != null);
            var mine = retainers.Select(r => r.Id).ToHashSet();
            mineIds = mine;

            // Started from inside a retainer (e.g. right after listing something by hand) and the open
            // retainer isn't the one this run needs: back out to the bell and run from there.
            if (InsideRetainer() && !OpenSellListServesRun())
            {
                Status = "Backing out to the bell";
                if (!await BackOutToBell(ct)) { Status = "Couldn't get back to the bell. Close the retainer and try again."; return; }
            }

            if (GameUi.IsReady("RetainerSellList") && DoMarket)
            {
                // Single retainer mode: the user already has one sell list open.
                var act = GameUi.ActiveRetainer();
                if (act == null) { Status = "Couldn't tell which retainer is open."; return; }
                if (OnlyRetainer is ulong want && act.Value.Id != want)
                {
                    Status = "A different retainer's sell list is open. Close it (or go back to the bell) and try again.";
                    return;
                }
                HashSet<string>? only1 = null;
                if (Targets != null && !Targets.TryGetValue(act.Value.Name, out only1))
                {
                    Status = $"Nothing to re-check on {act.Value.Name}.";
                    return;
                }
                var sec = Board.Section(act.Value.Id, act.Value.Name);
                await DoSellList(sec, act.Value.MarketCount, mine, ct, "", only1);
            }
            else if (GameUi.IsReady("RetainerList"))
            {
                bellRetainers = retainers;
                if (OnlyRetainer is ulong only && retainers.All(r => r.Id != only))
                {
                    Status = "That retainer isn't on this bell's list.";
                    return;
                }
                if (Targets != null && !retainers.Any(r => Targets.ContainsKey(r.Name)))
                {
                    Status = "None of those retainers are on this bell's list.";
                    return;
                }
                RememberOwners(retainers);
                for (int i = 0; i < retainers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await WaitWhilePaused(ct);
                    var r = retainers[i];
                    if (OnlyRetainer is ulong o && r.Id != o) continue;
                    HashSet<string>? items = null;
                    if (Targets != null && !Targets.TryGetValue(r.Name, out items)) continue;
                    var sec = DoMarket ? Board.Section(r.Id, r.Name) : null;
                    var prefix = $"Retainer {i + 1} of {retainers.Count} · ";
                    if (cfg.RetainersOff.Contains(r.Id) && OnlyRetainer == null)
                    {
                        if (sec != null) Board.Skip(sec, "Switched off on the Sell page");
                        continue;
                    }

                    bool sellHere = DoSell && r.Available && SellWorkFor(r);
                    bool wantVenture = DoVentures && r.Available && (r.VentureReady || (cfg.AssignIdleRetainers && r.VentureIdle));
                    bool wantMarket = DoMarket && r.Available && (r.MarketCount > 0 || sellHere);
                    // Sale history: full runs only (not re-checks of a few items), every retainer that has sold
                    // anything we know of, including ones with nothing listed any more.
                    bool wantHistory = DoHistory && r.Available;
                    if (OnlyNeeded && !sellHere && !wantVenture && !NeedsVisit(r))
                    {
                        if (sec != null) Board.Skip(sec, "Skipped: nothing to do here");
                        continue;
                    }
                    if (sec != null && !r.Available) Board.Skip(sec, "Unavailable");
                    else if (sec != null && r.MarketCount == 0 && !sellHere) Board.Skip(sec, "Nothing listed");
                    if (!wantVenture && !wantMarket && !wantHistory) continue;
                    retainersVisited++;

                    Status = $"{prefix}{r.Name} · opening";
                    if (!await OpenRetainerMenu(r, ct))
                    {
                        if (sec != null) Board.Skip(sec, "Couldn't open retainer");
                        await RecoverToBell(ct);
                        continue;
                    }

                    // Venture first (it ends back on the retainer's menu), then the market.
                    if (wantVenture)
                    {
                        Status = $"{prefix}{r.Name} · venture";
                        if (!await DoVenture(r, ct))
                        {
                            // Something went sideways: get back to a clean retainer menu before the market.
                            if (!await BackToRetainerMenu(r, ct)) { if (sec != null && wantMarket) Board.Skip(sec, "Couldn't get back to the retainer menu"); continue; }
                        }
                    }

                    if (wantHistory)
                    {
                        Status = $"{prefix}{r.Name} · sale history";
                        if (!await DoSaleHistory(r, ct) && !await BackToRetainerMenu(r, ct))
                        {
                            if (sec != null && wantMarket) Board.Skip(sec, "Couldn't get back to the retainer menu");
                            await RecoverToBell(ct);
                            continue;
                        }
                        // While here: take the gil its sales brought in.
                        if (cfg.WithdrawGilWithHistory)
                        {
                            Status = $"{prefix}{r.Name} · withdrawing gil";
                            if (!await WithdrawGil(r, ct) && !await BackToRetainerMenu(r, ct))
                            {
                                if (sec != null && wantMarket) Board.Skip(sec, "Couldn't get back to the retainer menu");
                                await RecoverToBell(ct);
                                continue;
                            }
                        }
                    }

                    if (wantMarket && sec != null)
                    {
                        if (!await OpenSellList(r, ct)) { Board.Skip(sec, "Couldn't open sell list"); await RecoverToBell(ct); continue; }
                        var count = GameUi.ActiveRetainer()?.MarketCount ?? r.MarketCount;
                        if (ReadOnly) { await ReadSellList(sec, count, ct); await CloseRetainer(ct); continue; }
                        if (count > 0) await DoSellList(sec, count, mine, ct, prefix, items);
                        // New listings, returns and NPC sales for this retainer, with its sell list still open.
                        if (sellHere && !lostRetainer) await SellAt(r, sec, mine, ct, prefix);
                        if (lostRetainer)
                        {
                            // A "check next" detour couldn't reopen this retainer; we're back at the bell.
                            lostRetainer = false;
                            Board.Skip(sec, "Couldn't get back after a \"check next\" detour");
                        }
                        else await CloseRetainer(ct);
                    }
                    else
                    {
                        await QuitRetainer(ct);
                    }
                }

                // Items approved for retainers that were already done: one short pass for just those.
                // Repeats while more get approved during it.
                for (int pass = 0; DoMarket && pass < 10; pass++)
                {
                    // "Check next" items asked for after the last list closed go into this pass too.
                    while (TakePriority() is { } p) QueueRecheck(p.Retainer, p.Name, p.ItemId, p.Hq);
                    var names = RecheckRetainers();
                    if (names.Count == 0) break;
                    foreach (var name in names)
                    {
                        ct.ThrowIfCancellationRequested();
                        int i = retainers.FindIndex(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                        var items = TakeRechecks(name);
                        if (i < 0 || items == null) continue;
                        var r = retainers[i];
                        if (!r.Available || r.MarketCount == 0) continue;
                        joinedRetainers.Add(r.Name);
                        var sec = Board.Section(r.Id, r.Name);
                        var prefix = "Approved items · ";
                        Status = $"{prefix}{r.Name} · opening";
                        if (!await OpenRetainerMenu(r, ct)) { await RecoverToBell(ct); continue; }
                        if (!await OpenSellList(r, ct)) { await RecoverToBell(ct); continue; }
                        var count = GameUi.ActiveRetainer()?.MarketCount ?? r.MarketCount;
                        await DoSellList(sec, count, mine, ct, prefix, items);
                        if (lostRetainer) lostRetainer = false;
                        else await CloseRetainer(ct);
                    }
                }
            }
            else
            {
                Status = DoMarket
                    ? "Open the summoning bell first (or a retainer's sell list)."
                    : "Open the summoning bell first.";
                return;
            }

            if (!DoMarket)
            {
                Status = DoVentures
                    ? $"Ventures done in {Elapsed.Elapsed:m\\:ss} · {venturesDone} sent out" +
                      (DoHistory ? $" · sale history of {historyRetainers} retainer(s) checked, {historySales} new sale(s) recorded" : "") +
                      (gilWithdrawn > 0 ? $" · {gilWithdrawn:N0} gil withdrawn" : "")
                    : $"Sale history checked in {Elapsed.Elapsed:m\\:ss} · {historyRetainers} retainer(s), {historySales} new sale(s) recorded" +
                      (gilWithdrawn > 0 ? $" · {gilWithdrawn:N0} gil withdrawn" : "");
                if (cfg.PrintFlagsToChat) Services.Chat.Print($"[AetherMarket] {Status}");
                finishedCleanly = true;
                return;
            }

            var ran = Board.Sections.Where(InRun).ToList();
            int flaggedNow = Targets == null
                ? ran.Sum(s => s.Count(RowState.Flagged))
                : ran.Sum(s => s.Rows.Count(r => r.TouchedThisRun && r.State == RowState.Flagged));
            Status = (Targets != null ? $"Re-checked {ran.Sum(s => s.DoneCount)} item(s)" :
                      OnlyRetainer != null && ran.Count == 1 ? $"{ran[0].Name} done" : "Done") +
                     $" in {Elapsed.Elapsed:m\\:ss} · {repricesThisRun} repriced · {flaggedNow} flagged" +
                     (DoSell ? SellSummary() : "") +
                     (DoVentures ? $" · {venturesDone} venture{(venturesDone == 1 ? "" : "s")} sent" : "") +
                     (notAskedAgain > 0 ? $" · {notAskedAgain} not asked again (seen in the last {Math.Max(3, cfg.SkipFreshMinutes)} min)" : "");
            if (cfg.PrintFlagsToChat)
                Services.Chat.Print($"[AetherMarket] {Status}");
            finishedCleanly = true;
        }
        catch (OperationCanceledException)
        {
            Status = stopReason ?? "Stopped.";
            stopReason = null;
            GameUi.CloseTransient();
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Run failed");
            Status = $"Error: {ex.Message}";
            GameUi.CloseTransient();
        }
        finally
        {
            capture.Disarm();
            Board.EndRun();
            Elapsed.Stop();
            Running = false;
            cfg.Save();
            store.EndRun(CurrentRun, Status, Math.Max(1, cfg.HistoryRunsToKeep));
            CurrentRun = null;
            Ended?.Invoke(finishedCleanly);
            if (finishedCleanly) RunPostCommands();
            finishedCleanly = false;
        }
    }

    private bool finishedCleanly;
    /// <summary>Why the run was stopped from outside (a GM nearby, you moved), shown instead of "Stopped.".</summary>
    private string? stopReason;
    private int retainersVisited;

    /// <summary>Raised when a run ends: true when it finished on its own (not stopped, not failed).</summary>
    public event Action<bool>? Ended;

    /// <summary>Stops the run and says why on the status line.</summary>
    public void StopBecause(string why)
    {
        if (!Running) return;
        stopReason = why;
        Stop();
    }

    /// <summary>Your chat commands for after a run, one per line. Only lines starting with a slash.</summary>
    private void RunPostCommands()
    {
        foreach (var line in cfg.PostRunCommands.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('/')))
        {
            try { Services.Commands.ProcessCommand(line); }
            catch (Exception ex) { Services.Log.Warning($"Post-run command {line} failed: {ex.Message}"); }
        }
    }

    /// <summary>Null when a run may start, otherwise why not.</summary>
    private string? WhyNotStart()
    {
        if (!Services.ClientState.IsLoggedIn || Services.ObjectTable.LocalPlayer == null) return "Log in first.";
        var c = Services.Condition;
        if (c[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty] || c[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty56] ||
            c[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty95]) return "Finish the duty first.";
        if (c[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]) return "Leave combat first.";
        if (c[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene] || c[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent])
            return "Let the cutscene finish first.";
        if (c[Dalamud.Game.ClientState.Conditions.ConditionFlag.TradeOpen]) return "Close the trade window first.";
        if (Errands.WorldName(false) != Errands.WorldName(true) && !AtBell) return "Retainers only sell on your home world. Return there first.";
        return null;
    }

    /// <summary>Saves which character each retainer on this bell belongs to.</summary>
    private void RememberOwners(List<RetainerInfo> retainers)
    {
        var me = Services.ObjectTable.LocalPlayer?.Name.TextValue ?? "";
        if (me.Length == 0) return;
        foreach (var r in retainers)
            if (!cfg.RetainerOwners.TryGetValue(r.Id, out var o) || o != me) { cfg.RetainerOwners[r.Id] = me; cfg.Save(); }
    }

    /// <summary>A retainer with an undercut listing (by the latest market data), or a listing due to be returned.</summary>
    private bool NeedsVisit(RetainerInfo r)
    {
        if (!cfg.Listings.TryGetValue(r.Id, out var list) || list.Count == 0) return false;
        return list.Any(l => l.Lowest is int lo && lo > 0 && lo < l.Price && !cfg.Holding(Configuration.Key(l.ItemId, l.IsHq))) ||
               list.Any(l => SellPlan.DueForReturn(cfg, r.Id, l));
    }

    /// <summary>Waits a random moment between min and max seconds (the Humanizer), if it's on.</summary>
    private async Task Humanize(float min, float max, CancellationToken ct)
    {
        if (!cfg.HumanizerOn || max <= 0) return;
        float lo = Math.Min(min, max), hi = Math.Max(min, max);
        if (min > max) hi = lo = min;
        var ms = (int)((lo + Random.Shared.NextDouble() * (hi - lo)) * 1000);
        if (ms <= 0) return;
        var sw = Stopwatch.StartNew();
        await WaitFor(() => sw.ElapsedMilliseconds >= ms, ct, ms + 1000);
    }

    private async Task DoSellList(RetainerSection sec, int count, System.Collections.Generic.HashSet<ulong> mine,
                                  CancellationToken ct, string prefix = "", HashSet<string>? targets = null)
    {
        Board.SetActive(sec, count);
        // Saved rows beyond what the game lists (a sold one's leftover, a duplicate) would show twice and be
        // looked for: trim them to the game's list first.
        if (GameUi.RetainerMarketItems() is { } live && live.Count == count && Board.TrimToLive(sec, cfg, live) is > 0 and var n)
            Services.Log.Information($"{sec.Name}: dropped {n} leftover saved row(s) the game doesn't list");
        bool full = await ScanSlots(sec, count, mine, ct, prefix, targets, "re-checking");

        // Items approved while this list was going: check them again before leaving the retainer.
        // Loops, since more can be approved while those are being checked.
        while (full && TakeRechecks(sec.Name) is { } again)
            full = await ScanSlots(sec, count, mine, ct, prefix, again, "approved, re-checking") && full;

        Board.CompleteSection(sec, cfg, full && targets == null, GameUi.OpenSellListItems());
        store.SaveAll(); // so a crash mid-run keeps what was done so far
    }

    /// <summary>One pass over the sell list (all slots, or only the targets). Returns false if it was stopped.</summary>
    private async Task<bool> ScanSlots(RetainerSection sec, int count, HashSet<ulong> mine, CancellationToken ct,
                                       string prefix, HashSet<string>? targets, string verb)
    {
        bool full = true;

        // Targeted: try the slots where the items were last seen first, then scan the rest,
        // and stop as soon as everything wanted has been found. Only matches get a price check.
        IEnumerable<int> order = Enumerable.Range(0, count);
        int expected = int.MaxValue;
        bool exactCount = false;
        if (targets != null)
        {
            List<int> guessed;
            lock (Board.Lock)
                guessed = sec.Rows.Where(r => targets.Contains(MatchKey(r.Name, r.IsHq)))
                                  .Select(r => r.Slot).Where(s => s < count).Distinct().ToList();
            expected = Math.Max(targets.Count, guessed.Count);

            // The game knows exactly what this retainer has listed: use that for how many stacks to
            // look for (saved rows can be out of date, e.g. a stack that sold, which made it open
            // every other slot looking for it). Its slot order usually matches the list, so try those first.
            // Each row's item, read in the window's own order (it isn't the container's order).
            var live = GameUi.SellListOrder()?.Count == count
                ? Enumerable.Range(0, count).Select(GameUi.PeekListing).ToList() : null;
            List<int> liveSlots = new();
            if (live != null && live.All(p => p != null))
            {
                for (int i = 0; i < live.Count; i++)
                    if (targets.Contains(MatchKey(live[i]!.Value.Info.Name, live[i]!.Value.Info.IsHq))) liveSlots.Add(i);
                expected = liveSlots.Count;
                exactCount = true;
                if (expected == 0)
                {
                    Services.Log.Information($"{sec.Name}: none of the {targets.Count} item(s) to re-check are listed any more");
                    // Sold or pulled: mark their saved rows that way instead of leaving an old error or flag up.
                    lock (Board.Lock)
                        foreach (var r in sec.Rows.Where(r => !r.TouchedThisRun && targets.Contains(MatchKey(r.Name, r.IsHq))))
                        {
                            r.State = RowState.Gone;
                            r.Note = "No longer listed (sold or pulled)";
                            r.TouchedThisRun = true;
                        }
                    ClearFlagsNotListed(sec.Name, targets);
                    return true;
                }
            }
            order = liveSlots.Concat(guessed).Concat(Enumerable.Range(0, count)).Distinct().ToList();
        }

        int found = 0;
        foreach (var slot in order)
        {
            if (found >= expected) break;
            await WaitWhilePaused(ct);
            if (ct.IsCancellationRequested) { full = false; break; }
            // "Check next" items jump in here, then the pass carries on from this slot.
            if (!await HandlePriority(sec, count, ct, prefix)) { lostRetainer = true; full = false; break; }
            Status = targets == null
                ? $"{prefix}{sec.Name} · item {slot + 1} of {count}"
                : $"{prefix}{sec.Name} · {verb} {Math.Min(found + 1, expected)} of {expected}";
            try
            {
                if (await ProcessSlot(sec, slot, mine, ct, targets)) found++;
            }
            catch (OperationCanceledException)
            {
                Board.CompleteSection(sec, cfg, false, GameUi.OpenSellListItems());
                throw;
            }
        }

        // Found every stack the game says is listed: saved rows of those items that weren't matched
        // are stale (sold or pulled since), so drop them instead of looking for them next time.
        if (targets != null && exactCount && found >= expected)
        {
            List<ListingRow> stale;
            lock (Board.Lock)
            {
                stale = sec.Rows.Where(r => !r.TouchedThisRun && !r.SaleReported && targets.Contains(MatchKey(r.Name, r.IsHq))).ToList();
                foreach (var r in stale) r.SaleReported = true;
                if (sec.Rows.RemoveAll(r => !r.TouchedThisRun && targets.Contains(MatchKey(r.Name, r.IsHq))) > 0)
                    for (int i = 0; i < sec.Rows.Count; i++) sec.Rows[i].Slot = i;
            }
            if (stale.Count > 0) Sales.RecordGone(sec.Name, stale); // a stack of it sold (or was pulled)
            // Targets the game doesn't list on this retainer at all any more: their flags can't be checked again.
            var listedNow = GameUi.RetainerMarketItems()?.Select(i => MatchKey(ItemLookup.NameFor(i.ItemId), i.Hq)).ToHashSet();
            if (listedNow != null) ClearFlagsNotListed(sec.Name, targets.Where(t => !listedNow.Contains(t)));
        }
        return full;
    }

    /// <summary>
    /// Items that aren't listed on this retainer any more (sold or pulled): drop their flags and unused approvals
    /// there, which would otherwise wait forever for a check that can't happen.
    /// </summary>
    private void ClearFlagsNotListed(string retainer, IEnumerable<string> matchKeys)
    {
        var keys = matchKeys.ToHashSet();
        if (keys.Count == 0) return;
        bool changed = false;
        foreach (var (k, f) in cfg.Flags.ToList())
            if (f.Retainer == retainer && keys.Contains(MatchKey(f.Name, f.IsHq)))
            {
                cfg.Flags.Remove(k);
                changed = true;
                Services.Log.Information($"{retainer}: {f.Name} isn't listed any more; its flag is cleared");
            }
        foreach (var (k, a) in cfg.Approvals.ToList())
            if (a.Retainer == retainer && keys.Contains(MatchKey(a.Name, a.IsHq)))
            {
                cfg.Approvals.Remove(k);
                changed = true;
            }
        if (changed) cfg.Save();
    }

    /// <summary>Board.Finish plus a line in this run's history.</summary>
    private void Finish(RetainerSection sec, ListingRow row, RowState state, string note,
                        int? newPrice = null, int? lowest = null, bool checkedMarket = true)
    {
        Board.Finish(row, state, note, newPrice, lowest, checkedMarket);
        // An error gets one automatic retry this run: after this retainer's list, or at the end of the run.
        if (state == RowState.Error && Running && DoMarket && row.Name.Length > 0 &&
            errorRetried.Add($"{sec.Name}|{MatchKey(row.Name, row.IsHq)}") &&
            QueueRecheck(sec.Name, row.Name, row.ItemId, row.IsHq))
            note += " · retrying later this run";
        if (state == RowState.Error && note != row.Note) lock (Board.Lock) row.Note = note;
        CurrentRun?.Entries.Add(new RunEntry
        {
            Retainer = sec.Name, Name = row.Name, ItemId = row.ItemId, IsHq = row.IsHq, Quantity = row.Quantity,
            OldPrice = row.OldPrice, NewPrice = newPrice, Lowest = state == RowState.NoCompetition ? lowest : lowest ?? row.Lowest,
            State = state, Note = note, Time = DateTime.Now,
        });
    }

    /// <summary>Checks one slot. Returns false if it was skipped because it isn't one of the targets (or failed).</summary>
    private async Task<bool> ProcessSlot(RetainerSection sec, int slot, HashSet<ulong> mine, CancellationToken ct,
                                         HashSet<string>? targets = null)
    {
        // Targeted runs don't know what's in the slot yet, so don't light up a row that may not be re-checked.
        if (targets == null) Board.MarkChecking(sec, slot);

        // 1. Another stack of an item checked moments ago whose price stays as it is: decide from the game's market
        //    data and leave its price window shut. (Opening and cancelling a window per stack played the window sound
        //    over and over, and cost time.) Anything that might change the price still opens the window.
        var peek = targets == null ? GameUi.PeekListing(slot) : null;
        bool noWindow = peek != null && peekMatched && !peekBroken && QuietRecheck(peek.Value.ItemId, peek.Value.Info, mine);

        SellWindowInfo info;
        if (noWindow) { info = peek!.Value.Info; UiTrace.Click($"(no window) slot {slot}: {info.Name} stays {info.Price:N0}"); }
        else
        {
            // Open the price window for this slot.
            await KeysUp(ct);
            GameUi.OpenListingMenu(slot);
            if (!await WaitFor(() => GameUi.IsReady("ContextMenu"), ct)) { await FailSlot(sec, slot, "Context menu didn't open"); return false; }
            await Act(ct);
            // Only ever "Adjust Price", by its words: the menu also offers "Return to Retainer Inventory".
            if (!await WaitFor(GameUi.OffersAdjustPrice, ct, 1500) || !GameUi.ClickAdjustPrice())
            {
                Services.Log.Warning($"{sec.Name} slot {slot + 1}: no \"{GameText.Show(GameText.AdjustPrice)}\" in the menu, nothing clicked; " +
                                     $"menu: [{string.Join(" | ", GameUi.ContextMenuTexts())}]");
                await FailSlot(sec, slot, "The listing's menu had no Adjust Price, so nothing was clicked");
                return false;
            }
            if (!await WaitFor(() => GameUi.ReadSellWindow() != null, ct)) { await FailSlot(sec, slot, "Price window didn't open"); return false; }

            info = GameUi.ReadSellWindow()!.Value;
            {
                var d = peek ?? GameUi.PeekListing(slot);
                UiTrace.Click($"slot {slot}: window {info.Name}{(info.IsHq ? " HQ" : "")} {info.Price:N0}×{info.Quantity}" +
                              $" | data {(d is var (_, dp) ? $"{dp.Name}{(dp.IsHq ? " HQ" : "")} {dp.Price:N0}×{dp.Quantity}" : "none")}");
            }
            if (peek != null && !peekBroken)
            {
                var (pid, pk) = peek.Value;
                bool same = pk.IsHq == info.IsHq && pk.Price == info.Price && pk.Quantity == info.Quantity &&
                            (ItemLookup.IdFor(info.Name) == pid || pk.Name.StartsWith(info.Name.TrimEnd('…', '.'), StringComparison.OrdinalIgnoreCase));
                if (same) peekMatched = true;
                else
                {
                    peekBroken = true;
                    Services.Log.Warning($"{sec.Name} slot {slot}: market data says {pk.Name} {pk.Price}×{pk.Quantity}, window says {info.Name} {info.Price}×{info.Quantity}; opening every price window this run");
                }
            }
        }
        if (targets != null && !targets.Contains(MatchKey(info.Name, info.IsHq)))
        {
            await CloseSellWindow(ct); // not one we're re-checking: no price check, no change
            return false;
        }
        uint itemId = ItemLookup.IdFor(info.Name);
        var row = Board.Bind(sec, slot, info.Name, info.IsHq, itemId, info.Quantity, info.Price);
        var key = Configuration.Key(itemId, info.IsHq);
        cfg.Rules.TryGetValue(key, out var rule);

        // 2. Rules and limits that don't need market data.
        if (rule != null && rule.Holds(DateTime.Now))
        {
            if (!noWindow) await CloseSellWindow(ct);
            Finish(sec, row, RowState.Ignored,
                   rule is { PriceWar: true, NextCheck: { } next } ? $"Price war: left alone until {next:t}" : "Item is on your ignore list",
                   checkedMarket: false);
            return true;
        }
        if (repricesThisRun >= cfg.MaxRepricesPerRun && !noWindow)
        {
            await CloseSellWindow(ct);
            Finish(sec, row, RowState.Skipped, $"Reprice limit ({cfg.MaxRepricesPerRun}) reached for this run", checkedMarket: false);
            return true;
        }
        if (rule is { PriceWar: true }) cfg.PriceWarChecked(rule, DateTime.Now);   // its one turn: saved with the section

        // 3. Compare Prices: live listings + recent sales from the game.
        (List<SeenOffer> Offers, List<SeenSale> Sales)? data;
        bool fromSaved = false;
        bool savedOk;
        // When these listings were seen, and whether that was Universalis (not the game).
        DateTime seenAt = DateTime.Now;
        bool seenOnUniversalis = false;
        lock (useSavedMarket) savedOk = useSavedMarket.Contains(key);
        // What Universalis saw is good enough to leave a price alone (no window), never to change one.
        // (With no window open the listings were judged good a moment ago, and there's nothing to ask with anyway.)
        if (itemId != 0 && runMarketCache.TryGetValue(itemId, out var cached) &&
            (noWindow || ((DateTime.Now - cached.At).TotalSeconds < ReuseMarketSeconds && !cached.Uni)))
        {
            // Same item checked a little while ago (another stack, or on another retainer): reuse it, no second request.
            data = (cached.Offers.Select(Clone).ToList(), cached.Sales.ToList());
            seenAt = cached.At;
            seenOnUniversalis = cached.Uni;
        }
        else if (savedOk && store.Markets.TryGetValue(key, out var saved) && saved.Offers.Count > 0 &&
                 (DateTime.Now - saved.Captured).TotalMinutes < SavedMarketMinutes)
        {
            // A flag you settled from the listings page: those listings were just looked at, so use them.
            data = (saved.Offers.Select(Clone).ToList(), saved.Sales.ToList());
            fromSaved = true;
            runMarketCache[itemId] = (DateTime.Now, saved.Offers.Select(Clone).ToList(), saved.Sales.ToList(), false);
        }
        else
        {
            bool soleSeller = cfg.NoOtherSellers.Contains(key);
            data = await FetchMarket(itemId, ct, acceptEmpty: soleSeller);
            if (data == null)
            {
                await CloseSellWindow(ct);
                if (soleSeller)
                    Finish(sec, row, RowState.NoCompetition, "No other listings (you marked this item as having none); kept", checkedMarket: false);
                else
                    Finish(sec, row, RowState.Error, "No market data came back (the server may be throttling); kept", checkedMarket: false);
                return true;
            }
            if (itemId == 0 && capture.ItemId != 0)
            {
                itemId = capture.ItemId;
                row.ItemId = itemId;
                key = Configuration.Key(itemId, info.IsHq);
                cfg.Rules.TryGetValue(key, out rule);
            }
            if (itemId != 0)
                runMarketCache[itemId] = (DateTime.Now, data.Value.Offers.Select(Clone).ToList(), data.Value.Sales.ToList(), false);
        }

        var (offers, sales) = data.Value;
        // Universalis doesn't always give a retainer ID, so what it marked as yours (by name) stays yours.
        foreach (var o in offers) o.IsMine = o.IsMine || mine.Contains(o.RetainerId);
        double seenMinutes = (DateTime.Now - seenAt).TotalMinutes;
        // Settled from what was seen before this run started (or well earlier in it): say so on the row.
        bool notAsked = seenMinutes >= 3;

        lock (useSavedMarket) useSavedMarket.Remove(key);

        // Remember what the market looked like (for the item page), and forget ignores whose listing is gone.
        // (Not when the saved listings were reused: they'd look newer than they are.)
        if (itemId != 0 && !fromSaved)
        {
            store.RecordMarket(key, new ItemMarket
            {
                ItemId = itemId, IsHq = info.IsHq, Name = info.Name, Retainer = sec.Name,
                // The time it was really seen: reused listings mustn't look newer each run, or they'd never be asked for again.
                MyPrice = info.Price, MyQuantity = info.Quantity, Captured = seenAt,
                Offers = offers, Sales = sales, FromUniversalis = seenOnUniversalis,
            });
            if (cfg.PruneIgnores(key, offers)) cfg.Save();
        }

        // A one-time approval is used up by this run, whatever the outcome. It covers every stack
        // of the item on this run (several stacks of one item used to flag again after the first).
        if (cfg.Approvals.Remove(key, out var approval))
        {
            approvedThisRun[key] = approval.Price;
            cfg.Save();
        }
        int? approvedTo = approvedThisRun.TryGetValue(key, out var okPrice) ? okPrice : null;
        var decision = Pricing.DecideFor(info.Price, info.IsHq, offers, sales, key, cfg,
                                         trusted: rule?.Kind == ItemRuleKind.Trust, approvedTo: approvedTo);
        // Your sell list's floor, ceiling and fixed price for it, on top of the guards.
        decision = SellPlan.ApplyRule(cfg, itemId, info.IsHq, decision);
        if (itemId != 0) SellPlan.NoteFloor(cfg, sec.Id, itemId, info.IsHq, decision.Lowest);

        // 4. Apply.
        bool changed = decision.NewPrice is int p && p != info.Price;
        if (changed)
        {
            int newPrice = decision.NewPrice!.Value;
            GameUi.SetPriceAndConfirm(newPrice);
            string? problem = null;
            if (!await WaitFor(() => !GameUi.IsOpen("RetainerSell"), ct))
            {
                problem = "The price window didn't close, so the new price wasn't set";
                await CloseSellWindow(ct);
            }
            else if (itemId != 0 && PriceShows(itemId, info.IsHq, newPrice) != null)
            {
                // The game's own list should show the new price a moment later. That only counts as a failure once
                // it has been seen to work this session (so a patch that moves the data can't fail every reprice).
                bool shows = await WaitFor(() => PriceShows(itemId, info.IsHq, newPrice) == true, ct, 3000);
                if (shows) repriceSeen = true;
                else if (repriceSeen) problem = $"The game still shows the old price, not {newPrice:N0}";
                else Services.Log.Warning($"{sec.Name}: couldn't confirm {info.Name} went to {newPrice:N0} (the sell list doesn't show it)");
            }
            await Act(ct);
            if (problem != null)
            {
                Services.Log.Warning($"{sec.Name}: {info.Name}: {problem}");
                Finish(sec, row, RowState.Error, problem + "; kept", lowest: decision.Lowest);
                return true;
            }
            repricesThisRun++;
        }
        else if (!noWindow)
        {
            await CloseSellWindow(ct);
        }

        var state = decision.Verdict switch
        {
            Verdict.Undercut => RowState.Repriced,
            Verdict.AlreadyCheapest => RowState.Cheapest,
            Verdict.NoCompetition => RowState.NoCompetition,
            _ => RowState.Flagged,
        };
        var reason = decision.Reason;
        if (cfg.IgnoredOffers.TryGetValue(key, out var ign) && ign.Count > 0)
            reason += $" ({ign.Count} ignored listing{(ign.Count > 1 ? "s" : "")} left out)";
        if (notAsked)
        {
            notAskedAgain++;
            reason += $" · going by what {(seenOnUniversalis ? "Universalis" : "the game")} showed {seenMinutes:0} min ago";
        }
        // A row that wasn't asked about keeps its old "last checked" time, so it still goes stale when it should.
        Finish(sec, row, state, reason, changed ? decision.NewPrice : null, decision.Lowest, checkedMarket: !notAsked);
        if (changed && itemId != 0 && store.Markets.TryGetValue(key, out var mk))
        {
            mk.MyPrice = decision.NewPrice!.Value;
            // The saved market page still shows your listing at the old price: move it, so nothing reads the old one.
            var my = mk.Offers.FirstOrDefault(o => o.IsMine && o.IsHq == info.IsHq && o.Price == info.Price);
            if (my != null) my.Price = decision.NewPrice!.Value;
        }
        // The saved listing now, not when the retainer is done: the Undercuts list (and its flags) read it every
        // second. Before, an approved item went back on Flags at its old price until the retainer finished.
        if (itemId != 0) UpdateSavedListing(sec.Id, itemId, info.IsHq, info.Price, info.Quantity,
                                            changed ? decision.NewPrice!.Value : info.Price, decision.Lowest, notAsked ? seenAt : null);

        // 5. Flags.
        if (state == RowState.Flagged)
            RaiseFlag(key, row, sec.Name, decision);
        else if (!flaggedThisRun.Contains(key) && cfg.Flags.Remove(key))
            cfg.Save(); // problem cleared on its own (but not by another stack of an item flagged this run)
        return true;
    }

    /// <summary>
    /// True when this listing can be settled without its price window: the item's listings were fetched moments ago
    /// this run, it isn't waiting on an approval, and with those listings its price stays exactly as it is.
    /// </summary>
    private bool QuietRecheck(uint itemId, SellWindowInfo info, HashSet<ulong> mine)
    {
        if (itemId == 0 || info.Price <= 0) return false;
        var key = Configuration.Key(itemId, info.IsHq);
        // Not fetched this run: what was last seen of it before the run (by a run, a market board visit of yours or
        // Universalis), if that's recent enough. That can only leave a price as it is, never flag or change one.
        bool fromBefore = false;
        if (!runMarketCache.TryGetValue(itemId, out var cached) || (DateTime.Now - cached.At).TotalSeconds >= ReuseMarketSeconds)
        {
            if (cfg.SkipFreshMinutes <= 0 || cfg.Flags.ContainsKey(key) || !store.Markets.TryGetValue(key, out var saved) ||
                saved.Offers.Count == 0 || (DateTime.Now - saved.Captured).TotalMinutes >= cfg.SkipFreshMinutes)
                return false;
            cached = (saved.Captured, saved.Offers.Select(Clone).ToList(), saved.Sales.ToList(), saved.FromUniversalis);
            fromBefore = true;
        }
        if (cfg.Approvals.ContainsKey(key)) return false;               // the full path uses it up
        cfg.Rules.TryGetValue(key, out var rule);
        if (rule != null && rule.Holds(DateTime.Now)) return true;       // not repriced
        var offers = cached.Offers.Select(Clone).ToList();
        foreach (var o in offers) o.IsMine = o.IsMine || mine.Contains(o.RetainerId);
        int? approvedTo = approvedThisRun.TryGetValue(key, out var ok) ? ok : null;
        var d = SellPlan.ApplyRule(cfg, itemId, info.IsHq,
                                   Pricing.DecideFor(info.Price, info.IsHq, offers, cached.Sales.ToList(), key, cfg,
                                                     trusted: rule?.Kind == ItemRuleKind.Trust, approvedTo: approvedTo));
        if (fromBefore || cached.Uni)
        {
            if (d.Verdict is not (Verdict.AlreadyCheapest or Verdict.NoCompetition) || d.NewPrice != null) return false;
            if (fromBefore) runMarketCache[itemId] = cached;
            return true;
        }
        return d.NewPrice is not int p || p == info.Price;
    }

    /// <summary>A reprice has been seen in the game's own list this session, so not seeing one means it failed.</summary>
    private bool repriceSeen;

    /// <summary>Whether the open sell list has a stack of this item at this price. Null when the list can't be read.</summary>
    private static bool? PriceShows(uint itemId, bool hq, int price)
    {
        if (GameUi.SellListOrder() is not { } order) return null;
        for (int i = 0; i < order.Count; i++)
            if (GameUi.PeekListing(i) is { } l && l.ItemId == itemId && l.Info.IsHq == hq && l.Info.Price == price) return true;
        return false;
    }

    /// <summary>The checked item's saved listing, updated right away (the whole list is rewritten when the retainer is done).</summary>
    private void UpdateSavedListing(ulong retainerId, uint itemId, bool hq, int oldPrice, int qty, int newPrice, int? lowest, DateTime? seenAt = null)
    {
        if (!cfg.Listings.TryGetValue(retainerId, out var list)) return;
        var same = list.Where(x => x.ItemId == itemId && x.IsHq == hq).ToList();
        var l = same.FirstOrDefault(x => x.Price == oldPrice && x.Quantity == qty)
             ?? same.FirstOrDefault(x => x.Price == oldPrice)
             ?? (same.Count == 1 ? same[0] : null);
        if (l == null) return;
        if (newPrice != l.Price) l.LastRepriced = DateTime.Now;
        l.Price = newPrice;
        l.Quantity = qty;
        if (lowest != null) l.Lowest = lowest;
        // Not asked about this time: it was last checked when its listings were really seen.
        var at = seenAt ?? DateTime.Now;
        if (l.LastChecked == null || at > l.LastChecked) l.LastChecked = at;
    }

    private static SeenOffer Clone(SeenOffer o) => new()
    {
        ListingId = o.ListingId, RetainerId = o.RetainerId, RetainerName = o.RetainerName,
        Price = o.Price, Quantity = o.Quantity, IsHq = o.IsHq, IsMine = o.IsMine,
    };

    private void RaiseFlag(string key, ListingRow row, string retainer, PriceDecision d)
    {
        flaggedThisRun.Add(key);
        bool isNew = !cfg.Flags.TryGetValue(key, out var f);
        f ??= new OpenFlag { ItemId = row.ItemId, IsHq = row.IsHq, Name = row.Name };
        if (!isNew) f.TimesSeen++;
        f.FromMarketData = false;
        f.Retainer = retainer;
        f.CurrentPrice = d.CurrentPrice;
        f.WantedPrice = Math.Max(1, (d.Lowest ?? d.CurrentPrice) - cfg.UndercutAmount);
        f.Lowest = d.Lowest ?? 0;
        f.Reason = d.Reason;
        f.LastSeen = DateTime.Now;
        cfg.Flags[key] = f;
        cfg.Save();

        if (cfg.PrintFlagsToChat)
            Services.Chat.Print($"[AetherMarket] Flagged {row.Name}{(row.IsHq ? " (HQ)" : "")} on {retainer}: {d.Reason}");
    }

    // ---------------- waiting helpers ----------------

    private async Task<bool> WaitFor(Func<bool> cond, CancellationToken ct, int? timeoutMs = null)
    {
        var sw = Stopwatch.StartNew();
        int limit = timeoutMs ?? cfg.StepTimeoutMs;
        while (!cond())
        {
            ct.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds > limit) return false;
            await Services.Framework.DelayTicks(1, ct);
        }
        return true;
    }

    /// <summary>
    /// Call before opening a listing's menu. Other plugins have shortcuts on that menu (Shift + right-click to take a
    /// listing down, for one), and some go by the keys alone: a Shift held to type a capital, in any window, made them
    /// take down the listing being checked. So the menu waits until the keys are up. After ten seconds it goes ahead:
    /// a key that never reads as released shouldn't stop every run.
    /// </summary>
    private async Task KeysUp(CancellationToken ct)
    {
        if (!ShortcutKeyDown()) return;
        if (!await WaitFor(() => !ShortcutKeyDown(), ct, 10_000))
            Services.Log.Information("Shift, Ctrl or Alt has been down for 10 seconds; carrying on");
    }

    private static bool ShortcutKeyDown() =>
        GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    /// <summary>Waits for a condition while clicking through retainer speech bubbles.</summary>
    private async Task<bool> WaitWithTalk(Func<bool> cond, CancellationToken ct)
    {
        var sinceClick = Stopwatch.StartNew();
        return await WaitFor(() =>
        {
            if (sinceClick.ElapsedMilliseconds > 150 && GameUi.ClickTalk()) sinceClick.Restart();
            return cond();
        }, ct);
    }

    private Task Act(CancellationToken ct)
    {
        // The Humanizer adds a random extra wait to every step on top of your step delay.
        int ms = cfg.ActionDelayMs;
        if (cfg.HumanizerOn && cfg.HumanStepMaxMs > 0)
            ms += Random.Shared.Next(Math.Min(cfg.HumanStepMinMs, cfg.HumanStepMaxMs), Math.Max(cfg.HumanStepMinMs, cfg.HumanStepMaxMs) + 1);
        if (ms <= 0) return Services.Framework.DelayTicks(1, ct);
        var sw = Stopwatch.StartNew();
        return WaitFor(() => sw.ElapsedMilliseconds >= ms, ct, ms + 1000);
    }

    /// <summary>Holds the run while you type in chat (with that setting on), as well as while paused.</summary>
    private async Task WaitWhilePaused(CancellationToken ct)
    {
        if (cfg.HoldWhileTyping && Safety.Typing())
        {
            var was = Status;
            Status = "Holding while you type · " + was;
            while (Safety.Typing()) { ct.ThrowIfCancellationRequested(); await Services.Framework.DelayTicks(5, ct); }
            Status = was;
        }
        if (!Paused) return;
        var before = Status;
        Status = "Paused · " + before;
        while (Paused)
        {
            ct.ThrowIfCancellationRequested();
            await Services.Framework.DelayTicks(5, ct);
        }
        Status = before;
    }
}
