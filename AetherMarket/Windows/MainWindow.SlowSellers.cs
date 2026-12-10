using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace AetherMarket.Windows;

/// <summary>The Slow sellers page: what has sat too long, and which items are being fought over.</summary>
public sealed partial class MainWindow
{
    private enum SlowView { DeadStock, PriceWars }

    private SlowView slowView = SlowView.DeadStock;
    private int deadMinDays = 3;
    private int slowShown = 60;

    private void DrawSlowSellers(float width)
    {
        Widgets.PageTitle("Slow sellers", "Listings that have sat for days, and items someone undercuts again after every reprice.");
        Widgets.BeginCard(width);
        foreach (var (v, label, tip) in new[]
        {
            (SlowView.DeadStock, "Dead stock", "Listings that have been up for days."),
            (SlowView.PriceWars, "Price wars", "Items that get undercut again every time they're repriced."),
        })
        {
            if (Widgets.Button($"{label}##sv{v}", slowView == v ? ButtonKind.Primary : ButtonKind.Secondary)) { slowView = v; slowShown = 60; }
            Widgets.Tip(tip);
            ImGui.SameLine();
        }
        ImGui.NewLine();
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));
        if (slowView == SlowView.DeadStock) DrawDeadStock(width);
        else DrawPriceWars(width);
    }

    private static string Span(double days) => days >= 1 ? $"{days:0.#} d" : $"{days * 24:0} h";

    private void DrawDeadStock(float width)
    {
        var rows = Returns.DeadStock(cfg.Listings, cfg.RetainerNames, Store.Runs, DateTime.Now, deadMinDays);
        Widgets.BeginCard(width, Theme.Amber);
        Widgets.NumberField("days listed at least##dsmin", ref deadMinDays, 1, 365, Theme.Px(50));
        ImGui.SameLine(0, 18);
        ImGui.AlignTextToFramePadding();
        Widgets.Colored($"{rows.Count} listing{(rows.Count == 1 ? "" : "s")}", Theme.TextMuted);
        Widgets.Faint("How long comes from when a bell visit first saw the listing, or the run history for older ones.");

        if (rows.Count == 0) Widgets.Muted("Nothing has been up that long.");
        else if (ImGui.BeginTable("##svdead", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings, new Vector2(Widgets.CardInnerWidth, 0)))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.4f);
            ImGui.TableSetupColumn("Listed", ImGuiTableColumnFlags.WidthStretch, 0.7f);
            ImGui.TableSetupColumn("Price", ImGuiTableColumnFlags.WidthStretch, 1.5f);
            ImGui.TableSetupColumn("What to do", ImGuiTableColumnFlags.WidthStretch, 4f);
            ImGui.TableSetupColumn("##see", ImGuiTableColumnFlags.WidthFixed, Widgets.ButtonWidth("Listings", true));
            int i = 0;
            foreach (var r in rows.Take(slowShown))
            {
                var l = r.Listing;
                ImGui.PushID(i++);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                Widgets.Colored(l.Name, Theme.Text);
                if (l.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
                Widgets.Colored($"{r.Retainer} · ×{l.Quantity}", Theme.TextFaint);
                ImGui.TableNextColumn();
                Widgets.Colored(Span(r.Days), r.Days >= deadMinDays * 3 ? Theme.Red : Theme.Amber);
                ImGui.TableNextColumn();
                Widgets.Colored($"{l.Price:N0}", Theme.Text);
                Widgets.Colored(l.Lowest is int lo && lo > 0 ? $"lowest {lo:N0}" : "no other seen", Theme.TextFaint);
                ImGui.TableNextColumn();
                Widgets.Colored(r.Advice, Theme.TextMuted, wrap: true);
                ImGui.TableNextColumn();
                if (Widgets.SmallButton("Listings"))
                    item = new ItemRef(Configuration.Key(l.ItemId, l.IsHq), l.ItemId, l.IsHq, l.Name, r.Retainer, l.Price, l.Quantity);
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        if (rows.Count > slowShown && Widgets.Button($"Show more ({rows.Count - slowShown:N0} left)##dsmore")) slowShown += 60;
        Widgets.EndCard();
    }

    // ------------------------------------------------------------------ price wars

    private Dictionary<string, WarRow> wars = new();
    private DateTime warsAt;

    /// <summary>The item's price-war record, if its recent runs show one. Worked out again every few seconds.</summary>
    private WarRow? WarFor(string key)
    {
        if ((DateTime.Now - warsAt).TotalSeconds > 5)
        {
            warsAt = DateTime.Now;
            wars = Returns.PriceWars(Store.Runs, cfg.Listings, cfg.RetainerNames)
                          .GroupBy(w => Configuration.Key(w.ItemId, w.Hq)).ToDictionary(g => g.Key, g => g.First());
        }
        return wars.GetValueOrDefault(key);
    }

    private static string InTime(TimeSpan t) =>
        t <= TimeSpan.Zero ? "on the next run" : t.TotalHours >= 1 ? $"in {(int)t.TotalHours}h {t.Minutes}m" : $"in {Math.Max(1, t.Minutes)}m";

    /// <summary>
    /// The price-war tag for an item, on the same line as what was drawn before it: "paused" when you've paused it,
    /// plain when its runs show a war you haven't dealt with. Returns true if it drew one.
    /// </summary>
    private bool WarPill(string key, float lift = 0)
    {
        cfg.Rules.TryGetValue(key, out var rule);
        bool paused = rule is { PriceWar: true, Kind: ItemRuleKind.Ignore };
        var war = WarFor(key);
        if (!paused && war == null) return false;
        ImGui.SameLine();
        if (lift != 0) ImGui.SetCursorPosY(ImGui.GetCursorPosY() + lift);
        if (paused)
        {
            Widgets.Pill("PRICE WAR · PAUSED", Theme.Accent);
            Widgets.Tip($"You paused this for a price war. Its price is left alone and it's checked once every {Math.Max(1, cfg.PriceWarHours)} hours: " +
                        $"next {InTime((rule!.NextCheck ?? DateTime.Now) - DateTime.Now)}.\nThe pause lifts by itself when the item sells. Take it off sooner on Ignores & approvals.");
        }
        else
        {
            Widgets.Pill("PRICE WAR", Theme.Red);
            Widgets.Tip($"Repriced on {war!.Repriced} of the last {war.Looks} runs that looked at it ({war.FirstPrice:N0} → {war.LastPrice:N0}): someone undercuts it again each time.\n" +
                        "Pause it on Slow sellers → Price wars.");
        }
        return true;
    }

    private void DrawPriceWars(float width)
    {
        var rows = Returns.PriceWars(Store.Runs, cfg.Listings, cfg.RetainerNames);
        int hours = Math.Max(1, cfg.PriceWarHours);
        Widgets.BeginCard(width, Theme.Red);
        Widgets.Colored($"{rows.Count} item{(rows.Count == 1 ? "" : "s")} repriced on most of the recent runs", Theme.Text);
        Widgets.Faint("Each reprice here was undercut again before the next run, usually by someone who checks more often than you do. " +
                      $"Following them down only lowers the price for both of you. Pausing an item leaves its price alone and checks it once every {hours} hours " +
                      "instead of every run. The pause lifts by itself when the item sells (or take it off on Ignores & approvals).");
        if (rows.Count == 0) Widgets.Muted("None right now. It takes at least four runs that looked at an item to tell.");
        else if (ImGui.BeginTable("##svwars", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings, new Vector2(Widgets.CardInnerWidth, 0)))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.6f);
            ImGui.TableSetupColumn("Repriced", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn("Price", ImGuiTableColumnFlags.WidthStretch, 1.8f);
            ImGui.TableSetupColumn("##act", ImGuiTableColumnFlags.WidthFixed, Widgets.ButtonWidth("Checked in 23h 59m", true));
            int i = 0;
            foreach (var r in rows)
            {
                ImGui.PushID(i++);
                var key = Configuration.Key(r.ItemId, r.Hq);
                bool ignored = cfg.Rules.TryGetValue(key, out var rule) && rule.Kind == ItemRuleKind.Ignore;
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                Widgets.Colored(r.Name, Theme.Text);
                if (r.Hq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
                Widgets.Colored(r.Retainer, Theme.TextFaint);
                ImGui.TableNextColumn();
                Widgets.Colored($"{r.Repriced} of the last {r.Looks} looks", Theme.Red);
                ImGui.TableNextColumn();
                Widgets.Colored($"{r.FirstPrice:N0} → {r.LastPrice:N0}", Theme.TextMuted);
                Widgets.Colored(r.DropPct >= 0.05 ? $"down {r.DropPct:0.#}%" : "hardly moved", r.DropPct >= 10 ? Theme.Red : Theme.TextFaint);
                ImGui.TableNextColumn();
                if (ignored && rule!.PriceWar)
                {
                    Widgets.Colored("Paused", Theme.Accent);
                    Widgets.Colored($"Checked {InTime((rule.NextCheck ?? DateTime.Now) - DateTime.Now)}", Theme.TextFaint);
                }
                else if (ignored) Widgets.Colored("Ignored", Theme.TextFaint);
                else
                {
                    if (Widgets.SmallButton($"Pause {hours} h")) { cfg.PausePriceWar(r.ItemId, r.Hq, r.Name, DateTime.Now); cfg.Save(); }
                    Widgets.Tip($"Runs leave its price alone and check it once every {hours} hours. Lifts by itself when it sells.");
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        Widgets.EndCard();
    }
}
