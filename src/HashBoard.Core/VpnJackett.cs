using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HashBoard.Core;

/// <summary>
/// Jackett and the VPN route (kept from Archivist): Jackett must be set to go online through the route (its own
/// proxy setting: SOCKS5, 127.0.0.1, the route's port), and a watch for any Jackett connection that went straight to
/// the internet instead (its connections to the route are on 127.0.0.1, so anything else skipped it, from home).
/// </summary>
public sealed class JackettWatch
{
    public static string ConfigPath => Path.Combine(Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData", "Jackett", "ServerConfig.json");
    static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase) { "jackettconsole", "jackett", "jacketttray" };
    const int Socks5 = 2;              // Jackett's "Proxy type": -1 off, 0 HTTP, 1 SOCKS4, 2 SOCKS5

    readonly string _config;
    readonly int _port;
    readonly Func<IEnumerable<TcpConn>> _connections;
    readonly Func<int, string?> _processName;
    HashSet<(int, int, string, int)> _seen = new();
    readonly Dictionary<int, bool> _pids = new();

    /// <summary>When Jackett last went online without the route (from home). Cleared when the owner has seen it.</summary>
    public DateTime? WentHomeAt { get; private set; }
    public int WentHomeCount { get; private set; }

    public JackettWatch(int port, string? config = null, Func<IEnumerable<TcpConn>>? connections = null, Func<int, string?>? processName = null)
    {
        _port = port; _config = config ?? ConfigPath;
        _connections = connections ?? TcpOwners.Connections;
        _processName = processName ?? (pid => { try { using var p = Process.GetProcessById(pid); return p.ProcessName; } catch { return null; } });
    }

    public bool Installed => File.Exists(_config);

    /// <summary>Is Jackett's proxy setting the VPN route (SOCKS5, 127.0.0.1 or localhost, the route's port)?</summary>
    public bool PointsAtRoute()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_config));
            var r = doc.RootElement;
            int type = r.TryGetProperty("ProxyType", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : -1;
            var url = (r.TryGetProperty("ProxyUrl", out var u) ? u.GetString() ?? "" : "").Trim().ToLowerInvariant();
            if (url.Contains("://")) url = url[(url.IndexOf("://") + 3)..];
            url = url.TrimEnd('/');
            var host = url.Split(':')[0];
            int port = r.TryGetProperty("ProxyPort", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32()
                     : url.Contains(':') && int.TryParse(url.Split(':')[1], out var up) ? up : 0;
            return type == Socks5 && host is "127.0.0.1" or "localhost" && port == _port;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Are the proxy's user name and password both saved (even empty)? Jackett's SOCKS library refuses to work when
    /// either is missing (null in its settings file, which is what a hand-edited file has): every request then fails
    /// inside Jackett before it reaches the route, Jackett's "all" search drops the failures without logging them, and
    /// every search comes back empty in a few milliseconds. Found 2026-12-01 after five days of empty searches.
    /// </summary>
    public bool HasProxySignIn()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_config));
            var r = doc.RootElement;
            return r.TryGetProperty("ProxyUsername", out var u) && u.ValueKind == JsonValueKind.String
                && r.TryGetProperty("ProxyPassword", out var p) && p.ValueKind == JsonValueKind.String;
        }
        catch (Exception) { return false; }
    }

    /// <summary>One look at Jackett's own connections; true when a new one went straight out (from home).</summary>
    public bool Look(DateTime now)
    {
        List<TcpConn> live;
        try { live = _connections().Where(c => c.Live && c.Pid > 0 && VpnAddress.IsInternet(c.Remote)).ToList(); }
        catch (Exception) { return false; }
        if (_pids.Count > 500) _pids.Clear();
        var direct = live.Where(c => IsJackett(c.Pid)).ToList();
        var keys = direct.Select(c => (c.Pid, c.LocalPort, c.Remote.ToString(), c.RemotePort)).ToHashSet();
        var fresh = keys.Where(k => !_seen.Contains(k)).ToList();
        _seen = keys;                       // each connection is noted once, however long it stays open
        if (fresh.Count == 0) return false;
        WentHomeAt = now; WentHomeCount = fresh.Count;
        return true;
    }

    public void Clear() { WentHomeAt = null; WentHomeCount = 0; }

    bool IsJackett(int pid)
    {
        if (!_pids.TryGetValue(pid, out var j)) _pids[pid] = j = _processName(pid) is string n && Images.Contains(n);
        return j;
    }

    /// <summary>What's wrong, in words ("" = nothing).</summary>
    public string Problem()
    {
        if (!Installed) return "";
        if (!PointsAtRoute())
            return $"Jackett isn't set to go online through the VPN route: in Jackett's settings set Proxy type SOCKS5, Proxy URL 127.0.0.1, Proxy port {_port}, Proxy username jackett and any password.";
        if (!HasProxySignIn())
            return "Jackett's proxy setting has no user name or password saved, and without both every Jackett search comes back empty (it fails inside Jackett, without an error). In Jackett's settings set Proxy username to jackett and any password, save, and restart Jackett.";
        if (WentHomeAt is DateTime at)
            return $"Jackett went online from your home connection at {at:HH:mm} without going through the VPN route.";
        return "";
    }
}

/// <summary>A TCP connection on this PC (IPv4), with the program that owns it.</summary>
public sealed record TcpConn(IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort, int State, int Pid)
{
    /// <summary>SYN_SENT, ESTABLISHED, FIN_WAIT1/2, CLOSE_WAIT, CLOSING, LAST_ACK.</summary>
    public bool Live => State is 3 or 5 or 6 or 7 or 8 or 9 or 10;
}
