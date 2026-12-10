using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>The Flags page: price changes waiting for your OK.</summary>
public sealed partial class MainWindow
{
    private void DrawFlags(float width)
    {
        Widgets.PageTitle("Flags", "A guard stopped a big price drop. Approve lets that one drop through on the item's next check, only once. A bigger drop later gets flagged again.");

        // Items that ended in an error (price window didn't open, no market data, ...).
        var errors = ErrorRows();
        if (errors.Count > 0)
        {
            Widgets.BeginCard(width, Theme.Red);
            Widgets.Colored($"{errors.Count} item{(errors.Count == 1 ? "" : "s")} couldn't be checked", Theme.Text);
            Widgets.Muted(runner.Running
                ? "Each gets one automatic retry this run (after its retainer's list, or at the end). \"Check next\" does it right away."
                : "Re-check one, or run its retainer again.");
            foreach (var (sec, row) in errors)
            {
                ImGui.PushID($"err{sec.Id}_{row.Slot}");
                ImGui.AlignTextToFramePadding();
                Widgets.Colored(Widgets.Fit(row.Name, 260), Theme.Text);
                ImGui.SameLine(); Widgets.Colored(sec.Name, Theme.TextMuted);
                ImGui.SameLine(); Widgets.Colored(Widgets.Fit(row.Note, Math.Max(120, width - 620)), Theme.Red);
                ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), width - 200));
                CheckNextButton(sec.Name, row.Name, row.ItemId, row.IsHq, "e");
                OnlyMineButton(row, "eom");
                ImGui.PopID();
            }
            Widgets.EndCard();
            ImGui.Dummy(new Vector2(0, 4));
        }

        if (cfg.Flags.Count == 0)
        {
            Widgets.BeginCard(width);
            Widgets.Colored("Nothing flagged", Theme.Text);
            Widgets.Muted("Items that trip a guard show up here until you approve, ignore or dismiss them.");
            Widgets.EndCard();
            return;
        }

        // Re-check only the flagged items: all of them, or one retainer's.
        {
            var byRetainer = cfg.Flags.Values.Where(f => f.Retainer.Length > 0).GroupBy(f => f.Retainer).ToList();
            int approvedCount = cfg.Flags.Keys.Count(k => cfg.Approvals.ContainsKey(k));
            Widgets.BeginCard(width, Theme.Accent);
            Widgets.Colored($"{cfg.Flags.Count} flagged on {byRetainer.Count} retainer{(byRetainer.Count == 1 ? "" : "s")}" +
                            (approvedCount > 0 ? $" · {approvedCount} approved" : ""), Theme.Text);
            Widgets.Muted("These only open the flagged items' price windows and check their markets. Nothing else on the retainers is touched.");
            if (Widgets.Button("Re-check all flagged##rfall", ButtonKind.Primary, enabled: !runner.Running))
                runner.Start(targets: FlagTargets());
            Widgets.Tip($"Visits only the retainers with flags and re-checks only the flagged items.\n{RunTip}");
            foreach (var g in byRetainer)
            {
                ImGui.SameLine();
                RunFlaggedButton(g.Key);
            }
            Widgets.EndCard();
            ImGui.Dummy(new Vector2(0, 4));
        }

        foreach (var (key, f) in cfg.Flags.OrderByDescending(x => x.Value.LastSeen).ToList())
        {
            ImGui.PushID(key);
            bool approved = cfg.Approvals.ContainsKey(key);
            Widgets.BeginCard(width, approved ? Theme.Good : Theme.Amber);

            AetherMarket.UI.ItemIcon.Draw(f.ItemId, f.IsHq, ImGui.GetTextLineHeight() * 1.6f);
            Widgets.Heading(f.Name, 1.08f, Theme.Text);
            if (f.IsHq) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2); Widgets.Pill("HQ", Theme.Amber); }
            if (f.TimesSeen > 1) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2); Widgets.Pill($"FLAGGED {f.TimesSeen}×", Theme.Amber); }
            WarPill(key, 2);
            if (approved)
            {
                ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
                Widgets.Pill(runner.IsCheckNextQueued(f.Retainer, f.Name, f.IsHq) ? "APPROVED · CHECKING NEXT"
                             : runner.IsRecheckQueued(f.Retainer, f.Name, f.IsHq) ? "APPROVED · RE-CHECKING LATER THIS RUN"
                             : "APPROVED · APPLIES ON NEXT CHECK", Theme.Good);
            }

            var live = LiveFlag(key, f);
            var stats = $"{f.Retainer}  ·  yours {f.CurrentPrice:N0}  ·  lowest {live.Lowest:N0}";
            if (live.Ignored > 0) stats += $" (after {live.Ignored} ignored)";
            if (live.StillFlagged) stats += $"  ·  would go to {live.Want:N0}";
            stats += $"  ·  {Board.Ago(f.LastSeen)}";
            Widgets.Muted(stats);
            if (cfg.RuleFor(f.ItemId, f.IsHq) is { } sr && (sr.Floor > 0 || sr.Ceiling > 0))
                Widgets.Faint($"Your sell list: floor {(sr.Floor > 0 ? sr.Floor.ToString("N0") : "none")}, ceiling {(sr.Ceiling > 0 ? sr.Ceiling.ToString("N0") : "none")}");
            if (live.StillFlagged)
                Widgets.Colored(live.Reason, Theme.Amber, wrap: true);
            else
                Widgets.Colored($"With your ignores this no longer trips a guard. {live.Settled}", Theme.Good, wrap: true);
            ImGui.Dummy(new Vector2(0, 2));

            if (live.StillFlagged)
            {
                if (!approved)
                {
                    if (Widgets.Button("Approve this change", ButtonKind.Good)) cfg.Approve(f.ItemId, f.IsHq, f.Name, f.Retainer, live.Want);
                    Widgets.Tip($"Allow going to {live.Want:N0} once, on this item's next check." +
                                (runner.Running ? "\nDuring a run it's checked next, right after the item in progress, then the run carries on where it was." : ""));
                }
                else if (Widgets.Button("Undo approval", ButtonKind.Ghost)) { cfg.Approvals.Remove(key); cfg.Save(); }
                ImGui.SameLine();
            }

            Store.Markets.TryGetValue(key, out var m);
            var lowest = m != null ? Pricing.LowestCounted(m, key, cfg) : null;
            if (lowest != null)
            {
                if (Widgets.Button("Ignore lowest listing")) cfg.IgnoreOffer(key, lowest);
                Widgets.Tip($"Leave out {lowest.Price:N0} from {SellerName(lowest)} (handy for one annoying low seller).");
                ImGui.SameLine();
            }
            if (Widgets.Button("See listings"))
                item = new ItemRef(key, f.ItemId, f.IsHq, f.Name, f.Retainer, f.CurrentPrice, m?.MyQuantity ?? 0);
            ImGui.SameLine();
            RunItemButton(f.Retainer, f.Name, f.IsHq);
            ImGui.SameLine();
            if (Widgets.Button("Ignore item", ButtonKind.Ghost)) SetIgnoreItem(f.ItemId, f.IsHq, f.Name);
            Widgets.Tip("Never touch this item's price on future runs.");
            ImGui.SameLine();
            if (Widgets.Button("Dismiss", ButtonKind.Ghost)) { cfg.Flags.Remove(key); cfg.Approvals.Remove(key); cfg.Save(); }
            Widgets.Tip("Clear it for now. It flags again if the guard trips again.");

            if (Widgets.EndCard(clickable: true))
                item = new ItemRef(key, f.ItemId, f.IsHq, f.Name, f.Retainer, f.CurrentPrice, m?.MyQuantity ?? 0);
            ImGui.PopID();
        }
    }

    /// <summary>
    /// A flag's numbers worked out again from the saved listings, minus whatever you've ignored since,
    /// so "lowest" and "would go to" move as soon as you ignore a listing. Falls back to the flag as recorded.
    /// </summary>
    private (int Lowest, int Want, string Reason, Verdict Verdict, int Ignored) LiveFlagFull(string key, OpenFlag f)
    {
        int ignored = cfg.IgnoredOffers.TryGetValue(key, out var ign) ? ign.Count : 0;
        if (!Store.Markets.TryGetValue(key, out var m))
            return (f.Lowest, f.WantedPrice, f.Reason, Verdict.Flagged, ignored);

        var d = Pricing.DecideFor(f.CurrentPrice, f.IsHq, m.Offers, m.Sales, key, cfg, trusted: false);
        int lowest = d.Lowest ?? 0;
        int want = d.Lowest is int l ? Math.Max(1, l - Math.Max(1, cfg.UndercutAmount)) : f.CurrentPrice;
        return (lowest, want, d.Reason, d.Verdict, ignored);
    }

    private (int Lowest, int Want, string Reason, bool StillFlagged, int Ignored, string Settled) LiveFlag(string key, OpenFlag f)
    {
        var x = LiveFlagFull(key, f);
        var settled = x.Verdict switch
        {
            Verdict.Undercut => $"Next run goes to {x.Want:N0} (lowest is now {x.Lowest:N0}). Run {f.Retainer} to apply it.",
            Verdict.AlreadyCheapest => "You're already the cheapest once those are left out, so the price stays.",
            Verdict.NoCompetition => "Nobody else counts once those are left out, so the price stays.",
            _ => "",
        };
        return (x.Lowest, x.Want, x.Reason, x.Verdict == Verdict.Flagged, x.Ignored, settled);
    }

    // ================================================================== history
}
