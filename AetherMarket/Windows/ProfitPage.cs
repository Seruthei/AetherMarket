using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using AetherMarket.Profit;

namespace AetherMarket.Windows;

/// <summary>The "Make gil" page: pick a tool, see its best options for your world.</summary>
internal static class ProfitPage
{
    private sealed record Info(ToolId Id, string Name, FontAwesomeIcon Icon, string About);

    private static readonly (string Group, Info[] Tools)[] Groups =
    {
        ("MAKE & GATHER", new Info[]
        {
            new(ToolId.Crafting, "Crafting", FontAwesomeIcon.Hammer,
                "Recipes that earn more than their materials cost, with each material bought where it's cheapest."),
            new(ToolId.Gathering, "Gathering", FontAwesomeIcon.Leaf,
                "Mining and botany finds that fetch a good price on your world."),
            new(ToolId.GatherMaps, "Map gathering", FontAwesomeIcon.MapMarkedAlt,
                "The timeworn map worth the most for your one gathered map every 18 hours. Gather & Chill can go and get it."),
            new(ToolId.Drops, "Monster drops", FontAwesomeIcon.Skull,
                "Loot from monsters that players pay for, and where to hunt it."),
            new(ToolId.Retainers, "Retainer ventures", FontAwesomeIcon.UserFriends,
                "The venture each retainer should go on, weighed by how quickly the haul sells."),
            new(ToolId.Leves, "Crafting leves", FontAwesomeIcon.ClipboardList,
                "Crafting leves you can finish by buying the turn-in cheaply, for EXP and a little gil."),
        }),
        ("BUY & RESELL", new Info[]
        {
            new(ToolId.NpcFlips, "Vendor buys", FontAwesomeIcon.Store,
                "NPC shop items that players resell for more than the shop asks."),
            new(ToolId.Coffers, "Coffers", FontAwesomeIcon.BoxOpen,
                "Gear coffers whose pieces, sold one at a time, beat selling the coffer itself."),
            new(ToolId.Desynth, "Desynthesis", FontAwesomeIcon.Recycle,
                "Items to buy and desynthesize, when what comes out could sell for more than they cost."),
            new(ToolId.Doman, "Doman Enclave", FontAwesomeIcon.HandHoldingHeart,
                "Market items the Enclave pays more for than you paid, for this week's donations."),
            new(ToolId.Maps, "Treasure maps", FontAwesomeIcon.Map,
                "The cheapest listing of each timeworn map, world by world."),
            new(ToolId.Stacks, "Stack splitting", FontAwesomeIcon.Cut,
                "Bulk stacks to buy and relist in small lots, which buyers pay more for each."),
        }),
        ("SPEND CURRENCY", new Info[]
        {
            new(ToolId.Tomestones, "Tomestones", FontAwesomeIcon.Monument,
                "Which tomestone purchase resells for the most."),
            new(ToolId.Gemstones, "Gemstones", FontAwesomeIcon.Gem,
                "Which bicolor gemstone purchase resells for the most."),
            new(ToolId.Seals, "Company seals", FontAwesomeIcon.Award,
                "Which Grand Company seal purchase resells for the most."),
            new(ToolId.Scrips, "Scrips", FontAwesomeIcon.Ticket,
                "Which crafter or gatherer scrip purchase resells for the most."),
            new(ToolId.Currencies, "Other currencies", FontAwesomeIcon.Coins,
                "Wolf Marks, hunt seals, MGP and Skybuilders' Scrips, ranked by what their purchases resell for."),
        }),
    };

    private const int PageSize = 60;
    private static int shown = PageSize;
    private static int sortBy = -1;                                          // -1 = the tool's own order
    private static bool ascending;
    private static string search = "";
    private static string? open;
    private static (ToolResult? Of, int Sort, bool Up, string Find) viewKey;
    private static List<ToolRow> view = new();

    public static void Draw(ProfitBoard board, MapGather? maps, float width, Action<bool> setFar)
    {
        board.Update();
        Widgets.PageTitle("Make gil");
        DrawChooser(board, width);

        var tool = board.Tool;
        var info = Groups.SelectMany(g => g.Tools).First(t => t.Id == tool);
        DrawControls(board, info, width, setFar);
        if (tool == ToolId.Retainers) DrawRetainers(board, width);
        if (tool != ToolId.GatherMaps) maps = null;
        if (maps != null) DrawAllowance(maps, width);
        DrawRows(board, tool, width, maps);
    }

    /// <summary>The map allowance, and how Gather & Chill is getting on.</summary>
    private static void DrawAllowance(MapGather maps, float width)
    {
        maps.Watch();
        bool ready = maps.AllowanceKnown && maps.UntilNext == TimeSpan.Zero;
        Widgets.BeginCard(width, ready ? Theme.Good : Theme.Amber);
        if (!maps.AllowanceKnown) Widgets.Colored("Asking the game about your map allowance…", Theme.TextMuted);
        else if (ready) Widgets.Colored("You can gather a map now", Theme.Good);
        else Widgets.Colored($"Next map in {MapGather.Span(maps.UntilNext)}, at {(DateTime.Now + maps.UntilNext):t}", Theme.Amber);
        if (maps.Status.Length > 0) Widgets.Colored(maps.Status, maps.Working ? Theme.Teal : maps.Failed ? Theme.Amber : Theme.Good, wrap: true);
        if (maps.Working)
        {
            if (Widgets.Button("Stop gathering##mapstop", ButtonKind.Danger, small: true)) maps.Stop();
            Widgets.Tip("GC seal purchases wait until the map is gathered.");
        }
        bool list = maps.ListAfter;
        if (Widgets.Checkbox("List it afterwards##maplist", ref list)) maps.ListAfter = list;
        Widgets.Tip("Once the map is gathered, goes to a summoning bell (teleporting to your city if there's none nearby) and puts it up for sale: " +
                    "just under the lowest listing, on the last retainer with a free slot.\nIf every slot is full it stays in your bags. Nothing is taken down for it.");
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));
    }

    private static void GatherButton(MapGather maps, uint map, float width = 0)
    {
        bool mine = maps.Working && maps.Item == map;
        var why = maps.WhyNot(map);
        if (Widgets.Button(mine ? "Gathering…##mapgo" : "Gather##mapgo", ButtonKind.Primary, width, small: true, enabled: why == null)) maps.Gather(map);
        Widgets.Tip(why != null ? why + "." : "Sends Gather & Chill to get one now. It travels there and changes job by itself.");
    }

    private static void DrawChooser(ProfitBoard board, float width)
    {
        Widgets.BeginCard(width);
        float left = Widgets.CardInnerLeft, right = Widgets.CardInnerRight, label = 130;
        foreach (var (group, tools) in Groups)
        {
            ImGui.AlignTextToFramePadding();
            Widgets.Colored(group, Theme.TextFaint);
            float x = left + label, gap = 6;
            bool first = true;
            foreach (var t in tools)
            {
                float w = Widgets.ButtonWidth(t.Name, icon: t.Icon);
                if (first || x + w <= right) ImGui.SameLine();
                else x = left + label;                                       // wraps under the first one
                ImGui.SetCursorScreenPos(new Vector2(x, ImGui.GetCursorScreenPos().Y));
                if (Widgets.Button($"{t.Name}##tool{t.Id}", t.Id == board.Tool ? ButtonKind.Primary : ButtonKind.Secondary, icon: t.Icon))
                {
                    board.Tool = t.Id;
                    ResetView();
                }
                Widgets.Tip(t.About);
                x += w + gap;
                first = false;
            }
        }
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));
    }

    private static void ResetView()
    {
        shown = PageSize;
        sortBy = -1;
        ascending = false;
        search = "";
        open = null;
    }

    // ---------------------------------------------------------------- filters

    private static void DrawControls(ProfitBoard board, Info info, float width, Action<bool> setFar)
    {
        var tool = info.Id;
        var s = board.Settings(tool);
        Widgets.BeginCard(width, Theme.Accent);
        // The tool's emblem: its icon on a tinted tile, beside the name and what it's for.
        {
            float tile = Theme.Px(46);
            var at = ImGui.GetCursorScreenPos();
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(at, at + new Vector2(tile), Theme.U32(Theme.Alpha(Theme.Accent, 0.18f)), Theme.Px(10));
            dl.AddRect(at, at + new Vector2(tile), Theme.U32(Theme.Alpha(Theme.Accent, 0.45f)), Theme.Px(10));
            Fonts.Icon(dl, info.Icon, at + new Vector2(tile / 2), Theme.Accent, 1.45f);
            ImGui.Dummy(new Vector2(tile));
            ImGui.SameLine(0, Theme.Px(12));
            ImGui.BeginGroup();
            Widgets.Heading(info.Name, 1.1f, Theme.Text);
            Widgets.Muted(info.About);
            ImGui.EndGroup();
        }
        var res = board.Result(tool);
        if (res is { } r && r.Result.Summary.Length > 0) Widgets.Faint(r.Result.Summary);

        if (Widgets.Button(board.Busy ? "Checking…##pr" : "Refresh prices##pr", enabled: !board.Busy)) board.Refresh();
        Widgets.Tip("Prices come from Universalis and are kept for 30 minutes. Only world, data center and region names and item IDs are sent.");
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Widgets.Colored(board.Status + (res is { } rr && !board.Busy ? $" · {Board.Ago(rr.At)}" : ""), Theme.TextFaint);
        if (board.Busy) Widgets.ProgressBar(board.Progress, Widgets.CardInnerWidth, 4, Theme.Accent);

        bool changed = false;
        bool line = false;
        void Next(float need)
        {
            if (line) { ImGui.SameLine(0, 18); if (ImGui.GetCursorScreenPos().X + need > Widgets.CardInnerRight) ImGui.NewLine(); }
            line = true;
        }
        void Number(string text, int value, Action<int> set, string tip, float w = 80)
        {
            Next(Theme.Px(w + 10) + ImGui.CalcTextSize(text).X);
            if (Widgets.NumberField($"{text}##{tool}{text}", ref value, 0, int.MaxValue, Theme.Px(w))) { set(value); changed = true; }
            Widgets.Tip(tip);
        }
        void Choice(string id, string[] names, int index, Action<int> set, float w = 150)
        {
            Next(w);
            index = Math.Clamp(index, 0, names.Length - 1);
            if (Widgets.Select($"##{tool}{id}", ref index, names, w)) { set(index); changed = true; }
        }
        void Switch(string text, bool value, Action<bool> set, string tip)
        {
            Next(ImGui.CalcTextSize(text).X + 60);
            if (Widgets.Toggle($"##{tool}{text}", ref value)) { set(value); changed = true; }
            Widgets.Tip(tip);
            ImGui.SameLine();
            Widgets.Colored(text, Theme.TextMuted);
            Widgets.Tip(tip);
        }
        const string LevelTip = "0 = no extra limit.";

        if (ProfitTools.Limited(tool))
        {
            Choice("who", new[] { "Available to me", "Everything" }, s.Everything ? 1 : 0, i => s.Everything = i == 1, 140);
            Widgets.Tip(tool switch
            {
                ToolId.NpcFlips => "Available to me leaves out vendors that want a quest, achievement or reputation first (AetherMarket can't tell which of those you've done).",
                ToolId.Seals => "Available to me: what your company sells at your rank.",
                ToolId.GatherMaps => "Available to me: maps your miner or botanist is high enough for. Everything shows every map that can be gathered.",
                ToolId.Retainers => "Available to me: what the retainer's level and gear allow, and that you've gathered yourself.",
                _ => "Available to me: up to your own level. Everything marks what you can't do yet.",
            });
        }
        if (ProfitTools.Shops(tool))
            Switch("Europe/Oceania", board.FarRegions, setFar,
                   "Also look for cheaper ones in Europe and Oceania. Single data centers can be switched off in Settings → Universalis.");

        switch (tool)
        {
            case ToolId.Crafting or ToolId.Leves:
                Choice("job", ProfitData.CraftJobs.Prepend("All crafters").ToArray(), s.Job + 1, i => s.Job = i - 1);
                Number("max level", s.MaxLevel, v => s.MaxLevel = v, LevelTip, 50);
                if (tool == ToolId.Crafting) Switch("Sell as HQ", s.Hq, v => s.Hq = v, "Price high quality when the recipe can make it.");
                break;
            case ToolId.Gathering:
                Choice("job", new[] { "Miner and botanist", "Miner", "Botanist" }, s.Job + 1, i => s.Job = i - 1);
                Number("max level", s.MaxLevel, v => s.MaxLevel = v, LevelTip, 50);
                break;
            case ToolId.GatherMaps:
                Number("max level", s.MaxLevel, v => s.MaxLevel = v, LevelTip, 50);
                break;
            case ToolId.Drops:
                Number("max monster level", s.MaxLevel, v => s.MaxLevel = v, "0 = any.", 50);
                break;
            case ToolId.NpcFlips:
                Choice("group", Enum.GetNames<ItemGroup>().Prepend("All items").ToArray(), s.Group + 1, i => s.Group = i - 1);
                Switch("Only if none listed", s.Alternate, v => s.Alternate = v, "Only things that sell but that nobody on your world has up right now.");
                break;
            case ToolId.Doman:
                if (ProfitBoard.DomanNow() is { } d)
                {
                    Next(260);
                    Widgets.Colored($"This week: pays {d.Rate}%, {d.Left:N0} gil left", Theme.Teal);
                }
                else
                {
                    var rates = new[] { 120, 150, 180, 200 };
                    Choice("rate", rates.Select(x => $"Pays {x}%").ToArray(), Math.Max(0, Array.IndexOf(rates, s.DomanRate)), i => s.DomanRate = rates[i], 110);
                    Number("gil left this week", s.DomanBudget, v => s.DomanBudget = v, "Shown at the donation basket. 40,000 a week once the Enclave is fully restored.");
                }
                Switch("Most profit", s.Alternate, v => s.Alternate = v, "Off: the fewest purchases. On: squeezes the most out of the allowance, with more small buys.");
                break;
            case ToolId.Maps:
                Switch("Group by world", s.Alternate, v => s.Alternate = v, "Which world to visit to buy several.");
                break;
            case ToolId.Tomestones or ToolId.Scrips or ToolId.Currencies or ToolId.Gemstones when board.Tools is { } t:
                var all = t.CurrenciesOf(tool);
                uint now = t.ChosenCurrency(tool, s);
                if (all.Length > 1) Choice("cur", all.Select(board.Data!.Name).ToArray(), Array.IndexOf(all, now), i => s.Currency = all[i], 260);
                Holding(now, board.Data!.Name(now));
                break;
            case ToolId.Seals when GcSeals.SealRoom() is var (have, _):
                Next(200);
                HoldingText(have, "seals");
                break;
        }
        if (tool is not (ToolId.Coffers or ToolId.Doman or ToolId.Maps or ToolId.Leves))
        {
            Next(150);
            float day = s.MinPerDay;
            if (Widgets.NumberField($"sold a day##{tool}", ref day, 0, 99999, Theme.Px(50))) { s.MinPerDay = day; changed = true; }
            Widgets.Tip("Hide things that sell less often than this on your world. 0 shows everything.");
            if (tool is not (ToolId.Tomestones or ToolId.Gemstones or ToolId.Seals or ToolId.Scrips or ToolId.Currencies))
                Number("gil at least", s.MinValue, v => s.MinValue = v, "Hide anything that makes less than this.");
        }
        Next(200);
        if (Widgets.Search("##prsearch", ref search, "Find in this list", 200)) shown = PageSize;
        if (changed) board.Changed();
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        void Holding(uint currency, string name) { Next(260); HoldingText(ProfitBoard.Held(currency), name); }
        void HoldingText(int have, string name)
        {
            double best = res?.Result.Rows.Where(x => x.Best).Select(x => x.Cells[0].Sort).DefaultIfEmpty(0).Max() ?? 0;
            Widgets.Colored($"You have {have:N0}" + (have > 0 && best > 0 ? $", worth up to {have * best:N0} gil" : ""), Theme.Teal);
            Widgets.Tip($"Your {name} at the best rate in green. Selling a lot of one thing brings its price down, so expect less.");
        }
    }

    // ---------------------------------------------------------------- retainers

    private static void DrawRetainers(ProfitBoard board, float width)
    {
        var s = board.Settings(ToolId.Retainers);
        var mine = board.Retainers();
        Widgets.BeginCard(width, Theme.Good);
        Widgets.Colored("Best venture for each retainer", Theme.Text);
        if (mine.Count == 0) Widgets.Muted("Your retainers show up here after your first visit to a summoning bell. Meanwhile, choose a class below.");
        foreach (var r in mine)
        {
            ImGui.PushID(r.Id.ToString());
            if (Widgets.Button($"{r.Name}##ret", s.Retainer == r.Id ? ButtonKind.Primary : ButtonKind.Secondary, 150, small: true)) Pick(r.Id);
            ImGui.SameLine();
            Widgets.Colored($"{r.Kind} {r.Level}", Theme.TextMuted);
            ImGui.SameLine(290);
            var best = board.BestVentures.FirstOrDefault(b => b.Retainer.Id == r.Id).Best;
            if (best == null) Widgets.Colored(board.Busy ? "Checking…" : "Nothing that sells right now", Theme.TextFaint);
            else
            {
                Widgets.Colored(best.Name, Theme.Good);
                ImGui.SameLine();
                Widgets.Colored($"{best.Cells[0].Text} gil per venture · sells {best.Cells[3].Text} a day", Theme.TextMuted);
                Widgets.Tip(best.Sub);
            }
            ImGui.PopID();
        }

        if (mine.FirstOrDefault(r => r.Id == s.Retainer) is { } chosen && board.StatsOf(chosen.Id) is { } st)
        {
            bool combat = chosen.Kind == RetainerKind.Combat, edited = false;
            void Stat(string text, int value, Action<int> set)
            {
                if (Widgets.NumberField($"{text}##rs", ref value, 0, 99999, Theme.Px(70))) { set(value); edited = true; }
                Widgets.Tip("Filled in from the retainer's gear when you open them at a bell. You can also type it in.");
                ImGui.SameLine(0, Theme.Px(18));
            }
            if (combat) Stat("average item level", st.ItemLevel, v => st.ItemLevel = v);
            else { Stat("gathering", st.Gathering, v => st.Gathering = v); Stat("perception", st.Perception, v => st.Perception = v); }
            if (Widgets.SmallButton("Look by class instead", ButtonKind.Ghost)) Pick(0);
            if (edited) board.Changed();
        }
        else
        {
            foreach (var k in Enum.GetValues<RetainerKind>())
            {
                if (Widgets.SmallButton($"{k}##kind", s.Job == (int)k ? ButtonKind.Primary : ButtonKind.Secondary)) { s.Job = (int)k; Pick(0); }
                ImGui.SameLine();
            }
            int level = s.MaxLevel;
            if (Widgets.NumberField("max level (0 = any)##rl", ref level, 0, 999, Theme.Px(50))) { s.MaxLevel = level; board.Changed(); }
        }
        Widgets.EndCard();
        ImGui.Dummy(new Vector2(0, 4));

        void Pick(ulong id) { s.Retainer = id; shown = PageSize; open = null; board.Changed(); }
    }

    // ---------------------------------------------------------------- results

    private static void DrawRows(ProfitBoard board, ToolId tool, float width, MapGather? maps)
    {
        Widgets.BeginCard(width);
        if (board.Result(tool) is not { } got)
        {
            Widgets.Muted(board.Busy ? "Checking prices…" : board.Status);
            Widgets.EndCard();
            return;
        }
        var res = got.Result;
        if (sortBy >= res.Columns.Length) sortBy = -1;
        (ToolResult? Of, int Sort, bool Up, string Find) key = (res, sortBy, ascending, search);
        if (!key.Equals(viewKey))
        {
            viewKey = key;
            IEnumerable<ToolRow> rows = res.Rows;
            if (search.Trim() is { Length: > 0 } f) rows = rows.Where(r => r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Sub.Contains(f, StringComparison.OrdinalIgnoreCase));
            view = (sortBy < 0 ? rows.OrderByDescending(r => r.Score)
                    : ascending ? rows.OrderBy(r => r.Cells[sortBy].Sort) : rows.OrderByDescending(r => r.Cells[sortBy].Sort)).ToList();
        }

        Widgets.Colored($"{view.Count:N0} result{(view.Count == 1 ? "" : "s")}", Theme.Text);
        ImGui.SameLine();
        Widgets.Colored((sortBy < 0 ? "· best first" : $"· by {res.Columns[sortBy].ToLowerInvariant()}") + " · click a column to sort, a row for details" +
                        (res.Unpriced > 0 ? $" · {res.Unpriced:N0} left out (no price for something they need)" : ""), Theme.TextFaint);
        if (sortBy >= 0) { ImGui.SameLine(); if (Widgets.Link("Best first##prbest")) sortBy = -1; }
        if (view.Count == 0)
        {
            Widgets.Muted(tool is ToolId.Crafting or ToolId.Leves or ToolId.Gathering or ToolId.GatherMaps
                ? "Nothing fits. Try a lower minimum, or pick Everything to see what's past your level." : "Nothing fits right now. Try lower minimums.");
            Widgets.EndCard();
            return;
        }

        bool table = Begin(res, true, maps != null);
        for (int i = 0; table && i < Math.Min(shown, view.Count); i++)
        {
            var row = view[i];
            var id = $"{row.Item}|{row.Name}|{row.Sub}|{i}";
            ImGui.PushID(i);
            bool isOpen = open == id;
            if (DrawRow(board, row, isOpen, maps)) { open = isOpen ? null : id; }
            ImGui.PopID();                                                   // before EndTable, which checks the ID stack
            if (!isOpen) continue;
            ImGui.EndTable();                                                // details get the full width
            DrawDetails(row);
            table = Begin(res, false, maps != null);
        }
        if (table) ImGui.EndTable();
        if (view.Count > shown && Widgets.Button($"Show more ({view.Count - shown:N0} left)##prmore")) shown += PageSize;
        Widgets.EndCard();
    }

    private static float ActionWidth => Widgets.ButtonWidth("Gathering…");

    private static bool Begin(ToolResult res, bool header, bool action)
    {
        // Same ID each time, so a table split by an open row keeps its column widths. The one with buttons has a column more.
        if (!ImGui.BeginTable(action ? "##prtableA" : "##prtable", res.Columns.Length + (action ? 2 : 1), ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings,
                              new Vector2(Widgets.CardInnerWidth, 0))) return false;
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 3.6f);
        foreach (var c in res.Columns) ImGui.TableSetupColumn(c, ImGuiTableColumnFlags.WidthStretch, 1f);
        if (action) ImGui.TableSetupColumn("##action", ImGuiTableColumnFlags.WidthFixed, ActionWidth);
        if (!header) return true;
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        Widgets.Colored("ITEM", Theme.TextFaint);
        for (int i = 0; i < res.Columns.Length; i++)
        {
            ImGui.TableNextColumn();
            var text = res.Columns[i].ToUpperInvariant();
            var pos = ImGui.GetCursorScreenPos();
            if (ImGui.InvisibleButton($"##h{i}", new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), ImGui.GetTextLineHeight())))
            {
                ascending = sortBy == i && !ascending;
                sortBy = i;
            }
            bool hover = ImGui.IsItemHovered();
            if (hover) { ImGui.SetMouseCursor(ImGuiMouseCursor.Hand); Widgets.Tooltip(res.Columns[i]); }
            ImGui.GetWindowDrawList().AddText(pos, Theme.U32(sortBy == i ? Theme.Accent : hover ? Theme.Text : Theme.TextFaint), text);
        }
        return true;
    }

    private static Vector4 ColorOf(Tone t) => t switch { Tone.Good => Theme.Good, Tone.Warn => Theme.Amber, Tone.Normal => Theme.Text, _ => Theme.TextMuted };

    private static bool DrawRow(ProfitBoard board, ToolRow row, bool isOpen, MapGather? maps)
    {
        float lh = ImGui.GetTextLineHeight(), h = lh * 2 + 6;
        ImGui.TableNextRow(ImGuiTableRowFlags.None, h + 4);
        if (row.Best) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, Theme.U32(Theme.Alpha(Theme.Good, 0.12f)));
        ImGui.TableNextColumn();
        var pos = ImGui.GetCursorScreenPos();
        bool clicked = ImGui.Selectable("##row", isOpen, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap, new Vector2(0, h));
        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        float x = 0;
        if (row.Item != 0 && board.Data?.Icons.TryGetValue(row.Item, out var icon) == true)
        {
            ImGui.SetCursorScreenPos(pos + new Vector2(0, 1));
            Icon(icon, h - 2);
            x = h + 6;
        }
        ImGui.SetCursorScreenPos(pos + new Vector2(x, 1));
        Widgets.Colored(row.Name, row.Best ? Theme.Good : Theme.Text);
        ImGui.SetCursorScreenPos(pos + new Vector2(x, lh + 4));
        // Tags go before the note, which can be cut off by the column's edge.
        foreach (var t in row.Tags.Take(3))
        {
            Widgets.Pill(t.Text, ColorOf(t.Tone));
            Widgets.Tip(t.Tip);
            ImGui.SameLine(0, 5);
        }
        Widgets.Colored(row.Sub, Theme.TextFaint);
        Widgets.Tip(row.Sub);

        foreach (var c in row.Cells)
        {
            ImGui.TableNextColumn();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (h - lh) / 2);
            Widgets.Colored(c.Text, ColorOf(c.Tone));
        }
        if (maps != null)
        {
            ImGui.TableNextColumn();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Math.Max(0, (h - ImGui.GetFrameHeight()) / 2));
            GatherButton(maps, row.Item, ActionWidth);
            if (ImGui.IsItemHovered()) clicked = false;                      // the button, not the row
        }
        return clicked;

        static void Icon(uint id, float size)
        {
            var tex = Services.Textures.GetFromGameIcon(new GameIconLookup(id)).GetWrapOrEmpty();
            ImGui.Image(tex.Handle, new Vector2(size, size));
        }
    }

    private static void DrawDetails(ToolRow row)
    {
        ImGui.Indent(40);
        foreach (var t in row.Tags) Widgets.Colored(t.Tip, ColorOf(t.Tone), wrap: true);
        foreach (var d in row.Details)
        {
            Widgets.Colored(d.Text, Theme.TextMuted);
            ImGui.SameLine(Math.Max(ImGui.CalcTextSize(d.Text).X + 70, 380));
            Widgets.Colored(d.Value, Theme.Text);
        }
        int n = 0;
        foreach (var s in row.Spots.Take(10))
        {
            ImGui.PushID(n++);
            if (Widgets.SmallButton("Map")) OpenMap(s);
            Widgets.Tip("Open the map with a flag here.");
            ImGui.SameLine();
            Widgets.Colored($"{(s.Who.Length > 0 ? s.Who + " · " : "")}{s.Zone} ({s.X:0.0}, {s.Y:0.0}){(s.Tribe ? " · needs reputation" : "")}", Theme.TextMuted);
            ImGui.PopID();
        }
        if (row.Spots.Count > 10) Widgets.Faint($"…and {row.Spots.Count - 10} more places.");
        if (Widgets.SmallButton("Copy name", ButtonKind.Ghost)) ImGui.SetClipboardText(row.Name[(row.Name.IndexOf("× ", StringComparison.Ordinal) is var c and >= 0 ? c + 2 : 0)..]);
        ImGui.Unindent(40);
        ImGui.Dummy(new Vector2(0, 4));
    }

    private static void OpenMap(Spot s)
    {
        try { Services.GameGui.OpenMapWithMapLink(new MapLinkPayload(s.Territory, s.Map, s.X, s.Y)); }
        catch (Exception ex) { Services.Log.Warning(ex, $"Couldn't open the map for {s.Zone}"); }
    }
}
