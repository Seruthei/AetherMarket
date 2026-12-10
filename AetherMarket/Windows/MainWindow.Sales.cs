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
        var today = Sales.Since(DateTime.Today);
        var week = Sales.Since(DateTime.Today.AddDays(-6));
        var month = Sales.Since(DateTime.Today.AddDays(-29));
        float tile = (width - Theme.Px(16)) / 3f;
        Widgets.StatTile("TODAY", $"{today.Net:N0} gil · {today.Listings} sale{(today.Listings == 1 ? "" : "s")}", Theme.Good, tile);
        ImGui.SameLine(0, Theme.Px(8));
        Widgets.StatTile("LAST 7 DAYS", $"{week.Net:N0} gil · {week.Listings}", Theme.Teal, tile);
        ImGui.SameLine(0, Theme.Px(8));
        Widgets.StatTile("LAST 30 DAYS", $"{month.Net:N0} gil · {month.Listings}", Theme.Accent, tile);
        ImGui.Dummy(new Vector2(0, 4));

        Widgets.BeginCard(width);
        Widgets.CardTitle("Last 30 days", "Gil after the market fee, per day.", FontAwesomeIcon.ChartBar);
        DrawSalesChart(Sales.PerDay(30), Widgets.CardInnerWidth, Theme.Px(110));
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        DrawSalesHints(width);

        Widgets.BeginCard(width);
        foreach (var (t, label) in new[] { (SalesTab.Items, "Items"), (SalesTab.Retainers, "Retainers"), (SalesTab.Characters, "Characters"), (SalesTab.Recent, "Recent") })
        {
            if (Widgets.Button($"{label}##sa{t}", salesTab == t ? ButtonKind.Primary : ButtonKind.Ghost, small: true)) salesTab = t;
            ImGui.SameLine();
        }
        ImGui.SameLine(0, 18);
        int pick = salesDays switch { 7 => 0, 30 => 1, _ => 2 };
        if (Widgets.Segmented("##sadays", ref pick, new[] { "7 days", "30 days", "All" }, Theme.Px(200)))
            salesDays = pick switch { 0 => 7, 1 => 30, _ => 36500 };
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

    private static void DrawSalesChart(long[] perDay, float width, float height)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        long max = Math.Max(1, perDay.Max());
        float gap = 3, bar = (width - gap * (perDay.Length - 1)) / perDay.Length;
        for (int i = 0; i < perDay.Length; i++)
        {
            float h = perDay[i] <= 0 ? 2 : Math.Max(3, height * perDay[i] / max);
            var min = new Vector2(p.X + i * (bar + gap), p.Y + height - h);
            var maxV = new Vector2(min.X + bar, p.Y + height);
            bool hover = ImGui.IsMouseHoveringRect(new Vector2(min.X, p.Y), maxV);
            dl.AddRectFilled(min, maxV, Theme.U32(perDay[i] <= 0 ? Theme.Alpha(Theme.TextFaint, 0.3f) : hover ? Theme.Good : Theme.Alpha(Theme.Good, 0.7f)), 2);
            if (hover) Widgets.Tooltip($"{DateTime.Today.AddDays(i - perDay.Length + 1):ddd d MMM}: {perDay[i]:N0} gil");
        }
        ImGui.Dummy(new Vector2(width, height + 4));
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
    private readonly record struct SaleGroup(string Name, uint ItemId, bool Hq, long Net, int Count, long Units);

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
        },
    };

    private static void SalesGroups(IEnumerable<(string Key, uint Id, bool Hq, List<SaleRecord> Rows)> groups)
    {
        // Most gil first, unless a heading is clicked.
        var list = groups.Select(g => new SaleGroup(g.Key, g.Id, g.Hq, g.Rows.Sum(r => (long)r.Net), g.Rows.Count, g.Rows.Sum(r => (long)r.Quantity)))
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
