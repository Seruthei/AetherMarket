using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Configuration;

namespace AetherMarket;

public enum GuardAction
{
    /// <summary>Leave the price alone and flag the item.</summary>
    HoldAndFlag,
    /// <summary>Drop as far as the guards allow, and flag the item.</summary>
    DropToLimitAndFlag,
}

public enum ItemRuleKind
{
    /// <summary>Old permanent "no guards" rule. No longer created; migrated to a one-time Approval on load.</summary>
    Trust,
    /// <summary>Leave this item's listings alone entirely.</summary>
    Ignore,
}

[Serializable]
public class ItemRule
{
    public uint ItemId { get; set; }
    public bool IsHq { get; set; }
    public string Name { get; set; } = "";
    public ItemRuleKind Kind { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
    /// <summary>An ignore made for a price war: the item is still checked once every so often (NextCheck), and the
    /// rule goes away by itself when the item is no longer listed.</summary>
    public bool PriceWar { get; set; }
    public DateTime? NextCheck { get; set; }

    /// <summary>Leave the item's price alone right now.</summary>
    public bool Holds(DateTime now) => Kind == ItemRuleKind.Ignore && (!PriceWar || NextCheck is not { } t || now < t);
}

[Serializable]
public class OpenFlag
{
    public uint ItemId { get; set; }
    public bool IsHq { get; set; }
    public string Name { get; set; } = "";
    public string Retainer { get; set; } = "";
    public int CurrentPrice { get; set; }
    public int WantedPrice { get; set; }
    public int Lowest { get; set; }
    public string Reason { get; set; } = "";
    public DateTime LastSeen { get; set; } = DateTime.Now;
    public int TimesSeen { get; set; } = 1;
    /// <summary>Raised from market data (Universalis or a board you opened), not yet by a check in game. Cleared
    /// by itself if newer data no longer trips a guard; a check in game takes it over.</summary>
    public bool FromMarketData { get; set; }
}

[Serializable]
public class SavedVenture
{
    /// <summary>0 = no venture assigned.</summary>
    public uint VentureId { get; set; }
    /// <summary>Unix seconds when it finishes.</summary>
    public uint Complete { get; set; }
    /// <summary>Order on the bell list.</summary>
    public int Order { get; set; }

    public bool Idle => VentureId == 0;
    public bool Ready => VentureId != 0 && Complete <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public TimeSpan Left => VentureId == 0 ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Math.Max(0, Complete - DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
}

/// <summary>
/// A one-time OK for a flagged drop: the next check of this item may go as low as Price
/// even though a guard trips. Used up on that check, whatever happens.
/// </summary>
[Serializable]
public class Approval
{
    public uint ItemId { get; set; }
    public bool IsHq { get; set; }
    public string Name { get; set; } = "";
    public string Retainer { get; set; } = "";
    /// <summary>Lowest price you agreed to. If the market fell further since, it flags again.</summary>
    public int Price { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
}

/// <summary>
/// One specific competing listing to leave out of the price math. It matches on seller + price + quality,
/// so if that seller changes their price (or someone else lists), it counts again.
/// </summary>
[Serializable]
public class IgnoredOffer
{
    public ulong RetainerId { get; set; }
    public string RetainerName { get; set; } = "";
    public int Price { get; set; }
    public bool IsHq { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;

    /// <summary>
    /// Same seller + price + quality. The seller matches by game retainer ID, or by name when
    /// one side has no real ID (Universalis data only has names).
    /// </summary>
    public bool Matches(SeenOffer o) =>
        o.Price == Price && o.IsHq == IsHq &&
        ((RetainerId != 0 && o.RetainerId == RetainerId) ||
         (RetainerName.Length > 0 && string.Equals(o.RetainerName, RetainerName, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>Where a run goes when it starts away from a summoning bell.</summary>
public enum BellChoice
{
    /// <summary>A bell within 50 yalms, otherwise your inn room, otherwise a city.</summary>
    Nearest,
    /// <summary>Always the bell in your inn room.</summary>
    Inn,
    /// <summary>The bell you saved; runs teleport and walk there.</summary>
    Picked,
}

[Serializable]
public class SavedBell
{
    public uint Territory { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public string Place { get; set; } = "";
    public string World { get; set; } = "";
}

[Serializable]
public partial class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // ---- Price ----
    public int UndercutAmount { get; set; } = 1;
    /// <summary>HQ listings only compare against HQ sellers, NQ against NQ.</summary>
    public bool MatchQuality { get; set; } = true;
    /// <summary>When you're already the cheapest, raise to just under the next seller that counts.</summary>
    public bool RaiseWhenCheapest { get; set; } = true;
    /// <summary>A raise bigger than this % is flagged for approval. 0 = no limit.</summary>
    public int RaiseLimitPercent { get; set; } = 100;

    // ---- Guards ----
    public bool GuardsEnabled { get; set; } = true;
    /// <summary>Never go below this % of the reference (median recent sale) price.</summary>
    public int FloorPercent { get; set; } = 50;
    /// <summary>Skip a cheapest listing that is more than this % below the next one.</summary>
    public int BaitPercent { get; set; } = 40;
    /// <summary>Never drop more than this % from your current price in one pass.</summary>
    public int StepLimitPercent { get; set; } = 5;
    /// <summary>How many recent sales are needed before the floor is trusted.</summary>
    public int MinHistoryForFloor { get; set; } = 3;
    public GuardAction OnGuardTrip { get; set; } = GuardAction.HoldAndFlag;
    /// <summary>Cheap-item rule: listings priced under CheapRuleUnder skip the step limit and floor, and only flag
    /// if the undercut would take them below CheapRuleMinPercent of their current price.</summary>
    public bool CheapRuleEnabled { get; set; } = false;
    public int CheapRuleUnder { get; set; } = 10_000;
    public int CheapRuleMinPercent { get; set; } = 75;
    /// <summary>An item paused for a price war is checked once every this many hours.</summary>
    public int PriceWarHours { get; set; } = 4;

    // ---- Run ----
    public int MaxRepricesPerRun { get; set; } = 200;
    public bool PrintFlagsToChat { get; set; } = true;

    // ---- Speed ----
    /// <summary>Pause after each UI click, in ms. Lower is faster.</summary>
    public int ActionDelayMs { get; set; } = 60;
    /// <summary>Minimum gap between Compare Prices requests, in ms.</summary>
    public int MarketRequestGapMs { get; set; } = 900;
    /// <summary>Just above the gap the server last throttled at (found by runs, not a setting): where the next run starts.</summary>
    public int LearnedGapMs { get; set; }
    /// <summary>
    /// A full run doesn't ask the server again about an item whose listings were seen this recently (by a run, by you
    /// on a market board, or by Universalis) and showed you as the cheapest. 0 = always ask.
    /// </summary>
    public int SkipFreshMinutes { get; set; } = 15;
    /// <summary>
    /// How many price checks in a row must come back empty before believing nobody else sells an item. 1 is quickest;
    /// more guards against a throttled server sending an empty page that only looks like "no sellers".
    /// </summary>
    public int EmptyChecks { get; set; } = 2;
    /// <summary>
    /// A new listing whose only competition is priced far too high (above the usual price plus the raise limit) goes up
    /// at this % over the highest recent sale.
    /// </summary>
    public int OverTopSalePercent { get; set; } = 25;
    /// <summary>How long to wait for more listing pages after the first arrives.</summary>
    public int ListingSettleMs { get; set; } = 250;
    public int StepTimeoutMs { get; set; } = 5000;

    // ---- Text matching (English client defaults) ----
    public string SellMenuText { get; set; } = "on the market";
    public string QuitMenuText { get; set; } = "Quit";
    public string VentureReportText { get; set; } = "View venture report";
    public string AssignVentureText { get; set; } = "Assign venture";
    public string QuickVentureText { get; set; } = "Quick Exploration";

    // ---- Ventures ----
    /// <summary>Full runs also collect finished ventures and send retainers out again.</summary>
    public bool VenturesDuringRuns { get; set; } = true;
    /// <summary>Retainer ID → the venture runs send it on (RetainerTask row). Not in here: Quick Exploration.</summary>
    public Dictionary<ulong, uint> RetainerVentures { get; set; } = new();
    /// <summary>Venture suggestions fill at most this % of an item's daily sales: other people sell it too.</summary>
    public int VentureSharePercent { get; set; } = 50;
    /// <summary>Make gil warns about items that went this many days without a sale in the last 30. 0 = off.</summary>
    public int SaleGapDays { get; set; } = 7;
    /// <summary>Send retainers with no venture at all on a Quick Exploration too (not just finished ones).</summary>
    public bool AssignIdleRetainers { get; set; } = true;
    /// <summary>Color the game's Ventures window by what makes the open retainer the most gil.</summary>
    public bool ColorVentures { get; set; } = true;

    // ---- Sale history ----
    /// <summary>
    /// Full runs also open each retainer's Sale History and record its sales, to catch sales the chat message,
    /// Universalis and gone listings missed.
    /// </summary>
    public bool CheckSaleHistory { get; set; } = true;
    public string SaleHistoryMenuText { get; set; } = "sale history";
    public string SaleHistoryBuyerHeader { get; set; } = "Buyer";
    public string SaleHistoryDateHeader { get; set; } = "Date/Time";
    /// <summary>Take all of each retainer's gil right after reading its sale history.</summary>
    public bool WithdrawGilWithHistory { get; set; } = true;
    public string WithdrawGilMenuText { get; set; } = "withdraw gil";

    // ---- Window ----
    public bool OpenOnBell { get; set; } = true;
    /// <summary>Close the window when you walk away from the summoning bell (not during a run).</summary>
    public bool CloseOnBellLeave { get; set; } = true;
    /// <summary>Show "Sold / pulled" rows on the Listings page (hidden by default).</summary>
    public bool ShowSoldRows { get; set; } = false;

    // ---- Manual selling (what Marketbuddy did; never active during a run) ----
    /// <summary>Open Compare Prices by itself when you open a price window by hand.</summary>
    public bool AutoComparePrices { get; set; } = true;
    /// <summary>Holding SHIFT when the price window opens skips the automatic Compare Prices.</summary>
    public bool ShiftSkipsCompare { get; set; } = false;
    /// <summary>Holding CTRL when the price window opens pastes a price from the clipboard and confirms it.</summary>
    public bool CtrlPastesPrice { get; set; } = true;
    /// <summary>Clicking a price in the Compare Prices list sets yours to that price minus the undercut.</summary>
    public bool ClickPriceToUndercut { get; set; } = true;
    /// <summary>...and closes the list and confirms the new price.</summary>
    public bool ClickPriceConfirms { get; set; } = true;
    /// <summary>Round the clicked price down to a multiple of this after undercutting. 0/1 = off.</summary>
    public int RoundToMultiple { get; set; } = 0;
    /// <summary>When a price is set by click or paste, cap the quantity at MaxStackSize.</summary>
    public bool LimitStackSize { get; set; } = true;
    public int MaxStackSize { get; set; } = 99;
    /// <summary>Show the stack-size / undercut controls on the retainer sell list.</summary>
    public bool ShowSellListOverlay { get; set; } = true;
    // ---- Errands (GC seals purchases on other worlds, listing a gathered map) ----
    /// <summary>GC purchases: do everything except the purchase itself, and say what would have been bought.</summary>
    public bool GcDryRun { get; set; } = false;
    /// <summary>Never spend more than this on one GC purchase (price × quantity + tax).</summary>
    public int TripMaxSpend { get; set; } = 10_000;
    /// <summary>Most gil one trip through the GC seals queue spends in all (0 = no limit).</summary>
    public int TripBudget { get; set; } = 50_000;
    /// <summary>Still buy if the listing went up by at most this % (0 = only at the queued price or cheaper).</summary>
    public int TripTolerancePct { get; set; } = 0;
    /// <summary>After buying on another world, travel home again.</summary>
    public bool TripReturnHome { get; set; } = true;
    /// <summary>City whose aetheryte world travel starts from (index into Errands.Gateways; 0 = Lifestream's own setting).</summary>
    public int TripGateway { get; set; } = 0;
    /// <summary>Europe and Oceania: Make gil looks for cheaper things there too.</summary>
    public bool FarRegions { get; set; } = true;
    /// <summary>After Gather &amp; Chill gets a map: go to a summoning bell and put it up for sale.</summary>
    public bool MapListAfter { get; set; } = true;
    /// <summary>
    /// With something to do while AetherDuty is running: pause it between two duties, do it, and start it again.
    /// Off: wait until you've stopped it.
    /// </summary>
    public bool PauseDuties { get; set; } = true;

    // ---- Summoning bell ----
    public BellChoice BellChoice { get; set; } = BellChoice.Nearest;
    /// <summary>City to teleport to when no bell is near and the inn room can't be reached (index into Errands.HomeCities).</summary>
    public int BellCity { get; set; } = 1;
    /// <summary>The bell saved with "Save this bell".</summary>
    public SavedBell? PickedBell { get; set; }
    /// <summary>Retainer ID → the character it belongs to (for the Listings and Sales pages across characters).</summary>
    public Dictionary<ulong, string> RetainerOwners { get; set; } = new();

    public float SellListOverlayX { get; set; } = 77;
    public float SellListOverlayY { get; set; } = 10;

    // ---- Undercut alerts ----
    /// <summary>Show "N undercuts" in the server info bar.</summary>
    public bool ShowUndercutsInBar { get; set; } = true;
    /// <summary>Show the undercut panel next to the summoning bell's retainer list.</summary>
    public bool ShowBellPanel { get; set; } = true;
    /// <summary>Use market board pages you open yourself to spot undercuts between runs.</summary>
    public bool WatchMarketViews { get; set; } = true;
    /// <summary>Check Universalis in the background for listings on the items you sell.</summary>
    public bool UseUniversalis { get; set; } = true;
    /// <summary>Minutes between Universalis checks.</summary>
    public int UniversalisMinutes { get; set; } = 5;
    /// <summary>Item keys ("itemId:hq") whose undercuts you never want to hear about.</summary>
    public HashSet<string> MutedUndercuts { get; set; } = new();
    /// <summary>Retainer ID → last known venture (so the countdown works away from the bell and after relogging).</summary>
    public Dictionary<ulong, SavedVenture> Ventures { get; set; } = new();
    /// <summary>Retainer ID → name, so saved listings can be shown without the bell open.</summary>
    public Dictionary<ulong, string> RetainerNames { get; set; } = new();
    /// <summary>Your own note per retainer (e.g. "Ingots/Ore/Stone"), shown beside its name at the bell.</summary>
    public Dictionary<ulong, string> RetainerNotes { get; set; } = new();

    // ---- Make gil ----
    public Profit.ToolId ProfitTool { get; set; } = Profit.ToolId.Retainers;
    public Dictionary<Profit.ToolId, Profit.ToolSettings> ProfitSettings { get; set; } = new();
    /// <summary>Retainer ID → class, level and gear stats, for venture amounts away from the bell.</summary>
    public Dictionary<ulong, SavedRetainerStats> RetainerStats { get; set; } = new();

    // ---- GC seals (cheap gear to turn in at Expert Delivery) ----
    /// <summary>Only show deals worth at least this many seals per gil.</summary>
    public float GcMinSealsPerGil { get; set; } = 5f;
    /// <summary>Only look for gear that turns in for at least this many seals each (0 = any).</summary>
    public int GcMinSeals { get; set; } = 200;
    /// <summary>Only show listings at or under this price each (0 = no limit).</summary>
    public int GcMaxPrice { get; set; } = 10_000;
    /// <summary>Group the deals by world (best stops first) instead of one list by seals per gil.</summary>
    public bool GcGroupByWorld { get; set; } = true;
    /// <summary>Re-check prices this often while the page is open (minutes).</summary>
    public int GcRefreshMinutes { get; set; } = 10;
    /// <summary>The GC purchase queue (kept across reloads, so a queue survives a restart).</summary>
    public List<GcOrder> GcOrders { get; set; } = new();
    /// <summary>The queue waits instead of setting off on its own.</summary>
    public bool GcPaused { get; set; } = false;
    public bool ShowRetainerNotes { get; set; } = true;

    // ---- Staleness (fresh, or STALE at 45% opacity) ----
    /// <summary>A listing whose market hasn't been re-checked in this many hours is stale.</summary>
    public double StaleAfterHours { get; set; } = 6;

    /// <summary>Text the game shows when it throttles Compare Prices (the English client's wording).</summary>
    public string ThrottleText { get; set; } = "Please wait and try your search again";
    /// <summary>The item context menu entry that lists an item from your bags (with a sell list open).</summary>
    public string PutUpForSaleText { get; set; } = "Put Up for Sale";
    /// <summary>The sell list's context menu entry that takes a listing down into your bags.</summary>
    public string ReturnToInventoryText { get; set; } = "Return Items to Inventory";
    /// <summary>The sell list's context menu entry that opens a listing's price window.</summary>
    public string AdjustPriceText { get; set; } = "Adjust Price";

    // ---- State ----
    /// <summary>Last known listings per retainer ID, in listing order.</summary>
    public Dictionary<ulong, List<SavedListing>> Listings { get; set; } = new();
    /// <summary>Key: "itemId:hq".</summary>
    public Dictionary<string, ItemRule> Rules { get; set; } = new();
    public Dictionary<string, OpenFlag> Flags { get; set; } = new();
    /// <summary>Key: "itemId:hq" of your listing. Specific competitor listings to skip when pricing it.</summary>
    public Dictionary<string, List<IgnoredOffer>> IgnoredOffers { get; set; } = new();
    /// <summary>Key: "itemId:hq". One-time approvals waiting for the item's next check.</summary>
    public Dictionary<string, Approval> Approvals { get; set; } = new();
    /// <summary>Key: "itemId:hq". Items you've confirmed nobody else sells: when the market check comes back
    /// empty for these, the listing is kept as "no competition" instead of showing an error.</summary>
    public HashSet<string> NoOtherSellers { get; set; } = new();

    /// <summary>The item's price is being left alone right now (a plain ignore, or a price-war pause that isn't due).</summary>
    public bool Holding(string key) => Rules.TryGetValue(key, out var r) && r.Holds(DateTime.Now);

    /// <summary>Pauses an item for a price war: left alone, checked once every PriceWarHours, until it sells.</summary>
    public void PausePriceWar(uint itemId, bool hq, string name, DateTime now)
    {
        var key = Key(itemId, hq);
        Rules[key] = new ItemRule { ItemId = itemId, IsHq = hq, Name = name, Kind = ItemRuleKind.Ignore, Added = now,
                                    PriceWar = true, NextCheck = now.AddHours(Math.Max(1, PriceWarHours)) };
        Flags.Remove(key);
        Approvals.Remove(key);
    }

    /// <summary>A paused item just had its turn: the next one is PriceWarHours from now.</summary>
    public void PriceWarChecked(ItemRule rule, DateTime now) => rule.NextCheck = now.AddHours(Math.Max(1, PriceWarHours));

    /// <summary>Lifts price-war pauses on items no retainer lists any more (sold or taken down). Returns how many.</summary>
    public int DropSoldPriceWars()
    {
        var listed = Listings.Values.SelectMany(l => l).Select(l => Key(l.ItemId, l.IsHq)).ToHashSet();
        var done = Rules.Where(r => r.Value.PriceWar && !listed.Contains(r.Key)).Select(r => r.Key).ToList();
        foreach (var key in done) Rules.Remove(key);
        return done.Count;
    }

    /// <summary>Set once the spending limits have been lowered to the new 10,000 gil defaults.</summary>
    public bool LowSpendDefaults { get; set; }

    /// <summary>Brings the spending limits down to 10,000 gil once (they started out far higher). True if anything changed.</summary>
    public bool LowerSpendLimits()
    {
        if (LowSpendDefaults) return false;
        LowSpendDefaults = true;
        if (TripMaxSpend > 10_000) TripMaxSpend = 10_000;
        if (GcMaxPrice is <= 0 or > 10_000) GcMaxPrice = 10_000;
        return true;
    }

    /// <summary>Turns old permanent Trust rules into one-time approvals. Returns how many were changed.</summary>
    public int MigrateTrustRules()
    {
        var trust = Rules.Where(r => r.Value.Kind == ItemRuleKind.Trust).ToList();
        foreach (var (key, r) in trust)
        {
            Rules.Remove(key);
            int price = Flags.TryGetValue(key, out var f) ? f.WantedPrice : 1;
            Approvals[key] = new Approval { ItemId = r.ItemId, IsHq = r.IsHq, Name = r.Name, Price = price, Retainer = f?.Retainer ?? "" };
        }
        return trust.Count;
    }

    /// <summary>Fixes item names saved with the price window's line breaks. Returns true if anything changed.</summary>
    public bool CleanNames()
    {
        bool changed = false;
        string Fix(string n)
        {
            var c = ItemLookup.Clean(n);
            if (c != n) changed = true;
            return c;
        }
        foreach (var list in Listings.Values) foreach (var l in list) l.Name = Fix(l.Name);
        foreach (var f in Flags.Values) f.Name = Fix(f.Name);
        foreach (var a in Approvals.Values) a.Name = Fix(a.Name);
        foreach (var r in Rules.Values) r.Name = Fix(r.Name);
        return changed;
    }

    public void Approve(OpenFlag f) => Approve(f.ItemId, f.IsHq, f.Name, f.Retainer, f.WantedPrice);

    public void Approve(uint itemId, bool hq, string name, string retainer, int price)
    {
        var a = new Approval { ItemId = itemId, IsHq = hq, Name = name, Retainer = retainer, Price = price };
        Approvals[Key(itemId, hq)] = a;
        Save();
        Approved?.Invoke(a);
    }

    /// <summary>Raised after an approval is given (a running run queues a re-check of that item).</summary>
    public event Action<Approval>? Approved;

    // ---- History ----
    public int HistoryRunsToKeep { get; set; } = 100;

    public static string Key(uint itemId, bool hq) => $"{itemId}:{(hq ? 1 : 0)}";

    /// <summary>Items where HQ and NQ compete with each other (e.g. cosmetics), whatever Match quality says.</summary>
    public HashSet<uint> AnyQualityItems { get; set; } = new();

    private static uint ItemIdOfKey(string key) =>
        uint.TryParse(key.AsSpan(0, Math.Max(0, key.IndexOf(':'))), out var id) ? id : 0;

    /// <summary>True when only listings of the same quality count for this item (key = "itemId:hq").</summary>
    public bool SameQualityOnly(string key) => MatchQuality && !AnyQualityItems.Contains(ItemIdOfKey(key));

    /// <summary>Whether a listing of quality <paramref name="otherHq"/> competes with yours.</summary>
    public bool QualityCounts(string key, bool myHq, bool otherHq) => !SameQualityOnly(key) || myHq == otherHq;

    public bool IsIgnored(string key, SeenOffer o) =>
        IgnoredOffers.TryGetValue(key, out var list) && list.Exists(i => i.Matches(o));

    public void IgnoreOffer(string key, SeenOffer o)
    {
        if (IsIgnored(key, o)) return;
        if (!IgnoredOffers.TryGetValue(key, out var list)) IgnoredOffers[key] = list = new();
        list.Add(new IgnoredOffer { RetainerId = o.RetainerId, RetainerName = o.RetainerName, Price = o.Price, IsHq = o.IsHq });
        Save();
    }

    public void UnignoreOffer(string key, SeenOffer o)
    {
        if (!IgnoredOffers.TryGetValue(key, out var list)) return;
        list.RemoveAll(i => i.Matches(o));
        if (list.Count == 0) IgnoredOffers.Remove(key);
        Save();
    }

    /// <summary>
    /// Drops ignores whose listing is gone from a fresh snapshot (sold, pulled or repriced),
    /// so the list doesn't grow forever. Returns true if anything was removed.
    /// </summary>
    public bool PruneIgnores(string key, IReadOnlyList<SeenOffer> current)
    {
        if (!IgnoredOffers.TryGetValue(key, out var list)) return false;
        int removed = list.RemoveAll(i => !current.Any(i.Matches));
        if (list.Count == 0) IgnoredOffers.Remove(key);
        return removed > 0;
    }

    [NonSerialized] private bool unsaved;

    /// <summary>
    /// Marks the settings as changed; they're written within about a second (Plugin calls SaveIfChanged). A run changes
    /// them several times per item, and each write is the whole file.
    /// </summary>
    public void Save() => unsaved = true;

    /// <summary>Writes the settings now if anything changed since the last write.</summary>
    public void SaveIfChanged()
    {
        if (!unsaved) return;
        unsaved = false;
        try { Services.PluginInterface.SavePluginConfig(this); }
        catch (Exception ex)
        {
            unsaved = true;
            Services.Log.Error(ex, "Couldn't save the settings");
        }
    }
}
