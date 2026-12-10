using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace AetherMarket.Windows;

/// <summary>The "GC seals" page: cheap turn-in gear across your region, grouped by world, and the purchase queue.</summary>
internal static class GcSealsPage
{
    private static readonly HashSet<string> Collapsed = new();
    private const int MaxRowsPerWorld = 12;
    private const int MaxWorlds = 25;
    private const int MaxFlatRows = 150;

    public static void Draw(Configuration cfg, GcSeals gc, Errands? trips, float width)
    {
        gc.RefreshIfStale();

        Widgets.PageTitle("GC seals", "Cheap gear in your region that turns in for lots of Grand Company seals at Expert Delivery. " +
                      "Queue what you want and AetherMarket goes and gets it, nearest world first, so one world's buys are done together.");

        DrawStatus(cfg, gc, trips, width);
        DrawQueue(cfg, gc, trips, width);
        DrawDeals(cfg, gc, width);
    }

    // ---------------------------------------------------------------- status + filters

    private static void DrawStatus(Configuration cfg, GcSeals gc, Errands? trips, float width)
    {
        Widgets.BeginCard(width, Theme.Amber);
        var room = GcSeals.SealRoom();
        if (room is var (have, max))
        {
            int queuedSeals = cfg.GcOrders.Where(o => !o.Finished).Sum(o => o.Seals);
            Widgets.Colored($"You hold {have:N0} of {max:N0} seals", Theme.Text);
            ImGui.SameLine();
            Widgets.Colored($"· room for {Math.Max(0, max - have):N0}", Theme.TextMuted);
            if (queuedSeals > 0)
            {
                ImGui.SameLine();
                Widgets.Colored($"· queued gear is worth {queuedSeals:N0}", queuedSeals > max - have ? Theme.Amber : Theme.TextMuted);
                if (queuedSeals > max - have) Widgets.Tip("More than you can hold right now: spend some seals first, or turn in as you go.");
            }
        }
        else Widgets.Colored("Join a Grand Company (Sergeant Second Class or higher) to use Expert Delivery", Theme.Amber);

        Widgets.Faint($"{gc.ScanStatus}{(gc.LastScan is DateTime t ? $" · updated {Board.Ago(t)}" : "")}");
        if (Widgets.Button(gc.Scanning ? "Checking…##gcref" : "Refresh prices##gcref", ButtonKind.Secondary, enabled: !gc.Scanning))
            gc.Refresh();
        Widgets.Tip($"Asks Universalis for every turn-in item's cheapest listings across {(gc.Region.Length > 0 ? gc.Region.Replace('-', ' ') : "your region")}. " +
                    $"Also refreshes on its own every {cfg.GcRefreshMinutes} minutes while this page is open.");

        // The filters get their own line, under the refresh button.
        int minSeals = cfg.GcMinSeals;
        if (Widgets.NumberField("seals each at least##gcminseals", ref minSeals, 0, 999_999, Theme.Px(90)))
        {
            cfg.GcMinSeals = minSeals;
            cfg.Save();
        }
        Widgets.Tip("Hides gear that turns in for fewer seals than this, and skips looking it up. 0 shows everything.");
        ImGui.SameLine(0, Theme.Px(20));
        float min = cfg.GcMinSealsPerGil;
        if (Widgets.NumberField("seals per gil at least##gcmin", ref min, 0, 9999, Theme.Px(90)))
        {
            cfg.GcMinSealsPerGil = min;
            cfg.Save();
        }
        ImGui.SameLine(0, Theme.Px(20));
        int maxPrice = cfg.GcMaxPrice;
        if (Widgets.NumberField("max price each (0 = any)##gcmax", ref maxPrice, 0, 999_999_999, Theme.Px(110)))
        {
            cfg.GcMaxPrice = maxPrice;
            cfg.Save();
        }
        ImGui.SameLine(0, Theme.Px(20));
        bool group = cfg.GcGroupByWorld;
        if (Widgets.Toggle("##gcgroup", ref group)) { cfg.GcGroupByWorld = group; cfg.Save(); }
        ImGui.SameLine();
        Widgets.Colored("Group by world", Theme.TextMuted);
        ImGui.SameLine(0, 24);
        bool icons = cfg.ShowItemIcons;
        if (Widgets.Toggle("##gcicons", ref icons)) { cfg.ShowItemIcons = icons; GameIcon.Enabled = icons; cfg.Save(); }
        ImGui.SameLine();
        Widgets.Colored("Item icons", Theme.TextMuted);
        Widgets.Tip("The game's icon in front of each item, on every page. Same switch as Settings → Window.");

        if (cfg.GcDryRun)
            Widgets.Colored("Dry run is on (Settings → Errands): purchases go to the board but don't buy.", Theme.Amber);
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));
    }

    // ---------------------------------------------------------------- the queue

    private static void DrawQueue(Configuration cfg, GcSeals gc, Errands? trips, float width)
    {
        var orders = cfg.GcOrders;
        if (orders.Count == 0) return;
        var open = orders.Where(o => !o.Finished).ToList();

        Widgets.BeginCard(width, Theme.Blue);
        Widgets.Heading("Queue", 1.08f, Theme.Text);
        ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
        if (open.Count > 0)
        {
            Widgets.Pill($"{open.Count} TO BUY", Theme.Blue);
            ImGui.SameLine();
            Widgets.Colored($"{open.Sum(o => (long)o.Price * o.Quantity):N0} gil → {open.Sum(o => o.Seals):N0} seals · " +
                            $"{open.Select(o => o.World).Distinct().Count()} world(s)", Theme.TextMuted);
        }
        float right = Widgets.CardInnerWidth;
        ImGui.SameLine(right - 230);
        bool paused = cfg.GcPaused;
        if (Widgets.Button(paused ? "Resume##gcpause" : "Pause##gcpause", paused ? ButtonKind.Primary : ButtonKind.Secondary, 100))
        {
            cfg.GcPaused = !paused;
            cfg.Save();
        }
        Widgets.Tip(paused ? "Let the queue set off again when your character is idle." : "Hold the queue (a trip already under way finishes first).");
        ImGui.SameLine();
        if (Widgets.Button("Clear finished##gcclr", ButtonKind.Ghost, 120, enabled: orders.Any(o => o.Finished)))
            gc.ClearFinished();

        if (trips != null && Errands.Active) Widgets.Faint(trips.Status);
        else if (paused && open.Count > 0) Widgets.Colored("Paused", Theme.Amber);
        else if (open.Count > 0) Widgets.Faint("Sets off when your character is idle (not at a bell, in a duty or busy).");

        // Under way first, then waiting, then finished (newest first), unless a heading is clicked.
        Tables(gc).Queue.Draw(orders.OrderBy(o => o.Finished ? 2 : o.Waiting ? 1 : 0).ThenByDescending(o => o.Finished ? o.Updated : DateTime.MinValue).ThenBy(o => o.Queued).Take(60).ToList());
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));
    }

    private static (GcSeals For, DataTable<GcOrder> Queue, DataTable<GcDeal> Deals, DataTable<GcDeal> DealsByWorld)? tables;

    /// <summary>The page's tables, made once (they remember how they're sorted).</summary>
    private static (GcSeals For, DataTable<GcOrder> Queue, DataTable<GcDeal> Deals, DataTable<GcDeal> DealsByWorld) Tables(GcSeals gc)
    {
        if (tables is { } made && made.For == gc) return made;
        var queue = new DataTable<GcOrder>
        {
            Key = o => o.Id.ToString(),
            Columns =
            {
                new("Item", o => { GameIcon.Item(o.ItemId); Widgets.Colored(Widgets.Fit(o.Name, Widgets.CellRight - ImGui.GetCursorScreenPos().X), o.Finished ? Theme.TextMuted : Theme.Text); })
                    { Weight = 2.2f, SortBy = o => o.Name },
                new("World", o => o.World, _ => Theme.TextMuted) { Weight = 1.2f, SortBy = o => o.World },
                new("Price", o => $"{o.Price:N0}{(o.Quantity > 1 ? $" ×{o.Quantity}" : "")}", _ => Theme.TextMuted) { Weight = 0.8f, SortBy = o => o.Price },
                new("Seals", o => $"{o.Seals:N0}", _ => Theme.Amber) { Weight = 0.7f, SortBy = o => o.Seals },
                new("Status", o =>
                {
                    var (label, color) = StatusLabel(o);
                    Widgets.Pill(label, color);
                    ImGui.SameLine();
                    var note = Widgets.Fit(o.Note, Widgets.CellRight - ImGui.GetCursorScreenPos().X);
                    Widgets.Colored(note, Theme.TextFaint);
                    if (note != o.Note) Widgets.Tip(o.Note);
                }) { Weight = 2.6f, SortBy = o => o.Status },
                new("", o =>
                {
                    if (!o.Finished && !o.CancelRequested && Widgets.SmallButton("Cancel", ButtonKind.Ghost)) gc.Cancel(o.Id);
                    else if (o.CancelRequested && !o.Finished) Widgets.Colored("Cancelling…", Theme.TextFaint);
                }) { Fixed = 70 },
            },
        };
        tables = (gc, queue, DealTable(gc, true), DealTable(gc, false));
        return tables.Value;
    }

    private static (string, Vector4) StatusLabel(GcOrder o) => o.Status switch
    {
        "queued" => ("QUEUED", Theme.TextMuted),
        "bought" => ("BOUGHT", Theme.Good),
        "dry_run" => ("DRY RUN", Theme.Teal),
        "skipped" => ("SKIPPED", Theme.Amber),
        "failed" => ("FAILED", Theme.Red),
        "cancelled" => ("CANCELLED", Theme.TextFaint),
        _ => (o.Status.ToUpperInvariant(), Theme.Blue),
    };

    // ---------------------------------------------------------------- deals

    private static void DrawDeals(Configuration cfg, GcSeals gc, float width)
    {
        var deals = gc.Deals();
        if (deals.Count == 0)
        {
            Widgets.BeginCard(width);
            Widgets.Muted(gc.LastScan == null
                ? (gc.Scanning ? "Checking prices… the first look takes a minute or two." : "No prices yet. Press Refresh prices.")
                : $"Nothing at {cfg.GcMinSealsPerGil:0.#}+ seals per gil{(cfg.GcMinSeals > 0 ? $", {cfg.GcMinSeals:N0}+ seals each" : "")}{(cfg.GcMaxPrice > 0 ? $" and {cfg.GcMaxPrice:N0} gil or less" : "")} right now. Try a lower minimum.");
            Widgets.EndCard();
            return;
        }

        if (!cfg.GcGroupByWorld)
        {
            Widgets.BeginCard(width);
            Widgets.Colored($"{deals.Count:N0} listings, best seals per gil first", Theme.Text);
            Tables(gc).Deals.Draw(deals.Take(MaxFlatRows).ToList());
            if (deals.Count > MaxFlatRows) Widgets.Faint($"…and {deals.Count - MaxFlatRows:N0} more. Raise the minimum to narrow it down.");
            Widgets.EndCard();
            return;
        }

        // Best stops first: the worlds where one visit gets the most seals.
        var worlds = deals.GroupBy(d => d.World)
                          .Select(g => (World: g.Key, Dc: g.First().Dc, Deals: g.ToList(), Seals: g.Sum(d => d.SealsTotal), Gil: g.Sum(d => d.Total)))
                          .OrderByDescending(w => w.Seals).Take(MaxWorlds).ToList();
        foreach (var w in worlds)
        {
            ImGui.PushID(w.World);
            Widgets.BeginCard(width);
            bool collapsed = Collapsed.Contains(w.World);
            if (Widgets.IconButton("##gcw", collapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown, collapsed ? "Show the items" : "Hide the items"))
            {
                if (!Collapsed.Remove(w.World)) Collapsed.Add(w.World);
                collapsed = !collapsed;
            }
            ImGui.SameLine();
            Widgets.Heading(w.World, 1.08f, Theme.Text);
            ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
            Widgets.Colored(w.Dc, Theme.TextFaint);
            ImGui.SameLine();
            Widgets.Colored($"{w.Deals.Count} item{(w.Deals.Count == 1 ? "" : "s")} · {w.Gil:N0} gil → {w.Seals:N0} seals ({w.Seals / (double)Math.Max(1, w.Gil):0.#}/gil)", Theme.TextMuted);
            ImGui.SameLine(Widgets.CardInnerWidth - 150);
            if (Widgets.Button($"Queue all {w.Deals.Count}##gcqa", ButtonKind.Primary, 150))
                foreach (var d in w.Deals) gc.Queue(d);
            Widgets.Tip($"Queue every listing here: one trip to {w.World} for {w.Seals:N0} seals.");
            if (!collapsed)
            {
                Tables(gc).DealsByWorld.Draw(w.Deals.Take(MaxRowsPerWorld).ToList());
                if (w.Deals.Count > MaxRowsPerWorld) Widgets.Faint($"…and {w.Deals.Count - MaxRowsPerWorld} more (Queue all includes them).");
            }
            Widgets.EndCard();
            ImGui.PopID();
        }
    }

    private static DataTable<GcDeal> DealTable(GcSeals gc, bool showWorld)
    {
        var table = new DataTable<GcDeal>();
        table.Columns.Add(new("Item", d =>
        {
            GameIcon.Item(d.Item.Id, d.Hq);
            Widgets.Colored(d.Item.Name, Theme.Text);
            if (d.Quantity > 1) { ImGui.SameLine(); Widgets.Colored($"×{d.Quantity}", Theme.TextMuted); }
            if (d.Hq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
        }) { Weight = 2.6f, SortBy = d => d.Item.Name });
        if (showWorld) table.Columns.Add(new("World", d => $"{d.World} ({d.Dc})", _ => Theme.TextMuted) { Weight = 1.3f, SortBy = d => d.World });
        table.Columns.Add(new("Price", d => $"{d.Price:N0}") { Weight = 0.9f, Right = true, SortBy = d => d.Price });
        table.Columns.Add(new("Seals", d => $"{d.SealsTotal:N0}", _ => Theme.Amber) { Weight = 0.8f, Right = true, SortBy = d => d.SealsTotal });
        table.Columns.Add(new("Per gil", d => $"{d.SealsPerGil:0.##}", _ => Theme.Good) { Weight = 0.8f, Right = true, SortBy = d => d.SealsPerGil });
        table.Columns.Add(new("ilvl", d => $"{d.Item.Ilvl}", _ => Theme.TextMuted) { Weight = 0.5f, Right = true, SortBy = d => d.Item.Ilvl });
        table.Columns.Add(new("", d =>
        {
            if (Widgets.SmallButton("Queue")) gc.Queue(d);
            Widgets.Tip($"Buy this on {d.World} for {d.Total:N0} gil ({d.SealsTotal:N0} seals, {d.Item.Xp:N0} GC experience).");
        }) { Fixed = 70 });
        return table;
    }
}
