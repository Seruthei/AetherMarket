using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace AetherMarket;

/// <summary>One queued market board purchase (from the GC seals queue), bought to turn in, never listed.</summary>
public sealed record Purchase(int Id, uint ItemId, string ItemName, bool Hq, string World, string Dc, int Price, int Quantity);

/// <summary>
/// Things that need the character to go somewhere: buying the GC seals queue on other worlds, putting a gathered map
/// up for sale, and walking (or teleporting) to a summoning bell for runs. One at a time; runs wait for them and they
/// wait for runs. With AetherDuty running, it asks AetherDuty for a break between two duties.
/// </summary>
public sealed class Errands : IDisposable
{
    // Market board objects (EObj rows placed in the world).
    private static readonly HashSet<uint> BoardIds = new() { 2_000_402, 2_000_442, 2_010_285 };
    // Summoning bells (EObj rows placed in cities and inn rooms).
    private static readonly HashSet<uint> BellIds = new() { 2_000_401, 2_000_441 };

    /// <summary>Cities with boards near where you arrive: territory → board spots. Elsewhere it teleports to Limsa first.</summary>
    private static readonly Dictionary<uint, Vector3[]> BoardSpots = new()
    {
        [129] = new Vector3[] { new(-119.0f, 18.0f, 21.0f), new(-123.4f, 18.0f, 10.1f), new(-167.0f, 18.0f, 28.5f) }, // Limsa Lower Decks
        [628] = new Vector3[] { new(2.5f, 4.0f, 48.0f) },                                                             // Kugane
        [819] = new Vector3[] { new(-49.8f, -7.5f, 132.2f), new(-53.6f, -7.7f, 140.6f) },                            // The Crystarium
        [962] = new Vector3[] { new(19.8f, 2.4f, -35.6f) },                                                           // Old Sharlayan
        [1185] = new Vector3[] { new(2.9f, -14.0f, 135.8f) },                                                         // Tuliyollal
    };
    private const uint LimsaAetheryte = 8, LimsaTerritory = 129;

    /// <summary>Inn rooms (territories), where a summoning bell stands by the door.</summary>
    private static readonly HashSet<uint> InnRooms = new() { 177, 178, 179, 429, 629, 843, 990, 1205 };

    /// <summary>The city world travel starts from: name, aetheryte, its territory.</summary>
    public static readonly (string Name, uint Aetheryte, uint Territory)[] Gateways =
    {
        ("Lifestream's own setting", 0, 0),
        ("Limsa Lominsa", 8, 129),
        ("Gridania", 2, 132),
        ("Ul'dah", 9, 130),
    };

    /// <summary>Cities a run can teleport to for a summoning bell: name, aetheryte, its territory.</summary>
    public static readonly (string Name, uint Aetheryte, uint Territory)[] HomeCities =
    {
        ("Stay where I land", 0, 0),
        ("Limsa Lominsa", 8, 129),
        ("Gridania", 2, 132),
        ("Ul'dah", 9, 130),
        ("Ishgard", 70, 418),
        ("Kugane", 111, 628),
        ("The Crystarium", 133, 819),
        ("Old Sharlayan", 182, 962),
        ("Tuliyollal", 216, 1185),
    };

    private readonly Configuration cfg;
    private readonly Runner runner;
    private CancellationTokenSource? cts;
    private DateTime nextLook = DateTime.Now.AddSeconds(10);
    private (uint ItemId, uint Qty)? purchased;
    private bool onBreak;

    /// <summary>An errand is under way (runs and the manual helpers stay out of the way).</summary>
    public static bool Active { get; private set; }
    public Purchase? Current { get; private set; }
    public string Status { get; private set; } = "Idle";
    public GcSeals? Gc { get; set; }
    public MapGather? Maps { get; set; }

    public Errands(Configuration cfg, Runner runner)
    {
        this.cfg = cfg;
        this.runner = runner;
        Services.MarketBoard.ItemPurchased += OnPurchased;
    }

    public void Dispose()
    {
        Services.MarketBoard.ItemPurchased -= OnPurchased;
        Stop();
        EndBreak();
    }

    private void OnPurchased(IMarketBoardPurchase p) => purchased = (p.CatalogId, p.ItemQuantity);

    // ------------------------------------------------------------------ deciding

    /// <summary>Framework thread, about once a second.</summary>
    public void Tick()
    {
        if (Active)
        {
            if (onBreak) AskForBreak();          // keep AetherDuty standing by while this goes on
            CheckCancel();
            return;
        }
        if (onBreak) EndBreak();
        if (Gc?.AnyQueued != true || DateTime.Now < nextLook) return;
        nextLook = DateTime.Now.AddSeconds(3);
        if (AetherDutyRunning())
        {
            if (!cfg.PauseDuties) { Status = "GC queue waiting: AetherDuty is running"; return; }
            if (!AskForBreak()) { Status = "GC queue waiting: AetherDuty pauses after the current duty"; return; }
            onBreak = true;
            Say("AetherDuty is paused while AetherMarket buys the GC queue");
        }
        var why = WhyNotIdle();
        if (why != null) { Status = $"GC queue waiting: {why}"; return; }
        var p = Gc.ClaimNearest(WorldName(false), CurrentDcName());
        if (p != null) Do(ct => BuyQueue(p, ct));
    }

    /// <summary>Null when the character can set off now, otherwise why not.</summary>
    private string? WhyNotIdle()
    {
        if (!Services.ClientState.IsLoggedIn || Services.ObjectTable.LocalPlayer == null) return "not logged in";
        if (runner.Running) return "a run is going";
        var c = Services.Condition;
        if (c[ConditionFlag.BoundByDuty] || c[ConditionFlag.BoundByDuty56] || c[ConditionFlag.BoundByDuty95]) return "in a duty";
        if (c[ConditionFlag.InDutyQueue] || c[ConditionFlag.WaitingForDuty] || c[ConditionFlag.WaitingForDutyFinder]) return "in the duty queue";
        if (c[ConditionFlag.InCombat]) return "in combat";
        if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51]) return "loading";
        if (c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.OccupiedInCutSceneEvent]) return "in a cutscene";
        if (c[ConditionFlag.OccupiedSummoningBell]) return "at a summoning bell";
        if (c[ConditionFlag.Crafting] || c[ConditionFlag.Gathering] || c[ConditionFlag.Fishing]) return "crafting or gathering";
        if (c[ConditionFlag.OccupiedInQuestEvent] || c[ConditionFlag.OccupiedInEvent] || c[ConditionFlag.Occupied]) return "busy in a menu or event";
        if (!onBreak && AskAetherDuty("AetherDuty.IsBusy")) return "AetherDuty is busy or paused";
        if (MapGather.Busy()) return "Gather & Chill is gathering";
        if (Ipc.LifestreamBusy()) return "Lifestream is busy";
        return null;
    }

    /// <summary>Null when the character is free to go gathering, otherwise why not.</summary>
    public string? WhyCantLeave()
    {
        if (Active) return "AetherMarket is on an errand. Try again once it's done";
        if (AetherDutyRunning()) return "AetherDuty is running";
        return WhyNotIdle() is { } why ? $"Your character isn't free: {why}" : null;
    }

    /// <summary>Cancel pressed on a queued purchase that's under way.</summary>
    private void CheckCancel()
    {
        if (Current is not { } p || Gc?.IsCancelled(p.Id) != true || cts == null || cts.IsCancellationRequested) return;
        Say("GC purchase cancelled");
        cts.Cancel();
        Ipc.LifestreamAbort();
        Ipc.NavStop();
    }

    /// <summary>Something that needs the character. Stop ends it.</summary>
    private void Do(Func<CancellationToken, Task> work)
    {
        Active = true;
        cts = new CancellationTokenSource();
        var token = cts.Token;
        _ = Services.Framework.Run(async () =>
        {
            try { await work(token); }
            catch (OperationCanceledException) { Status = "Stopped"; }
            catch (Exception ex)
            {
                Services.Log.Error(ex, "An errand failed");
                Say($"Something went wrong: {ex.Message}");
            }
            finally
            {
                Current = null;
                Active = false;
                nextLook = DateTime.Now.AddSeconds(5);
            }
        });
    }

    public void Stop()
    {
        if (!Active) return;
        cts?.Cancel();
        Ipc.LifestreamAbort();
        Ipc.NavStop();
    }

    // ------------------------------------------------------------------ the GC queue

    /// <summary>Gil spent since this trip through the queue began.</summary>
    private long tripSpent;

    /// <summary>This purchase, then whatever else is queued (nearest first), then home again.</summary>
    private async Task BuyQueue(Purchase first, CancellationToken ct)
    {
        var home = WorldName(true);
        int count = 0;
        tripSpent = 0;
        Purchase? p = first;
        while (p != null && !ct.IsCancellationRequested)
        {
            Current = p;
            count++;
            var (final, note, paid) = await BuyOne(p, ct);
            Gc?.Report(p.Id, final, note, paid);
            if (ct.IsCancellationRequested) break;
            p = Gc?.ClaimNearest(WorldName(false), CurrentDcName());
            if (p == null || !string.Equals(p.World, WorldName(false), StringComparison.OrdinalIgnoreCase)) CloseBoard();
        }
        Current = null;
        CloseBoard();
        if (cfg.TripReturnHome && !ct.IsCancellationRequested && home.Length > 0 && WorldName(false) != home)
        {
            Status = $"Going home to {home}";
            try { await Travel(home, ct); }
            catch (TripFail f) { Say($"Couldn't get home to {home}: {f.Message}"); }
        }
        Status = count > 1 ? $"GC queue done: {count} purchases" : "GC purchase done";
    }

    /// <summary>One purchase: travel there, walk to the board, buy (or skip). Never throws, except when stopped.</summary>
    private async Task<(string Final, string Note, int? Paid)> BuyOne(Purchase p, CancellationToken ct)
    {
        Say($"GC purchase: {p.ItemName} on {p.World} at {p.Price:N0} or less{(cfg.GcDryRun ? " (dry run)" : "")}");
        try
        {
            if (!Ipc.LifestreamAvailable()) throw new TripFail("Lifestream isn't installed or enabled");
            if (!Ipc.NavAvailable()) throw new TripFail("vnavmesh isn't installed or enabled");
            if ((long)p.Price * p.Quantity > cfg.TripMaxSpend)
                throw new TripSkip($"{(long)p.Price * p.Quantity:N0} gil is over your {cfg.TripMaxSpend:N0} gil limit per purchase");
            if ((long)p.Price * p.Quantity > Gil()) throw new TripSkip($"Not enough gil ({Gil():N0})");

            bool atBoard = GameUi.IsReady("ItemSearch") && NearestBoard(6f) != null &&
                           string.Equals(WorldName(false), p.World, StringComparison.OrdinalIgnoreCase);
            if (!atBoard)
            {
                Gc?.Report(p.Id, "traveling", $"Traveling to {p.World}", null);
                await Travel(p.World, ct);
                Gc?.Report(p.Id, "walking", "Heading to a market board", null);
                await ToBoard(ct);
                await OpenBoard(ct);
            }

            Gc?.Report(p.Id, "searching", "Checking the listings", null);
            var pick = await FindListing(p, ct);
            if (pick == null)
                throw new TripSkip($"{p.ItemName} isn't on {p.World} at {p.Price:N0} or less any more");
            var (listingId, unit, qty, total, _) = pick.Value;
            if (total > cfg.TripMaxSpend) throw new TripSkip($"{total:N0} gil is over your limit per purchase");
            if (cfg.TripBudget > 0 && tripSpent + total > cfg.TripBudget)
                throw new TripSkip($"{total:N0} gil would go over your {cfg.TripBudget:N0} gil limit per trip ({tripSpent:N0} spent so far)");
            if (total > Gil()) throw new TripSkip($"Not enough gil for {total:N0}");

            if (cfg.GcDryRun)
                return ("dry_run", $"Dry run: would buy {qty} × {p.ItemName} at {unit:N0} ({total:N0} with tax) on {p.World}", null);
            Gc?.Report(p.Id, "buying", $"Buying {qty} × {unit:N0}", null);
            int paid = await Buy(p, listingId, ct);
            tripSpent += paid;
            var note = $"Bought {qty} × {p.ItemName} at {unit:N0} on {p.World} for {paid:N0}" +
                       $" · {(long)(Gc?.SealsFor(p.ItemId) ?? 0) * qty:N0} seals at Expert Delivery";
            Say(note);
            return ("bought", note, paid);
        }
        catch (OperationCanceledException) when (Gc?.IsCancelled(p.Id) == true) { return ("cancelled", "Cancelled", null); }
        catch (TripSkip s) { Say($"GC purchase skipped: {s.Message}"); return ("skipped", s.Message, null); }
        catch (TripFail f) { Say($"GC purchase failed: {f.Message}"); return ("failed", f.Message, null); }
    }

    private sealed class TripSkip(string m) : Exception(m);
    private sealed class TripFail(string m) : Exception(m);

    // ------------------------------------------------------------------ a map from Gather & Chill

    /// <summary>
    /// Goes to a summoning bell (home world first, if you're visiting) and lists a map from your bags, priced like
    /// anything else AetherMarket lists. False when the character isn't free right now: ask again in a moment.
    /// </summary>
    public bool ListGathered(uint item, string name, int? expected, Action<string, bool> done)
    {
        if (Active || WhyNotIdle() != null) return false;
        Do(async ct =>
        {
            string note = "not listed";
            try
            {
                Status = $"Listing the {name}";
                if (WorldName(true) is { Length: > 0 } home && WorldName(false) != home) await Travel(home, ct);
                if (await GoToBell(cfg, s => Status = s, ct) is { } why) note = $"not listed: {why}";
                else
                {
                    await WaitFor(() => GameUi.GetRetainers().Count > 0, ct, 3000);
                    note = await runner.ListFromBags(item, false, name, 1, expected, ct);
                }
            }
            catch (TripFail f) { note = $"not listed: {f.Message}"; }
            catch (OperationCanceledException) { note = "not listed (stopped)"; throw; }
            finally
            {
                if (GameUi.IsOpen("RetainerList")) GameUi.CloseAddon("RetainerList");
                Status = $"{name}: {note}";
                done(note, note.StartsWith("not listed"));
            }
        });
        return true;
    }

    // ------------------------------------------------------------------ getting places

    /// <summary>Travels to a world, trying Lifestream again if it gives up on the way.</summary>
    private async Task Travel(string world, CancellationToken ct)
    {
        const int Tries = 3;
        for (int attempt = 1; attempt <= Tries; attempt++)
        {
            if (await TravelOnce(world, ct)) return;
            Services.Log.Warning($"Lifestream stopped before reaching {world} (try {attempt} of {Tries})");
        }
        throw new TripFail($"Lifestream gave up on the way to {world} {Tries} times");
    }

    private static bool WaitingForWorld() =>
        Services.Condition[ConditionFlag.WaitingToVisitOtherWorld] || Services.Condition[ConditionFlag.ReadyingVisitOtherWorld];

    private async Task<bool> TravelOnce(string world, CancellationToken ct)
    {
        bool There() => string.Equals(WorldName(false), world, StringComparison.OrdinalIgnoreCase);
        if (There()) return true;
        bool sameDc = Ipc.CanVisitSameDc(world);
        bool crossDc = !sameDc && Ipc.CanVisitCrossDc(world);
        if (!sameDc && !crossDc) throw new TripFail($"Lifestream says {world} can't be visited from here");
        Status = $"Traveling to {world}";

        var gw = Gateways[Math.Clamp(cfg.TripGateway, 0, Gateways.Length - 1)];
        if (gw.Aetheryte == 0)
        {
            if (!Ipc.ChangeWorld(world)) throw new TripFail($"Lifestream wouldn't start the trip to {world}");
        }
        else
        {
            if (Services.ClientState.TerritoryType == gw.Territory) await WalkToAetheryte(ct);
            if (NearestAetheryte(10f) != null && Services.ClientState.TerritoryType == gw.Territory)
            {
                if (!Ipc.ChangeWorld(world)) throw new TripFail($"Lifestream wouldn't start the trip to {world}");
            }
            else if (!Ipc.TeleportAndChangeWorld(world, crossDc, (int)gw.Aetheryte))
                throw new TripFail($"Lifestream wouldn't start the trip to {world}");
        }
        await WaitFor(Ipc.LifestreamBusy, ct, 5000);
        DateTime? idleSince = null;
        bool gaveUp = false;
        bool done = await WaitFor(() =>
        {
            if (Ipc.LifestreamBusy() || !Settled() || WaitingForWorld()) { idleSince = null; return false; }
            idleSince ??= DateTime.Now;
            double idle = (DateTime.Now - idleSince.Value).TotalSeconds;
            if (There()) return idle >= 1.5;
            return gaveUp = idle >= 8;
        }, ct, 10 * 60_000);
        if (!done) throw new TripFail($"Didn't arrive on {world} in time");
        return !gaveUp;
    }

    private static Dalamud.Game.ClientState.Objects.Types.IGameObject? NearestAetheryte(float within)
    {
        var me = Services.ObjectTable.LocalPlayer;
        if (me == null) return null;
        return Services.ObjectTable
            .Where(o => o != null && o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Aetheryte && o.IsTargetable)
            .Select(o => (O: o, D: Vector3.Distance(o.Position, me.Position)))
            .Where(x => x.D <= within).OrderBy(x => x.D).Select(x => x.O).FirstOrDefault();
    }

    private async Task WalkToAetheryte(CancellationToken ct)
    {
        if (NearestAetheryte(8f) != null) return;
        var a = NearestAetheryte(100f);
        if (a == null || !await WaitFor(Ipc.NavReady, ct, 15_000)) return;
        Status = "Walking to the aetheryte";
        if (!Ipc.PathTo(a.Position)) return;
        await WaitFor(() => NearestAetheryte(7f) != null || !Ipc.NavMoving(), ct, 90_000, settleMs: 200);
        Ipc.NavStop();
        await WaitFor(() => !Ipc.NavMoving(), ct, 3000, settleMs: 300);
    }

    private async Task ToBoard(CancellationToken ct)
    {
        if (NearestBoard(5f) != null) return;
        if (!BoardSpots.ContainsKey(Services.ClientState.TerritoryType))
        {
            Status = "Teleporting to Limsa Lominsa";
            if (!Ipc.Teleport(LimsaAetheryte)) throw new TripFail("Couldn't teleport to Limsa Lominsa");
            if (!await WaitFor(() => Services.ClientState.TerritoryType == LimsaTerritory && Settled() && !Ipc.LifestreamBusy(), ct, 60_000, settleMs: 1500))
                throw new TripFail("The teleport to Limsa Lominsa didn't finish");
        }
        var me = Services.ObjectTable.LocalPlayer!.Position;
        var spot = BoardSpots[Services.ClientState.TerritoryType].OrderBy(p => Vector3.DistanceSquared(p, me)).First();
        Status = "Walking to the market board";
        if (!await WaitFor(Ipc.NavReady, ct, 30_000)) throw new TripFail("vnavmesh's map of this area isn't ready");
        if (!Ipc.PathTo(spot)) throw new TripFail("vnavmesh couldn't find a way to the market board");
        bool there = await WaitFor(() => NearestBoard(2.5f) != null || (!Ipc.NavMoving() && Vector3.Distance(Services.ObjectTable.LocalPlayer!.Position, spot) < 4f),
                                   ct, 120_000);
        Ipc.NavStop();
        if (NearestBoard(2.5f) == null && NearestBoard(15f) is { } near)
        {
            await WaitFor(() => !Ipc.NavMoving(), ct, 2000);
            if (Ipc.PathTo(near.Position))
            {
                await WaitFor(() => NearestBoard(2.0f) != null || !Ipc.NavMoving(), ct, 20_000, settleMs: 200);
                Ipc.NavStop();
            }
        }
        if (!there && NearestBoard(5f) == null) throw new TripFail("Couldn't reach a market board");
        if (NearestBoard(5f) == null) throw new TripFail("Ended up too far from the market board");
    }

    private async Task OpenBoard(CancellationToken ct)
    {
        Ipc.NavStop();
        await WaitFor(() => !Ipc.NavMoving() && !Services.Condition[ConditionFlag.Jumping] && !Services.Condition[ConditionFlag.Casting], ct, 5000, settleMs: 400);
        for (int attempt = 1; attempt <= 4 && !GameUi.IsReady("ItemSearch") && !GameUi.IsOpen("ItemSearch"); attempt++)
        {
            var board = NearestBoard(6f) ?? throw new TripFail("No market board within reach");
            if (Services.Targets.Target?.GameObjectId != board.GameObjectId)
            {
                Services.Targets.Target = board;
                await WaitFor(() => false, ct, 250);
            }
            Interact(board.Address);
            await WaitFor(() => GameUi.IsReady("ItemSearch"), ct, 2500);
        }
        await WaitFor(() => GameUi.IsReady("ItemSearch"), ct, 3000);
        if (!GameUi.IsReady("ItemSearch")) throw new TripFail("The market board didn't open");
    }

    private async Task<(ulong ListingId, uint Unit, uint Qty, long Total, bool Hq)?> FindListing(Purchase p, CancellationToken ct)
    {
        if (!RequestListings(p.ItemId)) throw new TripFail("The market board didn't accept the search");
        uint last = uint.MaxValue;
        var stableSince = DateTime.Now;
        await WaitFor(() =>
        {
            uint n = ListingCount(p.ItemId);
            if (n != last) { last = n; stableSince = DateTime.Now; }
            return (DateTime.Now - stableSince).TotalMilliseconds > (n > 0 ? 1200 : 4000);
        }, ct, 15_000);
        return PickListing(p, (long)Math.Floor(p.Price * (1 + cfg.TripTolerancePct / 100.0)));
    }

    private async Task<int> Buy(Purchase p, ulong listingId, CancellationToken ct)
    {
        int before = Gil();
        purchased = null;
        switch (SendPurchase(p.ItemId, listingId))
        {
            case PurchaseSend.Gone: throw new TripSkip("The listing sold before it could be bought");
            case PurchaseSend.Refused: throw new TripFail("The game refused to prepare the purchase");
        }
        bool done = await WaitFor(() => purchased?.ItemId == p.ItemId || Gil() < before, ct, 10_000);
        await WaitFor(() => Gil() < before, ct, 2000);
        int spent = before - Gil();
        if (!done || spent <= 0) throw new TripFail("No confirmation from the game (someone else may have bought it first)");
        return spent;
    }

    // ------------------------------------------------------------------ summoning bells

    /// <summary>
    /// For runs started away from a bell: goes to the bell your settings pick (the nearest, your inn room, or the one you
    /// saved), teleporting first when needed, and opens it. Null when the bell's list is open, otherwise why not.
    /// </summary>
    public static async Task<string?> GoToBell(Configuration cfg, Action<string> status, CancellationToken ct)
    {
        if (GameUi.IsReady("RetainerList")) return null;
        try
        {
            if (Services.ObjectTable.LocalPlayer == null) return "not logged in";
            var c = Services.Condition;
            if (c[ConditionFlag.BoundByDuty] || c[ConditionFlag.BoundByDuty56] || c[ConditionFlag.BoundByDuty95]) return "you're in a duty";
            if (c[ConditionFlag.InCombat]) return "you're in combat";
            if (!Ipc.NavAvailable()) return "vnavmesh isn't installed or enabled (it does the walking)";
            if (WorldName(false) != WorldName(true)) return $"you're visiting {WorldName(false)}; retainers are only on {WorldName(true)}";

            // Standing at a bell already: that one, whatever the setting.
            if (NearestBell(6f) == null)
            {
                switch (cfg.BellChoice)
                {
                    case BellChoice.Inn:
                        if (await ToInn(status, ct) is { } innWhy) return innWhy;
                        break;
                    case BellChoice.Picked when cfg.PickedBell is { } picked:
                        if (await ToPicked(picked, status, ct) is { } pickWhy) return pickWhy;
                        break;
                    default:
                        if (NearestBell(50f) == null && !BoardSpots.ContainsKey(Services.ClientState.TerritoryType))
                        {
                            // No bell close by: the inn room, if Lifestream can get there; a city otherwise.
                            if (await ToInn(status, ct) is not null && await ToCity(cfg, status, ct) is { } cityWhy) return cityWhy;
                        }
                        break;
                }
            }
            await OpenBell(ct, status);
            return null;
        }
        catch (TripFail f) { return f.Message; }
    }

    private static async Task<string?> ToCity(Configuration cfg, Action<string> status, CancellationToken ct)
    {
        if (!Ipc.LifestreamAvailable()) return "no bell nearby, and Lifestream (for the teleport) isn't installed or enabled";
        var city = HomeCities[Math.Clamp(cfg.BellCity, 0, HomeCities.Length - 1)];
        if (city.Aetheryte == 0 || !BoardSpots.ContainsKey(city.Territory)) city = HomeCities[1];
        status($"Teleporting to {city.Name} for a summoning bell");
        if (!Ipc.Teleport(city.Aetheryte)) return $"couldn't teleport to {city.Name}";
        if (!await WaitFor(() => Services.ClientState.TerritoryType == city.Territory && Settled() && !Ipc.LifestreamBusy(), ct, 60_000, settleMs: 1500))
            return $"the teleport to {city.Name} didn't finish";
        return null;
    }

    /// <summary>Into your inn room with Lifestream's "/li inn". Null when there.</summary>
    private static async Task<string?> ToInn(Action<string> status, CancellationToken ct)
    {
        if (InnRooms.Contains(Services.ClientState.TerritoryType)) return null;
        if (!Ipc.LifestreamAvailable()) return "Lifestream (for the way to your inn room) isn't installed or enabled";
        status("Going to your inn room");
        Services.Commands.ProcessCommand("/li inn");
        await WaitFor(Ipc.LifestreamBusy, ct, 5000);
        if (!await WaitFor(() => InnRooms.Contains(Services.ClientState.TerritoryType) && Settled() && !Ipc.LifestreamBusy(), ct, 120_000, settleMs: 1500))
            return "couldn't get to your inn room (is an inn room unlocked, and Lifestream up to date?)";
        return null;
    }

    private static async Task<string?> ToPicked(SavedBell b, Action<string> status, CancellationToken ct)
    {
        if (Services.ClientState.TerritoryType != b.Territory)
        {
            if (!Ipc.LifestreamAvailable()) return "Lifestream (for the teleport to your bell) isn't installed or enabled";
            var aetheryte = AetheryteFor(b.Territory);
            if (aetheryte == 0) return "no aetheryte found for your picked bell's area; pick another bell";
            status($"Teleporting to {b.Place}");
            if (!Ipc.Teleport(aetheryte)) return $"couldn't teleport to {b.Place}";
            if (!await WaitFor(() => Services.ClientState.TerritoryType == b.Territory && Settled() && !Ipc.LifestreamBusy(), ct, 60_000, settleMs: 1500))
                return $"the teleport to {b.Place} didn't finish";
        }
        if (NearestBell(4f) == null)
        {
            status("Walking to your summoning bell");
            if (!await WaitFor(Ipc.NavReady, ct, 30_000) || !Ipc.PathTo(new Vector3(b.X, b.Y, b.Z)))
                return "vnavmesh couldn't find a way to your summoning bell";
            await WaitFor(() => NearestBell(2.5f) != null || !Ipc.NavMoving(), ct, 120_000, settleMs: 200);
            Ipc.NavStop();
        }
        return null;
    }

    /// <summary>The main aetheryte of a territory (0 if it has none).</summary>
    private static uint AetheryteFor(uint territory) =>
        Services.Data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
                .FirstOrDefault(a => a.IsAetheryte && a.Territory.RowId == territory).RowId;

    /// <summary>The bell next to you, to save as the one runs go to. Null if none is within reach.</summary>
    public static SavedBell? BellHere()
    {
        var b = NearestBell(5f);
        if (b == null) { LogNearbyObjects("Save this bell found no bell"); return null; }
        var t = Services.ClientState.TerritoryType;
        var place = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(t)?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"area {t}";
        return new SavedBell { Territory = t, X = b.Position.X, Y = b.Position.Y, Z = b.Position.Z, Place = place, World = WorldName(true) };
    }

    /// <summary>Walks to the nearest summoning bell and opens it (the retainer list). Near a board if none is in sight.</summary>
    private static async Task OpenBell(CancellationToken ct, Action<string> setStatus)
    {
        if (GameUi.IsReady("RetainerList")) return;
        setStatus("Walking to a summoning bell");
        // Just after a teleport the room's objects can take a moment to appear.
        await WaitFor(() => NearestBell(90f) != null, ct, 5000);
        var bell = NearestBell(90f);
        if (bell == null && BoardSpots.TryGetValue(Services.ClientState.TerritoryType, out var spots))
        {
            var me = Services.ObjectTable.LocalPlayer!.Position;
            var spot = spots.OrderBy(p => Vector3.DistanceSquared(p, me)).First();
            if (await WaitFor(Ipc.NavReady, ct, 30_000) && Ipc.PathTo(spot))
                await WaitFor(() => NearestBell(25f) != null || !Ipc.NavMoving(), ct, 120_000, settleMs: 200);
            Ipc.NavStop();
            bell = NearestBell(90f);
        }
        if (bell == null)
        {
            LogNearbyObjects("No summoning bell found");
            throw new TripFail("No summoning bell nearby");
        }

        if (NearestBell(2.5f) == null)
        {
            if (!await WaitFor(Ipc.NavReady, ct, 30_000) || !Ipc.PathTo(bell.Position)) throw new TripFail("vnavmesh couldn't find a way to the summoning bell");
            // A step up to the bell that stops getting closer gives up after 3 seconds.
            float best = float.MaxValue;
            var gainedAt = DateTime.Now;
            await WaitFor(() =>
            {
                var d = Vector3.Distance(Services.ObjectTable.LocalPlayer!.Position, bell.Position);
                if (d < best - 0.2f) { best = d; gainedAt = DateTime.Now; }
                return NearestBell(2.0f) != null || !Ipc.NavMoving() || (DateTime.Now - gainedAt).TotalSeconds > 3;
            }, ct, 120_000, settleMs: 200);
            Ipc.NavStop();
        }
        if (NearestBell(4f) == null)
        {
            LogNearbyObjects("Couldn't reach the summoning bell");
            throw new TripFail("Couldn't get close enough to the summoning bell");
        }

        await WaitFor(() => !Ipc.NavMoving() && !Services.Condition[ConditionFlag.Jumping], ct, 5000, settleMs: 400);
        for (int attempt = 1; attempt <= 4 && !GameUi.IsOpen("RetainerList"); attempt++)
        {
            var b = NearestBell(4f) ?? throw new TripFail("No summoning bell within reach");
            if (Services.Targets.Target?.GameObjectId != b.GameObjectId)
            {
                Services.Targets.Target = b;
                await WaitFor(() => false, ct, 250);
            }
            Interact(b.Address);
            await WaitFor(() => GameUi.IsReady("RetainerList"), ct, 2500);
        }
        if (!await WaitFor(() => GameUi.IsReady("RetainerList"), ct, 3000)) throw new TripFail("The summoning bell didn't open");
        await WaitFor(() => false, ct, 300);
    }

    private static void CloseBoard()
    {
        if (GameUi.IsOpen("ItemSearchResult")) GameUi.CloseAddon("ItemSearchResult");
        if (GameUi.IsOpen("ItemSearch")) GameUi.CloseAddon("ItemSearch");
    }

    // ------------------------------------------------------------------ AetherDuty

    private static bool AetherDutyRunning() => AskAetherDuty("AetherDuty.IsRunning");

    private static bool AskAetherDuty(string what)
    {
        try
        {
            var s = Services.PluginInterface.GetIpcSubscriber<bool>(what);
            return s.HasFunction && s.InvokeFunc();
        }
        catch { return false; }
    }

    /// <summary>Asks AetherDuty for a break between two duties, or for more of it. True while it stands by.</summary>
    private static bool AskForBreak()
    {
        try
        {
            var s = Services.PluginInterface.GetIpcSubscriber<string, bool>("AetherDuty.Break");
            return s.HasFunction && s.InvokeFunc("AetherMarket");
        }
        catch (Exception ex) { Services.Log.Debug($"AetherDuty.Break failed: {ex.Message}"); return false; }
    }

    private void EndBreak()
    {
        if (!onBreak) return;
        onBreak = false;
        try { Services.PluginInterface.GetIpcSubscriber<object>("AetherDuty.EndBreak").InvokeAction(); }
        catch (Exception ex) { Services.Log.Debug($"AetherDuty.EndBreak failed: {ex.Message}"); }
        Say("AetherDuty carries on");
    }

    // ------------------------------------------------------------------ helpers

    private static Dalamud.Game.ClientState.Objects.Types.IGameObject? NearestBoard(float within) => Nearest(BoardIds, within);
    public static Dalamud.Game.ClientState.Objects.Types.IGameObject? NearestBell(float within) => Nearest(BellIds, within, bell: true);

    /// <summary>
    /// The game's name for a summoning bell, in your client's language. Bells placed in houses, apartments and FC
    /// rooms are furniture with an ID of their own, so they're found by this name too.
    /// </summary>
    private static string BellName => bellName ??=
        Services.Data.GetExcelSheet<Lumina.Excel.Sheets.EObjName>().GetRowOrDefault(2_000_401)?.Singular.ExtractText() ?? "";
    private static string? bellName;

    private static bool IsBell(Dalamud.Game.ClientState.Objects.Types.IGameObject o) =>
        BellIds.Contains(o.BaseId) ||
        (BellName.Length > 0 && o.ObjectKind is Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj
                                             or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.HousingEventObject &&
         string.Equals(o.Name.TextValue, BellName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// For the Console log when no bell is found: where you are, and the objects you could interact with close by
    /// (their kind, ID, name, distance, and whether they can be targeted), so a bell with an ID or name it doesn't know
    /// shows up in the log.
    /// </summary>
    private static void LogNearbyObjects(string why)
    {
        try
        {
            var me = Services.ObjectTable.LocalPlayer;
            if (me == null) return;
            var near = Services.ObjectTable
                .Where(o => o != null && o.ObjectKind is Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj
                                                       or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.HousingEventObject)
                .Select(o => (O: o, D: Vector3.Distance(o.Position, me.Position)))
                .Where(x => x.D <= 40).OrderBy(x => x.D).Take(12)
                .Select(x => $"{x.O.ObjectKind} {x.O.BaseId} \"{x.O.Name.TextValue}\" {x.D:0.0}y{(x.O.IsTargetable ? "" : " untargetable")}")
                .ToList();
            RunLog.Add("Errand", $"{why} in area {Services.ClientState.TerritoryType} (bell name \"{BellName}\"). " +
                                 (near.Count == 0 ? "Nothing to interact with within 40 yalms." : "Close by: " + string.Join("; ", near)));
        }
        catch (Exception ex) { Services.Log.Debug($"Listing nearby objects failed: {ex.Message}"); }
    }

    private static Dalamud.Game.ClientState.Objects.Types.IGameObject? Nearest(HashSet<uint> ids, float within, bool bell = false)
    {
        var me = Services.ObjectTable.LocalPlayer;
        if (me == null) return null;
        return Services.ObjectTable.Where(o => o != null && o.IsTargetable && (bell ? IsBell(o) : ids.Contains(o.BaseId)))
                                   .Select(o => (O: o, D: Vector3.Distance(o.Position, me.Position)))
                                   .Where(x => x.D <= within).OrderBy(x => x.D).Select(x => x.O).FirstOrDefault();
    }

    private static bool Settled() =>
        Services.ObjectTable.LocalPlayer != null &&
        !Services.Condition[ConditionFlag.BetweenAreas] && !Services.Condition[ConditionFlag.BetweenAreas51];

    public static string WorldName(bool home)
    {
        try
        {
            var w = home ? Services.PlayerState.HomeWorld : Services.PlayerState.CurrentWorld;
            return w.IsValid ? w.Value.Name.ExtractText() : "";
        }
        catch { return ""; }
    }

    private static string CurrentDcName()
    {
        try
        {
            var w = Services.PlayerState.CurrentWorld;
            return w.IsValid ? DataCenters.NameOf(w.Value.Name.ExtractText()) : "";
        }
        catch { return ""; }
    }

    private static unsafe int Gil() => InventoryManager.Instance()->GetInventoryItemCount(1);

    private static unsafe ulong Interact(nint address) =>
        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)address, false);

    private static unsafe bool RequestListings(uint itemId)
    {
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null) return false;
        proxy->EndRequest();
        proxy->SearchItemId = itemId;
        return proxy->RequestData();
    }

    private static unsafe uint ListingCount(uint itemId)
    {
        var proxy = InfoProxyItemSearch.Instance();
        return proxy != null && proxy->SearchItemId == itemId ? proxy->ListingCount : 0;
    }

    private static unsafe (ulong ListingId, uint Unit, uint Qty, long Total, bool Hq)? PickListing(Purchase p, long cap)
    {
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null || proxy->SearchItemId != p.ItemId) return null;
        var me = Services.PlayerState.ContentId;
        var listings = proxy->Listings;
        int count = (int)Math.Min(proxy->ListingCount, (uint)listings.Length);
        (ulong, uint, uint, long, bool)? best = null;
        for (int i = 0; i < count; i++)
        {
            ref var l = ref listings[i];
            if (l.ItemId != p.ItemId || l.UnitPrice == 0 || l.UnitPrice > cap) continue;
            if (p.Hq && !l.IsHqItem) continue;
            if (l.Quantity > p.Quantity) continue;
            if (me != 0 && l.ContentId == me) continue;
            long total = (long)l.UnitPrice * l.Quantity + l.TotalTax;
            if (best == null || l.UnitPrice < best.Value.Item2) best = (l.ListingId, l.UnitPrice, l.Quantity, total, l.IsHqItem);
        }
        return best;
    }

    private enum PurchaseSend { Sent, Gone, Refused }

    private static unsafe PurchaseSend SendPurchase(uint itemId, ulong listingId)
    {
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null || proxy->SearchItemId != itemId) return PurchaseSend.Gone;
        var listings = proxy->Listings;
        int count = (int)Math.Min(proxy->ListingCount, (uint)listings.Length);
        for (int i = 0; i < count; i++)
        {
            if (listings[i].ListingId != listingId) continue;
            fixed (MarketBoardListing* l = &listings[i])
            {
                if (!proxy->SetLastPurchasedItem(l)) return PurchaseSend.Refused;
            }
            proxy->SendPurchaseRequestPacket();
            return PurchaseSend.Sent;
        }
        return PurchaseSend.Gone;
    }

    /// <summary>Waits (on the framework thread) until cond holds; with settleMs it must hold that long.</summary>
    private static async Task<bool> WaitFor(Func<bool> cond, CancellationToken ct, int timeoutMs, int settleMs = 0)
    {
        var start = DateTime.Now;
        DateTime? okSince = null;
        while ((DateTime.Now - start).TotalMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (cond())
            {
                okSince ??= DateTime.Now;
                if ((DateTime.Now - okSince.Value).TotalMilliseconds >= settleMs) return true;
            }
            else okSince = null;
            await Services.Framework.DelayTicks(1, ct);
        }
        return false;
    }

    private void Say(string text)
    {
        Status = text;
        Services.Log.Information(text);
        Services.Chat.Print($"[AetherMarket] {text}");
    }

    // ------------------------------------------------------------------ IPC (Lifestream, vnavmesh)

    public static class Ipc
    {
        private static T? Call<T>(string name, Func<Dalamud.Plugin.Ipc.ICallGateSubscriber<T>, T> f)
        {
            try { return f(Services.PluginInterface.GetIpcSubscriber<T>(name)); }
            catch { return default; }
        }

        public static bool LifestreamAvailable() =>
            Services.PluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").HasFunction;
        public static bool LifestreamBusy() => Call<bool>("Lifestream.IsBusy", s => s.InvokeFunc());
        public static void LifestreamAbort()
        {
            try { Services.PluginInterface.GetIpcSubscriber<object>("Lifestream.Abort").InvokeAction(); } catch { }
        }
        public static bool CanVisitSameDc(string world)
        {
            try { return Services.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC").InvokeFunc(world); }
            catch { return false; }
        }
        public static bool CanVisitCrossDc(string world)
        {
            try { return Services.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitCrossDC").InvokeFunc(world); }
            catch { return false; }
        }
        public static bool TeleportAndChangeWorld(string world, bool crossDc, int gatewayAetheryte)
        {
            try
            {
                Services.PluginInterface.GetIpcSubscriber<string, bool, string?, bool, int?, bool?, bool?, object>("Lifestream.TPAndChangeWorld")
                    .InvokeAction(world, crossDc, null, true, gatewayAetheryte, false, false);
                return true;
            }
            catch (Exception ex) { Services.Log.Warning($"Lifestream.TPAndChangeWorld failed: {ex.Message}"); return false; }
        }
        public static bool ChangeWorld(string world)
        {
            try { return Services.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.ChangeWorld").InvokeFunc(world); }
            catch (Exception ex) { Services.Log.Warning($"Lifestream.ChangeWorld failed: {ex.Message}"); return false; }
        }
        public static bool Teleport(uint aetheryte)
        {
            try { return Services.PluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport").InvokeFunc(aetheryte, 0); }
            catch (Exception ex) { Services.Log.Warning($"Lifestream.Teleport failed: {ex.Message}"); return false; }
        }

        public static bool NavAvailable() =>
            Services.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").HasFunction;
        public static bool NavReady() => Call<bool>("vnavmesh.Nav.IsReady", s => s.InvokeFunc());
        public static bool NavMoving() =>
            Call<bool>("vnavmesh.Path.IsRunning", s => s.InvokeFunc()) || Call<bool>("vnavmesh.SimpleMove.PathfindInProgress", s => s.InvokeFunc());
        public static bool PathTo(Vector3 to)
        {
            try { return Services.PluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo").InvokeFunc(to, false); }
            catch (Exception ex) { Services.Log.Warning($"vnavmesh pathfind failed: {ex.Message}"); return false; }
        }
        public static void NavStop()
        {
            try { Services.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction(); } catch { }
        }
    }
}
