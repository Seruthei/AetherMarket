using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>The History page: past runs and what each one did.</summary>
public sealed partial class MainWindow
{
    private void DrawHistory(float width)
    {
        Widgets.PageTitle("History", "Every run and what it changed.");
        var runs = Store.Runs;
        if (runs.Count == 0)
        {
            Widgets.BeginCard(width);
            Widgets.Colored("No runs yet", Theme.Text);
            Widgets.Muted("Each time you run, the changes it makes are saved here, one entry per run.");
            Widgets.EndCard();
            return;
        }
        selectedRun = Math.Clamp(selectedRun, 0, runs.Count - 1);

        float h = ImGui.GetContentRegionAvail().Y - 16;
        const float listW = 250;

        using (ImRaii.Child("##runlist", new Vector2(listW, h), false))
        {
            string? lastDay = null;
            for (int i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                var day = DayLabel(r.Started);
                if (day != lastDay)
                {
                    if (lastDay != null) ImGui.Dummy(new Vector2(0, 2));
                    Widgets.Colored(day.ToUpperInvariant(), Theme.TextFaint);
                    lastDay = day;
                }
                DrawRunListItem(r, i, listW - 12);
            }
        }

        ImGui.SameLine(0, 12);
        using (ImRaii.Child("##rundetail", new Vector2(width - listW - 12, h), false))
            DrawRunDetail(runs[selectedRun], width - listW - 24);
    }

    private void DrawRunListItem(RunRecord r, int i, float w)
    {
        var dl = ImGui.GetWindowDrawList();
        float lh = ImGui.GetTextLineHeight();
        var p = ImGui.GetCursorScreenPos();
        var size = new Vector2(w, lh * 2 + 16);
        bool sel = i == selectedRun;

        if (ImGui.InvisibleButton($"##run{i}", size)) selectedRun = i;
        bool hov = ImGui.IsItemHovered();
        if (hov) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        dl.AddRectFilled(p, p + size, Theme.U32(sel ? Theme.AccentSoft : hov ? Theme.CardHover : Theme.Card), 6f);
        if (sel) dl.AddRectFilled(p + new Vector2(0, 6), p + new Vector2(3, size.Y - 6), Theme.U32(Theme.Accent), 2f);

        bool live = r == runner.CurrentRun;
        var dur = (r.Ended ?? DateTime.Now) - r.Started;
        var retainers = r.RetainerCount;
        var title = $"{r.Started:HH:mm}";
        dl.AddText(p + new Vector2(12, 6), Theme.U32(Theme.Text), title);
        var sub = $"{dur:m\\:ss} · {retainers} retainer{(retainers == 1 ? "" : "s")}";
        dl.AddText(p + new Vector2(12 + ImGui.CalcTextSize(title).X + 8, 6), Theme.U32(Theme.TextFaint), sub);
        if (live) dl.AddText(p + new Vector2(w - ImGui.CalcTextSize("LIVE").X - 10, 6), Theme.U32(Theme.Blue), "LIVE");

        int rep = r.ChangedCount, fl = r.Count(RowState.Flagged);
        var x = p + new Vector2(12, 9 + lh);
        var a = $"{rep} repriced";
        dl.AddText(x, Theme.U32(rep > 0 ? Theme.Good : Theme.TextMuted), a);
        x.X += ImGui.CalcTextSize(a).X + 8;
        var b = $"{fl} flagged";
        dl.AddText(x, Theme.U32(fl > 0 ? Theme.Amber : Theme.TextMuted), b);
        x.X += ImGui.CalcTextSize(b).X + 8;
        int vs = r.Ventures.Count(v => v.Ok);
        if (vs > 0)
        {
            var c = $"{vs} venture{(vs == 1 ? "" : "s")}";
            dl.AddText(x, Theme.U32(Theme.Teal), c);
            x.X += ImGui.CalcTextSize(c).X + 8;
        }
        if (r.SaleHistory.Count > 0)
        {
            int sold = r.SaleHistory.Sum(h => h.Rows);
            var hs = $"{sold} sale{(sold == 1 ? "" : "s")} read";
            dl.AddText(x, Theme.U32(Theme.Blue), hs);
            x.X += ImGui.CalcTextSize(hs).X + 8;
        }
        if (r.GilWithdrawn > 0)
            dl.AddText(x, Theme.U32(Theme.Amber), $"+{Undercuts.Gil(r.GilWithdrawn)} gil");

        ImGui.SetCursorScreenPos(p + new Vector2(0, size.Y + 4));
    }

    private void DrawRunDetail(RunRecord r, float width)
    {
        bool live = r == runner.CurrentRun;
        Widgets.Heading($"Run at {r.Started:HH:mm}, {r.Started:dddd d MMMM}", 1.1f, Theme.Text);
        if (live) { ImGui.SameLine(); ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2); Widgets.Pill("IN PROGRESS", Theme.Blue); }
        if (r.Outcome.Length > 0) Widgets.Muted(r.Outcome);

        float gap = 8, tileW = (width - gap * 3) / 4;
        Widgets.StatTile("checked", r.Entries.Count.ToString(), Theme.Text, tileW);
        ImGui.SameLine(0, gap);
        Widgets.StatTile("repriced", r.ChangedCount.ToString(), Theme.Good, tileW);
        ImGui.SameLine(0, gap);
        int fl = r.Count(RowState.Flagged);
        Widgets.StatTile("flagged", fl.ToString(), fl > 0 ? Theme.Amber : Theme.TextMuted, tileW);
        ImGui.SameLine(0, gap);
        Widgets.StatTile("total price change", r.GilDelta == 0 ? "0" : $"{r.GilDelta:+#,0;-#,0}", Theme.TextMuted, tileW);
        Widgets.Tip("Sum of (new − old price) × quantity for every item this run repriced.");

        Widgets.ToggleRow("Show items that didn't change", ref showUnchanged);
        if (!live)
        {
            ImGui.SameLine(width - 90);
            if (Widgets.SmallButton("Delete run", ButtonKind.Ghost))
            {
                Store.Runs.Remove(r);
                Store.SaveHistory();
                return;
            }
        }

        if (r.Ventures.Count > 0)
        {
            Widgets.BeginCard(width, Theme.Teal);
            Widgets.Colored($"VENTURES · {r.Ventures.Count(v => v.Ok)} sent out", Theme.TextFaint);
            foreach (var v in r.Ventures)
            {
                Widgets.Colored(v.Retainer, Theme.Text);
                ImGui.SameLine(160);
                Widgets.Colored(v.Result, v.Ok ? Theme.Teal : Theme.Amber);
                ImGui.SameLine(Widgets.CardInnerWidth - 30);
                Widgets.Colored($"{v.Time:HH:mm}", Theme.TextFaint);
            }
            Widgets.EndCard();
        }

        if (r.SaleHistory.Count > 0)
        {
            Widgets.BeginCard(width, Theme.Blue);
            int sold = r.SaleHistory.Sum(h => h.Rows);
            Widgets.Colored($"SALE HISTORY · {sold} sale{(sold == 1 ? "" : "s")} read on {r.SaleHistory.Count} retainer{(r.SaleHistory.Count == 1 ? "" : "s")}, {r.SaleHistory.Sum(h => h.NewSales)} new", Theme.TextFaint);
            Widgets.Tip("Every sale each retainer's Sale History window listed. The Sales page counts each sale once, " +
                        "so ones it already had from a sale notice aren't added twice.");
            foreach (var hc in r.SaleHistory)
            {
                Widgets.Colored(hc.Retainer, Theme.Text);
                ImGui.SameLine(160);
                var what = hc.Rows == 0 ? "no sales listed" : $"{hc.Rows} · {string.Join(", ", hc.Items)}{(hc.Rows > hc.Items.Count ? ", …" : "")}";
                Widgets.Colored(what, hc.Rows == 0 ? Theme.TextFaint : Theme.Blue);
                ImGui.SameLine(Widgets.CardInnerWidth - 30);
                Widgets.Colored($"{hc.Time:HH:mm}", Theme.TextFaint);
            }
            Widgets.EndCard();
        }

        if (r.Gil.Count > 0)
        {
            Widgets.BeginCard(width, Theme.Amber);
            Widgets.Colored($"GIL WITHDRAWN · {r.GilWithdrawn:N0} gil from {r.Gil.Count} retainer{(r.Gil.Count == 1 ? "" : "s")}", Theme.TextFaint);
            foreach (var g in r.Gil)
            {
                Widgets.Colored(g.Retainer, Theme.Text);
                ImGui.SameLine(160);
                Widgets.Colored($"{g.Amount:N0} gil", Theme.Amber);
                ImGui.SameLine(Widgets.CardInnerWidth - 30);
                Widgets.Colored($"{g.Time:HH:mm}", Theme.TextFaint);
            }
            Widgets.EndCard();
        }

        var shown = r.Entries.Where(e => showUnchanged || e.Changed || e.State is RowState.Flagged or RowState.Error).ToList();
        if (shown.Count == 0)
        {
            if (r.Entries.Count == 0 && r.HasAnything) return; // ventures / sale history only
            Widgets.BeginCard(width);
            Widgets.Muted(r.Entries.Count == 0 ? "Nothing checked yet." : "Nothing changed on this run. Turn on \"Show items that didn't change\" to see everything it checked.");
            Widgets.EndCard();
            return;
        }

        foreach (var g in shown.GroupBy(e => e.Retainer))
        {
            ImGui.PushID(g.Key);
            Widgets.BeginCard(width);
            var all = r.Entries.Where(e => e.Retainer == g.Key).ToList();
            Widgets.Colored(g.Key, Theme.Text);
            ImGui.SameLine();
            Widgets.Colored($"{all.Count(e => e.Changed)} repriced · {all.Count(e => e.State == RowState.Flagged)} flagged · {all.Count} checked", Theme.TextMuted);

            if (ImGui.BeginTable("##entries", 5, ImGuiTableFlags.SizingStretchProp, new Vector2(Widgets.CardInnerWidth, 0)))
            {
                ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.2f);
                ImGui.TableSetupColumn("Price", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("Lowest", ImGuiTableColumnFlags.WidthStretch, 0.8f);
                ImGui.TableSetupColumn("Result", ImGuiTableColumnFlags.WidthStretch, 0.9f);
                ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 44);
                foreach (var e in g)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    Widgets.Colored(e.Name, Theme.Text);
                    if (e.IsHq) { ImGui.SameLine(); Widgets.Pill("HQ", Theme.Amber); }
                    if (e.Note.Length > 0 && ImGui.IsItemHovered()) Widgets.Tooltip(e.Note);

                    ImGui.TableNextColumn();
                    if (e.Changed)
                    {
                        Widgets.Colored($"{e.OldPrice:N0}", Theme.TextMuted);
                        ImGui.SameLine(); Widgets.Colored("→", Theme.TextFaint);
                        ImGui.SameLine(); Widgets.Colored($"{e.NewPrice:N0}", Theme.Good);
                        double pct = e.OldPrice > 0 ? 100.0 * (e.NewPrice!.Value - e.OldPrice) / e.OldPrice : 0;
                        var pctText = Math.Abs(pct) < 0.05 ? (pct < 0 ? "-<0.1%" : "+<0.1%") : $"{pct:+0.#;-0.#}%";
                        ImGui.SameLine(); Widgets.Colored(pctText, Theme.TextFaint);
                    }
                    else Widgets.Colored($"{e.OldPrice:N0}", Theme.TextMuted);

                    ImGui.TableNextColumn();
                    Widgets.Colored(e.Lowest is int lo ? $"{lo:N0}" : "–", Theme.TextMuted);

                    ImGui.TableNextColumn();
                    Widgets.Colored(StateLabel(e.State), StateColor(e.State));
                    if (ImGui.IsItemHovered() && e.Note.Length > 0) Widgets.Tooltip(e.Note);

                    ImGui.TableNextColumn();
                    Widgets.Colored($"{e.Time:HH:mm}", Theme.TextFaint);
                }
                ImGui.EndTable();
            }
            Widgets.EndCard();
            ImGui.PopID();
        }
    }

    private static string DayLabel(DateTime t)
    {
        var d = t.Date;
        if (d == DateTime.Today) return "Today";
        if (d == DateTime.Today.AddDays(-1)) return "Yesterday";
        return t.ToString("ddd d MMM");
    }

    // ================================================================== ignores & approvals
}
