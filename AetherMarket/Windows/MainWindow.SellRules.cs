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
        Widgets.Search("##additem", ref addItem, "Add an item by name", Theme.Px(260));
        ImGui.SameLine();
        if (Widgets.SmallButton("Add") && addItem.Trim().Length > 0)
        {
            var id = ItemLookup.IdFor(addItem.Trim());
            if (id == 0) rulesNote = $"No item called \"{addItem.Trim()}\".";
            else if (cfg.SellList.Any(r => r.ItemId == id)) rulesNote = "It's on the list already.";
            else { cfg.SellList.Add(new SellRule { ItemId = id, Name = ItemLookup.NameFor(id) }); cfg.Save(); addItem = ""; rulesNote = ""; }
        }
        if (rulesNote.Length > 0) { ImGui.SameLine(); Widgets.Colored(rulesNote, Theme.Amber); }

        if (cfg.SellList.Count == 0) Widgets.Muted("Nothing on it yet. Add items here, or from the Sell page's Bags tab.");
        else if (ImGui.BeginTable("##selllist", 10, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.RowBg, new Vector2(Widgets.CardInnerWidth, 0)))
        {
            ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, Theme.Px(40));
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.4f);
            foreach (var c in new[] { "Quality", "Floor", "Ceiling", "Fixed", "Lot", "Keep", "Up" })
                ImGui.TableSetupColumn(c, ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("##x", ImGuiTableColumnFlags.WidthFixed, Theme.Px(28));
            ImGui.TableNextRow();
            foreach (var (h, tip) in new[]
            {
                ("", ""), ("ITEM", "Preferred retainer under the name: new lots go there first."), ("QUALITY", ""),
                ("FLOOR", "Never below this. 0 = none."), ("CEILING", "Never above this. 0 = none."), ("FIXED", "Always this price. 0 = follow the market."),
                ("LOT", "Items per listing. 0 = the whole stack."), ("KEEP", "Left in your bags."), ("UP", "Listings to keep up at once (1–20)."), ("", ""),
            })
            {
                ImGui.TableNextColumn();
                Widgets.Colored(h, Theme.TextFaint);
                if (tip.Length > 0) Widgets.Tip(tip);
            }
            SellRule? remove = null;
            int i = 0;
            var retainers = cfg.RetainerNames.ToList();
            foreach (var r in cfg.SellList)
            {
                ImGui.PushID(i++);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                bool on = r.Active;
                if (Widgets.Toggle("##on", ref on)) { r.Active = on; cfg.Save(); }
                ImGui.TableNextColumn();
                ItemIcon.Draw(r.ItemId);
                Widgets.Colored(r.Name, r.Active ? Theme.Text : Theme.TextFaint);
                var pref = r.PreferredRetainer != 0 && cfg.RetainerNames.TryGetValue(r.PreferredRetainer, out var pn) ? pn : "Any retainer";
                ImGui.SetNextItemWidth(Theme.Px(140));
                if (Widgets.BeginSelect("##pref", pref))
                {
                    if (ImGui.Selectable("Any retainer", r.PreferredRetainer == 0)) { r.PreferredRetainer = 0; cfg.Save(); }
                    foreach (var (id, name) in retainers)
                        if (ImGui.Selectable(name, r.PreferredRetainer == id)) { r.PreferredRetainer = id; cfg.Save(); }
                    ImGui.EndCombo();
                }
                ImGui.TableNextColumn();
                int q = (int)r.Quality;
                if (Widgets.Select("##q", ref q, new[] { "Both", "NQ", "HQ" }, Theme.Px(70))) { r.Quality = (QualityPick)q; cfg.Save(); }
                Num("##floor", r.Floor, v => r.Floor = v, 0, 999_999_999);
                Num("##ceil", r.Ceiling, v => r.Ceiling = v, 0, 999_999_999);
                Num("##fixed", r.Fixed, v => r.Fixed = v, 0, 999_999_999);
                Num("##lot", r.LotSize, v => r.LotSize = v, 0, 9999);
                Num("##keep", r.Keep, v => r.Keep = v, 0, 99_999);
                Num("##up", r.ListingsUp, v => r.ListingsUp = v, 1, 20);
                ImGui.TableNextColumn();
                if (Widgets.IconButton("##del", FontAwesomeIcon.Times, "Take it off the sell list", Theme.Red)) remove = r;
                ImGui.PopID();
            }
            ImGui.EndTable();
            if (remove != null) { cfg.SellList.Remove(remove); cfg.Save(); }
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
            ImGui.SameLine();
            if (Widgets.NumberField("floor %", ref floor, 0, 100, Theme.Px(50))) { c.FloorPercent = floor; cfg.Save(); }
            Widgets.Tip($"A new lot stays in your bags when it would go under this % of what the item usually sells for. 0 = the guards' setting ({(cfg.GuardsEnabled ? $"{cfg.FloorPercent}%" : "off")}).");
            ImGui.SameLine();
            if (Widgets.NumberField("lot", ref lot, 0, 9999, Theme.Px(50))) { c.LotSize = lot; cfg.Save(); }
            ImGui.SameLine();
            if (Widgets.NumberField("keep", ref keep, 0, 99_999, Theme.Px(50))) { c.Keep = keep; cfg.Save(); }
            ImGui.SameLine();
            if (Widgets.NumberField("up", ref up, 1, 20, Theme.Px(40))) { c.ListingsUp = up; cfg.Save(); }
            ImGui.SameLine();
            if (Widgets.IconButton("##del", FontAwesomeIcon.Times, "Remove", Theme.Red)) dropCat = c;
            ImGui.PopID();
        }
        if (dropCat != null) { cfg.CategoryRules.Remove(dropCat); cfg.Save(); }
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
            ItemIcon.Draw(id);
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

        void Num(string id, int value, Action<int> set, int min, int max)
        {
            ImGui.TableNextColumn();
            int v = value;
            if (Widgets.Number(id, ref v, min, max, width: -1)) { set(v); cfg.Save(); }
        }
    }
}
