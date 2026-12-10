using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AetherMarket.Profit;

/// <summary>A place a monster is found. X/Y are map coordinates.</summary>
public sealed record MonsterSpot(uint Monster, uint Map, int Level, float X, float Y);

/// <summary>
/// The few things the game's files don't hold, because the server decides them: what monsters drop, what desynthesis
/// gives and what's inside coffers. From FFXIV Teamcraft's open data (MIT licence,
/// github.com/ffxiv-teamcraft/ffxiv-teamcraft). Downloaded when first needed, cut down to what's used, kept for a week.
/// </summary>
public sealed class ProfitExtras
{
    private const string Base = "https://raw.githubusercontent.com/ffxiv-teamcraft/ffxiv-teamcraft/staging/libs/data/src/lib/json/";
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    /// <summary>Item → monsters that drop it.</summary>
    public Dictionary<uint, List<uint>> Drops { get; set; } = new();
    /// <summary>Monster → where it is (one spot per map).</summary>
    public Dictionary<uint, List<MonsterSpot>> Monsters { get; set; } = new();
    /// <summary>Item you desynthesize → what can come out.</summary>
    public Dictionary<uint, List<uint>> Desynth { get; set; } = new();
    /// <summary>Container → what's been seen inside.</summary>
    public Dictionary<uint, List<uint>> Containers { get; set; } = new();

    public static async Task<ProfitExtras?> Load(string folder, ProfitMarket web, CancellationToken ct)
    {
        var file = Path.Combine(folder, "teamcraft-data.json");
        ProfitExtras? old = null;
        try { if (File.Exists(file)) old = JsonSerializer.Deserialize<ProfitExtras>(await File.ReadAllTextAsync(file, ct)); }
        catch (Exception e) when (e is JsonException or IOException) { /* damaged or in use: fetch it again */ }
        if (old != null && DateTime.Now - File.GetLastWriteTime(file) < KeepFor) return old;

        var fresh = await Fetch(web, ct);
        if (fresh == null) return old;                                       // offline: last week's copy is still good
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(fresh), ct);
        }
        catch (IOException) { /* it'll be fetched again next time */ }
        return fresh;
    }

    private static async Task<ProfitExtras?> Fetch(ProfitMarket web, CancellationToken ct)
    {
        var names = new[] { "drop-sources.json", "desynth.json", "loot-sources.json", "monsters.json" };
        var texts = await Task.WhenAll(names.Select(n => web.Text(Base + n, ct)));
        if (texts.Any(t => t is null or "{}")) return null;
        var x = new ProfitExtras();
        try
        {
            x.Drops = Lists(texts[0]!);
            x.Desynth = Invert(Lists(texts[1]!));                            // stored as result → sources
            x.Containers = Invert(Lists(texts[2]!));                         // stored as item → containers
            var wanted = x.Drops.Values.SelectMany(v => v).ToHashSet();
            using var doc = JsonDocument.Parse(texts[3]!);
            foreach (var m in doc.RootElement.EnumerateObject())
            {
                if (!uint.TryParse(m.Name, out var id) || !wanted.Contains(id) || !m.Value.TryGetProperty("positions", out var ps)) continue;
                x.Monsters[id] = ps.EnumerateArray()
                    .Where(p => !p.TryGetProperty("fate", out var f) || f.ValueKind != JsonValueKind.Number || f.GetInt32() == 0)
                    .Select(p => new MonsterSpot(id, (uint)p.GetProperty("map").GetInt32(), p.GetProperty("level").GetInt32(),
                                                 (float)p.GetProperty("x").GetDouble(), (float)p.GetProperty("y").GetDouble()))
                    .GroupBy(s => s.Map).Select(g => g.First()).ToList();
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            return null;                                                     // the files changed shape
        }
        return x;
    }

    private static Dictionary<uint, List<uint>> Lists(string json)
    {
        var d = new Dictionary<uint, List<uint>>();
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.EnumerateObject())
            if (uint.TryParse(p.Name, out var id) && p.Value.ValueKind == JsonValueKind.Array)
                d[id] = p.Value.EnumerateArray().Where(v => v.TryGetUInt32(out _)).Select(v => v.GetUInt32()).Distinct().ToList();
        return d;
    }

    private static Dictionary<uint, List<uint>> Invert(Dictionary<uint, List<uint>> from)
    {
        var d = new Dictionary<uint, List<uint>>();
        foreach (var (key, values) in from)
            foreach (var v in values)
            {
                if (!d.TryGetValue(v, out var list)) d[v] = list = new();
                list.Add(key);
            }
        return d;
    }
}
