using System;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AetherMarket;

/// <summary>
/// Helpers for pricing by hand at the bell (what Marketbuddy did), so the two plugins don't fight:
///  - open Compare Prices when you open a price window (SHIFT to skip, if set),
///  - CTRL when the price window opens pastes a price from the clipboard and confirms,
///  - clicking a price in Compare Prices sets yours to it minus the undercut (and confirms, if set),
///  - caps the quantity at a stack-size limit when a price is set that way.
/// None of it does anything while a AetherMarket run is going; the run drives those windows itself.
/// </summary>
public sealed unsafe class ManualSell : IDisposable
{
    private readonly Configuration cfg;
    private readonly Runner runner;

    // ItemSearchResult: list row click (the same event Marketbuddy listens for).
    private const int ListItemClick = 35;

    public ManualSell(Configuration cfg, Runner runner)
    {
        this.cfg = cfg;
        this.runner = runner;
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "RetainerSell", OnPriceWindow);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostReceiveEvent, "ItemSearchResult", OnResultsEvent);
    }

    public void Dispose()
    {
        Services.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, "RetainerSell", OnPriceWindow);
        Services.AddonLifecycle.UnregisterListener(AddonEvent.PostReceiveEvent, "ItemSearchResult", OnResultsEvent);
    }

    private bool Active => !runner.Running && !Errands.Active;

    private void OnPriceWindow(AddonEvent type, AddonArgs args)
    {
        if (!Active) return;
        try
        {
            if (cfg.CtrlPastesPrice && Services.KeyState[VirtualKey.CONTROL])
            {
                var clip = (ImGui.GetClipboardText() ?? "").Replace(",", "").Replace(".", "").Replace(" ", "").Trim();
                if (int.TryParse(clip, out var price) && price > 0)
                    Services.Framework.RunOnTick(() => Apply(Math.Min(price, 999_999_999), confirm: true), delayTicks: 2);
                else
                    Services.Chat.Print("[AetherMarket] The clipboard doesn't hold a price.");
                return; // pasting skips Compare Prices
            }

            bool shift = Services.KeyState[VirtualKey.SHIFT];
            if (cfg.AutoComparePrices && !(cfg.ShiftSkipsCompare && shift))
                Services.Framework.RunOnTick(() =>
                {
                    if (Active && GameUi.IsReady("RetainerSell") && !GameUi.IsOpen("ItemSearchResult")) GameUi.ClickComparePrices();
                }, delayTicks: 2);
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Price window helper failed");
        }
    }

    private void OnResultsEvent(AddonEvent type, AddonArgs args)
    {
        if (!Active || !cfg.ClickPriceToUndercut || args is not AddonReceiveEventArgs e) return;
        try
        {
            if ((int)e.AtkEventType != ListItemClick || e.AtkEventData == IntPtr.Zero) return;
            // Only when it was opened from a price window (not a plain market board search).
            if (!GameUi.IsOpen("RetainerSell") || GameUi.IsOpen("ItemSearch")) return;

            int clicked = ReadRowPrice(e.AtkEventData);
            if (clicked <= 0) return;
            int price = Math.Max(1, clicked - Math.Max(1, cfg.UndercutAmount));
            if (cfg.RoundToMultiple > 1) price = Math.Max(cfg.RoundToMultiple, price / cfg.RoundToMultiple * cfg.RoundToMultiple);
            bool confirm = cfg.ClickPriceConfirms;
            // Not from inside the list's own event: do it on the next frame.
            Services.Framework.RunOnTick(() =>
            {
                if (confirm)
                {
                    GameUi.CloseItemSearch();
                    Services.Framework.RunOnTick(() => Apply(price, confirm: true), delayTicks: 2);
                }
                else Apply(price, confirm: false);
            }, delayTicks: 1);
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "Price click helper failed");
        }
    }

    /// <summary>The clicked row's price text (node 10 of the row component, as Marketbuddy reads it).</summary>
    private static int ReadRowPrice(IntPtr eventData)
    {
        var row = *(AtkComponentBase**)eventData;
        if (row == null) return 0;
        var uld = row->UldManager;
        if (uld.NodeListCount < 14) return 0;
        var node = uld.NodeList[10];
        if (node == null || node->Type != NodeType.Text) return 0;
        var text = ((AtkTextNode*)node)->NodeText.ToString();
        var digits = new System.Text.StringBuilder();
        foreach (var ch in text) if (char.IsDigit(ch)) digits.Append(ch);
        return int.TryParse(digits.ToString(), out var v) ? v : 0;
    }

    private void Apply(int price, bool confirm)
    {
        if (!Active || !GameUi.IsReady("RetainerSell")) return;
        if (cfg.LimitStackSize) GameUi.CapQuantity(cfg.MaxStackSize);
        if (confirm) GameUi.SetPriceAndConfirm(price);
        else GameUi.SetPrice(price);
    }
}
