// Samsung "IP Control": JSON-RPC 2.0 over HTTPS on port 1516 ("IP Remote" enabled on the TV).
// Explicit power on/off (KEY_POWER only toggles), and it can read and set the input, which the
// remote-control keys cannot on newer models (KEY_HDMI1..4 are ignored).
// Quirks found on a QE55Q80C (2023):
//   - headers and body must go out in ONE write, and there must be NO "Connection: close" header,
//     otherwise the TV answers {"code": -32700, "message": "Parse error"} to a valid request;
//   - that same "Parse error" is the answer to a missing or rejected token;
//   - the TV keeps ONE token: pairing again (createAccessToken) invalidates the previous one;
//   - one request per connection, but an idle connection is kept open for at least 60 s.

using System;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static partial class Program
{
    const int IpControlPort = 1516;

    static byte[] IpControlRequest(string method, string extraParams)
    {
        string body = "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"" + method + "\",\"params\":{\"AccessToken\":\"" +
                      JsonEscape(ipControlToken) + "\"" + (string.IsNullOrEmpty(extraParams) ? "" : "," + extraParams) + "}}";
        byte[] bb = Encoding.UTF8.GetBytes(body);
        byte[] hb = Encoding.ASCII.GetBytes("POST / HTTP/1.1\r\nHost: " + tvIp + ":" + IpControlPort +
                                            "\r\nAccept: application/json\r\nContent-Type: application/json\r\nContent-Length: " + bb.Length + "\r\n\r\n");
        byte[] all = new byte[hb.Length + bb.Length];
        Buffer.BlockCopy(hb, 0, all, 0, hb.Length);
        Buffer.BlockCopy(bb, 0, all, hb.Length, bb.Length);
        return all;
    }

    // Sends one request on a new connection; returns the response body, or null.
    // abortIf is checked right before the request is written (e.g. "too late, the PC slept meanwhile").
    // sent: the request was written - it may have reached the TV even when no answer came back,
    // which matters before falling back to KEY_POWER (a toggle).
    static string IpControl(string method, string extraParams, int connectMs, int receiveMs, Func<bool> abortIf, out bool sent)
    {
        sent = false;
        byte[] request = IpControlRequest(method, extraParams);
        TcpClient tcp = null;
        SslStream ssl = null;
        try
        {
            ssl = ConnectTls(IpControlPort, connectMs, receiveMs, out tcp);
            if (ssl == null && Armed)
            {
                // Some firmware accepts one IP Control connection at a time (QE55Q80C, 29.11): while the
                // armed one is open every other handshake is refused. Give it up and try once more.
                DisarmIpControl();
                ssl = ConnectTls(IpControlPort, connectMs, receiveMs, out tcp);
                if (ssl != null && !oneIpConnection)
                {
                    // from now on no connection is kept armed; the sleep handler opens a new one
                    oneIpConnection = true;
                    Log("TV accepts one IP Control connection at a time - not keeping one ready for sleep");
                }
            }
            if (ssl == null) return null;
            if (abortIf != null && abortIf()) return null;
            ssl.Write(request, 0, request.Length);
            ssl.Flush();
            sent = true;
            int status;
            return ReadHttpResponse(ssl, receiveMs, out status);
        }
        catch { return null; }
        finally { Close(ssl, tcp); Trim(); }
    }

    static string IpControl(string method, string extraParams, int connectMs = 3000, int receiveMs = 6000, Func<bool> abortIf = null)
    {
        bool sent;
        return IpControl(method, extraParams, connectMs, receiveMs, abortIf, out sent);
    }

    // The TV confirmed a powerControl request.
    static bool PowerAnswered(string response) { return response != null && response.Contains("\"power\""); }

    // Explicit power on/off. True if the TV answered; sent = the request at least left the PC.
    static bool IpPower(bool on, out bool sent)
    {
        sent = false;
        if (!HasIpControl) return false;
        return PowerAnswered(IpControl("powerControl", "\"power\":\"" + (on ? "powerOn" : "powerOff") + "\"", 3000, 6000, null, out sent));
    }

    // Current input ("HDMI1"...), or null. Also updates the TV picture (TvProbe.cs).
    static string ReadInput(out bool tokenRejected)
    {
        tokenRejected = false;
        string r = IpControl("inputSourceControl", null);
        if (r == null) return null;
        if (r.Contains("-32700")) { tokenRejected = true; return null; }
        Match m = Regex.Match(r, "\"inputSource\"\\s*:\\s*\"([^\"]+)\"");
        if (!m.Success) return null;
        string input = m.Groups[1].Value.ToUpperInvariant();
        lastKnownInput = input;
        tvInputAt.Set();
        return input;
    }

    // ------------------------------------------------------------------ armed connection for the sleep handler
    // Windows suspends ~1 s after a sleep from Steam; opening a TLS connection then is a race, and a
    // request still in flight when the PC sleeps finishes only after the resume. So keep a connection
    // open and ready (renewed every 30 s while the TV is on); at sleep only the request is written.

    const int ArmRenewSeconds = 30;
    const int ArmMaxAgeSeconds = 45;

    enum ArmedResult { NotArmed, NoAnswer, Answered }   // NotArmed: nothing was written

    static readonly object armedLock = new object();
    static TcpClient armedTcp;
    static SslStream armedSsl;
    static DateTime armedAt;

    static volatile bool oneIpConnection;   // the TV refuses a second connection while one is open

    // Called by the TV probe every 3 s.
    static void KeepIpControlArmed(string tvState)
    {
        if (!HasIpControl || oneIpConnection) return;
        if (tvState != TvOn) { DisarmIpControl(); return; }
        bool needArm;
        lock (armedLock)
            needArm = armedSsl == null || (Clock.Now - armedAt).TotalSeconds >= ArmRenewSeconds || !StillOpen(armedTcp);
        if (needArm) ArmIpControl();
    }

    static void ArmIpControl()
    {
        int epoch = PowerEpoch;
        TcpClient tcp;
        SslStream ssl = ConnectTls(IpControlPort, 2000, 3000, out tcp);
        if (ssl == null) return;
        lock (armedLock)
        {
            // opened before a sleep or resume that happened meanwhile: dead after it
            if (PowerEpoch != epoch) { Close(ssl, tcp); return; }
            Close(armedSsl, armedTcp);
            armedTcp = tcp; armedSsl = ssl; armedAt = Clock.Now;
        }
    }

    static bool Armed { get { lock (armedLock) return armedSsl != null; } }

    static void DisarmIpControl()
    {
        lock (armedLock)
        {
            Close(armedSsl, armedTcp);
            armedSsl = null; armedTcp = null;
        }
    }

    // An idle connection the TV has closed (or sent anything on - a TLS close alert) reads as readable.
    static bool StillOpen(TcpClient tcp)
    {
        try { return tcp != null && tcp.Client != null && tcp.Connected && !tcp.Client.Poll(0, SelectMode.SelectRead); }
        catch { return false; }
    }

    // Writes "powerOff" on the armed connection and waits up to answerMs for the TV's answer. One
    // request per connection: the connection is used up either way.
    static ArmedResult FireArmedPowerOff(int answerMs)
    {
        TcpClient tcp;
        SslStream ssl;
        lock (armedLock)
        {
            tcp = armedTcp; ssl = armedSsl;
            armedTcp = null; armedSsl = null;
            if (ssl == null) return ArmedResult.NotArmed;
            if ((Clock.Now - armedAt).TotalSeconds > ArmMaxAgeSeconds || !StillOpen(tcp)) { Close(ssl, tcp); return ArmedResult.NotArmed; }
        }
        try
        {
            byte[] req = IpControlRequest("powerControl", "\"power\":\"powerOff\"");
            ssl.Write(req, 0, req.Length);
            ssl.Flush();
        }
        catch { Close(ssl, tcp); return ArmedResult.NotArmed; }
        try
        {
            tcp.ReceiveTimeout = answerMs;
            int status;
            return PowerAnswered(ReadHttpResponse(ssl, answerMs, out status)) ? ArmedResult.Answered : ArmedResult.NoAnswer;
        }
        catch { return ArmedResult.NoAnswer; }
        finally { Close(ssl, tcp); }
    }
}
