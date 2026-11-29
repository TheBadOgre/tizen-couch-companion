// Windows power events: the PC going to sleep (TV off) and resuming (TV on, see PowerOnOff.cs), and
// the power epoch that stops whatever was still running for the PC's previous state.

using System;
using System.Threading;
using System.Windows.Forms;

// Hidden top-level window: the only way for a windowless app to get WM_POWERBROADCAST.
// (Message-only windows do not receive broadcasts.)
sealed class PowerWindow : NativeWindow
{
    const int WM_POWERBROADCAST = 0x0218;
    const int PBT_APMSUSPEND = 0x0004;
    const int PBT_APMRESUMESUSPEND = 0x0007;
    const int PBT_APMRESUMEAUTOMATIC = 0x0012;

    public PowerWindow() { CreateHandle(new CreateParams()); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_POWERBROADCAST)
        {
            // An exception must not leave here: it would end the message loop (or show a dialog),
            // and the helper would no longer hear about sleep at all.
            try
            {
                long e = m.WParam.ToInt64();
                if (e == PBT_APMSUSPEND) Program.OnSuspend();
                // RESUMEAUTOMATIC comes with every resume, including timer wake-ups (Windows Update)
                // with nobody there; RESUMESUSPEND only when a person woke the PC (or once they touch it).
                else if (e == PBT_APMRESUMEAUTOMATIC) Program.OnResume(false);
                else if (e == PBT_APMRESUMESUSPEND) Program.OnResume(true);
            }
            catch (Exception ex) { Program.Log("power event error: " + ex.Message); }
        }
        base.WndProc(ref m);
    }
}

static partial class Program
{
    const int SuspendDeadlineMs = 1500;   // nothing may be sent later than this after the sleep notice
    const int ArmedAnswerMs = 500;        // how long the sleep handler waits for the TV to answer "powerOff"
    const int QuietSeconds = 180;         // keep-off mode pauses this long around sleep and resume
    const long SleepClockThresholdMs = 3000;   // the sleep clock moved more than this = the PC slept

    static PowerWindow powerWindow;       // kept referenced so it is not collected

    static void StartPowerListener()
    {
        // Exceptions in window procedures are handled here, never by a dialog (must be set before
        // the first window exists).
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log("sleep listener error: " + e.Exception.Message); };
        Thread t = new Thread(delegate()
        {
            // The window is the only way to hear about sleep: if its message loop ever ends, start it again.
            while (true)
            {
                try
                {
                    powerWindow = new PowerWindow();
                    Application.Run();
                    Log("sleep listener stopped - starting it again");
                }
                catch (Exception e) { Log("sleep listener failed, starting it again: " + e.Message); }
                try { if (powerWindow != null) powerWindow.DestroyHandle(); } catch { }
                Thread.Sleep(2000);
            }
        });
        t.Name = "sleep listener";
        t.IsBackground = true;
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    // ------------------------------------------------------------------ the power epoch

    // +1 when the PC goes to sleep, +1 when it resumes. Everything that takes a while (power-on race,
    // input switch, power-off retries) remembers the epoch it started in and stops once it changes:
    // a powerOn still being retried while the PC goes to sleep would switch the TV back on right
    // after our powerOff, and one frozen during the sleep would end after the resume as "failed"
    // (its 60 s were used up by the sleep) while blocking the new resume's own attempt.
    static int powerEpoch;
    internal static int PowerEpoch { get { return Interlocked.CompareExchange(ref powerEpoch, 0, 0); } }

    // A resume shows itself up to three times: PBT_APMRESUMEAUTOMATIC, PBT_APMRESUMESUSPEND, and the
    // sleep clock moving (MainLoop; the only sign if both broadcasts were missed). Only the first sign
    // after a sleep counts; resumeLock keeps that decision in one place.
    static readonly object resumeLock = new object();
    static bool awake = true;                     // false from PBT_APMSUSPEND until the first sign of the resume
    static long sleepClockSeen = SleepClockMs();  // the sleep clock when last looked at

    static int NoteSuspend()
    {
        lock (resumeLock)
        {
            awake = false;
            return Interlocked.Increment(ref powerEpoch);
        }
    }

    // A resume broadcast: true if it is the first sign of this resume.
    static bool NoteResumeBroadcast()
    {
        lock (resumeLock)
        {
            long now = SleepClockMs();
            bool slept = now - sleepClockSeen > SleepClockThresholdMs;   // a sleep whose PBT_APMSUSPEND was missed
            sleepClockSeen = now;
            if (awake && !slept) return false;   // already noted (the other broadcast, or the sleep clock)
            awake = true;
            Interlocked.Increment(ref powerEpoch);
            return true;
        }
    }

    // MainLoop, every 0.5 s: how long the PC slept since the last look (0 if it did not). A sleep found
    // here is always the first sign of that resume: a broadcast that came first has reset the clock.
    static long CheckSleepClock()
    {
        lock (resumeLock)
        {
            long now = SleepClockMs();
            long slept = now - sleepClockSeen;
            sleepClockSeen = now;
            if (slept <= SleepClockThresholdMs) return 0;
            awake = true;
            Interlocked.Increment(ref powerEpoch);
            return slept;
        }
    }

    // ------------------------------------------------------------------ resume

    // While the PC sleeps its own network is down, so the TV reads "offline"; after resume it reads
    // "on" again. Keep-off mode must not take that for "the TV came back on by itself".
    static readonly Stamp quietSince = new Stamp();
    static void Quiet() { quietSince.Set(); }
    static bool IsQuiet() { return quietSince.Within(QuietSeconds); }

    static volatile bool resumed;            // tells the main loop to forget the TV state history

    // Set after a resume that may have been automatic: the TV is turned on only once a person shows
    // up (RESUMESUSPEND, or the first keyboard/mouse input as a fallback).
    static volatile bool pendingUserResume;

    static readonly Stamp resumedAt = new Stamp();   // when the last resume was noticed

    // Once per resume: what was measured or opened before the sleep is stale.
    static void AfterResume()
    {
        resumedAt.Set();
        DisarmIpControl();
        Quiet();
        resumed = true;
        DropKeep("PC resumed - connection from before sleep is stale");   // reconnect fresh
    }

    internal static void OnResume(bool byUser)
    {
        if (NoteResumeBroadcast()) AfterResume();
        if (byUser)
        {
            pendingUserResume = false;
            StartResumeWake();
        }
        else if (!pendingUserResume && !ResumeWakeRecently())
        {
            pendingUserResume = true;
            Log("PC resumed - waiting for a person before turning the TV on (could be a timer wake-up)");
        }
    }

    // ------------------------------------------------------------------ PC going to sleep: TV off

    // Set when a power-off went out at sleep; the next resume wake takes it (TakeOffAtSleep). After a
    // short sleep the TV can still report "on" (QE55Q80C: 39 s after "powerOff"), so that resume must
    // not take "on" for "already on" (see TurnOnRace).
    static int offAtSleep;
    static void MarkOffAtSleep() { Interlocked.Exchange(ref offAtSleep, 1); }
    static bool TakeOffAtSleep() { return Interlocked.Exchange(ref offAtSleep, 0) != 0; }

    // Windows suspends ~1 s after a sleep from Steam. Anything not sent by then must NOT be sent
    // later: the handler would carry on after the resume, and a late KEY_POWER (a toggle) once
    // switched the TV OFF right after a wake. Hence: decide from what is already known (TvProbe),
    // send over connections opened in advance, and give up after a hard deadline.
    internal static void OnSuspend()
    {
        // From here on nothing may turn the TV on: a power-on race or input switch still running
        // stops, and nothing it has in flight is written any more.
        int epoch = NoteSuspend();
        Quiet();
        pendingUserResume = false;
        DateTime t0 = Clock.Now;
        Func<bool> tooLate = delegate
        {
            return (Clock.Now - t0).TotalMilliseconds > SuspendDeadlineMs || PowerEpoch != epoch;
        };
        Func<int> msLeft = delegate { return SuspendDeadlineMs - (int)(Clock.Now - t0).TotalMilliseconds; };
        try
        {
            string known = lastKnownState;
            bool stateKnown = tvStateAt.Within(6);
            // Only standby is a sure "off": a TV that is starting up sometimes does not answer for a few
            // seconds, and "offline" then left it on (29.11, 15:43). An IP Control powerOff to a TV
            // that really is off does nothing; KEY_POWER (a toggle) still needs a known "on".
            if (stateKnown && known == TvStandby) { Log("PC going to sleep, TV already in standby - nothing to do"); DisarmIpControl(); return; }

            string input;
            string other = WhatElseTvShows(out input);
            if (other != null)
            {
                Log("PC going to sleep - TV shows " + other + " - left on");
                DisarmIpControl();
                return;
            }
            string inputNote = " (input " + (input ?? "unknown") + ")";

            // 1. IP Control "powerOff" on the armed connection: explicit (cannot turn a TV on), instant.
            //    The answer is awaited briefly: a connection the TV had already closed would otherwise
            //    swallow the request without a trace.
            ArmedResult armed = FireArmedPowerOff(Math.Max(50, Math.Min(ArmedAnswerMs, msLeft())));
            if (armed == ArmedResult.Answered)
            {
                MarkOffAtSleep();
                Log("PC going to sleep - TV off via IP Control (armed connection) in " + Ms(t0) + inputNote);
                return;
            }
            bool ipSent = armed == ArmedResult.NoAnswer;
            if (ipSent) Log("PC going to sleep - no answer on the armed IP Control connection (" + Ms(t0) + "), sending again");

            // 2. KEY_POWER on the kept-open remote channel - only to a TV known to be on (it toggles),
            //    and only if no IP Control request left the PC (a "powerOff" landing late plus the
            //    toggle would turn the TV back on).
            if (!ipSent && stateKnown && known == TvOn && SendKeyOnKeptChannel("KEY_POWER"))
            {
                MarkOffAtSleep();
                Thread.Sleep(150);
                Log("PC going to sleep - KEY_POWER sent over kept-open connection in " + Ms(t0) + inputNote);
                return;
            }

            // 3. A new IP Control connection while there is time. After an unanswered request this is
            //    a repeat, and a second "powerOff" is harmless.
            if (!tooLate() && HasIpControl)
            {
                bool sent;
                string r = IpControl("powerControl", "\"power\":\"powerOff\"", Math.Min(400, Math.Max(100, msLeft())),
                                     Math.Max(200, Math.Min(600, msLeft())), tooLate, out sent);
                if (r != null)
                {
                    MarkOffAtSleep();
                    if (tooLate()) Log("PC going to sleep - IP Control power off answered late (" + Ms(t0) + ")");
                    else Log("PC going to sleep - TV off via IP Control (new connection) in " + Ms(t0) + inputNote);
                    return;
                }
                ipSent |= sent;
            }
            if (ipSent)
            {
                MarkOffAtSleep();
                Log("PC going to sleep - IP Control power off sent, but no answer before the deadline (" + Ms(t0) + ")" + inputNote);
                return;
            }
            Log("PC going to sleep - nothing could be sent in time (" + Ms(t0) + "); the TV stays on");
        }
        catch (Exception e) { Log("sleep handler error: " + e.Message); }
    }

    // The TV is only switched off while it shows this PC. Returns what it shows instead (for the log),
    // or null. input = the input last seen, null if not known recently.
    static string WhatElseTvShows(out string input)
    {
        input = null;
        if (!InputSwitching) return null;
        if (tvInputAt.Within(10)) input = lastKnownInput;
        if (input == null) return null;
        if (input != pcInput.ToUpperInvariant()) return input + ", not the PC (" + pcInput + ")";
        // the TV reports the last HDMI input even while an app is on screen
        string app = lastKnownApp;
        if (!string.IsNullOrEmpty(app)) return "the app " + app + ", not the PC";
        return null;
    }
}
