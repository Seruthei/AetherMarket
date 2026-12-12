using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AetherMarket;

/// <summary>Takes names out of text that leaves your PC in a report: your characters, your retainers, your home world, your Windows user.</summary>
internal static class Privacy
{
    public static Configuration? Cfg;
    /// <summary>Set on the framework thread (the player isn't safe to read from anywhere else).</summary>
    public static string Character = "", HomeWorld = "";

    public static string Clean(string text)
    {
        if (text.Length == 0) return text;
        var swaps = new List<(string From, string To)>();
        void Add(string? from, string to) { if (from is { Length: >= 3 }) swaps.Add((from, to)); }

        Add(Character, "(character)");
        foreach (var part in Character.Split(' ')) Add(part, "(character)");
        if (Cfg is { } cfg)
        {
            foreach (var owner in cfg.RetainerOwners.Values.Distinct())
            {
                Add(owner, "(character)");
                foreach (var part in owner.Split(' ')) Add(part, "(character)");
            }
            int n = 0;
            foreach (var (_, name) in cfg.RetainerNames.OrderBy(kv => kv.Key)) Add(name, $"Retainer {++n}");
        }
        Add(HomeWorld, "(home world)");
        Add(Environment.UserName, "(user)");

        // Longest first, so a full name goes before its parts.
        foreach (var (from, to) in swaps.OrderByDescending(s => s.From.Length))
            text = Regex.Replace(text, $@"(?<!\w){Regex.Escape(from)}(?!\w)", to, RegexOptions.IgnoreCase);
        return text;
    }
}

/// <summary>Puts together what's needed to find out what went wrong, without saying who it happened to.</summary>
public static class Report
{
    private const string Issues = "https://github.com/Seruthei/AetherMarket/issues/new";
    /// <summary>#market-discussion on the Aether Plugins server. Only opens for members.</summary>
    public const string Discussion = "https://discord.com/channels/1579641844877369460/1580493385905741946";
    /// <summary>GitHub takes 65,536 characters in a post.</summary>
    private const int Longest = 58_000;
    /// <summary>GitHub refuses longer links, and signing in first makes them longer still.</summary>
    private const int LongestLink = 4500;

    private static readonly string[] Related =
    {
        "vnavmesh", "Lifestream", "AutoRetainer", "GatherChill", "AetherDuty", "AetherTweaks", "Marketbuddy", "AutoSeller", "Dagobert",
        "YesAlready", "TextAdvance", "PandorasBox", "SimpleTweaksPlugin", "Artisan", "Allagan Tools",
    };

    private static string Version => typeof(Report).Assembly.GetName().Version?.ToString(3) ?? "?";

    public static string Summary(Configuration cfg, Runner runner, Errands? errands, Autopilot? autopilot, int undercuts)
    {
        var s = new StringBuilder();
        var pi = Services.PluginInterface;
        s.AppendLine($"AetherMarket {Version}{(pi.IsDev ? " (own build)" : "")}, Dalamud {typeof(Dalamud.Plugin.IDalamudPluginInterface).Assembly.GetName().Version}, " +
                     $"{Services.ClientState.ClientLanguage}{(Dalamud.Utility.Util.IsWine() ? ", Wine" : "")}");
        s.AppendLine("Plugins: " + string.Join(", ", pi.InstalledPlugins.Where(p => Related.Contains(p.InternalName, StringComparer.OrdinalIgnoreCase))
                                                        .Select(p => $"{p.InternalName} {p.Version}{(p.IsLoaded ? "" : " (off)")}").Distinct()));
        s.AppendLine($"Retainers: {cfg.RetainerNames.Count} ({cfg.RetainersOff.Count} switched off), {cfg.Listings.Values.Sum(l => l.Count)} listings, " +
                     $"{cfg.Flags.Count} flagged, {undercuts} undercut");
        s.AppendLine($"Sell rules: {cfg.SellList.Count(r => r.Active)} items, {cfg.CategoryRules.Count(c => c.Active)} categories{(cfg.EverythingElse.Active ? " and everything else" : "")}, " +
                     $"{cfg.NeverSell.Count} never sold, {cfg.VendorList.Count} for the NPC. The plan now: " +
                     $"{runner.LastPlan.Count(a => a.Kind == SellKind.List)} to list, {runner.LastPlan.Count(a => a.Kind == SellKind.Vendor)} to vendor, " +
                     $"{runner.LastPlan.Count(a => a.Kind == SellKind.Wait)} waiting");
        s.AppendLine($"Run: {(runner.Running ? (runner.Paused ? "paused, " : "going, ") : "")}{runner.Status}");
        if (errands != null) s.AppendLine($"Errands: {errands.Status}");
        if (autopilot != null) s.AppendLine($"Autopilot: {autopilot.Status}");
        // The last run's rows that didn't go through, with the reason each one gave.
        if (runner.Store.Runs.FirstOrDefault() is { } last)
        {
            s.AppendLine($"Last run: {last.Started:MM-dd HH:mm}, {last.Entries.Count} rows. {last.Outcome}");
            foreach (var e in last.Entries.Where(e => e.State is RowState.Error or RowState.Skipped or RowState.Flagged).Take(15))
                s.AppendLine($"  {e.State}: {e.Name}{(e.IsHq ? " (HQ)" : "")} on {e.Retainer}, {e.OldPrice:N0} -> {(e.NewPrice?.ToString("N0") ?? "-")}, lowest {(e.Lowest?.ToString("N0") ?? "-")}. {e.Note}");
        }
        s.AppendLine("Changed settings: " + Settings(cfg));
        return Privacy.Clean(s.ToString().TrimEnd());
    }

    /// <summary>Only switches and numbers. Anything typed in could be personal, so it just says whether it's filled in.</summary>
    public static string Settings(Configuration cfg)
    {
        var usual = new Configuration();
        var res = new List<string>();
        foreach (var p in typeof(Configuration).GetProperties().Where(p => p.CanWrite && p.CanRead && p.GetIndexParameters().Length == 0 && p.Name != nameof(Configuration.Version)))
        {
            object? now = p.GetValue(cfg), was = p.GetValue(usual);
            if (now is string t) { if (t.Length > 0 && !t.Equals(was)) res.Add($"{p.Name} filled in"); }
            else if (now is bool or int or uint or float or double or Enum) { if (!now.Equals(was)) res.Add(FormattableString.Invariant($"{p.Name} {now}")); }
            else if (now is System.Collections.ICollection { Count: > 0 } c) res.Add($"{p.Name} {c.Count}");
        }
        return res.Count > 0 ? string.Join(", ", res) : "none";
    }

    /// <summary>The newest Console lines that fit, oldest first.</summary>
    public static string Log(int room)
    {
        var res = new List<string>();
        foreach (var l in RunLog.Lines.Reverse())
        {
            var line = Privacy.Clean($"{l.At:MM-dd HH:mm:ss} [{l.Source}] {l.Text}");
            if ((room -= line.Length + 1) < 0) break;
            res.Add(line);
        }
        res.Reverse();
        return string.Join("\n", res);
    }

    public static string Full(string summary)
    {
        // Nothing in the log may end the block it's shown in.
        static string Safe(string s) => s.Replace("```", "'''");
        return $"{Safe(summary)}\n\nLog:\n{Safe(Log(Longest - summary.Length))}";
    }

    /// <summary>As it goes on the clipboard for GitHub: folded up, so the post stays readable.</summary>
    public static string Folded(string full) => $"<details><summary>AetherMarket report</summary>\n\n```\n{full}\n```\n\n</details>\n";

    /// <summary>A new GitHub post with the description and the main facts filled in. The whole log doesn't fit in a link.</summary>
    public static string Link(string description, string summary, string status)
    {
        description = Privacy.Clean(description.Trim());
        var title = (description.Length > 0 ? description.Split('\n')[0] : Privacy.Clean(status)).Trim();
        if (title.Length > 70) title = title[..70] + "...";
        string Url(int most, bool withSummary)
        {
            var what = description.Length > most ? description[..most] + "... (the rest is in the full report)" : description.Length > 0 ? description : "(What were you doing, and what went wrong?)";
            var body = $"**What went wrong**\n{what}\n\n**Full report**\nClick on the next line and press Ctrl+V:\n\n\n" +
                       (withSummary ? $"\n**Summary**\n```\n{summary.Replace("```", "'''")}\n```\n" : "");
            return $"{Issues}?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
        }
        // Letters outside the Latin alphabet take up to nine characters each in a link.
        foreach (var (most, withSummary) in new[] { (1200, true), (400, true), (1200, false), (400, false), (150, false) })
            if (Url(most, withSummary) is { Length: <= LongestLink } u) return u;
        return Issues;
    }

    /// <summary>As plain text, for anywhere that isn't GitHub.</summary>
    public static string Plain(string description, string full) => (description.Trim().Length > 0 ? Privacy.Clean(description.Trim()) + "\n\n" : "") + full;

    /// <summary>Saves it as a file, for sending it some other way. Returns its path.</summary>
    public static string Save(string description, string full)
    {
        var folder = Path.Combine(Services.PluginInterface.GetPluginConfigDirectory(), "Reports");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"AetherMarket report {DateTime.Now:yyyy-MM-dd HH.mm.ss}.txt");
        File.WriteAllText(path, Plain(description, full));
        return path;
    }
}
