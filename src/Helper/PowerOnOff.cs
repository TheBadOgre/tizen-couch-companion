// Turning the TV on (after a resume, on input) and off (keep-off mode), and bringing it to the PC's
// input. Methods in order of preference:
//   on : IP Control "powerOn" (explicit, ~1.5 s from network standby) > KEY_POWER while the TV
//        reports standby (only if IP Control did not answer) > Wake-on-LAN (TV left the network)
//   off: IP Control "powerOff" > KEY_POWER while the TV reports on
// KEY_POWER toggles, so it is never sent next to an IP Control command that worked (or may still
// land), and the TV state is checked again right before it goes out.
// Everything here takes seconds, so it all stops when the power epoch changes (PowerEvents.cs).

using System;
using System.Net.Sockets;
using System.Threading;

static partial class Program
{
    // ------------------------------------------------------------------ TV on after a resume

    // The scheduled task does this too, but starts PowerShell first and polls every 2 s; it leaves
    // the resume to the helper while the helper runs.
    const int ResumeWakeSeconds = 60;
    static readonly object resumeWakeLock = new object();
    static int resumeWakeEpoch = -1;   // epoch of the resume wake running now, -1 = none
    static readonly Stamp resumeWakeStarted = new Stamp();
    static readonly Stamp tvTurnedOn = new Stamp();   // a power-on race ended with the TV on

    // A resume wake is running for this resume (one left over from before a sleep is stopping).
    static bool ResumeWakeRunning { get { lock (resumeWakeLock) return resumeWakeEpoch >= 0 && resumeWakeEpoch == PowerEpoch; } }

    // running now, or started within the last minute (the resume signals arrive in any order)
    static bool ResumeWakeRecently() { return ResumeWakeRunning || resumeWakeStarted.Within(60); }

    static void StartResumeWake()
    {
        int epoch = PowerEpoch;
        lock (resumeWakeLock)
        {
            if (resumeWakeEpoch == epoch) return;   // already on it for this resume
            resumeWakeEpoch = epoch;
        }
        resumeWakeStarted.Set();
        pendingUserResume = false;
        bool offAtSleep = TakeOffAtSleep();
        StartThread("resume wake", delegate { ResumeWake(epoch, offAtSleep); });
    }

    static void ResumeWake(int epoch, bool offAtSleep)
    {
        DateTime since = Clock.Now;   // ~the resume (times in the log count from here, the delay included)
        try
        {
            // Option tvOnDelayAfterResume: with an AMD RX 6700 XT the PC's HDMI output stays black when
            // the TV comes on within a few seconds of the resume, and works when it comes on ~20 s later.
            int delay = tvOnDelay;
            if (delay > 0 && resumedAt.Within(delay) && TvState(800) != TvOn)
            {
                Log("resume: TV on in " + delay + " s after the resume (tvOnDelayAfterResume)");
                while (resumedAt.Within(delay))
                {
                    if (PowerEpoch != epoch) { Log("resume: stopped - the PC went to sleep again"); return; }
                    Thread.Sleep(250);
                }
            }
            TurnOnRace race = new TurnOnRace("resume", epoch);
            race.OffAtSleep = offAtSleep;
            bool on = race.Run(ResumeWakeSeconds);
            if (race.Cancelled) { Log("resume: stopped - the PC went to sleep again"); return; }
            if (on)
            {
                Log("resume: TV on " + Secs(since) + " s after resume (" + race.How() + ")");
                // Bring it to the PC. If it was already on, someone used it meanwhile (another
                // input, or an app we may not recognise): switch even if it reports the PC input.
                EnsurePcInput("resume", since, race.WasOn, epoch);
                return;
            }
            Log("resume: TV did not turn on within " + ResumeWakeSeconds + " s (" + race.How() + ")");
        }
        finally { lock (resumeWakeLock) { if (resumeWakeEpoch == epoch) resumeWakeEpoch = -1; } }
    }

    // ------------------------------------------------------------------ the power-on race
    // Turns the TV on as soon as the network lets anything through. After a resume the PC's own link
    // needs 2-3 s, and the old loop did one thing at a time with 1.5-3 s timeouts: a SYN lost while
    // the link was down held everything up, and Wake-on-LAN went out every ~4.5 s instead of every 1 s.
    // Now the harmless ways run side by side:
    //   - Wake-on-LAN every 300 ms (every 1 s after the first 10 s), on its own thread;
    //   - IP Control "powerOn" on a new connection every 400 ms until the TV answers, then every 2 s
    //     (it is explicit, so repeats are harmless), at most 2 attempts in flight;
    //   - the power state polled every 250 ms with a short timeout.
    // KEY_POWER toggles, so it stays the careful fallback: only while the TV reports standby, IP Control
    // has never answered in this race and nothing is in flight (a toggle landing while the TV starts
    // from "powerOn" or a magic packet switches it straight back off).
    // OffAtSleep: the TV was switched off for this sleep. A TV still switching off reports "on" (seen
    // 39 s after "powerOff" on a QE55Q80C), and ending the race on that cancelled the powerOn still in
    // flight: the TV then went off right after the resume. So "on" only counts once IP Control has
    // answered a powerOn, or after it has read "on" for UnconfirmedOnSeconds without one.
    // The race stops (Cancelled) when the power epoch changes: nothing in flight is written after that.
    sealed class TurnOnRace
    {
        const int StateTimeoutMs = 800;
        const int IpConnectMs = 1000;
        const int MaxIpInFlight = 2;
        const int UnconfirmedOnSeconds = 10;

        readonly string why;
        readonly int epoch;
        public readonly DateTime Started = Clock.Now;
        volatile bool done;
        int ipInFlight, ipAnswers, ipFails, wolBursts;
        public int Keys;
        public bool WasOn;        // already on when first reached: someone was using the TV
        public bool OffAtSleep;   // we switched it off at sleep: "on" may be a TV still switching off
        public bool Cancelled;    // the PC went to sleep (or resumed) meanwhile

        public TurnOnRace(string why, int epoch) { this.why = why; this.epoch = epoch; }

        public int WolBursts { get { return Interlocked.CompareExchange(ref wolBursts, 0, 0); } }
        int IpAnswers { get { return Interlocked.CompareExchange(ref ipAnswers, 0, 0); } }

        // nothing more may be sent: the race is over, or belongs to the PC's previous state
        bool Stop { get { return done || PowerEpoch != epoch; } }

        public string How()
        {
            int ip = IpAnswers;
            if (WasOn && !(OffAtSleep && ip > 0)) return "it was already on";
            return (ip > 0 ? ip + "x IP Control power on, " : "") +
                   (Keys > 0 ? Keys + " key press" + (Keys == 1 ? "" : "es") + ", " : "") +
                   WolBursts + " Wake-on-LAN bursts";
        }

        public bool Run(int seconds)
        {
            DateTime until = Started.AddSeconds(seconds);
            StartThread(why + ": Wake-on-LAN", WolLoop, SmallStack);
            try
            {
                bool reached = false, waitLogged = false;
                DateTime lastIp = DateTime.MinValue, standbySince = DateTime.MinValue, onSince = DateTime.MinValue;
                while (Clock.Now < until)
                {
                    if (PowerEpoch != epoch) { Cancelled = true; return false; }
                    // powerOn first: it is what usually turns the TV on, so it should not wait for the state
                    if (HasIpControl && (Clock.Now - lastIp).TotalMilliseconds >= (IpAnswers > 0 ? 2000 : 400))
                    {
                        lastIp = Clock.Now;
                        StartIpPowerOn();
                    }
                    string st = TvState(StateTimeoutMs);
                    if (st != TvOffline && !reached)
                    {
                        reached = true;
                        WasOn = st == TvOn;
                        Log(why + ": TV reachable after " + Secs(Started) + " s (" + st + ")");
                    }
                    if (st == TvOn)
                    {
                        if (onSince == DateTime.MinValue) onSince = Clock.Now;
                        if (!OffAtSleep || !HasIpControl || IpAnswers > 0 ||
                            (Clock.Now - onSince).TotalSeconds >= UnconfirmedOnSeconds)
                        { SetTvState(TvOn); tvTurnedOn.Set(); return true; }
                        if (!waitLogged)
                        {
                            waitLogged = true;
                            Log(why + ": TV reports on, but it was switched off at sleep - waiting for IP Control to confirm power on");
                        }
                    }
                    else onSince = DateTime.MinValue;

                    if (st == TvStandby)
                    {
                        if (standbySince == DateTime.MinValue) standbySince = Clock.Now;
                        if (KeyAllowed(standbySince) && PressPowerToWake(delegate { return !Stop; })) Keys++;
                    }
                    else standbySince = DateTime.MinValue;
                    Thread.Sleep(250);
                }
                if (PowerEpoch != epoch) Cancelled = true;
                return false;
            }
            finally { done = true; }
        }

        bool KeyAllowed(DateTime standbySince)
        {
            if (!HasIpControl) return true;   // 2018-2019 models: KEY_POWER is the way out of network standby
            // give IP Control a fair chance first; never next to a powerOn that worked or may still land
            return IpAnswers == 0 && Interlocked.CompareExchange(ref ipFails, 0, 0) > 0 &&
                   Interlocked.CompareExchange(ref ipInFlight, 0, 0) == 0 &&
                   (Clock.Now - standbySince).TotalSeconds >= 1.5;
        }

        void StartIpPowerOn()
        {
            if (Interlocked.Increment(ref ipInFlight) > MaxIpInFlight) { Interlocked.Decrement(ref ipInFlight); return; }
            StartThread(why + ": IP Control power on", delegate
            {
                try
                {
                    // nothing is written once the race is over (e.g. the PC went back to sleep)
                    string r = IpControl("powerControl", "\"power\":\"powerOn\"", IpConnectMs, 3000, delegate { return Stop; });
                    if (PowerAnswered(r)) Interlocked.Increment(ref ipAnswers);
                    else Interlocked.Increment(ref ipFails);
                }
                catch { Interlocked.Increment(ref ipFails); }
                finally { Interlocked.Decrement(ref ipInFlight); }
            }, SmallStack);
        }

        void WolLoop()
        {
            byte[] packet = MagicPacket();
            if (packet == null) return;
            using (UdpClient udp = new UdpClient())
            {
                udp.EnableBroadcast = true;
                while (!Stop)
                {
                    SendWol(udp, packet);
                    Interlocked.Increment(ref wolBursts);
                    Thread.Sleep((Clock.Now - Started).TotalSeconds < 10 ? 300 : 1000);
                }
            }
        }
    }

    // All KEY_POWER presses meant to turn the TV ON go through here: at most one every 4 s from
    // this process, and only while the TV still reports standby (two quick presses = on and off).
    static readonly object pressLock = new object();
    static DateTime lastWakePress = DateTime.MinValue;

    static bool PressPowerToWake(Func<bool> stillWanted)
    {
        lock (pressLock)
        {
            if ((Clock.Now - lastWakePress).TotalSeconds < 4) return false;
            lastWakePress = Clock.Now;
        }
        return SendKey("KEY_POWER", 300, 300, delegate { return stillWanted() && TvState() == TvStandby; });
    }

    // ------------------------------------------------------------------ TV off (keep off, --off)

    // IP Control first: "powerOff" is explicit, so repeating it is harmless. KEY_POWER only when no IP
    // Control request could be sent at all - one that reached the TV but was not answered may still
    // be carried out, and the toggle would then turn the TV straight back on.
    static bool PowerOff(int epoch)
    {
        // Right after waking up the TV may take a few seconds to accept remote connections.
        DateTime until = Clock.Now.AddSeconds(20);
        while (Clock.Now < until && PowerEpoch == epoch)
        {
            if (TvState() != TvOn) return true;
            bool ipSent;
            bool sent = IpPower(false, out ipSent) || ipSent;
            if (!sent)
                sent = SendKey("KEY_POWER", 1000, 1500, delegate { return PowerEpoch == epoch && TvState() == TvOn; });
            if (!sent) { Thread.Sleep(2000); continue; }
            for (int i = 0; i < 6; i++)
            {
                Thread.Sleep(1000);
                if (TvState() != TvOn) return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ input

    // Switch the TV to the PC's input (config pcInput), checking first and verifying after. Right after
    // power-on the IP Control service needs a few seconds, so keep trying for a while.
    // The TV reports the last HDMI input even while an app (YouTube...) is on screen, so a known app
    // being visible also means "switch"; force = switch once anyway (the TV was in use by someone,
    // maybe in an app we do not know). Setting the input the TV already shows only flashes a banner.
    // Speed: with force the switch goes out first, without reading anything (the answer would not
    // change the decision); input and apps are read side by side; the result is checked every 0.4 s,
    // but a switch is only repeated 2.5 s after the last one (the TV needs ~1.5-2 s to leave an app).
    const int InputResendMs = 2500;
    // A TV that was just switched on (or bombarded with requests) has stopped answering for ~25 s.
    const int InputSwitchSeconds = 45;
    static int inputSwitches;   // running now: the TV probe leaves app/input reads to them meanwhile

    static bool InputSwitchRunning { get { return Interlocked.CompareExchange(ref inputSwitches, 0, 0) > 0; } }

    static void EnsurePcInput(string why, DateTime since, bool force, int epoch)
    {
        if (!InputSwitching) return;
        Interlocked.Increment(ref inputSwitches);
        try { EnsurePcInputCore(why, since, force, epoch); }
        finally { Interlocked.Decrement(ref inputSwitches); }
    }

    static void EnsurePcInputCore(string why, DateTime since, bool force, int epoch)
    {
        string target = pcInput.ToUpperInvariant();
        DateTime until = Clock.Now.AddSeconds(InputSwitchSeconds);
        DateTime lastSend = DateTime.MinValue;
        Func<bool> stale = delegate { return PowerEpoch != epoch; };
        // forceDone: no "switch anyway" is owed (none was asked for, or the TV accepted one)
        bool switched = false, forceDone = !force;
        // The TV showed the PC's input after one of our switches. If it then shows another input,
        // someone picked that one with the remote: leave it (it used to be switched back for 45 s).
        bool targetSeen = false;
        string last = "no answer";
        if (force)
        {
            Log(why + ": TV was in use - switching to " + target);
            lastSend = Clock.Now;
            switched = true;
            forceDone = SetInput(target, stale);
        }
        while (Clock.Now < until)
        {
            if (stale()) { Log(why + ": input switch stopped - the PC went to sleep"); return; }
            bool rejected;
            string app;
            string cur = ReadInputAndApp(out app, out rejected);
            if (rejected) { Log(why + ": IP Control token rejected - re-run the installer to pair again"); return; }
            if (cur == target && app == "" && forceDone)
            {
                lastKnownApp = "";
                if (switched) Log(why + ": input switched to " + target + " (" + Secs(since) + " s after start)");
                return;
            }
            if (cur == target && switched) targetSeen = true;
            else if (cur != null && cur != target && targetSeen)
            {
                Log(why + ": someone switched the TV to " + cur + " - left there");
                return;
            }
            bool known = cur != null && app != null;
            if (known)
            {
                string shows = app != "" ? "app " + app : cur;
                last = "TV on " + shows;
                if ((Clock.Now - lastSend).TotalMilliseconds >= InputResendMs)
                {
                    Log(why + ": TV shows " + shows + (cur == target && app == "" ? " (TV was in use - making sure)" : "") + " - switching to " + target);
                    lastSend = Clock.Now;
                    switched = true;
                    if (SetInput(target, stale)) forceDone = true;
                }
            }
            Thread.Sleep(known ? 400 : 700);
        }
        Log(why + ": could not switch the input to " + target + " (" + last + ")");
    }

    // True if the TV answered the switch (right after power-on it may not yet).
    static bool SetInput(string target, Func<bool> abortIf)
    {
        string r = IpControl("inputSourceControl", "\"inputSource\":\"" + target + "\"", 1500, 3000, abortIf);
        return r != null && !r.Contains("\"error\"");
    }

    // Input (null = no answer) and the visible app ("" none, null = no answer), read at the same time.
    // An app check still running from the last call is not started a second time (the TV handles
    // parallel requests badly); its answer is then "unknown" for this call.
    static Thread appCheck;

    static string ReadInputAndApp(out string app, out bool tokenRejected)
    {
        string a = null;
        Thread t = null;
        if (appCheck == null || !appCheck.IsAlive)
            appCheck = t = StartThread("app check", delegate { a = VisibleApp(); }, SmallStack);
        string cur = ReadInput(out tokenRejected);
        app = t != null && t.Join(2 * HttpTimeoutMs + 1000) ? a : null;
        return cur;
    }
}
