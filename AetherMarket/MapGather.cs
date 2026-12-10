using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using AetherMarket.Profit;

namespace AetherMarket;

/// <summary>
/// Hands a timeworn map to the Gather &amp; Chill plugin, which travels and gathers it, and follows how that goes.
///
/// Gather &amp; Chill doesn't look at the map allowance: without one it would go round the nodes for ever. So the game is
/// asked first, every time (the same question its Timers window asks), and again now and then while it gathers.
/// </summary>
public sealed class MapGather
{
    private const string Owner = "AetherMarket";
    private const uint MinerJob = 16, BotanistJob = 17;

    private readonly Configuration cfg;
    private readonly Errands trips;
    private readonly ProfitBoard board;

    // ---- putting it up for sale afterwards
    private uint toList;
    private DateTime toListSince;
    private bool listing;

    // ---- the allowance
    private DateTime asked = DateTime.MinValue;
    /// <summary>When the next map can be gathered, as the game last said. Null = it hasn't yet.</summary>
    private DateTime? next;
    /// <summary>The game has answered since we last asked.</summary>
    private bool answered;

    // ---- what's being gathered
    private uint wanted;
    private DateTime wantedSince;
    private Guid job;
    private string? blocked;
    private DateTime blockedAt = DateTime.MinValue;

    /// <summary>The map being started or gathered, or the last one that was.</summary>
    public uint Item { get; private set; }
    public string Status { get; private set; } = "";
    public bool Failed { get; private set; }

    public MapGather(Configuration cfg, Errands trips, ProfitBoard board)
    {
        this.cfg = cfg;
        this.trips = trips;
        this.board = board;
    }

    public void Dispose() { }

    /// <summary>After a map is gathered, go to a summoning bell and put it up for sale.</summary>
    public bool ListAfter
    {
        get => cfg.MapListAfter;
        set { cfg.MapListAfter = value; cfg.Save(); }
    }

    public bool Working => wanted != 0 || job != Guid.Empty || toList != 0 || listing;
    /// <summary>About to need the character (starting a job, or waiting to list): errands don't set off meanwhile.</summary>
    public bool Holding => wanted != 0 || toList != 0;
    public bool AllowanceKnown => next != null;
    public TimeSpan UntilNext => next is { } n && n > DateTime.UtcNow ? n - DateTime.UtcNow : TimeSpan.Zero;

    // ------------------------------------------------------------------ the allowance

    private unsafe void Ask()
    {
        var ui = UIState.Instance();
        if (ui == null) return;
        asked = DateTime.UtcNow;
        answered = false;
        ui->RequestResetTimestamps();
    }

    private unsafe void ReadAllowance()
    {
        if (answered || asked == DateTime.MinValue) return;
        var ui = UIState.Instance();
        if (ui == null) return;
        long at = ui->GetNextMapAllowanceTimestamp();
        if (at < 0) return;                                                  // -1 until the server answers
        next = DateTime.UnixEpoch.AddSeconds(at);
        answered = true;
    }

    /// <summary>Every frame the page is open: keeps the allowance shown there up to date.</summary>
    public void Watch()
    {
        if (!Services.ClientState.IsLoggedIn) return;
        if ((DateTime.UtcNow - asked).TotalSeconds >= 60) Ask();
        ReadAllowance();
    }

    // ------------------------------------------------------------------ starting

    /// <summary>Null if this map can be gathered now, otherwise why not.</summary>
    public string? WhyNot(uint map)
    {
        if (DateTime.Now - blockedAt > TimeSpan.FromMilliseconds(500))
        {
            blockedAt = DateTime.Now;
            blocked = Blocked();
        }
        return blocked ?? WhyNotThis(map);
    }

    private string? Blocked()
    {
        if (!Installed) return "Gather & Chill isn't installed or turned on";
        if (Working) return "A map is already being gathered";
        if (Busy()) return "Gather & Chill is already gathering";
        return trips.WhyCantLeave();
    }

    private string? WhyNotThis(uint map)
    {
        if (next != null && UntilNext > TimeSpan.Zero) return $"No allowance yet: the next map can be gathered in {Span(UntilNext)}";
        if (Carried(map)) return "You already carry one, and the game only lets you hold one of each. Sell or store it first";
        if (board.Data?.GatheredMaps.TryGetValue(map, out var level) != true) return "This map can't be gathered";
        var (miner, botanist) = Levels();
        if (Math.Max(miner, botanist) < level) return $"Needs a level {level} miner or botanist";
        return null;
    }

    public void Gather(uint map)
    {
        if (Working) return;
        blockedAt = DateTime.MinValue;
        if (WhyNot(map) is { } why) { Say(why, failed: true); return; }
        blockedAt = DateTime.MinValue;
        wanted = Item = map;
        wantedSince = DateTime.UtcNow;
        Failed = false;
        Status = "Checking your map allowance…";
        Ask();
    }

    public void Stop()
    {
        if (wanted != 0) { wanted = 0; Say("Stopped", failed: true); }
        if (toList != 0) { toList = 0; Say("Stopped: the map is in your bags, not listed", failed: true); }
        if (listing) trips.Stop();
        if (job == Guid.Empty) return;
        try { Services.PluginInterface.GetIpcSubscriber<string, Guid, bool>("GatherChill.CancelJob").InvokeFunc(Owner, job); }
        catch (Exception ex) { Services.Log.Warning(ex, "Couldn't stop Gather & Chill"); }
    }

    // ------------------------------------------------------------------ following it

    /// <summary>Once a second, before errands get to look for something to do.</summary>
    public void Tick()
    {
        if (!Services.ClientState.IsLoggedIn) { next = null; asked = DateTime.MinValue; answered = false; wanted = 0; toList = 0; }
        ReadAllowance();
        if (wanted != 0) TryStart();
        else if (job != Guid.Empty) Follow();
        else if (toList != 0) TryList();
    }

    /// <summary>The map is in your bags: as soon as the character is free, off to a bell with it.</summary>
    private void TryList()
    {
        uint map = toList;
        var name = board.Data?.Name(map) ?? "map";
        if (!Carried(map)) { toList = 0; Say($"Gathered a {name}, but it isn't in your bags any more, so it wasn't listed", failed: true); return; }
        if (trips.ListGathered(map, name, board.MapPrice(map), (note, failed) =>
            {
                listing = false;
                Say($"{name}: {note}", failed);
            }))
        {
            toList = 0;
            listing = true;
            Status = $"Gathered a {name}. Taking it to a summoning bell to list it";
        }
        else if ((DateTime.UtcNow - toListSince).TotalMinutes >= 10)
        {
            toList = 0;
            Say($"Gathered a {name}. It's in your bags: your character wasn't free to go and list it", failed: true);
        }
    }

    private void TryStart()
    {
        if (!answered)
        {
            if ((DateTime.UtcNow - wantedSince).TotalSeconds < 15) return;
            wanted = 0;
            Say("The game didn't say whether you have a map allowance. Try again in a moment", failed: true);
            return;
        }
        uint map = wanted;
        wanted = 0;                                                          // or it would count as already gathering
        if ((Blocked() ?? WhyNotThis(map)) is { } why) { Say(why, failed: true); return; }

        // With just one of the two high enough, it has to be a place for that one.
        int level = board.Data!.GatheredMaps[map];
        var (miner, botanist) = Levels();
        uint only = miner < level ? BotanistJob : botanist < level ? MinerJob : 0;
        try
        {
            var pi = Services.PluginInterface;
            var (result, id, message) = only == 0
                ? pi.GetIpcSubscriber<string, uint, int, (int, Guid, string)>("GatherChill.StartJob").InvokeFunc(Owner, map, 1)
                : pi.GetIpcSubscriber<string, uint, int, uint, (int, Guid, string)>("GatherChill.StartJobForJob").InvokeFunc(Owner, map, 1, only);
            if (result != 0) { Say($"Gather & Chill can't start: {message}", failed: true); return; }
            job = id;
            Say($"Gather & Chill is getting a {board.Data!.Name(map)}");
        }
        catch (Exception ex)
        {
            Services.Log.Warning(ex, "Couldn't start Gather & Chill");
            Say("Gather & Chill didn't take the job. It may need an update", failed: true);
        }
    }

    private void Follow()
    {
        (int State, int Got, int Wanted, string Message) now;
        try { now = Services.PluginInterface.GetIpcSubscriber<Guid, (int, int, int, string)>("GatherChill.GetJob").InvokeFunc(job); }
        catch (Exception ex)
        {
            Services.Log.Debug($"GatherChill.GetJob failed: {ex.Message}");
            now = (0, 0, 0, "");
        }
        var name = board.Data?.Name(Item) ?? "map";
        switch (now.State)
        {
            case 1:                                                          // running
                Status = $"Gather & Chill is getting a {name}";
                if (now.Got == 0 && answered && UntilNext > TimeSpan.Zero)
                {
                    Services.Log.Information("The map allowance is used up, so Gather & Chill is stopped");
                    Stop();
                }
                else if ((DateTime.UtcNow - asked).TotalSeconds >= 60) Ask();
                break;
            case 2: Status = "Gather & Chill is finishing up"; break;
            case 3:
                Done($"Gathered a {name}", false);
                if (cfg.MapListAfter) { toList = Item; toListSince = DateTime.UtcNow; }
                break;
            case 4 or 5: Done(UntilNext > TimeSpan.Zero ? "Stopped: your map allowance is used up" : now.State == 5 ? "Gathering stopped" : $"Didn't get a {name}: {now.Message}", true); break;
            default: Done("Lost track of Gather & Chill: it was reloaded or turned off", true); break;
        }

        void Done(string text, bool failed)
        {
            job = Guid.Empty;
            Ask();
            Say(text, failed);
        }
    }

    private void Say(string text, bool failed = false)
    {
        Status = text;
        Failed = failed;
        Services.Log.Information($"Maps: {text}");
        Services.Chat.Print($"[AetherMarket] {text}.");
    }

    // ------------------------------------------------------------------ odds and ends

    public static string Span(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} min";

    private static bool Installed => Services.PluginInterface.InstalledPlugins.Any(p => p.InternalName == "GatherChill" && p.IsLoaded);

    /// <summary>Gather &amp; Chill has the character, whoever started it.</summary>
    public static bool Busy()
    {
        try
        {
            var s = Services.PluginInterface.GetIpcSubscriber<bool>("GatherChill.IsBusy");
            return s.HasFunction && s.InvokeFunc();
        }
        catch { return false; }
    }

    private static unsafe bool Carried(uint map)
    {
        var im = InventoryManager.Instance();
        return im != null && im->GetInventoryItemCount(map) > 0;
    }

    private static (int Miner, int Botanist) Levels()
    {
        var jobs = Services.Data.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>();
        int Level(uint id) => Services.PlayerState.IsLoaded && jobs.GetRowOrDefault(id) is { } j ? Services.PlayerState.GetClassJobLevel(j) : 0;
        return (Level(MinerJob), Level(BotanistJob));
    }
}
