using System;
using System.Linq;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace AetherMarket;

/// <summary>
/// The GM alert (a Game Master nearby or talking to you: stop, tell you, and whatever else you set) and the
/// "you're typing" check runs hold for.
/// </summary>
public sealed class Safety : IDisposable
{
    /// <summary>OnlineStatus rows the game shows on Game Masters.</summary>
    private static readonly uint[] GmStatus = { 1, 2, 3 };
    private readonly Configuration cfg;
    private readonly Runner runner;
    private readonly Errands errands;
    private DateTime nextLook = DateTime.MinValue, quietUntil = DateTime.MinValue;

    public Safety(Configuration cfg, Runner runner, Errands errands)
    {
        this.cfg = cfg;
        this.runner = runner;
        this.errands = errands;
        Services.Chat.ChatMessage += OnChat;
    }

    public void Dispose() => Services.Chat.ChatMessage -= OnChat;

    /// <summary>The chat box (or another text field of the game's) has the keyboard.</summary>
    public static unsafe bool Typing()
    {
        try
        {
            var m = RaptureAtkModule.Instance();
            return m != null && m->AtkModule.IsTextInputActive();
        }
        catch { return false; }
    }

    /// <summary>Framework thread, every frame.</summary>
    public void Tick()
    {
        if (!cfg.Gm.On || DateTime.Now < nextLook || !Services.ClientState.IsLoggedIn) return;
        nextLook = DateTime.Now.AddSeconds(1);
        var gm = Services.ObjectTable.OfType<IPlayerCharacter>().FirstOrDefault(p => GmStatus.Contains(p.OnlineStatus.RowId));
        if (gm != null) Alert($"A Game Master is nearby ({gm.Name.TextValue})");
    }

    private void OnChat(Dalamud.Game.Chat.IHandleableChatMessage m)
    {
        if (!cfg.Gm.On) return;
        // GM messages carry the GM crest icon in front of the sender's name.
        bool gmIcon = m.Sender.Payloads.OfType<Dalamud.Game.Text.SeStringHandling.Payloads.IconPayload>()
                       .Any(i => i.Icon.ToString().Contains("GameMaster", StringComparison.OrdinalIgnoreCase) || i.Icon.ToString().StartsWith("Gm", StringComparison.OrdinalIgnoreCase));
        if (gmIcon && m.LogKind is XivChatType.TellIncoming or XivChatType.Say or XivChatType.Shout or XivChatType.Yell)
            Alert($"A Game Master spoke to you ({m.Sender.TextValue})");
    }

    private void Alert(string what)
    {
        if (DateTime.Now < quietUntil) return;
        quietUntil = DateTime.Now.AddMinutes(2);
        var g = cfg.Gm;
        Services.Log.Warning($"GM alert: {what}");
        if (g.StopRun)
        {
            runner.StopBecause($"Stopped: {what}");
            errands.Stop();
        }
        if (g.Toast) Services.Toasts.ShowError($"AetherMarket: {what}");
        if (g.Chat) Services.Chat.PrintError($"[AetherMarket] {what}. Anything running was stopped.");
        if (g.Beep) Beep();
        if (cfg.NotifyGm) Notify.Urgent(cfg, $"{what}.{(g.StopRun ? " Anything running was stopped." : "")}");
        foreach (var line in g.Commands.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('/')))
        {
            try { Services.Commands.ProcessCommand(line); } catch { }
        }
        if (g.KillGame) Environment.Exit(0);
    }

    private static unsafe void Beep()
    {
        for (int i = 0; i < 3; i++) UIGlobals.PlaySoundEffect(16);
    }
}
