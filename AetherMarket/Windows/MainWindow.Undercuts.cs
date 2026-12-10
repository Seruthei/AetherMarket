using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>The Undercuts page, and the items you've muted there.</summary>
public sealed partial class MainWindow
{
    private void DrawUndercuts(float width)
    {
        Widgets.PageTitle("Undercuts", "Your listings with someone cheaper. Worked out from your runs and from any market board page you open yourself.");

        var all = undercuts.All;
        if (all.Count == 0)
        {
            Widgets.BeginCard(width, Theme.Teal);
            Widgets.Colored("Nobody is undercutting you", Theme.Teal);
            Widgets.Muted(cfg.WatchMarketViews
                ? "As of the last data seen. Opening an item you sell on the market board, or a run, updates this."
                : "As of your last run. Turn on \"Use market board pages I open\" in Settings to also catch undercuts between runs.");
            Widgets.EndCard();
            DrawMuted(width);
            return;
        }

        var shown = undercutRetainer is ulong only ? all.Where(u => u.RetainerId == only).ToList() : all.ToList();
        if (shown.Count == 0) { undercutRetainer = null; shown = all.ToList(); }

        // ---- summary + actions ----
        var retainers = all.GroupBy(u => u.RetainerId).Select(g => (Id: g.Key, Name: g.First().Retainer, Count: g.Count())).ToList();
        Widgets.BeginCard(width, Theme.Red);
        Widgets.Colored($"{all.Count} undercut on {retainers.Count} retainer{(retainers.Count == 1 ? "" : "s")}", Theme.Text);
        Widgets.Muted("Ignore an undercut to stop warnings about those listings. The repricer leaves them out too, and they count again if that seller changes price. Mute an item to never warn about it.");
        if (Widgets.Button($"Re-check all {all.Count}##rcall", ButtonKind.Primary, enabled: !runner.Running))
            runner.Start(targets: undercuts.Targets());
        Widgets.Tip($"Price-check and undercut only these items, nothing else.\n{RunTip}");
        ImGui.SameLine();
        if (Widgets.Button("All##ucall", undercutRetainer == null ? ButtonKind.Secondary : ButtonKind.Ghost)) undercutRetainer = null;
        foreach (var r in retainers)
        {
            ImGui.SameLine();
            if (Widgets.Button($"{r.Name} ({r.Count})##ucf{r.Id}", undercutRetainer == r.Id ? ButtonKind.Secondary : ButtonKind.Ghost))
                undercutRetainer = r.Id;
        }
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        foreach (var g in shown.GroupBy(u => u.RetainerId))
        {
            var name = g.First().Retainer;
            ImGui.PushID((int)(g.Key & 0x7FFFFFFF));
            Widgets.BeginCard(width);
            Widgets.Heading(name, 1.08f, Theme.Text);
            ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
            Widgets.Pill($"{g.Count()} UNDERCUT", Theme.Red);
            ImGui.SameLine(Widgets.CardInnerWidth - 150);
            if (Widgets.Button($"Re-check {name}##rcr", ButtonKind.Secondary, 150, enabled: !runner.Running))
                runner.Start(targets: undercuts.Targets(g.Key));

            // One table for every retainer (so they sort alike); each retainer's card is its own place on screen.
            (undercutTable ??= UndercutTable()).Draw(g.ToList());
            Widgets.EndCard();
            ImGui.PopID();
        }
        DrawMuted(width);
    }

    private DataTable<Undercut>? undercutTable;

    private DataTable<Undercut> UndercutTable() => new()
    {
        Key = u => $"{u.RetainerId}|{u.Key}",
        // Clicking a row opens the listings under it, so an outlier can be told at a glance.
        Detail = DrawUndercutListings,
        Columns =
        {
            new("Item", u =>
            {
                GameIcon.Item(u.ItemId, u.IsHq);
                Widgets.Colored(u.Name, Theme.Text);
                ImGui.SameLine(); Widgets.Colored($"×{u.Quantity}", Theme.TextMuted);
                if (u.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
                WarPill(u.Key);
                if (u.WouldFlag)
                {
                    ImGui.SameLine(); Widgets.Pill("FLAGGED", Theme.Amber);
                    Widgets.Tip($"A guard would stop this drop, so it's on the Flags page to approve:\n{u.Decision!.Reason}");
                }
            }) { Weight = 2.4f, SortBy = u => u.Name },
            new("Yours", u => $"{u.MyPrice:N0}", _ => Theme.TextMuted) { Weight = 0.9f, Right = true, SortBy = u => u.MyPrice },
            new("Lowest", u =>
            {
                Widgets.Colored($"{u.Lowest:N0}", Theme.Red);
                double pct = 100.0 * u.Gap / Math.Max(1, u.MyPrice);
                ImGui.SameLine(); Widgets.Colored(pct < 0.1 ? $"-{u.Gap:N0}" : $"-{pct:0.#}%", Theme.TextFaint);
            }) { Weight = 1.5f, SortBy = u => u.Lowest, Tip = "The cheapest listing that counts against yours, and how far under you it is." },
            new("Seller", u =>
            {
                Widgets.Colored(SellerName(u.By), Theme.Text);
                if (u.Cheaper.Count > 1) { ImGui.SameLine(); Widgets.Colored($"+{u.Cheaper.Count - 1}", Theme.TextFaint); }
                if (ImGui.IsItemHovered() && u.Cheaper.Count > 1)
                    Widgets.Tooltip(string.Join("\n", u.Cheaper.Take(10).Select(o => $"{o.Price:N0}  {SellerName(o)}")));
            }) { Weight = 1.3f, SortBy = u => SellerName(u.By) },
            new("Seen", u => Board.Ago(u.SeenAt), _ => Theme.TextFaint) { Weight = 0.7f, SortBy = u => u.SeenAt },
            new("", u =>
            {
                if (Widgets.SmallButton("Ignore")) undercuts.Ignore(u);
                Widgets.Tip(u.Cheaper.Count == 1
                    ? $"Stop warning about {u.By.Price:N0} from {SellerName(u.By)}. If they change price, or someone else undercuts, it warns again."
                    : $"Stop warning about these {u.Cheaper.Count} cheaper listings. If any of them change price, or someone new undercuts, it warns again.");
                ImGui.SameLine();
                if (Widgets.SmallButton("Mute", ButtonKind.Ghost)) undercuts.Mute(u.Key);
                Widgets.Tip("Never warn about this item (unmute at the bottom of this page). Runs still reprice it normally.");
                ImGui.SameLine();
                if (Widgets.SmallButton("Full page", ButtonKind.Ghost))
                    item = new ItemRef(u.Key, u.ItemId, u.IsHq, u.Name, u.Retainer, u.MyPrice, u.Quantity);
                Widgets.Tip("Open the item's full listings page.");
            }) { Fixed = 215 },
        },
    };

    /// <summary>The listings under an opened undercut row, so you can tell an outlier at a glance.</summary>
    private void DrawUndercutListings(Undercut u)
    {
        var dl = ImGui.GetWindowDrawList();

        if (!Store.Markets.TryGetValue(u.Key, out var m))
        {
            Widgets.Faint("No saved listings for this item.");
        }
        else
        {
            Widgets.Colored($"Seen {Board.Ago(m.Captured)}{(m.FromUniversalis ? " via Universalis" : " in game")} · {m.Offers.Count} listing{(m.Offers.Count == 1 ? "" : "s")}", Theme.TextFaint);
            const float cPrice = 0, cQty = 100, cSeller = 150, cTag = 330, cBtn = 470;
            float x0 = ImGui.GetCursorPosX();
            int shownCount = 0;
            bool yourLineDrawn = false;
            foreach (var o in m.Offers.OrderBy(o => o.Price))
            {
                if (shownCount >= 15) break;
                bool otherQ = !cfg.QualityCounts(u.Key, u.IsHq, o.IsHq);
                bool ignored = !o.IsMine && cfg.IsIgnored(u.Key, o);
                bool cheaper = !o.IsMine && !otherQ && !ignored && o.Price < u.MyPrice;

                // A thin line where your price sits in the list.
                if (!yourLineDrawn && o.Price >= u.MyPrice)
                {
                    var lp = ImGui.GetCursorScreenPos();
                    dl.AddLine(lp + new Vector2(0, 1), lp + new Vector2(cBtn + 80, 1), Theme.U32(Theme.Alpha(Theme.Teal, 0.5f)), 1f);
                    yourLineDrawn = true;
                }

                ImGui.PushID(shownCount++);
                var rowY = ImGui.GetCursorPosY();
                var tc = otherQ || ignored ? Theme.TextFaint : o.IsMine ? Theme.Teal : cheaper ? Theme.Red : Theme.Text;
                ImGui.SetCursorPos(new Vector2(x0 + cPrice, rowY)); Widgets.Colored($"{o.Price:N0}", tc);
                ImGui.SetCursorPos(new Vector2(x0 + cQty, rowY)); Widgets.Colored($"×{o.Quantity}", Theme.TextMuted);
                ImGui.SetCursorPos(new Vector2(x0 + cSeller, rowY)); Widgets.Colored(SellerName(o), otherQ || ignored ? Theme.TextFaint : Theme.Text);
                if (o.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
                ImGui.SetCursorPos(new Vector2(x0 + cTag, rowY));
                if (o.IsMine) Widgets.Pill("YOURS", Theme.Teal);
                else if (ignored) Widgets.Pill("IGNORED", Theme.TextMuted);
                else if (otherQ) Widgets.Pill("NOT COMPARED", Theme.TextFaint);
                else if (cheaper) Widgets.Pill("CHEAPER", Theme.Red);
                ImGui.SetCursorPos(new Vector2(x0 + cBtn, rowY));
                if (!o.IsMine && !otherQ)
                {
                    if (ignored) { if (Widgets.SmallButton("Unignore", ButtonKind.Ghost)) { cfg.UnignoreOffer(u.Key, o); undercuts.Invalidate(); } }
                    else if (Widgets.SmallButton("Ignore")) { cfg.IgnoreOffer(u.Key, o); undercuts.Invalidate(); }
                }
                else ImGui.Dummy(new Vector2(1, ImGui.GetTextLineHeight()));
                ImGui.PopID();
            }
            if (m.Offers.Count > 15) Widgets.Faint($"+{m.Offers.Count - 15} more on the full page");
        }
    }

    private void DrawMuted(float width)
    {
        if (cfg.MutedUndercuts.Count == 0) return;
        ImGui.Dummy(new Vector2(0, 4));
        Widgets.SectionLabel($"MUTED ITEMS ({cfg.MutedUndercuts.Count})");
        foreach (var key in cfg.MutedUndercuts.ToList())
        {
            ImGui.PushID("mu" + key);
            Store.Markets.TryGetValue(key, out var m);
            Widgets.Colored(m?.Name ?? $"Item {key}", Theme.TextMuted);
            if (key.EndsWith(":1")) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
            ImGui.SameLine();
            if (Widgets.SmallButton("Unmute", ButtonKind.Ghost)) undercuts.Unmute(key);
            ImGui.PopID();
        }
    }

    // ================================================================== flags
}
