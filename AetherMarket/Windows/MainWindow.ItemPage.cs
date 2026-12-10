using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>One item's page: who else sells it, and what a run would do.</summary>
public sealed partial class MainWindow
{
    private void DrawItemPage(ItemRef it, float width)
    {
        if (Widgets.Link($"← Back to {PageName(page)}##back")) { item = null; return; }
        ImGui.Dummy(new Vector2(0, 2));

        Widgets.Heading(it.Name, 1.3f, Theme.Text);
        if (it.IsHq) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 4); Widgets.Pill("HQ", Theme.Amber); }
        bool ignoredItem = cfg.Rules.TryGetValue(it.Key, out var rule) && rule.Kind == ItemRuleKind.Ignore;
        if (ignoredItem) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 4); Widgets.Pill("IGNORED ITEM", Theme.TextMuted); }

        Store.Markets.TryGetValue(it.Key, out var m);
        int myPrice = it.MyPrice > 0 ? it.MyPrice : m?.MyPrice ?? 0;
        Widgets.Muted($"Your listing: {myPrice:N0} gil × {it.Quantity} on {it.Retainer}");

        // Per item: let HQ and NQ compete (cosmetics etc., where quality doesn't matter).
        if (cfg.MatchQuality && it.ItemId != 0)
        {
            bool anyQ = cfg.AnyQualityItems.Contains(it.ItemId);
            if (Widgets.Checkbox($"Compare against HQ and NQ (quality doesn't matter for this item)##anyq{it.ItemId}", ref anyQ))
            {
                if (anyQ) cfg.AnyQualityItems.Add(it.ItemId);
                else cfg.AnyQualityItems.Remove(it.ItemId);
                cfg.Save();
                undercuts.Invalidate();
            }
            Widgets.Tip("Off: only listings of the same quality as yours count (your Match quality setting).\n" +
                        "On: the cheapest listing counts whether it's HQ or NQ. Good for cosmetics and glamour.\n" +
                        "Applies to both HQ and NQ stacks of this item.");
        }

        if (m == null)
        {
            Widgets.BeginCard(width);
            Widgets.Colored("No listings saved for this item yet", Theme.Text);
            Widgets.Muted("Listings are saved every time a run checks this item's market. Run this retainer, then come back here.");
            ImGui.Dummy(new Vector2(0, 2));
            RunItemButton(it.Retainer, it.Name, it.IsHq);
            Widgets.EndCard();
            return;
        }

        Widgets.Faint($"Listings as of {m.Captured:g} ({Board.Ago(m.Captured)}). They refresh the next time this item is checked.");
        ImGui.Dummy(new Vector2(0, 2));

        cfg.Approvals.TryGetValue(it.Key, out var approval);
        var (d, rows) = Pricing.Explain(m, myPrice, it.Key, cfg, trusted: false, approvedTo: approval?.Price);
        var lowestCounted = Pricing.LowestCounted(m, it.Key, cfg);
        cfg.IgnoredOffers.TryGetValue(it.Key, out var ignored);

        // ---- what the next run would do ----
        Widgets.BeginCard(width, VerdictColor(d.Verdict));
        Widgets.Colored("NEXT RUN", Theme.TextFaint);
        if (ignoredItem)
            Widgets.Colored("Leaves this item alone (it's on your ignore list).", Theme.TextMuted, wrap: true);
        else
        {
            var line = d.Verdict switch
            {
                Verdict.Undercut => $"Goes from {myPrice:N0} to {d.NewPrice:N0}",
                Verdict.AlreadyCheapest => $"Stays at {myPrice:N0}: you're already the cheapest",
                Verdict.NoCompetition => $"Stays at {myPrice:N0}: nobody else counts",
                _ => d.NewPrice is int np ? $"Moves to {np:N0} only, and flags" : $"Holds at {myPrice:N0} and flags",
            };
            Widgets.Heading(line, 1.1f, VerdictColor(d.Verdict));
            Widgets.Colored(d.Reason, Theme.TextMuted, wrap: true);
        }
        Widgets.Faint("Worked out from the saved listings below with your current settings and ignores. The real market may have moved.");

        ImGui.Dummy(new Vector2(0, 2));
        if (Widgets.Button("Ignore lowest listing##ignlow", ButtonKind.Primary, enabled: lowestCounted != null) && lowestCounted != null)
            cfg.IgnoreOffer(it.Key, lowestCounted);
        Widgets.Tip(lowestCounted != null
            ? $"Leave out {lowestCounted.Price:N0} from {SellerName(lowestCounted)}.\nThe next one up counts instead. If that seller changes price, or anyone else lists, it counts again."
            : "Nothing left to ignore.");
        if (ignored is { Count: > 0 })
        {
            ImGui.SameLine();
            if (Widgets.Button($"Stop ignoring all {ignored.Count}##clrign")) { cfg.IgnoredOffers.Remove(it.Key); cfg.Save(); }
        }
        if (d.Verdict == Verdict.Flagged && !ignoredItem && d.Lowest is int low)
        {
            ImGui.SameLine();
            int want = Math.Max(1, low - Math.Max(1, cfg.UndercutAmount));
            if (approval == null)
            {
                if (Widgets.Button("Approve this change##appr", ButtonKind.Good))
                    cfg.Approve(it.ItemId, it.IsHq, it.Name, it.Retainer, want);
                Widgets.Tip($"Allow going to {want:N0} once, on this item's next check.");
            }
            else if (Widgets.Button("Undo approval##unappr", ButtonKind.Ghost)) { cfg.Approvals.Remove(it.Key); cfg.Save(); }
        }
        ImGui.SameLine();
        RunItemButton(it.Retainer, it.Name, it.IsHq);
        Widgets.EndCard();

        // ---- listings table ----
        Widgets.BeginCard(width);
        Widgets.Colored($"LISTINGS ({rows.Count}{(rows.Count >= 60 ? ", cheapest 60" : "")})", Theme.TextFaint);
        if (rows.Count == 0) Widgets.Muted("Nobody was selling this when it was checked.");
        else if (ImGui.BeginTable("##offers", 5, ImGuiTableFlags.SizingStretchProp, new Vector2(Widgets.CardInnerWidth, 0)))
        {
            ImGui.TableSetupColumn("Price", ImGuiTableColumnFlags.WidthFixed, 110);
            ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 50);
            ImGui.TableSetupColumn("Seller", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 200);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 90);

            ImGui.TableNextRow();
            foreach (var h in new[] { "PRICE", "QTY", "SELLER", "", "" })
            {
                ImGui.TableNextColumn();
                Widgets.Colored(h, Theme.TextFaint);
            }

            for (int i = 0; i < rows.Count; i++)
            {
                var (o, role) = rows[i];
                ImGui.PushID(i);
                ImGui.TableNextRow();
                if (role == Pricing.OfferRole.Lowest)
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, Theme.U32(Theme.Alpha(Theme.Accent, 0.14f)));

                bool dim = role is Pricing.OfferRole.Ignored or Pricing.OfferRole.OtherQuality or Pricing.OfferRole.Mine;
                var tc = dim ? Theme.TextFaint : Theme.Text;

                ImGui.TableNextColumn(); Widgets.Colored($"{o.Price:N0}", role == Pricing.OfferRole.Lowest ? Theme.AccentHover : tc);
                ImGui.TableNextColumn(); Widgets.Colored(o.Quantity.ToString(), dim ? Theme.TextFaint : Theme.TextMuted);
                ImGui.TableNextColumn(); Widgets.Colored(SellerName(o), tc);
                if (o.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }

                ImGui.TableNextColumn();
                switch (role)
                {
                    case Pricing.OfferRole.Lowest: Widgets.Pill("LOWEST · YOU UNDERCUT THIS", Theme.Accent); break;
                    case Pricing.OfferRole.Bait: Widgets.Pill("BAIT · SKIPPED BY FILTER", Theme.Amber); break;
                    case Pricing.OfferRole.Ignored: Widgets.Pill("IGNORED BY YOU", Theme.TextMuted); break;
                    case Pricing.OfferRole.OtherQuality: Widgets.Pill(o.IsHq ? "HQ · NOT COMPARED" : "NQ · NOT COMPARED", Theme.TextFaint); break;
                    case Pricing.OfferRole.Mine: Widgets.Pill("YOURS", Theme.Teal); break;
                }

                ImGui.TableNextColumn();
                if (role is Pricing.OfferRole.Lowest or Pricing.OfferRole.Competitor or Pricing.OfferRole.Bait)
                {
                    if (Widgets.SmallButton("Ignore")) cfg.IgnoreOffer(it.Key, o);
                    Widgets.Tip("Leave this listing out. If this seller changes price, it counts again.");
                }
                else if (role == Pricing.OfferRole.Ignored)
                {
                    if (Widgets.SmallButton("Unignore", ButtonKind.Ghost)) cfg.UnignoreOffer(it.Key, o);
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        Widgets.EndCard();
    }

    private static string SellerName(SeenOffer o) => o.RetainerName.Length > 0 ? o.RetainerName : $"Retainer {o.RetainerId % 100000}";

    /// <summary>Flagged items grouped by retainer, in the shape Runner.Start(targets:) wants.</summary>
    private Dictionary<string, HashSet<string>> FlagTargets(string? retainer = null) =>
        cfg.Flags.Values
            .Where(f => f.Retainer.Length > 0 && (retainer == null || f.Retainer == retainer))
            .GroupBy(f => f.Retainer)
            .ToDictionary(g => g.Key, g => g.Select(f => Runner.MatchKey(f.Name, f.IsHq)).ToHashSet());

    private string RunTip => runner.Running ? "There's a run in progress." : "Away from a bell, it walks to the nearest one (or teleports to a city first).";

    /// <summary>Re-checks only the flagged items on one retainer.</summary>
    private void RunFlaggedButton(string retainer, ButtonKind kind = ButtonKind.Secondary)
    {
        int n = cfg.Flags.Values.Count(f => f.Retainer == retainer);
        if (n == 0) return;
        if (Widgets.Button($"Re-check {retainer}{(n > 1 ? $" ({n})" : "")}##rf{retainer}", kind, enabled: !runner.Running))
            runner.Start(targets: FlagTargets(retainer));
        Widgets.Tip($"Only re-check the {n} flagged item{(n > 1 ? "s" : "")} on {retainer}, nothing else.\n{RunTip}");
    }

    /// <summary>Re-checks just one item on one retainer.</summary>
    private void RunItemButton(string retainer, string name, bool hq)
    {
        if (retainer.Length == 0) return;
        if (Widgets.Button($"Re-check this item##ri{retainer}{name}{hq}", ButtonKind.Secondary, enabled: !runner.Running))
            runner.Start(targets: new() { [retainer] = new HashSet<string> { Runner.MatchKey(name, hq) } });
        Widgets.Tip($"Price-check only this item on {retainer}, nothing else.\n{RunTip}");
    }

    // ================================================================== undercuts
}
