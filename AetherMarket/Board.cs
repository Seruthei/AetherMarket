using System;
using System.Collections.Generic;
using System.Linq;

namespace AetherMarket;

public enum RowState
{
    Pending,       // not reached yet this run
    Checking,      // the cursor is on it right now
    Repriced,      // price changed
    Cheapest,      // already lowest
    NoCompetition, // nobody else sells it
    Flagged,       // a guard tripped
    Ignored,       // user rule says leave it
    Skipped,       // e.g. reprice limit reached
    Error,         // timeout / no data
    Gone,          // was listed last time, not anymore (sold or pulled)
}

public enum Freshness { Fresh, Stale, Never }

[Serializable]
public class SavedListing
{
    public string Name { get; set; } = "";
    public uint ItemId { get; set; }
    public bool IsHq { get; set; }
    public int Quantity { get; set; }
    public int Price { get; set; }
    public int? Lowest { get; set; }
    public DateTime? LastChecked { get; set; }
    public DateTime? LastRepriced { get; set; }
    public string LastNote { get; set; } = "";
    /// <summary>The first bell visit that saw this listing up. A reprice doesn't reset it.</summary>
    public DateTime? FirstSeen { get; set; }
}

public class ListingRow
{
    public int Slot;
    public string Name = "";
    public uint ItemId;
    public bool IsHq;
    public int Quantity;
    public int OldPrice;
    public int? NewPrice;
    public int? Lowest;
    public RowState State = RowState.Pending;
    public string Note = "";
    public DateTime? LastChecked;
    public DateTime? LastRepriced;
    public bool TouchedThisRun;
    /// <summary>Already recorded as gone (sold or pulled), so it isn't recorded twice.</summary>
    public bool SaleReported;
    public DateTime? FirstSeen;

    public int ShownPrice => NewPrice ?? OldPrice;

    public SavedListing ToSaved() => new()
    {
        Name = Name, ItemId = ItemId, IsHq = IsHq, Quantity = Quantity, Price = ShownPrice,
        Lowest = Lowest, LastChecked = LastChecked, LastRepriced = LastRepriced, LastNote = Note, FirstSeen = FirstSeen ?? DateTime.Now,
    };

    public static ListingRow FromSaved(SavedListing s, int slot) => new()
    {
        Slot = slot, Name = ItemLookup.Clean(s.Name), ItemId = s.ItemId, IsHq = s.IsHq, Quantity = s.Quantity,
        OldPrice = s.Price, Lowest = s.Lowest, LastChecked = s.LastChecked, LastRepriced = s.LastRepriced,
        Note = s.LastNote, State = RowState.Pending, FirstSeen = s.FirstSeen,
    };
}

public enum SectionState { Waiting, Active, Done, Skipped }

public class RetainerSection
{
    public ulong Id;
    public string Name = "";
    public int ListedCount;
    public SectionState State = SectionState.Waiting;
    public string SkipReason = "";
    public List<ListingRow> Rows = new();

    public int DoneCount => Rows.Count(r => r.TouchedThisRun && r.State != RowState.Checking);
    public int Count(RowState s) => Rows.Count(r => r.State == s);
}

/// <summary>What the main window draws: one section per retainer, rows in listing order.</summary>
public class Board
{
    private readonly object gate = new();
    public List<RetainerSection> Sections { get; } = new();
    public (int Section, int Slot)? Cursor { get; private set; }
    public DateTime? RunStarted { get; private set; }

    public object Lock => gate;

    /// <summary>Loads saved listings so the board shows something before the run reaches each retainer.</summary>
    public void LoadSaved(Configuration cfg, IEnumerable<RetainerInfo> retainers)
    {
        lock (gate)
        {
            Sections.Clear();
            foreach (var r in retainers)
            {
                cfg.RetainerNames[r.Id] = r.Name;
                var sec = new RetainerSection { Id = r.Id, Name = r.Name, ListedCount = r.MarketCount };
                if (cfg.Listings.TryGetValue(r.Id, out var saved))
                    sec.Rows = saved.Select((s, i) => ListingRow.FromSaved(s, i)).ToList();
                Sections.Add(sec);
            }
        }
    }

    /// <summary>
    /// Resets rows for a new run. Sections outside the run keep their last results.
    /// keepResults (targeted runs that only re-check a few items): rows keep their last
    /// result on screen and only the items actually re-checked change.
    /// </summary>
    public void BeginRun(Func<RetainerSection, bool> include, bool keepResults)
    {
        lock (gate)
        {
            RunStarted = DateTime.Now;
            foreach (var s in Sections)
            {
                if (!include(s)) continue;
                s.State = SectionState.Waiting;
                s.SkipReason = "";
                // "Sold / pulled" rows are shown for the run that noticed them, then dropped.
                if (s.Rows.RemoveAll(r => r.State == RowState.Gone) > 0)
                    for (int i = 0; i < s.Rows.Count; i++) s.Rows[i].Slot = i;
                foreach (var r in s.Rows)
                {
                    r.TouchedThisRun = false;
                    if (keepResults) continue;
                    r.State = RowState.Pending;
                    r.NewPrice = null;
                }
            }
        }
    }

    public void EndRun()
    {
        lock (gate) Cursor = null;
    }

    public RetainerSection Section(ulong id, string name)
    {
        lock (gate)
        {
            var s = Sections.FirstOrDefault(x => x.Id == id);
            if (s == null)
            {
                s = new RetainerSection { Id = id, Name = name };
                Sections.Add(s);
            }
            return s;
        }
    }

    public void SetActive(RetainerSection s, int listedCount)
    {
        lock (gate)
        {
            s.State = SectionState.Active;
            s.ListedCount = listedCount;
        }
    }

    public void Skip(RetainerSection s, string why)
    {
        lock (gate)
        {
            s.State = SectionState.Skipped;
            s.SkipReason = why;
        }
    }

    /// <summary>Puts the cursor on slot N before we know what item is there.</summary>
    public void MarkChecking(RetainerSection s, int slot)
    {
        lock (gate)
        {
            Cursor = (Sections.IndexOf(s), slot);
            // Show a placeholder so the cursor is visible even before the item is read.
            if (slot < s.Rows.Count && !s.Rows[slot].TouchedThisRun)
                s.Rows[slot].State = RowState.Checking;
        }
    }

    /// <summary>
    /// The price window told us which item is in slot N. Reuse the saved row for
    /// that item (keeps its history) and move it into place, or add a new one.
    /// </summary>
    public ListingRow Bind(RetainerSection s, int slot, string name, bool hq, uint itemId, int qty, int price)
    {
        lock (gate)
        {
            // Undo the placeholder if the saved row at this slot turns out to be a different item.
            if (slot < s.Rows.Count && !s.Rows[slot].TouchedThisRun && s.Rows[slot].State == RowState.Checking)
                s.Rows[slot].State = RowState.Pending;

            // Checked again in the same run (approved, retried, "check next"): the row already in that slot.
            int idx = slot < s.Rows.Count && s.Rows[slot].TouchedThisRun && s.Rows[slot].IsHq == hq &&
                      string.Equals(s.Rows[slot].Name, name, StringComparison.OrdinalIgnoreCase) ? slot : -1;
            if (idx < 0)
                idx = s.Rows.FindIndex(r => !r.TouchedThisRun && r.IsHq == hq &&
                                            string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
            ListingRow row;
            if (idx >= 0)
            {
                row = s.Rows[idx];
                s.Rows.RemoveAt(idx);
            }
            else
            {
                row = new ListingRow { FirstSeen = DateTime.Now };
            }
            row.Slot = slot;
            row.Name = name;
            row.IsHq = hq;
            row.ItemId = itemId;
            row.Quantity = qty;
            row.OldPrice = price;
            row.NewPrice = null;
            row.State = RowState.Checking;
            row.TouchedThisRun = true;
            s.Rows.Insert(Math.Min(slot, s.Rows.Count), row);
            for (int i = 0; i < s.Rows.Count; i++) s.Rows[i].Slot = i;
            Cursor = (Sections.IndexOf(s), slot);
            return row;
        }
    }

    public void Finish(ListingRow row, RowState state, string note, int? newPrice = null, int? lowest = null, bool checkedMarket = true)
    {
        lock (gate)
        {
            row.State = state;
            row.Note = note;
            row.NewPrice = newPrice;
            if (lowest.HasValue) row.Lowest = lowest;
            else if (state == RowState.NoCompetition) row.Lowest = null; // don't show last run's lowest next to "no competition"
            if (checkedMarket) row.LastChecked = DateTime.Now;
            if (state == RowState.Repriced) row.LastRepriced = DateTime.Now;
        }
    }

    /// <summary>
    /// A flag was settled from the listings page (e.g. by ignoring a listing): flagged rows of that item
    /// on that retainer take the new result without waiting for the next check.
    /// </summary>
    public void Settle(Configuration cfg, string retainer, string name, bool hq, RowState state, string note, int? lowest)
    {
        lock (gate)
        {
            foreach (var s in Sections.Where(s => string.Equals(s.Name, retainer, StringComparison.OrdinalIgnoreCase)))
            {
                bool any = false;
                foreach (var r in s.Rows.Where(r => r.State == RowState.Flagged && r.IsHq == hq &&
                                                    string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    r.State = state;
                    r.Note = note;
                    if (lowest.HasValue) r.Lowest = lowest;
                    any = true;
                }
                if (any && cfg.Listings.TryGetValue(s.Id, out var saved))
                    foreach (var l in saved.Where(l => l.IsHq == hq && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        l.LastNote = note;
                        if (lowest.HasValue) l.Lowest = lowest;
                    }
            }
        }
    }

    /// <summary>
    /// The game's exact list of what this retainer has up (its sell list is open): saved rows beyond that, per item,
    /// are leftovers (it sold, or a duplicate row), so drop the ones seen longest ago before the pass starts.
    /// Returns how many were dropped.
    /// </summary>
    public int TrimToLive(RetainerSection s, Configuration cfg, IReadOnlyList<(uint ItemId, bool Hq)> live)
    {
        int dropped = 0;
        lock (gate)
        {
            var have = live.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            foreach (var g in s.Rows.Where(r => r.ItemId != 0 && !r.TouchedThisRun).GroupBy(r => (r.ItemId, r.IsHq)).ToList())
            {
                int keep = have.TryGetValue(g.Key, out var n) ? n : 0;
                int touched = s.Rows.Count(r => r.TouchedThisRun && r.ItemId == g.Key.ItemId && r.IsHq == g.Key.IsHq);
                var extra = g.OrderByDescending(r => r.LastChecked ?? DateTime.MinValue).Skip(Math.Max(0, keep - touched)).ToList();
                // Not listed at all any more: leave those for the pass (it marks them sold/pulled and reports them).
                if (keep == 0) continue;
                foreach (var r in extra) { s.Rows.Remove(r); dropped++; }
            }
            if (dropped > 0)
            {
                for (int i = 0; i < s.Rows.Count; i++) s.Rows[i].Slot = i;
                if (cfg.Listings.TryGetValue(s.Id, out var saved))
                    cfg.Listings[s.Id] = s.Rows.Select(r => r.ToSaved()).ToList();
            }
        }
        return dropped;
    }

    /// <summary>A listing sold (the game said so while you were online): take its saved row off that retainer.</summary>
    public void DropSold(Configuration cfg, string retainer, uint itemId, bool hq)
    {
        lock (gate)
        {
            var sec = Sections.FirstOrDefault(x => x.Name == retainer);
            if (sec != null && !sec.Rows.Any(r => r.State == RowState.Checking))
            {
                var row = sec.Rows.Where(r => r.ItemId == itemId && r.IsHq == hq && !r.TouchedThisRun)
                                  .OrderBy(r => r.LastChecked ?? DateTime.MinValue).FirstOrDefault()
                          ?? sec.Rows.Where(r => r.ItemId == itemId && r.IsHq == hq).OrderBy(r => r.LastChecked ?? DateTime.MinValue).FirstOrDefault();
                if (row != null)
                {
                    row.SaleReported = true;
                    sec.Rows.Remove(row);
                    for (int i = 0; i < sec.Rows.Count; i++) sec.Rows[i].Slot = i;
                }
            }
            var rid = cfg.RetainerNames.FirstOrDefault(kv => kv.Value == retainer).Key;
            if (rid != 0 && cfg.Listings.TryGetValue(rid, out var saved))
            {
                var l = saved.Where(x => x.ItemId == itemId && x.IsHq == hq).OrderBy(x => x.LastChecked ?? DateTime.MinValue).FirstOrDefault();
                if (l != null) saved.Remove(l);
            }
        }
        cfg.Save();
    }

    /// <summary>
    /// Per item, keep no more rows than the game lists (the best-ranked ones first) and drop the rest: leftover
    /// duplicates. Items the game doesn't list at all are left alone (a pass reports those as sold).
    /// </summary>
    public static List<T> ExtrasBeyondLive<T>(IEnumerable<T> rows, Func<T, (uint ItemId, bool Hq)> key,
                                              Func<IEnumerable<T>, IOrderedEnumerable<T>> best,
                                              IReadOnlyList<(uint ItemId, bool Hq)> live)
    {
        var have = live.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var extra = new List<T>();
        foreach (var g in rows.Where(r => key(r).ItemId != 0).GroupBy(key))
            if (have.TryGetValue(g.Key, out var n) && n > 0)
                extra.AddRange(best(g).Skip(n));
        return extra;
    }

    /// <summary>
    /// Called when a retainer pass ends. Anything not seen was sold or pulled. <paramref name="live"/> is the
    /// game's list of this retainer's listings (its sell list still open), used to drop leftover duplicate rows.
    /// </summary>
    public void CompleteSection(RetainerSection s, Configuration cfg, bool fullPass,
                                IReadOnlyList<(uint ItemId, bool Hq)>? live = null)
    {
        List<ListingRow> gone;
        int trimmed = 0;
        lock (gate)
        {
            s.State = SectionState.Done;
            if (live != null)
            {
                var extra = ExtrasBeyondLive(s.Rows.Where(r => r.State != RowState.Gone), r => (r.ItemId, r.IsHq),
                    g => g.OrderByDescending(r => r.TouchedThisRun).ThenByDescending(r => r.LastChecked ?? DateTime.MinValue),
                    live);
                foreach (var r in extra) { s.Rows.Remove(r); trimmed++; }
                if (trimmed > 0) for (int i = 0; i < s.Rows.Count; i++) s.Rows[i].Slot = i;
            }
            if (fullPass)
            {
                foreach (var r in s.Rows.Where(r => !r.TouchedThisRun))
                {
                    r.State = RowState.Gone;
                    r.Note = "No longer listed (sold or pulled)";
                }
            }
            gone = s.Rows.Where(r => r.State == RowState.Gone && !r.SaleReported).ToList();
            foreach (var r in gone) r.SaleReported = true;
            // A leftover copy of an item that's still listed here (a duplicate saved row) didn't sell: don't report it.
            var stillListed = s.Rows.Where(r => r.TouchedThisRun && r.State != RowState.Gone)
                                    .Select(r => (r.Name.ToLowerInvariant(), r.IsHq)).ToHashSet();
            gone = gone.Where(r => !stillListed.Contains((r.Name.ToLowerInvariant(), r.IsHq))).ToList();
            cfg.Listings[s.Id] = s.Rows
                .Where(r => r.State != RowState.Gone && (r.TouchedThisRun || !fullPass))
                .Select(r => r.ToSaved()).ToList();
            if (fullPass) cfg.DropSoldPriceWars();                       // a paused item that sold is free again
            Cursor = null;
        }
        cfg.Save();
        if (trimmed > 0) Services.Log.Information($"{s.Name}: dropped {trimmed} duplicate saved row(s) the game lists only once");
        // Gone listings go into the sales ledger (a sale notice or Sale History seen for them already is merged).
        if (gone.Count > 0) Sales.RecordGone(s.Name, gone);
    }

    /// <summary>Saved rows hold exactly what the game lists (same items, same counts).</summary>
    public static bool MatchesLive(IEnumerable<SavedListing> saved, IReadOnlyList<(uint ItemId, bool Hq)> live)
    {
        var a = saved.Select(l => (l.ItemId, l.IsHq)).OrderBy(x => x.ItemId).ThenBy(x => x.IsHq).ToList();
        var b = live.OrderBy(x => x.ItemId).ThenBy(x => x.Hq).ToList();
        return a.Count == b.Count && a.SequenceEqual(b);
    }

    public static Freshness FreshnessOf(DateTime? lastChecked, Configuration cfg)
    {
        if (lastChecked is not DateTime t) return Freshness.Never;
        return (DateTime.Now - t).TotalHours >= cfg.StaleAfterHours ? Freshness.Stale : Freshness.Fresh;
    }

    public static string Ago(DateTime? t)
    {
        if (t is not DateTime v) return "never";
        var a = DateTime.Now - v;
        if (a.TotalMinutes < 1) return "just now";
        if (a.TotalMinutes < 60) return $"{(int)a.TotalMinutes}m ago";
        if (a.TotalHours < 24) return $"{(int)a.TotalHours}h ago";
        return $"{(int)a.TotalDays}d ago";
    }
}
