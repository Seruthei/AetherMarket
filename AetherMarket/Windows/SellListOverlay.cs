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

    public override void PreDraw()
    {
        if (GameUi.AddonRect("RetainerSellList") is { } r)
        {
            Position = r.Pos + new Vector2(cfg.SellListOverlayX, cfg.SellListOverlayY);
            PositionCondition = ImGuiCond.Always;
        }
        Theme.Push();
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
