using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>The Sales page: what sold, for how much, on which retainer, from the local sales ledger.</summary>
public sealed partial class MainWindow
{
    private enum SalesTab { Items, Retainers, Characters, Recent }

    private SalesTab salesTab = SalesTab.Items;
    private int salesDays = 30;
    private string salesNote = "";

    private void DrawSales(float width)
    {
        Widgets.PageTitle("Sales", "Every sale AetherMarket saw: sale notices, Sale History on runs, listings gone between visits, and Universalis.");
        // The charts: gil after the market fee, from every sale that counts. The range picked there is the list's too.
        if (salesEarningsFor != Sales.Version)
        {
            salesEarningsFor = Sales.Version;
            salesEarnings = Sales.Counted.Select(r => new Earning(r.At, r.Net, r.Name, r.ItemId, r.Hq, r.Retainer, ListedDays(r))).ToList();
        }
        salesBoard.Draw(salesEarnings, salesEarningsFor, width);
        salesDays = salesBoard.Days > 0 ? salesBoard.Days : 36500;
        Widgets.Space(2);

        DrawSalesHints(width);

        Widgets.BeginCard(width);
        foreach (var (t, label) in new[] { (SalesTab.Items, "Items"), (SalesTab.Retainers, "Retainers"), (SalesTab.Characters, "Characters"), (SalesTab.Recent, "Recent") })
        {
            if (Widgets.Button($"{label}##sa{t}", salesTab == t ? ButtonKind.Primary : ButtonKind.Ghost, small: true)) salesTab = t;
            ImGui.SameLine();
        }
        ImGui.SameLine(0, 18);
        if (Widgets.SmallButton("Export CSV"))
        {
            try { salesNote = $"Saved {Sales.ExportCsv(Services.PluginInterface.GetPluginConfigDirectory())}"; }
            catch (Exception ex) { salesNote = $"Couldn't save: {ex.Message}"; }
        }
        Widgets.Tip("Saves your sales as a CSV spreadsheet in the plugin's folder, without any character or retainer names.");
        if (salesNote.Length > 0) Widgets.Faint(salesNote);

        var from = DateTime.Today.AddDays(-(salesDays - 1));
        var rows = Sales.Counted.Where(r => r.At >= from).ToList();
        switch (salesTab)
        {
            case SalesTab.Items:
                SalesGroups(rows.GroupBy(r => (r.ItemId, r.Hq)).Select(g => (Key: g.First().Name + (g.Key.Hq ? " (HQ)" : ""), Id: g.Key.ItemId, Hq: g.Key.Hq, Rows: g.ToList())));
                break;
            case SalesTab.Retainers:
                SalesGroups(rows.GroupBy(r => r.Retainer).Select(g => (Key: g.Key.Length > 0 ? g.Key : "Unknown", Id: 0u, Hq: false, Rows: g.ToList())));
                break;
            case SalesTab.Characters:
                SalesGroups(rows.GroupBy(r => r.Character).Select(g => (Key: g.Key.Length > 0 ? g.Key : "Unknown", Id: 0u, Hq: false, Rows: g.ToList())));
                break;
            case SalesTab.Recent:
                DrawRecentSales(from);
                break;
        }
        Widgets.EndCard();
    }

    private readonly EarningsBoard salesBoard = new() { Noun = "Gil earned", One = "sale", GroupTitle = "By retainer", GroupWord = "retainers", Days = 30 };
    private List<Earning> salesEarnings = new();
    private int salesEarningsFor = -1;

    /// <summary>How long a sold listing was up, in days. Null when it wasn't seen going up.</summary>
    private static double? ListedDays(SaleRecord r) => r.ListedSince is { } s && r.At > s ? (r.At - s).TotalDays : null;

    private static string ListedSpan(double days) =>
        days >= 1 ? $"{days:0.#} d" : days * 24 >= 1 ? $"{days * 24:0.#} h" : $"{Math.Max(1, days * 1440):0} min";

    /// <summary>
    /// What a retainer slot earned a day with these on it: the gil they sold for ÷ the days they were listed. Only
    /// sales whose listing was seen going up count, and each counts as at least an hour, so a sale within minutes
    /// doesn't read as millions a day.
    /// </summary>
    private static long? GilPerDay(IEnumerable<SaleRecord> rows)
    {
        double gil = 0, days = 0;
        foreach (var r in rows)
            if (ListedDays(r) is double d) { gil += r.Net; days += Math.Max(d, 1 / 24.0); }
        return days > 0 ? (long)(gil / days) : null;
    }

    /// <summary>Things worth knowing: what sold within hours (could go up), and what has sat a week.</summary>
    private void DrawSalesHints(float width)
    {
        var fast = Sales.Counted.Where(r => r.At >= DateTime.Now.AddDays(-14) && r.ListedSince is { } s && (r.At - s).TotalHours < 6)
                         .GroupBy(r => (r.ItemId, r.Hq)).Where(g => g.Count() >= 2).Select(g => g.First().Name).Take(5).ToList();
        var stale = cfg.Listings.Values.SelectMany(l => l).Where(l => l.FirstSeen is { } f && (DateTime.Now - f).TotalDays >= 7)
                       .Select(l => l.Name).Distinct().Take(5).ToList();
        if (fast.Count == 0 && stale.Count == 0) return;
        Widgets.BeginCard(width, Theme.Blue);
        Widgets.CardTitle("Hints", null, FontAwesomeIcon.Lightbulb);
        if (fast.Count > 0) Widgets.Colored($"Sold within hours more than once, maybe priced low: {string.Join(", ", fast)}", Theme.Good, wrap: true);
        if (stale.Count > 0) Widgets.Colored($"Up a week or more without selling: {string.Join(", ", stale)} (see Slow sellers)", Theme.Amber, wrap: true);
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));
    }

    /// <summary>One line of the Items, Retainers or Characters list: everything sold under one name.</summary>
    /// <param name="Listed">Average days a listing was up before it sold, where that's known.</param>
    /// <param name="PerDay">Gil a retainer slot earned a day with these on it, where that's known.</param>
    private readonly record struct SaleGroup(string Name, uint ItemId, bool Hq, long Net, int Count, long Units, double? Listed, long? PerDay);

    private static readonly DataTable<SaleGroup> GroupTable = new()
    {
        Key = g => $"{g.Name}|{g.ItemId}|{g.Hq}",
        Columns =
        {
            new("Name", g =>
            {
                if (g.ItemId != 0) GameIcon.Item(g.ItemId, g.Hq);
                Widgets.Colored(g.Name, Theme.Text);
            }) { Weight = 3f, SortBy = g => g.Name },
            new("Gil", g => $"{g.Net:N0}", _ => Theme.Good) { Weight = 1f, Right = true, SortBy = g => g.Net, Tip = "After the market fee." },
            new("Sales", g => $"{g.Count}", _ => Theme.TextMuted) { Weight = 0.7f, Right = true, SortBy = g => g.Count },
            new("Units", g => $"{g.Units:N0}", _ => Theme.TextMuted) { Weight = 0.7f, Right = true, SortBy = g => g.Units },
            new("Listed for", g => g.Listed is double d ? ListedSpan(d) : "–", g => g.Listed is > 7 ? Theme.Amber : Theme.TextMuted)
                { Weight = 0.9f, Right = true, SortBy = g => g.Listed, Tip = "How long a listing was up before it sold, on average. Only listings AetherMarket saw going up." },
            new("Gil / day", g => g.PerDay is long p ? $"{p:N0}" : "–", g => g.PerDay is null ? Theme.TextFaint : Theme.Teal)
                { Weight = 1f, Right = true, SortBy = g => g.PerDay, Tip = "What a retainer slot earned a day with this on it: the gil it sold for ÷ the days it was listed. High means it's worth a slot." },
        },
    };

    private static void SalesGroups(IEnumerable<(string Key, uint Id, bool Hq, List<SaleRecord> Rows)> groups)
    {
        // Most gil first, unless a heading is clicked.
        var list = groups.Select(g =>
                         {
                             var known = g.Rows.Select(ListedDays).Where(d => d != null).Select(d => d!.Value).ToList();
                             return new SaleGroup(g.Key, g.Id, g.Hq, g.Rows.Sum(r => (long)r.Net), g.Rows.Count, g.Rows.Sum(r => (long)r.Quantity),
                                                  known.Count > 0 ? known.Average() : null, GilPerDay(g.Rows));
                         })
                         .OrderByDescending(g => g.Net).Take(200).ToList();
        if (list.Count == 0) { Widgets.Muted("No sales in this time."); return; }
        GroupTable.Draw(list);
    }

    private static string SaleSeenBy(SaleRecord r) =>
        r.Source switch { SaleSource.Notice => "sale notice", SaleSource.History => "Sale History", SaleSource.Gone => "listing gone", _ => "Universalis" };

    private static float SaleFade(SaleRecord r) => r.Counts ? 1f : 0.45f;

    private static readonly DataTable<SaleRecord> RecentTable = new()
    {
        Columns =
        {
            new("When", r => r.At.Date == DateTime.Today ? r.At.ToString("HH:mm") : r.At.ToString("d MMM HH:mm"), r => Theme.Alpha(Theme.TextMuted, SaleFade(r)))
                { Weight = 1f, SortBy = r => r.At },
            new("Item", r =>
            {
                GameIcon.Item(r.ItemId, r.Hq);
                Widgets.Colored($"{r.Name}{(r.Hq ? " (HQ)" : "")} ×{r.Quantity}", Theme.Alpha(Theme.Text, SaleFade(r)));
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup("##sale");
                if (r.Dismissed) { ImGui.SameLine(); Widgets.Pill("NOT A SALE", Theme.TextFaint); }
                else if (r.Uncertain && !r.Confirmed) { ImGui.SameLine(); Widgets.Pill("MAYBE", Theme.Amber); Widgets.Tip("The listing vanished while the item turned up in your bags or the retainer's: it may have been taken down. Right-click to count it."); }
                if (ImGui.BeginPopup("##sale"))
                {
                    if (r.Counts ? ImGui.Selectable("Don't count this one") : ImGui.Selectable("Count this sale")) Sales.SetDismissed(r, r.Counts);
                    ImGui.EndPopup();
                }
            }) { Weight = 3f, SortBy = r => r.Name },
            new("Gil", r => $"{r.Net:N0}", r => Theme.Alpha(Theme.Good, SaleFade(r))) { Weight = 1f, Right = true, SortBy = r => r.Net },
            new("Listed for", r => ListedDays(r) is double d ? ListedSpan(d) : "–", r => Theme.Alpha(Theme.TextMuted, SaleFade(r)))
                { Weight = 0.9f, Right = true, SortBy = r => ListedDays(r), Tip = "How long it was up before it sold, if AetherMarket saw it going up." },
            new("Gil / day", r => GilPerDay(new[] { r }) is long p ? $"{p:N0}" : "–", r => Theme.Alpha(Theme.Teal, SaleFade(r)))
                { Weight = 1f, Right = true, SortBy = r => GilPerDay(new[] { r }), Tip = "The gil it sold for ÷ the days it was listed: what the retainer slot earned a day." },
            new("Retainer", r => r.Retainer, r => Theme.Alpha(Theme.TextMuted, SaleFade(r))) { Weight = 1.2f, SortBy = r => r.Retainer },
            new("Seen by", SaleSeenBy, r => Theme.Alpha(Theme.TextFaint, SaleFade(r))) { Weight = 1f, SortBy = SaleSeenBy },
        },
    };

    private static void DrawRecentSales(DateTime from)
    {
        Widgets.Faint("Right-click a sale to drop it from the totals, or to count it again.");
        var rows = Sales.All.Where(r => r.At >= from).Take(300).ToList();
        if (rows.Count == 0) { Widgets.Muted("No sales in this time."); return; }
        RecentTable.Draw(rows);
    }
}
