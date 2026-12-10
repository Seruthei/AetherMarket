using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>The Rules page: per-item settings.</summary>
public sealed partial class MainWindow
{
    private void DrawRules(float width)
    {
        Widgets.PageTitle("Ignores & approvals", null);

        // ---- approvals ----
        Widgets.SectionLabel("APPROVALS WAITING");
        if (cfg.Approvals.Count == 0) Widgets.Faint("None. Approve a flagged item and it waits here until its next check.");
        foreach (var (key, a) in cfg.Approvals.OrderBy(x => x.Value.Name).ToList())
        {
            ImGui.PushID("ap" + key);
            Widgets.BeginCard(width, Theme.Good);
            Widgets.Colored(a.Name, Theme.Text);
            if (a.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
            Widgets.Muted($"May go to {a.Price:N0} once{(a.Retainer.Length > 0 ? $" · {a.Retainer}" : "")} · approved {Board.Ago(a.Added)}");
            if (Widgets.SmallButton("Cancel", ButtonKind.Ghost)) { cfg.Approvals.Remove(key); cfg.Save(); }
            if (a.Retainer.Length > 0) { ImGui.SameLine(); RunItemButton(a.Retainer, a.Name, a.IsHq); }
            Widgets.EndCard();
            ImGui.PopID();
        }

        // ---- ignored listings ----
        ImGui.Dummy(new Vector2(0, 6));
        Widgets.SectionLabel("IGNORED LISTINGS");
        Widgets.Faint("Specific listings left out of the price math. Each one drops off by itself once that listing is gone or its price changes.");
        if (cfg.IgnoredOffers.Count == 0) Widgets.Faint("None.");
        foreach (var (key, list) in cfg.IgnoredOffers.ToList())
        {
            ImGui.PushID("io" + key);
            Store.Markets.TryGetValue(key, out var m);
            var name = m?.Name ?? $"Item {key}";
            Widgets.BeginCard(width, Theme.Accent);
            Widgets.Colored(name, Theme.Text);
            if (key.EndsWith(":1")) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
            if (m != null)
            {
                ImGui.SameLine(Widgets.CardInnerWidth - 120);
                if (Widgets.SmallButton("See listings"))
                    item = new ItemRef(key, m.ItemId, m.IsHq, m.Name, m.Retainer, m.MyPrice, m.MyQuantity);
            }
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                ImGui.PushID(i);
                Widgets.Colored($"{o.Price:N0}", Theme.Text);
                ImGui.SameLine(); Widgets.Colored($"from {(o.RetainerName.Length > 0 ? o.RetainerName : "unknown seller")}{(o.IsHq ? " (HQ)" : "")} · ignored {Board.Ago(o.Added)}", Theme.TextMuted);
                ImGui.SameLine();
                if (Widgets.SmallButton("Unignore", ButtonKind.Ghost))
                {
                    list.RemoveAt(i);
                    if (list.Count == 0) cfg.IgnoredOffers.Remove(key);
                    cfg.Save();
                    ImGui.PopID();
                    break;
                }
                ImGui.PopID();
            }
            Widgets.EndCard();
            ImGui.PopID();
        }

        // ---- ignored items ----
        ImGui.Dummy(new Vector2(0, 6));
        Widgets.SectionLabel("IGNORED ITEMS");
        Widgets.Faint("Items whose price is never touched. A price-war pause is checked every few hours and lifts by itself when the item sells.");
        var ignoredItems = cfg.Rules.Where(r => r.Value.Kind == ItemRuleKind.Ignore).OrderBy(r => r.Value.Name).ToList();
        if (ignoredItems.Count == 0) Widgets.Faint("None. Right-click a listing to ignore an item.");
        foreach (var (key, r) in ignoredItems)
        {
            ImGui.PushID("ii" + key);
            Widgets.BeginCard(width);
            Widgets.Colored(r.Name, Theme.Text);
            if (r.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
            if (r.PriceWar) { ImGui.SameLine(); Widgets.Pill("PRICE WAR · PAUSED", Theme.Accent); }
            ImGui.SameLine();
            Widgets.Colored(r.PriceWar ? $"since {r.Added:g} · checked {InTime((r.NextCheck ?? DateTime.Now) - DateTime.Now)}" : $"since {r.Added:g}", Theme.TextFaint);
            ImGui.SameLine(Widgets.CardInnerWidth - 80);
            if (Widgets.SmallButton("Remove", ButtonKind.Ghost)) { cfg.Rules.Remove(key); cfg.Save(); }
            Widgets.EndCard();
            ImGui.PopID();
        }
    }

    // ================================================================== helpers

    private void SetIgnoreItem(uint itemId, bool hq, string name)
    {
        var key = Configuration.Key(itemId, hq);
        cfg.Rules[key] = new ItemRule { ItemId = itemId, IsHq = hq, Name = name, Kind = ItemRuleKind.Ignore };
        cfg.Flags.Remove(key);
        cfg.Approvals.Remove(key);
        cfg.Save();
    }
}
