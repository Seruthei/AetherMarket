using System;

namespace AetherMarket;

/// <summary>Shows an item's listings and sale history in the Market Board plugin, when it's there. Goes through its chat command: "/pmb" and an item's number.</summary>
internal static class MarketBoard
{
    private const string Command = "/pmb";

    public static bool Ready => Services.Commands.Commands.ContainsKey(Command);

    public static void Open(uint item)
    {
        if (item == 0) return;
        try { Services.Commands.ProcessCommand($"{Command} {item}"); }
        catch (Exception ex) { Services.Log.Warning(ex, $"Couldn't open item {item} in Market Board"); }
    }
}
