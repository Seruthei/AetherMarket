using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;

namespace AetherMarket;

/// <summary>
/// Starts a run on its own: every 1, 2 or 4 hours once you've stood still a while (out of combat and duties), and,
/// if you like, right after AutoRetainer finishes its ventures. Stops the run if you move while it's at the bell.
/// </summary>
public sealed class Autopilot
{
    private readonly Configuration cfg;
    private readonly Runner runner;
    private Vector3 lastPos;
    private DateTime stillSince = DateTime.Now, nextLook = DateTime.MinValue;
    private bool arWasBusy, arDone, mine;
    private Vector3? bellPos;

    public string Status { get; private set; } = "Off";

    public Autopilot(Configuration cfg, Runner runner)
    {
        this.cfg = cfg;
        this.runner = runner;
    }

    public DateTime NextDue => cfg.LastAutopilot.AddHours(Math.Clamp(cfg.AutopilotHours, 1, 24));

    /// <summary>Framework thread, every frame.</summary>
    public void Tick()
    {
        var me = Services.ObjectTable.LocalPlayer;
        if (me == null) return;
        var pos = me.Position;
        if (Vector3.Distance(pos, lastPos) > 0.3f) { stillSince = DateTime.Now; lastPos = pos; }

        if (mine && runner.Running) { WatchMoves(pos); return; }
        if (mine && !runner.Running) { mine = false; bellPos = null; }

        if (DateTime.Now < nextLook) return;
        nextLook = DateTime.Now.AddSeconds(1);

        bool arBusy = AutoRetainerBusy();
        // Remembered until a run starts: you may not have stood still long enough the moment AutoRetainer finished.
        if (arWasBusy && !arBusy) arDone = true;
        arWasBusy = arBusy;

        if (!cfg.AutopilotOn || !cfg.AutopilotAfterAutoRetainer) arDone = false;
        if (!cfg.AutopilotOn) { Status = "Off"; return; }
        if (runner.Running || Errands.Active) { Status = "Waiting: something else is running"; return; }
        if (arBusy) { Status = "Waiting: AutoRetainer is busy"; return; }
        var c = Services.Condition;
        if (c[ConditionFlag.InCombat] || c[ConditionFlag.BoundByDuty] || c[ConditionFlag.BoundByDuty56] || c[ConditionFlag.BoundByDuty95] ||
            c[ConditionFlag.InDutyQueue] || c[ConditionFlag.BetweenAreas] || c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.Crafting] ||
            c[ConditionFlag.Gathering] || c[ConditionFlag.Fishing] || c[ConditionFlag.OccupiedInQuestEvent])
        {
            Status = "Waiting: you're busy";
            return;
        }

        bool due = DateTime.Now >= NextDue || (cfg.AutopilotAfterAutoRetainer && arDone);
        if (!due) { Status = $"Next run at {NextDue:HH:mm}"; return; }
        if (cfg.HoldWhileTyping && Safety.Typing()) { Status = "Due: waiting until you've finished typing"; return; }
        var still = (DateTime.Now - stillSince).TotalSeconds;
        if (still < cfg.AutopilotIdleSeconds) { Status = $"Due: waiting until you've stood still {cfg.AutopilotIdleSeconds} s"; return; }

        runner.Start(onlyNeeded: cfg.AutopilotOnlyNeeded, ventures: cfg.VenturesDuringRuns);
        if (!runner.Running)
        {
            // Refused (another world, a trade open...): try again in a few minutes instead of waiting out the whole interval.
            Status = $"Couldn't start: {runner.Status} Trying again in 5 minutes";
            nextLook = DateTime.Now.AddMinutes(5);
            return;
        }
        arDone = false;
        cfg.LastAutopilot = DateTime.Now;
        cfg.Save();
        Status = "Started a run";
        Services.Chat.Print($"[AetherMarket] Autopilot: starting a run.{(cfg.AutopilotStopOnMove ? " Move to stop it." : "")}");
        mine = true;
        bellPos = null;
    }

    /// <summary>Once the bell is open, moving away from it stops the run.</summary>
    private void WatchMoves(Vector3 pos)
    {
        if (!cfg.AutopilotStopOnMove) return;
        if (bellPos == null)
        {
            if (GameUi.IsReady("RetainerList") || Services.Condition[ConditionFlag.OccupiedSummoningBell]) bellPos = pos;
            return;
        }
        if (Vector3.Distance(pos, bellPos.Value) > 1.5f && !Errands.Ipc.NavMoving())
        {
            runner.StopBecause("Stopped: you moved");
            Services.Chat.Print("[AetherMarket] Autopilot run stopped because you moved.");
            mine = false;
        }
    }

    private static bool AutoRetainerBusy()
    {
        try
        {
            var s = Services.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy");
            return s.HasFunction && s.InvokeFunc();
        }
        catch { return false; }
    }
}
