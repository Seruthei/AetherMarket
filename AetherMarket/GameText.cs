using System;
using System.Linq;
using System.Text;
using Lumina.Excel.Sheets;

namespace AetherMarket;

/// <summary>
/// The wording of the menus a run clicks through, as the game itself has it in whatever language it's running in.
/// The texts in Settings → Menu text are still tried first (they're known to work); these are a second chance, so a
/// client in another language, or a patch that rewords a menu, doesn't stop a run.
/// </summary>
public static class GameText
{
    /// <summary>Separates alternatives inside one text (never appears in a menu).</summary>
    private const char Or = '\u001f';

    public static string Sell => Both(cfg => cfg.SellMenuText, 2380);
    public static string Quit => Both(cfg => cfg.QuitMenuText, 2383);
    public static string VentureReport => Both(cfg => cfg.VentureReportText, 2385);
    public static string AssignVenture => Both(cfg => cfg.AssignVentureText, 2386);
    public static string QuickVenture => Join(Cfg?.QuickVentureText ?? "", quick ??= Read(() => Services.Data.GetExcelSheet<RetainerTaskRandom>().GetRowOrDefault(30053)?.Name));
    /// <summary>The venture menu's entry for picking one item: Hunting, Mining, Botany or Fishing.</summary>
    public static string PickVenture(Profit.RetainerKind kind)
    {
        var (row, english) = kind switch
        {
            Profit.RetainerKind.Miner => (197u, "Mining"), Profit.RetainerKind.Botanist => (199u, "Botany"),
            Profit.RetainerKind.Fisher => (201u, "Fishing"), _ => (195u, "Hunting"),
        };
        if (!bell.TryGetValue(row, out var game))
            bell[row] = game = Read(() => Services.Data.GetExcelSheet<Lumina.Excel.RawRow>(null, "custom/000/CmnDefRetainerCall_00010").GetRowOrDefault(row)?.ReadStringColumn(1));
        return Join(english, game);
    }
    private static readonly System.Collections.Generic.Dictionary<uint, string> bell = new();
    public static string SaleHistory => Both(cfg => cfg.SaleHistoryMenuText, 2382);
    public static string Buyer => Both(cfg => cfg.SaleHistoryBuyerHeader, 4814);
    public static string DateTimeHeader => Both(cfg => cfg.SaleHistoryDateHeader, 4815);
    public static string WithdrawGil => Both(cfg => cfg.WithdrawGilMenuText, 2379);
    public static string Throttle => Both(cfg => cfg.ThrottleText, 1997);
    public static string PutUpForSale => Both(cfg => cfg.PutUpForSaleText, 99);
    public static string ReturnToInventory => Both(cfg => cfg.ReturnToInventoryText, 976);
    /// <summary>A listing's menu: Adjust Price, Return Items to Inventory, Return to Retainer Inventory (6954).</summary>
    public static string AdjustPrice => Both(cfg => cfg.AdjustPriceText, 6948);

    /// <summary>Set once at start-up.</summary>
    public static Configuration? Cfg { get; set; }

    private static readonly System.Collections.Generic.Dictionary<uint, string> rows = new();
    private static string? quick;

    private static string Both(Func<Configuration, string> configured, uint addonRow)
    {
        if (!rows.TryGetValue(addonRow, out var game))
            rows[addonRow] = game = Read(() => Services.Data.GetExcelSheet<Addon>().GetRowOrDefault(addonRow)?.Text);
        return Join(Cfg == null ? "" : configured(Cfg), game);
    }

    /// <summary>
    /// The plain words of a game text: what's written before any bracketed extra ("… (Gil entrusted: 5)"), with the
    /// filled-in parts (numbers, icons) left out. Empty if it can't be read.
    /// </summary>
    private static string Read(Func<Lumina.Text.ReadOnly.ReadOnlySeString?> row)
    {
        try
        {
            if (row() is not { } text) return "";
            var sb = new StringBuilder();
            foreach (var p in text)
                if (p.Type == Lumina.Text.ReadOnly.ReadOnlySePayloadType.Text) sb.Append(p.ToString());
            return Plain(sb.ToString());
        }
        catch (Exception ex)
        {
            Services.Log.Debug($"Couldn't read a menu text from the game's data: {ex.Message}");
            return "";
        }
    }

    /// <summary>Cut at the first bracket and tidy up.</summary>
    internal static string Plain(string s)
    {
        int cut = s.IndexOfAny(new[] { '(', '（' });
        if (cut >= 0) s = s[..cut];
        return s.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    /// <summary>The configured text, plus the game's when that says something else.</summary>
    internal static string Join(string configured, string game)
    {
        configured = configured.Trim();
        if (game.Length < 2 || game.Contains(configured, StringComparison.OrdinalIgnoreCase) && configured.Length > 0) return configured;
        return configured.Length == 0 ? game : configured + Or + game;
    }

    /// <summary>True if <paramref name="shown"/> contains any of the alternatives in <paramref name="wanted"/>.</summary>
    public static bool In(string shown, string wanted) =>
        wanted.Split(Or).Any(w => w.Length > 0 && shown.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>True if <paramref name="shown"/> is one of the alternatives in <paramref name="wanted"/>.</summary>
    public static bool Is(string shown, string wanted) =>
        wanted.Split(Or).Any(w => w.Length > 0 && string.Equals(shown.Trim(), w, StringComparison.OrdinalIgnoreCase));

    /// <summary>True if the text has exactly this number in it, with or without thousands separators.</summary>
    public static bool HasNumber(string shown, int number) =>
        System.Text.RegularExpressions.Regex.Matches(shown, @"[0-9]{1,3}(?:[,.\s][0-9]{3})+(?![0-9])|[0-9]+")
            .Any(m => string.Concat(m.Value.Where(char.IsAsciiDigit)) == number.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>For logs and messages: the alternatives, readable.</summary>
    public static string Show(string wanted) => wanted.Replace(Or.ToString(), "\" or \"");
}
