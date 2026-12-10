using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AetherMarket.Windows;

/// <summary>
/// Small controls pinned onto the retainer sell list (like Marketbuddy's): stack-size limit and undercut.
/// Hidden during a run.
/// </summary>
public sealed class SellListOverlay : Window
{
    private readonly Configuration cfg;
    private readonly Runner runner;

    public SellListOverlay(Configuration cfg, Runner runner)
        : base("##AetherMarketSellListOverlay",
               ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.AlwaysAutoResize |
               ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
               ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoDocking)
    {
        this.cfg = cfg;
        this.runner = runner;
        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
    }

    public override bool DrawConditions() =>
        cfg.ShowSellListOverlay && !runner.Running && GameUi.AddonRect("RetainerSellList") != null;

    /// <summary>Where the sell list was at the last draw. Null when it wasn't open.</summary>
    private Vector2? shownAt;

    public override void PreDraw()
    {
        if (GameUi.AddonRect("RetainerSellList") is { } r)
        {
            // The game puts a window on screen a frame after it has moved, so while you drag, its position now is one
            // frame ahead of what you see. Drawn where it was last frame, the bar stays on it instead of trailing.
            var at = shownAt ?? r.Pos;
            shownAt = r.Pos;
            // The offset is at 100% UI scale: grow it with the window, or a bigger window's title and border run into the bar.
            Position = at + new Vector2(cfg.SellListOverlayX, cfg.SellListOverlayY) * GameUi.AddonScale("RetainerSellList");
            PositionCondition = ImGuiCond.Always;
        }
        Theme.Push();
    }

    public override void OnClose() => shownAt = null;

    public override void Update()
    {
        // Not drawn (closed sell list, a run): start fresh next time, not from where it was back then.
        if (!DrawConditions()) shownAt = null;
    }

    public override void PostDraw() => Theme.Pop();

    public override void Draw()
    {
        bool changed = false;
        bool limit = cfg.LimitStackSize;
        if (Widgets.Checkbox("Limit stack to##sm", ref limit)) { cfg.LimitStackSize = limit; changed = true; }
        Widgets.Tip("When a price is set by clicking Compare Prices or pasting with CTRL, the quantity is capped at this.");
        ImGui.SameLine();
        int max = cfg.MaxStackSize;
        if (Widgets.NumberField("##smmax", ref max, 1, 9999, Theme.Px(70))) { cfg.MaxStackSize = max; changed = true; }
        ImGui.SameLine();
        ImGui.TextUnformatted("items  ·  undercut");
        ImGui.SameLine();
        int under = cfg.UndercutAmount;
        if (Widgets.NumberField("##smunder", ref under, 1, 999_999_999, Theme.Px(70))) { cfg.UndercutAmount = under; changed = true; }
        Widgets.Tip("Gil below the price you click (same setting AetherMarket's runs use).");
        ImGui.SameLine();
        ImGui.TextUnformatted("gil");
        if (changed) cfg.Save();
    }
}
