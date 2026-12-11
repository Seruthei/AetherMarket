using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>The Listings page: every retainer's items and what the last run did with them.</summary>
public sealed partial class MainWindow
{
    private void DrawListings(float width)
    {
        var (total, done, repriced, flagged) = Totals();

        float gap = 8;
        float tileW = (width - gap * 4) / 5;
        Widgets.StatTile("checked", total > 0 ? $"{done} / {total}" : "–", Theme.Text, tileW);
        ImGui.SameLine(0, gap);
        Widgets.StatTile("repriced", repriced.ToString(), Theme.Good, tileW);
        ImGui.SameLine(0, gap);
        Widgets.StatTile("flagged", flagged.ToString(), flagged > 0 ? Theme.Amber : Theme.TextMuted, tileW);
        ImGui.SameLine(0, gap);
        long listedValue;
        int listedCount;
        lock (runner.Board.Lock)
        {
            var rows = runner.Board.Sections.SelectMany(s => s.Rows).Where(r => r.State != RowState.Gone && r.ShownPrice > 0).ToList();
            listedValue = rows.Sum(r => (long)r.ShownPrice * Math.Max(1, r.Quantity));
            listedCount = rows.Count;
        }
        if (listedCount == 0) listedValue = undercuts.ListedValue();
        Widgets.StatTile("gil listed", $"{listedValue:N0}", Theme.Teal, tileW);
        Widgets.Tip("Price × quantity of everything you have on the market right now.");
        ImGui.SameLine(0, gap);
        var last = Store.Runs.FirstOrDefault(r => r != runner.CurrentRun);
        Widgets.StatTile(runner.Running ? "elapsed" : "last run",
                         runner.Running ? $"{runner.Elapsed.Elapsed:m\\:ss}" : last != null ? Board.Ago(last.Started) : "never",
                         Theme.Text, tileW);

        Widgets.Search("##listsearch", ref listSearch, "Find a listing", Theme.Px(260));
        var find = listSearch.Trim();
        if (find.Length > 0)
        {
            int hits;
            lock (runner.Board.Lock) hits = runner.Board.Sections.Sum(s => s.Rows.Count(ListingShown));
            ImGui.SameLine(0, Theme.Px(12));
            ImGui.AlignTextToFramePadding();
            Widgets.Colored(hits == 0 ? "Nothing listed matches" : $"{hits} listing{(hits == 1 ? "" : "s")}", hits == 0 ? Theme.Amber : Theme.TextMuted);
        }
        Widgets.Faint("Click any item to see who else is selling it and leave out listings you don't want to compete with.");

        retainerInfo = GameUi.GetRetainers().ToDictionary(r => r.Id);
        lock (runner.Board.Lock)
        {
            var board = runner.Board;
            if (board.Sections.Count == 0)
            {
                Widgets.Empty(width, FontAwesomeIcon.Bell, "No retainers loaded yet", "Open a summoning bell and this fills with your retainers and their listings.");
            }
            for (int si = 0; si < board.Sections.Count; si++)
                DrawSection(board, si, width);
            lastCursor = board.Cursor;

        }
    }

    private string listSearch = "";

    /// <summary>Whether a row is drawn: not a hidden sold one, and it matches what's typed in the search box.</summary>
    private bool ListingShown(ListingRow r)
    {
        if (!cfg.ShowSoldRows && r.State == RowState.Gone) return false;
        var find = listSearch.Trim();
        if (find.Length == 0) return true;
        foreach (var word in find.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!r.Name.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private void DrawSection(Board board, int si, float width)
    {
        var s = board.Sections[si];
        // Searching: a retainer with nothing that matches isn't shown at all.
        if (listSearch.Trim().Length > 0 && !s.Rows.Any(ListingShown)) return;
        var dl = ImGui.GetWindowDrawList();
        float lh = ImGui.GetTextLineHeight();

        bool thisRunning = runner.Running && runner.InRun(s);
        var (accent, label) = s.State switch
        {
            SectionState.Active => (Theme.Blue, "IN PROGRESS"),
            SectionState.Done => (Theme.Teal, "DONE"),
            SectionState.Skipped => (Theme.TextFaint, s.SkipReason.ToUpperInvariant()),
            _ => (Theme.TextMuted, thisRunning ? "UP NEXT" : ""),
        };
        int listed = Math.Max(s.ListedCount, s.Rows.Count(r => r.State != RowState.Gone));
        int approved = s.Rows.Count(r => r.ItemId != 0 && cfg.Approvals.ContainsKey(Configuration.Key(r.ItemId, r.IsHq)));

        ImGui.Dummy(new Vector2(0, 6));
        var p = ImGui.GetCursorScreenPos();
        float hh = lh * 2 + 22;
        dl.AddRectFilled(p, p + new Vector2(width, hh), Theme.U32(Theme.Card), Theme.Rounding);
        if (s.State == SectionState.Active) dl.AddRectFilled(p, p + new Vector2(width, hh), Theme.U32(Theme.Alpha(accent, 0.10f)), Theme.Rounding);
        dl.AddRect(p, p + new Vector2(width, hh), Theme.U32(Theme.Border), Theme.Rounding);
        dl.AddRectFilled(p + new Vector2(0, 8), p + new Vector2(3, hh - 8), Theme.U32(accent), 2f);

        ImGui.SetCursorScreenPos(p + new Vector2(16, 9));
        Widgets.Heading(s.Name, 1.08f, Theme.Text);
        if (label.Length > 0) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2); Widgets.Pill(label, accent); }
        if (approved > 0) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2); Widgets.Pill($"{approved} APPROVED", Theme.Good); }
        if (retainerInfo.TryGetValue(s.Id, out var ri))
        {
            ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
            if (ri.VentureReady) Widgets.Pill("VENTURE READY", Theme.Teal);
            else if (ri.VentureIdle) Widgets.Pill("NO VENTURE", Theme.Amber);
            else if (ri.VentureDoneAt is DateTime done)
            {
                var remain = done - DateTime.Now;
                Widgets.Pill(remain.TotalHours >= 1 ? $"VENTURE {(int)remain.TotalHours}h {remain.Minutes}m" : $"VENTURE {Math.Max(1, remain.Minutes)}m", Theme.TextFaint);
            }
        }

        ImGui.SetCursorScreenPos(p + new Vector2(16, 13 + lh));
        var summary = $"{s.DoneCount} of {listed} checked";
        if (s.Count(RowState.Repriced) > 0) summary += $" · {s.Count(RowState.Repriced)} repriced";
        if (s.Count(RowState.Flagged) > 0) summary += $" · {s.Count(RowState.Flagged)} flagged";
        int gone = s.Count(RowState.Gone);
        long secValue = s.Rows.Where(r => r.State != RowState.Gone).Sum(r => (long)r.ShownPrice * Math.Max(1, r.Quantity));
        if (secValue > 0) summary += $" · {Undercuts.Gil(secValue)} gil listed";
        Widgets.Colored(summary, Theme.TextMuted);
        if (gone > 0)
        {
            // Click to show or hide them (one setting for all retainers).
            ImGui.SameLine(0, 4);
            Widgets.Colored("·", Theme.TextMuted);
            ImGui.SameLine(0, 4);
            if (Widgets.Link($"{gone} sold/pulled ({(cfg.ShowSoldRows ? "hide" : "show")})##gone{s.Id}"))
            {
                cfg.ShowSoldRows = !cfg.ShowSoldRows;
                cfg.Save();
            }
        }
        int uc = undercuts.CountFor(s.Id);
        if (uc > 0)
        {
            ImGui.SameLine();
            if (Widgets.Link($"{uc} undercut →##uc{s.Id}")) OpenUndercuts(s.Id);
        }

        // Right side: [Re-check N flagged] [Run all items], then a mini progress bar.
        int flaggedHere = cfg.Flags.Values.Count(f => f.Retainer == s.Name);
        const float btnW = 130;
        float right = p.X + width - 14;
        float by = p.Y + (hh - ImGui.GetFrameHeight()) * 0.5f;
        float left = right - btnW;
        ImGui.SetCursorScreenPos(new Vector2(left, by));
        if (Widgets.Button($"Run all items##run{s.Id}", ButtonKind.Secondary, btnW, enabled: !runner.Running))
            runner.Start(s.Id);
        Widgets.Tip($"Check every listing on {s.Name}.");
        if (flaggedHere > 0)
        {
            const float fW = 150;
            left -= fW + 8;
            ImGui.SetCursorScreenPos(new Vector2(left, by));
            if (Widgets.Button($"Re-check {flaggedHere} flagged##rf{s.Id}", ButtonKind.Primary, fW, enabled: !runner.Running))
                runner.Start(targets: FlagTargets(s.Name));
            Widgets.Tip($"Only re-check the flagged item{(flaggedHere > 1 ? "s" : "")} on {s.Name}, nothing else." +
                        (approved > 0 ? $"\nYour {approved} approval{(approved > 1 ? "s" : "")} get used on this run." : ""));
        }

        float barW = Math.Min(160, width * 0.15f);
        ImGui.SetCursorScreenPos(new Vector2(left - 16 - barW, p.Y + hh * 0.5f - 3));
        Widgets.ProgressBar(listed > 0 ? (float)s.DoneCount / listed : 0, barW, 6, accent);

        ImGui.SetCursorScreenPos(p + new Vector2(0, hh + 6));
        if (s.State == SectionState.Skipped && s.Rows.Count == 0) return;

        foreach (var r in s.Rows)
            if (ListingShown(r))
                DrawRow(board, si, s, r, width);
    }

    private void DrawRow(Board board, int si, RetainerSection s, ListingRow r, float width)
    {
        var dl = ImGui.GetWindowDrawList();
        float lh = ImGui.GetTextLineHeight();
        var p = ImGui.GetCursorScreenPos();
        bool isCursor = board.Cursor is (int cs, int cr) && cs == si && cr == r.Slot && r.State == RowState.Checking;
        var key = Configuration.Key(r.ItemId, r.IsHq);
        bool approved = r.ItemId != 0 && cfg.Approvals.ContainsKey(key);

        // A flagged row gets a third line with the profit change, so it can be approved from here.
        OpenFlag? flag = null;
        if (r.State == RowState.Flagged && r.ItemId != 0) cfg.Flags.TryGetValue(key, out flag);
        var lf = flag != null ? LiveFlag(key, flag) : default;
        bool showChange = flag != null && lf.StillFlagged;
        float rowH = showChange ? lh * 3 + 19 : lh * 2 + 16;

        var color = StateColor(r.State);
        var fresh = Board.FreshnessOf(r.LastChecked, cfg);
        float fade = r.TouchedThisRun ? 1f : FadeFor(r.LastChecked);

        float x0 = 12;
        float xItem = x0 + 16, xPrice = width * 0.50f, xLow = width * 0.64f, xStatus = width * 0.76f;
        var rmin = p + new Vector2(x0, 0);
        var rmax = p + new Vector2(width, rowH - 4);

        // Whole-row hit area (left of the status column) for click / right-click.
        ImGui.SetCursorScreenPos(p);
        ImGui.InvisibleButton($"##row{si}_{r.Slot}", new Vector2(Math.Max(1, xStatus - 10), rowH - 4));
        bool hovered = ImGui.IsItemHovered();
        bool clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        bool rightClicked = ImGui.IsItemClicked(ImGuiMouseButton.Right);
        var popupId = $"##ctx{si}_{r.Slot}";
        if (hovered && r.ItemId != 0) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        dl.AddRectFilled(rmin, rmax, Theme.U32(Theme.Alpha(hovered ? Theme.CardHover : Theme.Card, fade)), Theme.Rounding);
        float tint = isCursor ? 0.22f : r.TouchedThisRun ? 0.10f : 0f;
        if (tint > 0) dl.AddRectFilled(rmin, rmax, Theme.U32(Theme.Alpha(color, tint * fade)), Theme.Rounding);
        dl.AddRectFilled(rmin + new Vector2(0, 7), new Vector2(rmin.X + 3, rmax.Y - 7), Theme.U32(Theme.Alpha(color, (r.TouchedThisRun ? 1f : 0.5f) * fade)), 2f);
        if (isCursor) dl.AddRect(rmin, rmax, Theme.U32(Theme.Blue), Theme.Rounding, ImDrawFlags.None, 1.5f);

        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, fade);

        // line 1: item name, qty, pills
        ImGui.SetCursorScreenPos(p + new Vector2(xItem, 6));
        // Leave room for the quantity and a couple of tags before the price column.
        float nameMax = Math.Max(80, (xPrice - xItem) * 0.62f);
        if (r.ItemId != 0) AetherMarket.UI.ItemIcon.Draw(r.ItemId, r.IsHq);
        Widgets.Colored(r.Name.Length > 0 ? Widgets.Fit(r.Name, nameMax) : "(not read yet)", r.State == RowState.Gone ? Theme.TextFaint : Theme.Text);
        ImGui.SameLine(); Widgets.Colored($"×{r.Quantity}", Theme.TextMuted);
        if (r.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
        cfg.Rules.TryGetValue(key, out var rule);
        if (r.ItemId != 0 && r.State != RowState.Gone) WarPill(key);
        if (rule is { Kind: ItemRuleKind.Ignore, PriceWar: false }) { ImGui.SameLine(); Widgets.Pill("IGNORED ITEM", Theme.TextMuted); }
        if (cfg.IgnoredOffers.TryGetValue(key, out var ign) && ign.Count > 0) { ImGui.SameLine(); Widgets.Pill($"{ign.Count} LISTING{(ign.Count > 1 ? "S" : "")} IGNORED", Theme.Accent); }
        if (approved) { ImGui.SameLine(); Widgets.Pill("APPROVED", Theme.Good); }
        if (fresh == Freshness.Stale && !r.TouchedThisRun) { ImGui.SameLine(); Widgets.Pill("STALE", Theme.Red); }
        if (fresh == Freshness.Never && !r.TouchedThisRun && r.Name.Length > 0) { ImGui.SameLine(); Widgets.Pill("NEVER CHECKED", Theme.Red); }

        // line 2: note + "checked X ago"
        ImGui.SetCursorScreenPos(p + new Vector2(xItem, 9 + lh));
        var note = r.State switch
        {
            RowState.Pending => "Waiting",
            RowState.Checking => "Checking now…",
            _ => r.Note,
        };
        if (!r.TouchedThisRun && r.State == RowState.Pending && r.Note.Length > 0)
            note = r.Note.StartsWith("Settled") ? r.Note : $"Last run: {r.Note}";
        note += $"  ·  checked {Board.Ago(r.LastChecked)}";
        Widgets.Colored(Widgets.Fit(note, xPrice - xItem - 12), r.State is RowState.Flagged or RowState.Error ? color : Theme.TextMuted);

        // line 3 (flagged only): where the price would go, against your sell list's floor. It sits below the price columns.
        if (showChange)
        {
            ImGui.SetCursorScreenPos(p + new Vector2(xItem, 12 + lh * 2));
            var sr = cfg.RuleFor(r.ItemId, r.IsHq);
            Widgets.Muted($"Would go to {lf.Want:N0}" + (sr is { Floor: > 0 } ? $"  ·  your floor is {sr.Floor:N0}" : ""));
        }

        // price
        float midY = rowH / 2 - lh / 2 - 2;
        ImGui.SetCursorScreenPos(p + new Vector2(xPrice, midY));
        if (r.NewPrice is int np && np != r.OldPrice)
        {
            Widgets.Colored($"{r.OldPrice:N0}", Theme.TextMuted);
            ImGui.SameLine(); Widgets.Colored("→", Theme.TextFaint);
            ImGui.SameLine(); Widgets.Colored($"{np:N0}", Theme.Good);
        }
        else Widgets.Colored(r.OldPrice > 0 ? $"{r.OldPrice:N0}" : "–", Theme.Text);

        // lowest
        // Lowest, adjusted for listings you ignored since the last check.
        ImGui.SetCursorScreenPos(p + new Vector2(xLow, midY));
        int? lowShown = r.Lowest;
        bool adjusted = false;
        if (r.ItemId != 0 && cfg.IgnoredOffers.ContainsKey(key) && Store.Markets.TryGetValue(key, out var mk))
        {
            lowShown = Pricing.DecideFor(r.ShownPrice, r.IsHq, mk.Offers, mk.Sales, key, cfg, trusted: false).Lowest;
            adjusted = true;
        }
        Widgets.Colored(lowShown is int lo ? $"{lo:N0}" : "–", adjusted ? Theme.AccentHover : Theme.TextMuted);
        if (adjusted) Widgets.Tip("Lowest after leaving out the listings you ignored.");

        // status + approve
        ImGui.SetCursorScreenPos(p + new Vector2(xStatus, midY));
        Widgets.Colored(StateLabel(r.State), color);
        ImGui.PopStyleVar();

        if (flag != null)
        {
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, p.Y + (rowH - 4 - (lh + 6)) * 0.5f));
            if (!approved && lf.StillFlagged)
            {
                if (Widgets.SmallButton($"Approve##a{si}_{r.Slot}", ButtonKind.Good)) cfg.Approve(flag.ItemId, flag.IsHq, flag.Name, flag.Retainer, lf.Want);
                Widgets.Tip($"Allow going to {lf.Want:N0} once, on this item's next check.\nRe-check it to apply it now. A bigger change later gets flagged again.");
            }
            else if (Widgets.SmallButton($"Undo##u{si}_{r.Slot}", ButtonKind.Ghost)) { cfg.Approvals.Remove(key); cfg.Save(); }
        }

        if (r.State == RowState.Error && r.Name.Length > 0)
        {
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, p.Y + (rowH - 4 - (lh + 6)) * 0.5f));
            CheckNextButton(s.Name, r.Name, r.ItemId, r.IsHq, $"cn{si}_{r.Slot}");
            OnlyMineButton(r, $"om{si}_{r.Slot}");
        }

        if (hovered && r.LastChecked != null && !ImGui.IsPopupOpen(popupId))
            Widgets.Tooltip("Click to see the listings" +
                             $"\nMarket last checked {r.LastChecked:g}" + (r.LastRepriced != null ? $"\nLast repriced {r.LastRepriced:g}" : ""));

        if (clicked && r.ItemId != 0)
            item = new ItemRef(key, r.ItemId, r.IsHq, r.Name, s.Name, r.ShownPrice, r.Quantity);

        // Right-click menu on the hit area.
        if (rightClicked && r.ItemId != 0) ImGui.OpenPopup(popupId);
        if (ImGui.BeginPopup(popupId))
        {
            if (ImGui.MenuItem("See listings")) item = new ItemRef(key, r.ItemId, r.IsHq, r.Name, s.Name, r.ShownPrice, r.Quantity);
            if (cfg.Flags.TryGetValue(key, out var f2) && !approved && ImGui.MenuItem("Approve this change (once)")) cfg.Approve(f2);
            if (rule?.Kind != ItemRuleKind.Ignore && ImGui.MenuItem("Ignore this item (never touch)")) SetIgnoreItem(r.ItemId, r.IsHq, r.Name);
            if (rule != null && ImGui.MenuItem("Stop ignoring this item")) { cfg.Rules.Remove(key); cfg.Save(); }
            if (cfg.NoOtherSellers.Contains(key)
                    ? ImGui.MenuItem("Others sell this too (unmark \"only my listing\")") && cfg.NoOtherSellers.Remove(key)
                    : ImGui.MenuItem("Only my listing exists (empty market is fine)") && cfg.NoOtherSellers.Add(key))
                cfg.Save();
            ImGui.EndPopup();
        }

        ImGui.SetCursorScreenPos(p + new Vector2(0, rowH));
        // Follow: scroll once per item the run moves to. Keyed on the slot (not the row's state) and
        // remembered only once it has actually scrolled, so a frame where the row wasn't ready yet
        // (re-checks, "check next", new rows) doesn't lose the scroll for that item.
        bool cursorHere = board.Cursor is (int fs, int fr) && fs == si && fr == r.Slot;
        if (cursorHere && followCursor && (jumpRequested || board.Cursor != scrolledTo || r.Name != scrolledName))
        {
            ImGui.SetScrollHereY(0.4f);
            jumpRequested = false;
            scrolledTo = board.Cursor;
            scrolledName = r.Name;
        }
    }

    /// <summary>"Check next" during a run (jumps the queue, then the run carries on), "Re-check" otherwise.</summary>
    private void CheckNextButton(string retainer, string name, uint itemId, bool hq, string id)
    {
        if (runner.Running && runner.IsCheckNextQueued(retainer, name, hq))
        {
            Widgets.Pill("NEXT UP", Theme.Blue);
            return;
        }
        bool running = runner.Running;
        bool canStart = !running || runner.DoMarket;
        if (Widgets.Button((running ? "Check next" : "Re-check") + "##" + id, ButtonKind.Secondary, small: true, enabled: canStart))
            runner.CheckNext(retainer, name, itemId, hq);
        Widgets.Tip(running
            ? "Check this item before anything else, then carry on where the run was.\nOn another retainer it pops over there and comes back."
            : "Re-check just this item now.\nIf you're inside another retainer, it backs out to the bell first; away from a bell, it walks to one.");
    }

    /// <summary>On a "no market data" error: you've confirmed nobody else sells this, so stop treating
    /// an empty market as an error (now and on later checks).</summary>
    private void OnlyMineButton(ListingRow r, string id)
    {
        if (r.ItemId == 0 || !r.Note.StartsWith("No market data", StringComparison.Ordinal)) return;
        ImGui.SameLine();
        if (Widgets.Button("Only mine##" + id, ButtonKind.Ghost, small: true))
        {
            cfg.NoOtherSellers.Add(Configuration.Key(r.ItemId, r.IsHq));
            cfg.Save();
            runner.Board.Finish(r, RowState.NoCompetition, "No other listings (you marked this item as having none); kept", null, null, false);
        }
        Widgets.Tip("Not an error: yours is the only listing.\nFrom now on, when the market comes back empty for this item it's kept as \"no competition\".\nUndo from the row's right-click menu.");
    }

    /// <summary>Rows that ended in an error this session, across all retainers.</summary>
    private List<(RetainerSection Sec, ListingRow Row)> ErrorRows()
    {
        lock (runner.Board.Lock)
            return runner.Board.Sections.SelectMany(s => s.Rows.Where(r => r.State == RowState.Error && r.Name.Length > 0).Select(r => (s, r))).ToList();
    }

    // ================================================================== item page
}
