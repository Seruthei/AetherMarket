using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AetherMarket;

/// <summary>
/// The Console page: every status line the run, errands, autopilot and sales ledger showed, newest last.
/// Each day's lines are also kept in a file of their own for a week, so a problem reported later can still be
/// looked at after the game was closed. Names are taken out before a line is written.
/// </summary>
public static class RunLog
{
    public sealed record Line(DateTime At, string Source, string Text);

    /// <summary>One day's kept log, as listed on the Console page.</summary>
    public sealed record Day(string File, DateTime Date, long Size);

    public const int Days = 7;
    private const int Keep = 1000;
    /// <summary>Far more than a day needs, so something that keeps going wrong can't fill the disk.</summary>
    private const long Biggest = 5_000_000;
    private const string Stamp = "yyyy-MM-dd";

    private static readonly object gate = new();
    private static readonly List<Line> lines = new();
    private static readonly Dictionary<string, string> last = new();
    private static StreamWriter? writer;
    private static DateTime writerDay;
    private static long written;

    private static string Folder => Path.Combine(Services.PluginInterface.GetPluginConfigDirectory(), "Logs");

    /// <summary>A copy, so it can be read while lines are added (errands add them off the game's thread).</summary>
    public static IReadOnlyList<Line> Lines { get { lock (gate) return lines.ToList(); } }
    public static int Version { get; private set; }

    public static void Add(string source, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var line = new Line(DateTime.Now, source, text);
        lock (gate)
        {
            lines.Add(line);
            if (lines.Count > Keep) lines.RemoveRange(0, lines.Count - Keep);
            Version++;
            Write(line);
        }
    }

    /// <summary>Adds the text only when it differs from what this source said last.</summary>
    public static void Watch(string source, string text)
    {
        lock (gate)
        {
            if (last.TryGetValue(source, out var was) && was == text) return;
            last[source] = text;
        }
        Add(source, text);
    }

    /// <summary>Clears the Console page. The kept days stay.</summary>
    public static void Clear()
    {
        lock (gate)
        {
            lines.Clear();
            Version++;
        }
    }

    // ---------------------------------------------------------------- kept days

    private static void Write(Line l)
    {
        try
        {
            if (writer == null || writerDay != l.At.Date)
            {
                writer?.Dispose();
                writer = null;
                Directory.CreateDirectory(Folder);
                Tidy();
                var path = Path.Combine(Folder, l.At.ToString(Stamp, CultureInfo.InvariantCulture) + ".txt");
                bool fresh = !File.Exists(path);
                writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
                writerDay = l.At.Date;
                written = new FileInfo(path).Length;
                if (fresh) writer.WriteLine($"AetherMarket {Services.PluginInterface.Manifest.AssemblyVersion}, {l.At:yyyy-MM-dd}");
            }
            if (written > Biggest) return;
            var text = Privacy.Clean($"{l.At.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} [{l.Source}] {l.Text}").ReplaceLineEndings(" ");
            writer.WriteLine(text);
            written += text.Length + 2;
            if (written > Biggest) writer.WriteLine("The rest of today was left out: this log got too long.");
        }
        catch (Exception ex)
        {
            try { writer?.Dispose(); } catch (IOException) { }
            writer = null;
            writerDay = default;
            Services.Log.Warning("The Console log can't be kept in a file: " + ex.Message);
        }
    }

    /// <summary>Notes the version when the plugin starts, and deletes days older than a week.</summary>
    public static void Open()
    {
        Add("AetherMarket", $"Started, version {Services.PluginInterface.Manifest.AssemblyVersion}");
        lock (gate) Tidy();
    }

    public static void Close()
    {
        lock (gate)
        {
            try { writer?.Dispose(); } catch (IOException) { }
            writer = null;
        }
    }

    private static DateTime? DateOf(string path) =>
        DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>Deletes what's older than a week. Only files it named itself.</summary>
    private static void Tidy()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            var oldest = DateTime.Today.AddDays(-(Days - 1));
            foreach (var f in Directory.GetFiles(Folder, "*.txt"))
                if (DateOf(f) is { } d && d < oldest) File.Delete(f);
        }
        catch (Exception ex) { Services.Log.Warning("Old Console logs couldn't be deleted: " + ex.Message); }
    }

    /// <summary>The kept days, newest first.</summary>
    public static List<Day> All()
    {
        try
        {
            if (!Directory.Exists(Folder)) return new();
            var oldest = DateTime.Today.AddDays(-(Days - 1));
            return Directory.GetFiles(Folder, "*.txt")
                            .Select(f => (F: f, D: DateOf(f)))
                            .Where(x => x.D is { } d && d >= oldest)
                            .Select(x => new Day(x.F, x.D!.Value, new FileInfo(x.F).Length))
                            .OrderByDescending(d => d.Date).ToList();
        }
        catch (Exception ex) { Services.Log.Warning("The kept Console logs can't be listed: " + ex.Message); return new(); }
    }

    /// <summary>A kept day as it's shared, or null when it's gone.</summary>
    public static string? Read(Day d)
    {
        try
        {
            using var f = new StreamReader(new FileStream(d.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return f.ReadToEnd();
        }
        catch (Exception ex) { Services.Log.Warning("A kept Console log can't be read: " + ex.Message); return null; }
    }

    /// <summary>Opens the folder the days are kept in.</summary>
    public static void ShowFolder()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = Folder, UseShellExecute = true });
        }
        catch (Exception ex) { Services.Log.Warning("The log folder couldn't be opened: " + ex.Message); }
    }
}
