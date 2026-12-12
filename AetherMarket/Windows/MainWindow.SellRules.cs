using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using AetherMarket.UI;

namespace AetherMarket.Windows;

/// <summary>Sell rules: the sell list, whole categories, vendor junk and the never-sell list, with clipboard import/export.</summary>
public sealed partial class MainWindow
{
    private string addItem = "";
    private string rulesNote = "";
    private int addCategory;
    private List<(uint Id, string Name)>? categories;
    private readonly SettingsForm rulesForm = new();

    private sealed class RulesExport
    {
        public List<SellRule> SellList { get; set; } = new();
        public List<CategoryRule> Categories { get; set; } = new();
        public List<uint> NeverSell { get; set; } = new();
        public List<uint> Vendor { get; set; } = new();
    }

    private void DrawSellRules(float width)
    {
        Widgets.PageTitle("Sell rules", "What runs list from your bags, at what price, and what they keep. Repricing still follows your guards and flags.");

        // ---- sell list
        Widgets.BeginCard(width, Theme.Good);
        Widgets.CardTitle("Sell list", "Items to keep listed. Floor and ceiling bound every price (new lots and reprices); a fixed price ignores the market.", FontAwesomeIcon.ListUl);
        if (Widgets.ItemPicker("##additem", ref addItem, out var picked, "Add an item: type part of its name", Theme.Px(320), ItemLookup.Marketable))
        {
            if (cfg.SellList.Any(r => r.ItemId == picked)) rulesNote = $"{ItemLookup.NameFor(picked)} is on the list already.";
            else { cfg.SellList.Add(new SellRule { ItemId = picked, Name = ItemLookup.NameFor(picked) }); cfg.Save(); rulesNote = ""; }
        }
        if (rulesNote.Length > 0) Widgets.Colored(rulesNote, Theme.Amber);

        if (cfg.SellList.Count == 0) Widgets.Muted("Nothing on it yet. Add items here, or from the Sell page's Bags tab.");
        else
        {
            if (Widgets.SmallButton(showRuleHelp ? "Hide what the columns mean" : "What do the columns mean?", ButtonKind.Ghost)) showRuleHelp = !showRuleHelp;
            if (showRuleHelp) DrawRuleHelp();
            (sellListTable ??= SellListTable()).Draw(cfg.SellList);
            if (sellListRemove != null) { cfg.SellList.Remove(sellListRemove); sellListRemove = null; cfg.Save(); }
        }
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        // ---- categories
        Widgets.BeginCard(width, Theme.Teal);
        Widgets.CardTitle("Whole categories", "Sell everything of a kind that Universalis says is worth at least the minimum.", FontAwesomeIcon.LayerGroup);
        categories ??= Services.Data.GetExcelSheet<Lumina.Excel.Sheets.ItemUICategory>()
                               .Where(c => c.RowId > 0 && c.Name.ExtractText().Length > 0)
                               .Select(c => (c.RowId, c.Name.ExtractText())).OrderBy(c => c.Item2).ToList();
        Widgets.Select("##addcat", ref addCategory, categories.Select(c => c.Name).ToList(), Theme.Px(220));
        ImGui.SameLine();
        if (Widgets.SmallButton("Add category") && addCategory < categories.Count && cfg.CategoryRules.All(c => c.Category != categories[addCategory].Id))
        {
            cfg.CategoryRules.Add(new CategoryRule { Category = categories[addCategory].Id, Name = categories[addCategory].Name });
            cfg.Save();
        }
        CategoryRule? dropCat = null;
        int k = 0;
        foreach (var c in cfg.CategoryRules)
        {
            ImGui.PushID($"cat{k++}");
            bool on = c.Active;
            if (Widgets.Toggle("##on", ref on)) { c.Active = on; cfg.Save(); }
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            Widgets.Colored(c.Name, c.Active ? Theme.Text : Theme.TextFaint);
            ImGui.SameLine(Theme.Px(240));
            int min = c.MinReference, lot = c.LotSize, keep = c.Keep, up = c.ListingsUp, floor = c.FloorPercent;
            if (Widgets.NumberField("worth at least", ref min, 0, 999_999_999, Theme.Px(90))) { c.MinReference = min; cfg.Save(); }
            Widgets.Tip("Only items in this category that usually sell for at least this many gil (going by Universalis) get listed. Cheaper ones are left alone.");
            ImGui.SameLine();
            if (Widgets.NumberField("floor %", ref floor, 0, 100, Theme.Px(50))) { c.FloorPercent = floor; cfg.Save(); }
            Widgets.Tip($"A new lot stays in your bags when it would go under this % of what the item usually sells for. 0 = the guards' setting ({(cfg.GuardsEnabled ? $"{cfg.FloorPercent}%" : "off")}).");
            ImGui.SameLine();
            if (Widgets.NumberField("lot", ref lot, 0, 9999, Theme.Px(50))) { c.LotSize = lot; cfg.Save(); }
            Widgets.Tip(HelpFor("Lot"));
            ImGui.SameLine();
            if (Widgets.NumberField("keep", ref keep, 0, 99_999, Theme.Px(50))) { c.Keep = keep; cfg.Save(); }
            Widgets.Tip(HelpFor("Keep"));
            ImGui.SameLine();
            if (Widgets.NumberField("up", ref up, 1, 20, Theme.Px(40))) { c.ListingsUp = up; cfg.Save(); }
            Widgets.Tip(HelpFor("Up") + " Counted per item in the category.");
            ImGui.SameLine();
            if (Widgets.IconButton("##del", FontAwesomeIcon.Times, "Remove", Theme.Red)) dropCat = c;
            ImGui.PopID();
        }
        if (dropCat != null) { cfg.CategoryRules.Remove(dropCat); cfg.Save(); }
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        // ---- everything else
        Widgets.BeginCard(width, Theme.Teal);
        Widgets.CardTitle("Everything else", "Sell whatever no rule above mentions. It only gets the slots the other rules leave, most valuable first.", FontAwesomeIcon.BoxOpen);
        var rest = cfg.EverythingElse;
        ImGui.PushID("everythingelse");
        bool restOn = rest.Active;
        if (Widgets.Toggle("##on", ref restOn)) { rest.Active = restOn; cfg.Save(); stockAt = DateTime.MinValue; }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Widgets.Colored("Sell everything else", rest.Active ? Theme.Text : Theme.TextFaint);
        ImGui.SameLine(Theme.Px(240));
        int rMin = rest.MinReference, rLot = rest.LotSize, rUp = rest.ListingsUp;
        if (Widgets.NumberField("worth at least", ref rMin, 0, 999_999_999, Theme.Px(90))) { rest.MinReference = rMin; cfg.Save(); }
        Widgets.Tip("Items that usually sell for less than this each stay in your bags: not listed, and not sold to an NPC by the options below. 0 = any.");
        ImGui.SameLine();
        if (Widgets.NumberField("lot", ref rLot, 0, 9999, Theme.Px(50))) { rest.LotSize = rLot; cfg.Save(); }
        Widgets.Tip(HelpFor("Lot"));
        ImGui.SameLine();
        if (Widgets.NumberField("up", ref rUp, 1, 20, Theme.Px(40))) { rest.ListingsUp = rUp; cfg.Save(); }
        Widgets.Tip(HelpFor("Up") + " Counted per item.");
        bool elseGear = cfg.ElseGear, elseSupplies = cfg.ElseSupplies;
        if (Widgets.Toggle("##gear", ref elseGear)) { cfg.ElseGear = elseGear; cfg.Save(); stockAt = DateTime.MinValue; }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Widgets.Colored("Gear too", rest.Active ? Theme.Text : Theme.TextFaint);
        ImGui.SameLine(0, Theme.Px(24));
        if (Widgets.Toggle("##supplies", ref elseSupplies)) { cfg.ElseSupplies = elseSupplies; cfg.Save(); stockAt = DateTime.MinValue; }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Widgets.Colored("Food, medicine, materia, crystals and fishing tackle too", rest.Active ? Theme.Text : Theme.TextFaint);
        ImGui.PopID();
        Widgets.Colored("Always left alone: items on Never sell, and what Stock protection keeps (Settings). An item or category above that's switched off stays unsold too. " +
                        "Look at the Sell page's Plan before the first run, and press Never sell next to anything you want to keep.", Theme.TextMuted, wrap: true);
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        // ---- price limits and returns, vendor junk
        rulesForm.Begin(width, null);
        rulesForm.Section("Floors and returns", FontAwesomeIcon.ArrowsDownToLine, () =>
        {
            rulesForm.Toggle("Undercut below the floor: drop to the floor", cfg.DropToFloor, v => cfg.DropToFloor = v,
                             "Off: the price stays and the item is flagged instead.");
            rulesForm.Choice("New lots when the market is under the floor", (int)cfg.NewBelowFloor, v => cfg.NewBelowFloor = (BelowFloor)v,
                             new[] { "Keep them in my bags", "List at my floor" });
            rulesForm.Number("Return a listing after this many days under its floor", cfg.ReturnAfterDays, v => cfg.ReturnAfterDays = v, 0, 60,
                             "It comes back to your bags at the next run. 0 = never.");
            rulesForm.Number("New listings per run at most", cfg.MaxNewListingsPerRun, v => cfg.MaxNewListingsPerRun = v, 1, 200);
        });
        rulesForm.Section("Too cheap, or not selling", FontAwesomeIcon.Coins, () =>
        {
            rulesForm.Toggle("Sell cheap items to an NPC instead of listing them", cfg.CheapToNpc, v => cfg.CheapToNpc = v,
                             "Needed for the options below. Only items your Sell list, a category rule or Everything else sells. A run sells them to an NPC through a retainer, and takes " +
                             "their listings down first.\nLeft alone: items with a Fixed price or a Keep amount, items on Never sell, and " +
                             "items an NPC won't buy.");
            rulesForm.Choice("What counts as cheap", cfg.CheapByProfit ? 1 : 0, v => cfg.CheapByProfit = v == 1,
                             new[] { "Under a price", "Not much more than an NPC pays" },
                             cfg.CheapByProfit
                                 ? "Goes by how much more the market pays than an NPC does."
                                 : "Goes by what the item usually sells for on the market.", sub: true);
            if (cfg.CheapByProfit)
                rulesForm.Number("Market must pay at least this much more (gil each)", cfg.CheapUnder, v => cfg.CheapUnder = v, 2, 1_000_000,
                                 "If the market doesn't pay at least this much more for each one than an NPC does, the NPC gets it.", sub: true);
            else
                rulesForm.Number("Cheap means under (gil each)", cfg.CheapUnder, v => cfg.CheapUnder = v, 2, 1_000_000,
                                 "Items that usually sell for less than this each go to an NPC.", sub: true);
            rulesForm.Toggle("Also go by today's price", cfg.CheapByNow, v => cfg.CheapByNow = v,
                             "An item also goes to an NPC if it would be listed for too little right now, even if it usually sells for more. " +
                             "Works with guards on or off. With them on, items like that no longer pile up in your bags. Listings already up come down too.", sub: true);
            rulesForm.Toggle("Also when nobody's buying it", cfg.CheapSlow, v => cfg.CheapSlow = v,
                             "An item also goes to an NPC if nobody on your world has bought one for a while, in your bags or already listed. " +
                             "Left alone: items with no known sale date, and items you gave a floor.", sub: true);
            if (cfg.CheapSlow)
                rulesForm.Number("Nobody bought one in (days)", cfg.CheapSlowDays, v => cfg.CheapSlowDays = v, 1, 60, sub: true);
            rulesForm.Toggle("Also when mine doesn't sell", cfg.CheapUnsold, v => cfg.CheapUnsold = v,
                             "A listing of yours that's been up too long comes down and goes to an NPC, with any more of it in your bags. " +
                             "Changing its price doesn't start the days over. Left alone: items you gave a floor.", sub: true);
            if (cfg.CheapUnsold)
                rulesForm.Number("Mine has been up for (days)", cfg.CheapUnsoldDays, v => cfg.CheapUnsoldDays = v, 1, 60, sub: true);
            if (cfg.CheapByNow || cfg.CheapSlow || cfg.CheapUnsold)
                rulesForm.Number("But not if it usually sells for over (gil each)", cfg.CheapNowCap, v => cfg.CheapNowCap = v, 0, 999_999_999,
                                 "Selling to an NPC can't be undone. This keeps the \"also\" options above from sending something valuable there. 0 = no limit.", 500, sub: true);
            rulesForm.Custom("cheap npc example price", DrawCheapExample);
        }, open: false);
        rulesForm.Section("Vendor junk", FontAwesomeIcon.Store, () =>
        {
            rulesForm.Toggle("Sell junk to an NPC through a retainer", cfg.VendorJunk, v => cfg.VendorJunk = v,
                             "At the first retainer of a run, with the item menu's \"Have Retainer Sell Items\".");
            rulesForm.Toggle("Only items marked NPC on the Sell page", cfg.VendorOnlyListed, v => cfg.VendorOnlyListed = v,
                             "Off: anything worth less than the amount below on the market (and not kept) goes too.", sub: true);
            rulesForm.Number("Worth less than (gil)", cfg.VendorUnder, v => cfg.VendorUnder = v, 0, 1_000_000, sub: true);
            rulesForm.Number("Stacks per run at most", cfg.VendorCapPerRun, v => cfg.VendorCapPerRun = v, 1, 140, sub: true);
            rulesForm.Text("Menu text", cfg.VendorMenuText, v => cfg.VendorMenuText = v, "As the item menu shows it in your game's language.", sub: true);
        }, open: false);
        if (rulesForm.End()) cfg.Save();
        ImGui.Dummy(new Vector2(0, 4));

        // ---- never sell, import/export
        Widgets.BeginCard(width);
        Widgets.CardTitle("Never sell", $"{cfg.NeverSell.Count} item{(cfg.NeverSell.Count == 1 ? "" : "s")}. No rule lists or vendors these.", FontAwesomeIcon.Ban);
        uint? unban = null;
        foreach (var id in cfg.NeverSell.OrderBy(ItemLookup.NameFor))
        {
            GameIcon.Item(id);
            Widgets.Colored(ItemLookup.NameFor(id), Theme.Text);
            ImGui.SameLine();
            if (Widgets.SmallButton($"Allow##nv{id}", ButtonKind.Ghost)) unban = id;
        }
        if (unban is uint u) { cfg.NeverSell.Remove(u); cfg.Save(); }
        Widgets.Divider();
        if (Widgets.SmallButton("Copy rules to clipboard"))
        {
            var e = new RulesExport { SellList = cfg.SellList, Categories = cfg.CategoryRules, NeverSell = cfg.NeverSell.ToList(), Vendor = cfg.VendorList.ToList() };
            ImGui.SetClipboardText(JsonSerializer.Serialize(e));
            rulesNote = "Copied.";
        }
        ImGui.SameLine();
        if (Widgets.ConfirmButton("Import from clipboard", "Click again: replaces your sell list, categories, never-sell and NPC lists", small: true))
        {
            try
            {
                var e = JsonSerializer.Deserialize<RulesExport>(ImGui.GetClipboardText() ?? "") ?? throw new Exception("empty");
                // Other JSON parses too (as nothing at all), and would wipe your lists.
                if ((e.SellList?.Count ?? 0) + (e.Categories?.Count ?? 0) + (e.NeverSell?.Count ?? 0) + (e.Vendor?.Count ?? 0) == 0)
                    throw new Exception("no rules in it");
                cfg.SellList = (e.SellList ?? new()).Where(r => r != null && r.ItemId != 0).ToList();
                cfg.CategoryRules = (e.Categories ?? new()).Where(c => c != null && c.Category != 0).ToList();
                cfg.NeverSell = (e.NeverSell ?? new()).ToHashSet();
                cfg.VendorList = (e.Vendor ?? new()).ToHashSet();
                e.SellList = cfg.SellList;
                e.Categories = cfg.CategoryRules;
                cfg.Save();
                rulesNote = $"Imported {e.SellList.Count} item rule(s) and {e.Categories.Count} categor{(e.Categories.Count == 1 ? "y" : "ies")}.";
            }
            catch (Exception ex) { rulesNote = $"The clipboard doesn't hold AetherMarket rules ({ex.Message})."; }
        }
        Widgets.EndCard();
    }

    /// <summary>
    /// Under the "Too cheap to list" options: two example items worked out with your own settings, one that goes to an
    /// NPC and one that stays on the market, so the setting reads as what it does. Changes as you change the options.
    /// </summary>
    private bool DrawCheapExample()
    {
        bool on = cfg.CheapToNpc, profit = cfg.CheapByProfit;
        int amount = Math.Max(2, cfg.CheapUnder);
        const int npc = 80;
        // Made-up prices on either side of your line, so the example always shows one of each.
        int cheap = profit ? npc + Math.Max(0, amount * 6 / 10) : Math.Max(1, amount * 6 / 10);
        int dear = profit ? npc + amount * 3 : amount * 3;
        float fade = on ? 1f : 0.5f;

        ImGui.Dummy(new Vector2(0, Theme.Px(2)));
        Widgets.Colored(profit
            ? $"With your settings: anything your rules sell that the market pays less than {amount:N0} gil more for than an NPC does goes to an NPC."
            : $"With your settings: anything your rules sell that usually goes for under {amount:N0} gil each goes to an NPC.",
            Theme.Alpha(Theme.Text, fade), wrap: true);
        var also = new List<string>();
        if (cfg.CheapByNow) also.Add("would be listed that low today");
        if (cfg.CheapSlow) also.Add($"nobody bought in {cfg.CheapSlowDays} day{(cfg.CheapSlowDays == 1 ? "" : "s")}");
        if (cfg.CheapUnsold) also.Add($"you've had listed for {cfg.CheapUnsoldDays} day{(cfg.CheapUnsoldDays == 1 ? "" : "s")}");
        if (also.Count > 0)
            Widgets.Colored($"The same goes for anything that {string.Join(", or that ", also)}" +
                            (cfg.CheapNowCap > 0 ? $", unless it usually sells for over {cfg.CheapNowCap:N0} gil each." : "."),
                            Theme.Alpha(Theme.Text, fade), wrap: true);

        string[] Lines(int sells, bool toNpc) => profit
            ? new[] { $"The market pays {sells:N0} each", $"An NPC pays {npc:N0}",
                      $"{sells:N0} − {npc:N0} = {sells - npc:N0} more, {(toNpc ? "under" : "over")} your {amount:N0}" }
            : new[] { $"The market pays {sells:N0} each", "", $"{sells:N0} is {(toNpc ? "under" : "over")} your {amount:N0}" };

        var dl = ImGui.GetWindowDrawList();
        float w = ImGui.GetContentRegionAvail().X, gap = Theme.Px(10), pad = Theme.Px(10);
        float cw = Math.Min((w - gap) / 2, Theme.Px(320)), lh = ImGui.GetTextLineHeightWithSpacing();
        var start = ImGui.GetCursorScreenPos();
        float h = 0;
        void Card(float x, string title, FontAwesomeIcon icon, Vector4 tint, string[] lines)
        {
            var at = new Vector2(x, start.Y);
            var shown = lines.Where(l => l.Length > 0).ToArray();
            float ch = pad * 2 + lh * (shown.Length + 1) + Theme.Px(4);
            h = Math.Max(h, ch);
            dl.AddRectFilled(at, at + new Vector2(cw, ch), Theme.U32(Theme.Alpha(tint, 0.08f * fade)), Theme.Px(8));
            dl.AddRect(at, at + new Vector2(cw, ch), Theme.U32(Theme.Alpha(tint, 0.4f * fade)), Theme.Px(8));
            Fonts.Icon(dl, icon, at + new Vector2(pad + Theme.Px(8), pad + lh * 0.45f), Theme.Alpha(tint, fade), 0.85f);
            ImGui.SetCursorScreenPos(at + new Vector2(pad + Theme.Px(22), pad));
            Widgets.Colored(title, Theme.Alpha(Theme.Text, fade));
            for (int i = 0; i < shown.Length; i++)
            {
                ImGui.SetCursorScreenPos(at + new Vector2(pad, pad + lh * (i + 1) + Theme.Px(4)));
                Widgets.Colored(shown[i], Theme.Alpha(i == shown.Length - 1 ? Theme.Text : Theme.TextMuted, fade));
            }
        }
        Card(start.X, "Item A: sold to an NPC", FontAwesomeIcon.Store, Theme.Amber, Lines(cheap, true));
        Card(start.X + cw + gap, "Item B: stays on the market", FontAwesomeIcon.ChartBar, Theme.Good, Lines(dear, false));
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(cw * 2 + gap, h));
        Widgets.Colored(on ? "Item A's listings already up come down first, then go to the NPC."
                           : "Off: everything your rules sell is listed as usual. Turn it on above to use it.",
                        Theme.Alpha(Theme.TextFaint, on ? 1f : 1f), wrap: true);
        return false;
    }

    private DataTable<SellRule>? sellListTable;
    private SellRule? sellListRemove;
    private bool showRuleHelp;

    // What each column of the sell list does, in the order they appear. Also the columns' hover tips.
    private static readonly (string Name, string What)[] RuleHelp =
    {
        ("On", "Switches this item's rule on or off without taking it off the list."),
        ("Item", "The box under the name picks the retainer that gets new listings of it first. \"Any retainer\" uses whichever has a free slot."),
        ("Quality", "Which copies the rule sells: Both, only NQ, or only HQ."),
        ("Floor", "The lowest price it will ever list or reprice to. If the market goes lower, yours stays at the floor. 0 = no floor."),
        ("Ceiling", "The highest price it will ever list at or raise to, even when the market is higher. 0 = no ceiling."),
        ("Fixed", "Always list at exactly this price: no undercutting, and the market, floor and ceiling are ignored. 0 = follow the market."),
        ("Lot", "How many go in each listing. 0 = a full stack (as many as stack together, for example 999). Set 1 to sell them one at a time."),
        ("Keep", "How many stay in your bags. Only what you have above this gets listed."),
        ("Up", "How many listings of it to keep on the market at once, counting all your retainers (1 to 20). Each run tops it back up. Example: Lot 0 and Up 5 = five full stacks."),
    };

    private void DrawRuleHelp()
    {
        float nameW = Theme.Px(70);
        foreach (var (name, what) in RuleHelp)
        {
            ImGui.AlignTextToFramePadding();
            Widgets.Colored(name, Theme.Text);
            ImGui.SameLine(nameW);
            Widgets.Muted(what);
        }
        ImGui.Dummy(new Vector2(0, Theme.Px(4)));
    }

    private static string HelpFor(string column) => Array.Find(RuleHelp, h => h.Name == column).What ?? "";

    /// <summary>The sell list, edited in place: every cell but the name is a control.</summary>
    private DataTable<SellRule> SellListTable()
    {
        // A number box as wide as its column. Each needs its own name: with the same one, typing in one box typed in all of them.
        Column<SellRule> Num(string title, string tip, Func<SellRule, int> get, Action<SellRule, int> set, int min, int max) =>
            new(title, r =>
            {
                int v = get(r);
                if (Widgets.Number("##" + title, ref v, min, max, width: Math.Max(Theme.Px(40), Widgets.CellRight - ImGui.GetCursorScreenPos().X))) { set(r, v); cfg.Save(); }
            }) { Weight = 1f, Tip = tip };

        return new()
        {
            Columns =
            {
                new("On", r =>
                {
                    bool on = r.Active;
                    if (Widgets.Toggle("##on", ref on)) { r.Active = on; cfg.Save(); }
                }) { Fixed = 48, SortBy = r => r.Active, Tip = HelpFor("On") },
                new("Item", r =>
                {
                    GameIcon.Item(r.ItemId);
                    Widgets.Colored(r.Name, r.Active ? Theme.Text : Theme.TextFaint);
                    var pref = r.PreferredRetainer != 0 && cfg.RetainerNames.TryGetValue(r.PreferredRetainer, out var pn) ? pn : "Any retainer";
                    ImGui.SetNextItemWidth(Theme.Px(140));
                    if (Widgets.BeginSelect("##pref", pref))
                    {
                        if (ImGui.Selectable("Any retainer", r.PreferredRetainer == 0)) { r.PreferredRetainer = 0; cfg.Save(); }
                        foreach (var (id, name) in cfg.RetainerNames.ToList())
                            if (ImGui.Selectable(name, r.PreferredRetainer == id)) { r.PreferredRetainer = id; cfg.Save(); }
                        ImGui.EndCombo();
                    }
                }) { Weight = 2.4f, SortBy = r => r.Name, Tip = HelpFor("Item") },
                new("Quality", r =>
                {
                    int q = (int)r.Quality;
                    if (Widgets.Select("##q", ref q, new[] { "Both", "NQ", "HQ" }, Theme.Px(70))) { r.Quality = (QualityPick)q; cfg.Save(); }
                }) { Weight = 1f, Tip = HelpFor("Quality") },
                Num("Floor", HelpFor("Floor"), r => r.Floor, (r, v) => r.Floor = v, 0, 999_999_999),
                Num("Ceiling", HelpFor("Ceiling"), r => r.Ceiling, (r, v) => r.Ceiling = v, 0, 999_999_999),
                Num("Fixed", HelpFor("Fixed"), r => r.Fixed, (r, v) => r.Fixed = v, 0, 999_999_999),
                Num("Lot", HelpFor("Lot"), r => r.LotSize, (r, v) => r.LotSize = v, 0, 9999),
                Num("Keep", HelpFor("Keep"), r => r.Keep, (r, v) => r.Keep = v, 0, 99_999),
                Num("Up", HelpFor("Up"), r => r.ListingsUp, (r, v) => r.ListingsUp = v, 1, 20),
                new("", r =>
                {
                    if (Widgets.IconButton("##del", FontAwesomeIcon.Times, "Take it off the sell list", Theme.Red)) sellListRemove = r;
                }) { Fixed = 34 },
            },
        };
    }
}
