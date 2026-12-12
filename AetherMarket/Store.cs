using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AetherMarket;

/// <summary>One other seller's listing, as seen the last time Compare Prices ran for an item.</summary>
public class SeenOffer
{
    public ulong ListingId { get; set; }
    public ulong RetainerId { get; set; }
    public string RetainerName { get; set; } = "";
    public int Price { get; set; }
    public int Quantity { get; set; }
    public bool IsHq { get; set; }
    public bool IsMine { get; set; }
}

public class SeenSale
{
    public int Price { get; set; }
    public bool IsHq { get; set; }
    /// <summary>When it sold (your time), when that's known.</summary>
    public DateTime? At { get; set; }
}

/// <summary>The last market snapshot for one of your items (key = "itemId:hq" of your listing).</summary>
public class ItemMarket
{
    public uint ItemId { get; set; }
    public bool IsHq { get; set; }
    public string Name { get; set; } = "";
    public string Retainer { get; set; } = "";
    public int MyPrice { get; set; }
    public int MyQuantity { get; set; }
    public DateTime Captured { get; set; }
    public List<SeenOffer> Offers { get; set; } = new();
    public List<SeenSale> Sales { get; set; } = new();
    /// <summary>Came from Universalis (not seen in-game by you).</summary>
    public bool FromUniversalis { get; set; }
}

/// <summary>One item's result in one run.</summary>
public class RunEntry
{
    public string Retainer { get; set; } = "";
    public string Name { get; set; } = "";
    public uint ItemId { get; set; }
    public bool IsHq { get; set; }
    public int Quantity { get; set; }
    public int OldPrice { get; set; }
    public int? NewPrice { get; set; }
    public int? Lowest { get; set; }
    public RowState State { get; set; }
    public string Note { get; set; } = "";
    public DateTime Time { get; set; }

    public bool Changed => NewPrice is int n && n != OldPrice;
}

/// <summary>What happened with one retainer's venture on a run.</summary>
public class VentureEntry
{
    public string Retainer { get; set; } = "";
    public bool Ok { get; set; }
    public string Result { get; set; } = "";
    public DateTime Time { get; set; }
}

/// <summary>Gil taken from one retainer on a run (while checking its sale history).</summary>
public class GilEntry
{
    public string Retainer { get; set; } = "";
    public long Amount { get; set; }
    public DateTime Time { get; set; }
}

/// <summary>One retainer's Sale History, read on a run into the sales ledger.</summary>
public class HistoryCheck
{
    public string Retainer { get; set; } = "";
    /// <summary>Sales the window listed.</summary>
    public int Rows { get; set; }
    /// <summary>Of those, sales the ledger didn't have yet.</summary>
    public int NewSales { get; set; }
    /// <summary>A few of the items, newest first, for the History page.</summary>
    public List<string> Items { get; set; } = new();
    public DateTime Time { get; set; }
}

/// <summary>One press of Start, and everything it checked.</summary>
public class RunRecord
{
    public DateTime Started { get; set; }
    public DateTime? Ended { get; set; }
    public string Outcome { get; set; } = "";
    public List<RunEntry> Entries { get; set; } = new();
    public List<VentureEntry> Ventures { get; set; } = new();
    public List<GilEntry> Gil { get; set; } = new();
    public List<HistoryCheck> SaleHistory { get; set; } = new();
    /// <summary>Did anything worth keeping in the History list.</summary>
    public bool HasAnything => Entries.Count > 0 || Ventures.Count > 0 || Gil.Count > 0 || SaleHistory.Count > 0;
    /// <summary>Retainers this run did something with.</summary>
    public int RetainerCount => Entries.Select(e => e.Retainer).Concat(Ventures.Select(v => v.Retainer))
                                       .Concat(Gil.Select(g => g.Retainer)).Concat(SaleHistory.Select(h => h.Retainer)).Distinct().Count();

    public long GilWithdrawn => Gil.Sum(g => g.Amount);
    public int Count(RowState s) => Entries.Count(e => e.State == s);
    public int ChangedCount => Entries.Count(e => e.Changed);
    public long GilDelta => Entries.Where(e => e.Changed).Sum(e => (long)(e.NewPrice!.Value - e.OldPrice) * Math.Max(1, e.Quantity));
}

/// <summary>
/// Bigger data kept out of the Dalamud config so saving settings stays cheap:
/// the last market snapshot per item and the run history.
/// Everything here is touched on the framework thread only.
/// </summary>
public sealed class Store
{
    private const int MaxOffersKept = 60;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string marketPath;
    private readonly string historyPath;

    public Dictionary<string, ItemMarket> Markets { get; private set; } = new();
    /// <summary>Newest first.</summary>
    public List<RunRecord> Runs { get; private set; } = new();

    public Store(string directory)
    {
        Directory.CreateDirectory(directory);
        marketPath = Path.Combine(directory, "market.json");
        historyPath = Path.Combine(directory, "history.json");
        Markets = Load<Dictionary<string, ItemMarket>>(marketPath) ?? new();
        Runs = Load<List<RunRecord>>(historyPath) ?? new();
        // Older saves can have the price window's line breaks inside item names.
        foreach (var m in Markets.Values) m.Name = ItemLookup.Clean(m.Name);
        foreach (var r in Runs) foreach (var e in r.Entries) e.Name = ItemLookup.Clean(e.Name);
        // A run that never got an end time was interrupted (game closed / plugin reloaded).
        foreach (var r in Runs.Where(r => r.Ended == null))
        {
            r.Ended = r.Entries.Count > 0 ? r.Entries.Max(e => e.Time) : r.Started;
            if (r.Outcome.Length == 0) r.Outcome = "Interrupted";
        }
    }

    public void RecordMarket(string key, ItemMarket m)
    {
        m.Offers = m.Offers.OrderBy(o => o.Price).Take(MaxOffersKept).ToList();
        Markets[key] = m;
    }

    public RunRecord BeginRun()
    {
        var r = new RunRecord { Started = DateTime.Now };
        Runs.Insert(0, r);
        return r;
    }

    public void EndRun(RunRecord r, string outcome, int keep)
    {
        r.Ended = DateTime.Now;
        r.Outcome = outcome;
        if (!r.HasAnything) Runs.Remove(r); // e.g. "open the bell first": nothing to show
        if (Runs.Count > keep) Runs.RemoveRange(keep, Runs.Count - keep);
        SaveAll();
    }

    public void SaveAll()
    {
        Save(marketPath, Markets);
        Save(historyPath, Runs);
    }

    public void SaveHistory() => Save(historyPath, Runs);

    private DateTime? marketsDirtySince;

    /// <summary>Save market data a few seconds from now (market board pages arrive in bursts).</summary>
    public void SaveMarketsSoon() => marketsDirtySince ??= DateTime.Now;

    /// <summary>Call regularly; writes market.json once things have been quiet for a few seconds.</summary>
    public void Tick()
    {
        if (marketsDirtySince is DateTime t && (DateTime.Now - t).TotalSeconds >= 5)
        {
            marketsDirtySince = null;
            Save(marketPath, Markets);
        }
    }

    private static T? Load<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, $"Couldn't read {Path.GetFileName(path)}; starting fresh");
            return null;
        }
    }

    // Writes happen one after another on a background thread, so a megabyte of market data doesn't hold up a frame.
    private static readonly object WriteGate = new();
    private static System.Threading.Tasks.Task writes = System.Threading.Tasks.Task.CompletedTask;

    /// <summary>
    /// The data is turned into bytes here and now (it's only safe to read on this thread); writing them to disk is
    /// queued. Saves of one file stay in the order they were asked for.
    /// </summary>
    private static void Save<T>(string path, T value)
    {
        byte[] bytes;
        try { bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json); }
        catch (Exception ex)
        {
            Services.Log.Error(ex, $"Couldn't save {Path.GetFileName(path)}");
            return;
        }
        lock (WriteGate)
            writes = writes.ContinueWith(_ =>
            {
                try
                {
                    var tmp = path + ".tmp";
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, path, true);
                }
                catch (Exception ex) { Services.Log.Error(ex, $"Couldn't save {Path.GetFileName(path)}"); }
            }, System.Threading.Tasks.TaskScheduler.Default);
    }

    /// <summary>Waits until everything queued is on disk (when the plugin unloads).</summary>
    public static void Flush()
    {
        System.Threading.Tasks.Task pending;
        lock (WriteGate) pending = writes;
        try { pending.Wait(TimeSpan.FromSeconds(10)); }
        catch (Exception ex) { Services.Log.Error(ex, "Couldn't finish saving"); }
    }
}
