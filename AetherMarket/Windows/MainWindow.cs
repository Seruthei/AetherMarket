using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

public sealed partial class MainWindow : AppWindow
{
    private enum Page { Sell, MakeGil, Listings, Undercuts, Flags, History, Sales, GcSeals, SlowSellers, SellRules, Rules, Plugins, Console, Settings, Report }

    /// <summary>The item whose market listings are open on the item page.</summary>
    private sealed record ItemRef(string Key, uint ItemId, bool IsHq, string Name, string Retainer, int MyPrice, int Quantity);

    /// <summary>Rows not checked recently are drawn at this opacity (same as before).</summary>
    private const float StaleAlpha = 0.45f;

    private readonly Configuration cfg;
    private readonly Runner runner;
    private Page page = Page.Sell;
    private ItemRef? item;
    private int selectedRun;
    /// <summary>Follow the item being checked. On when a run starts (or by clicking the status line), off by scrolling yourself.</summary>
    private bool followCursor;
    private bool wasRunning;
    private bool jumpRequested;
    private bool scrollTopRequested;
    /// <summary>Undercut rows opened to show their listings ("retainerId|key").</summary>
    private (int, int)? lastCursor;
    /// <summary>The cursor (and item name there) the follow last scrolled to.</summary>
    private (int, int)? scrolledTo;
    private string scrolledName = "";
    /// <summary>Live retainer data (venture timers), refreshed each frame the Listings page draws.</summary>
    private Dictionary<ulong, RetainerInfo> retainerInfo = new();
    private bool showUnchanged;

    private readonly Undercuts undercuts;
    public UniversalisWatcher? Universalis { get; init; }
    public Errands? Errands { get; set; }
    public GcSeals? Gc { get; set; }
    public ProfitBoard? Profit { get; set; }
    public MapGather? MapGather { get; set; }
    public Autopilot? Autopilot { get; set; }
    /// <summary>Undercuts page filtered to one retainer, or null for all.</summary>
    private ulong? undercutRetainer;

    public MainWindow(Configuration cfg, Runner runner, Undercuts undercuts)
        : base("AetherMarket", "AetherMarketMain", new Vector2(1060, 720), new Vector2(820, 460))
    {
        this.cfg = cfg;
        this.runner = runner;
        this.undercuts = undercuts;
    }

    private Store Store => runner.Store;

    /// <summary>Server bar click: closes the window if it's already showing undercuts, otherwise opens them.</summary>
    /// <summary>Opens Make gil on its Map gathering tool (the "maps" command, which other plugins can send).</summary>
    public void OpenMapGathering()
    {
        IsOpen = true;
        if (Profit == null) return;
        page = Page.MakeGil;
        item = null;
        ProfitPage.Show(Profit, global::AetherMarket.Profit.ToolId.GatherMaps);
        SetMinimized(false);
        BringToFront();
    }

    public void ToggleUndercuts()
    {
        if (IsOpen && !Minimized && page == Page.Undercuts && item == null) IsOpen = false;
        else OpenUndercuts();
    }

    /// <summary>Opens the window on the Undercuts page (from the server bar or the bell panel).</summary>
    public void OpenUndercuts(ulong? retainerId = null)
    {
        IsOpen = true;
        page = Page.Undercuts;
        item = null;
        undercutRetainer = retainerId;
        SetMinimized(false);
        BringToFront();
    }

    public override void OnOpen() => runner.Preview();

    private DateTime nextSettleCheck;

    /// <summary>
    /// Flags that no longer trip a guard with your ignores (worked out from the listings already saved)
    /// are cleared right away. If the price should change, it's applied from those same listings.
    /// </summary>
    private void SettleFlags()
    {
        if (DateTime.Now < nextSettleCheck || cfg.Flags.Count == 0) return;
        nextSettleCheck = DateTime.Now.AddMilliseconds(500);
        bool changed = false;
        foreach (var (key, f) in cfg.Flags.ToList())
        {
            if (!Store.Markets.ContainsKey(key)) continue;
            var x = LiveFlagFull(key, f);
            if (x.Verdict == Verdict.Flagged) continue;

            cfg.Flags.Remove(key);
            cfg.Approvals.Remove(key); // nothing left to approve
            changed = true;
            string ign = x.Ignored > 0 ? $" ({x.Ignored} ignored listing{(x.Ignored > 1 ? "s" : "")} left out)" : "";
            if (x.Verdict == Verdict.Undercut)
            {
                var what = runner.ApplySettled(f.Retainer, f.Name, f.ItemId, f.IsHq);
                runner.Board.Settle(cfg, f.Retainer, f.Name, f.IsHq, RowState.Pending,
                                    $"Settled by your ignores: goes to {x.Want:N0}, {what}{ign}", x.Lowest);
            }
            else
            {
                var note = x.Verdict == Verdict.NoCompetition
                    ? $"Settled by your ignores: nobody else counts, price stays{ign}"
                    : $"Settled by your ignores: you're the cheapest, price stays{ign}";
                runner.Board.Settle(cfg, f.Retainer, f.Name, f.IsHq,
                                    x.Verdict == Verdict.NoCompetition ? RowState.NoCompetition : RowState.Cheapest, note, x.Lowest);
            }
        }
        if (changed) cfg.Save();
    }

    protected override object PageKey => item != null ? item : page;

    protected override void Tick()
    {
        SettleFlags();
        // Every run starts out following the item being checked; scroll (or click the status) to stop.
        if (runner.Running && !wasRunning && runner.DoMarket) { followCursor = true; jumpRequested = true; }
        wasRunning = runner.Running;
        if (!runner.Running) followCursor = false;
    }

    // ================================================================== header

    /// <summary>A gold gil coin.</summary>
    protected override void DrawLogo(ImDrawListPtr dl, Vector2 center, float radius) => GilCoin.Draw(dl, center, radius);

    protected override float? Progress
    {
        get
        {
            if (!runner.Running) return null;
            var (total, done, _, _) = Totals();
            return total > 0 ? (float)done / total : 0;
        }
    }

    /// <summary>What the run is doing. During a run, clicking it follows the item being checked.</summary>
    protected override void DrawStatus(float width)
    {
        var status = runner.Status;
        if (runner.Running) status += $"  ·  {runner.Elapsed.Elapsed:m\\:ss}";
        float room = width - (followCursor ? ImGui.CalcTextSize("Following").X + Theme.Px(26) : 0);
        Widgets.Colored(Widgets.Fit(status, room), runner.Running ? (runner.Paused ? Theme.Amber : Theme.Blue) : Theme.TextMuted);
        bool canJump = runner.Running && runner.DoMarket;
        if (ImGui.IsItemHovered())
        {
            if (canJump) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var tip = ImGui.CalcTextSize(status).X > room ? status : "";
            if (canJump) tip += (tip.Length > 0 ? "\n\n" : "") + (followCursor
                ? "Click to stop following and go back to the top."
                : "Click to jump to the item being checked and follow it.\nScroll yourself (or click again) to stop following.");
            if (tip.Length > 0) Widgets.Tooltip(tip);
        }
        if (canJump && ImGui.IsItemClicked())
        {
            if (Minimized) { SetMinimized(false); followCursor = false; }
            page = Page.Listings;
            item = null;
            if (followCursor)
            {
                followCursor = false;
                jumpRequested = false;
                scrollTopRequested = true;
            }
            else
            {
                followCursor = true;
                jumpRequested = true;
            }
        }
        if (followCursor)
        {
            ImGui.SameLine();
            Widgets.Pill("Following", Theme.Blue);
        }
    }

    /// <summary>What the find box can do here, besides opening pages and settings.</summary>
    protected override void Commands(CommandList list)
    {
        if (runner.Running)
        {
            list.Add(runner.Paused ? "Resume the run" : "Pause the run", runner.Paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, () => runner.Paused = !runner.Paused);
            list.Add("Stop the run", FontAwesomeIcon.Stop, runner.Stop);
            return;
        }
        list.Add("Run all retainers", FontAwesomeIcon.Play, () => runner.Start(ventures: cfg.VenturesDuringRuns), keywords: "start reprice undercut");
        list.Add("Run and sell from my sell list", FontAwesomeIcon.Coins, () => runner.Start(ventures: cfg.VenturesDuringRuns, sell: true), keywords: "start list post");
        list.Add("Collect and send ventures", FontAwesomeIcon.Compass, () => runner.Start(ventures: true, market: false), keywords: "venture exploration");
    }

    protected override void DrawActions()
    {
        // Venture countdown: soonest return, or how many are back. In a narrow window it makes room for the
        // buttons (the Ventures tooltip has the times too).
        float room = ImGui.GetWindowWidth() / Theme.Scale;
        var (vLabel, vValue, vColor, vBack) = VentureSummary();
        if (vValue.Length > 0 && (runner.Running || room >= 900))
        {
            var at = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(at + new Vector2(0, (ImGui.GetFrameHeight() - ImGui.GetTextLineHeight()) * 0.5f));
            ImGui.BeginGroup();
            if (vBack) VentureBackPill(vValue);
            else
            {
                Widgets.Colored(vLabel, Theme.TextMuted);
                ImGui.SameLine(0, 6);
                Widgets.Colored(vValue, vColor);
            }
            ImGui.EndGroup();
            if (ImGui.IsItemHovered()) DrawVentureTooltip();
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetItemRectMax().X + Theme.Px(14), at.Y));
        }

        if (runner.Running)
        {
            if (Widgets.Button(runner.Paused ? "Resume" : "Pause", width: Theme.Px(100), icon: runner.Paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause)) runner.Paused = !runner.Paused;
            ImGui.SameLine();
            if (Widgets.Button("Stop", ButtonKind.Danger, icon: FontAwesomeIcon.Stop)) runner.Stop();
            return;
        }

        if (Errands is { } er && Errands.Active)
        {
            if (Widgets.Button("Stop errand##er", ButtonKind.Danger, icon: FontAwesomeIcon.Stop)) er.Stop();
            Widgets.Tip(er.Status);
            ImGui.SameLine();
        }
        if (Autopilot is { } ap)
        {
            if (Widgets.Button(cfg.AutopilotOn ? "Autopilot: on##ap" : "Autopilot: off##ap", cfg.AutopilotOn ? ButtonKind.Primary : ButtonKind.Secondary))
            {
                cfg.AutopilotOn = !cfg.AutopilotOn;
                if (cfg.AutopilotOn && cfg.LastAutopilot == DateTime.MinValue) cfg.LastAutopilot = DateTime.Now;
                cfg.Save();
            }
            Widgets.Tip($"Starts a run by itself every {cfg.AutopilotHours} h once you've stood still a while (never in combat or duties). " +
                        $"Moving stops it.\n{ap.Status}");
            ImGui.SameLine();
        }
        if (room >= 820)
        {
            if (Widgets.Button("Sale history##hist")) runner.Start(historyOnly: true);
            Widgets.Tip("Open every retainer's Sale History and record the sales on the Sales page, " +
                        "without repricing or ventures.\nAway from a bell, it walks to the nearest one first.");
            ImGui.SameLine();
        }
        int ready = VenturesToDo();
        if (Widgets.Button("Ventures" + (ready > 0 ? $" ({ready})" : "") + "##vent")) runner.Start(ventures: true, market: false);
        if (ImGui.IsItemHovered())
            DrawVentureTooltip(ready > 0
                ? $"Collect and send out {ready} retainer{(ready == 1 ? "" : "s")}: on a Quick Exploration, or the venture you chose on Make gil. Doesn't touch the market. Walks to a summoning bell first when you aren't at one."
                : "Collects finished ventures and sends retainers on a Quick Exploration, or the venture you chose on Make gil. Walks to a summoning bell first when you aren't at one.");
        ImGui.SameLine();
        if (Widgets.Button("Run all retainers", ButtonKind.Primary, icon: FontAwesomeIcon.Play)) runner.Start(ventures: cfg.VenturesDuringRuns);
        Widgets.Tip("Reprice every retainer's listings" +
                    (SellPlan.Any(cfg) ? ", list new lots from your sell list" : "") +
                    (cfg.VenturesDuringRuns ? ", and collect/reassign ventures at the same stop" : "") +
                    ".\nAway from a bell, it walks to one (your bell setting says which).");
    }

    /// <summary>Retainers that have a finished venture (or none, if idle ones get sent out too). From the saved timers.</summary>
    private int VenturesToDo() =>
        cfg.Ventures.Values.Count(v => v.Ready || (cfg.AssignIdleRetainers && v.Idle));

    private static string Clock(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";

    /// <summary>Header countdown: "Next venture 00:23:52" (coloured by progress), or a pulsing "VENTURE BACK".</summary>
    private (string Label, string Value, Vector4 Color, bool Back) VentureSummary()
    {
        if (cfg.Ventures.Count == 0) return ("", "", Theme.Text, false);
        int ready = cfg.Ventures.Values.Count(v => v.Ready);
        if (ready > 0) return ("", ready == 1 ? "VENTURE BACK" : $"{ready} VENTURES BACK", Theme.Good, true);
        var running = cfg.Ventures.Values.Where(v => !v.Idle).ToList();
        if (running.Count == 0) return ("Ventures", "none out", Theme.Amber, false);
        var next = running.OrderBy(v => v.Left).First();
        return ("Next venture", Clock(next.Left), CountdownColor(next), false);
    }

    private readonly Dictionary<uint, int> ventureMinutes = new();

    /// <summary>Red when the venture just left, through amber, to green as it gets close to coming back.</summary>
    private Vector4 CountdownColor(SavedVenture v)
    {
        if (!ventureMinutes.TryGetValue(v.VentureId, out var total))
            ventureMinutes[v.VentureId] = total = GameUi.VentureMinutes(v.VentureId);
        float left = Math.Clamp((float)(v.Left.TotalMinutes / Math.Max(1, total)), 0, 1); // 1 = just sent, 0 = done
        return left > 0.5f
            ? Vector4.Lerp(Theme.Amber, Theme.Red, (left - 0.5f) / 0.5f)
            : Vector4.Lerp(Theme.Good, Theme.Amber, left / 0.5f);
    }

    /// <summary>Done is unmistakable: a green pill that pulses, with a dot, instead of a countdown.</summary>
    private static void VentureBackPill(string text)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var ts = ImGui.CalcTextSize(text);
        float pulse = (MathF.Sin((float)ImGui.GetTime() * 4f) + 1f) * 0.5f;   // 0..1, about twice a second
        var size = new Vector2(ts.X + 26, ts.Y + 6);
        var min = p - new Vector2(0, 3);
        dl.AddRectFilled(min - new Vector2(2, 2) * pulse, min + size + new Vector2(2, 2) * pulse,
                         Theme.U32(Theme.Alpha(Theme.Good, 0.10f + 0.15f * pulse)), 999f);       // soft glow
        dl.AddRectFilled(min, min + size, Theme.U32(Theme.Alpha(Theme.Good, 0.22f + 0.30f * pulse)), 999f);
        dl.AddCircleFilled(min + new Vector2(11, size.Y * 0.5f), 3.5f, Theme.U32(Theme.Good));
        dl.AddText(min + new Vector2(19, 3), Theme.U32(Vector4.Lerp(Theme.Good, new Vector4(1, 1, 1, 1), pulse * 0.6f)), text);
        ImGui.Dummy(size - new Vector2(0, 6));
    }

    /// <summary>Every retainer's venture time, in bell order (soonest highlighted).</summary>
    private void DrawVentureTooltip(string? intro = null)
    {
        ImGui.BeginTooltip();
        if (intro != null)
        {
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 24);
            Widgets.Colored(intro, Theme.TextMuted, wrap: true);
            ImGui.PopTextWrapPos();
            ImGui.Separator();
        }
        Widgets.Colored("VENTURES", Theme.TextFaint);
        if (cfg.Ventures.Count == 0)
        {
            Widgets.Colored("Not known yet: open the summoning bell once.", Theme.TextMuted);
        }
        else
        {
            var soonest = cfg.Ventures.Values.Where(v => !v.Idle && !v.Ready).Select(v => v.Left).DefaultIfEmpty(TimeSpan.MaxValue).Min();
            float pulse = (MathF.Sin((float)ImGui.GetTime() * 4f) + 1f) * 0.5f;
            foreach (var (id, v) in cfg.Ventures.OrderBy(x => x.Value.Order))
            {
                var name = cfg.RetainerNames.TryGetValue(id, out var n) ? n : "Retainer";
                Widgets.Colored(name, Theme.Text);
                ImGui.SameLine(130);
                if (v.Idle) Widgets.Colored("No venture", Theme.Amber);
                else if (v.Ready)
                {
                    var dp = ImGui.GetCursorScreenPos();
                    float lh = ImGui.GetTextLineHeight();
                    ImGui.GetWindowDrawList().AddCircleFilled(dp + new Vector2(4, lh * 0.5f), 3.5f, Theme.U32(Theme.Good));
                    ImGui.SetCursorScreenPos(dp + new Vector2(12, 0));
                    Widgets.Colored("BACK", Vector4.Lerp(Theme.Good, new Vector4(1, 1, 1, 1), pulse * 0.6f));
                }
                else
                {
                    Widgets.Colored(Clock(v.Left), CountdownColor(v));
                    if (v.Left == soonest) { ImGui.SameLine(); Widgets.Colored("next", Theme.TextFaint); }
                }
            }
        }
        ImGui.EndTooltip();
    }

    private (int Total, int Done, int Repriced, int Flagged) Totals()
    {
        lock (runner.Board.Lock)
        {
            var secs = runner.Board.Sections
                .Where(s => s.State != SectionState.Skipped)
                .Where(s => !runner.Running || runner.InRun(s))
                .ToList();
            // A re-check run counts only the items it's looking for.
            var targets = runner.Running ? runner.Targets : null;
            return (
                targets != null
                    ? secs.Sum(s => targets.TryGetValue(s.Name, out var t) ? t.Count : 0)
                    : secs.Sum(s => Math.Max(s.ListedCount, s.Rows.Count(r => r.State != RowState.Gone))),
                secs.Sum(s => s.DoneCount),
                secs.Sum(s => s.Count(RowState.Repriced)),
                secs.Sum(s => s.Count(RowState.Flagged)));
        }
    }

    // ================================================================== sidebar

    // Wide enough for "Ignores & approvals" with its count.
    protected override float NavWidth => 222;

    protected override void DrawNav()
    {
        NavSection("Sell");
        Entry(Page.Sell, "Sell", FontAwesomeIcon.Store, runner.LastPlan.Count(a => a.Kind != SellKind.Wait));
        if (Profit != null) Entry(Page.MakeGil, "Make gil", FontAwesomeIcon.Coins);

        NavSection("Market");
        int listings;
        lock (runner.Board.Lock) listings = runner.Board.Sections.Sum(s => s.Rows.Count(r => r.State != RowState.Gone));
        Entry(Page.Listings, "Listings", FontAwesomeIcon.Tags, Math.Max(listings, cfg.Listings.Values.Sum(l => l.Count)));
        int errs = ErrorRows().Count;
        Entry(Page.Flags, "Flags", FontAwesomeIcon.Flag, cfg.Flags.Count + errs, cfg.Flags.Count == 0 && errs > 0 ? Theme.Red : Theme.Amber);
        Entry(Page.Undercuts, "Undercuts", FontAwesomeIcon.ArrowDown, undercuts.All.Count, Theme.Red);
        Entry(Page.History, "History", FontAwesomeIcon.History, Store.Runs.Count);
        Entry(Page.Sales, "Sales", FontAwesomeIcon.ChartLine);
        if (Gc != null) Entry(Page.GcSeals, "GC seals", FontAwesomeIcon.Medal, cfg.GcOrders.Count(o => !o.Finished), Theme.Blue);
        Entry(Page.SlowSellers, "Slow sellers", FontAwesomeIcon.HourglassHalf);

        NavSection("Setup");
        Entry(Page.SellRules, "Sell rules", FontAwesomeIcon.ListUl, cfg.SellList.Count(r => r.Active) + cfg.CategoryRules.Count(c => c.Active) + (cfg.EverythingElse.Active ? 1 : 0));
        int ruleCount = cfg.Rules.Count(r => r.Value.Kind == ItemRuleKind.Ignore)
                      + cfg.IgnoredOffers.Sum(x => x.Value.Count) + cfg.Approvals.Count;
        Entry(Page.Rules, "Ignores & approvals", FontAwesomeIcon.Ban, ruleCount);
        Entry(Page.Plugins, "Plugins", FontAwesomeIcon.PuzzlePiece, MissingRequired(), Theme.Red);
        Entry(Page.Console, "Console", FontAwesomeIcon.Terminal);
        Entry(Page.Settings, "Settings", FontAwesomeIcon.Cog);

        NavSection("Help & support");
        Entry(Page.Report, "Report a problem", FontAwesomeIcon.Bug);
        NavLink("Discord", "https://discord.gg/UsTnrZvrsK", FontAwesomeIcon.Comments);
        NavLink("Buy Me a Coffee", "https://buymeacoffee.com/seruthei", FontAwesomeIcon.Coffee);
        NavLink("Patreon", "https://www.patreon.com/seruthei", FontAwesomeIcon.Heart);
    }

    private void Entry(Page p, string label, FontAwesomeIcon icon, int count = -1, Vector4? badge = null)
    {
        if (!Nav(label, icon, page == p && item == null, count, badge)) return;
        page = p;
        item = null;
        undercutRetainer = null;
    }

    // ================================================================== content

    // History has its own two scroll panes, so the outer area doesn't scroll there.
    protected override ImGuiWindowFlags PageFlags => page == Page.History && item == null
        ? ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse : ImGuiWindowFlags.None;

    protected override void BeforePage()
    {
        // Scrolling yourself (wheel or the scrollbar) stops following the item being checked.
        if (followCursor && ImGui.IsWindowHovered())
        {
            var io = ImGui.GetIO();
            var wp = ImGui.GetWindowPos();
            var ws = ImGui.GetWindowSize();
            bool onBar = ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
                         io.MousePos.X >= wp.X + ws.X - ImGui.GetStyle().ScrollbarSize - 4;
            if (io.MouseWheel != 0 || onBar) { followCursor = false; jumpRequested = false; }
        }
        if (scrollTopRequested)
        {
            ImGui.SetScrollY(0);
            scrollTopRequested = false;
        }
    }

    protected override void DrawPage(float width)
    {
        if (item != null) { DrawItemPage(item, width); return; }
        switch (page)
        {
            case Page.Sell: DrawSell(width); break;
            case Page.MakeGil: if (Profit != null) ProfitPage.Draw(Profit, MapGather, cfg, width,v => { cfg.FarRegions = v; cfg.Save(); }); break;
            case Page.Listings: DrawListings(width); break;
            case Page.Undercuts: DrawUndercuts(width); break;
            case Page.Flags: DrawFlags(width); break;
            case Page.History: DrawHistory(width); break;
            case Page.Sales: DrawSales(width); break;
            case Page.SlowSellers: DrawSlowSellers(width); break;
            case Page.GcSeals: if (Gc != null) GcSealsPage.Draw(cfg, Gc, Errands, width); break;
            case Page.SellRules: DrawSellRules(width); break;
            case Page.Rules: DrawRules(width); break;
            case Page.Plugins: DrawPlugins(width); break;
            case Page.Console: DrawConsole(width); break;
            case Page.Report: DrawReport(width); break;
            case Page.Settings: SettingsTab.Draw(cfg, Store, width, Universalis, Profit); break;
        }
    }

    // ================================================================== listings

    private static string PageName(Page p) => p switch
    {
        Page.Rules => "Ignores & approvals",
        Page.GcSeals => "GC seals",
        Page.MakeGil => "Make gil",
        Page.SlowSellers => "Slow sellers",
        Page.SellRules => "Sell rules",
        _ => p.ToString(),
    };

    private float FadeFor(DateTime? lastChecked) =>
        Board.FreshnessOf(lastChecked, cfg) == Freshness.Fresh ? 1f : StaleAlpha;

    private static Vector4 VerdictColor(Verdict v) => v switch
    {
        Verdict.Undercut => Theme.Good,
        Verdict.AlreadyCheapest => Theme.Teal,
        Verdict.NoCompetition => Theme.TextMuted,
        _ => Theme.Amber,
    };

    private static Vector4 StateColor(RowState s) => s switch
    {
        RowState.Checking => Theme.Blue,
        RowState.Repriced => Theme.Good,
        RowState.Cheapest => Theme.Teal,
        RowState.NoCompetition => Theme.TextMuted,
        RowState.Flagged => Theme.Amber,
        RowState.Error => Theme.Red,
        RowState.Ignored or RowState.Skipped or RowState.Gone => Theme.TextFaint,
        _ => Theme.TextMuted,
    };

    private static string StateLabel(RowState s) => s switch
    {
        RowState.Pending => "Waiting",
        RowState.Checking => "Checking",
        RowState.Repriced => "Repriced",
        RowState.Cheapest => "Cheapest",
        RowState.NoCompetition => "No competition",
        RowState.Flagged => "Flagged",
        RowState.Ignored => "Ignored",
        RowState.Skipped => "Skipped",
        RowState.Error => "Error",
        RowState.Gone => "Sold / pulled",
        _ => s.ToString(),
    };

}
