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
    /// <summary>One tool: its name, icon, a few words for its tile, and what it's for.</summary>
    private sealed record Info(ToolId Id, string Name, FontAwesomeIcon Icon, string Short, string About);

    private static readonly (string Group, Info[] Tools)[] Groups =
    {
        ("MAKE & GATHER", new Info[]
        {
            new(ToolId.Crafting, "Crafting", FontAwesomeIcon.Hammer, "Recipes worth making",
                "Recipes that earn more than their materials cost, with each material bought where it's cheapest."),
            new(ToolId.Gathering, "Gathering", FontAwesomeIcon.Leaf, "Finds worth bringing back",
                "Mining and botany finds that fetch a good price on your world."),
            new(ToolId.GatherMaps, "Map gathering", FontAwesomeIcon.MapMarkedAlt, "Best use of your map allowance",
                "The timeworn map worth the most for your one gathered map every 18 hours. Gather & Chill can go and get it."),
            new(ToolId.Drops, "Monster drops", FontAwesomeIcon.Skull, "Loot worth hunting, and where",
                "Loot from monsters that players pay for, and where to hunt it."),
            new(ToolId.Retainers, "Retainer ventures", FontAwesomeIcon.UserFriends, "Where to send each retainer",
                "The venture each retainer should go on, weighed by how quickly the haul sells."),
            new(ToolId.Leves, "Crafting leves", FontAwesomeIcon.ClipboardList, "Buy the turn-in, keep the EXP",
                "Crafting leves you can finish by buying the turn-in cheaply, for EXP and a little gil."),
        }),
        ("BUY & RESELL", new Info[]
        {
            new(ToolId.NpcFlips, "Vendor buys", FontAwesomeIcon.Store, "Shop items players pay more for",
                "NPC shop items that players resell for more than the shop asks."),
            new(ToolId.Coffers, "Coffers", FontAwesomeIcon.BoxOpen, "Pieces worth more than the box",
                "Gear coffers whose pieces, sold one at a time, beat selling the coffer itself."),
            new(ToolId.Desynth, "Desynthesis", FontAwesomeIcon.Recycle, "Break it down, sell the parts",
                "Items to buy and desynthesize, when what comes out could sell for more than they cost."),
            new(ToolId.Doman, "Doman Enclave", FontAwesomeIcon.HandHoldingHeart, "This week's donations",
                "Market items the Enclave pays more for than you paid, for this week's donations."),
            new(ToolId.Maps, "Treasure maps", FontAwesomeIcon.Map, "Cheapest map, world by world",
                "The cheapest listing of each timeworn map, world by world."),
            new(ToolId.Stacks, "Stack splitting", FontAwesomeIcon.Cut, "Buy in bulk, sell in small lots",
                "Bulk stacks to buy and relist in small lots, which buyers pay more for each."),
        }),
        ("SPEND CURRENCY", new Info[]
        {
            new(ToolId.Tomestones, "Tomestones", FontAwesomeIcon.Monument, "Best gil from your tomestones",
                "Which tomestone purchase resells for the most."),
            new(ToolId.Gemstones, "Gemstones", FontAwesomeIcon.Gem, "Best gil from your gemstones",
                "Which bicolor gemstone purchase resells for the most."),
            new(ToolId.Seals, "Company seals", FontAwesomeIcon.Award, "Best gil from your seals",
                "Which Grand Company seal purchase resells for the most."),
            new(ToolId.Scrips, "Scrips", FontAwesomeIcon.Ticket, "Best gil from your scrips",
                "Which crafter or gatherer scrip purchase resells for the most."),
            new(ToolId.Currencies, "Other currencies", FontAwesomeIcon.Coins, "Marks, seals, MGP and more",
                "Wolf Marks, hunt seals, MGP and Skybuilders' Scrips, ranked by what their purchases resell for."),
        }),
    };

    /// <summary>Each group's colour on its tiles: green for making, violet for trading, gold for spending.</summary>
    private static Vector4 Tint(int group) => group switch { 0 => Theme.Good, 1 => Theme.Accent, _ => Theme.Amber };

    /// <summary>In tile view: showing every tool (true) or the one picked.</summary>
    private static bool browsing = true;

    private static string search = "";
    private static (ToolResult? Of, string Find) viewKey;
    private static (string For, ProfitBoard Board, MapGather? Maps, DataTable<ToolRow> Table)? rowTable;
    private static List<ToolRow> view = new();

    /// <summary>Goes straight to one tool, as if it had been picked on the page.</summary>
    public static void Show(ProfitBoard board, ToolId tool)
    {
        board.Tool = tool;
        ResetView();
        browsing = false;
    }

    public static void Draw(ProfitBoard board, MapGather? maps, Configuration cfg, float width, Action<bool> setFar)
    {
        board.Update();
        bool tiles = cfg.MakeGilTiles;

        // The title, with a switch between tiles and buttons at its right.
        var top = ImGui.GetCursorScreenPos();
        Widgets.PageTitle("Make gil");
        var below = ImGui.GetCursorScreenPos();
        string label = tiles ? "Show as buttons##mgview" : "Show as tiles##mgview";
        var icon = tiles ? FontAwesomeIcon.GripLines : FontAwesomeIcon.ThLarge;
        ImGui.SetCursorScreenPos(new Vector2(top.X + width - Widgets.ButtonWidth(label, small: true, icon: icon), top.Y + Theme.Px(4)));
        if (Widgets.Button(label, ButtonKind.Ghost, small: true, icon: icon))
        {
            cfg.MakeGilTiles = tiles = !tiles;
            cfg.Save();
            browsing = true;
        }
        Widgets.Tip(tiles ? "One row of buttons per group instead of a tile for each tool. Also in Settings → Window."
                          : "A tile for each tool, with what it's for. Also in Settings → Window.");
        ImGui.SetCursorScreenPos(below);

        if (tiles && browsing)
        {
            DrawTiles(board, width);
            return;
        }
        if (tiles)
        {
            if (Widgets.Button("All tools##mgback", ButtonKind.Secondary, icon: FontAwesomeIcon.ArrowLeft)) { browsing = true; return; }
            Widgets.Tip("Back to every Make gil tool.");
            ImGui.Dummy(new Vector2(0, 4));
        }
        else DrawChooser(board, width);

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

    // ---------------------------------------------------------------- tiles

    /// <summary>Every tool as a tile, group by group: its icon on a tinted panel, its name and a few words. Click one to open it.</summary>
    private static void DrawTiles(ProfitBoard board, float width)
    {
        float gap = Theme.Px(12), artH = Theme.Px(92), textH = Theme.Px(60), h = artH + textH;
        int cols = Math.Max(1, (int)((width + gap) / (Theme.Px(200) + gap)));
        float w = (width - gap * (cols - 1)) / cols;
        var dl = ImGui.GetWindowDrawList();

        for (int g = 0; g < Groups.Length; g++)
        {
            var (group, tools) = Groups[g];
            var tint = Tint(g);
            if (g > 0) Widgets.Space(10);
            Widgets.Colored(group, Theme.TextFaint);
            Widgets.Space(4);
            var origin = ImGui.GetCursorScreenPos();
            for (int i = 0; i < tools.Length; i++)
            {
                var t = tools[i];
                var p = origin + new Vector2(i % cols * (w + gap), i / cols * (h + gap));
                ImGui.SetCursorScreenPos(p);
                bool clicked = ImGui.InvisibleButton($"##tile{t.Id}", new Vector2(w, h));
                bool hover = ImGui.IsItemHovered();
                if (hover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                DrawTile(dl, p, w, artH, h, t, tint, hover);
                if (hover) Widgets.Tooltip(t.About);
                if (clicked)
                {
                    board.Tool = t.Id;
                    ResetView();
                    browsing = false;
                }
            }
            int rows = (tools.Length + cols - 1) / cols;
            ImGui.SetCursorScreenPos(origin + new Vector2(0, rows * (h + gap) - gap));
            ImGui.Dummy(new Vector2(width, 1));
        }
    }

    private static void DrawTile(ImDrawListPtr dl, Vector2 p, float w, float artH, float h, Info t, Vector4 tint, bool hover)
    {
        float round = Theme.Px(10), pad = Theme.Px(12);
        var max = p + new Vector2(w, h);
        var artMax = p + new Vector2(w, artH);

        // The panel, its tinted picture area, and a line where the picture meets the words.
        dl.AddRectFilled(p, max, Theme.U32(hover ? Theme.CardHover : Theme.Card), round);
        dl.AddRectFilled(p, artMax, Theme.U32(Theme.Alpha(tint, hover ? 0.16f : 0.11f)), round, ImDrawFlags.RoundCornersTop);
        dl.AddLine(new Vector2(p.X, artMax.Y), artMax, Theme.U32(Theme.Alpha(tint, 0.45f)), 1f);

        // A soft glow behind the icon, which lifts a little on hover. It breathes slowly (about four seconds), each ring
        // a little after the one inside it, so light seems to drift outward. All tiles breathe together. 0.5 = holding still.
        var center = p + new Vector2(w / 2, artH / 2 - (hover ? Theme.Px(2) : 0));
        float Breath(float behind) => Looks.Motion ? 0.5f + 0.5f * MathF.Sin((float)(ImGui.GetTime() * 1.6 % Math.Tau) - behind) : 0.5f;
        for (int ring = 5; ring >= 1; ring--)
        {
            float b = Breath(ring * 0.55f);
            dl.AddCircleFilled(center, Theme.Px(14 + ring * 7 + (b - 0.5f) * 3), Theme.U32(Theme.Alpha(tint, 0.018f + 0.034f * b + (hover ? 0.015f : 0))), 40);
        }
        dl.AddCircleFilled(center, Theme.Px(27), Theme.U32(Theme.Alpha(Theme.WindowBg, 0.55f)), 40);
        dl.AddCircle(center, Theme.Px(27), Theme.U32(Theme.Alpha(tint, 0.40f + 0.30f * Breath(0) + (hover ? 0.15f : 0))), 40, 1.5f);
        Fonts.Icon(dl, t.Icon, center, tint, 1.9f);

        // Two small sparkles, placed by the tool so each tile looks a little different.
        int seed = (int)t.Id * 37;
        foreach (var (dx, dy, s) in new[] { (-1f, -1f, 3.2f), (1f, 0.4f, 2.4f) })
        {
            var at = center + new Vector2(dx * Theme.Px(42 + seed % 9), dy * Theme.Px(18 + seed % 7));
            float r = Theme.Px(s);
            var c = Theme.U32(Theme.Alpha(tint, 0.8f));
            dl.AddLine(at - new Vector2(r * 1.8f, 0), at + new Vector2(r * 1.8f, 0), c, 1.2f);
            dl.AddLine(at - new Vector2(0, r * 1.8f), at + new Vector2(0, r * 1.8f), c, 1.2f);
        }

        dl.AddRect(p, max, Theme.U32(hover ? Theme.Alpha(tint, 0.85f) : Theme.Border), round, ImDrawFlags.None, hover ? 1.6f : 1f);

        // The words.
        ImGui.SetCursorScreenPos(new Vector2(p.X + pad, artMax.Y + Theme.Px(9)));
        Widgets.Heading(Widgets.Fit(t.Name, w - pad * 2), 1.0f, Theme.Text);
        ImGui.SetCursorScreenPos(new Vector2(p.X + pad, ImGui.GetCursorScreenPos().Y + Theme.Px(1)));
        Widgets.Colored(Widgets.Fit(t.Short, w - pad * 2), Theme.TextMuted);
    }

    private static void ResetView()
    {
        search = "";
        rowTable = null;
    }

    // ---------------------------------------------------------------- filters

    /// <summary>What the status line last said when nothing was running.</summary>
    private static string settled = "";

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

        // Same width and height busy or not: a quick recalculation mustn't make the page jump.
        bool busy = board.ShowBusy;
        if (!board.Busy) settled = board.Status;
        if (Widgets.Button(busy ? "Checking…###pr" : "Refresh prices###pr", width: Math.Max(Widgets.ButtonWidth("Refresh prices"), Widgets.ButtonWidth("Checking…")), enabled: !busy)) board.Refresh();
        Widgets.Tip("Prices come from Universalis and are kept for 30 minutes. Only world, data center and region names and item IDs are sent.");
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        Widgets.Colored(res is { } rr && !busy ? $"{settled} · {Board.Ago(rr.At)}" : board.Status, Theme.TextFaint);
        if (busy) Widgets.ProgressBar(board.Progress, Widgets.CardInnerWidth, 4, Theme.Accent);
        else ImGui.Dummy(new Vector2(Widgets.CardInnerWidth, 4));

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
            ImGui.AlignTextToFramePadding(); // level with the switch, which is as tall as a button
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
        if (ProfitTools.SellsAtHome(tool))
            Number("days without a sale: warn me", board.SaleGapDays, v => board.SaleGapDays = v,
                   "Marks items that went this many days in a row without a sale on your world at some point in the last 30. Nothing is hidden. 0 = off.\n" +
                   "Sold a day only counts the last 4 days, so something that sells in bursts can look better than it is. The same number is used for all of Make gil.", 50);
        Next(200);
        Widgets.Search("##prsearch", ref search, "Find in this list", 200);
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

    private static DateTime? workingSince;
    private static DateTime? workedAt;
    private static float workingShown;

    /// <summary>
    /// Continues the line with a note and puts a bar under it, from the moment something changes until the new suggestions
    /// are in (and a moment at full, so a quick one is seen too). The bar's space is always taken, so nothing moves.
    /// </summary>
    private static void DrawWorking(ProfitBoard board)
    {
        var now = DateTime.Now;
        if (board.Working)
        {
            if (workingSince == null || workedAt != null) (workingSince, workingShown) = (now, 0);
            workedAt = null;
        }
        else if (workingSince != null)
        {
            workedAt ??= now;
            if (now - workedAt > TimeSpan.FromMilliseconds(350)) workingSince = workedAt = null;
        }
        if (workingSince is not { } since) { ImGui.Dummy(new Vector2(Widgets.CardInnerWidth, 4)); return; }

        ImGui.SameLine(0, Theme.Px(18));
        ImGui.AlignTextToFramePadding();
        Widgets.Colored(workedAt != null ? "Updated" : "Updating suggestions…", Theme.Accent);
        // Real progress while prices are downloading, else it just keeps moving.
        float part = workedAt != null ? 1 : board.ShowBusy && board.Progress > 0 ? board.Progress : 0.9f * (1 - MathF.Exp(-2.5f * (float)(now - since).TotalSeconds));
        workingShown = Math.Max(workingShown, part);
        Widgets.ProgressBar(workingShown, Widgets.CardInnerWidth, 4, Theme.Accent);
    }

    private static void DrawRetainers(ProfitBoard board, float width)
    {
        var s = board.Settings(ToolId.Retainers);
        var mine = board.Retainers();
        Widgets.BeginCard(width, Theme.Good);
        Widgets.Colored("Best venture for each retainer", Theme.Text);
        if (mine.Count == 0) Widgets.Muted("Your retainers show up here after your first visit to a summoning bell. Meanwhile, choose a class below.");
        else
        {
            Widgets.Colored("Runs send a retainer on a Quick Exploration unless you press Use this. Your retainers share what sells in a day, so they aren't all told to bring back the same thing. " +
                            "For something else, click a retainer's name and pick from its list below.", Theme.TextMuted, wrap: true);
            if (!board.RunsDoVentures) Widgets.Colored("Runs don't do ventures right now (Settings → Ventures and retainers), only the Ventures button does.", Theme.Amber, wrap: true);
            int share = board.VentureSharePercent;
            if (Widgets.NumberField("% of an item's daily sales, then suggest something else##vshare", ref share, 1, 100, Theme.Px(50))) board.VentureSharePercent = share;
            Widgets.Tip("Other people sell the same items, so your retainers won't get all of a day's sales.\n" +
                        "E.g. an item sells 60 a day. At 50%, once your retainers bring back 30 a day between them, the next one gets a different suggestion. At 25%, that's after 15.\n" +
                        "Lower spreads your retainers over more items. Counts one trip a day for each retainer, and the ventures you chose yourself.");
            DrawWorking(board);
            if (Widgets.SmallButton("Use all of these")) board.ChooseAll();
            Widgets.Tip("Every retainer gets the venture shown next to it, from its next visit on. It stays that way until you change it, also when prices change.");
            if (board.AnyChosen)
            {
                ImGui.SameLine();
                if (Widgets.SmallButton("All back to Quick Exploration", ButtonKind.Ghost)) board.ChooseNone();
                Widgets.Tip("Then everyone gets a fresh suggestion here too.");
            }
        }
        foreach (var r in mine)
        {
            ImGui.PushID(r.Id.ToString());
            if (Widgets.Button($"{r.Name}##ret", s.Retainer == r.Id ? ButtonKind.Primary : ButtonKind.Secondary, 150, small: true)) Pick(r.Id);
            ImGui.SameLine();
            Widgets.Colored($"{r.Kind} {r.Level}", Theme.TextMuted);
            ImGui.SameLine(290);
            var best = board.BestVentures.FirstOrDefault(b => b.Retainer.Id == r.Id).Best;
            uint inUse = board.Chosen(r.Id);
            // Both buttons are as wide as the longer one and the tag goes last, so a click doesn't move the text.
            float buttonWidth = Math.Max(Widgets.ButtonWidth("Use this", true), Widgets.ButtonWidth("Quick instead", true));
            if (inUse != 0)
            {
                if (Widgets.Button("Quick instead###use", ButtonKind.Ghost, buttonWidth, small: true)) board.Choose(r.Id, 0);
                Widgets.Tip("Back to Quick Exploration for this retainer.");
                ImGui.SameLine();
            }
            else if (best != null)
            {
                if (Widgets.Button("Use this###use", width: buttonWidth, small: true)) board.Choose(r.Id, best.Venture);
                Widgets.Tip($"Runs send {r.Name} on this instead of a Quick Exploration, from the next visit on.");
                ImGui.SameLine();
            }
            // Just clicked: the suggestions still show the old one until they're worked out again.
            if (inUse != 0 && best?.Venture != inUse) Widgets.Colored(GameUi.VentureName(inUse), Theme.Good);
            else if (best == null) Widgets.Colored(board.Busy ? "Checking…" : "Nothing that sells right now", Theme.TextFaint);
            else
            {
                Widgets.Colored(best.Name, Theme.Good);
                ImGui.SameLine();
                Widgets.Colored($"{best.Cells[0].Text} gil per venture · sells {best.Cells[3].Text} a day", Theme.TextMuted);
                Widgets.Tip(best.Sub);
            }
            if (best != null && (inUse == 0 || best.Venture == inUse) && ProfitTools.SalesWarning(best) is { } gap)
            {
                ImGui.SameLine();
                Widgets.Pill(gap.Text, Theme.Amber);
                Widgets.Tip(gap.Tip);
            }
            if (inUse != 0) { ImGui.SameLine(); Widgets.Pill("IN USE", Theme.Good); }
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

        void Pick(ulong id) { s.Retainer = id; rowTable?.Table.Open.Clear(); board.Changed(); }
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
        (ToolResult? Of, string Find) key = (res, search);
        if (!key.Equals(viewKey))
        {
            viewKey = key;
            IEnumerable<ToolRow> rows = res.Rows;
            if (search.Trim() is { Length: > 0 } f) rows = rows.Where(r => r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Sub.Contains(f, StringComparison.OrdinalIgnoreCase));
            view = rows.OrderByDescending(r => r.Score).ToList();
        }

        string columns = string.Join("|", res.Columns);
        if (rowTable is not { } made || made.For != columns || made.Board != board || made.Maps != maps)
            rowTable = made = (columns, board, maps, RowTable(board, res.Columns, maps, tool == ToolId.Retainers));
        var table = made.Table;

        Widgets.Colored($"{view.Count:N0} result{(view.Count == 1 ? "" : "s")}", Theme.Text);
        ImGui.SameLine();
        Widgets.Colored((table.SortedBy is { } by ? $"· by {by.ToLowerInvariant()}" : "· best first") + " · click a column to sort, a row for details" +
                        (res.Unpriced > 0 ? $" · {res.Unpriced:N0} left out (no price for something they need)" : ""), Theme.TextFaint);
        if (table.SortedBy != null) { ImGui.SameLine(); if (Widgets.Link("Best first##prbest")) table.SortedBy = null; }
        if (view.Count == 0)
        {
            Widgets.Muted(tool is ToolId.Crafting or ToolId.Leves or ToolId.Gathering or ToolId.GatherMaps
                ? "Nothing fits. Try a lower minimum, or pick Everything to see what's past your level." : "Nothing fits right now. Try lower minimums.");
            Widgets.EndCard();
            return;
        }

        // The whole list: the table only draws the rows in view, so there's no "show more".
        table.Draw(view);
        Widgets.EndCard();
    }

    private static Vector4 ColorOf(Tone t) => t switch { Tone.Good => Theme.Good, Tone.Warn => Theme.Amber, Tone.Normal => Theme.Text, _ => Theme.TextMuted };

    /// <summary>Two lines tall: the name, then its tags and note.</summary>
    private static float RowHeight => ImGui.GetTextLineHeight() * 2 + 6;

    private static DataTable<ToolRow> RowTable(ProfitBoard board, string[] columns, MapGather? maps, bool ventures)
    {
        var table = new DataTable<ToolRow>
        {
            Key = r => $"{r.Item}|{r.Name}|{r.Sub}",
            Detail = DrawDetails,
            Tint = r => r.Best ? Theme.Good : null,
        };
        table.Columns.Add(new("Item", row =>
        {
            float lh = ImGui.GetTextLineHeight(), x = 0;
            var pos = ImGui.GetCursorScreenPos();
            if (row.Item != 0 && board.Data?.Icons.TryGetValue(row.Item, out var icon) == true)
            {
                GameIcon.Draw(icon, RowHeight - 2);
                x = RowHeight + 6;
            }
            var name = Widgets.Fit(row.Name, Widgets.CellRight - pos.X - x);
            // The icon and the name open the item in Market Board. The rest of the row still opens its details.
            bool over = false;
            if (row.Item != 0 && MarketBoard.Ready)
            {
                bool Link(string id, Vector2 at, Vector2 size)
                {
                    ImGui.SetCursorScreenPos(at);
                    if (ImGui.InvisibleButton(id, size)) MarketBoard.Open(row.Item);
                    if (!ImGui.IsItemHovered()) return false;
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    Widgets.Tooltip("Open in Market Board: its listings and sale history. Click the rest of the row for details.");
                    return true;
                }
                if (x > 0) over = Link("##mbicon", pos, new Vector2(RowHeight - 2));
                over |= Link("##mbname", pos + new Vector2(x, 1), new Vector2(Math.Max(1, ImGui.CalcTextSize(name).X), lh));
            }
            ImGui.SetCursorScreenPos(pos + new Vector2(x, 1));
            Widgets.Colored(name, over ? Theme.Accent : row.Best ? Theme.Good : Theme.Text);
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
        }) { Weight = 3.6f, SortBy = r => r.Name });

        for (int n = 0; n < columns.Length; n++)
        {
            int i = n;
            table.Columns.Add(new(columns[i], row =>
            {
                if (i >= row.Cells.Length) return;
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (RowHeight - ImGui.GetTextLineHeight()) / 2);
                Widgets.Colored(row.Cells[i].Text, ColorOf(row.Cells[i].Tone));
            }) { SortBy = r => i < r.Cells.Length ? r.Cells[i].Sort : null, Tip = columns[i] });
        }

        if (maps != null)
            table.Columns.Add(new("", row =>
            {
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Math.Max(0, (RowHeight - ImGui.GetFrameHeight()) / 2));
                GatherButton(maps, row.Item, Widgets.ButtonWidth("Gathering…"));
            }) { Fixed = 110 });
        if (ventures)
            table.Columns.Add(new("", row =>
            {
                ulong who = board.Settings(ToolId.Retainers).Retainer;
                if (who == 0 || row.Venture == 0 || row.Score < 0 || board.Retainers().All(r => r.Id != who)) return;
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Math.Max(0, (RowHeight - ImGui.GetFrameHeight()) / 2));
                if (board.Chosen(who) == row.Venture) { Widgets.Pill("IN USE", Theme.Good); return; }
                if (Widgets.SmallButton($"Use this##v{row.Venture}")) board.Choose(who, row.Venture);
                Widgets.Tip("Runs send this retainer on it instead of a Quick Exploration, from the next visit on.");
            }) { Fixed = Widgets.ButtonWidth("Use this", true) / Theme.Scale + 6 });
        return table;
    }

    private static void DrawDetails(ToolRow row)
    {
        ImGui.Indent(18);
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
        if (row.Item != 0 && MarketBoard.Ready)
        {
            if (Widgets.SmallButton("Open in Market Board")) MarketBoard.Open(row.Item);
            ImGui.SameLine();
        }
        if (Widgets.SmallButton("Copy name", ButtonKind.Ghost)) ImGui.SetClipboardText(row.Name[(row.Name.IndexOf("× ", StringComparison.Ordinal) is var c and >= 0 ? c + 2 : 0)..]);
        ImGui.Unindent(18);
        ImGui.Dummy(new Vector2(0, 4));
    }

    private static void OpenMap(Spot s)
    {
        try { Services.GameGui.OpenMapWithMapLink(new MapLinkPayload(s.Territory, s.Map, s.X, s.Y)); }
        catch (Exception ex) { Services.Log.Warning(ex, $"Couldn't open the map for {s.Zone}"); }
    }
}
