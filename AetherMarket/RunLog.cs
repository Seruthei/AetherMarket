using System;
using System.Collections.Generic;

namespace AetherMarket;

/// <summary>The Console page: every status line the run, errands, autopilot and sales ledger showed, newest last.</summary>
public static class RunLog
{
    public sealed record Line(DateTime At, string Source, string Text);

    private const int Keep = 1000;
    private static readonly List<Line> lines = new();
    private static readonly Dictionary<string, string> last = new();

    public static IReadOnlyList<Line> Lines => lines;
    public static int Version { get; private set; }

    public static void Add(string source, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lines.Add(new Line(DateTime.Now, source, text));
        if (lines.Count > Keep) lines.RemoveRange(0, lines.Count - Keep);
        Version++;
    }

    /// <summary>Adds the text only when it differs from what this source said last.</summary>
    public static void Watch(string source, string text)
    {
        if (last.TryGetValue(source, out var was) && was == text) return;
        last[source] = text;
        Add(source, text);
    }

    public static void Clear()
    {
        lines.Clear();
        Version++;
    }
}
