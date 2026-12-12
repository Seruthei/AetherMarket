using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace AetherMarket.Windows;

public static class SettingsTab
{
    private const int MaxGil = 999_999_999;
    private static readonly SettingsForm Form = new();
    private static string notifyNote = "";

    public static void Draw(Configuration c, Store store, float width, UniversalisWatcher? uni = null, ProfitBoard? profit = null)
    {
        var f = Form;
        Widgets.PageTitle("Settings");
        f.Begin(width);

        f.Section("Selling", FontAwesomeIcon.Store, () =>
        {
            f.Toggle("Runs list and vendor what my sell rules pick", c.SellOnRuns, v => c.SellOnRuns = v,
                     "After repricing a retainer, new lots go up from your bags (Sell rules), stale ones come back and junk goes to the NPC. Off: runs only reprice.");
            f.Toggle("Also sell from the armoury chest", c.SellFromArmoury, v => c.SellFromArmoury = v);
            f.Toggle("Also sell crystals", c.SellCrystals, v => c.SellCrystals = v);
            f.Toggle("Move sell-list items from the saddlebag first", c.SellFromSaddlebag, v => c.SellFromSaddlebag = v,
                     "Only once the saddlebag has been opened this session (the game doesn't load it before). Needs free bag slots.");
            f.Toggle("Keep items I crafted", c.KeepCrafted, v => c.KeepCrafted = v, "Category rules and vendor junk leave them alone. Items you put on the sell list yourself still go.");
            f.Toggle("Keep items in my gear sets", c.KeepGearsetItems, v => c.KeepGearsetItems = v);
            f.Number("Hold on to gear that turns in for at least (GC seals)", c.KeepGearSeals, v => c.KeepGearSeals = v, 0, 100_000, "0 = off. Gear you could turn in for this many seals or more stays.");
        }, "How runs handle what's in your bags. The plan is on the Sell page; Sell rules shape it.");

        f.Section("Autopilot", FontAwesomeIcon.Robot, () =>
        {
            f.Toggle("Autopilot on", c.AutopilotOn, v => c.AutopilotOn = v,
                     "Starts a run by itself (walking to a bell first). Never in combat, duties, cutscenes or while crafting or gathering. /am autopilot turns it on or off.");
            f.Choice("Every", c.AutopilotHours switch { 1 => 0, 4 => 2, _ => 1 }, v => c.AutopilotHours = v switch { 0 => 1, 2 => 4, _ => 2 }, ["1 hour", "2 hours", "4 hours"], sub: true);
            f.Number("Once I've stood still for (seconds)", c.AutopilotIdleSeconds, v => c.AutopilotIdleSeconds = v, 10, 3600, sub: true);
            f.Toggle("Also right after AutoRetainer finishes", c.AutopilotAfterAutoRetainer, v => c.AutopilotAfterAutoRetainer = v, "Needs AutoRetainer.", sub: true);
            f.Toggle("Skip retainers with nothing to do", c.AutopilotOnlyNeeded, v => c.AutopilotOnlyNeeded = v,
                     "Skips retainers with nothing undercut, nothing to list or return, and no venture back.", sub: true);
            f.Toggle("Stop if I move", c.AutopilotStopOnMove, v => c.AutopilotStopOnMove = v, "Moving away from the bell during an autopilot run stops it.", sub: true);
        });

        f.Section("Price", FontAwesomeIcon.Tag, () =>
        {
            f.Number("Undercut by (gil)", c.UndercutAmount, v => c.UndercutAmount = v, 1, MaxGil, "The gap between your price and the cheapest other seller.");
            f.Toggle("Match quality", c.MatchQuality, v => c.MatchQuality = v, "HQ listings only compete with HQ sellers, NQ with NQ.");
            f.Toggle("Raise my price when I'm the cheapest", c.RaiseWhenCheapest, v => c.RaiseWhenCheapest = v,
                     "Go up to just under the next seller that counts (ignored and bait listings left out). E.g. you're at 601 and the next seller is at 985: yours goes to 984.");
        });

        f.Section("Guards", FontAwesomeIcon.ShieldAlt, () =>
        {
            f.Toggle("Guards on", c.GuardsEnabled, v => c.GuardsEnabled = v, "Turn off to undercut everything blindly (not recommended).");
            f.Number("Step limit %", c.StepLimitPercent, v => c.StepLimitPercent = v, 1, 100, "Never drop more than this % from your current price in one pass. Bigger drops get flagged.");
            if (c.RaiseWhenCheapest)
                f.Number("Raise limit %", c.RaiseLimitPercent, v => c.RaiseLimitPercent = v, 0, 10000,
                         "Never raise more than this % in one pass. Bigger raises get flagged for you to approve. Separate from the step limit. 0 = no limit.");
            f.Number("Too-high listings: top sale + %", c.OverTopSalePercent, v => c.OverTopSalePercent = v, 0, 1000,
                     "Listings far above what an item usually sells for (999,999,999 and the like, or anything more than the raise limit above it) don't count as a price for a new listing. " +
                     "If they're the only other listings, yours goes up at this % over the highest recent sale instead of just under them.");
            f.Number("Floor % of recent median", c.FloorPercent, v => c.FloorPercent = v, 0, 100, "Never go below this % of the median recent sale price. 0 = off.");
            f.Number("Sales needed for floor", c.MinHistoryForFloor, v => c.MinHistoryForFloor = v, 1, 20, "With fewer recent sales than this, the floor isn't applied.");
            f.Number("Bait filter %", c.BaitPercent, v => c.BaitPercent = v, 0, 95, "Ignore a cheapest listing that is more than this % below the next one. 0 = off.");
            f.Toggle("Cheap-item rule", c.CheapRuleEnabled, v => c.CheapRuleEnabled = v,
                     "Cheap listings just follow the market: no step limit, no floor, no flag. " +
                     "They're only flagged if the undercut would take them below the % of their current price (so nothing slides to 1 gil). " +
                     "The bait filter still applies.");
            if (c.CheapRuleEnabled)
            {
                f.Number("Applies under (gil)", c.CheapRuleUnder, v => c.CheapRuleUnder = v, 1, MaxGil, "Your current price must be below this.", 100, sub: true);
                f.Number("Don't go below (% of current price)", c.CheapRuleMinPercent, v => c.CheapRuleMinPercent = v, 1, 100,
                         "E.g. 75: a 4,000 listing undercuts freely down to 3,000; a lower undercut is flagged instead.", sub: true);
            }
            f.Number("Price-war check every (hours)", c.PriceWarHours, v => c.PriceWarHours = v, 1, 72,
                     "An item you pause on Slow sellers → Price wars is left alone and checked once every this many hours, until it sells.");
            f.Select("When a guard trips", (int)c.OnGuardTrip, v => c.OnGuardTrip = (GuardAction)v, ["Hold price and flag", "Drop as far as allowed and flag"]);
        }, "A drop that trips a guard is flagged for you to approve. Approving lets it through once.");

        f.Section("Runs", FontAwesomeIcon.Play, () =>
        {
            f.Number("Max reprices per run", c.MaxRepricesPerRun, v => c.MaxRepricesPerRun = v, 1, 100_000);
            f.Number("Checks before \"no other sellers\"", c.EmptyChecks, v => c.EmptyChecks = v, 1, 5,
                     "When a price check comes back with no listings, how many checks in a row must say the same before AetherMarket believes nobody else sells it.\n" +
                     "1: quickest, but a busy server can send an empty page that only looks like no sellers, and the item would be priced as if it had none.\n" +
                     "2 (the default) or more: a little slower for those items, and surer. Each extra check costs about 2 to 3 seconds.");
            f.Number("Don't ask again within (minutes)", c.SkipFreshMinutes, v => c.SkipFreshMinutes = v, 0, 240,
                     "What makes a run slow is the game's server: it only answers a price check every 2 to 3 seconds. So a full run leaves out the checks it doesn't need.\n" +
                     "If an item's listings were seen within this many minutes (by a run, by you on a market board, or by Universalis) and you were the cheapest, " +
                     "its price is left as it is without asking again. The row says so.\n" +
                     "Anything that looked undercut, is flagged or was approved is always checked live, and so is everything on a re-check from the Undercuts page.\n" +
                     "The same item on a second retainer isn't asked for twice within this time either.\n0 = ask about everything, every run.");
            f.Toggle("Print flags to chat", c.PrintFlagsToChat, v => c.PrintFlagsToChat = v);
            f.Number("Stale after (hours)", (float)c.StaleAfterHours, v => c.StaleAfterHours = v, 0.1f, 10_000f, "A listing whose market hasn't been checked for this long is dimmed and tagged STALE.");
        });

        f.Section("Ventures and retainers", FontAwesomeIcon.Users, () =>
        {
            f.Toggle("Do ventures during \"Run all retainers\"", c.VenturesDuringRuns, v => c.VenturesDuringRuns = v,
                     "Collect and reassign at the same stop as the repricing, so one pass does both.");
            f.Toggle("Send out retainers that have no venture", c.AssignIdleRetainers, v => c.AssignIdleRetainers = v,
                     "Off: only retainers with a finished venture get one.");
            if (c.RetainerVentures.Count == 0) f.Note("Every retainer goes on Quick Explorations. Choose others on Make gil → Retainer ventures.");
            else
                f.Button($"{c.RetainerVentures.Count} retainer{(c.RetainerVentures.Count == 1 ? " goes" : "s go")} on a venture you chose", "All back to Quick Exploration",
                         () => { c.RetainerVentures.Clear(); c.Save(); profit?.Changed(); }, sub: true);
            f.Toggle("Color the game's Ventures window by profit", c.ColorVentures, v => c.ColorVentures = v,
                     "Ranked for the retainer you have open, the same way as Make gil's retainer page. " +
                     "Gold: the best one. Green: the next four. Gray: needs better gear, not gathered by you yet, or doesn't sell. " +
                     "Level ranges on the left are gold or green when they hold one of those.\n" +
                     "Prices come from universalis.app. Sends only your home world's name and item IDs.");
            f.Toggle("Check sale history during \"Run all retainers\"", c.CheckSaleHistory, v => c.CheckSaleHistory = v,
                     "Records every retainer's sales on the Sales page. Opens Sale History on each one, also those with nothing listed any more. " +
                     "Catches sales the chat message and Universalis missed (e.g. during duties). Each sale counts once. " +
                     "Adds a few seconds per retainer.\n" +
                     "The \"Sale history\" button (or /am history) does just this, any time, whatever this is set to.");
            f.Toggle("Withdraw gil while checking sale history", c.WithdrawGilWithHistory, v => c.WithdrawGilWithHistory = v,
                     "After reading a retainer's sale history, takes all the gil it holds (Entrust or withdraw gil). " +
                     "Works on full runs with sale history on and on the \"Sale history\" button. " +
                     "Skips retainers with no gil, and stops short of the 999,999,999 gil cap.");
        }, "Finished ventures are collected and the retainer is sent out again: on a Quick Exploration, or the venture you chose on Make gil → Retainer ventures. The Ventures button in the header does only this.");

        f.Section("Undercut alerts", FontAwesomeIcon.Bell, () =>
        {
            f.Toggle("Show undercuts in the server info bar", c.ShowUndercutsInBar, v => c.ShowUndercutsInBar = v,
                     "\"N undercuts\" next to the clock. Click it to open the Undercuts page. Hidden when there are none.");
            f.Toggle("Show the undercut panel next to the retainer list", c.ShowBellPanel, v => c.ShowBellPanel = v,
                     "A small panel beside the summoning bell list showing which retainers are undercut.");
            f.Toggle("Show my retainer notes on the retainer list", c.ShowRetainerNotes, v => c.ShowRetainerNotes = v,
                     "Your note for each retainer is written after its name on the game's list. " +
                     "Set it in the NOTE column of the panel beside the bell list, e.g. Ingots/Ore/Stone.");
            f.Toggle("Use market board pages I open", c.WatchMarketViews, v => c.WatchMarketViews = v,
                     "When you look up an item you're selling on the market board, its listings are saved so undercuts show up between runs.");
            f.Toggle("Check Universalis in the background", c.UseUniversalis, v => c.UseUniversalis = v,
                     "Asks universalis.app for current listings of the items you sell. Sends only your home world's name and those item IDs.\n" +
                     "Universalis only knows what players with an uploader plugin have seen, so it can lag behind the game a little. " +
                     "Newer data from your runs or your own market board views always wins.");
            if (!c.UseUniversalis) return;
            f.Number("Minutes between checks", c.UniversalisMinutes, v => c.UniversalisMinutes = v, 2, 120, sub: true);
            if (uni != null)
                f.Custom("Universalis check now", () =>
                {
                    var last = uni.LastCheck is DateTime t ? $"Last check {Board.Ago(t)}: {uni.LastResult}" : uni.LastResult;
                    Widgets.Colored(uni.Busy ? "Checking…" : last, uni.LastResult.StartsWith("Failed") ? Theme.Amber : Theme.TextMuted);
                    ImGui.SameLine();
                    if (Widgets.SmallButton("Check now")) uni.CheckNow();
                    return false;
                });
        });

        f.Section("Window", FontAwesomeIcon.WindowMaximize, () =>
        {
            f.Toggle("Open AetherMarket when the summoning bell opens", c.OpenOnBell, v => c.OpenOnBell = v,
                     "Only the first time per visit, not every time you come back to the retainer list.");
            f.Toggle("Close AetherMarket when I leave the summoning bell", c.CloseOnBellLeave, v => c.CloseOnBellLeave = v, "Never closes it during a run.");
            f.Toggle("Show item icons", c.ShowItemIcons, v => { c.ShowItemIcons = v; GameIcon.Enabled = v; }, "The game's icon in front of item names, on every page.");
            f.Toggle("Show Make gil as tiles", c.MakeGilTiles, v => c.MakeGilTiles = v,
                     "A tile for each tool, with what it's for; click one to open it. Off: one row of buttons per group, as before.");
            f.Toggle("Show sold / pulled listings", c.ShowSoldRows, v => c.ShowSoldRows = v,
                     "Listings that were gone when a retainer was checked. The retainer's summary counts them either way.");
        });

        f.Appearance();
        f.Section("Manual selling", FontAwesomeIcon.HandPointer, () =>
        {
            f.Toggle("Open Compare Prices when I adjust a price", c.AutoComparePrices, v => c.AutoComparePrices = v,
                     "Opening a price window yourself also opens its current listings.");
            if (c.AutoComparePrices) f.Toggle("Holding SHIFT skips that", c.ShiftSkipsCompare, v => c.ShiftSkipsCompare = v, sub: true);
            f.Toggle("Holding CTRL pastes a price from the clipboard and confirms it", c.CtrlPastesPrice, v => c.CtrlPastesPrice = v,
                     "Hold CTRL while opening the price window.");
            f.Toggle("Clicking a price sets mine to it minus the undercut", c.ClickPriceToUndercut, v => c.ClickPriceToUndercut = v,
                     $"Click a listing in Compare Prices: yours becomes that price minus {c.UndercutAmount} gil (\"Undercut by\" above).");
            if (c.ClickPriceToUndercut)
            {
                f.Toggle("Then close the list and confirm", c.ClickPriceConfirms, v => c.ClickPriceConfirms = v, sub: true);
                f.Number("Round down to a multiple of", c.RoundToMultiple, v => c.RoundToMultiple = v, 0, 1_000_000, "E.g. 5 turns ...3 into ...0. 0 = off.", sub: true);
            }
            f.Toggle("Limit stack size", c.LimitStackSize, v => c.LimitStackSize = v, "When a price is set by click or paste, cap the quantity.");
            if (c.LimitStackSize) f.Number("Max items per stack", c.MaxStackSize, v => c.MaxStackSize = v, 1, 9999, sub: true);
            f.Toggle("Show stack and undercut controls on the sell list", c.ShowSellListOverlay, v => c.ShowSellListOverlay = v);
            if (c.ShowSellListOverlay)
            {
                f.Number("Move right", c.SellListOverlayX, v => c.SellListOverlayX = v, -5000f, 5000f, "Position from the sell list's top left corner, in pixels at 100% UI scale (it grows with the window). Below 0 moves it left.", 5f, sub: true);
                f.Number("Move down", c.SellListOverlayY, v => c.SellListOverlayY = v, -5000f, 5000f, step: 5f, sub: true);
            }
        }, "For pricing by hand at the bell, instead of Marketbuddy. None of this runs during an AetherMarket run. Turn Marketbuddy's matching options off so they don't both act.");

        f.Section("General", FontAwesomeIcon.SlidersH, () =>
        {
            f.Toggle("Open AetherMarket when I log in", c.OpenOnLogin, v => c.OpenOnLogin = v);
            f.Toggle("Hold runs while I type in chat", c.HoldWhileTyping, v => c.HoldWhileTyping = v);
            f.Choice("When a run starts away from a bell, go to", (int)c.BellChoice, v => c.BellChoice = (BellChoice)v, ["The nearest bell", "My inn room", "My saved bell"],
                     "The nearest: a bell within 50 yalms, else your inn room, else a city (below). The inn room and teleports need Lifestream.");
            f.Select("City when no bell is near", Math.Clamp(c.BellCity, 1, Errands.HomeCities.Length - 1) - 1, v => c.BellCity = v + 1,
                     Errands.HomeCities.Skip(1).Select(h => h.Name).ToArray(), sub: true);
            f.Custom("saved bell save this bell", () =>
            {
                Widgets.Colored(c.PickedBell is { } b ? $"Saved bell: {b.Place} ({b.World})" : "No bell saved.", Theme.TextMuted);
                ImGui.SameLine();
                if (Widgets.SmallButton("Save this bell"))
                {
                    var here = Errands.BellHere();
                    if (here == null) Toasts.Show("Be beside a summoning bell to save it");
                    else { c.PickedBell = here; c.BellChoice = BellChoice.Picked; return true; }
                }
                return false;
            });
            f.Text("Chat commands after a run", c.PostRunCommands.Replace("\n", "; "), v => c.PostRunCommands = v.Replace("; ", "\n").Replace(";", "\n"),
                   "Run after a run that finished on its own. Separate several with a semicolon, e.g. /echo done; /li inn", "/echo done");
        });

        f.Section("Universalis", FontAwesomeIcon.Globe, () =>
        {
            f.Toggle("Europe and Oceania", c.FarRegions, v => c.FarRegions = v,
                     "Off: Make gil and GC seal deals leave those regions out (unless you live there).");
            f.Custom("data centers", () => DataCenterToggles(c));
        }, "Make gil and GC seals buy where it's cheapest, from Universalis data. Switch off data centers you don't want to travel to. " +
           "Sends only world, data center or region names and item IDs.");

        f.Section("Safety", FontAwesomeIcon.ShieldAlt, () =>
        {
            f.Toggle("GM alert", c.Gm.On, v => c.Gm.On = v, "When a Game Master is nearby or talks to you.");
            if (!c.Gm.On) return;
            f.Toggle("Stop what's running", c.Gm.StopRun, v => c.Gm.StopRun = v, sub: true);
            f.Toggle("Show a toast", c.Gm.Toast, v => c.Gm.Toast = v, sub: true);
            f.Toggle("Say it in chat", c.Gm.Chat, v => c.Gm.Chat = v, sub: true);
            f.Toggle("Beep", c.Gm.Beep, v => c.Gm.Beep = v, sub: true);
            f.Text("Chat commands", c.Gm.Commands.Replace("\n", "; "), v => c.Gm.Commands = v.Replace("; ", "\n").Replace(";", "\n"), "Separate several with a semicolon.", sub: true);
            f.Toggle("Close the game", c.Gm.KillGame, v => c.Gm.KillGame = v, "Closes the game at once, without logging out.", sub: true);
        });

        f.Section("Discord alerts", FontAwesomeIcon.Comments, () =>
        {
            f.Text("Discord webhook", c.NotifyWebhook, v => c.NotifyWebhook = v.Trim(),
                   "Posts there when something happens. In your own Discord server: a channel's settings, Integrations, Webhooks. Keep the link to yourself.",
                   "https://discord.com/api/webhooks/...");
            if (c.NotifyWebhook.Length > 0 && !Notify.Valid(c.NotifyWebhook)) f.Note("That isn't a Discord webhook link.", Theme.Red);
            if (!Notify.Valid(c.NotifyWebhook)) return;
            f.Toggle("When something sells", c.NotifySales, v => c.NotifySales = v, "Sales from the same few seconds go out as one post.", sub: true);
            f.Toggle("When a run needs me", c.NotifyRuns, v => c.NotifyRuns = v, "A run that broke off, or one that finished with flagged items waiting.", sub: true);
            f.Toggle("When a Game Master is nearby or talks to me", c.NotifyGm, v => c.NotifyGm = v, "Needs the GM alert under Safety.", sub: true);
            f.Text("Ping me", c.NotifyUser, v => c.NotifyUser = v.Trim(),
                   "Your Discord user ID, so your phone notifies you for runs that need you and Game Masters. Sales never ping. Leave it empty for no ping.", "A long number", sub: true);
            if (c.NotifyUser.Length > 0 && !Notify.ValidUser(c.NotifyUser))
                f.Note("A user ID is only digits. Turn on Developer Mode in Discord, then right-click yourself and copy it.", Theme.Amber);
            f.Button("Try it", "Send a test", () => _ = Notify.Post(c, "This is a test from AetherMarket.", ping: true)
                                                            .ContinueWith(t => notifyNote = t.Result ?? "Sent. Look in your Discord channel"), sub: true);
            if (notifyNote.Length > 0) f.Note(notifyNote, notifyNote.StartsWith("Sent") ? Theme.Good : Theme.Amber);
        }, "Your own Discord channel, for when you're not looking at the game. Retainer and item names are in the posts.", open: false);

        f.Section("Humanizer", FontAwesomeIcon.UserClock, () =>
        {
            f.Toggle("Random pauses", c.HumanizerOn, v => c.HumanizerOn = v, "Adds a random wait to every click, and before walking to a bell.");
            if (!c.HumanizerOn) return;
            f.Number("Per click, at least (ms)", c.HumanStepMinMs, v => c.HumanStepMinMs = v, 0, 5000, step: 10, sub: true);
            f.Number("Per click, at most (ms)", c.HumanStepMaxMs, v => c.HumanStepMaxMs = v, 0, 5000, step: 10, sub: true);
            f.Number("Before setting off, at least (s)", c.HumanMoveOffMin, v => c.HumanMoveOffMin = v, 0f, 30f, sub: true);
            f.Number("Before setting off, at most (s)", c.HumanMoveOffMax, v => c.HumanMoveOffMax = v, 0f, 30f, sub: true);
        }, open: false);

        f.Section("Errands", FontAwesomeIcon.PlaneDeparture, () =>
        {
            f.Toggle("Pause AetherDuty when there's something to do", c.PauseDuties, v => c.PauseDuties = v,
                     "When the GC seals queue is waiting while AetherDuty is running, it's paused after the current duty, then carries on.\n" +
                     "Off: the queue waits until you've stopped AetherDuty.");
            f.Toggle("Dry run GC purchases (don't actually buy)", c.GcDryRun, v => c.GcDryRun = v);
            f.Number("Most gil per purchase", c.TripMaxSpend, v => c.TripMaxSpend = v, 1, MaxGil, "Price × quantity + tax. Purchases over this are skipped.", 1_000);
            f.Number("Most gil per trip", c.TripBudget, v => c.TripBudget = v, 0, MaxGil,
                     "All purchases of one trip through the queue together. What's left in the queue is skipped once it's reached. 0 = no limit.", 5_000);
            f.Number("Allow a price rise of (%)", c.TripTolerancePct, v => c.TripTolerancePct = v, 0, 50);
            f.Select("Start world travel from", Math.Clamp(c.TripGateway, 0, Errands.Gateways.Length - 1), v => c.TripGateway = v, Errands.Gateways.Select(g => g.Name).ToArray());
            f.Toggle("Go back to my home world afterwards", c.TripReturnHome, v => c.TripReturnHome = v);
        }, "Buying the GC seals queue on other worlds. Needs Lifestream and vnavmesh.", open: false);


        f.Section("History", FontAwesomeIcon.History, () =>
        {
            f.Number("Runs to keep", c.HistoryRunsToKeep, v => c.HistoryRunsToKeep = v, 1, 1000, "Older runs are dropped from History.");
            f.Custom("Clear history delete runs", () =>
            {
                if (Widgets.ConfirmButton($"Clear history ({store.Runs.Count} runs)###clearhistory", "Delete every run? Can't be undone", enabled: store.Runs.Count > 0))
                {
                    store.Runs.RemoveAll(r => r.Ended != null);
                    store.SaveHistory();
                    Toasts.Show("History cleared");
                }
                return false;
            });
        });

        f.Section("Speed", FontAwesomeIcon.TachometerAlt, () =>
        {
            f.Number("Pause after each click (ms)", c.ActionDelayMs, v => c.ActionDelayMs = v, 0, 2000, "Lower is faster. 0 = next frame. Raise it if windows misfire.", 10);
            f.Number("Gap between price checks (ms)", c.MarketRequestGapMs, v => c.MarketRequestGapMs = v, 0, 10000, "The server throttles Compare Prices. It backs off by itself if throttled.", 50);
            f.Number("Wait for extra listing pages (ms)", c.ListingSettleMs, v => c.ListingSettleMs = v, 0, 2000, step: 10);
            f.Number("Step timeout (ms)", c.StepTimeoutMs, v => c.StepTimeoutMs = v, 1000, 30000, step: 500);
        }, "Only if runs misfire.", open: false);

        f.Section("Menu text", FontAwesomeIcon.Language, () =>
        {
            f.Text("Sell menu contains", c.SellMenuText, v => c.SellMenuText = v);
            f.Text("Quit menu contains", c.QuitMenuText, v => c.QuitMenuText = v);
            f.Text("Throttle message", c.ThrottleText, v => c.ThrottleText = v);
            f.Text("Venture report menu contains", c.VentureReportText, v => c.VentureReportText = v);
            f.Text("Assign venture menu contains", c.AssignVentureText, v => c.AssignVentureText = v);
            f.Text("Quick venture contains", c.QuickVentureText, v => c.QuickVentureText = v);
            f.Text("Sale history menu contains", c.SaleHistoryMenuText, v => c.SaleHistoryMenuText = v);
            f.Text("Sale history \"Buyer\" header", c.SaleHistoryBuyerHeader, v => c.SaleHistoryBuyerHeader = v);
            f.Text("Sale history \"Date/Time\" header", c.SaleHistoryDateHeader, v => c.SaleHistoryDateHeader = v);
            f.Text("Withdraw gil menu contains", c.WithdrawGilMenuText, v => c.WithdrawGilMenuText = v);
        }, "Change for non-English clients.", open: false);

        if (f.End()) c.Save();
    }

    private static bool DataCenterToggles(Configuration c)
    {
        bool changed = false;
        foreach (var region in DataCenters.All.GroupBy(d => d.Region))
        {
            Widgets.Colored(region.Key, Theme.TextFaint);
            foreach (var d in region)
            {
                bool on = !c.OffDataCenters.Contains(d.Name);
                ImGui.SameLine();
                if (Widgets.Checkbox($"{d.Name}##dc{d.Name}", ref on))
                {
                    if (on) c.OffDataCenters.Remove(d.Name); else c.OffDataCenters.Add(d.Name);
                    changed = true;
                }
                if (ImGui.IsItemHovered()) Widgets.Tooltip(string.Join(", ", d.Worlds));
            }
        }
        return changed;
    }
}
