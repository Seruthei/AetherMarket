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
        Widgets.Tip("Writes every sale to a CSV file in the plugin's folder. No character or retainer names go in it.");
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

    private static void SalesGroups(IEnumerable<(string Key, uint Id, bool Hq, List<SaleRecord> Rows)> groups)
    {
        var list = groups.OrderByDescending(g => g.Rows.Sum(r => r.Net)).ToList();
        if (list.Count == 0) { Widgets.Muted("No sales in this time."); return; }
        if (!ImGui.BeginTable("##sagroups", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.RowBg, new Vector2(Widgets.CardInnerWidth, 0))) return;
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch, 3f);
        ImGui.TableSetupColumn("Gil", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Sales", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        ImGui.TableSetupColumn("Units", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        foreach (var g in list.Take(200))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (g.Id != 0) ItemIcon.Draw(g.Id, g.Hq);
            Widgets.Colored(g.Key, Theme.Text);
            ImGui.TableNextColumn();
            Widgets.Colored($"{g.Rows.Sum(r => r.Net):N0}", Theme.Good);
            ImGui.TableNextColumn();
            Widgets.Colored($"{g.Rows.Count}", Theme.TextMuted);
            ImGui.TableNextColumn();
            Widgets.Colored($"{g.Rows.Sum(r => r.Quantity):N0}", Theme.TextMuted);
        }
        ImGui.EndTable();
    }

    private static void DrawRecentSales(DateTime from)
    {
        Widgets.Faint("Right-click a sale to leave it out of the totals (not a sale) or count it after all.");
        var rows = Sales.All.Where(r => r.At >= from).Take(300).ToList();
        if (rows.Count == 0) { Widgets.Muted("No sales in this time."); return; }
        if (!ImGui.BeginTable("##sarecent", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.RowBg, new Vector2(Widgets.CardInnerWidth, 0))) return;
        ImGui.TableSetupColumn("When", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3f);
        ImGui.TableSetupColumn("Gil", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn("Seen by", ImGuiTableColumnFlags.WidthStretch, 1f);
        int i = 0;
        foreach (var r in rows)
        {
            ImGui.PushID(i++);
            ImGui.TableNextRow();
            var fade = r.Counts ? 1f : 0.45f;
            ImGui.TableNextColumn();
            Widgets.Colored(r.At.Date == DateTime.Today ? r.At.ToString("HH:mm") : r.At.ToString("d MMM HH:mm"), Theme.Alpha(Theme.TextMuted, fade));
            ImGui.TableNextColumn();
            ItemIcon.Draw(r.ItemId, r.Hq);
            Widgets.Colored($"{r.Name}{(r.Hq ? " (HQ)" : "")} ×{r.Quantity}", Theme.Alpha(Theme.Text, fade));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup("##sale");
            if (r.Dismissed) { ImGui.SameLine(); Widgets.Pill("NOT A SALE", Theme.TextFaint); }
            else if (r.Uncertain && !r.Confirmed) { ImGui.SameLine(); Widgets.Pill("MAYBE", Theme.Amber); Widgets.Tip("The listing vanished while the item turned up in your bags or the retainer's: it may have been taken down. Right-click to count it."); }
            if (ImGui.BeginPopup("##sale"))
            {
                if (r.Counts ? ImGui.Selectable("Not a sale: leave it out") : ImGui.Selectable("Count this sale")) Sales.SetDismissed(r, r.Counts);
                ImGui.EndPopup();
            }
            ImGui.TableNextColumn();
            Widgets.Colored($"{r.Net:N0}", Theme.Alpha(Theme.Good, fade));
            ImGui.TableNextColumn();
            Widgets.Colored(r.Retainer, Theme.Alpha(Theme.TextMuted, fade));
            ImGui.TableNextColumn();
            Widgets.Colored(r.Source switch { SaleSource.Notice => "sale notice", SaleSource.History => "Sale History", SaleSource.Gone => "listing gone", _ => "Universalis" },
                            Theme.Alpha(Theme.TextFaint, fade));
            ImGui.PopID();
        }
        ImGui.EndTable();
    }
}
