// CouchCompanionHelper - the Couch Companion background helper. Runs in the user's session, without a window.
//
// What it does (boot/logon are covered by the scheduled task "Couch Companion - Power On",
// shutdown by the machine shutdown script; both use CouchCompanion.ps1):
//   PC goes to sleep        TV off - but only while it shows this PC          PowerEvents.cs
//   PC woken by a person    TV on, and switched to the PC's input             PowerOnOff.cs
//   wake on input (option)  mouse/keyboard used while the TV is off -> on     MainLoop.cs
//   keep off (option)       TV came back on by itself after the remote        MainLoop.cs
//                           switched it off -> off again
//
// How it talks to the TV (LAN only):
//   :8001 HTTP        power state, which app is visible                       TvHttp.cs
//   :1516 HTTPS       "IP Control" JSON-RPC: power on/off, read/set input     IpControl.cs
//   :8002 WSS         remote-control channel: KEY_POWER (fallback)            RemoteChannel.cs
//   UDP 9/7/40000     Wake-on-LAN (fallback when the TV left the network)     WakeOnLan.cs
// TvProbe.cs keeps a fresh picture of the TV (state, input, app) for the sleep handler, which has
// no time to ask (Windows suspends ~1 s after a sleep from Steam).
//
// Rules that keep it robust (also in CLAUDE.md):
//   - intervals and timeouts use Clock.Now (monotonic), never DateTime.UtcNow: Windows corrects the
//     wall clock at every resume, and NTP or a user can move it;
//   - anything that takes a while remembers PowerEpoch and stops once it changes (PowerEvents.cs):
//     what it was doing belongs to the PC's state before a sleep or a resume;
//   - threads start through StartThread: an exception is logged and ends only that thread.
//
// Compiled at install time with the C# compiler that ships with Windows (.NET Framework 4.x),
// so it is C# 5: no string interpolation, no expression-bodied members.
//
// Usage: CouchCompanionHelper.exe [path\to\config.json]          (default: config.json next to the exe)
//        CouchCompanionHelper.exe --off [path\to\config.json]    one-shot: switch the TV off and exit

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static partial class Program
{
    // ------------------------------------------------------------------ config (config.json)

    static string configPath;
    static DateTime configReadAt = DateTime.MinValue;
    const int ConfigRereadSeconds = 60;    // picks up a new IP / token saved by CouchCompanion.ps1

    // Read by every thread, replaced as a whole by ReadConfig.
    static volatile string tvIp = "";
    static volatile byte[] tvMac;
    static volatile string clientName = "Couch Companion";   // name shown on the TV for the remote channel
    static volatile string token = "";            // remote-channel pairing token
    static volatile string pcInput = "";          // e.g. "HDMI1": the TV input this PC is on ("" = never switch)
    static volatile string ipControlToken = "";   // IP Control (port 1516) pairing token
    static volatile string[] extraAppIds = new string[0];   // "tvApps": more app ids that count as "not the PC"
    static volatile int graceSeconds = 15;        // wake on input: the TV must be off this long first
    static volatile bool wakeOnInput = true;
    static volatile bool keepOff = true;
    static volatile int tvOnDelay;                // "tvOnDelayAfterResume": s after a resume before the TV is turned on

    static bool InputSwitching { get { return !string.IsNullOrEmpty(pcInput) && HasIpControl; } }
    static bool HasIpControl { get { return !string.IsNullOrEmpty(ipControlToken); } }

    // ------------------------------------------------------------------ entry point

    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--off")
        {
            // One-shot: switch the TV off over the network and exit (also handy for a hotkey).
            configPath = args.Length > 1 ? args[1] : DefaultConfigPath();
            logPath = Path.Combine(Path.GetTempPath(), "CouchCompanionHelper-off.log");
            if (!ReadConfig()) return 1;
            return PowerOff(PowerEpoch) ? 0 : 2;
        }

        bool first;
        using (Mutex mutex = new Mutex(true, @"Local\CouchCompanion-Helper", out first))
        {
            // One per session. The logon task also re-runs every 5 min: a second copy exits here,
            // and a helper that died comes back.
            if (!first) return 0;

            configPath = args.Length > 0 ? args[0] : DefaultConfigPath();
            logPath = Path.Combine(LogDir(), "watcher.log");

            // An unhandled error would otherwise end the process silently (the logon task brings it
            // back within 5 min, but the TV would not follow the PC meanwhile).
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log("CRASH: " + e.ExceptionObject);
            };

            if (!ReadConfig()) { Log("cannot read " + configPath + " (nor its .bak) - exiting, the logon task tries again in 5 min"); return 1; }
            Log("started, TV " + tvIp + " (wake on input: " + wakeOnInput + ", keep off: " + keepOff + ", TV on " + tvOnDelay + " s after resume)");
            StartPowerListener();
            StartRemoteKeeper();
            StartTvProbe();
            while (true)
            {
                try { RunMainLoop(); }
                catch (Exception e) { Log("main loop error, restarting it: " + e.Message); Thread.Sleep(2000); }
            }
        }
    }

    static string DefaultConfigPath() { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json"); }

    static string LogDir()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CouchCompanion");
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch { return Path.GetTempPath(); }
    }

    // config.json is written by CouchCompanion.ps1 (ConvertTo-Json) as a whole file at once (temp file
    // + replace, the previous version kept as config.json.bak). A few regexes are enough and keep the
    // helper free of a JSON library. Nothing is applied unless the whole file reads as a complete
    // config: a read that fails keeps the settings already in use, then tries the .bak.
    static bool ReadConfig()
    {
        configReadAt = Clock.Now;
        Config c = ParseConfig(configPath);
        if (c == null)
        {
            c = ParseConfig(configPath + ".bak");
            if (c != null && !configBakLogged) { configBakLogged = true; Log("config.json unreadable - using config.json.bak"); }
        }
        else configBakLogged = false;
        if (c == null) return tvMac != null;

        string oldIp = tvIp;
        tvIp = c.Ip;
        tvMac = c.Mac;
        if (c.Name != null) clientName = c.Name;
        if (c.Token != null) token = c.Token;
        if (c.Grace.HasValue) graceSeconds = c.Grace.Value;
        if (c.WakeOnInput.HasValue) wakeOnInput = c.WakeOnInput.Value;
        if (c.KeepOff.HasValue) keepOff = c.KeepOff.Value;
        tvOnDelay = c.TvOnDelay.HasValue ? c.TvOnDelay.Value : 0;
        pcInput = c.PcInput;
        ipControlToken = c.IpControlToken;
        if (c.Apps != null) extraAppIds = c.Apps;

        if (oldIp.Length > 0 && oldIp != c.Ip)
        {
            // connections opened to the old address are useless now
            Log("TV address changed in config.json: " + oldIp + " -> " + c.Ip);
            DropKeep("TV address changed");
            DisarmIpControl();
        }
        return true;
    }

    static bool configBakLogged;

    sealed class Config
    {
        public string Ip, Name, Token, PcInput, IpControlToken;
        public byte[] Mac;
        public string[] Apps;
        public int? Grace, TvOnDelay;
        public bool? WakeOnInput, KeepOff;
    }

    // null = missing, unreadable, or not a complete config (e.g. read while it was being written).
    static Config ParseConfig(string path)
    {
        string json;
        try
        {
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader r = new StreamReader(f, Encoding.UTF8, true))
                json = r.ReadToEnd();
        }
        catch { return null; }
        json = json.Trim();
        if (!json.StartsWith("{") || !json.EndsWith("}")) return null;

        Config c = new Config();
        c.Ip = JsonString(json, "ip");
        IPAddress a;
        if (c.Ip == null || c.Ip.Split('.').Length != 4 || !IPAddress.TryParse(c.Ip, out a) || a.AddressFamily != AddressFamily.InterNetwork) return null;
        c.Mac = ParseMac(JsonString(json, "mac"));
        if (c.Mac == null) return null;

        c.Name = JsonString(json, "name");
        c.Token = JsonString(json, "token");
        c.WakeOnInput = JsonBool(json, "wakeOnInput");
        c.KeepOff = JsonBool(json, "keepOffAfterRemote");
        Match grace = Regex.Match(json, "\"wakeOnInputGraceSeconds\"\\s*:\\s*(\\d+)");
        int g;
        if (grace.Success && int.TryParse(grace.Groups[1].Value, out g)) c.Grace = Math.Min(g, 3600);
        Match delay = Regex.Match(json, "\"tvOnDelayAfterResume\"\\s*:\\s*(\\d+)");
        int dl;
        if (delay.Success && int.TryParse(delay.Groups[1].Value, out dl)) c.TvOnDelay = Math.Min(dl, 120);

        // both go into IP Control requests: only plain values are taken
        string inp = JsonString(json, "pcInput");
        c.PcInput = inp != null && Regex.IsMatch(inp, "^[A-Za-z0-9]{1,16}$") ? inp : "";
        string ipt = JsonString(json, "ipControlToken");
        c.IpControlToken = ipt != null && Regex.IsMatch(ipt, "^[A-Za-z0-9._-]{1,256}$") ? ipt : "";

        Match apps = Regex.Match(json, "\"tvApps\"\\s*:\\s*\\[([^\\]]*)\\]");
        if (apps.Success)
        {
            List<string> ids = new List<string>();
            foreach (Match m in Regex.Matches(apps.Groups[1].Value, "\"([A-Za-z0-9._]{1,64})\""))
                if (!ids.Contains(m.Groups[1].Value)) ids.Add(m.Groups[1].Value);
            c.Apps = ids.ToArray();
        }
        return c;
    }

    // A JSON string value (escapes decoded), null if the key is not there.
    static string JsonString(string json, string key)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        if (!m.Success) return null;
        string s = m.Groups[1].Value;
        if (s.IndexOf('\\') < 0) return s;
        StringBuilder sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch != '\\' || i + 1 >= s.Length) { sb.Append(ch); continue; }
            char e = s[++i];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u':
                    int code;
                    if (i + 4 < s.Length && int.TryParse(s.Substring(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                    { sb.Append((char)code); i += 4; }
                    else sb.Append(e);
                    break;
                default: sb.Append(e); break;   // \" \\ \/
            }
        }
        return sb.ToString();
    }

    static bool? JsonBool(string json, string key)
    {
        Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)");
        if (!m.Success) return null;
        return m.Groups[1].Value == "true";
    }

    // "AA:BB:CC:00:11:22", "aa-bb-cc-00-11-22" or "AABBCC001122" -> 6 bytes; null if not a MAC.
    static byte[] ParseMac(string s)
    {
        if (s == null) return null;
        string hex = Regex.Replace(s, "[:\\-.\\s]", "");
        if (!Regex.IsMatch(hex, "^[0-9A-Fa-f]{12}$")) return null;
        byte[] m = new byte[6];
        for (int i = 0; i < 6; i++) m[i] = Convert.ToByte(hex.Substring(2 * i, 2), 16);
        return m;
    }

    // For values put into JSON requests.
    static string JsonEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    // ------------------------------------------------------------------ shared helpers

    // The TV uses self-signed certificates (ports 8002 and 1516).
    static bool AcceptAnyCertificate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
    {
        return true;
    }

    // TCP + TLS to the TV. null = no connection within connectMs, or the handshake failed. ioMs bounds
    // every read and write, the handshake included.
    static SslStream ConnectTls(int port, int connectMs, int ioMs, out TcpClient tcpOut)
    {
        tcpOut = null;
        string ip = tvIp;
        TcpClient tcp = new TcpClient();
        try
        {
            IAsyncResult ar = tcp.BeginConnect(ip, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(connectMs) || !tcp.Connected) { Close(null, tcp); return null; }
            tcp.EndConnect(ar);
            tcp.NoDelay = true;   // small requests and key presses: send them now
            tcp.ReceiveTimeout = ioMs;
            tcp.SendTimeout = ioMs;
            SslStream ssl = new SslStream(tcp.GetStream(), false, AcceptAnyCertificate);
            ssl.AuthenticateAsClient(ip, null, System.Security.Authentication.SslProtocols.Tls12, false);
            tcpOut = tcp;
            return ssl;
        }
        catch { Close(null, tcp); return null; }
    }

    static void Close(Stream s, TcpClient tcp)
    {
        try { if (s != null) s.Close(); } catch { }
        try { if (tcp != null) tcp.Close(); } catch { }
    }

    // Every background thread: an exception is logged and ends only this thread (an unhandled one
    // would end the whole helper). Background threads never keep the process alive.
    static Thread StartThread(string name, ThreadStart body, int maxStackSize = 0)
    {
        Thread t = new Thread(delegate()
        {
            try { body(); }
            catch (Exception e) { Log(name + " failed: " + e.Message); }
        }, maxStackSize);
        t.Name = name;
        t.IsBackground = true;
        t.Start();
        return t;
    }

    [DllImport("kernel32.dll")]
    static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();   // a pseudo handle: nothing to close

    // Give idle pages back to Windows after network work; the helper sleeps 99.9% of the time.
    static void Trim()
    {
        SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    static string Secs(DateTime since) { return ((Clock.Now - since).TotalSeconds).ToString("0.0"); }
    static string Ms(DateTime since) { return (int)(Clock.Now - since).TotalMilliseconds + " ms"; }

    // ------------------------------------------------------------------ log

    static string logPath;
    const long LogMaxBytes = 500000;
    static readonly object logLock = new object();   // every thread logs; take no other lock inside

    internal static void Log(string message)
    {
        lock (logLock)
        {
            try
            {
                FileInfo f = new FileInfo(logPath);
                if (f.Exists && f.Length > LogMaxBytes)
                {
                    // keep one previous log instead of losing the history
                    string old = Path.ChangeExtension(logPath, ".old.log");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(logPath, old);
                }
                File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch { }
        }
    }
}

// Monotonic time for every interval and timeout. GetTickCount64 keeps counting while the PC sleeps
// (so "30 s ago" means 30 s of real time, as with the wall clock) but never jumps: Windows corrects
// the wall clock at every resume (System log, Kernel-General 1), and NTP or a user may move it.
// Counted from a base far from DateTime.MinValue, so MinValue ("never") is always long ago.
static class Clock
{
    [DllImport("kernel32.dll")]
    static extern ulong GetTickCount64();

    static readonly DateTime Base = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static long TickMs { get { return (long)GetTickCount64(); } }
    public static DateTime Now { get { return Base.AddMilliseconds(GetTickCount64()); } }
}

// A point in time shared between threads ("when did X last happen?"). Never set = long ago.
sealed class Stamp
{
    long ticks;   // Clock.Now ticks, 0 = never

    public void Set() { Interlocked.Exchange(ref ticks, Clock.Now.Ticks); }
    public void Clear() { Interlocked.Exchange(ref ticks, 0); }
    public bool Within(double seconds)
    {
        long t = Interlocked.Read(ref ticks);
        return t != 0 && Clock.Now.Ticks - t < TimeSpan.FromSeconds(seconds).Ticks;
    }
}
