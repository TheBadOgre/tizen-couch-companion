// The TV's plain HTTP API on port 8001: power state, and whether a given app is on screen.
// Also the HTTP response reader shared with IP Control (port 1516).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static partial class Program
{
    const int HttpPort = 8001;
    const int HttpTimeoutMs = 1500;
    const int MaxHttpBytes = 256 * 1024;   // the TV's answers are a few KB; anything bigger is not one

    // TV power states
    const string TvOn = "on";
    const string TvStandby = "standby";   // the TV answers, screen off ("network standby")
    const string TvOffline = "offline";   // no answer at all

    // GET /api/v2/ -> device.PowerState
    static string TvState(int timeoutMs = HttpTimeoutMs)
    {
        string text = HttpGet8001("/api/v2/", timeoutMs);
        if (text == null) return TvOffline;
        Match m = Regex.Match(text, "\"PowerState\"\\s*:\\s*\"(\\w+)\"");
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : TvOn;   // models without PowerState: reachable = on
    }

    // GET on port 8001; returns the body of a 200 answer, or null. Plain HTTP/1.0 over a socket:
    // loading the HttpWebRequest stack costs ~10 MB of RAM.
    static string HttpGet8001(string path, int timeoutMs = HttpTimeoutMs)
    {
        int status;
        return HttpGet8001(path, timeoutMs, out status);
    }

    // status: the HTTP status code, 0 = no answer (a 404 means "not installed", no answer means nothing)
    static string HttpGet8001(string path, int timeoutMs, out int status)
    {
        status = 0;
        string ip = tvIp;
        TcpClient tcp = new TcpClient();
        try
        {
            IAsyncResult ar = tcp.BeginConnect(ip, HttpPort, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs) || !tcp.Connected) return null;
            tcp.EndConnect(ar);
            tcp.ReceiveTimeout = timeoutMs;
            tcp.SendTimeout = timeoutMs;
            NetworkStream s = tcp.GetStream();
            byte[] req = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.0\r\nHost: " + ip + "\r\n\r\n");
            s.Write(req, 0, req.Length);
            string body = ReadHttpResponse(s, 2 * timeoutMs, out status);
            return status == 200 ? body : null;
        }
        catch { return null; }
        finally { Close(null, tcp); Trim(); }
    }

    // Reads one HTTP/1.x response: by Content-Length, chunked, or (neither) until the connection
    // closes. Returns the body whatever the status (status = its code, 0 if there was none), or null
    // if the answer is incomplete, not HTTP, or bigger than MaxHttpBytes. totalMs bounds the whole
    // read; each single read is bounded by the socket's receive timeout.
    static string ReadHttpResponse(Stream s, int totalMs, out int status)
    {
        status = 0;
        HttpReader r = new HttpReader(s, MaxHttpBytes, totalMs);
        string line = r.ReadLine();
        if (line == null) return null;
        Match m = Regex.Match(line, "^HTTP/1\\.[01] (\\d{3})");
        if (!m.Success) return null;
        status = int.Parse(m.Groups[1].Value);

        long length = -1;
        bool chunked = false;
        while ((line = r.ReadLine()) != null && line.Length > 0)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line.Substring(0, colon).Trim();
            string value = line.Substring(colon + 1).Trim();
            long v;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && long.TryParse(value, out v) && v >= 0) length = v;
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && value.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) chunked = true;
        }
        if (line == null) return null;   // closed inside the headers

        MemoryStream body = new MemoryStream();
        if (chunked)
        {
            while (true)
            {
                string size = r.ReadLine();
                if (size == null) return null;
                int semi = size.IndexOf(';');
                if (semi >= 0) size = size.Substring(0, semi);
                int n;
                if (!int.TryParse(size.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out n) || n < 0) return null;
                if (n == 0) break;   // trailers are not needed
                if (!r.CopyTo(body, n)) return null;
                r.ReadLine();        // the CRLF after the chunk
            }
        }
        else if (length >= 0)
        {
            if (length > MaxHttpBytes || !r.CopyTo(body, length)) return null;
        }
        else r.CopyToEnd(body);
        return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
    }

    // ------------------------------------------------------------------ apps on the TV
    // While an app (YouTube, Netflix...) is on screen, IP Control still reports the last HDMI input,
    // so "input = HDMI1" does not mean the PC is shown. The TV cannot list the foreground app, but
    // GET /api/v2/applications/<id> tells whether that one app is visible. So: check the known apps
    // installed on this TV (found once, refreshed every 10 minutes) plus any ids in config "tvApps".
    // Keep in sync with $script:TvKnownAppIds in CouchCompanion.Core.ps1.
    static readonly string[] KnownAppIds = {
        "111299001912",   // YouTube
        "3201907018807",  // Netflix
        "11101200001",    // Netflix (older)
        "3201910019365",  // Prime Video
        "3201512006785",  // Prime Video (older)
        "3201901017640",  // Disney+
        "3201606009684",  // Spotify
        "3201807016597",  // Apple TV
        "3202301029760",  // HBO Max
        "3201601007230",  // HBO Max (older)
        "3201512006963",  // Plex
        "3202010022079",  // Browser
        "org.tizen.browser"
    };
    // An app installed later (or reinstalled) is found at the next refresh; one uninstalled is dropped
    // at once (404). A refresh is 13 small requests, ~0.2 s on a TV that is on.
    const int AppListRefreshMinutes = 10;
    static volatile string[] installedApps = new string[0];
    static DateTime appsFoundAt = DateTime.MinValue;   // MinValue = the TV has never answered the check
    static readonly object appsRefreshLock = new object();   // one refresh at a time
    static readonly object appsListLock = new object();      // changes to installedApps

    static volatile string lastVisibleAppId = "";   // asked first: the app seen last is the likeliest

    // Name of a known app visible on the TV, "" if none, null if the TV did not answer.
    // One request at a time, on purpose: asking all apps at once (7-13 connections) right after the
    // TV came on got answers for only 1-3 of them, and once the TV stopped answering anything for
    // ~25 s. One after the other takes ~0.3 s on a TV that is up, 1-2 s right after power-on.
    // refreshStale: renew an old app list first - only from the idle probe, never on the way to an
    // input switch.
    static string VisibleApp(bool refreshStale = false)
    {
        if (appsFoundAt == DateTime.MinValue ||
            (refreshStale && (Clock.Now - appsFoundAt).TotalMinutes > AppListRefreshMinutes)) RefreshInstalledApps();
        if (appsFoundAt == DateTime.MinValue) return null;   // never answered: unknown
        List<string> ids = new List<string>(installedApps);
        if (ids.Count == 0) return "";   // none of the known apps is installed, so none can be on screen
        string first = lastVisibleAppId;
        if (ids.Remove(first)) ids.Insert(0, first);
        bool answered = false;
        foreach (string id in ids)
        {
            int status;
            string r = HttpGet8001("/api/v2/applications/" + id, HttpTimeoutMs, out status);
            if (status != 0) answered = true;   // a 404 is an answer too: the app is just not there
            if (status == 404) { DropApp(id); continue; }
            if (r == null) continue;
            if (Regex.IsMatch(r, "\"visible\"\\s*:\\s*true")) { lastVisibleAppId = id; return AppName(r, id); }
        }
        return answered ? "" : null;
    }

    // Uninstalled since the list was made.
    static void DropApp(string id)
    {
        lock (appsListLock)
        {
            List<string> left = new List<string>(installedApps);
            if (!left.Remove(id)) return;
            installedApps = left.ToArray();
        }
        Log("app " + id + " is no longer installed on the TV");
    }

    const int SmallStack = 128 * 1024;

    // Two threads may want a refresh (the TV probe and an input switch): the second one does not ask
    // the TV the same 13 questions again at the same time, it uses the list there is.
    static void RefreshInstalledApps()
    {
        if (!Monitor.TryEnter(appsRefreshLock)) return;
        try { FindInstalledApps(); }
        finally { Monitor.Exit(appsRefreshLock); }
    }

    // Which known apps are installed. Only a 404 means "not installed": an app that did not answer
    // keeps what it was before, so a TV that is slow to answer cannot shrink the list (it once lost
    // Netflix that way, and Netflix on screen then looked like the PC).
    static void FindInstalledApps()
    {
        List<string> found = new List<string>();
        List<string> names = new List<string>();
        List<string> candidates = new List<string>(KnownAppIds);
        foreach (string id in extraAppIds) if (!candidates.Contains(id)) candidates.Add(id);
        List<string> before = new List<string>(installedApps);
        int answered = 0, unanswered = 0;
        foreach (string id in candidates)
        {
            int status;
            string r = HttpGet8001("/api/v2/applications/" + id, HttpTimeoutMs, out status);
            if (status != 0) answered++; else unanswered++;
            bool installed = status == 200 || (status == 0 && before.Contains(id));
            if (!installed || found.Contains(id)) continue;
            found.Add(id);
            names.Add(r != null ? AppName(r, id) : id);
        }
        if (answered == 0) return;   // TV not answering: keep the old list, try again later
        lock (appsListLock) installedApps = found.ToArray();
        // a partial answer is used now, and asked again in 5 minutes instead of 10
        appsFoundAt = unanswered == 0 ? Clock.Now : Clock.Now.AddMinutes(5 - AppListRefreshMinutes);
        Log("apps checked for 'not the PC': " + (names.Count > 0 ? string.Join(", ", names.ToArray()) : "none of the known apps is installed") +
            (unanswered > 0 ? " (" + unanswered + " did not answer - asking again later)" : ""));
    }

    static string AppName(string appJson, string fallback)
    {
        Match m = Regex.Match(appJson, "\"name\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : fallback;
    }
}

// Reads an HTTP response from a stream: buffered, with a size limit and an overall time limit (each
// single read is bounded by the socket's own timeout).
sealed class HttpReader
{
    readonly Stream s;
    readonly byte[] buf = new byte[4096];
    readonly int maxBytes;
    readonly DateTime until;
    int pos, len, total;

    public HttpReader(Stream s, int maxBytes, int totalMs)
    {
        this.s = s;
        this.maxBytes = maxBytes;
        until = Clock.Now.AddMilliseconds(totalMs);
    }

    bool Fill()
    {
        if (pos < len) return true;
        if (Clock.Now > until) throw new IOException("the answer took too long");
        len = s.Read(buf, 0, buf.Length);
        pos = 0;
        if (len <= 0) { len = 0; return false; }
        total += len;
        if (total > maxBytes) throw new IOException("the answer is too big");
        return true;
    }

    // A line without its CRLF; null if the connection closed before anything was read.
    public string ReadLine()
    {
        StringBuilder sb = new StringBuilder();
        while (true)
        {
            if (!Fill()) return sb.Length > 0 ? sb.ToString() : null;
            byte c = buf[pos++];
            if (c == '\n') return sb.ToString().TrimEnd('\r');
            if (sb.Length >= 8192) throw new IOException("header line too long");
            sb.Append((char)c);
        }
    }

    public bool CopyTo(MemoryStream into, long count)
    {
        while (count > 0)
        {
            if (!Fill()) return false;
            int n = (int)Math.Min(count, len - pos);
            into.Write(buf, pos, n);
            pos += n;
            count -= n;
        }
        return true;
    }

    public void CopyToEnd(MemoryStream into)
    {
        while (Fill())
        {
            into.Write(buf, pos, len - pos);
            pos = len;
        }
    }
}
