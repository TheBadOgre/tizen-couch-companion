// Tests for the helper: compiled together with src\Helper\*.cs (entry point Program.Tests), so they
// reach its private functions. Run them with tests\Run-Tests.ps1.
// Nothing here changes the TV: the race test runs against 127.0.0.1 with a made-up MAC, and the live
// part (--live, needs an installed Couch Companion and the TV on) only reads (power state, input,
// apps) and opens/closes one TLS connection.
using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

static partial class Program
{
    internal static class Tests
    {
        static int failed;
        static void Check(string name, object got, object want)
        {
            string g = got == null ? "<null>" : got.ToString(), w = want == null ? "<null>" : want.ToString();
            if (g == w) Console.WriteLine("  ok    " + name);
            else { Console.WriteLine("  FAIL  " + name + ": got '" + g + "', want '" + w + "'"); failed++; }
        }

        static string Http(string raw, int max = 0)
        {
            int status;
            string body = ReadHttpResponse(new MemoryStream(Encoding.UTF8.GetBytes(raw)), 2000, out status);
            return status + "|" + (body ?? "<null>");
        }

        static string Tmp(string text)
        {
            string p = Path.Combine(Path.GetTempPath(), "cc-helper-test-" + Guid.NewGuid() + ".json");
            File.WriteAllText(p, text, new UTF8Encoding(false));
            return p;
        }

        static int Main(string[] args)
        {
            logPath = Path.Combine(Path.GetTempPath(), "cc-helper-test.log");

            Console.WriteLine("config");
            string good = "{\r\n    \"name\":  \"Couch \\\"Companion\\\" \\u0026 PC\",\r\n    \"ip\":  \"192.0.2.10\",\r\n    \"mac\":  \"aa-bb-cc-00-11-22\",\r\n" +
                          "    \"token\":  \"123\",\r\n    \"wakeOnInput\":  true,\r\n    \"tvOnDelayAfterResume\":  20,\r\n    \"wakeOnInputGraceSeconds\":  99999999999,\r\n    \"keepOffAfterRemote\":  false,\r\n" +
                          "    \"pcInput\":  \"HDMI2\",\r\n    \"ipControlToken\":  \"abc123\",\r\n    \"tvApps\":  [ \"3201234\", \"bad id!\", \"3201234\" ]\r\n}";
            Config c = ParseConfig(Tmp(good));
            Check("parses", c != null, true);
            Check("escaped name", c.Name, "Couch \"Companion\" & PC");
            Check("MAC with dashes", BitConverter.ToString(c.Mac), "AA-BB-CC-00-11-22");
            Check("huge grace does not throw", c.Grace.HasValue, false);
            Check("pcInput", c.PcInput, "HDMI2");
            Check("tvOnDelayAfterResume", c.TvOnDelay, 20);
            Check("tvApps: invalid and duplicate dropped", string.Join(",", c.Apps), "3201234");
            Check("cut off file rejected", ParseConfig(Tmp(good.Substring(0, good.Length / 2))) == null, true);
            Check("empty file rejected", ParseConfig(Tmp("")) == null, true);
            Check("bad ip rejected", ParseConfig(Tmp(good.Replace("192.0.2.10", "999.1.1.1"))) == null, true);
            Check("bad mac rejected", ParseConfig(Tmp(good.Replace("aa-bb-cc-00-11-22", "nope"))) == null, true);
            Check("token with a quote not taken", ParseConfig(Tmp(good.Replace("abc123", "ab\\\"c"))).IpControlToken, "");
            Check("missing file", ParseConfig(@"C:\does\not\exist.json") == null, true);

            Console.WriteLine("HTTP reader");
            Check("content-length", Http("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhelloEXTRA"), "200|hello");
            Check("chunked", Http("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6;x=1\r\n world\r\n0\r\n\r\n"), "200|hello world");
            Check("until close", Http("HTTP/1.0 404 Not Found\r\n\r\nnope"), "404|nope");
            Check("cut off body", Http("HTTP/1.1 200 OK\r\nContent-Length: 50\r\n\r\nshort"), "200|<null>");
            Check("not HTTP", Http("garbage\r\n\r\n"), "0|<null>");
            Check("bad chunk size", Http("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\nhello\r\n0\r\n\r\n"), "200|<null>");
            string err = null;
            try { Http("HTTP/1.1 200 OK\r\n\r\n" + new string('x', MaxHttpBytes + 10)); } catch (IOException e) { err = e.Message; }
            Check("too big throws", err, "the answer is too big");

            Console.WriteLine("WebSocket frames");
            int op;
            byte[] masked = { 0x81, 0x83, 1, 2, 3, 4, (byte)('h' ^ 1), (byte)('i' ^ 2), (byte)('!' ^ 3) };
            byte[] d = ReadFrame(new MemoryStream(masked), out op);
            Check("masked frame", op + "|" + Encoding.ASCII.GetString(d), "1|hi!");
            byte[] negative = { 0x81, 0x7F, 0x80, 0, 0, 0, 0, 0, 0, 1 };
            Check("negative length", ReadFrame(new MemoryStream(negative), out op) == null, true);
            MemoryStream w = new MemoryStream();
            WriteFrame(w, new byte[70000], 2);
            byte[] wf = w.ToArray();
            Check("70000-byte frame uses the 64-bit length", wf[1] & 0x7F, 127);
            Check("70000-byte frame size", wf.Length, 2 + 8 + 4 + 70000);

            Console.WriteLine("clock and stamp");
            Stamp s = new Stamp();
            Check("never set = not recent", s.Within(1e9), false);
            s.Set();
            Check("just set = recent", s.Within(5), true);
            DateTime a = Clock.Now; Thread.Sleep(50); DateTime b = Clock.Now;
            Check("monotonic", b > a, true);
            Check("MinValue is long ago", (Clock.Now - DateTime.MinValue).TotalDays > 3650, true);

            Console.WriteLine("power epoch");
            int e0 = PowerEpoch;
            Check("no sleep, no resume from the sleep clock", CheckSleepClock(), 0L);
            Check("resume broadcast without a sleep is ignored", NoteResumeBroadcast(), false);
            int e1 = NoteSuspend();
            Check("suspend starts an epoch", e1, e0 + 1);
            Check("first resume broadcast counts", NoteResumeBroadcast(), true);
            Check("...and starts an epoch", PowerEpoch, e0 + 2);
            Check("second resume broadcast does not", NoteResumeBroadcast(), false);
            Check("...epoch unchanged", PowerEpoch, e0 + 2);

            Console.WriteLine("power-on race stops when the PC goes to sleep (127.0.0.1, made-up MAC)");
            tvIp = "127.0.0.1";
            tvMac = new byte[] { 0x02, 0, 0, 0, 0, 0x01 };   // locally administered: no real device
            ipControlToken = "";
            TurnOnRace race = new TurnOnRace("test", PowerEpoch);
            bool on = true;
            Thread t = new Thread(delegate() { on = race.Run(30); });
            t.Start();
            Thread.Sleep(1500);
            DateTime t0 = Clock.Now;
            NoteSuspend();
            bool ended = t.Join(3000);
            Check("race ended after the sleep notice", ended, true);
            Check("...within 1.5 s", (Clock.Now - t0).TotalSeconds < 1.5, true);
            Check("...as cancelled, not failed", race.Cancelled, true);
            Check("...and not as 'on'", on, false);
            int bursts = race.WolBursts;
            Thread.Sleep(800);
            Check("no Wake-on-LAN after it ended", race.WolBursts, bursts);
            NoteResumeBroadcast();

            Console.WriteLine("resume wake for an old epoch does not block a new one");
            lock (resumeWakeLock) resumeWakeEpoch = PowerEpoch;    // a wake running in this epoch
            Check("running now", ResumeWakeRunning, true);
            NoteSuspend(); NoteResumeBroadcast();                    // slept and resumed meanwhile
            Check("not 'running' in the new epoch", ResumeWakeRunning, false);
            lock (resumeWakeLock) resumeWakeEpoch = -1;

            string cfgPath = @"C:\ProgramData\CouchCompanion\config.json";
            if (args.Length > 0 && args[0] == "--live" && File.Exists(cfgPath))
            {
                Console.WriteLine("live, read-only (installed config)");
                configPath = cfgPath;
                Check("installed config reads", ReadConfig(), true);
                Console.WriteLine("        TV " + tvIp + ", IP Control " + (HasIpControl ? "paired" : "not paired") + ", pcInput " + pcInput);
                string st = TvState();
                Console.WriteLine("        state: " + st);
                Check("state is a known word", st == TvOn || st == TvStandby || st == TvOffline, true);
                if (st == TvOn && HasIpControl)
                {
                    bool rejected;
                    string input = ReadInput(out rejected);
                    Console.WriteLine("        input: " + (input ?? "<no answer>") + (rejected ? " (token rejected)" : ""));
                    Check("IP Control answer read (new HTTP reader)", input != null, true);
                    string app = VisibleApp(true);
                    Console.WriteLine("        app on screen: " + (app == null ? "<no answer>" : app == "" ? "none" : app));
                    TcpClient tcp;
                    System.Net.Security.SslStream ssl = ConnectTls(IpControlPort, 2000, 3000, out tcp);
                    Check("TLS connection to 1516 opens", ssl != null, true);
                    Check("...and reads as still open", StillOpen(tcp), true);
                    Close(ssl, tcp);
                    Check("...closed reads as not open", StillOpen(tcp), false);
                }
            }

            Console.WriteLine();
            Console.WriteLine(failed == 0 ? "all passed" : failed + " FAILED");
            return failed == 0 ? 0 : 1;
        }
    }
}
