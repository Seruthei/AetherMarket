using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using AetherMarket.Windows;

namespace AetherMarket;

public sealed class Plugin : IDalamudPlugin
{
    private const string Cmd = "/aethermarket";
    private const string CmdShort = "/am";

    private readonly Configuration cfg;
    private readonly MarketCapture capture;
    private readonly Runner runner;
    private readonly Undercuts undercuts;
    private readonly UniversalisWatcher universalis;
    private readonly WindowSystem windows = new("AetherMarket");
    private readonly MainWindow main;
    private readonly BellPanel bellPanel;
    private readonly ManualSell manualSell;
    private readonly GcSeals gcSeals;
    private readonly ProfitBoard profit;
    private readonly MapGather mapGather;
    private readonly VentureColors ventureColors;
    private readonly Errands errands;
    private readonly Safety safety;
    private readonly Autopilot autopilot;
    private readonly IDtrBarEntry dtr;
    private readonly Ipc ipc;
    private DateTime nextTick = DateTime.MinValue;
    private int lastUndercutCount = -1;

    public Plugin(IDalamudPluginInterface pi)
    {
        pi.Create<Services>();
        ECommonsMain.Init(pi, this);
        Fonts.Init(pi);

        cfg = pi.GetPluginConfig() as Configuration ?? new Configuration();
        int migrated = cfg.MigrateTrustRules();
        if ((cfg.CleanNames() | cfg.LowerSpendLimits()) && migrated == 0) cfg.Save();
        if (migrated > 0)
        {
            cfg.Save();
            Services.Log.Information($"Turned {migrated} old Trust rule(s) into one-time approvals");
        }
        GameText.Cfg = cfg;
        DataCenters.Cfg = cfg;
        UI.ItemIcon.Cfg = cfg;
        GameIcon.Enabled = cfg.ShowItemIcons;
        capture = new MarketCapture();
        var store = new Store(pi.GetPluginConfigDirectory());
        runner = new Runner(cfg, capture, store);
        undercuts = new Undercuts(cfg, store);
        universalis = new UniversalisWatcher(cfg, store, undercuts);
        main = new MainWindow(cfg, runner, undercuts) { Universalis = universalis };
        bellPanel = new BellPanel(cfg, runner, undercuts, main);
        manualSell = new ManualSell(cfg, runner);
        errands = new Errands(cfg, runner);
        main.Errands = errands;
        gcSeals = new GcSeals(cfg);
        errands.Gc = gcSeals;
        main.Gc = gcSeals;
        Runner.SealsFor = gcSeals.SealsFor;
        profit = new ProfitBoard(cfg);
        main.Profit = profit;
        mapGather = new MapGather(cfg, errands, profit);
        main.MapGather = mapGather;
        errands.Maps = mapGather;
        ventureColors = new VentureColors(cfg, profit);
        safety = new Safety(cfg, runner, errands);
        autopilot = new Autopilot(cfg, runner);
        main.Autopilot = autopilot;
        ipc = new Ipc(cfg, runner);
        UiTrace.Start(() => runner.Running || Errands.Active, () => runner.Running ? runner.Status : errands.Status);
        Sales.Init(cfg, store, runner.Board, pi.GetPluginConfigDirectory());
        Sales.Recorded += s => RunLog.Add("Sales", $"Sold {s.Name}{(s.Hq ? " (HQ)" : "")} ×{s.Quantity} on {s.Retainer} for {s.Net:N0} gil");
        Sales.Recorded += s =>
        {
            if (cfg.NotifySales) Notify.Send(cfg, $"Sold {s.Name}{(s.Hq ? " (HQ)" : "")} ×{s.Quantity} on {s.Retainer} for {s.Net:N0} gil");
        };
        runner.Ended += clean =>
        {
            if (!cfg.NotifyRuns) return;
            var status = runner.Status;
            if (status.StartsWith("Error") || status.StartsWith("Couldn't")) Notify.Urgent(cfg, $"The run broke off. {status}");
            else if (clean && cfg.Flags.Count > 0)
                Notify.Send(cfg, $"{status}\n{cfg.Flags.Count} item{(cfg.Flags.Count == 1 ? " is" : "s are")} flagged and waiting for you on the Flags page.");
        };
        Privacy.Cfg = cfg;
        Services.ClientState.Login += OnLogin;
        windows.AddWindow(main);
        windows.AddWindow(bellPanel);
        windows.AddWindow(new SellListOverlay(cfg, runner));

        var help = new CommandInfo(OnCommand)
        {
            HelpMessage = "Open AetherMarket (also /am). 'run' starts at the bell, 'sell' runs and lists from your sell list, " +
                          "'ventures' does only ventures, 'history' only reads each retainer's sale history, 'read' only reads what's listed, " +
                          "'undercuts' shows undercut items, 'maps' opens map gathering, 'stop' stops, 'pause' pauses, 'autopilot' turns autopilot on or off, " +
                          "'look' prints what a run would sell, 'report' reports a problem,'mbstatus' prints what's going on.",
        };
        Services.Commands.AddHandler(Cmd, help);
        Services.Commands.AddHandler(CmdShort, new CommandInfo(OnCommand) { ShowInHelp = false });

        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "RetainerList", OnBellOpened);
        capture.Viewed += OnMarketViewed;

        dtr = Services.DtrBar.Get("AetherMarket");
        dtr.OnClick = _ => main.ToggleUndercuts();
        dtr.Shown = false;
        Services.Framework.Update += OnUpdate;

        pi.UiBuilder.Draw += windows.Draw;
        pi.UiBuilder.Draw += DrawRetainerNotes;
        pi.UiBuilder.OpenMainUi += () => main.IsOpen = true;
        Updates.Start(pi, "https://raw.githubusercontent.com/Seruthei/AetherMarket/main/repo.json", Services.Chat, Services.Notifications,
                      Services.Framework, Services.Log, "Wait for a run to end first: updating reloads the plugin.");
        pi.UiBuilder.OpenConfigUi += () => main.IsOpen = true;
        RunLog.Open();
    }

    /// <summary>
    /// Your retainer notes, written just right of each name on the game's retainer list (behind any AetherMarket
    /// window). Hidden while a retainer's menu or speech bubble is over the list.
    /// </summary>
    private void DrawRetainerNotes()
    {
        if (!cfg.ShowRetainerNotes || cfg.RetainerNotes.Count == 0) return;
        if (!GameUi.IsReady("RetainerList") || GameUi.IsOpen("SelectString") || GameUi.IsOpen("Talk")) return;
        var byName = cfg.RetainerNames.Where(kv => cfg.RetainerNotes.TryGetValue(kv.Key, out var n) && !string.IsNullOrWhiteSpace(n))
                                      .ToDictionary(kv => kv.Value, kv => cfg.RetainerNotes[kv.Key].Trim(), StringComparer.OrdinalIgnoreCase);
        if (byName.Count == 0) return;
        var dl = Dalamud.Bindings.ImGui.ImGui.GetBackgroundDrawList();
        var font = Dalamud.Bindings.ImGui.ImGui.GetFont();
        foreach (var (name, after, height, scale) in GameUi.RetainerNameSpots(byName.Keys))
        {
            var note = byName[name];
            float size = Math.Clamp(height * 0.62f, 11f, 22f);
            var ts = Dalamud.Bindings.ImGui.ImGui.CalcTextSize(note) * (size / Dalamud.Bindings.ImGui.ImGui.GetFontSize());
            var p = new System.Numerics.Vector2(after.X + 10 * scale, after.Y - ts.Y / 2f);
            dl.AddRectFilled(p - new System.Numerics.Vector2(5, 1), p + ts + new System.Numerics.Vector2(5, 1),
                             Theme.U32(new System.Numerics.Vector4(0.07f, 0.09f, 0.14f, 0.72f)), 4);
            dl.AddText(font, size, p, Theme.U32(Theme.Teal), note);
        }
    }

    /// <summary>Opened the window already during this visit to the bell.</summary>
    private bool openedThisBellVisit;
    private bool wasAtBell;

    /// <summary>
    /// The bell list re-opens every time you come back from a retainer, so only open the window
    /// the first time per visit. The visit ends when the game says you've left the bell.
    /// </summary>
    private void OnBellOpened(AddonEvent type, AddonArgs args)
    {
        if (openedThisBellVisit) return;
        openedThisBellVisit = true;
        if (!cfg.OpenOnBell || runner.Running || main.IsOpen) return;
        main.IsOpen = true;
    }

    /// <summary>Market board pages you opened yourself: keep them if it's an item you're selling.</summary>
    private void OnMarketViewed(uint itemId, List<SeenOffer> offers)
    {
        if (!cfg.WatchMarketViews || runner.Running) return;
        var mine = cfg.Listings.Keys.ToHashSet();
        bool any = false;
        foreach (var hq in new[] { false, true })
        {
            var key = Configuration.Key(itemId, hq);
            // Only items you actually have listed (as this quality).
            var listing = cfg.Listings.SelectMany(kv => kv.Value.Select(l => (Ret: kv.Key, L: l)))
                                      .FirstOrDefault(x => x.L.ItemId == itemId && x.L.IsHq == hq);
            if (listing.L == null) continue;

            var copy = offers.Select(o => new SeenOffer
            {
                ListingId = o.ListingId, RetainerId = o.RetainerId, RetainerName = o.RetainerName,
                Price = o.Price, Quantity = o.Quantity, IsHq = o.IsHq, IsMine = mine.Contains(o.RetainerId),
            }).ToList();

            runner.Store.Markets.TryGetValue(key, out var old);
            runner.Store.RecordMarket(key, new ItemMarket
            {
                ItemId = itemId, IsHq = hq, Name = listing.L.Name,
                Retainer = cfg.RetainerNames.TryGetValue(listing.Ret, out var rn) ? rn : old?.Retainer ?? "",
                MyPrice = listing.L.Price, MyQuantity = listing.L.Quantity, Captured = DateTime.Now,
                Offers = copy, Sales = old?.Sales ?? new(),
            });
            any = true;
        }
        if (any)
        {
            runner.Store.SaveMarketsSoon();
            undercuts.Invalidate();
        }
    }

    private void OnUpdate(IFramework fw)
    {
        bool atBell = Services.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell];
        if (wasAtBell && !atBell)
        {
            openedThisBellVisit = false;
            if (cfg.CloseOnBellLeave && main.IsOpen && !runner.Running) main.IsOpen = false;
        }
        wasAtBell = atBell;
        safety.Tick();
        autopilot.Tick();
        if (DateTime.Now < nextTick) return;
        nextTick = DateTime.Now.AddSeconds(1);
        runner.Store.Tick();
        universalis.Tick(runner.Running);
        mapGather.Tick();
        errands.Tick();
        Sales.Tick();
        PriceBook.Tick();
        Notify.Tick(cfg);
        if (Services.ObjectTable.LocalPlayer is { } me)
        {
            Privacy.Character = me.Name.TextValue;
            Privacy.HomeWorld = Errands.WorldName(true);
        }
        RememberVentures();
        profit.Tick();
        RunLog.Watch("Run", runner.Status);
        RunLog.Watch("Errand", errands.Status);
        RunLog.Watch("Autopilot", autopilot.Status);
        if (mapGather.Status.Length > 0) RunLog.Watch("Maps", mapGather.Status);
        cfg.SaveIfChanged();

        int n = undercuts.All.Count;
        dtr.Shown = cfg.ShowUndercutsInBar && n > 0;
        if (n != lastUndercutCount)
        {
            lastUndercutCount = n;
            dtr.Text = new SeStringBuilder().AddText($"{n} undercut{(n == 1 ? "" : "s")}").Build();
            var byRet = undercuts.All.GroupBy(u => u.Retainer).Select(g => $"{g.Key}: {g.Count()}");
            dtr.Tooltip = new SeStringBuilder().AddText("AetherMarket · click to open or close\n" + string.Join("\n", byRet)).Build();
        }
    }

    /// <summary>Copies the game's retainer venture timers into the config whenever they change.</summary>
    private void RememberVentures()
    {
        var rs = GameUi.GetRetainers();
        if (rs.Count == 0) return; // retainer data not loaded (e.g. right after login, before any bell)
        bool changed = false;
        for (int i = 0; i < rs.Count; i++)
        {
            var r = rs[i];
            if (!cfg.Ventures.TryGetValue(r.Id, out var v) || v.VentureId != r.VentureId || v.Complete != r.VentureComplete || v.Order != i)
            {
                cfg.Ventures[r.Id] = new SavedVenture { VentureId = r.VentureId, Complete = r.VentureComplete, Order = i };
                changed = true;
            }
            if (!cfg.RetainerNames.TryGetValue(r.Id, out var n) || n != r.Name) { cfg.RetainerNames[r.Id] = r.Name; changed = true; }
            var me = Services.ObjectTable.LocalPlayer?.Name.TextValue ?? "";
            if (me.Length > 0 && (!cfg.RetainerOwners.TryGetValue(r.Id, out var o) || o != me)) { cfg.RetainerOwners[r.Id] = me; changed = true; }
        }
        // Retainers that were dismissed (this character's only: the bell lists one character's retainers).
        var meNow = Services.ObjectTable.LocalPlayer?.Name.TextValue ?? "";
        foreach (var gone in cfg.Ventures.Keys.Where(id => rs.All(r => r.Id != id) &&
                     (!cfg.RetainerOwners.TryGetValue(id, out var o) || o == meNow)).ToList())
        {
            cfg.Ventures.Remove(gone);
            changed = true;
        }
        if (changed) cfg.Save();
    }

    private void OnLogin()
    {
        if (cfg.OpenOnLogin) main.IsOpen = true;
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "run":
            case "start":
                main.IsOpen = true;
                runner.Start(ventures: cfg.VenturesDuringRuns);
                break;
            case "sell":
                main.IsOpen = true;
                runner.Start(ventures: cfg.VenturesDuringRuns, sell: true);
                break;
            case "read":
                main.IsOpen = true;
                runner.Start(readOnly: true);
                break;
            case "autopilot":
                cfg.AutopilotOn = !cfg.AutopilotOn;
                cfg.Save();
                Services.Chat.Print($"[AetherMarket] Autopilot {(cfg.AutopilotOn ? $"on: a run every {cfg.AutopilotHours} h" : "off")}.");
                break;
            case "look":
                var plan = runner.PlanNow();
                if (plan.Count == 0) Services.Chat.Print("[AetherMarket] Your sell rules pick nothing in your bags right now.");
                foreach (var a in plan)
                    Services.Chat.Print($"[AetherMarket] {a.Item.Name}{(a.Item.Hq ? " (HQ)" : "")} ×{a.Item.Quantity}: {a.Kind} · {a.Why}");
                break;
            case "mbstatus":
                Services.Chat.Print($"[AetherMarket] Run: {runner.Status}");
                Services.Chat.Print($"[AetherMarket] Errands: {errands.Status} · Autopilot: {autopilot.Status}");
                var today = Sales.Since(DateTime.Today);
                Services.Chat.Print($"[AetherMarket] Today: {today.Net:N0} gil from {today.Listings} sale(s); {cfg.Listings.Values.Sum(l => l.Count)} listing(s) up.");
                break;
            case "ventures":
            case "venture":
                main.IsOpen = true;
                runner.Start(ventures: true, market: false);
                break;
            case "history":
            case "sales":
                main.IsOpen = true;
                runner.Start(historyOnly: true);
                break;
            case "undercuts":
            case "undercut":
                main.OpenUndercuts();
                break;
            case "maps":
            case "map":
                main.OpenMapGathering();
                break;
            case "report":
                main.OpenReport();
                break;
            case "stop":
                runner.Stop();
                errands.Stop();
                mapGather.Stop();
                break;
            case "pause":
                runner.Paused = !runner.Paused;
                break;
            default:
                main.Toggle();
                break;
        }
    }

    public void Dispose()
    {
        Services.Framework.Update -= OnUpdate;
        ipc.Dispose();
        universalis.Dispose();
        manualSell.Dispose();
        UiTrace.Stop();
        gcSeals.Dispose();
        ventureColors.Dispose();
        mapGather.Dispose();
        profit.Dispose();
        safety.Dispose();
        errands.Dispose();
        Sales.Dispose();
        Services.ClientState.Login -= OnLogin;
        dtr.Remove();
        capture.Viewed -= OnMarketViewed;
        Services.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, "RetainerList", OnBellOpened);
        runner.Dispose();
        runner.Store.SaveAll();
        cfg.SaveIfChanged();
        Store.Flush();
        capture.Dispose();
        Services.Commands.RemoveHandler(Cmd);
        Services.Commands.RemoveHandler(CmdShort);
        Services.PluginInterface.UiBuilder.Draw -= windows.Draw;
        Services.PluginInterface.UiBuilder.Draw -= DrawRetainerNotes;
        windows.RemoveAllWindows();
        Updates.Stop();
        RunLog.Close();
        Fonts.Dispose();
        ECommonsMain.Dispose();
    }
}
