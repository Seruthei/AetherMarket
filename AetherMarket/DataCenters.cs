using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace AetherMarket;

/// <summary>
/// Which data centers AetherMarket uses Universalis data from (Make gil's shopping, GC seal deals), and which data
/// center each world is on. Each one can be switched off on its own; Europe and Oceania also have their one switch.
/// Selling is always on your home world.
///
/// The game's World sheet doesn't give a world's data center reliably (it lumps a whole region under one), so the
/// list comes from Universalis, with a built-in copy (from the Lodestone's world status page) until that answers.
/// </summary>
public static class DataCenters
{
    public sealed record Dc(string Region, string Name, string[] Worlds);

    /// <summary>Set once at start-up.</summary>
    public static Configuration? Cfg { get; set; }

    private static readonly string[] Regions = ["Japan", "North-America", "Europe", "Oceania"];

    private static List<Dc> all = Sorted(
    [
        new("Japan", "Elemental", ["Aegis", "Atomos", "Carbuncle", "Garuda", "Gungnir", "Kujata", "Tonberry", "Typhon"]),
        new("Japan", "Gaia", ["Alexander", "Bahamut", "Durandal", "Fenrir", "Ifrit", "Ridill", "Tiamat", "Ultima"]),
        new("Japan", "Mana", ["Anima", "Asura", "Chocobo", "Hades", "Ixion", "Masamune", "Pandaemonium", "Titan"]),
        new("Japan", "Meteor", ["Belias", "Mandragora", "Ramuh", "Shinryu", "Unicorn", "Valefor", "Yojimbo", "Zeromus"]),
        new("North-America", "Aether", ["Adamantoise", "Cactuar", "Faerie", "Gilgamesh", "Jenova", "Midgardsormr", "Sargatanas", "Siren"]),
        new("North-America", "Crystal", ["Balmung", "Brynhildr", "Coeurl", "Diabolos", "Goblin", "Malboro", "Mateus", "Zalera"]),
        new("North-America", "Dynamis", ["Cuchulainn", "Golem", "Halicarnassus", "Kraken", "Maduin", "Marilith", "Rafflesia", "Seraph"]),
        new("North-America", "Primal", ["Behemoth", "Excalibur", "Exodus", "Famfrit", "Hyperion", "Lamia", "Leviathan", "Ultros"]),
        new("Europe", "Chaos", ["Cerberus", "Louisoix", "Moogle", "Omega", "Phantom", "Ragnarok", "Sagittarius", "Spriggan"]),
        new("Europe", "Light", ["Alpha", "Lich", "Odin", "Phoenix", "Raiden", "Shiva", "Twintania", "Zodiark"]),
        new("Oceania", "Materia", ["Bismarck", "Ravana", "Sephirot", "Sophia", "Zurvan"]),
    ]);
    private static Dictionary<string, Dc> byWorld = Index(all);
    private static bool asked;

    private static List<Dc> Sorted(IEnumerable<Dc> l) =>
        l.OrderBy(d => Array.IndexOf(Regions, d.Region)).ThenBy(d => d.Name).ToList();

    private static Dictionary<string, Dc> Index(List<Dc> l) =>
        l.SelectMany(d => d.Worlds.Select(w => (w, d))).GroupBy(x => x.w, StringComparer.OrdinalIgnoreCase)
         .ToDictionary(g => g.Key, g => g.First().d, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every public data center in the four regions, by region. The first call asks Universalis for the current list.</summary>
    public static List<Dc> All
    {
        get
        {
            if (!asked) { asked = true; _ = Task.Run(Refresh); }
            return all;
        }
    }

    private static async Task Refresh()
    {
        try
        {
            var dcs = JsonDocument.Parse(await UniversalisApi.Text($"{UniversalisApi.Base}data-centers", default) ?? "[]");
            var ws = JsonDocument.Parse(await UniversalisApi.Text($"{UniversalisApi.Base}worlds", default) ?? "[]");
            var names = ws.RootElement.EnumerateArray().ToDictionary(w => w.GetProperty("id").GetInt32(), w => w.GetProperty("name").GetString() ?? "");
            var list = new List<Dc>();
            foreach (var d in dcs.RootElement.EnumerateArray())
            {
                var region = d.GetProperty("region").GetString() ?? "";
                if (!Regions.Contains(region)) continue;
                var worlds = d.GetProperty("worlds").EnumerateArray().Select(x => names.GetValueOrDefault(x.GetInt32(), "")).Where(n => n.Length > 0).ToArray();
                if (worlds.Length > 0) list.Add(new Dc(region, d.GetProperty("name").GetString() ?? "", worlds));
            }
            if (list.Count < 8) return;   // a short or odd answer: keep the built-in list
            var sorted = Sorted(list);
            byWorld = Index(sorted);
            all = sorted;
        }
        catch (Exception ex) { Services.Log.Information($"Couldn't get the data center list from Universalis, using the built-in one: {ex.Message}"); }
    }

    public static Dc? Of(string world)
    {
        _ = All;
        return byWorld.GetValueOrDefault(world);
    }

    /// <summary>The data center a world is on, or "" if it isn't known.</summary>
    public static string NameOf(string world) => Of(world)?.Name ?? "";

    /// <summary>Universalis's name for a world's region, or "".</summary>
    public static string RegionOf(string world) => Of(world)?.Region ?? "";

    /// <summary>A data center (by name) is switched on.</summary>
    public static bool On(string dc)
    {
        var c = Cfg;
        if (c == null) return true;
        if (c.OffDataCenters.Contains(dc)) return false;
        var d = All.FirstOrDefault(x => x.Name.Equals(dc, StringComparison.OrdinalIgnoreCase));
        if (d == null) return true;
        bool far = d.Region is "Europe" or "Oceania" && d.Region != GcSeals.HomeRegion();
        return !far || c.FarRegions;
    }

    /// <summary>A world's data center is switched on (unknown worlds count as on).</summary>
    public static bool WorldOn(string world) => Of(world) is not { } d || On(d.Name);
}
