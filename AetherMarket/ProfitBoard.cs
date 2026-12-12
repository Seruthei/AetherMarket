using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using AetherMarket.Profit;

namespace AetherMarket;

/// <summary>What's remembered about a retainer for venture amounts. Stats come from its gear while it's open, or from you.</summary>
public sealed class SavedRetainerStats
{
    public int ClassJob { get; set; }
    public int Level { get; set; }
    public int ItemLevel { get; set; }
    public int Gathering { get; set; }
    public int Perception { get; set; }
}

/// <summary>
/// Runs the "Make gil" tools: gathers what they need from the character (on the game's thread), then prices and
/// calculates in the background. Only works while its page is being looked at.
///
/// What's sent out: your home world's or data center's name, region names and item IDs (Universalis). Monster drops, desynthesis and
/// coffer contents are plain downloads from FFXIV Teamcraft's GitHub, with nothing about you in them.
/// </summary>
public sealed class ProfitBoard : IDisposable
{
    private static readonly TimeSpan KeepPrices = TimeSpan.FromMinutes(30);
    /// <summary>A month of sales hardly changes in an afternoon, so it's kept much longer than prices.</summary>
    private static readonly TimeSpan KeepMonths = TimeSpan.FromHours(6);
    /// <summary>How many rows get their last month looked at, best first.</summary>
    private const int MostMonths = 1000;

    private readonly Configuration cfg;
    private readonly ProfitMarket market = new();
    private readonly Dictionary<ToolId, (ToolResult Result, DateTime At)> results = new();
    private readonly object gate = new();
    private Task<ProfitData>? dataTask;
    private ProfitExtras? extras;
    private CancellationTokenSource? cts;
    private int run;
    private DateTime? startAt;
    private DateTime lastStart = DateTime.MinValue;
    private bool startFresh;
    private bool? far;

    public bool FarRegions => cfg.FarRegions;
    public bool Busy { get; private set; }
    /// <summary>A change is waiting to be worked out, or being worked out right now.</summary>
    public bool Working => Busy || startAt != null;
    private DateTime busySince;
    /// <summary>Busy for long enough to say so. Recalculating with prices already here takes a blink, and would only flicker.</summary>
    public bool ShowBusy => Busy && DateTime.Now - busySince > TimeSpan.FromMilliseconds(500);
    public float Progress { get; private set; }
    public string Status { get; private set; } = "";
    public List<(RetainerProfile Retainer, ToolRow? Best)> BestVentures { get; private set; } = new();

    public ProfitBoard(Configuration cfg) => this.cfg = cfg;

    public void Dispose() { cts?.Cancel(); ventureCts.Cancel(); }

    public ProfitData? Data => dataTask is { IsCompletedSuccessfully: true } t ? t.Result : null;
    public ProfitTools? Tools => Data is { } d ? new ProfitTools(d, extras, market) : null;

    public ToolId Tool
    {
        get => cfg.ProfitTool;
        set { if (cfg.ProfitTool == value) return; cfg.ProfitTool = value; cfg.Save(); startAt = null; Status = ""; Cancel(); }
    }

    public ToolSettings Settings(ToolId tool)
    {
        if (!cfg.ProfitSettings.TryGetValue(tool, out var s))
        {
            cfg.ProfitSettings[tool] = s = new ToolSettings { Job = tool == ToolId.Retainers ? 0 : -1 };
            if (tool == ToolId.GatherMaps) s.MinPerDay = 0;                  // a short list, worth seeing whole
        }
        return s;
    }

    /// <summary>A filter changed: save it and recalculate once you stop typing.</summary>
    public void Changed()
    {
        cfg.Save();
        startAt = DateTime.Now.AddMilliseconds(450);
    }

    public void Refresh() { startFresh = true; startAt = DateTime.Now; }

    public (ToolResult Result, DateTime At)? Result(ToolId tool)
    {
        lock (gate) return results.TryGetValue(tool, out var r) ? r : null;
    }

    private void Cancel()
    {
        cts?.Cancel();
        run++;
        Busy = false;
    }

    /// <summary>Called every frame the page is open (game's thread).</summary>
    public void Update()
    {
        // Europe/Oceania switched (here or in Settings): results with the old regions are out.
        if (far != cfg.FarRegions)
        {
            far = cfg.FarRegions;
            lock (gate) foreach (var t in results.Keys.Where(ProfitTools.Shops).ToList()) results.Remove(t);
            if (ProfitTools.Shops(Tool)) startAt = DateTime.Now;
        }
        // Starts once per visit to a tool, then again when its prices are old (a failure waits that long too, or for Refresh).
        if (startAt == null && !Busy && (Status.Length == 0 || DateTime.Now - lastStart > KeepPrices))
        {
            if (Result(Tool) is { } have && DateTime.Now - have.At <= KeepPrices) { Status = "Up to date"; lastStart = have.At; }
            else startAt = DateTime.Now;
        }
        if (startAt is { } at && DateTime.Now >= at)
        {
            startAt = null;
            Start(startFresh);
            startFresh = false;
        }
    }

    private void Start(bool fresh)
    {
        Cancel();
        if (Player() is not { } me) { Status = "Log in first: prices are for your home world."; lastStart = DateTime.MinValue; return; }
        lastStart = DateTime.Now;
        dataTask = dataTask is { IsFaulted: false } ? dataTask : Task.Run(() => ProfitData.Build(Services.Data.GameData));
        var tool = Tool;
        var s = Settings(tool).Copy();
        if (tool == ToolId.Doman && DomanNow() is { } d) { s.DomanRate = d.Rate; s.DomanBudget = d.Left; }
        cts = new CancellationTokenSource();
        int mine = run;
        busySince = DateTime.Now;
        Busy = true;
        Progress = 0;
        Status = "Reading the game's data…";
        var ct = cts.Token;
        _ = Task.Run(() => Work(tool, s, me, fresh ? TimeSpan.Zero : KeepPrices, mine, ct));
    }

    private async Task Work(ToolId tool, ToolSettings s, PlayerInfo me, TimeSpan keep, int mine, CancellationToken ct)
    {
        void Say(string text) { if (mine == run) Status = text; }
        try
        {
            var data = await dataTask!;
            ct.ThrowIfCancellationRequested();
            if (ProfitTools.UsesExtras(tool) && extras == null)
            {
                Say("Downloading Teamcraft's data (once a week)…");
                extras = await ProfitExtras.Load(Services.PluginInterface.GetPluginConfigDirectory(), market, ct);
                if (extras == null) { Say("Couldn't download Teamcraft's data. Refresh to try again."); return; }
            }
            var tools = new ProfitTools(data, extras, market);
            void Step(int done, int all)
            {
                if (mine != run) return;
                Progress = done / (float)Math.Max(1, all);
                Status = $"Checking prices on {me.World}… {done:N0} of {all:N0}";
            }
            var need = tools.Needs(tool, s, me).Distinct().ToList();
            int failed = await market.Load(me.World, need, keep, Step, ct);
            if (tool == ToolId.Coffers) failed += await market.Load(me.DataCenter, need, keep, null, ct);
            if (tool == ToolId.Stacks)
                failed += await market.LoadStacks(me.World, tools.StackCandidates(s, me).ToList(), keep, (done, all) =>
                {
                    if (mine != run) return;
                    Progress = done / (float)Math.Max(1, all);
                    Status = $"Reading stack sizes on {me.World}… {done:N0} of {all:N0}";
                }, ct);
            // Where to buy: every region you can shop in.
            var (buy, each) = tools.ToBuy(tool, s, me);
            var shopping = buy.Distinct().ToList();
            foreach (var place in shopping.Count > 0 ? me.Shops : Array.Empty<string>())
                failed += await market.LoadStock(place, shopping, each, keep, (done, all) =>
                {
                    if (mine != run) return;
                    Progress = done / (float)Math.Max(1, all);
                    Status = $"Looking for cheaper ones in {place.Replace('-', ' ')}… {done:N0} of {all:N0}";
                }, ct);
            List<Profit.Offer>? offers = null;
            if (tool is ToolId.Maps or ToolId.Doman)
            {
                Say("Checking listings…");
                var items = tool == ToolId.Maps ? data.TreasureMaps : tools.DomanCandidates(s, me);
                foreach (var place in me.Shops)
                {
                    if (await market.Offers(place, items, tool == ToolId.Maps ? 0 : 30, ct) is { } some) (offers ??= new()).AddRange(some);
                    else failed += items.Count;
                }
            }
            var result = tools.Build(tool, s, me, offers);
            var ventures = tool == ToolId.Retainers ? tools.BestVentures(me) : null;
            ct.ThrowIfCancellationRequested();
            lock (gate) results[tool] = (result, DateTime.Now);
            if (ventures != null) BestVentures = ventures;

            // The list is up already. Then the last month of what's on it, for the warnings about sales that come and go.
            if (ProfitTools.SellsAtHome(tool))
            {
                var check = result.Rows.OrderByDescending(r => r.Score).Take(MostMonths).SelectMany(r => r.Sells).Select(x => x.Item).Distinct().ToList();
                int missed = await market.LoadMonths(me.World, check, KeepMonths, (done, all) =>
                {
                    if (mine != run) return;
                    Progress = done / (float)Math.Max(1, all);
                    Status = $"Checking the last month of sales… {done:N0} of {all:N0}";
                }, ct);
                result = tools.Build(tool, s, me, offers);
                if (result.Rows.Count > MostMonths) result.Summary += $" Gaps in sales are checked for the best {MostMonths:N0}.";
                ventures = tool == ToolId.Retainers ? tools.BestVentures(me) : null;
                ct.ThrowIfCancellationRequested();
                lock (gate) results[tool] = (result, DateTime.Now);
                if (ventures != null) BestVentures = ventures;
                if (missed > 0 && failed == 0) { Say($"{missed:N0} couldn't be checked for gaps in sales: Universalis didn't answer. Refresh to try again."); return; }
            }
            Say(failed > 0 ? $"{failed:N0} prices are missing: Universalis didn't answer for them. Refresh to try again." : "Up to date");
        }
        catch (OperationCanceledException) { /* you moved on */ }
        catch (Exception ex)
        {
            Services.Log.Warning(ex, $"Make gil: {tool} failed");
            Say($"That didn't work: {ex.Message}");
        }
        finally { if (mine == run) Busy = false; }
    }

    // ------------------------------------------------------------------ maps, away from the page

    /// <summary>What a map should sell for on your world, if its price has been looked up lately. Null if not known.</summary>
    public int? MapPrice(uint map)
        => Player() is { } me && market.Get(me.World, map) is { ProvenNq: > 0 } q ? q.ProvenNq : null;

    /// <summary>
    /// The map the "Map gathering" tool would mark BEST for you right now, leaving out the ones in
    /// <paramref name="skip"/> (already carried). Prices are fetched here if they're missing or old. Call on the
    /// game's thread; the result arrives in the background. Null: not logged in, or none worth gathering.
    /// </summary>
    public Task<uint?> BestMap(HashSet<uint> skip, CancellationToken ct)
    {
        if (Player() is not { } me) return Task.FromResult<uint?>(null);
        dataTask = dataTask is { IsFaulted: false } ? dataTask : Task.Run(() => ProfitData.Build(Services.Data.GameData));
        var loading = dataTask;
        return Task.Run(async () =>
        {
            var data = await loading;
            await market.Load(me.World, data.GatheredMaps.Keys, KeepPrices, null, ct);
            var rows = new ProfitTools(data, extras, market).Build(ToolId.GatherMaps, new ToolSettings { MinPerDay = 0 }, me, null).Rows;
            return rows.Where(r => r.Score > 0 && !skip.Contains(r.Item)).MaxBy(r => r.Score)?.Item;
        }, ct);
    }

    // ------------------------------------------------------------------ the game's Ventures window

    private readonly CancellationTokenSource ventureCts = new();
    private Task<bool>? venturePrices;
    private string venturePricesFor = "";
    private DateTime venturePricesNext = DateTime.MinValue, ranksNext = DateTime.MinValue, ranksAsked = DateTime.MinValue, ranksFirstAsked;
    private ulong ranksFor;
    private VentureRanking? ranks;

    /// <summary>
    /// The open retainer's ventures, ranked like the retainer tool. Called every frame the game's Ventures window is
    /// up (game's thread). Fetches prices itself if the Make gil page hasn't; null until they're in.
    /// </summary>
    public VentureRanking? VentureRanks(ulong retainer)
    {
        var now = DateTime.Now;
        if (retainer != ranksFor || now - ranksAsked > TimeSpan.FromSeconds(2))
        {
            ranksFor = retainer;
            ranks = null;
            ranksNext = DateTime.MinValue;
            ranksFirstAsked = now;
        }
        ranksAsked = now;
        if (now < ranksNext) return ranks;
        ranksNext = now.AddSeconds(1);

        if (Player() is not { } me || me.Retainers.FirstOrDefault(x => x.Id == retainer) is not { } r) return ranks = null;
        if (venturePricesFor != me.World) { venturePrices = null; venturePricesFor = me.World; venturePricesNext = DateTime.MinValue; }
        if (venturePrices is not { IsCompleted: false } && now >= venturePricesNext)
        {
            // Only asks for what's missing or over half an hour old, so checking again is cheap.
            dataTask = dataTask is { IsFaulted: false } ? dataTask : Task.Run(() => ProfitData.Build(Services.Data.GameData));
            var (data, world, ct) = (dataTask, me.World, ventureCts.Token);
            bool had = venturePrices is { IsCompletedSuccessfully: true, Result: true };
            venturePrices = Task.Run(async () =>
            {
                try { return await market.Load(world, (await data).Ventures.Select(v => v.Item), KeepPrices, null, ct) == 0 || had; }
                catch (OperationCanceledException) { return false; }
                catch (Exception ex) { Services.Log.Warning(ex, "Couldn't price ventures"); return had; }
            });
            venturePricesNext = now.AddMinutes(1);
        }
        // Prices being renewed: keep showing the last ranking.
        if (venturePrices is not { IsCompletedSuccessfully: true, Result: true } || Tools is not { } tools) return ranks;
        // The retainer's gear is read a moment after it's opened; without it, ventures it can't do would look fine.
        if ((r.Kind == RetainerKind.Combat ? r.ItemLevel : r.Gathering) == 0 && now - ranksFirstAsked < TimeSpan.FromSeconds(4)) return ranks;
        return ranks = tools.RankVentures(r, me);
    }

    private static Dictionary<uint, List<(bool Fish, uint Row)>>? logRows;

    /// <summary>Things in the gathering and fishing logs that you haven't gathered yet.</summary>
    private static unsafe HashSet<uint> NotGathered()
    {
        if (logRows == null)
        {
            var found = new Dictionary<uint, List<(bool Fish, uint Row)>>();
            void Add(uint item, bool fish, uint row)
            {
                if (item == 0) return;
                if (!found.TryGetValue(item, out var l)) found[item] = l = new();
                l.Add((fish, row));
            }
            // Rows from 10000 up aren't log entries.
            foreach (var g in Services.Data.GetExcelSheet<GatheringItem>()) if (g.RowId < 10000) Add(g.Item.RowId, false, g.RowId);
            foreach (var f in Services.Data.GetExcelSheet<FishParameter>()) if (f.IsInLog) Add(f.Item.RowId, true, f.RowId);
            logRows = found;
        }
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        var res = new HashSet<uint>();
        foreach (var (item, rows) in logRows)
        {
            bool got = false;
            foreach (var (fish, row) in rows)
                if (fish ? ps->IsFishCaught(row) : QuestManager.IsGatheringItemGathered((ushort)row)) { got = true; break; }
            if (!got) res.Add(item);
        }
        return res;
    }

    // ------------------------------------------------------------------ the character

    public PlayerInfo? Player()
    {
        var ps = Services.PlayerState;
        if (!ps.IsLoaded || !ps.HomeWorld.IsValid) return null;
        var jobs = Services.Data.GetExcelSheet<ClassJob>();
        int Level(uint job) => jobs.GetRowOrDefault(job) is { } j ? ps.GetClassJobLevel(j) : 0;
        int company = (int)ps.GrandCompany.RowId;
        int rank = company > 0 && ps.GrandCompany.IsValid ? ps.GetGrandCompanyRank(ps.GrandCompany.Value) : 0;
        // Fighting jobs are 1-7 and 19 up; 8-18 are crafters and gatherers.
        int combat = jobs.Where(j => j.RowId is (> 0 and < 8) or > 18).Select(j => (int)ps.GetClassJobLevel(j)).DefaultIfEmpty(0).Max();
        var region = GcSeals.HomeRegion();
        var places = (cfg.FarRegions ? new[] { region, "Europe", "Oceania" } : new[] { region }).Where(p => p.Length > 0).Distinct().ToArray();
        return new PlayerInfo(ps.HomeWorld.Value.Name.ExtractText(), DataCenters.NameOf(ps.HomeWorld.Value.Name.ExtractText()),
                              Enumerable.Range(8, 8).Select(j => Level((uint)j)).ToArray(), Level(16), Level(17), company, rank, Retainers(), NotGathered(), combat, places,
                              new Dictionary<ulong, uint>(cfg.RetainerVentures), VentureSharePercent / 100.0, cfg.SaleGapDays);
    }

    public List<RetainerProfile> Retainers()
        => cfg.Ventures.OrderBy(v => v.Value.Order).Where(v => cfg.RetainerStats.TryGetValue(v.Key, out var s) && s.ClassJob > 0 && s.Level > 0).Select(v =>
        {
            var s = cfg.RetainerStats[v.Key];
            var kind = s.ClassJob switch { 16 => RetainerKind.Miner, 17 => RetainerKind.Botanist, 18 => RetainerKind.Fisher, _ => RetainerKind.Combat };
            return new RetainerProfile(v.Key, cfg.RetainerNames.TryGetValue(v.Key, out var n) ? n : "Retainer", kind, s.Level, s.ItemLevel, s.Gathering, s.Perception);
        }).ToList();

    /// <summary>Warn about items that went this many days without a sale in the last 30, 0 = off. The caller calls Changed().</summary>
    public int SaleGapDays { get => cfg.SaleGapDays; set => cfg.SaleGapDays = Math.Clamp(value, 0, SaleMonth.Days); }

    /// <summary>Runs do ventures at all.</summary>
    public bool RunsDoVentures => cfg.VenturesDuringRuns;
    public bool AnyChosen => cfg.RetainerVentures.Count > 0;

    /// <summary>How much of an item's daily sales your retainers should bring back together, 1 to 100%.</summary>
    public int VentureSharePercent
    {
        get => Math.Clamp(cfg.VentureSharePercent, 1, 100);
        set { cfg.VentureSharePercent = value; Changed(); }
    }

    /// <summary>The venture you chose for this retainer, 0 = Quick Exploration.</summary>
    public uint Chosen(ulong retainer) => cfg.RetainerVentures.GetValueOrDefault(retainer);

    /// <summary>Runs send this retainer on that venture from now on (0 = Quick Exploration).</summary>
    public void Choose(ulong retainer, uint venture)
    {
        if (venture == 0) cfg.RetainerVentures.Remove(retainer); else cfg.RetainerVentures[retainer] = venture;
        Changed();
    }

    /// <summary>Everyone gets the venture suggested for them. One with no suggestion keeps what it had.</summary>
    public void ChooseAll()
    {
        foreach (var (r, best) in BestVentures) if (best is { Venture: > 0, Score: >= 0 }) cfg.RetainerVentures[r.Id] = best.Venture;
        Changed();
    }

    public void ChooseNone() { cfg.RetainerVentures.Clear(); Changed(); }

    public SavedRetainerStats? StatsOf(ulong retainer) => cfg.RetainerStats.TryGetValue(retainer, out var s) ? s : null;

    /// <summary>How much of a currency you're carrying.</summary>
    public static unsafe int Held(uint item)
    {
        var cm = CurrencyManager.Instance();
        var im = InventoryManager.Instance();
        int a = cm != null ? (int)cm->GetItemCount(item) : 0, b = im != null ? im->GetInventoryItemCount(item) : 0;
        return Math.Max(a, b);
    }

    /// <summary>This week's Doman Enclave rate and what's left, if the game has told us (it does once you've been there).</summary>
    public static unsafe (int Rate, int Left)? DomanNow()
    {
        var d = DomanEnclaveManager.Instance();
        if (d == null || !d->IsLoaded || d->State.Allowance == 0 || d->State.Factor is < 100 or > 200) return null;
        return (d->State.Factor, Math.Max(0, d->State.Allowance - d->State.Donated));
    }

    private (ulong Id, int Ilvl, int Gathering, int Perception) lastGear;

    /// <summary>Once a second: remembers each retainer's class and level, and the open retainer's gear stats.</summary>
    public unsafe void Tick()
    {
        var rm = RetainerManager.Instance();
        if (rm == null) return;
        bool changed = false;
        for (uint i = 0; i < rm->GetRetainerCount(); i++)
        {
            var r = rm->GetRetainerBySortedIndex(i);
            if (r == null || r->RetainerId == 0) continue;
            if (!cfg.RetainerStats.TryGetValue(r->RetainerId, out var s)) cfg.RetainerStats[r->RetainerId] = s = new();
            if (s.ClassJob == r->ClassJob && s.Level == r->Level) continue;
            if (s.ClassJob != r->ClassJob) s.ItemLevel = s.Gathering = s.Perception = 0; // different class, different gear
            s.ClassJob = r->ClassJob;
            s.Level = r->Level;
            changed = true;
        }

        if (Services.Condition[ConditionFlag.OccupiedSummoningBell] && !GameUi.IsReady("RetainerList") && GameUi.ActiveRetainer() is { } open && OpenRetainerGear() is { } g)
        {
            var now = (open.Id, g.Ilvl, g.Gathering, g.Perception);
            // Seen twice running: right after switching, the game still holds the last retainer's gear for a moment.
            if (now == lastGear && cfg.RetainerStats.TryGetValue(open.Id, out var s) && (s.ItemLevel, s.Gathering, s.Perception) != g)
            {
                (s.ItemLevel, s.Gathering, s.Perception) = g;
                changed = true;
            }
            lastGear = now;
        }
        else lastGear = default;
        if (changed) cfg.Save();
    }

    /// <summary>Average item level, gathering and perception of the open retainer's gear, melds included.</summary>
    private static unsafe (int Ilvl, int Gathering, int Perception)? OpenRetainerGear()
    {
        var im = InventoryManager.Instance();
        var gear = im != null ? im->GetInventoryContainer(InventoryType.RetainerEquippedItems) : null;
        if (gear == null || !gear->IsLoaded) return null;
        var items = Services.Data.GetExcelSheet<Item>();
        var materia = Services.Data.GetExcelSheet<Materia>();
        int levels = 0, gathering = 0, perception = 0, worn = 0;
        void Add(uint param, int value) { if (param == 72) gathering += value; else if (param == 73) perception += value; }
        for (int i = 0; i < gear->Size; i++)
        {
            var slot = gear->GetInventorySlot(i);
            if (slot == null || slot->ItemId == 0 || items.GetRowOrDefault(slot->ItemId) is not { } it) continue;
            if (i is not (5 or 13))                                          // belts and soul crystals don't count
            {
                worn++;
                // A two-handed weapon stands in for the off hand as well.
                levels += (int)it.LevelItem.RowId * (i == 0 && it.EquipSlotCategory.ValueNullable?.OffHand == -1 ? 2 : 1);
            }
            for (int p = 0; p < it.BaseParam.Count; p++) Add(it.BaseParam[p].RowId, it.BaseParamValue[p]);
            if ((slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0)
                for (int p = 0; p < it.BaseParamSpecial.Count; p++) Add(it.BaseParamSpecial[p].RowId, it.BaseParamValueSpecial[p]);
            for (int m = 0; m < 5; m++)
                if (slot->Materia[m] != 0 && materia.GetRowOrDefault(slot->Materia[m]) is { } mat && slot->MateriaGrades[m] < mat.Value.Count)
                    Add(mat.BaseParam.RowId, mat.Value[slot->MateriaGrades[m]]);
        }
        // At least 1: 0 means "not known", and a lone starter weapon averages out below 1.
        return worn == 0 ? null : (Math.Max(1, levels / 12), Math.Max(1, gathering), perception);
    }
}
