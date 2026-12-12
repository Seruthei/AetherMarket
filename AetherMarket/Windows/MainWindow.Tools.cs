using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace AetherMarket.Windows;

/// <summary>The Plugins page (what AetherMarket works with) and the Console (everything it said).</summary>
public sealed partial class MainWindow
{
    private static readonly (string Internal, string Name, bool Required, string What)[] Deps =
    {
        ("vnavmesh", "vnavmesh", true, "Walks to summoning bells and market boards."),
        ("Lifestream", "Lifestream", false, "Teleports and world visits: to the bell in your inn room or a city, and to other worlds for GC seal purchases."),
        ("AutoRetainer", "AutoRetainer", false, "Autopilot can run right after it finishes ventures, and waits while it's busy."),
        ("GatherChill", "Gather & Chill", false, "Gathers timeworn maps for Make gil."),
        ("MarketBoardPlugin", "Market Board", false, "Click an item on Make gil to see its listings and sale history there."),
        ("AetherDuty", "AetherDuty", false, "Pauses between duties while AetherMarket does a GC errand, and can start a run between duties."),
    };

    private int MissingRequired() =>
        Deps.Count(d => d.Required && !Services.PluginInterface.InstalledPlugins.Any(p => p.InternalName == d.Internal && p.IsLoaded));

    private void DrawPlugins(float width)
    {
        Widgets.PageTitle("Plugins", "What AetherMarket works with. Only vnavmesh is needed; the rest add to it.");
        Widgets.BeginCard(width);
        foreach (var d in Deps)
        {
            var p = Services.PluginInterface.InstalledPlugins.FirstOrDefault(x => x.InternalName == d.Internal);
            bool loaded = p?.IsLoaded == true;
            var (label, color) = loaded ? ("ON", Theme.Good) : p != null ? ("OFF", Theme.Amber) : ("NOT INSTALLED", d.Required ? Theme.Red : Theme.TextFaint);
            Widgets.Pill(label, color);
            ImGui.SameLine();
            Widgets.Colored(d.Name, Theme.Text);
            ImGui.SameLine();
            Widgets.Colored(d.Required ? "required" : "optional", d.Required ? Theme.Amber : Theme.TextFaint);
            if (loaded) { ImGui.SameLine(); Widgets.Colored($"v{p!.Version}", Theme.TextFaint); }
            Widgets.Faint(d.What);
            Widgets.Space(4);
        }
        Widgets.EndCard();
    }

    private string consoleFilter = "";
    private int consoleSeen = -1;

    private int consoleView;
    private List<RunLog.Day>? keptDays;
    private DateTime keptDaysAt;

    private void DrawConsole(float width)
    {
        Widgets.PageTitle("Console", consoleView == 0
            ? "Everything the run, errands, autopilot and sales ledger said, newest at the bottom."
            : $"Each day of the last {RunLog.Days}, kept on your PC. Copy a day to share it when something went wrong.");
        Widgets.Segmented("##consoleview", ref consoleView, ["Now", $"Last {RunLog.Days} days"]);
        Widgets.Space(4);
        if (consoleView == 1) { DrawKeptDays(width); return; }
        Widgets.BeginCard(width);
        Widgets.Search("##console", ref consoleFilter, "Filter", Theme.Px(240));
        ImGui.SameLine();
        if (Widgets.SmallButton("Copy")) ImGui.SetClipboardText(string.Join("\n", RunLog.Lines.Select(l => $"{l.At:HH:mm:ss} [{l.Source}] {l.Text}")));
        ImGui.SameLine();
        if (Widgets.SmallButton("Clear", ButtonKind.Ghost)) RunLog.Clear();
        var f = consoleFilter.Trim();
        var h = Math.Max(Theme.Px(200), ImGui.GetContentRegionAvail().Y - Theme.Px(20));
        if (ImGui.BeginChild("##consolelog", new Vector2(Widgets.CardInnerWidth, h)))
        {
            foreach (var l in RunLog.Lines.Where(l => f.Length == 0 || l.Text.Contains(f, StringComparison.OrdinalIgnoreCase) || l.Source.Contains(f, StringComparison.OrdinalIgnoreCase)))
            {
                Widgets.Colored($"{l.At:HH:mm:ss}", Theme.TextFaint);
                ImGui.SameLine();
                Widgets.Colored($"[{l.Source}]", l.Source switch { "Sales" => Theme.Good, "Run" => Theme.Blue, "Autopilot" => Theme.Accent, _ => Theme.Teal });
                ImGui.SameLine();
                Widgets.Colored(l.Text, Theme.Text, wrap: true);
            }
            if (consoleSeen != RunLog.Version) { consoleSeen = RunLog.Version; ImGui.SetScrollHereY(1); }
        }
        ImGui.EndChild();
        Widgets.EndCard();
    }

    /// <summary>The kept days, newest first, each with a button to copy it.</summary>
    private void DrawKeptDays(float width)
    {
        if (keptDays == null || (DateTime.Now - keptDaysAt).TotalSeconds > 5) { keptDays = RunLog.All(); keptDaysAt = DateTime.Now; }
        if (keptDays.Count == 0)
        {
            Widgets.Empty(width, FontAwesomeIcon.List, "Nothing kept yet", $"Each day's Console log shows up here and stays for {RunLog.Days} days.");
            return;
        }
        Widgets.BeginCard(width);
        foreach (var d in keptDays)
        {
            string when = d.Date == DateTime.Today ? "Today" : d.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : d.Date.ToString("dddd, MMM d");
            ImGui.AlignTextToFramePadding();
            Widgets.Colored(when, Theme.Text);
            ImGui.SameLine();
            Widgets.Colored(d.Size >= 1_000_000 ? $"{d.Size / 1_000_000.0:0.0} MB" : $"{Math.Max(1, d.Size / 1000)} KB", Theme.TextFaint);
            float bw = Widgets.ButtonWidth("Copy", small: true, icon: FontAwesomeIcon.Copy);
            ImGui.SameLine(Widgets.CardInnerWidth - bw);
            if (Widgets.Button($"Copy##day{d.Date:yyyyMMdd}", ButtonKind.Secondary, small: true, icon: FontAwesomeIcon.Copy) && RunLog.Read(d) is { } text)
            {
                ImGui.SetClipboardText(text);
                Toasts.Show("Log copied. Paste it with Ctrl+V");
            }
            Widgets.Tip("Copies the whole day. Your character, retainers, home world and Windows user are already taken out.");
        }
        Widgets.Space(6);
        if (Widgets.SmallButton("Open the folder", ButtonKind.Ghost)) RunLog.ShowFolder();
        Widgets.Tip("Where the days are kept, to attach a file instead of pasting it.");
        Widgets.EndCard();
    }
}
