using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using AetherMarket.Profit;

namespace AetherMarket;

/// <summary>
/// Colors the names in the game's Ventures window by how much the open retainer would make, using the same ranking
/// as Make gil's retainer tool: gold = the best one, green = the next four, gray = can't go or doesn't sell.
/// The level ranges on the left are gold or green too when they hold one of those.
///
/// Only the color of the game's own text changes, and it's put back when the window's rows are reused or on unload.
/// </summary>
public sealed unsafe class VentureColors : IDisposable
{
    private static readonly string[] Windows = { "RetainerTaskSupply", "RetainerTaskList" };
    private static readonly Regex LevelRange = new(@"^(\d{1,3})\s*[-–]\s*(\d{1,3})$", RegexOptions.Compiled);

    private static readonly ByteColor Gold = new() { R = 255, G = 200, B = 60, A = 255 };
    private static readonly ByteColor Green = new() { R = 105, G = 225, B = 120, A = 255 };
    private static readonly ByteColor Gray = new() { R = 125, G = 125, B = 125, A = 255 };

    private sealed record Colored(string Text, ByteColor Original, ByteColor Applied, byte[]? OriginalRaw);

    private readonly Configuration cfg;
    private readonly ProfitBoard board;
    /// <summary>Text node → what we did to it, per window. Forgotten before the window is freed.</summary>
    private readonly Dictionary<string, Dictionary<nint, Colored>> colored = Windows.ToDictionary(w => w, _ => new Dictionary<nint, Colored>());
    private bool logged, failed;

    public VentureColors(Configuration cfg, ProfitBoard board)
    {
        this.cfg = cfg;
        this.board = board;
        foreach (var w in Windows)
        {
            Services.AddonLifecycle.RegisterListener(AddonEvent.PreDraw, w, OnDraw);
            Services.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, w, OnClose);
        }
    }

    public void Dispose()
    {
        foreach (var w in Windows)
        {
            Services.AddonLifecycle.UnregisterListener(AddonEvent.PreDraw, w, OnDraw);
            Services.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, w, OnClose);
            // Looked up again rather than trusting saved pointers: only text still in the window is touched.
            var live = Services.GameGui.GetAddonByName(w);
            if (!live.IsNull) Walk(&((AtkUnitBase*)live.Address)->UldManager, colored[w], null, 0);
            colored[w].Clear();
        }
    }

    private void OnClose(AddonEvent type, AddonArgs args)
    {
        if (colored.TryGetValue(args.AddonName, out var mine)) mine.Clear();
        logged = false;
    }

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        var a = (AtkUnitBase*)args.Addon.Address;
        if (failed || a == null || !a->IsVisible || a->UldManager.LoadedState != AtkLoadState.Loaded) return;
        try
        {
            var mine = colored[args.AddonName];
            var ranks = cfg.ColorVentures && GameUi.ActiveRetainer() is { } r ? board.VentureRanks(r.Id) : null;
            if (ranks == null && mine.Count == 0) return;
            Walk(&a->UldManager, mine, ranks, 0);
            if (ranks != null && !logged && mine.Count > 0)
            {
                logged = true;
                Services.Log.Debug($"Venture colors: {mine.Count} texts in {args.AddonName}, best {ranks.BestName} (level {ranks.BestLevel}), {ranks.ByName.Count} ranked");
            }
        }
        catch (Exception ex)
        {
            failed = true; // once is enough: this runs every frame
            Services.Log.Error(ex, "Couldn't color the Ventures window; turned off until AetherMarket reloads");
        }
    }

    /// <summary>Colors every text that names a ranked venture or a level range. With no ranks, puts everything back.</summary>
    private static void Walk(AtkUldManager* uld, Dictionary<nint, Colored> mine, VentureRanking? ranks, int depth)
    {
        if (uld == null || depth > 6) return;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;
            if ((ushort)node->Type >= 1000)
            {
                var c = ((AtkComponentNode*)node)->Component;
                if (c != null) Walk(&c->UldManager, mine, ranks, depth + 1);
            }
            else if (node->Type == NodeType.Text) Apply((AtkTextNode*)node, mine, ranks);
        }
    }

    private static void Apply(AtkTextNode* t, Dictionary<nint, Colored> mine, VentureRanking? ranks)
    {
        var key = (nint)t;
        bool known = mine.TryGetValue(key, out var prev);
        if (!known && ranks == null) return;
        var raw = t->NodeText.AsSpan();
        if (raw.Length < 3 && !known) return;
        var text = t->NodeText.AsDalamudSeString().TextValue.Trim();
        bool codes = raw.IndexOf((byte)0x02) >= 0;

        // Scrolling reuses rows, and the game can rewrite the text, the color or both: whatever isn't what we left
        // there is the game's own, and becomes the new original.
        var original = known && Same(t->TextColor, prev!.Applied) ? prev.Original : t->TextColor;
        var originalRaw = codes ? raw.ToArray() : known && prev!.Text == text ? prev.OriginalRaw : null;
        var want = ranks == null ? null : ColorFor(text, ranks);
        if (want is not { } color)
        {
            if (!known) return;
            t->TextColor = original;
            if (!codes && originalRaw != null) t->SetText(originalRaw);
            mine.Remove(key);
            return;
        }
        color.A = original.A;
        if (known && !codes && prev!.Text == text && Same(t->TextColor, color)) return;

        if (codes) t->SetText(text); // its own color codes would win over ours
        t->TextColor = color;
        mine[key] = new Colored(text, original, color, originalRaw);
    }

    private static ByteColor? ColorFor(string text, VentureRanking ranks)
    {
        if (text.Length < 3) return null;
        if (char.IsDigit(text[0]) && LevelRange.Match(text) is { Success: true } m)
        {
            int from = int.Parse(m.Groups[1].Value), to = int.Parse(m.Groups[2].Value);
            if (ranks.BestLevel >= from && ranks.BestLevel <= to) return Gold;
            return ranks.GoodLevels.Any(l => l >= from && l <= to) ? Green : null;
        }
        return ranks.Find(text) switch
        {
            VentureRank.Best => Gold,
            VentureRank.Good => Green,
            VentureRank.No => Gray,
            _ => null,
        };
    }

    private static bool Same(ByteColor a, ByteColor b) => a.R == b.R && a.G == b.G && a.B == b.B && a.A == b.A;
}
