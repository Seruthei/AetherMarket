using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>
/// The Sell page: what you carry, what it's worth, and what the next run does with it. Add items to your sell list,
/// the vendor list or the never-sell list from here; the run does the rest.
/// </summary>
public sealed partial class MainWindow
{
    private enum SellTab { Plan, Bags, Blocked, Retainers }

    private SellTab sellTab = SellTab.Plan;
    private string sellSearch = "";
    private List<StockItem> stockShown = new();
    private DateTime stockAt;

    private void DrawSell(float width)
    {
        Widgets.PageTitle("Sell", "Your bags, what they're worth, and what the next run lists, returns or sells to an NPC.");
        if ((DateTime.Now - stockAt).TotalSeconds > 3)
        {
            stockAt = DateTime.Now;
            stockShown = Stock.Read(cfg);
            PriceBook.Want(stockShown.Where(s => s.Marketable).Select(s => s.ItemId));
            runner.PlanNow();
        }
        var plan = runner.LastPlan;

        // Tiles.
        int lists = plan.Where(a => a.Kind == SellKind.List).Sum(a => a.NewListings);
        int vend = plan.Count(a => a.Kind == SellKind.Vendor);
        int waits = plan.Count(a => a.Kind == SellKind.Wait);
        long worth = stockShown.Where(s => s.Marketable).Sum(s => (long)(PriceBook.Get(s.ItemId)?.For(s.Hq) ?? 0) * s.Quantity);
        float tile = (width - Theme.Px(24)) / 4f;
        Widgets.StatTile("NEW LISTINGS NEXT RUN", $"{lists}", Theme.Good, tile);
        ImGui.SameLine(0, Theme.Px(8));
        Widgets.StatTile("TO THE NPC", $"{vend}", Theme.Teal, tile);
        ImGui.SameLine(0, Theme.Px(8));
        Widgets.StatTile("WAITING", $"{waits}", waits > 0 ? Theme.Amber : Theme.TextMuted, tile);
        ImGui.SameLine(0, Theme.Px(8));
        Widgets.StatTile("BAGS WORTH (UNIVERSALIS)", worth > 0 ? $"{worth:N0}" : "…", Theme.Accent, tile);
        ImGui.Dummy(new Vector2(0, 4));

        // Nothing set up yet: say how to start.
        if (cfg.SellList.Count == 0 && cfg.CategoryRules.Count == 0 && cfg.VendorList.Count == 0)
        {
            Widgets.BeginCard(width, Theme.Accent);
            Widgets.CardTitle("Getting started", "Runs list nothing of yours until you choose what goes.", FontAwesomeIcon.Lightbulb);
            Widgets.Muted("1. Open the Bags tab and press Market board next to the items you want listed.");
            Widgets.Muted("2. On Sell rules, give them a floor, lot size or number to keep. Whole categories can be added there too.");
            Widgets.Muted("3. Come back here: the Plan tab shows what a run would do. Sell now does it.");
            if (Widgets.Button("Show my bags", ButtonKind.Primary, small: true)) sellTab = SellTab.Bags;
            ImGui.SameLine();
            if (Widgets.Button("Open Sell rules", small: true)) page = Page.SellRules;
            Widgets.EndCard();
            ImGui.Dummy(new Vector2(0, 4));
        }

        int returns = cfg.Listings.Sum(kv => kv.Value.Count(l => SellPlan.DueForReturn(cfg, kv.Key, l)));
        Widgets.BeginCard(width);
        if (Widgets.Button("Sell now", ButtonKind.Primary, icon: FontAwesomeIcon.Play, enabled: !runner.Running && lists + vend + returns > 0))
            runner.Start(ventures: cfg.VenturesDuringRuns, sell: true);
        Widgets.Tip("A full run: reprice everything, then list and vendor what the plan below says. Walks to a bell first if needed.");
        ImGui.SameLine();
        if (Widgets.Button("Undercut now", enabled: !runner.Running)) runner.Start(sell: false);
        Widgets.Tip("Reprice only: nothing new is listed.");
        ImGui.SameLine();
        if (Widgets.Button("Only what needs it", enabled: !runner.Running)) runner.Start(sell: true, onlyNeeded: true);
        Widgets.Tip("Visits only retainers with something undercut, something to list, a listing to return or a venture back.");
        ImGui.SameLine(0, 18);
        foreach (var (t, label) in new[] { (SellTab.Plan, "Plan"), (SellTab.Bags, "Bags"), (SellTab.Blocked, $"Blocked ({waits})"), (SellTab.Retainers, "Retainers") })
        {
            if (Widgets.Button($"{label}##st{t}", sellTab == t ? ButtonKind.Primary : ButtonKind.Ghost, small: true)) sellTab = t;
            ImGui.SameLine();
        }
        ImGui.NewLine();
        if (returns > 0) Widgets.Colored($"{returns} listing{(returns == 1 ? " comes" : "s come")} back to your bags next run: the market sat under {(returns == 1 ? "its" : "their")} floor for {cfg.ReturnAfterDays} days.", Theme.TextMuted, wrap: true);
        if (!cfg.SellOnRuns) Widgets.Colored("Selling on runs is off (Settings → Selling): runs only reprice.", Theme.Amber, wrap: true);
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        switch (sellTab)
        {
            case SellTab.Plan: DrawPlan(plan.Where(a => a.Kind != SellKind.Wait).ToList(), width, "Nothing to list or vendor right now. Add items from the Bags tab, or set up Sell rules."); break;
            case SellTab.Blocked: DrawPlan(plan.Where(a => a.Kind == SellKind.Wait).ToList(), width, "Nothing is held back."); break;
            case SellTab.Bags: DrawBags(width); break;
            case SellTab.Retainers: DrawSellRetainers(width); break;
        }
    }

    private void DrawPlan(List<SellAction> rows, float width, string empty)
    {
        Widgets.BeginCard(width);
        if (rows.Count == 0) { Widgets.Muted(empty); Widgets.EndCard(); return; }
        if (ImGui.BeginTable("##plan", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings, new Vector2(Widgets.CardInnerWidth, 0)))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3f);
            ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthStretch, 0.7f);
            ImGui.TableSetupColumn("Worth", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("What happens", ImGuiTableColumnFlags.WidthStretch, 3f);
            ImGui.TableSetupColumn("##a", ImGuiTableColumnFlags.WidthFixed, Widgets.ButtonWidth("Never sell", true));
            int i = 0;
            foreach (var a in rows)
            {
                ImGui.PushID(i++);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ItemName(a.Item);
                ImGui.TableNextColumn();
                Widgets.Colored($"{a.Item.Quantity:N0}", Theme.TextMuted);
                ImGui.TableNextColumn();
                WorthCell(a.Item);
                ImGui.TableNextColumn();
                var color = a.Kind switch { SellKind.List => Theme.Good, SellKind.Vendor => Theme.Teal, _ => Theme.Amber };
                Widgets.Colored(a.Why, color, wrap: true);
                if (a.Kind == SellKind.List)
                {
                    // A guess from Universalis; the run reads the market board itself before it lists.
                    var w = PriceBook.Get(a.Item.ItemId);
                    var (est, basis) = a.Fixed > 0 || w != null ? SellPlan.PriceNew(cfg, a, w?.Lowest(a.Item.Hq), w?.For(a.Item.Hq)) : (null, "");
                    if (est is int each) Widgets.Faint($"About {each:N0} each ({(long)each * a.Quantity:N0} in all)");
                    else if (basis.Length > 0) Widgets.Colored($"May stay in your bags: {basis}", Theme.Amber, wrap: true);
                    if (basis.Length > 0 && ImGui.IsItemHovered()) Widgets.Tooltip($"Going by Universalis: {basis}.\nThe run checks the market board itself before it lists.");
                }
                if (a.Rule != null && (a.Floor > 0 || a.Ceiling > 0 || a.Fixed > 0))
                    Widgets.Faint(a.Fixed > 0 ? $"Fixed {a.Fixed:N0}" : $"Floor {a.Floor:N0} · ceiling {(a.Ceiling > 0 ? a.Ceiling.ToString("N0") : "none")}");
                ImGui.TableNextColumn();
                if (!cfg.NeverSell.Contains(a.Item.ItemId))
                {
                    if (Widgets.SmallButton("Never sell")) { cfg.NeverSell.Add(a.Item.ItemId); cfg.Save(); stockAt = DateTime.MinValue; }
                }
                else if (Widgets.SmallButton("Allow")) { cfg.NeverSell.Remove(a.Item.ItemId); cfg.Save(); stockAt = DateTime.MinValue; }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        Widgets.EndCard();
    }

    private void DrawBags(float width)
    {
        Widgets.BeginCard(width);
        Widgets.Search("##sellsearch", ref sellSearch, "Find an item", 240);
        ImGui.SameLine();
        Widgets.Faint("Worth is Universalis's recent sales on your home world (lowest listing if none).");
        var f = sellSearch.Trim();
        var rows = stockShown.Where(s => f.Length == 0 || s.Name.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rows.Count == 0) Widgets.Muted("Nothing in your bags to show.");
        else if (ImGui.BeginTable("##bags", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.RowBg, new Vector2(Widgets.CardInnerWidth, 0)))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3f);
            ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthStretch, 0.6f);
            ImGui.TableSetupColumn("Worth", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn("Where", ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn("##do", ImGuiTableColumnFlags.WidthFixed, Widgets.ButtonWidth("Market board", true) + Widgets.ButtonWidth("NPC", true) + Widgets.ButtonWidth("Never", true) + 16);
            int i = 0;
            foreach (var s in rows)
            {
                ImGui.PushID(i++);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ItemName(s);
                ImGui.TableNextColumn();
                Widgets.Colored($"{s.Quantity:N0}", Theme.TextMuted);
                ImGui.TableNextColumn();
                WorthCell(s);
                ImGui.TableNextColumn();
                Widgets.Colored(s.Source, Theme.TextFaint);
                ImGui.TableNextColumn();
                var rule = cfg.SellList.FirstOrDefault(r => r.ItemId == s.ItemId);
                if (rule != null) { Widgets.Pill("ON SELL LIST", Theme.Good); }
                else if (s.Marketable && Widgets.SmallButton("Market board"))
                {
                    cfg.SellList.Add(new SellRule { ItemId = s.ItemId, Name = s.Name });
                    cfg.Save();
                    stockAt = DateTime.MinValue;
                }
                ImGui.SameLine();
                if (s.NpcPrice > 0)
                {
                    bool v = cfg.VendorList.Contains(s.ItemId);
                    if (Widgets.SmallButton(v ? "NPC ✓" : "NPC", v ? ButtonKind.Primary : ButtonKind.Secondary))
                    {
                        if (v) cfg.VendorList.Remove(s.ItemId); else cfg.VendorList.Add(s.ItemId);
                        cfg.Save();
                        stockAt = DateTime.MinValue;
                    }
                    Widgets.Tip($"Sell to an NPC through a retainer ({s.NpcPrice:N0} gil each). Needs Vendor junk on (Sell rules).");
                    ImGui.SameLine();
                }
                bool never = cfg.NeverSell.Contains(s.ItemId);
                if (Widgets.SmallButton(never ? "Never ✓" : "Never", never ? ButtonKind.Danger : ButtonKind.Ghost))
                {
                    if (never) cfg.NeverSell.Remove(s.ItemId); else cfg.NeverSell.Add(s.ItemId);
                    cfg.Save();
                    stockAt = DateTime.MinValue;
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        Widgets.EndCard();
    }

    private void DrawSellRetainers(float width)
    {
        Widgets.BeginCard(width);
        Widgets.Faint("Runs skip retainers you switch off here. Listings count is from the last bell visit.");
        if (cfg.RetainerNames.Count == 0) Widgets.Muted("AetherMarket learns your retainers the first time you open a summoning bell.");
        foreach (var (id, name) in cfg.RetainerNames.OrderBy(kv => cfg.Ventures.TryGetValue(kv.Key, out var v) ? v.Order : 99))
        {
            bool on = !cfg.RetainersOff.Contains(id);
            if (Widgets.Toggle($"##ret{id}", ref on))
            {
                if (on) cfg.RetainersOff.Remove(id); else cfg.RetainersOff.Add(id);
                cfg.Save();
            }
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            Widgets.Colored(name, on ? Theme.Text : Theme.TextFaint);
            ImGui.SameLine();
            int n = cfg.Listings.TryGetValue(id, out var l) ? l.Count : 0;
            var owner = cfg.RetainerOwners.TryGetValue(id, out var o) ? $" · {o}" : "";
            Widgets.Colored($"{n} / {Runner.RetainerSlots} listed{owner}", Theme.TextFaint);
        }
        Widgets.EndCard();
    }

    private static void ItemName(StockItem s)
    {
        ItemIcon.Draw(s.ItemId, s.Hq);
        Widgets.Colored(s.Name, Theme.Text);
        if (s.Hq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
        if (s.Crafted) { ImGui.SameLine(); Widgets.Pill("CRAFTED", Theme.Blue); }
    }

    private static void WorthCell(StockItem s)
    {
        if (!s.Marketable) { Widgets.Colored(s.NpcPrice > 0 ? $"NPC {s.NpcPrice:N0}" : "–", Theme.TextFaint); return; }
        var w = PriceBook.Get(s.ItemId);
        if (w?.For(s.Hq) is not int each) { Widgets.Colored(PriceBook.Busy ? "asking…" : "–", Theme.TextFaint); return; }
        Widgets.Colored($"{each:N0}", Theme.Text);
        if (ImGui.IsItemHovered())
            Widgets.Tooltip($"Recent sales: {(s.Hq ? w.AverageHq : w.AverageNq)?.ToString("N0") ?? "none"}\n" +
                            $"Lowest listing: {w.Lowest(s.Hq)?.ToString("N0") ?? "none"}\n" +
                            $"Sells about {w.SalesPerDay:0.#} a day\nAll of yours: {(long)each * s.Quantity:N0}");
    }
}
