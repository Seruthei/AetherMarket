using System;
using System.Collections.Generic;
using System.Linq;

namespace AetherMarket.Profit;

public enum ToolId
{
    Crafting, Gathering, Drops, Retainers, Leves,
    NpcFlips, Coffers, Desynth, Doman, Maps,
    Tomestones, Gemstones, Seals, Scrips, Currencies,
    GatherMaps,                                                              // saved as a number, so new ones go last
    Stacks,
}

/// <summary>Your choices for one tool. Saved in the plugin's settings.</summary>
public sealed class ToolSettings
{
    /// <summary>Crafting class (0-7), or for gathering 0 miner / 1 botanist. -1 = all.</summary>
    public int Job { get; set; } = -1;
    /// <summary>0 = no extra limit.</summary>
    public int MaxLevel { get; set; }
    /// <summary>Everything that exists, instead of only what your levels, rank and gear allow.</summary>
    public bool Everything { get; set; }
    public float MinPerDay { get; set; } = 0.5f;
    public int MinValue { get; set; }
    /// <summary>Crafting: sell as HQ when the recipe can make it.</summary>
    public bool Hq { get; set; } = true;
    /// <summary>Vendor buys: only what nobody has listed. Maps: group by world. Doman: most profit instead of fewest purchases.</summary>
    public bool Alternate { get; set; }
    /// <summary>An ItemGroup, or -1 for all.</summary>
    public int Group { get; set; } = -1;
    public uint Currency { get; set; }
    public ulong Retainer { get; set; }
    public int DomanRate { get; set; } = 200;
    public int DomanBudget { get; set; } = 40000;

    public ToolSettings Copy() => (ToolSettings)MemberwiseClone();
}

/// <summary>A retainer as the venture tool sees it. Stats of 0 = not known yet.</summary>
public sealed record RetainerProfile(ulong Id, string Name, RetainerKind Kind, int Level, int ItemLevel, int Gathering, int Perception);

/// <summary>What the tools need to know about the character.</summary>
/// <param name="NotGathered">Ore, plants and fish you've never gathered yourself: gathering retainers can't fetch those.</param>
/// <param name="Combat">Your highest fighting level.</param>
/// <param name="Places">Regions you can go shopping in, your own first. Selling is always on your home world.</param>
/// <param name="Chosen">Retainer ID → the venture you chose for it (not in here: Quick Exploration).</param>
/// <param name="VentureShare">How much of an item's daily sales your retainers may bring back together (0.5 = half).</param>
/// <param name="GapDays">Warn about an item that went this many days without a sale in the last 30 (0 = don't).</param>
public sealed record PlayerInfo(string World, string DataCenter, int[] CraftLevels, int Miner, int Botanist, int Company, int Rank, List<RetainerProfile> Retainers,
                                HashSet<uint>? NotGathered = null, int Combat = 100, string[]? Places = null, IReadOnlyDictionary<ulong, uint>? Chosen = null, double VentureShare = 1,
                                int GapDays = 7)
{
    public string[] Shops => Places ?? Array.Empty<string>();
}

/// <summary>Best = the top one, Good = the next four, No = the retainer can't go, or it doesn't sell.</summary>
public enum VentureRank { Normal, Best, Good, No }

/// <summary>Every venture one retainer could be sent on, ranked by name as the game's window shows it.</summary>
public sealed class VentureRanking
{
    public readonly Dictionary<string, VentureRank> ByName = new(StringComparer.OrdinalIgnoreCase);
    public string BestName = "";
    public int BestLevel;
    public readonly List<int> GoodLevels = new();

    /// <summary>Null if it isn't one of the ventures. Names the window cut short ("Story-spinner's Headdre…") work too.</summary>
    public VentureRank? Find(string shown)
    {
        if (ByName.TryGetValue(shown, out var r)) return r;
        if (!shown.EndsWith('…') && !shown.EndsWith("...")) return null;
        var start = shown.TrimEnd('…', '.', ' ');
        if (start.Length < 4) return null;
        var fits = ByName.Where(x => x.Key.StartsWith(start, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return fits.Count == 1 ? fits[0].Value : null;
    }
}

public enum Tone { Normal, Muted, Good, Warn }
public sealed record Cell(double Sort, string Text, Tone Tone = Tone.Muted);
public sealed record Tag(string Text, Tone Tone, string Tip);
public sealed record Detail(uint Item, string Text, string Value);

public sealed class ToolRow
{
    public uint Item;
    /// <summary>Retainer tool: the venture that brings it back (RetainerTask row).</summary>
    public uint Venture;
    public string Name = "";
    public string Sub = "";
    /// <summary>The default order, best first.</summary>
    public double Score;
    /// <summary>Worth picking out in green.</summary>
    public bool Best;
    public Cell[] Cells = Array.Empty<Cell>();
    public List<Tag> Tags = new();
    public List<Detail> Details = new();
    public List<Spot> Spots = new();
    /// <summary>What you'd be selling on your own world: their last month of sales is worth a look.</summary>
    public List<(uint Item, bool Hq)> Sells = new();
}

public sealed class ToolResult
{
    public string[] Columns = Array.Empty<string>();
    public List<ToolRow> Rows = new();
    public string Summary = "";
    /// <summary>Left out because a price it needs is missing.</summary>
    public int Unpriced;
}

/// <summary>
/// The money-making calculations. Two steps: Needs() says which items to price, Build() turns prices into rows.
/// No Dalamud dependency and no state, so it can run off the game's thread and be checked outside the game.
/// </summary>
public sealed class ProfitTools
{
    /// <summary>The market takes 5% of a sale, and adds 5% to what a buyer pays.</summary>
    public static long AfterTax(double sale) => (long)(sale * 0.95);
    public static long WithTax(long price) => price + price / 20;
    /// <summary>Selling more than this a day doesn't make something better: nobody lists that many.</summary>
    private const double SpeedCap = 20;
    /// <summary>Returns past these are gil being handed between players (a vendor hat "selling" for 87 million), not a market.</summary>
    private const double MaxFlipReturn = 55555, MaxCraftReturn = 2000;

    public const uint Gemstone = 26807;
    public static readonly uint[] GemstoneVouchers = { 35833, 43961 };
    public static readonly uint[] ScripIds = { 33913, 33914, 41784, 41785 };
    public static readonly uint[] OtherCurrencies = { 25, 27, 10307, 26533, 29, 28063 };

    private readonly ProfitData data;
    private readonly ProfitExtras? extras;
    private readonly ProfitMarket market;

    public ProfitTools(ProfitData data, ProfitExtras? extras, ProfitMarket market)
    {
        this.data = data;
        this.extras = extras;
        this.market = market;
    }

    public static bool UsesExtras(ToolId t) => t is ToolId.Drops or ToolId.Desynth or ToolId.Coffers;

    private static string Gil(double v) => v.ToString("N0");
    private static string Speed(double v) => v <= 0 ? "–" : v >= 10 ? v.ToString("N0") : v.ToString("0.0");
    private static Cell Money(double v, Tone tone = Tone.Muted) => new(v, v == 0 ? "–" : Gil(v), tone);
    private static Cell PerDay(double v) => new(v, Speed(v), v < 1 ? Tone.Warn : Tone.Muted);

    // Tags say what's wrong in words that make sense without the tooltip.
    private const string Slow = "SLOW TO SELL";

    /// <summary>A long stretch without a sale in the last month, for whichever of the things you'd sell has the longest. Goes first: only three tags fit.</summary>
    private void WarnGap(ToolRow row, PlayerInfo me)
    {
        if (me.GapDays <= 0) return;
        var worst = row.Sells.Select(x => (x.Item, Month: market.Month(me.World, x.Item, x.Hq))).Where(x => x.Month != null).OrderByDescending(x => x.Month!.GapDays).FirstOrDefault();
        if (worst.Month is not { } m || m.GapDays < me.GapDays) return;
        int days = (int)m.GapDays;
        row.Tags.Insert(0, new($"{days}-DAY GAP IN SALES", Tone.Warn,
            $"{(worst.Item == row.Item ? "" : data.Name(worst.Item) + ": ")}{m.Sales} sale{(m.Sales == 1 ? "" : "s")} on {me.World} in the last {SaleMonth.Days} days, with {days} days in a row without one. " +
            "Sold/day only counts the last 4 days, so yours may take longer than it looks."));
    }

    private const int FewBuyers = 2, FewAtHighPrice = 5, BulkEach = 10;

    /// <summary>The price comes from the last 4 days. Well above the month's usual means it may fall back.</summary>
    private static bool AboveUsual(SaleMonth month, int sale) => month.Sales >= 5 && sale >= month.Usual * 1.5 && sale - month.Usual >= 1000;

    /// <summary>
    /// Lots sold a day, but to one or two people buying in bulk: it stops when they do. Three to five is normal for materials
    /// (two thirds of the best gathering rows on Omega and Gilgamesh, 2026-12-12), so those only count when the price is up too.
    /// Things bought one or two at a time don't count: few sales and few buyers is then the same thing, and sold/day shows it.
    /// </summary>
    private void WarnBuyers(ToolRow row, PlayerInfo me, uint item, bool hq, int sale = 0)
    {
        if (market.Month(me.World, item, hq) is not { Buyers: > 0 } m || m.Recent < m.Buyers * BulkEach) return;
        if (m.Buyers > (AboveUsual(m, sale) ? FewAtHighPrice : FewBuyers)) return;
        row.Tags.Insert(0, new($"ONLY {m.Buyers} BUYER{(m.Buyers == 1 ? "" : "S")}", Tone.Warn,
            $"{Gil(m.Recent)} sold on {me.World} in the last {SaleMonth.RecentDays} days, but " +
            (m.Buyers == 1 ? "one person bought all of them." : $"only {m.Buyers} people bought them, and one took {Gil(m.Most)}.") +
            " Once they have enough, sold/day can drop fast, so don't stock up on it."));
    }

    /// <summary>The warning about how steadily something sells, for places with room for only one.</summary>
    public static Tag? SalesWarning(ToolRow row) => row.Tags.FirstOrDefault(t => t.Text.EndsWith("GAP IN SALES") || t.Text.StartsWith("ONLY "));

    /// <summary>Warnings about prices that shouldn't be taken at face value.</summary>
    private void Warn(ToolRow row, PlayerInfo me, uint item, bool hq, int min, double avg, double perDay)
    {
        row.Sells.Add((item, hq));
        int sale = Quote.Expected(min, avg);
        WarnBuyers(row, me, item, hq, sale);
        WarnGap(row, me);
        if (market.Month(me.World, item, hq) is { } month && AboveUsual(month, sale))
            row.Tags.Add(new("ABOVE USUAL PRICE", Tone.Warn, $"Priced at {Gil(sale)} from the last 4 days, but over the last 30 it usually went for around {Gil(month.Usual)}. It may drop back."));
        if (min > 0 && avg > 0 && min >= avg * 4 && min - avg >= 20000)
            row.Tags.Add(new("OTHERS ASK TOO MUCH", Tone.Warn, $"Other sellers start at {Gil(min)}, but it really sells for about {Gil(avg)}. The profit here counts on the {Gil(avg)}."));
        else if (min > 0 && avg > 0 && min * 4 <= avg)
            row.Tags.Add(new("SOMEONE'S SELLING CHEAP", Tone.Warn, $"One is up at {Gil(min)}, far below its usual {Gil(avg)}. Expect more once that one sells."));
        if (perDay is > 0 and < 1) row.Tags.Add(new(Slow, Tone.Warn, "Fewer than one sells a day: yours may wait a while."));
    }

    // ------------------------------------------------------------------ which prices are needed

    public IEnumerable<uint> Needs(ToolId tool, ToolSettings s, PlayerInfo me) => tool switch
    {
        ToolId.Crafting => RecipesFor(s, me).SelectMany(r => r.Parts.Select(p => p.Item).Append(r.Result)).Where(data.Marketable.Contains),
        ToolId.Gathering => GatherFor(s, me).Select(g => g.Item),
        ToolId.Drops => extras?.Drops.Keys.Where(data.Marketable.Contains) ?? Enumerable.Empty<uint>(),
        ToolId.Retainers => data.Ventures.Select(v => v.Item),
        ToolId.Leves => LevesFor(s, me).Select(l => l.Item),
        ToolId.NpcFlips => data.Vendors.Keys.Where(data.Marketable.Contains),
        ToolId.Coffers => Coffers().SelectMany(c => c.Pieces.Append(c.Coffer)),
        ToolId.Desynth => DesynthSources().SelectMany(d => d.Results.Append(d.Source)),
        ToolId.Doman => data.VendorBuys.Keys.Where(data.Marketable.Contains),
        ToolId.GatherMaps => data.GatheredMaps.Keys,
        ToolId.Maps => Enumerable.Empty<uint>(),                             // works from individual listings
        ToolId.Stacks => data.Groups.Where(g => g.Value == ItemGroup.Materials && data.Stackable.Contains(g.Key) && data.Marketable.Contains(g.Key)).Select(g => g.Key),
        ToolId.Seals => data.Seals.Select(x => x.Item),
        _ => TradesFor(tool, s).Select(t => t.Trade.Item),
    };

    /// <summary>Tools where something is bought on the market first, so other worlds and regions matter.</summary>
    public static bool Shops(ToolId t) => t is ToolId.Crafting or ToolId.Leves or ToolId.Coffers or ToolId.Desynth or ToolId.Doman or ToolId.Maps;

    /// <summary>Tools whose result is sold on your own world, so how steadily it sells matters.</summary>
    public static bool SellsAtHome(ToolId t) => t is not (ToolId.Leves or ToolId.Doman or ToolId.Maps);

    /// <summary>Tools where your levels, rank or gear decide what you can do.</summary>
    public static bool Limited(ToolId t) => t is ToolId.Crafting or ToolId.Leves or ToolId.Gathering or ToolId.Drops or ToolId.Retainers or ToolId.NpcFlips or ToolId.Seals or ToolId.GatherMaps;

    /// <summary>What to look for in every region, and how many listings of each (enough to fill a recipe).</summary>
    public (IEnumerable<uint> Items, int Each) ToBuy(ToolId tool, ToolSettings s, PlayerInfo me) => tool switch
    {
        ToolId.Crafting => (RecipesFor(s, me).SelectMany(r => r.Parts.Select(p => p.Item)).Where(data.Marketable.Contains), 15),
        ToolId.Leves => (LevesFor(s, me).Select(l => l.Item), 15),
        ToolId.Coffers => (Coffers().Select(c => c.Coffer), 3),
        ToolId.Desynth => (DesynthSources().Select(d => d.Source), 3),
        ToolId.Doman => (data.VendorBuys.Keys.Where(data.Marketable.Contains), 1),
        _ => (Enumerable.Empty<uint>(), 1),
    };

    /// <summary>The highest level to show: your own, unless you want to see everything.</summary>
    private static int Cap(ToolSettings s, int own)
    {
        int most = s.MaxLevel > 0 ? s.MaxLevel : int.MaxValue;
        return s.Everything ? most : Math.Min(most, own);
    }

    private static void NeedsLevel(ToolRow row, int level, int own, string what)
    {
        if (level > own) row.Tags.Insert(0, new($"NEEDS LEVEL {level}", Tone.Warn, $"You can't do this yet: your {what} is level {own}."));
    }

    public ToolResult Build(ToolId tool, ToolSettings s, PlayerInfo me, List<Offer>? offers) => tool switch
    {
        ToolId.Crafting => Crafting(s, me),
        ToolId.Gathering => Gathering(s, me),
        ToolId.Drops => Drops(s, me),
        ToolId.Retainers => Retainers(s, me),
        ToolId.Leves => Leves(s, me),
        ToolId.NpcFlips => NpcFlips(s, me),
        ToolId.Coffers => CofferRows(me),
        ToolId.Desynth => DesynthRows(s, me),
        ToolId.Doman => Doman(s, me, offers),
        ToolId.Maps => Maps(s, me, offers),
        ToolId.Stacks => Stacks(s, me),
        ToolId.GatherMaps => GatherMaps(s, me),
        ToolId.Seals => Seals(s, me),
        _ => Exchange(tool, s, me),
    };

    private ToolRow Row(uint item, double score, string sub = "") => new() { Item = item, Name = data.Name(item), Sub = sub, Score = score };

    // ------------------------------------------------------------------ make & gather

    private IEnumerable<RecipeInfo> RecipesFor(ToolSettings s, PlayerInfo me)
        => data.Recipes.Where(r => r.Job is >= 0 and < 8 && (s.Job < 0 || r.Job == s.Job) && r.Level <= Cap(s, me.CraftLevels[r.Job]));

    /// <summary>Another world has to be this much cheaper to be worth the trip.</summary>
    private const double WorthTravel = 0.9;
    /// <summary>...and, for recipes and leves, save at least this much gil: in your own region, and in another one.</summary>
    private const double TripSaves = 500, FarTripSaves = 3000;

    /// <summary>
    /// The cheapest way to get this many: an ordinary vendor, your own world, or any one world you can travel to that
    /// has enough listed (one cheap listing of 1 doesn't fill a recipe that needs 12). Buyer's tax included, per item.
    /// Null if nobody has it.
    /// </summary>
    private (double Cost, string From, bool Away)? CostOf(uint item, int count, PlayerInfo me, bool smallSavings = false)
    {
        double vendor = data.Vendors.TryGetValue(item, out var v) && !v.Gated ? v.Price : 0;
        (double Cost, string From, bool Away)? near = vendor > 0 ? (vendor, "vendor", false) : null;
        (double Cost, string From, bool Away)? away = null, far = null;
        bool homeSeen = false;
        foreach (var w in market.Stock(me.Shops, item).GroupBy(o => o.World))
        {
            double total = 0, have = 0;
            foreach (var o in w.OrderBy(o => o.Price))
            {
                double take = Math.Min(count - have, o.Quantity);
                total += take * o.Price;
                if ((have += take) >= count) break;
            }
            if (have < count) continue;
            double each = total / count * 1.05;
            if (w.Key == me.World)
            {
                homeSeen = true;
                if (near == null || each < near.Value.Cost) near = (each, me.World, false);
            }
            else if (w.First().Place != me.Shops[0]) { if (far == null || each < far.Value.Cost) far = (each, WhereIs(w.First(), me), true); }
            else if (away == null || each < away.Value.Cost) away = (each, WhereIs(w.First(), me), true);
        }
        // Your world isn't among the region's cheapest listings: its own lowest price stands in.
        if (!homeSeen && market.Get(me.World, item)?.CheapestAny is > 0 and var home && (near == null || home * 1.05 < near.Value.Cost)) near = (home * 1.05, me.World, false);
        return Farther(Farther(near, away, TripSaves), far, FarTripSaves);

        (double Cost, string From, bool Away)? Farther((double Cost, string From, bool Away)? closer, (double Cost, string From, bool Away)? other, double saves)
            => other is { } o && (closer is not { } c || (o.Cost <= c.Cost * WorthTravel && (smallSavings || (c.Cost - o.Cost) * count >= saves))) ? other : closer;
    }

    /// <summary>"Cerberus (Europe)", or just the world inside your own region.</summary>
    private static string WhereIs(Offer o, PlayerInfo me) => me.Shops.Length > 0 && o.Place != me.Shops[0] && o.Place != me.World ? $"{o.World} ({o.Place})" : o.World;

    private static string Where(PlayerInfo me) => me.Shops.Length == 0 ? me.World : string.Join(", ", me.Shops.Select(p => p.Replace('-', ' ')));
    private static string TravelNote(PlayerInfo me, bool smallSavings = false) => $"Searches {Where(me)}; a purchase moves to another world only if it's 10% or more cheaper there" +
        (smallSavings ? "." : $" and the trip saves at least {Gil(TripSaves)} gil{(me.Shops.Length > 1 ? $" ({Gil(FarTripSaves)} across regions)" : "")}.");

    private ToolResult Crafting(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Profit", "Return", "Costs", "Sells for", "Sold/day", "Level" } };
        foreach (var r in RecipesFor(s, me))
        {
            if (market.Get(me.World, r.Result) is not { } q) { res.Unpriced++; continue; }
            bool hq = s.Hq && r.CanHq && q.SaleHq > 0;
            int each = hq ? q.SaleHq : r.CanHq && q.SaleNq > 0 && q.SaleHq > 0 ? Math.Min(q.SaleNq, q.SaleHq) : q.SaleNq;
            double day = hq ? q.DayHq : q.DayNq;
            if (each <= 0 || day < s.MinPerDay) continue;

            double sum = 0;
            bool known = true;
            var parts = new List<Detail>();
            var trips = new HashSet<string>();
            foreach (var (item, count) in r.Parts)
            {
                if (CostOf(item, count, me) is not { } c) { known = false; break; }
                if (c.Away) trips.Add(c.From);
                sum += c.Cost * count;
                parts.Add(new Detail(item, $"{count}× {data.Name(item)}", $"{Gil(c.Cost * count)} ({c.From})"));
            }
            if (!known) { res.Unpriced++; continue; }

            long cost = (long)Math.Ceiling(sum), sale = (long)each * r.Amount, profit = AfterTax(sale) - cost;
            if (profit <= 0 || profit < s.MinValue) continue;
            double pct = profit * 100.0 / Math.Max(1, cost);
            if (pct > MaxCraftReturn) continue;
            var row = Row(r.Result, profit * Math.Min(day / r.Amount, SpeedCap), ProfitData.CraftJobs[r.Job] + (r.Stars > 0 ? " " + new string('*', r.Stars) : "") + (r.Amount > 1 ? $" · makes {r.Amount}" : ""));
            NeedsLevel(row, r.Level, me.CraftLevels[r.Job], ProfitData.CraftJobs[r.Job]);
            if (trips.Count > 0) row.Tags.Add(new(trips.Count == 1 ? "1 OTHER WORLD" : $"{trips.Count} OTHER WORLDS", Tone.Muted, $"Cheapest with materials from {string.Join(", ", trips)}. Click the row for what to buy where."));
            if (hq) row.Tags.Add(new("HQ", Tone.Good, "Priced as high quality. Turn off \"Sell as HQ\" to see normal quality."));
            Warn(row, me, r.Result, hq, hq ? q.MinHq : q.MinNq, hq ? q.AvgHq : q.AvgNq, day);
            if (pct > 500) row.Tags.Add(new("PROFIT LOOKS TOO GOOD", Tone.Warn, $"A {pct:N0}% return is rare. One odd sale can cause it, so look at the sale history yourself before you buy materials."));
            else if (sale > 5_000_000 && day < 1)
            {
                // Says the same as the slow tag and more, so it takes its place.
                row.Tags.RemoveAll(t => t.Text == Slow);
                row.Tags.Add(new("EXPENSIVE AND SLOW", Tone.Warn, "Sells for over 5 million, but less than once a day. Look at the sale history yourself before you buy materials: your gil could be tied up for a while."));
            }
            row.Cells = new[] { Money(profit, Tone.Good), new Cell(pct, $"{pct:N0}%"), Money(cost), Money(sale, Tone.Normal), PerDay(day), new Cell(r.Level, r.Level.ToString()) };
            row.Details = parts;
            res.Rows.Add(row);
        }
        res.Summary = $"Profit if sold on {me.World}, net of the 5% tax. Each material comes from an NPC or the board, whichever is cheaper. {TravelNote(me)} Anything above a 2,000% return is hidden as a data error.";
        return res;
    }

    private IEnumerable<GatherInfo> GatherFor(ToolSettings s, PlayerInfo me)
        => data.Gathering.Where(g => (s.Job < 0 || s.Job == (g.Miner ? 0 : 1)) && g.Level <= Cap(s, g.Miner ? me.Miner : me.Botanist));

    private ToolResult Gathering(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Worth each", "Sold/day", "Cheapest listed", "Level" } };
        foreach (var g in GatherFor(s, me))
        {
            if (Valued(g.Item, g.Miner ? "Miner" : "Botanist", s, me, res, new Cell(g.Level, g.Level.ToString())) is not { } row) continue;
            if (g.Timed) row.Tags.Insert(0, new("TIMED", Tone.Muted, "Only at nodes that appear at set times."));
            NeedsLevel(row, g.Level, g.Miner ? me.Miner : me.Botanist, g.Miner ? "miner" : "botanist");
            row.Spots = g.Spots;
        }
        res.Summary = "Price per item, net of the 5% tax. Quick sellers rank higher.";
        return res;
    }

    private ToolResult GatherMaps(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Worth", "Sold/day", "Cheapest listed", "Level" } };
        int own = Math.Max(me.Miner, me.Botanist);
        foreach (var (map, level) in data.GatheredMaps)
        {
            if (level > Cap(s, own)) continue;
            if (market.Get(me.World, map) is not { } q) { res.Unpriced++; continue; }
            long worth = AfterTax(q.ProvenNq);
            if (worth < s.MinValue || q.DayNq < s.MinPerDay) continue;
            // You only get one per allowance, so what one brings is what counts, as long as it sells within a day or so.
            // The ones you can't gather yet come after all the others.
            var row = Row(map, worth * Math.Min(1, q.DayNq) - (level > own ? 1e12 : 0), "Miner or botanist");
            NeedsLevel(row, level, own, "best gatherer");
            if (q.DayNq <= 0) row.Tags.Add(new("NO RECENT SALES", Tone.Warn, "None sold on your world in the last 4 days."));
            Warn(row, me, row.Item, false, q.MinNq, q.AvgNq, q.DayNq);
            row.Cells = new[] { Money(worth, Tone.Good), PerDay(q.DayNq), Money(q.MinNq), new Cell(level, level.ToString()) };
            res.Rows.Add(row);
        }
        var can = res.Rows.Where(r => r.Score > 0).ToList();
        if (can.MaxBy(r => r.Score) is { } best)
        {
            best.Best = true;
            best.Tags.Insert(0, new("BEST", Tone.Good, "The most gil for this allowance, counting whether it sells within a day."));
            var fastest = can.MaxBy(r => r.Cells[1].Sort)!;
            fastest.Tags.Insert(fastest == best ? 1 : 0, new("SELLS MOST", Tone.Good, "More of these sell a day on your world than of any other map you can gather."));
        }
        res.Summary = $"Price of one map on {me.World}, net of the 5% tax. Every map type shares the same allowance: one every 18 hours.";
        return res;
    }

    private ToolResult Drops(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Worth each", "Sold/day", "Cheapest listed", "Monster level" } };
        foreach (var (item, monsters) in extras?.Drops ?? new())
        {
            if (!data.Marketable.Contains(item)) continue;
            var places = monsters.SelectMany(m => extras!.Monsters.TryGetValue(m, out var l) ? l : new()).OrderBy(p => p.Level).ToList();
            int low = places.Count > 0 ? places[0].Level : 0;
            if (low > Cap(s, me.Combat)) continue;
            var names = monsters.Select(data.MonsterName).Distinct().ToList();
            var row = Valued(item, string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : ""), s, me, res, new Cell(low, low > 0 ? low.ToString() : "?"));
            if (row == null) continue;
            NeedsLevel(row, low, me.Combat, "highest fighting job");
            row.Spots = places.Select(p => data.SpotOnMap($"{data.MonsterName(p.Monster)} (level {p.Level})", p.Map, p.X, p.Y)).OfType<Spot>().ToList();
        }
        res.Summary = "Price per item, net of the 5% tax. Without known drop rates, this can't estimate gil per hour.";
        return res;
    }

    /// <summary>A row for something you get for free: worth its sale price, if it has sold lately.</summary>
    private ToolRow? Valued(uint item, string sub, ToolSettings s, PlayerInfo me, ToolResult res, Cell last)
    {
        if (market.Get(me.World, item) is not { } q) { res.Unpriced++; return null; }
        long worth = AfterTax(q.ProvenNq);
        if (worth <= 0 || worth < s.MinValue || q.DayNq < s.MinPerDay) return null;
        // Going out for something is a stack at a time, so being able to sell a stack a day is what counts.
        var row = Row(item, worth * Math.Min(q.DayNq, 99), sub);
        Warn(row, me, row.Item, false, q.MinNq, q.AvgNq, q.DayNq);
        row.Cells = new[] { Money(worth, Tone.Good), PerDay(q.DayNq), Money(q.MinNq), last };
        res.Rows.Add(row);
        return row;
    }

    // ---- retainers

    /// <summary>How many a venture brings back with this stat. Unknown stats (0) give the smallest amount.</summary>
    public static (int Quantity, int Tier) VentureTier(VentureInfo v, int stat)
    {
        int tier = 0;
        for (int i = 1; i < Math.Min(v.Quantity.Length, v.Threshold.Length); i++)
            if (v.Threshold[i] > 0 && stat >= v.Threshold[i]) tier = i;
        return (v.Quantity[tier], tier);
    }

    /// <summary>
    /// The share of one trip's haul your world buys in a day, after what your other retainers already bring back.
    /// perDay is the part of the daily sales you want to fill (VentureShare), not all of them.
    /// </summary>
    private static double SellsShare(int qty, double perDay, double taken) =>
        Math.Min(1, Math.Max(taken > 0 ? 0 : 0.01, perDay - taken) / qty);

    /// <param name="taken">How many a day your other retainers already bring back of it.</param>
    private ToolRow? Venture(VentureInfo v, RetainerProfile r, PlayerInfo me, ToolResult? res, double taken = 0)
    {
        if (market.Get(me.World, v.Item) is not { } q) { if (res != null) res.Unpriced++; return null; }
        bool combat = r.Kind == RetainerKind.Combat;
        int stat = combat ? r.ItemLevel : r.Perception, gate = combat ? r.ItemLevel : r.Gathering;
        var (qty, tier) = VentureTier(v, stat);
        if (qty <= 0 || q.ProvenNq <= 0) return null;
        bool geared = gate == 0 || gate >= v.Required, gathered = combat || me.NotGathered?.Contains(v.Item) != true, able = geared && gathered;
        long net = AfterTax((double)qty * q.ProvenNq);
        double each = net / (double)Math.Max(1, v.Cost), days = qty / Math.Max(0.01, q.DayNq);

        // The score is gil a venture really turns into: less for what would take more than a day to sell.
        var row = Row(v.Item, able ? each * SellsShare(qty, q.DayNq * me.VentureShare, taken) : -1, $"{qty}× for {v.Cost} venture{(v.Cost == 1 ? "" : "s")} · {v.Minutes} min");
        row.Venture = v.Id;
        if (taken > 0) row.Tags.Add(new("OTHERS BRING THIS", Tone.Warn, $"Your other retainers already bring back {taken:N0} of the {Speed(q.DayNq)} your world buys a day" + (me.VentureShare < 1 ? $" (you want at most {me.VentureShare:P0})." : ".")));
        if (!gathered) row.Tags.Add(new("NOT GATHERED", Tone.Warn, "Retainers can only fetch what you've gathered yourself at least once."));
        if (!geared) row.Tags.Add(new("NEEDS GEAR", Tone.Warn, $"Wants {v.Required} {(combat ? "average item level" : "gathering")}; {r.Name} has {gate}."));
        if (days > 1) row.Tags.Add(new($"{days:0.#} DAYS TO SELL", Tone.Warn, $"{qty} at once is more than your world buys in a day ({Speed(q.DayNq)})."));
        Warn(row, me, row.Item, false, q.MinNq, q.AvgNq, q.DayNq);
        row.Cells = new[] { Money(Math.Round(each), Tone.Good), Money(net), Money(q.ProvenNq, Tone.Normal), PerDay(q.DayNq), new Cell(v.Level, v.Level.ToString()) };
        string unit = combat ? "item level" : "perception";
        for (int i = 0; i < Math.Min(v.Quantity.Length, v.Threshold.Length); i++)
            if (i == 0 || v.Threshold[i] > 0)
                row.Details.Add(new Detail(0, (i == 0 ? "Any gear" : $"{v.Threshold[i]}+ {unit}") + (i == tier ? stat > 0 ? "  ← now" : "  ← assumed" : ""), $"{v.Quantity[i]}× = {Gil(AfterTax((double)v.Quantity[i] * q.ProvenNq))} gil"));
        return row;
    }

    /// <summary>What one trip brings back and earns a venture. Null: the retainer can't go, or it doesn't sell.</summary>
    private (VentureInfo V, int Qty, double Each, double PerDay)? Trip(VentureInfo v, RetainerProfile r, PlayerInfo me)
    {
        if (market.Get(me.World, v.Item) is not { ProvenNq: > 0 } q) return null;
        bool combat = r.Kind == RetainerKind.Combat;
        int gate = combat ? r.ItemLevel : r.Gathering;
        int qty = VentureTier(v, combat ? r.ItemLevel : r.Perception).Quantity;
        if (qty <= 0 || gate > 0 && gate < v.Required || !combat && me.NotGathered?.Contains(v.Item) == true) return null;
        return (v, qty, AfterTax((double)qty * q.ProvenNq) / (double)Math.Max(1, v.Cost), q.DayNq);
    }

    /// <summary>
    /// A venture for every retainer, worked out together: what you chose stays, and the rest share out what sells in a day
    /// (one trip a day each), so they don't all bring back the same slow seller. The best-paying pick goes first, and each
    /// one after it only counts what's still left to sell.
    /// </summary>
    public Dictionary<ulong, (uint Venture, uint Item, int Qty)> ShareOut(PlayerInfo me)
    {
        var plan = new Dictionary<ulong, (uint Venture, uint Item, int Qty)>();
        var taken = new Dictionary<uint, double>();
        void Give(RetainerProfile r, VentureInfo v, int qty)
        {
            plan[r.Id] = (v.Id, v.Item, qty);
            taken[v.Item] = taken.GetValueOrDefault(v.Item) + qty;
        }
        foreach (var r in me.Retainers)
        {
            uint id = me.Chosen?.GetValueOrDefault(r.Id) ?? 0;
            var mine = id == 0 ? null : data.Ventures.FirstOrDefault(v => v.Id == id && v.Kind == r.Kind && v.Level <= r.Level);
            if (mine != null) Give(r, mine, VentureTier(mine, r.Kind == RetainerKind.Combat ? r.ItemLevel : r.Perception).Quantity);
        }

        var open = me.Retainers.Where(r => !plan.ContainsKey(r.Id))
                     .Select(r => (R: r, Trips: data.Ventures.Where(v => v.Kind == r.Kind && v.Level <= r.Level).Select(v => Trip(v, r, me)).OfType<(VentureInfo V, int Qty, double Each, double PerDay)>().ToList())).ToList();
        while (open.Count > 0)
        {
            double best = 0;
            int who = -1;
            (VentureInfo V, int Qty, double Each, double PerDay) pick = default;
            for (int i = 0; i < open.Count; i++)
                foreach (var t in open[i].Trips)
                    if (t.Each * SellsShare(t.Qty, t.PerDay * me.VentureShare,taken.GetValueOrDefault(t.V.Item)) is var worth && worth > best) (best, who, pick) = (worth, i, t);
            if (who < 0) break;                                              // nothing left that sells
            Give(open[who].R, pick.V!, pick.Qty);
            open.RemoveAt(who);
        }
        return plan;
    }

    /// <summary>How many a day the other retainers bring back, per item.</summary>
    private static Dictionary<uint, double> TakenByOthers(Dictionary<ulong, (uint Venture, uint Item, int Qty)> plan, ulong retainer)
        => plan.Where(x => x.Key != retainer).GroupBy(x => x.Value.Item).ToDictionary(g => g.Key, g => (double)g.Sum(x => x.Value.Qty));

    /// <summary>The venture for each retainer (yours if you chose one), with the others' taken into account.</summary>
    public List<(RetainerProfile Retainer, ToolRow? Best)> BestVentures(PlayerInfo me)
    {
        var plan = ShareOut(me);
        return me.Retainers.Select(r => (r, plan.TryGetValue(r.Id, out var p) && data.Ventures.FirstOrDefault(v => v.Id == p.Venture) is { } v
                                            ? Venture(v, r, me, null, TakenByOthers(plan, r.Id).GetValueOrDefault(v.Item)) : null)).ToList();
    }

    /// <summary>The same order as BestVentures, for everything one retainer could be sent on.</summary>
    public VentureRanking RankVentures(RetainerProfile r, PlayerInfo me)
    {
        var res = new VentureRanking();
        var plan = ShareOut(me);
        var taken = TakenByOthers(plan, r.Id);
        uint pick = plan.TryGetValue(r.Id, out var p) ? p.Venture : 0;
        var rows = new List<(string Name, int Level, double Score)>();
        foreach (var v in data.Ventures.Where(v => v.Kind == r.Kind && v.Level <= r.Level))
        {
            if (market.Get(me.World, v.Item) == null) continue;              // price unknown: leave it alone
            double score = Venture(v, r, me, null, taken.GetValueOrDefault(v.Item))?.Score ?? -1;
            rows.Add((data.Name(v.Item), v.Level, v.Id == pick && score >= 0 ? double.MaxValue : score));
        }
        int place = 0;
        foreach (var (name, level, score) in rows.OrderByDescending(x => x.Score))
        {
            var rank = score <= 0 ? VentureRank.No : place == 0 ? VentureRank.Best : place < 5 ? VentureRank.Good : VentureRank.Normal;
            if (!res.ByName.TryAdd(name, rank)) continue;
            place++;
            if (rank == VentureRank.Best) (res.BestName, res.BestLevel) = (name, level);
            else if (rank == VentureRank.Good) res.GoodLevels.Add(level);
        }
        return res;
    }

    private ToolResult Retainers(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Gil per venture", "Whole trip", "Sells for", "Sold/day", "Level" } };
        // A chosen retainer, or (with none) everything a class can fetch up to a level.
        var r = me.Retainers.FirstOrDefault(x => x.Id == s.Retainer) ??
                new RetainerProfile(0, "a retainer", (RetainerKind)Math.Clamp(s.Job, 0, 3), s.MaxLevel > 0 ? s.MaxLevel : 100, 0, 0, 0);
        var plan = r.Id == 0 ? new() : ShareOut(me);
        var taken = TakenByOthers(plan, r.Id);
        foreach (var v in data.Ventures.Where(v => v.Kind == r.Kind && (s.Everything || v.Level <= r.Level)))
        {
            if (Venture(v, r, me, res, taken.GetValueOrDefault(v.Item)) is not { } row || row.Cells[3].Sort < s.MinPerDay || row.Cells[0].Sort < s.MinValue) continue;
            if (row.Score < 0 && !s.Everything) continue;                    // not with this gear, or never gathered
            if (v.Level > r.Level)
            {
                row.Score = -1;
                row.Tags.Insert(0, new($"NEEDS LEVEL {v.Level}", Tone.Warn, $"{r.Name} is level {r.Level}."));
            }
            res.Rows.Add(row);
        }
        // The one picked for this retainer leads its list, so the two never disagree.
        if (plan.TryGetValue(r.Id, out var p) && res.Rows.FirstOrDefault(x => x.Venture == p.Venture && x.Score >= 0) is { } picked)
            picked.Score = res.Rows.Max(x => x.Score) + 1;
        foreach (var best in res.Rows.Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(5)) best.Best = true;
        bool known = r.Kind == RetainerKind.Combat ? r.ItemLevel > 0 : r.Perception > 0;
        res.Summary = (known ? "" : "This retainer's gear isn't known yet, so the lowest amount each venture brings back is used. ") +
                      "Net of the 5% tax. Green marks the top five, weighed by how fast they sell" +
                      (r.Id == 0 ? "." : " and by what your other retainers already bring back (one trip a day each).");
        return res;
    }

    // ---- leves

    private IEnumerable<LeveInfo> LevesFor(ToolSettings s, PlayerInfo me)
        => data.Leves.Where(l => (s.Job < 0 || l.Job == s.Job) && l.Level <= Cap(s, me.CraftLevels[l.Job]));

    private ToolResult Leves(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "EXP per 1k gil", "EXP", "Gil after cost", "Costs", "Level" } };
        foreach (var l in LevesFor(s, me))
        {
            if (CostOf(l.Item, Math.Max(1, l.Count), me) is not { } c) { res.Unpriced++; continue; }
            long cost = (long)Math.Ceiling(c.Cost * Math.Max(1, l.Count)), gil = l.Gil - cost;
            double per = l.Exp / (double)Math.Max(1, cost) * 1000;
            var row = Row(l.Item, per, $"{l.Name} · {ProfitData.CraftJobs[l.Job]} · {l.Place}");
            if (l.Count > 1) row.Name = $"{l.Count}× {row.Name}";
            NeedsLevel(row, l.Level, me.CraftLevels[l.Job], ProfitData.CraftJobs[l.Job]);
            BuyAt(row, c);
            if (l.MultiItem) row.Tags.Add(new("MORE ITEMS", Tone.Warn, "This leve wants other items too, which aren't in the cost."));
            if (l.Repeats > 0) row.Tags.Add(new($"UP TO {l.Repeats + 1} TURN-INS", Tone.Good, "Can be handed in more than once for one allowance. Figures are for one."));
            row.Cells = new[] { new Cell(per, per.ToString("N0"), Tone.Good), new Cell(l.Exp, l.Exp.ToString("N0"), Tone.Normal), new Cell(gil, Gil(gil), gil >= 0 ? Tone.Good : Tone.Muted), Money(cost), new Cell(l.Level, l.Level.ToString()) };
            res.Rows.Add(row);
        }
        res.Summary = $"The cost is buying the turn-in, either quality. {TravelNote(me)} An HQ turn-in pays double gil and EXP.";
        return res;
    }

    private static void BuyAt(ToolRow row, (double Cost, string From, bool Away) c)
    {
        if (c.From == "vendor") row.Tags.Add(new("VENDOR", Tone.Good, "Cheapest from an ordinary vendor."));
        else if (c.Away) row.Tags.Add(new($"BUY ON {c.From.ToUpperInvariant()}", Tone.Good, $"Cheapest on {c.From}, {Gil(Math.Ceiling(c.Cost))} each with tax. Check it's still there before you go."));
    }

    // ------------------------------------------------------------------ buy & resell

    private ToolResult NpcFlips(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Profit each", "Return", "Vendor price", "Sells for", "Sold/day" } };
        foreach (var v in data.Vendors.Values)
        {
            if (!data.Marketable.Contains(v.Item) || (s.Group >= 0 && (int)data.Groups[v.Item] != s.Group) || (v.Gated && !s.Everything)) continue;
            if (market.Get(me.World, v.Item) is not { } q) { res.Unpriced++; continue; }
            bool empty = q.MinNq == 0 && q.MinHq == 0;
            if (s.Alternate && !empty) continue;
            int sale = q.SaleNq;
            long profit = AfterTax(sale) - v.Price;
            if (profit <= 0 || profit < s.MinValue || q.DayNq < s.MinPerDay) continue;
            double pct = profit * 100.0 / v.Price;
            if (pct > MaxFlipReturn) continue;
            var row = Row(v.Item, profit * Math.Min(q.DayNq, SpeedCap), data.Category[v.Item]);
            if (empty) row.Tags.Add(new("NONE LISTED", Tone.Good, "Nobody on your world has one up. The price is the recent average sale."));
            if (v.Gated) row.Tags.Add(new("NEEDS UNLOCKING", Tone.Warn, "Every vendor selling it wants a quest, achievement or reputation first."));
            Warn(row, me, row.Item, false, q.MinNq, q.AvgNq, q.DayNq);
            row.Cells = new[] { Money(profit, Tone.Good), new Cell(pct, $"{pct:N0}%"), Money(v.Price), Money(sale, Tone.Normal), PerDay(q.DayNq) };
            row.Spots = v.Spots;
            res.Rows.Add(row);
        }
        res.Summary = "Bought from an NPC shop with gil, sold on your world. Profit is net of the 5% tax.";
        return res;
    }

    /// <summary>
    /// Coffers that always hold the same things: pieces that all go in different slots (an outfit, or a sword and
    /// shield). Anything with several pieces for one slot is a lucky dip and can't be valued this way.
    /// </summary>
    public List<(uint Coffer, List<uint> Pieces)> Coffers()
    {
        var known = extras?.Containers ?? new();
        var list = new List<(uint, List<uint>)>();
        foreach (var id in known.Keys.Union(data.NamedCoffers.Keys))
        {
            if (!data.Marketable.Contains(id) || data.EquipSlot.ContainsKey(id)) continue;
            var pieces = known.TryGetValue(id, out var k) ? k : data.NamedCoffers[id];
            if (pieces.Count is < 2 or > 6 || pieces.Any(p => !data.EquipSlot.ContainsKey(p) || !data.Marketable.Contains(p))) continue;
            if (pieces.Select(p => data.EquipSlot[p]).Distinct().Count() == pieces.Count) list.Add((id, pieces));
        }
        return list;
    }

    private ToolResult CofferRows(PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Profit", "Costs", "Pieces sell for", "Sealed sells for", "Slowest piece/day" } };
        foreach (var (coffer, pieces) in Coffers())
        {
            if (market.Get(me.World, coffer) is not { } c) { res.Unpriced++; continue; }
            if (CostOf(coffer, 1, me) is not { } buy) continue;              // none to buy
            double sum = 0, slowest = double.MaxValue;
            int blank = 0;
            var details = new List<Detail>();
            foreach (var p in pieces)
            {
                var q = market.Get(me.World, p) ?? Quote.None;
                int dc = market.Get(me.DataCenter, p)?.MinNq ?? 0;
                int min = q.MinNq > 0 && dc > 0 ? Math.Min(q.MinNq, dc) : Math.Max(q.MinNq, dc);
                int sale = Quote.Expected(min, q.AvgNq);
                if (sale <= 0) blank++;
                sum += sale;
                slowest = Math.Min(slowest, q.DayNq);
                details.Add(new Detail(p, data.Name(p), sale > 0 ? $"{Gil(sale)} · {Speed(q.DayNq)}/day" : "no price"));
            }
            long cost = (long)Math.Ceiling(buy.Cost), net = AfterTax(sum), profit = net - cost;
            var row = Row(coffer, profit * Math.Clamp(slowest, 0.1, SpeedCap), $"{pieces.Count} pieces");
            BuyAt(row, buy);
            row.Sells = pieces.Select(p => (p, false)).ToList();
            WarnGap(row, me);
            if (blank > 0) row.Tags.Add(new($"{blank} NOT PRICED", Tone.Warn, "Some pieces have no price anywhere on your data center, so they count as 0."));
            if (slowest < 1) row.Tags.Add(new(Slow, Tone.Warn, "At least one piece sells less than once a day here."));
            row.Cells = new[] { new Cell(profit, Gil(profit), profit > 0 ? Tone.Good : Tone.Muted), Money(cost), Money(net, Tone.Normal), Money(AfterTax(c.SaleNq)), PerDay(slowest) };
            row.Details = details;
            res.Rows.Add(row);
        }
        res.Summary = $"Each piece sold separately on {me.World}, with tax counted on buying the coffer and on selling the pieces. {TravelNote(me)}";
        return res;
    }

    private IEnumerable<(uint Source, List<uint> Results)> DesynthSources()
        => (extras?.Desynth ?? new()).Where(d => data.Marketable.Contains(d.Key))
                                     .Select(d => (d.Key, d.Value.Where(data.Marketable.Contains).ToList())).Where(d => d.Item2.Count > 0);

    private ToolResult DesynthRows(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Best result", "Times the cost", "Costs", "Result sold/day" } };
        foreach (var (source, results) in DesynthSources())
        {
            if (CostOf(source, 1, me, true) is not { } buy) { if (market.Get(me.World, source) == null) res.Unpriced++; continue; }
            long cost = Math.Max(1, (long)Math.Ceiling(buy.Cost));
            var worth = results.Select(r => (Id: r, Q: market.Get(me.World, r) ?? Quote.None)).Select(r => (r.Id, r.Q, Net: AfterTax(r.Q.ProvenNq)))
                               .Where(r => r.Net > 0).OrderByDescending(r => r.Net).ToList();
            if (worth.Count == 0) continue;
            var top = worth[0];
            if (top.Net <= cost || top.Net - cost < s.MinValue || top.Q.DayNq < s.MinPerDay) continue;
            double ratio = top.Net / (double)cost;
            var row = Row(source, (top.Net - cost) * Math.Min(top.Q.DayNq, SpeedCap), $"Best result: {data.Name(top.Id)}");
            BuyAt(row, buy);
            Warn(row, me, top.Id, false, top.Q.MinNq, top.Q.AvgNq, top.Q.DayNq);
            row.Cells = new[] { Money(top.Net, Tone.Good), new Cell(ratio, $"{ratio:0.#}×"), Money(cost), PerDay(top.Q.DayNq) };
            row.Details = worth.Select(w => new Detail(w.Id, data.Name(w.Id), $"{Gil(w.Net)} · {Speed(w.Q.DayNq)}/day")).ToList();
            res.Rows.Add(row);
        }
        res.Summary = "Figures assume the most valuable result, and how often it comes out isn't published. Test a few before buying in bulk. " + TravelNote(me, true);
        return res;
    }

    // ---- Doman Enclave

    /// <summary>Things listed for less than the Enclave pays: the 100 with the most profit each and the 100 with the best return.</summary>
    public List<uint> DomanCandidates(ToolSettings s, PlayerInfo me)
    {
        var all = data.VendorBuys.Where(v => data.Marketable.Contains(v.Key)).Select(v => (Id: v.Key, Pays: v.Value * s.DomanRate / 100.0, Cost: Cheapest(v.Key) * 1.05))
                      .Where(x => x.Cost > 0 && x.Cost < x.Pays).ToList();
        return all.OrderByDescending(x => x.Pays - x.Cost).Take(100).Concat(all.OrderByDescending(x => x.Pays / x.Cost).Take(100)).Select(x => x.Id).Distinct().ToList();

        int Cheapest(uint item)
        {
            int home = market.Get(me.World, item)?.CheapestAny ?? 0, away = market.Stock(me.Shops, item).Select(o => o.Price).DefaultIfEmpty(0).Min();
            return home > 0 && away > 0 ? Math.Min(home, away) : Math.Max(home, away);
        }
    }

    private ToolResult Doman(ToolSettings s, PlayerInfo me, List<Offer>? offers)
    {
        var res = new ToolResult { Columns = new[] { "Profit", "Enclave pays", "Costs", "Return" } };
        if (offers == null) { res.Summary = "Universalis didn't send the listings. Refresh to try again."; return res; }
        var stacks = offers.Where(o => data.VendorBuys.ContainsKey(o.Item)).Select(o => (Offer: o, Pays: (long)data.VendorBuys[o.Item] * o.Quantity * s.DomanRate / 100, Cost: WithTax(o.Total)))
                           .Select(x => (x.Offer, x.Pays, x.Cost, Profit: x.Pays - x.Cost)).Where(x => x.Profit > 0 && x.Pays <= s.DomanBudget).ToList();
        long room = s.DomanBudget, spend = 0, paid = 0;
        int picks = 0;
        var ordered = (s.Alternate ? stacks.OrderByDescending(x => x.Profit / (double)x.Pays) : stacks.OrderByDescending(x => x.Profit)).ThenByDescending(x => x.Profit).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var x = ordered[i];
            bool pick = x.Pays <= room;
            if (pick) { room -= x.Pays; spend += x.Cost; paid += x.Pays; picks++; }
            var row = Row(x.Offer.Item, (pick ? 1e9 : 0) + ordered.Count - i, $"{x.Offer.Quantity}× at {Gil(x.Offer.Price)} each on {WhereIs(x.Offer, me)}");
            row.Best = pick;
            if (pick) row.Tags.Add(new("BUY", Tone.Good, "Part of this week's plan."));
            if (x.Offer.Hq) row.Tags.Add(new("HQ", Tone.Muted, "Counted at the normal-quality price, so it may pay a little more."));
            double pct = x.Profit * 100.0 / Math.Max(1, x.Cost);
            row.Cells = new[] { Money(x.Profit, Tone.Good), Money(x.Pays, Tone.Normal), Money(x.Cost), new Cell(pct, $"{pct:N0}%") };
            res.Rows.Add(row);
        }
        res.Summary = s.DomanBudget <= 0 ? "This week's allowance is used up. It resets on Tuesday." : picks == 0 ? $"Nothing in {Where(me)} is listed for less than the Enclave pays right now."
            : $"This week: {picks} purchase{(picks == 1 ? "" : "s")} for {Gil(spend)} gil, donate for {Gil(paid)} = {Gil(paid - spend)} profit. Uses {Gil(paid)} of {Gil(s.DomanBudget)}.";
        return res;
    }

    // ---- treasure maps

    // ---- stack splitting

    /// <summary>A stack this big or bigger is "bulk"; one this small or smaller is what people buy a few of.</summary>
    public const int BulkStack = 20, SmallStack = 10;
    /// <summary>Sales are looked at over this many days.</summary>
    private const double StackDays = 4;

    /// <summary>Materials that sell at all and have something listed: the ones worth asking Universalis about in detail.</summary>
    public IEnumerable<uint> StackCandidates(ToolSettings s, PlayerInfo me)
        => Needs(ToolId.Stacks, s, me).Where(i => market.Get(me.World, i) is { MinNq: > 0, DayNq: >= 1 });

    /// <summary>
    /// Someone who needs five of something can't buy part of a stack of 99, so small stacks sell for more each.
    /// For every material: the cheapest big stack on your world, against what small stacks have really sold for.
    /// </summary>
    private ToolResult Stacks(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult { Columns = new[] { "Profit / stack", "Return", "Buy at", "Small stacks sell at", "Small sales/day", "Days to clear" } };
        var cutoff = DateTime.Now.AddDays(-StackDays);
        foreach (var item in StackCandidates(s, me))
        {
            if (market.Stacks(me.World, item) is not { } d) { res.Unpriced++; continue; }
            var bulk = d.Listings.Where(l => l.Quantity >= BulkStack).OrderBy(l => l.Price).Cast<(int Price, int Quantity)?>().FirstOrDefault();
            var small = d.Sales.Where(x => x.Quantity <= SmallStack && x.At >= cutoff).ToList();
            if (bulk is not { } b || small.Count < 3) continue;

            // What a small stack goes for: the middle of what they sold at, and never above the cheapest one up now.
            var prices = small.Select(x => x.Price).OrderBy(x => x).ToList();
            int sells = prices[prices.Count / 2];
            if (d.Listings.Where(l => l.Quantity <= SmallStack).Select(l => l.Price).DefaultIfEmpty(0).Min() is > 0 and var up) sells = Math.Min(sells, up - 1);
            int size = small.Select(x => x.Quantity).OrderBy(x => x).ElementAt(small.Count / 2);
            double perDay = small.Count / StackDays, unitsPerDay = small.Sum(x => x.Quantity) / StackDays;

            long cost = WithTax((long)b.Price * b.Quantity), profit = AfterTax((double)sells * b.Quantity) - cost;
            if (profit <= 0 || profit < s.MinValue || perDay < s.MinPerDay) continue;
            double pct = profit * 100.0 / Math.Max(1, cost), days = b.Quantity / Math.Max(0.01, unitsPerDay);
            if (pct > MaxCraftReturn) continue;

            int pieces = (int)Math.Ceiling(b.Quantity / (double)size);
            // Gil a day: only as much of the stack as small buyers take in a day counts.
            var row = Row(item, (double)profit / b.Quantity * Math.Min(b.Quantity, unitsPerDay),
                          $"Buy the stack of {b.Quantity}, relist in {size}s ({pieces} listing{(pieces == 1 ? "" : "s")})");
            row.Sells.Add((item, false));
            WarnBuyers(row, me, item, false);
            WarnGap(row, me);
            if (pieces > 5) row.Tags.Add(new($"{pieces} SLOTS", Tone.Warn, $"Splitting it into {size}s takes {pieces} retainer slots. Bigger pieces use fewer, but sell for less each."));
            if (days > 3) row.Tags.Add(new(Slow, Tone.Warn, $"Small buyers take about {unitsPerDay:0.#} a day, so the whole stack needs around {days:0} days."));
            row.Cells = new[] { Money(profit, Tone.Good), new Cell(pct, $"{pct:N0}%"), Money(b.Price), Money(sells, Tone.Normal), PerDay(perDay), new Cell(days, days >= 10 ? $"{days:N0}" : $"{days:0.#}", days > 3 ? Tone.Warn : Tone.Muted) };
            row.Details.Add(new Detail(item, $"Stack of {b.Quantity} at {Gil(b.Price)} each, with the buyer's 5% tax", Gil(cost)));
            row.Details.Add(new Detail(item, $"{b.Quantity} sold at {Gil(sells)} each, after the 5% market tax", Gil(AfterTax((double)sells * b.Quantity))));
            row.Details.Add(new Detail(item, $"Stacks of {SmallStack} or fewer sold in the last {StackDays:0} days", $"{small.Count} ({small.Sum(x => x.Quantity)} units)"));
            res.Rows.Add(row);
        }
        res.Summary = $"Everything happens on {me.World}, no travel. Stacks of {BulkStack} or more are bought in one go; the resale price comes from real sales of {SmallStack} or fewer " +
                      $"over the last {StackDays:0} days. Cheaper small lots from other sellers will go before yours.";
        return res;
    }

    private ToolResult Maps(ToolSettings s, PlayerInfo me, List<Offer>? offers)
    {
        var res = new ToolResult();
        if (offers == null) { res.Summary = "Universalis didn't send the listings. Refresh to try again."; return res; }
        var cheapest = offers.Where(o => o.World.Length > 0).GroupBy(o => (o.Item, o.World)).Select(g => g.MinBy(o => o.Price)!).GroupBy(o => o.Item)
                             .ToDictionary(g => g.Key, g => g.OrderBy(o => o.Price).ToList());
        // A world far under the rest usually means a stale or mistaken listing.
        bool Odd(List<Offer> worlds, Offer o) => worlds.Count >= 3 && o.Price < worlds[worlds.Count / 2].Price * 0.2;

        if (!s.Alternate)
        {
            res.Columns = new[] { "Cheapest", "On your world", "You save" };
            foreach (var (map, worlds) in cheapest)
            {
                var best = worlds.FirstOrDefault(o => !Odd(worlds, o)) ?? worlds[0];
                int home = worlds.FirstOrDefault(o => o.World == me.World)?.Price ?? 0, save = home > 0 ? home - best.Price : 0;
                var row = Row(map, map, $"{WhereIs(best, me)}{(best.Quantity > 1 ? $" · {best.Quantity} at that price" : "")}");
                row.Cells = new[] { Money(best.Price, Tone.Good), Money(home), Money(save, save > 0 ? Tone.Good : Tone.Muted) };
                row.Details = worlds.Select(o => new Detail(0, WhereIs(o, me) + (Odd(worlds, o) ? "  (looks like a mistake or an old listing)" : ""), Gil(o.Price))).ToList();
                res.Rows.Add(row);
            }
        }
        else
        {
            res.Columns = new[] { "Maps cheapest here", "Maps listed" };
            foreach (var g in cheapest.SelectMany(c => c.Value.Select(o => (Offer: o, Best: (c.Value.FirstOrDefault(x => !Odd(c.Value, x)) ?? c.Value[0]) == o))).GroupBy(x => x.Offer.World))
            {
                int best = g.Count(x => x.Best);
                res.Rows.Add(new ToolRow
                {
                    Name = g.Key, Sub = g.Key == me.World ? "Your world" : g.First().Offer.Place.Replace('-', ' '), Score = best * 1000 + g.Count(), Best = best > 0,
                    Cells = new[] { new Cell(best, best.ToString(), best > 0 ? Tone.Good : Tone.Muted), new Cell(g.Count(), g.Count().ToString()) },
                    Details = g.OrderByDescending(x => x.Offer.Item).Select(x => new Detail(x.Offer.Item, data.Name(x.Offer.Item) + (x.Best ? "  ← cheapest" : ""), Gil(x.Offer.Price))).ToList(),
                });
            }
        }
        res.Summary = $"Lowest price for every timeworn map on each world in {Where(me)}, not counting the buyer's 5% tax.";
        return res;
    }

    // ------------------------------------------------------------------ spend currency

    public uint[] CurrenciesOf(ToolId tool) => tool switch
    {
        ToolId.Tomestones => data.Tomestones.Where(t => data.Trades.Any(x => x.Currency == t)).ToArray(),
        ToolId.Gemstones => new[] { Gemstone },
        ToolId.Scrips => ScripIds,
        ToolId.Currencies => OtherCurrencies,
        _ => Array.Empty<uint>(),
    };

    public uint ChosenCurrency(ToolId tool, ToolSettings s)
    {
        var all = CurrenciesOf(tool);
        return all.Length == 0 ? 0 : all.Contains(s.Currency) ? s.Currency : all[0];
    }

    private IEnumerable<(TradeInfo Trade, int Cost)> TradesFor(ToolId tool, ToolSettings s)
    {
        uint c = ChosenCurrency(tool, s);
        foreach (var t in data.Trades)
            if (t.Currency == c) yield return (t, t.Cost);
            else if (tool == ToolId.Gemstones && GemstoneVouchers.Contains(t.Currency)) yield return (t, t.Cost * 100); // a voucher costs 100 gemstones
    }

    private ToolResult Exchange(ToolId tool, ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult();
        foreach (var (t, cost) in TradesFor(tool, s))
        {
            var row = Trade(t.Item, t.Count, cost, s, me, res);
            if (row == null) continue;
            if (t.Also.Length > 0) row.Tags.Add(new("AND MORE", Tone.Warn, $"Also costs {t.Also}, which isn't counted."));
            if (GemstoneVouchers.Contains(t.Currency)) row.Tags.Add(new("VOUCHERS", Tone.Muted, $"Bought with {t.Cost} {data.Name(t.Currency)}, which cost 100 gemstones each."));
            row.Spots = t.Spots;
        }
        Finish(res, data.Name(ChosenCurrency(tool, s)));
        return res;
    }

    private ToolResult Seals(ToolSettings s, PlayerInfo me)
    {
        var res = new ToolResult();
        var names = new[] { "", "Maelstrom", "Twin Adder", "Immortal Flames" };
        foreach (var x in data.Seals)
        {
            bool can = me.Company == 0 || (x.Companies.Contains(me.Company) && x.Rank <= me.Rank);
            if (!can && !s.Everything) continue;
            var row = Trade(x.Item, 1, x.Cost, s, me, res);
            if (row != null && !can)
            {
                row.Score = 0;                                               // never among the best picks
                if (x.Companies.Contains(me.Company)) row.Tags.Insert(0, new("NEEDS HIGHER RANK", Tone.Warn, $"Sold from company rank {x.Rank}; yours is {me.Rank}."));
            }
            if (row != null && x.Companies.Count == 1) row.Tags.Add(new($"{names[x.Companies.First()].ToUpperInvariant()} ONLY", Tone.Muted, "The other companies don't sell this."));
        }
        Finish(res, "seal");
        if (me.Company > 0 && !s.Everything) res.Summary += " Only what your company sells at your rank.";
        return res;
    }

    private ToolRow? Trade(uint item, int count, int cost, ToolSettings s, PlayerInfo me, ToolResult res)
    {
        if (market.Get(me.World, item) is not { } q) { res.Unpriced++; return null; }
        // Something that never sells isn't worth anything yet: kept, but at the bottom.
        double day = q.DayNq > 0 ? q.DayNq : q.DayHq;
        int sale = q.DayNq > 0 || q.SaleNq > 0 ? q.SaleNq : q.SaleHq;
        if (day < s.MinPerDay && s.MinPerDay > 0) return null;
        double per = sale * (double)count * 0.95 / cost;
        var row = Row(item, day > 0 ? per * Math.Min(1, day) : 0, data.Category[item]);
        if (count > 1) row.Name = $"{count}× {row.Name}";
        if (q.DayNq <= 0 && q.DayHq > 0) Warn(row, me, item, true, q.MinHq, q.AvgHq, q.DayHq);   // sells as high quality only
        else Warn(row, me, item, false, q.MinNq, q.AvgNq, q.DayNq);
        if (day <= 0) row.Tags.Add(new("NO RECENT SALES", Tone.Warn, "None sold on your world in the last 4 days."));
        row.Cells = new[] { new Cell(per, per >= 100 ? per.ToString("N0") : per.ToString("0.0#"), Tone.Good), new Cell(cost, cost.ToString("N0")), Money(sale, Tone.Normal), PerDay(day) };
        res.Rows.Add(row);
        return row;
    }

    private static void Finish(ToolResult res, string currency)
    {
        res.Columns = new[] { "Gil for each", "Costs", "Sells for", "Sold/day" };
        foreach (var best in res.Rows.Where(r => r.Score > 0).OrderByDescending(r => r.Score).Take(3)) best.Best = true;
        res.Summary = $"Gil per {currency}, net of the 5% tax. Green marks the top three that actually sell.";
    }
}
