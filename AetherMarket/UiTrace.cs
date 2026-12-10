using System;
using System.Collections.Generic;
using System.IO;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;

namespace AetherMarket;

/// <summary>
/// Diagnostic: while a run or errand is going, writes every game window that opens or closes, and every click
/// AetherMarket makes, to ui-trace.log in the plugin's config folder (newest at the bottom, last ~3000 lines kept).
/// For finding what replays a window sound several times in a row.
/// </summary>
public static class UiTrace
{
    private static readonly object Gate = new();
    private static readonly List<string> Lines = new();
    private static Func<bool> active = () => false;
    private static Func<string> status = () => "";
    private static string? path;
    private static DateTime lastFlush = DateTime.MinValue;
    private static bool dirty;
    private const int Keep = 3000;

    // Busy windows that open and close constantly and say nothing useful.
    private static readonly HashSet<string> Ignore = new(StringComparer.Ordinal)
    {
        "_TextError", "_TextClassChange", "_ScreenText", "_FlyText", "_PopUpText", "_MiniTalk", "_WideText",
        "_Notification", "_NotificationIcMount", "Tooltip", "ItemDetail", "ActionDetail", "_LocationTitle",
    };

    public static void Start(Func<bool> isActive, Func<string> currentStatus)
    {
        active = isActive;
        status = currentStatus;
        path = Path.Combine(Services.PluginInterface.GetPluginConfigDirectory(), "ui-trace.log");
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, OnSetup);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, OnFinalize);
        Services.Framework.Update += OnUpdate;
    }

    public static void Stop()
    {
        Services.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, OnSetup);
        Services.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, OnFinalize);
        Services.Framework.Update -= OnUpdate;
        Flush();
    }

    private static void OnSetup(AddonEvent type, AddonArgs args) => Window("open ", args.AddonName);
    private static void OnFinalize(AddonEvent type, AddonArgs args) => Window("close", args.AddonName);

    private static void Window(string what, string name)
    {
        if (Ignore.Contains(name)) return;
        Add($"{what} {name}");
    }

    /// <summary>A click or callback AetherMarket sends (called from GameUi).</summary>
    public static void Click(string what) => Add($"CLICK {what}");

    private static void Add(string text)
    {
        try
        {
            if (!active()) return;
            var line = $"{DateTime.Now:HH:mm:ss.fff}  {text,-40}  | {status()}";
            lock (Gate)
            {
                Lines.Add(line);
                if (Lines.Count > Keep + 500) Lines.RemoveRange(0, Lines.Count - Keep);
                dirty = true;
            }
        }
        catch { /* never let tracing break a run */ }
    }

    private static void OnUpdate(Dalamud.Plugin.Services.IFramework _)
    {
        if (dirty && (DateTime.Now - lastFlush).TotalSeconds >= 2) Flush();
    }

    private static void Flush()
    {
        if (path == null) return;
        string[] copy;
        lock (Gate) { copy = Lines.ToArray(); dirty = false; }
        lastFlush = DateTime.Now;
        try { File.WriteAllLines(path, copy); } catch { /* file busy: next time */ }
    }
}
