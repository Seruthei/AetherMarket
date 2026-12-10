using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace AetherMarket.Windows;

/// <summary>Reporting a problem: say what happened, press one button, paste.</summary>
public sealed partial class MainWindow
{
    private string reportWhat = "", reportSummary = "", reportFull = "", reportSent = "";
    private long reportMadeAt;

    /// <summary>Opens the window on the Report page (/am report).</summary>
    public void OpenReport()
    {
        page = Page.Report;
        IsOpen = true;
    }

    private void DrawReport(float width)
    {
        // Follows the log, but not so often that you can't read it.
        if (reportMadeAt == 0 || Environment.TickCount64 - reportMadeAt > 5000) MakeReport();

        Widgets.PageTitle("Report a problem", "Tell us what went wrong. The report adds what AetherMarket was doing, so it can be fixed.");
        Widgets.BeginCard(width, Theme.Accent);
        Widgets.CardTitle("What went wrong?", icon: FontAwesomeIcon.Bug);
        ImGui.InputTextMultiline("##what", ref reportWhat, 2000, new Vector2(Widgets.CardInnerWidth, Theme.Px(90)));
        Widgets.Faint("For example: it listed my ore at the wrong price, or the run stopped at the second retainer.");
        if (Widgets.Button("Copy report", ButtonKind.Primary, icon: FontAwesomeIcon.Copy))
        {
            MakeReport();
            ImGui.SetClipboardText(Report.Plain(reportWhat, reportFull));
            reportSent = "The report is copied. Paste it with Ctrl+V wherever you want to send it.";
        }
        Beside("Copy report and open Discord");
        if (Widgets.Button("Copy report and open Discord", icon: FontAwesomeIcon.Comments))
        {
            MakeReport();
            ImGui.SetClipboardText(Report.Plain(reportWhat, reportFull));
            Dalamud.Utility.Util.OpenLink(Report.Discussion);
            reportSent = "The report is copied. In #market-discussion, start a post, press Ctrl+V and send it. The page only opens if you've joined the Aether Plugins server.";
        }
        Widgets.Tip("Opens #market-discussion on the Aether Plugins server. Nothing is posted until you send it there.");
        Beside("Copy report and open GitHub");
        if (Widgets.Button("Copy report and open GitHub", icon: FontAwesomeIcon.ExternalLinkAlt))
        {
            MakeReport();
            ImGui.SetClipboardText(Report.Folded(reportFull));
            Dalamud.Utility.Util.OpenLink(Report.Link(reportWhat, reportSummary, runner.Status));
            reportSent = "The report is copied. On the GitHub page, click under \"Full report\", press Ctrl+V, then Create. You need a free GitHub account.";
        }
        Widgets.Tip("Opens your browser. Nothing is posted until you press Create there.");
        Beside("Save as a file");
        if (Widgets.Button("Save as a file", icon: FontAwesomeIcon.Save))
        {
            MakeReport();
            try
            {
                var path = Report.Save(reportWhat, reportFull);
                Dalamud.Utility.Util.OpenLink(System.IO.Path.GetDirectoryName(path)!);
                Toasts.Show("Report saved");
            }
            catch (Exception ex) { Toasts.Show("Couldn't save the report: " + ex.Message, Theme.Red); }
        }
        Widgets.Tip("For sending it as an attachment.");
        if (reportSent.Length > 0) Widgets.Colored(reportSent, Theme.Good, wrap: true);
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        Widgets.BeginCard(width);
        Widgets.CardTitle("What's in it", icon: FontAwesomeIcon.ShieldAlt);
        Widgets.Muted("Posts on GitHub and Discord can be read by others. Your characters' and retainers' names, your home world, your Windows user name " +
                      "and what you typed into settings are left out. Item names and prices stay in. This is everything that's copied, besides what you write above:");
        ImGui.InputTextMultiline("##report", ref reportFull, reportFull.Length + 1, new Vector2(Widgets.CardInnerWidth, Theme.Px(300)), ImGuiInputTextFlags.ReadOnly);
        Widgets.EndCard();
    }

    /// <summary>Puts the next button on the same line if it fits.</summary>
    private static void Beside(string label)
    {
        float end = ImGui.GetItemRectMax().X, right = ImGui.GetCursorScreenPos().X + Widgets.CardInnerWidth;
        if (end + ImGui.CalcTextSize(label).X + Theme.Px(60) < right) ImGui.SameLine();
    }

    private void MakeReport()
    {
        reportMadeAt = Environment.TickCount64;
        try
        {
            reportSummary = Report.Summary(cfg, runner, Errands, Autopilot, undercuts.All.Count);
            reportFull = Report.Full(reportSummary);
        }
        catch (Exception ex)
        {
            // A report about a broken report is still worth having.
            Services.Log.Error(ex, "Making a report failed");
            reportSummary = "The summary couldn't be made: " + ex.Message;
            reportFull = Report.Full(Privacy.Clean(reportSummary));
        }
    }
}
