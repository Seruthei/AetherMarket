using System;
using System.Collections.Generic;

namespace AetherMarket;

/// <summary>Which quality of an item a sell rule covers.</summary>
public enum QualityPick { Both, NqOnly, HqOnly }

/// <summary>What a new lot does when the market is below your floor.</summary>
public enum BelowFloor
{
    /// <summary>Keep it in your bags until the market comes back up.</summary>
    Keep,
    /// <summary>List it at your floor anyway.</summary>
    ListAtFloor,
}

/// <summary>One item on your sell list: how to list it and how much of it to keep.</summary>
[Serializable]
public class SellRule
{
    public uint ItemId { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    public QualityPick Quality { get; set; } = QualityPick.Both;
    /// <summary>Never list or reprice below this (0 = no floor).</summary>
    public int Floor { get; set; }
    /// <summary>Never list or raise above this (0 = no ceiling).</summary>
    public int Ceiling { get; set; }
    /// <summary>Always this price, whatever the market says (0 = follow the market).</summary>
    public int Fixed { get; set; }
    /// <summary>Items per listing (0 = the whole stack).</summary>
    public int LotSize { get; set; }
    /// <summary>Keep this many in your bags; only the rest is sold.</summary>
    public int Keep { get; set; }
    /// <summary>How many listings of it to keep up at once, over all retainers.</summary>
    public int ListingsUp { get; set; } = 1;
    /// <summary>Retainer that gets new lots of it first (0 = any).</summary>
    public ulong PreferredRetainer { get; set; }

    public bool Covers(bool hq) => Quality switch { QualityPick.NqOnly => !hq, QualityPick.HqOnly => hq, _ => true };
}

/// <summary>A whole item category to sell (for example every Materia), with a minimum worth.</summary>
[Serializable]
public class CategoryRule
{
    /// <summary>ItemUICategory row.</summary>
    public uint Category { get; set; }
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    /// <summary>Only items Universalis says sell for at least this much.</summary>
    public int MinReference { get; set; } = 1000;
    /// <summary>New lots stay in your bags when they'd go under this % of the usual price (0 = the guards' floor setting).</summary>
    public int FloorPercent { get; set; }
    public int LotSize { get; set; }
    public int Keep { get; set; }
    public int ListingsUp { get; set; } = 1;
}

/// <summary>GM alert: what happens when a Game Master is seen nearby or talks to you.</summary>
[Serializable]
public class GmAlert
{
    public bool On { get; set; } = true;
    public bool StopRun { get; set; } = true;
    public bool Toast { get; set; } = true;
    public bool Chat { get; set; } = true;
    public bool Beep { get; set; } = true;
    /// <summary>Chat commands to run, one per line.</summary>
    public string Commands { get; set; } = "";
    /// <summary>Close the game at once. Off unless you turn it on.</summary>
    public bool KillGame { get; set; } = false;
}

public partial class Configuration
{
    // ---- Sell list ----
    public List<SellRule> SellList { get; set; } = new();
    public List<CategoryRule> CategoryRules { get; set; } = new();
    /// <summary>Sells what no other rule mentions, after everything the other rules sell. Off until you turn it on.</summary>
    public CategoryRule EverythingElse { get; set; } = new() { Name = "Everything else", Active = false, MinReference = 0 };
    /// <summary>"Everything else" sells gear too.</summary>
    public bool ElseGear { get; set; } = false;
    /// <summary>"Everything else" sells things people keep to use too (food, medicine, materia, crystals, bait).</summary>
    public bool ElseSupplies { get; set; } = false;
    /// <summary>Items (item:hq keys) "Everything else" put up itself: only those listings may it take down again, never ones you put up.</summary>
    public HashSet<string> ElseListed { get; set; } = new();
    /// <summary>Items never listed or vendored, whatever the other rules say.</summary>
    public HashSet<uint> NeverSell { get; set; } = new();
    /// <summary>New lots under your floor: keep them or list at the floor.</summary>
    public BelowFloor NewBelowFloor { get; set; } = BelowFloor.Keep;
    /// <summary>A listing whose market sat under its floor this long comes back to your bags (0 = never).</summary>
    public int ReturnAfterDays { get; set; } = 3;
    /// <summary>Undercut below your floor: drop yours to the floor (off: keep the price and flag it).</summary>
    public bool DropToFloor { get; set; } = true;
    /// <summary>"retainer:item:hq" → since when that listing's market has been under its floor.</summary>
    public Dictionary<string, DateTime> BelowFloorSince { get; set; } = new();
    /// <summary>Most new listings one run puts up.</summary>
    public int MaxNewListingsPerRun { get; set; } = 20;
    /// <summary>Runs list and vendor what your rules pick (off: they only reprice).</summary>
    public bool SellOnRuns { get; set; } = true;

    // ---- Where items to sell come from ----
    public bool SellFromArmoury { get; set; } = false;
    /// <summary>Saddlebag items on your sell list are moved to your bags first (the saddlebag must have been opened this session).</summary>
    public bool SellFromSaddlebag { get; set; } = false;
    public bool SellCrystals { get; set; } = true;

    // ---- Vendor junk ----
    public bool VendorJunk { get; set; } = false;
    /// <summary>Items worth less than this on the market (or not sellable there) go to the NPC.</summary>
    public int VendorUnder { get; set; } = 500;
    public int VendorCapPerRun { get; set; } = 30;
    /// <summary>Only items your rules list as junk (off: anything cheap enough that isn't kept).</summary>
    public HashSet<uint> VendorList { get; set; } = new();
    public bool VendorOnlyListed { get; set; } = true;
    /// <summary>The item menu entry that has a retainer sell to an NPC.</summary>
    public string VendorMenuText { get; set; } = "Have Retainer Sell Items";

    // ---- Too cheap to list ----
    /// <summary>Items your sell rules list, but that sell for too little, go to an NPC instead (listings come down first).</summary>
    public bool CheapToNpc { get; set; } = false;
    /// <summary>"Too little" is measured by what one sells for over the NPC price (off: by what one sells for).</summary>
    public bool CheapByProfit { get; set; } = false;
    /// <summary>Under this many gil each (by the measure above) is too cheap.</summary>
    public int CheapUnder { get; set; } = 100;
    /// <summary>Also too cheap when it would be listed for that little right now, whatever it usually sells for.</summary>
    public bool CheapByNow { get; set; } = false;
    /// <summary>Also to the NPC when nobody on your world bought one in <see cref="CheapSlowDays"/> days.</summary>
    public bool CheapSlow { get; set; } = false;
    public int CheapSlowDays { get; set; } = 3;
    /// <summary>Also to the NPC when your own listing has been up <see cref="CheapUnsoldDays"/> days.</summary>
    public bool CheapUnsold { get; set; } = false;
    public int CheapUnsoldDays { get; set; } = 7;
    /// <summary>
    /// The three options above leave items alone that usually sell for more than this each (0 = no limit): an NPC sale
    /// can't be undone.
    /// </summary>
    public int CheapNowCap { get; set; } = 2000;

    // ---- Stock protection ----
    public bool KeepCrafted { get; set; } = true;
    /// <summary>Gear worth at least this many GC seals stays (0 = off).</summary>
    public int KeepGearSeals { get; set; } = 0;
    public bool KeepGearsetItems { get; set; } = true;

    // ---- Retainers ----
    /// <summary>Retainers runs leave alone.</summary>
    public HashSet<ulong> RetainersOff { get; set; } = new();

    // ---- Autopilot ----
    public bool AutopilotOn { get; set; } = false;
    /// <summary>Hours between runs (1, 2 or 4).</summary>
    public int AutopilotHours { get; set; } = 2;
    /// <summary>Stood still this long before it starts.</summary>
    public int AutopilotIdleSeconds { get; set; } = 60;
    /// <summary>Also run right after AutoRetainer finishes its ventures.</summary>
    public bool AutopilotAfterAutoRetainer { get; set; } = false;
    /// <summary>Stop an autopilot run if you move.</summary>
    public bool AutopilotStopOnMove { get; set; } = true;
    /// <summary>Autopilot runs only visit retainers that need it.</summary>
    public bool AutopilotOnlyNeeded { get; set; } = true;
    public DateTime LastAutopilot { get; set; } = DateTime.MinValue;

    // ---- Universalis ----
    /// <summary>Data centers switched off for Make gil and GC seal deals (by name).</summary>
    public HashSet<string> OffDataCenters { get; set; } = new();
    /// <summary>Show item icons next to item names.</summary>
    public bool ShowItemIcons { get; set; } = true;
    /// <summary>Make gil opens on a tile for each tool (true) or a row of buttons per group.</summary>
    public bool MakeGilTiles { get; set; } = true;

    // ---- General ----
    public bool OpenOnLogin { get; set; } = false;
    public bool HoldWhileTyping { get; set; } = true;
    /// <summary>Chat commands after a run that finished on its own, one per line.</summary>
    public string PostRunCommands { get; set; } = "";
    public GmAlert Gm { get; set; } = new();

    // ---- Discord alerts ----
    /// <summary>A Discord webhook link of your own. A secret: anyone who has it can post there.</summary>
    public string NotifyWebhook { get; set; } = "";
    /// <summary>Your Discord user ID, to be pinged when something needs you. Empty = no ping.</summary>
    public string NotifyUser { get; set; } = "";
    public bool NotifySales { get; set; } = true;
    /// <summary>A run that broke off, or finished with flagged items waiting.</summary>
    public bool NotifyRuns { get; set; } = true;
    public bool NotifyGm { get; set; } = true;

    // ---- Humanizer ----
    public bool HumanizerOn { get; set; } = false;
    public int HumanStepMinMs { get; set; } = 80;
    public int HumanStepMaxMs { get; set; } = 400;
    public float HumanMoveOffMin { get; set; } = 0.5f;
    public float HumanMoveOffMax { get; set; } = 2.5f;

    /// <summary>The active sell rule for this item and quality, or null.</summary>
    public SellRule? RuleFor(uint itemId, bool hq) =>
        SellList.Find(r => r.Active && r.ItemId == itemId && r.Covers(hq));
}
