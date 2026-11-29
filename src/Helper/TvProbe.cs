// Keeps a fresh picture of the TV - power state, input, visible app - measured every 3 s, so the
// sleep handler can decide at once (it has ~1 s before Windows suspends). The same 1 s loop keeps
// the IP Control connection armed and sends the remote channel's heartbeat.

using System;
using System.Threading;

static partial class Program
{
    const int ProbeSeconds = 3;

    // the latest picture
    static volatile string lastKnownState = "";
    static readonly Stamp tvStateAt = new Stamp();
    static volatile string lastKnownInput = "";
    static readonly Stamp tvInputAt = new Stamp();   // input and app measured together
    static volatile string lastKnownApp = "";        // "" = no known app on screen

    static bool tokenRejectLogged;
    static string lastProbeError;

    static void SetTvState(string state)
    {
        lastKnownState = state;
        tvStateAt.Set();
    }

    static void StartTvProbe() { StartThread("TV probe", TvProbeLoop); }

    static void TvProbeLoop()
    {
        DateTime lastProbe = DateTime.MinValue;
        while (true)
        {
            Thread.Sleep(1000);
            if ((KeptChannelOpen || InputSwitching) && (Clock.Now - lastProbe).TotalSeconds >= ProbeSeconds)
            {
                lastProbe = Clock.Now;
                try { ProbeTv(); lastProbeError = null; }
                catch (Exception e)
                {
                    // logged once per kind of error, not every 3 s
                    if (e.Message != lastProbeError) Log("TV probe error: " + e.Message);
                    lastProbeError = e.Message;
                }
            }
            try { HeartbeatKeptChannel(); }
            catch (Exception e) { DropKeep("ping failed: " + e.Message); }
        }
    }

    static void ProbeTv()
    {
        // The kept remote channel survives the TV going to standby, so it does not prove the TV is on.
        string st = TvState();
        SetTvState(st);
        KeepIpControlArmed(st);
        if (!InputSwitching || st != TvOn) return;
        // an input switch is reading the TV itself; two readers at once is what a TV that just
        // came on handles worst
        if (InputSwitchRunning) return;

        string inputBefore = lastKnownInput, appBefore = lastKnownApp;
        // app first, input second: ReadInput stamps the time both are valid from
        string app = VisibleApp(true);
        if (app != null) lastKnownApp = app;
        bool rejected;
        string input = ReadInput(out rejected);
        if (input != null && input != inputBefore) Log("TV input: " + input);
        if (app != null && app != appBefore) Log(app != "" ? "TV app on screen: " + app : "TV app closed");
        if (app == null) tvInputAt.Clear();   // app state unknown: do not trust the pair
        if (rejected && !tokenRejectLogged) { tokenRejectLogged = true; Log("IP Control token rejected - re-run the installer to pair again"); }
        if (input != null) tokenRejectLogged = false;   // paired again meanwhile: report a new rejection again
    }
}
