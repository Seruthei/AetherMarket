using System;
using Dalamud.Plugin.Ipc;

namespace AetherMarket;

/// <summary>
/// What other plugins can ask AetherMarket. AetherDuty uses it to sell between duties: it starts a run and waits until
/// AetherMarket isn't busy any more. Everything a run does still follows your settings, guards and spending limits.
/// <list type="bullet">
/// <item>AetherMarket.IsBusy: a run or an errand (a GC purchase, a map listing) is going.</item>
/// <item>AetherMarket.Run: starts a full run like /am run. False when it couldn't start; Status then says why.</item>
/// <item>AetherMarket.Status: the run's status line, like the one in the window.</item>
/// <item>AetherMarket.Stop: stops the run.</item>
/// </list>
/// </summary>
internal sealed class Ipc : IDisposable
{
    private readonly ICallGateProvider<bool> busy, run;
    private readonly ICallGateProvider<string> status;
    private readonly ICallGateProvider<object> stop;

    public Ipc(Configuration cfg, Runner runner)
    {
        var pi = Services.PluginInterface;
        busy = pi.GetIpcProvider<bool>("AetherMarket.IsBusy");
        busy.RegisterFunc(() => runner.Running || Errands.Active);
        run = pi.GetIpcProvider<bool>("AetherMarket.Run");
        run.RegisterFunc(() =>
        {
            if (runner.Running) return true;
            RunLog.Add("Run", "Started by another plugin");
            runner.Start(ventures: cfg.VenturesDuringRuns);
            return runner.Running;
        });
        status = pi.GetIpcProvider<string>("AetherMarket.Status");
        status.RegisterFunc(() => runner.Status);
        stop = pi.GetIpcProvider<object>("AetherMarket.Stop");
        stop.RegisterAction(runner.Stop);
    }

    public void Dispose()
    {
        busy.UnregisterFunc();
        run.UnregisterFunc();
        status.UnregisterFunc();
        stop.UnregisterAction();
    }
}
