using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Text;
using Dalamud.Utility;
using ECommons.Automation;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AetherMarket;

public readonly record struct RetainerInfo(int ListIndex, ulong Id, string Name, int MarketCount, bool Available,
                                           uint VentureId, uint VentureComplete)
{
    /// <summary>No venture assigned at all.</summary>
    public bool VentureIdle => VentureId == 0;
    /// <summary>A venture is finished and waiting to be collected.</summary>
    public bool VentureReady => VentureId != 0 && VentureComplete <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public bool NeedsVentureVisit => VentureIdle || VentureReady;
    public DateTime? VentureDoneAt => VentureId == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(VentureComplete).LocalDateTime;
}
public readonly record struct SellWindowInfo(string Name, bool IsHq, int Price, int Quantity);
/// <summary>A row of a retainer's Sale History: Total is what the retainer got for the stack (after tax).</summary>
public sealed record SaleHistoryRow(string Name, uint ItemId, bool Hq, int Quantity, int Total, DateTime At);

/// <summary>
/// All direct game-UI access lives here, and every callback number the game windows use
/// is in this file. If a patch moves one, this is the only place to fix.
///
/// Single-value callbacks use FireCallbackInt.
/// Multi-value callbacks, the retainer speech bubble and menu picks go through ECommons.
/// </summary>
public static unsafe class GameUi
{
    // RetainerSell (the price window): 0 = Confirm, 1 = Cancel, 4 = Compare Prices.
    private const int SellConfirm = 0;
    private const int SellCancel = 1;
    private const int SellCompare = 4;

    // ---------- generic ----------

    /// <summary>Visible addon or null.</summary>
    public static AtkUnitBase* Get(string name)
    {
        var ptr = Services.GameGui.GetAddonByName(name);
        if (ptr.IsNull) return null;
        var addon = (AtkUnitBase*)ptr.Address;
        return addon->IsVisible ? addon : null;
    }

    /// <summary>Visible and finished loading, i.e. safe to click.</summary>
    public static bool IsReady(string name)
    {
        var a = Get(name);
        return a != null && a->UldManager.LoadedState == AtkLoadState.Loaded;
    }

    public static bool IsOpen(string name) => Get(name) != null;

    /// <summary>Screen position and size of a visible addon.</summary>
    public static (System.Numerics.Vector2 Pos, System.Numerics.Vector2 Size)? AddonRect(string name)
    {
        var a = Get(name);
        if (a == null) return null;
        return (new System.Numerics.Vector2(a->X, a->Y),
                new System.Numerics.Vector2(a->GetScaledWidth(true), a->GetScaledHeight(true)));
    }

    /// <summary>How much bigger than 100% the game draws this window (its UI scale). 1 when it isn't open.</summary>
    public static float AddonScale(string name)
    {
        var a = Get(name);
        return a == null || a->Scale <= 0 ? 1f : a->Scale;
    }

    public static void CloseAddon(string name)
    {
        var a = Get(name);
        if (a != null) { UiTrace.Click("close " + name); a->Close(true); }
    }

    /// <summary>Clicks through a retainer's greeting / farewell bubble. Returns true if it clicked.</summary>
    public static bool ClickTalk()
    {
        if (!IsReady("Talk")) return false;
        UiTrace.Click("Talk bubble");
        new AddonMaster.Talk(Get("Talk")).Click();
        return true;
    }

    /// <summary>Answers Yes, but only to this question. Returns true if it did.</summary>
    public static bool AnswerYes(string question)
    {
        static string Plain(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());
        if (!IsReady("SelectYesno")) return false;
        var m = new AddonMaster.SelectYesno(Get("SelectYesno"));
        if (Plain(question).Length == 0 || !Plain(m.Text).Contains(Plain(question), StringComparison.OrdinalIgnoreCase)) return false;
        UiTrace.Click("Yes");
        m.Yes();
        return true;
    }

    /// <summary>The line the speech bubble is showing (its first AtkValue), or "" if it can't be read.
    /// Null when no bubble is up.</summary>
    public static string? TalkText()
    {
        var a = Get("Talk");
        if (a == null) return null;
        if (a->AtkValuesCount < 1) return "";
        var v = a->AtkValues[0];
        if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString) || v.String.Value == null) return "";
        return Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue;
    }

    // ---------- retainers ----------

    public static List<RetainerInfo> GetRetainers()
    {
        var list = new List<RetainerInfo>();
        var rm = RetainerManager.Instance();
        if (rm == null) return list;
        var count = rm->GetRetainerCount();
        for (uint i = 0; i < count; i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r == null || r->RetainerId == 0) continue;
            list.Add(new RetainerInfo((int)i, r->RetainerId, r->NameString, r->MarketItemCount, r->Available,
                                      r->VentureId, r->VentureComplete));
        }
        return list;
    }

    public static (ulong Id, string Name, int MarketCount)? ActiveRetainer()
    {
        var rm = RetainerManager.Instance();
        if (rm == null) return null;
        var r = rm->GetActiveRetainer();
        if (r == null || r->RetainerId == 0) return null;
        return (r->RetainerId, r->NameString, r->MarketItemCount);
    }

    /// <summary>Gil the open retainer holds (the game's own count).</summary>
    public static uint ActiveRetainerGil()
    {
        var rm = RetainerManager.Instance();
        var r = rm == null ? null : rm->GetActiveRetainer();
        return r == null ? 0 : r->Gil;
    }

    /// <summary>Gil in your own inventory.</summary>
    public static int PlayerGil() => InventoryManager.Instance()->GetInventoryItemCount(1);

    /// <summary>
    /// The "Entrust or withdraw gil" window: the retainer's gil as the window shows it (atk value 6), the amount
    /// typed in, and whether Proceed can be clicked. Null if it isn't up.
    /// </summary>
    public static (int RetainerGil, int Amount, bool CanProceed)? ReadBank()
    {
        if (!IsReady("Bank")) return null;
        var a = Get("Bank");
        var m = new AddonMaster.Bank(a);
        int held = a->AtkValuesCount > 6 ? a->AtkValues[6].Int : -1;
        return (held, m.InputNumeric != null ? m.InputNumeric->Value : 0, m.ProceedButton != null && m.ProceedButton->IsEnabled);
    }

    /// <summary>Types an amount into the Bank window (callback 3, the way AutoRetainer does it).</summary>
    public static void SetBankAmount(uint amount)
    {
        var a = Get("Bank");
        if (a == null) return;
        var v = stackalloc AtkValue[2];
        v[0] = new AtkValue { Type = AtkValueType.Int, Int = 3 };
        v[1] = new AtkValue { Type = AtkValueType.UInt, UInt = amount };
        a->FireCallback(2, v);
    }

    public static void BankProceed() { if (IsReady("Bank")) new AddonMaster.Bank(Get("Bank")).Proceed(); }
    public static void BankCancel() { if (IsReady("Bank")) new AddonMaster.Bank(Get("Bank")).Cancel(); }

    /// <summary>
    /// Where each retainer's name sits on the bell's retainer list: the screen point just right of the name's text,
    /// its vertical middle, the line height and the window's scale. Empty if the list isn't up.
    /// </summary>
    public static List<(string Name, System.Numerics.Vector2 After, float Height, float Scale)> RetainerNameSpots(IReadOnlyCollection<string> names)
    {
        var res = new List<(string, System.Numerics.Vector2, float, float)>();
        var a = Get("RetainerList");
        if (a == null || names.Count == 0) return res;
        var want = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        void Walk(AtkUldManager* uld, int depth)
        {
            if (uld == null || depth > 6) return;
            for (var i = 0; i < uld->NodeListCount; i++)
            {
                var node = uld->NodeList[i];
                if (node == null || !node->IsVisible()) continue;
                if (node->Type == NodeType.Text)
                {
                    var t = (AtkTextNode*)node;
                    string s;
                    try { s = t->NodeText.AsDalamudSeString().TextValue.Trim(); } catch { continue; }
                    if (!want.Contains(s)) continue;
                    ushort w = 0, h = 0;
                    t->GetTextDrawSize(&w, &h);
                    float sc = node->ScaleX * a->Scale;
                    // Left-aligned names: the text ends w after the node's left edge.
                    res.Add((s, new System.Numerics.Vector2(node->ScreenX + w * sc, node->ScreenY + node->Height * sc / 2f), node->Height * sc, a->Scale));
                }
                else if ((ushort)node->Type >= 1000)
                {
                    var c = ((AtkComponentNode*)node)->Component;
                    if (c != null) Walk(&c->UldManager, depth + 1);
                }
            }
        }
        Walk(&a->UldManager, 0);
        return res;
    }

    /// <summary>Selects a retainer row on the summoning bell list.</summary>
    public static bool SelectRetainer(int listIndex)
    {
        if (!IsReady("RetainerList")) return false;
        UiTrace.Click($"retainer #{listIndex}");
        Callback.Fire(Get("RetainerList"), true, 2, listIndex);
        return true;
    }

    /// <summary>Picks the first SelectString entry that contains the text.</summary>
    public static bool SelectStringContaining(string text)
    {
        if (!IsReady("SelectString")) return false;
        var m = new AddonMaster.SelectString(Get("SelectString"));
        foreach (var e in m.Entries)
        {
            if (GameText.In(e.Text, text))
            {
                UiTrace.Click("menu: " + GameText.Show(text));
                e.Select();
                return true;
            }
        }
        return false;
    }

    /// <summary>True if the open SelectString menu has an entry containing the text.</summary>
    public static bool SelectStringHas(string text)
    {
        if (!IsReady("SelectString")) return false;
        var m = new AddonMaster.SelectString(Get("SelectString"));
        foreach (var e in m.Entries)
            if (GameText.In(e.Text, text)) return true;
        return false;
    }

    /// <summary>
    /// The gil the retainer menu says it holds ("Entrust or withdraw gil. (Gil entrusted: 115,898)"): live, unlike
    /// the retainer list's count, which only updates when the bell is opened. Null if the entry or number isn't there.
    /// </summary>
    public static long? MenuRetainerGil(string entryText)
    {
        if (!IsReady("SelectString")) return null;
        var m = new AddonMaster.SelectString(Get("SelectString"));
        foreach (var e in m.Entries)
        {
            if (!GameText.In(e.Text, entryText)) continue;
            // The number in brackets (digits with separators), e.g. "(Gil entrusted: 115,898)".
            var mt = System.Text.RegularExpressions.Regex.Match(e.Text, @"\(([^)]*?)(\d[\d,.\s ]*)[^\d)]*\)");
            if (!mt.Success) return null;
            var digits = new string(mt.Groups[2].Value.Where(char.IsDigit).ToArray());
            return long.TryParse(digits, out var g) ? g : null;
        }
        return null;
    }

    // ---------- ventures ----------

    /// <summary>True if the venture is a Quick Exploration (a "random" retainer task).</summary>
    public static bool IsQuickVenture(uint ventureId)
    {
        if (ventureId == 0) return false;
        // "Random" covers the long Field/Woodland/Waterside/Highland Explorations too (18 h): only the
        // one-hour random venture is Quick Exploration. Reassigning one of the long ones would repeat it.
        var row = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.RetainerTask>().GetRowOrDefault(ventureId);
        return row is { } r && r.IsRandom && r.MaxTimemin == 60;
    }

    /// <summary>How long the venture takes in total, in minutes (Quick Exploration is 60).</summary>
    public static int VentureMinutes(uint ventureId)
    {
        if (ventureId == 0) return 60;
        var row = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.RetainerTask>().GetRowOrDefault(ventureId);
        int m = row?.MaxTimemin ?? 0;
        return m > 0 ? m : 60;
    }

    /// <summary>A venture for one chosen item: which class goes, from what level, and for what. Null for the random ones.</summary>
    public static (Profit.RetainerKind Kind, int Level, uint Item)? PickedVenture(uint ventureId)
    {
        if (ventureId == 0 || Services.Data.GetExcelSheet<Lumina.Excel.Sheets.RetainerTask>().GetRowOrDefault(ventureId) is not { IsRandom: false } t) return null;
        Profit.RetainerKind? kind = t.ClassJobCategory.RowId switch
        {
            34 => Profit.RetainerKind.Combat, 17 => Profit.RetainerKind.Miner, 18 => Profit.RetainerKind.Botanist, 19 => Profit.RetainerKind.Fisher, _ => null,
        };
        var item = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.RetainerTaskNormal>().GetRowOrDefault(t.Task.RowId)?.Item.RowId ?? 0;
        return kind is { } k && item != 0 ? (k, t.RetainerLevel, item) : null;
    }

    public static string VentureName(uint ventureId) => PickedVenture(ventureId) is { } v ? ItemLookup.NameFor(v.Item) : "Quick Exploration";

    private const string VentureList = "RetainerTaskSupply";
    // Where the venture list keeps its level ranges, its rows (each points at a venture's number) and how many rows there are.
    private const int VlRanges = 40, VlFirstRow = 42, VlRows = 107;

    private static bool IsNumber(AtkValue v) => v.Type is AtkValueType.Int or AtkValueType.UInt;

    /// <summary>For the log when a venture can't be found: what the open list holds.</summary>
    public static string DescribeVentureList()
    {
        if (!IsReady(VentureList)) return "not open";
        var a = Get(VentureList);
        if (a->AtkValuesCount <= VlRows) return $"only {a->AtkValuesCount} values";
        return $"{a->AtkValuesCount} values, ranges {a->AtkValues[VlRanges].Type}={a->AtkValues[VlRanges].Int}, " +
               $"rows {a->AtkValues[VlRows].Type}={a->AtkValues[VlRows].Int}, first row {a->AtkValues[VlFirstRow].Type}";
    }

    /// <summary>The venture's row in the open list, or -1 when it isn't in the level range that's showing.</summary>
    public static int VentureRow(uint ventureId)
    {
        if (!IsReady(VentureList)) return -1;
        var a = Get(VentureList);
        if (a->AtkValuesCount <= VlRows || !IsNumber(a->AtkValues[VlRows])) return -1;
        int rows = Math.Clamp(a->AtkValues[VlRows].Int, 0, VlRows - VlFirstRow);
        for (int i = 0; i < rows; i++)
        {
            var v = a->AtkValues[VlFirstRow + i];
            if (v.Type == AtkValueType.Pointer && v.Pointer != null && *(uint*)v.Pointer == ventureId) return i;
        }
        return -1;
    }

    /// <summary>Opens the level range a venture is in (five levels each, highest first).</summary>
    public static bool ClickVentureRange(int level)
    {
        if (!IsReady(VentureList)) return false;
        var a = Get(VentureList);
        if (a->AtkValuesCount <= VlRows || !IsNumber(a->AtkValues[VlRanges])) return false;
        int ranges = a->AtkValues[VlRanges].Int, index = ranges - 1 - (level - 1) / 5;
        if (ranges is < 1 or > 40 || index < 0 || index >= ranges) return false;
        UiTrace.Click($"venture levels #{index}");
        Callback.Fire(a, true, 4, index, Callback.ZeroAtkValue);
        return true;
    }

    public static bool ClickVentureRow(int row)
    {
        if (row < 0 || !IsReady(VentureList)) return false;
        UiTrace.Click($"venture #{row}");
        Callback.Fire(Get(VentureList), true, 5, row, Callback.ZeroAtkValue);
        return true;
    }

    /// <summary>The confirmation window is for this venture.</summary>
    public static bool AsksFor(uint ventureId)
    {
        if (!IsReady("RetainerTaskAsk")) return false;
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRetainerTask.Instance();
        return agent != null && agent->RetainerTaskId == ventureId || ShowsText("RetainerTaskAsk", VentureName(ventureId));
    }

    /// <summary>Venture report window: send the retainer out again on the same venture.</summary>
    public static bool ClickVentureReassign()
    {
        if (!IsReady("RetainerTaskResult")) return false;
        new AddonMaster.RetainerTaskResult(Get("RetainerTaskResult")).Reassign();
        return true;
    }

    /// <summary>Venture report window: just collect (no new venture).</summary>
    public static bool ClickVentureComplete()
    {
        if (!IsReady("RetainerTaskResult")) return false;
        new AddonMaster.RetainerTaskResult(Get("RetainerTaskResult")).Confirm();
        return true;
    }

    /// <summary>Venture confirmation window: Assign.</summary>
    public static bool ClickVentureAssign()
    {
        if (!IsReady("RetainerTaskAsk")) return false;
        new AddonMaster.RetainerTaskAsk(Get("RetainerTaskAsk")).Assign();
        return true;
    }

    /// <summary>Venture confirmation window: back out (e.g. not enough venture tokens).</summary>
    public static bool ClickVentureReturn()
    {
        if (!IsReady("RetainerTaskAsk")) return false;
        new AddonMaster.RetainerTaskAsk(Get("RetainerTaskAsk")).Return();
        return true;
    }

    // ---------- sell list ----------

    /// <summary>
    /// What the open retainer actually has listed, straight from the game's retainer market container
    /// (item ID + HQ per stack). Null if it isn't loaded. Used to know exactly how many stacks of an
    /// item to look for, instead of trusting saved rows that may be out of date.
    /// </summary>
    public static List<(uint ItemId, bool Hq)>? RetainerMarketItems()
    {
        var inv = InventoryManager.Instance();
        if (inv == null) return null;
        var c = inv->GetInventoryContainer(InventoryType.RetainerMarket);
        if (c == null || c->Size == 0) return null;
        var list = new List<(uint, bool)>();
        for (int i = 0; i < c->Size; i++)
        {
            var s = c->GetInventorySlot(i);
            if (s == null || s->ItemId == 0) continue;
            list.Add((s->ItemId, s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality)));
        }
        return list;
    }

    /// <summary>
    /// <see cref="RetainerMarketItems"/>, but only while a retainer's sell list is open (so the container is
    /// surely that retainer's, not one left over from the last retainer).
    /// </summary>
    public static List<(uint ItemId, bool Hq)>? OpenSellListItems()
        => IsReady("RetainerSellList") ? RetainerMarketItems() : null;

    /// <summary>
    /// Listing N of the open sell list (0-based, same order as the window) read from the game's retainer market data,
    /// without opening its price window. Null if the list isn't open or there's no such listing.
    /// </summary>
    public static (uint ItemId, SellWindowInfo Info)? PeekListing(int slot)
    {
        var order = SellListOrder();
        if (order == null || slot < 0 || slot >= order.Count) return null;
        var inv = InventoryManager.Instance();
        var c = inv->GetInventoryContainer(InventoryType.RetainerMarket);
        var s = c->GetInventorySlot(order[slot]);
        int price = (int)inv->GetRetainerMarketPrice((short)order[slot]);
        bool hq = s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
        return (s->ItemId, new SellWindowInfo(ItemLookup.NameFor(s->ItemId), hq, price, (int)s->Quantity));
    }

    // RetainerSellList's values: [9] = how many listings, then 13 values per row from [10]: +1 the item name,
    // +5 which slot of the retainer market container that row shows. (The window sorts its rows its own way, so
    // row N is not container slot N.)
    private const int SellListCountIndex = 9, SellListFirstRow = 10, SellListRowStride = 13, SellListNameOffset = 1, SellListSlotOffset = 5;

    /// <summary>
    /// For each row of the open sell list, top to bottom, the retainer market container slot it shows. Null if the
    /// list isn't open or its values don't look as expected (a patch moved them), so callers fall back to opening rows.
    /// </summary>
    public static List<int>? SellListOrder()
    {
        if (!IsReady("RetainerSellList")) return null;
        var a = Get("RetainerSellList");
        var inv = InventoryManager.Instance();
        if (a == null || inv == null || a->AtkValuesCount <= SellListCountIndex) return null;
        var c = inv->GetInventoryContainer(InventoryType.RetainerMarket);
        if (c == null) return null;
        var cv = a->AtkValues[SellListCountIndex];
        if (cv.Type != AtkValueType.Int) return null;
        int count = cv.Int;
        if (count < 0 || count > c->Size || SellListFirstRow + SellListRowStride * count > a->AtkValuesCount) return null;
        var hqGlyph = ((char)SeIconChar.HighQuality).ToString();
        var res = new List<int>(count);
        for (int k = 0; k < count; k++)
        {
            int b = SellListFirstRow + SellListRowStride * k;
            var nv = a->AtkValues[b + SellListNameOffset];
            var sv = a->AtkValues[b + SellListSlotOffset];
            if (sv.Type != AtkValueType.Int || nv.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString) || nv.String.Value == null)
                return null;
            int raw = sv.Int;
            if (raw < 0 || raw >= c->Size) return null;
            var s = c->GetInventorySlot(raw);
            if (s == null || s->ItemId == 0) return null;
            // The row's name must be that slot's item (long names are cut short with "…").
            var shown = ItemLookup.Clean(Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)nv.String.Value).TextValue.Replace(hqGlyph, ""))
                                  .TrimEnd('…', '.', ' ');
            if (shown.Length == 0 || !ItemLookup.NameFor(s->ItemId).StartsWith(shown, StringComparison.OrdinalIgnoreCase)) return null;
            res.Add(raw);
        }
        return res;
    }

    /// <summary>Diagnostic: an addon's AtkValues as one line each ("index type value"), up to max.</summary>
    public static List<string> DumpAtkValues(string name, int max = 220)
    {
        var res = new List<string>();
        var a = Get(name);
        if (a == null) return res;
        int n = Math.Min((int)a->AtkValuesCount, max);
        for (int i = 0; i < n; i++)
        {
            var v = a->AtkValues[i];
            string s = v.Type switch
            {
                AtkValueType.Int => v.Int.ToString(),
                AtkValueType.UInt => v.UInt.ToString(),
                AtkValueType.Bool => v.Byte != 0 ? "true" : "false",
                AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString =>
                    v.String.Value == null ? "(null)" : "\"" + Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue + "\"",
                _ => "",
            };
            if (s.Length > 0) res.Add($"{i} {v.Type} {s}");
        }
        return res;
    }

    /// <summary>Diagnostic: the retainer market container in slot order (raw slot index, item, HQ, qty, price).</summary>
    public static List<string> DumpMarketContainer()
    {
        var res = new List<string>();
        var inv = InventoryManager.Instance();
        if (inv == null) return res;
        var c = inv->GetInventoryContainer(InventoryType.RetainerMarket);
        if (c == null) return res;
        for (int i = 0; i < c->Size; i++)
        {
            var s = c->GetInventorySlot(i);
            if (s == null || s->ItemId == 0) continue;
            res.Add($"raw {i}: {ItemLookup.NameFor(s->ItemId)}{(s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) ? " HQ" : "")} ×{s->Quantity} @ {inv->GetRetainerMarketPrice((short)i):N0}");
        }
        return res;
    }

    /// <summary>Opens the context menu for listing slot N (0-based).</summary>
    public static bool OpenListingMenu(int slot)
    {
        if (!IsReady("RetainerSellList")) return false;
        UiTrace.Click($"listing slot {slot}");
        Callback.Fire(Get("RetainerSellList"), true, 0, slot, 1);
        return true;
    }

    // ---------- putting an item from your inventory up for sale ----------

    private static readonly InventoryType[] Bags =
        { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 };

    /// <summary>Where a stack of this item (this quality) is in your bags, or null.</summary>
    public static (InventoryType Bag, int Slot, int Quantity)? FindInBags(uint itemId, bool hq)
    {
        var inv = InventoryManager.Instance();
        if (inv == null) return null;
        foreach (var bag in Bags)
        {
            var c = inv->GetInventoryContainer(bag);
            if (c == null) continue;
            for (int i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s == null || s->ItemId != itemId) continue;
                if (s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) != hq) continue;
                return (bag, i, (int)s->Quantity);
            }
        }
        return null;
    }

    /// <summary>Empty slots in your four bags.</summary>
    public static int FreeBagSlots()
    {
        var inv = InventoryManager.Instance();
        return inv == null ? 0 : (int)inv->GetEmptySlotsInBag();
    }

    /// <summary>How many of an item (this quality) are in your bags, over all stacks.</summary>
    public static int CountInBags(uint itemId, bool hq)
    {
        var inv = InventoryManager.Instance();
        if (inv == null) return 0;
        int n = 0;
        foreach (var bag in Bags)
        {
            var c = inv->GetInventoryContainer(bag);
            if (c == null) continue;
            for (int i = 0; i < c->Size; i++)
            {
                var s = c->GetInventorySlot(i);
                if (s != null && s->ItemId == itemId && s->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality) == hq) n += (int)s->Quantity;
            }
        }
        return n;
    }

    /// <summary>The open context menu's entries as the window itself shows them, whichever part of the game opened it.</summary>
    public static List<string> ContextMenuTexts() =>
        IsReady("ContextMenu") ? new AddonMaster.ContextMenu(Get("ContextMenu")).Entries.Select(e => e.Text).ToList() : new();

    /// <summary>Clicks the one enabled entry with exactly this text. False if it isn't there.</summary>
    public static bool ClickContextEntry(string text)
    {
        if (!IsReady("ContextMenu")) return false;
        foreach (var e in new AddonMaster.ContextMenu(Get("ContextMenu")).Entries)
        {
            if (!GameText.Is(e.Text, text)) continue;
            UiTrace.Click("context menu: " + GameText.Show(text));
            return e.Select();
        }
        return false;
    }

    /// <summary>
    /// Opens the item's context menu the way the retainer's sell list does (so it offers "Put Up for Sale").
    /// The retainer's sell list must be open.
    /// </summary>
    public static bool OpenSellMenuForItem(InventoryType bag, int slot)
    {
        if (!IsReady("RetainerSellList")) return false;
        var ctx = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext.Instance();
        var retainer = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentModule.Instance()->GetAgentByInternalId(
            FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentId.Retainer);
        if (ctx == null || retainer == null) return false;
        ctx->OpenForItemSlot(bag, slot, 0, retainer->GetAddonId());
        return true;
    }

    /// <summary>Index of the open item context menu's entry with this text (e.g. "Put Up for Sale"), or -1.</summary>
    public static int ItemMenuIndexOf(string text)
    {
        var ctx = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext.Instance();
        if (ctx == null || !IsReady("ContextMenu")) return -1;
        for (int i = 0; i < ctx->ContextItemCount; i++)
        {
            var v = ctx->EventParams[ctx->ContexItemStartIndex + i];
            if (v.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString)) continue;
            var label = Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue;
            if (GameText.In(label, text)) return i;
        }
        return -1;
    }

    /// <summary>All entries of the open item context menu (for the log).</summary>
    public static List<string> ItemMenuLabels()
    {
        var list = new List<string>();
        var ctx = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext.Instance();
        if (ctx == null || !IsOpen("ContextMenu")) return list;
        for (int i = 0; i < ctx->ContextItemCount; i++)
        {
            var v = ctx->EventParams[ctx->ContexItemStartIndex + i];
            list.Add(v.Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString
                ? Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue
                : $"<{v.Type}>");
        }
        return list;
    }

    public static bool ClickContextMenu(int index)
    {
        if (!IsReady("ContextMenu") || index < 0) return false;
        UiTrace.Click($"context menu #{index}");
        Callback.Fire(Get("ContextMenu"), true, 0, index, 0, 0, 0);
        return true;
    }

    /// <summary>
    /// Clicks "Adjust Price" in a listing's menu, found by its words. Never by position: the entry beside it is
    /// "Return to Retainer Inventory", and clicking blind at the first row took listings off the market whenever the
    /// menu wasn't the expected one yet. False (nothing clicked) if it isn't there.
    /// </summary>
    public static bool ClickAdjustPrice() => ClickContextEntry(GameText.AdjustPrice);

    /// <summary>True when the open context menu offers "Adjust Price".</summary>
    public static bool OffersAdjustPrice() => ContextMenuTexts().Any(t => GameText.Is(t, GameText.AdjustPrice));

    public static void CloseContextMenu()
    {
        var a = Get("ContextMenu");
        if (a != null) { UiTrace.Click("close ContextMenu"); a->Close(true); }
    }

    public static bool CloseSellList()
    {
        var a = Get("RetainerSellList");
        if (a == null) return false;
        UiTrace.Click("close RetainerSellList");
        a->FireCallbackInt(-1);
        return true;
    }

    // ---------- price window (RetainerSell) ----------

    public static SellWindowInfo? ReadSellWindow()
    {
        if (!IsReady("RetainerSell")) return null;
        var a = (AddonRetainerSell*)Get("RetainerSell");
        if (a->AskingPrice == null || a->ItemName == null) return null;

        var raw = a->ItemName->NodeText.AsDalamudSeString().TextValue;
        var hqGlyph = ((char)SeIconChar.HighQuality).ToString();
        bool hq = raw.Contains(hqGlyph);
        var name = ItemLookup.Clean(raw.Replace(hqGlyph, ""));
        int qty = a->Quantity != null ? a->Quantity->Value : 0;
        return new SellWindowInfo(name, hq, a->AskingPrice->Value, qty);
    }

    public static bool ClickComparePrices()
    {
        var a = Get("RetainerSell");
        if (a == null) return false;
        UiTrace.Click("Compare Prices");
        a->FireCallbackInt(SellCompare);
        return true;
    }

    public static void CloseItemSearch()
    {
        var a = Get("ItemSearchResult");
        if (a != null) { UiTrace.Click("close ItemSearchResult"); a->Close(true); }
        var h = Get("ItemHistory");
        if (h != null) { UiTrace.Click("close ItemHistory"); h->Close(true); }
    }

    public static bool SetPriceAndConfirm(int price)
    {
        if (!IsReady("RetainerSell")) return false;
        var a = (AddonRetainerSell*)Get("RetainerSell");
        a->AskingPrice->SetValue(price);
        UiTrace.Click($"Confirm price {price:N0}");
        a->AtkUnitBase.FireCallbackInt(SellConfirm);
        return true;
    }

    /// <summary>Puts a price in the price window without confirming.</summary>
    public static bool SetPrice(int price)
    {
        if (!IsReady("RetainerSell")) return false;
        var a = (AddonRetainerSell*)Get("RetainerSell");
        if (a->AskingPrice == null) return false;
        a->AskingPrice->SetValue(price);
        return true;
    }

    /// <summary>Caps the quantity in the price window. Returns true if it lowered it.</summary>
    public static bool CapQuantity(int max)
    {
        if (max <= 0 || !IsReady("RetainerSell")) return false;
        var a = (AddonRetainerSell*)Get("RetainerSell");
        if (a->Quantity == null || a->Quantity->Value <= max) return false;
        a->Quantity->SetValue(max);
        return true;
    }

    public static bool CancelSellWindow()
    {
        var a = Get("RetainerSell");
        if (a == null) return false;
        UiTrace.Click("Cancel price window");
        a->FireCallbackInt(SellCancel);
        return true;
    }

    /// <summary>Best-effort cleanup after a timeout or a stop.</summary>
    public static void CloseTransient()
    {
        CloseItemSearch();
        CloseContextMenu();
        CancelSellWindow();
    }

    // ---------- retainer sale history ----------

    // The window's name isn't certain, so a few likely ones are tried, then any open window showing its headers.
    private static readonly string[] HistoryAddons = { "RetainerHistory", "RetainerSaleHistory", "RetainerSellHistory" };

    /// <summary>The open Sale History window's name, or null.</summary>
    public static string? SaleHistoryAddon(string buyerHeader, string dateHeader)
    {
        foreach (var n in HistoryAddons) if (IsReady(n)) return n;
        var mgr = RaptureAtkUnitManager.Instance();
        if (mgr == null) return null;
        var list = &mgr->AtkUnitManager.AllLoadedUnitsList;
        for (int i = 0; i < list->Count; i++)
        {
            var a = list->Entries[i].Value;
            if (a == null || !a->IsVisible || a->UldManager.LoadedState != AtkLoadState.Loaded) continue;
            var name = a->NameString;
            if (name is "SelectString" or "RetainerList" or "Talk" || name.StartsWith("_")) continue;
            if (SearchNodes(&a->UldManager, buyerHeader, 0) && SearchNodes(&a->UldManager, dateHeader, 0)) return name;
        }
        return null;
    }

    /// <summary>
    /// The rows the Sale History window shows: item, quantity (the number on the icon), price (what the retainer
    /// got for the whole stack, after the market's tax) and date/time. Only the rows on screen are drawn, i.e. the
    /// newest ones. Rows are found by item name; the other texts on the same line belong to it.
    /// </summary>
    public static List<SaleHistoryRow> ReadSaleHistory(string addon, Func<uint, int> prefer, out string debug)
    {
        var rows = new List<SaleHistoryRow>();
        debug = "";
        var a = Get(addon);
        if (a == null) return rows;
        // Each row of the list is its own component (the list reuses them as it scrolls, and a spare one can sit on
        // top of a visible row): read the texts of one row component at a time, never by screen position, so one
        // row's price or date can't end up on another row's item.
        var rowTexts = new List<List<(float X, float Y, string S)>>();
        FindRows(&a->UldManager, rowTexts, 0);

        var dbg = new System.Text.StringBuilder();
        var seen = new HashSet<string>();
        List<WindowValue>? values = null;
        foreach (var texts in rowTexts)
        {
            (float X, float Y, string S, uint Id)? anchor = null;
            string? shortName = null;
            foreach (var t in texts)
            {
                // The HQ mark (and other game icons) are private-use characters after the name.
                var plain = PlainName(t.S);
                var id = ItemLookup.IdFor(plain);
                if (id == 0 && (plain.EndsWith("...") || plain.EndsWith("…")))
                    shortName = plain.TrimEnd('.', '…', ' ');
                if (id != 0 || shortName != null) { anchor = (t.X, t.Y, t.S, id); break; }
            }
            if (anchor is not { } an)
            {
                dbg.Append("?? not an item I could tell: ").Append(string.Join(" | ", texts.OrderBy(t => t.X).Select(t => t.S))).Append('\n');
                continue;
            }
            var line = texts.Where(t => t.S != an.S).OrderBy(t => t.X).ToList();
            DateTime? at = null;
            int qty = 0, total = 0;
            var words = new List<string>();
            foreach (var t in line)
            {
                var s = t.S.Trim();
                if (at == null && ParseHistoryDate(s) is DateTime d) { at = d; continue; }
                var digits = new string(s.Where(char.IsDigit).ToArray());
                bool onlyNumber = s.All(c => char.IsDigit(c) || c is ',' or '.' or ' ' || c > 'ÿ');
                if (!onlyNumber || digits.Length == 0) { if (s.Length > 1) words.Add(s); continue; }
                if (digits.Length > 10 || !long.TryParse(digits, out var n)) continue;
                if (t.X < an.X) { if (qty == 0 && n is > 0 and <= 9999) qty = (int)n; }   // the number on the icon
                else if (total == 0 && n > 0 && n <= int.MaxValue) total = (int)n;          // Price column
            }
            if (shortName != null)
            {
                // A name cut short: the window's own data says which item it is (its tooltip shows the full name).
                values ??= WindowValues(a);
                var id = FromWindowValues(shortName, total, words, values, out var how);
                if (id == 0) { id = ResolveShortName(shortName, prefer); if (id != 0) how = "best guess from your listings and past sales"; }
                if (id == 0)
                {
                    dbg.Append("?? \"").Append(an.S).Append("\" could be several items (").Append(how).Append("): ")
                       .Append(string.Join(" | ", line.Select(t => t.S))).Append('\n');
                    LogWindowValuesOnce(addon, values);
                    continue;
                }
                an = (an.X, an.Y, an.S, id);
                dbg.Append('[').Append(ItemLookup.NameFor(id)).Append(", ").Append(how).Append("] ");
            }
            dbg.Append(an.S).Append(" | ").Append(string.Join(" | ", line.Select(t => t.S))).Append('\n');
            if (at == null || total <= 0) continue;
            // A spare row component still holding a row that's also shown: count it once.
            if (!seen.Add($"{an.Id}|{qty}|{total}|{at:O}")) continue;
            rows.Add(new SaleHistoryRow(ItemLookup.NameFor(an.Id), an.Id, an.S.Contains(''), Math.Max(1, qty), total, at.Value));
        }
        debug = dbg.ToString();
        return rows;
    }

    private static string PlainName(string s) => ItemLookup.Clean(new string(s.Where(c => c is < '' or > '').ToArray()));

    /// <summary>A window's AtkValue: a number, or a text.</summary>
    public readonly record struct WindowValue(int Index, long? Number, string? Text);

    private static List<WindowValue> WindowValues(AtkUnitBase* a)
    {
        var res = new List<WindowValue>();
        for (int i = 0; i < a->AtkValuesCount; i++)
        {
            var v = a->AtkValues[i];
            switch (v.Type)
            {
                case AtkValueType.Int: res.Add(new(i, v.Int, null)); break;
                case AtkValueType.UInt: res.Add(new(i, v.UInt, null)); break;
                case AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString when v.String.Value != null:
                    res.Add(new(i, null, Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue));
                    break;
            }
        }
        return res;
    }

    /// <summary>
    /// The item a cut-short row shows, from the window's own data: its values hold each row's item (as an ID, or as
    /// the full name) next to that row's price and buyer. Of the items the shown name can be, the one found closest
    /// to this row's price or buyer. 0 if none is near, or two are equally near. Public for tests.
    /// </summary>
    public static uint FromWindowValues(string shortName, int total, IReadOnlyList<string> words, IReadOnlyList<WindowValue> values, out string how)
    {
        var candidates = ItemLookup.IdsStartingWith(shortName);
        how = $"{candidates.Count} items start like that";
        if (candidates.Count == 0) return 0;
        if (candidates.Count == 1) { how = "the only item that starts like that"; return candidates[0]; }
        var set = candidates.ToHashSet();

        // This row in the values: its price, or its buyer's name.
        var rowAt = values.Where(v => (total > 0 && v.Number == total) || (v.Text != null && words.Contains(v.Text.Trim()))).Select(v => v.Index).ToList();
        if (rowAt.Count == 0) { how += ", and its price isn't in the window's data"; return 0; }

        uint best = 0;
        int bestDist = int.MaxValue;
        bool tie = false;
        foreach (var v in values)
        {
            uint id = 0;
            if (v.Number is long n)
                foreach (var off in new long[] { 0, 1_000_000, 500_000 })         // NQ, HQ, collectable
                    if (n - off > 0 && n - off <= uint.MaxValue && set.Contains((uint)(n - off))) { id = (uint)(n - off); break; }
            if (id == 0 && v.Text is { Length: > 0 } s)
            {
                var full = PlainName(s);
                if (full.Length > shortName.Length && ItemLookup.IdFor(full) is var named && set.Contains(named)) id = named;
            }
            if (id == 0) continue;
            int dist = rowAt.Min(r => Math.Abs(r - v.Index));
            if (dist < bestDist) { best = id; bestDist = dist; tie = false; }
            else if (dist == bestDist && id != best) tie = true;
        }
        if (best == 0) { how += ", and none of them is in the window's data"; return 0; }
        if (tie) { how += ", and two of them are equally close in the window's data"; return 0; }
        if (bestDist > 16) { how += ", and none of them is near this row in the window's data"; return 0; }
        how = "read from the window's data";
        return best;
    }

    private static bool windowValuesLogged;

    /// <summary>Once per session, so how the window keeps its rows can be seen when a name couldn't be told.</summary>
    private static void LogWindowValuesOnce(string addon, List<WindowValue> values)
    {
        if (windowValuesLogged) return;
        windowValuesLogged = true;
        Services.Log.Information($"{addon} values (a cut-short name couldn't be told): " +
                                 string.Join(" ; ", values.Take(300).Select(v => $"{v.Index}={(v.Number?.ToString() ?? "\"" + v.Text + "\"")}")));
    }

    /// <summary>
    /// A name cut short: the one item it can be, or among several, the one you're most likely selling
    /// (<paramref name="prefer"/> ranks them: listed on this retainer, sold here before). 0 if it can't tell.
    /// </summary>
    private static uint ResolveShortName(string prefix, Func<uint, int> prefer)
    {
        var ids = ItemLookup.IdsStartingWith(prefix);
        if (ids.Count == 1) return ids[0];
        if (ids.Count == 0) return 0;
        var ranked = ids.Select(id => (id, score: prefer(id))).Where(x => x.score > 0).OrderByDescending(x => x.score).ToList();
        if (ranked.Count == 0) return 0;
        if (ranked.Count > 1 && ranked[0].score == ranked[1].score) return 0; // a tie: don't guess
        return ranked[0].id;
    }

    /// <summary>
    /// Finds the row components: the smallest components holding exactly one date (a row has one Date/Time; the
    /// list and the window hold many). Each row's texts are collected from inside it only.
    /// </summary>
    private static void FindRows(AtkUldManager* uld, List<List<(float X, float Y, string S)>> rows, int depth)
    {
        if (uld == null || depth > 6) return;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || !node->IsVisible() || (ushort)node->Type < 1000) continue;
            var component = ((AtkComponentNode*)node)->Component;
            if (component == null) continue;
            var texts = new List<(float X, float Y, string S)>();
            CollectTexts(&component->UldManager, texts, 0);
            int dates = texts.Count(t => ParseHistoryDate(t.S) != null);
            if (dates == 1) rows.Add(texts);
            else if (dates > 1) FindRows(&component->UldManager, rows, depth + 1);
        }
    }

    private static void CollectTexts(AtkUldManager* uld, List<(float X, float Y, string S)> into, int depth)
    {
        if (uld == null || depth > 6) return;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || !node->IsVisible()) continue;
            if (node->Type == NodeType.Text)
            {
                string s;
                try { s = ((AtkTextNode*)node)->NodeText.AsDalamudSeString().TextValue; }
                catch { s = ((AtkTextNode*)node)->NodeText.ToString(); }
                if (!string.IsNullOrWhiteSpace(s)) into.Add((node->ScreenX, node->ScreenY + node->Height / 2f, s));
            }
            else if ((ushort)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null) CollectTexts(&component->UldManager, into, depth + 1);
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex HistoryDate = new(
        @"(\d{1,4})[/\.-](\d{1,2})(?:[/\.-](\d{2,4}))?\s+(\d{1,2}):(\d{2})\s*([apAP])?\.?\s*[mM]?\.?",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"12/3 10:05 p.m." (month/day, no year; 24-hour clocks and a year work too). Local time.</summary>
    public static DateTime? ParseHistoryDate(string s)
    {
        var m = HistoryDate.Match(s);
        if (!m.Success) return null;
        int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
        int month, day, year = DateTime.Now.Year;
        if (a > 31) { year = a; month = b; day = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1; }
        else
        {
            month = a; day = b;
            if (m.Groups[3].Success) { year = int.Parse(m.Groups[3].Value); if (year < 100) year += 2000; }
            if (month > 12 && day <= 12) (month, day) = (day, month); // day/month clients
        }
        int hour = int.Parse(m.Groups[4].Value), minute = int.Parse(m.Groups[5].Value);
        if (m.Groups[6].Success)
        {
            bool pm = m.Groups[6].Value is "p" or "P";
            if (hour == 12) hour = pm ? 12 : 0; else if (pm) hour += 12;
        }
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59) return null;
        var at = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local);
        if (!m.Groups[3].Success && a <= 31 && at > DateTime.Now.AddDays(2)) at = at.AddYears(-1); // December sales seen in January
        return at;
    }

    // ---------- currency exchange shops ----------

    private const string ExchangeShop = "ShopExchangeCurrency";
    /// <summary>The window that asks "really?" after picking something. Which one comes depends on the item.</summary>
    private static readonly string[] ExchangeDialogs = { "ShopExchangeItemDialog", "ShopExchangeCurrencyDialog" };

    public static bool ExchangeOpen => IsReady(ExchangeShop);

    /// <summary>What the open exchange shop asks for one of this item, or null if it doesn't show it.</summary>
    public static int? ExchangePrice(uint itemId) => ExchangeRow(itemId) is { } r ? (int)r.CostAmount : null;

    private static AddonMaster.ShopExchangeCurrency.ShopItemInfo? ExchangeRow(uint itemId)
    {
        if (!IsReady(ExchangeShop) || Get(ExchangeShop)->AtkValuesCount <= 1310) return null;
        var shop = new AddonMaster.ShopExchangeCurrency(Get(ExchangeShop));
        // The last thing ECommons reads for each row starts at 1310: never past the end of what the window holds.
        if (shop.NumEntries == 0 || 1310 + shop.NumEntries > Get(ExchangeShop)->AtkValuesCount) return null;
        return shop.BasicShopItems.FirstOrDefault(i => i.ItemId == itemId);
    }

    /// <summary>Picks an amount of an item. The game then asks to confirm it.</summary>
    public static bool PickExchange(uint itemId, int amount)
    {
        if (ExchangeRow(itemId) is not { } row) return false;
        // Exactly what the window sends when you click a row: the number it holds for that row (not the row's place), and the amount.
        Services.Log.Information($"Exchange shop: item {itemId} is number {row.Index}, {row.CostAmount} each, taking {amount}");
        UiTrace.Click($"exchange shop: {amount} × item {itemId}");
        Callback.Fire(Get(ExchangeShop), true, 0, (int)row.Index, amount, Callback.ZeroAtkValue);
        return true;
    }

    /// <summary>The exchange shop's tabs: Weapons, Armor, Accessories, Others.</summary>
    public const int ExchangeTabs = 4;

    /// <summary>
    /// Switches the exchange shop's tab (from 0) with the message the window itself sends for it. Don't click the tab's
    /// button instead: the window reads the mouse data that comes with a real click, and without any the game crashes.
    /// </summary>
    public static void ShowExchangeTab(int tab)
    {
        if (!IsReady(ExchangeShop) || tab is < 0 or >= ExchangeTabs) return;
        UiTrace.Click($"exchange shop tab {tab}");
        Callback.Fire(Get(ExchangeShop), true, 4, -1, 1, (uint)tab);
    }

    /// <summary>For the log, when an item can't be found in the exchange shop.</summary>
    public static string DescribeExchange(uint itemId)
    {
        var a = Get(ExchangeShop);
        if (a == null) return "window closed";
        var at = new List<int>();
        for (int i = 0; i < a->AtkValuesCount; i++) if (a->AtkValues[i].Type is AtkValueType.UInt or AtkValueType.Int && a->AtkValues[i].UInt == itemId) at.Add(i);
        uint rows = a->AtkValuesCount > 4 ? a->AtkValues[4].UInt : 0;
        return $"{a->AtkValuesCount} values, {rows} rows, item at [{string.Join(",", at)}]";
    }

    /// <summary>Confirms the exchange, but only where the window names this item and, in the usual Yes/No window, this total.
    /// There the question only has the price ("Exchange 910 MGC for the following item?"); the name is beside the icon.
    /// Returns true if it clicked.</summary>
    public static bool ConfirmExchange(string itemName, int total)
    {
        if (ExchangeOpen && IsReady("SelectYesno"))
        {
            var m = new AddonMaster.SelectYesno(Get("SelectYesno"));
            if (!GameText.HasNumber(m.Text, total) || !ShowsText("SelectYesno", itemName)) return false;
            UiTrace.Click("Yes");
            m.Yes();
            return true;
        }
        foreach (var d in ExchangeDialogs)
        {
            if (!IsReady(d) || !ShowsText(d, itemName)) continue;
            UiTrace.Click("Exchange");
            if (d == ExchangeDialogs[0]) new AddonMaster.ShopExchangeItemDialog(Get(d)).Exchange();
            else new AddonMaster.ShopExchangeCurrencyDialog(Get(d)).Exchange();
            return true;
        }
        return false;
    }

    /// <summary>The Yes/No question that's up, for the log; "" if there's none.</summary>
    public static string YesNoQuestion() => IsReady("SelectYesno") ? new AddonMaster.SelectYesno(Get("SelectYesno")).Text : "";

    /// <summary>Closes the exchange shop and its question, without buying.</summary>
    public static void CloseExchange()
    {
        if (!IsOpen(ExchangeShop)) return;
        if (IsReady("SelectYesno")) new AddonMaster.SelectYesno(Get("SelectYesno")).No();
        foreach (var d in ExchangeDialogs) CloseAddon(d);
        UiTrace.Click("close " + ExchangeShop);
        Get(ExchangeShop)->FireCallbackInt(-1);
    }

    // ---------- logging back in after a disconnect ----------

    /// <summary>
    /// The lost-connection error the game is showing (its "Dialogue" box with a 9000x error code, e.g. 90002),
    /// or null. A normal logout shows no such box.
    /// </summary>
    public static string? DisconnectError()
    {
        var a = Get("Dialogue");
        if (a == null) return null;
        var parts = new List<string>();
        CollectText(&a->UldManager, parts, 0);
        var all = string.Join(" ", parts);
        return System.Text.RegularExpressions.Regex.IsMatch(all, @"\b900\d\d\b") ? all.Trim() : null;
    }

    /// <summary>Presses OK on the error box. True if it did.</summary>
    public static bool CloseDisconnectError()
    {
        if (!IsReady("Dialogue")) return false;
        UiTrace.Click("Dialogue OK");
        new AddonMaster.Dialogue(Get("Dialogue")).Ok();
        return true;
    }

    /// <summary>Presses Start on the title screen. True if it did.</summary>
    public static bool TitleStart()
    {
        if (!IsReady("_TitleMenu")) return false;
        var m = new AddonMaster._TitleMenu(Get("_TitleMenu"));
        if (!m.IsReady) return false;
        UiTrace.Click("Title Start");
        m.Start();
        return true;
    }

    /// <summary>
    /// On the character list: logs in the character with this name and home world. Null while the list isn't ready,
    /// otherwise what happened ("" = Login pressed).
    /// </summary>
    public static string? LoginCharacter(string name, uint homeWorldId)
    {
        if (!IsReady("_CharaSelectListMenu")) return null;
        var m = new AddonMaster._CharaSelectListMenu(Get("_CharaSelectListMenu"));
        if (m.TemporarilyLocked) return null;
        var who = m.Characters.FirstOrDefault(c => c.Name == name && (homeWorldId == 0 || c.HomeWorld == homeWorldId));
        if (who == null) return $"{name} isn't in the character list";
        UiTrace.Click($"Login {name}");
        who.Login();
        return "";
    }

    private static void CollectText(AtkUldManager* uld, List<string> into, int depth)
    {
        if (uld == null || depth > 4) return;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || !node->IsVisible()) continue;
            if (node->Type == NodeType.Text) into.Add(((AtkTextNode*)node)->NodeText.ToString());
            else if ((ushort)node->Type >= 1000 && ((AtkComponentNode*)node)->Component is var c && c != null)
                CollectText(&c->UldManager, into, depth + 1);
        }
    }

    // ---------- throttle detection ----------

    /// <summary>True if any visible text node in the addon (including inside components) contains the text.</summary>
    public static bool ShowsText(string addon, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var a = Get(addon);
        return a != null && SearchNodes(&a->UldManager, text, 0);
    }

    private static bool SearchNodes(AtkUldManager* uld, string text, int depth)
    {
        if (uld == null || depth > 4) return false;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || !node->IsVisible()) continue;
            if (node->Type == NodeType.Text)
            {
                var str = ((AtkTextNode*)node)->NodeText.ToString();
                if (GameText.In(str, text)) return true;
            }
            else if ((ushort)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null && SearchNodes(&component->UldManager, text, depth + 1)) return true;
            }
        }
        return false;
    }
}
