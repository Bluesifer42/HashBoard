using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HashBoard.Core;

/// <summary>What the VPN app says right now. Route is the VPN adapter (its address and DNS servers) while it is up.</summary>
public sealed class VpnState
{
    public bool Installed { get; set; }
    public bool AppRunning { get; set; }
    public bool? LoggedIn { get; set; }
    public bool Connected { get; set; }
    public bool Connecting { get; set; }
    public bool Checking { get; set; }
    public bool Interference { get; set; }
    public string Location { get; set; } = "";
    public string Firewall { get; set; } = "";
    public bool? Internet { get; set; }
    public long? DataUsed { get; set; }
    public long? DataLimit { get; set; }
    public string Protocol { get; set; } = "";
    public string Error { get; set; } = "";
    /// <summary>Windscribe's tunnel service has been stuck starting for a while: it can't connect until it is ended.</summary>
    public bool Hung { get; set; }
    public VpnRoute? Route { get; set; }
    public long? DataLeft => DataUsed is long u && DataLimit is long l ? Math.Max(0, l - u) : null;
}

/// <summary>A VPN HashBoard can drive (Windscribe), or just watch (a named network adapter).</summary>
public interface IVpnProvider
{
    string Name { get; }
    bool CanConnect { get; }
    VpnState Status();
    (bool Ok, string Text) Connect(string location);
    (bool Ok, string Text) Disconnect();
    (bool Ok, string Text) SetFirewall(bool on);
    bool StartApp();
}

/// <summary>The VPN adapter, found by name (or description): up, with an IPv4 address.</summary>
public static class VpnAdapters
{
    public static VpnRoute? Find(string match)
    {
        if (string.IsNullOrWhiteSpace(match)) return null;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (!ni.Name.Contains(match, StringComparison.OrdinalIgnoreCase)
                    && !ni.Description.Contains(match, StringComparison.OrdinalIgnoreCase)) continue;
                var p = ni.GetIPProperties();
                var ip = p.UnicastAddresses.Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ip == null) continue;
                return new VpnRoute(ip, p.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList(), ni.Name);
            }
        }
        catch (NetworkInformationException) { }
        return null;
    }
}

/// <summary>
/// Windscribe through its command line (windscribe-cli.exe). Things learned the hard way, kept from Archivist:
///   * any command STARTS the Windscribe app, so nothing is asked while the app is closed;
///   * a second copy refuses to run ("already running"), so HashBoard runs one at a time and retries briefly;
///   * "connect -n" returns at once ("Connection is in progress"); the status shows when it is up;
///   * the status has two layouts (2.16: "Connect state: Connected: Atlanta"; 2.17+: "Connection: Connected to Atlanta").
/// HashBoard never signs in: the app must be signed in already.
/// </summary>
public sealed class WindscribeVpn : IVpnProvider
{
    public const string DefaultCli = @"C:\Program Files\Windscribe\windscribe-cli.exe";
    static readonly SemaphoreSlim CliLock = new(1, 1);

    readonly string[] _cli;
    readonly Func<bool>? _appRunning;
    readonly Func<VpnRoute?> _adapter;
    readonly Func<int?> _tunnel;
    readonly Func<DateTime> _now;
    DateTime? _pendingSince;

    /// <summary>Windscribe's WireGuard tunnel runs as this Windows service while it connects and is up.</summary>
    public const string TunnelService = "WireGuardTunnel$WindscribeWireguard";
    /// <summary>A normal connect leaves "start pending" within seconds; this long and it has hung (seen 2026-12-19:
    /// Windscribe then can't stop it either, so every retry fails until WireguardService.exe is ended).</summary>
    public static readonly TimeSpan HungAfter = TimeSpan.FromSeconds(45);

    /// <param name="cli">The program (and any arguments before the command, e.g. a test's python + script).</param>
    /// <param name="tunnel">The tunnel service's state (WinService codes; null = not there); tests replace it.</param>
    public WindscribeVpn(string[]? cli = null, Func<bool>? appRunning = null, Func<VpnRoute?>? adapter = null,
                         Func<int?>? tunnel = null, Func<DateTime>? now = null)
    {
        _cli = cli is { Length: > 0 } ? cli : new[] { DefaultCli };
        _appRunning = appRunning;
        _adapter = adapter ?? (() => VpnAdapters.Find("windscribe"));
        _tunnel = tunnel ?? (() => WinService.State(TunnelService));
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>Has the tunnel service been stuck starting for HungAfter or longer?</summary>
    public bool TunnelHung()
    {
        if (_tunnel() != WinService.StartPending) { _pendingSince = null; return false; }
        var now = _now();
        _pendingSince ??= now;
        return now - _pendingSince.Value >= HungAfter;
    }

    public string Name => "windscribe";
    public bool CanConnect => true;
    public string CliPath => _cli[^1];
    public bool Installed => File.Exists(CliPath);

    public bool AppRunning()
    {
        if (_appRunning != null) return _appRunning();
        try { var ps = Process.GetProcessesByName("Windscribe"); foreach (var p in ps) p.Dispose(); return ps.Length > 0; }
        catch { return false; }
    }

    public VpnState Status()
    {
        var st = new VpnState { Installed = Installed };
        if (!st.Installed) return st;
        st.AppRunning = AppRunning();
        st.Route = _adapter();
        st.Hung = TunnelHung();
        if (!st.AppRunning) return st;                    // never ask the command line then: it would START the app
        var (_, text) = Run(TimeSpan.FromSeconds(20), "status");
        var low = text.ToLowerInvariant();
        if (!(low.Contains("login") || low.Contains("connect") || low.Contains("firewall")))
        {
            st.Error = text.Length > 0 ? text[..Math.Min(200, text.Length)] : "Windscribe's command line gave no status";
            return st;
        }
        ParseStatus(text, st);
        if (st.Hung && !st.Connected) st.Connecting = false;   // it isn't: it's stuck, and says so instead
        else st.Hung = false;
        return st;
    }

    public bool StartApp()
    {
        var exe = Path.Combine(Path.GetDirectoryName(CliPath) ?? "", "Windscribe.exe");
        if (!File.Exists(exe)) return false;
        try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = true })?.Dispose(); return true; }
        catch { return false; }
    }

    public (bool Ok, string Text) Connect(string location)
    {
        var loc = (location ?? "").Trim();
        var (code, text) = loc.Length > 0 ? Run(TimeSpan.FromSeconds(40), "connect", "-n", loc) : Run(TimeSpan.FromSeconds(40), "connect", "-n");
        return (code == 0, text);
    }

    public (bool Ok, string Text) Disconnect()
    {
        var (code, text) = Run(TimeSpan.FromSeconds(40), "disconnect", "-n");
        return (code == 0, text);
    }

    public (bool Ok, string Text) SetFirewall(bool on)
    {
        var (code, text) = Run(TimeSpan.FromSeconds(30), "firewall", on ? "on" : "off");
        return (code == 0, text);
    }

    /// <summary>One command at a time (a status check while connecting made the connect fail), with short retries
    /// while someone else's copy is running.</summary>
    public (int Code, string Text) Run(TimeSpan limit, params string[] args)
    {
        var end = DateTime.UtcNow + limit;
        (int, string) last = (1, "");
        for (int i = 0; i < 8; i++)
        {
            var left = end - DateTime.UtcNow;
            if (!CliLock.Wait(left > TimeSpan.Zero ? left : TimeSpan.FromSeconds(2))) return (1, "Windscribe's command line is busy");
            try { last = RunOnce(args, left > TimeSpan.FromSeconds(2) ? left : TimeSpan.FromSeconds(2)); }
            finally { CliLock.Release(); }
            if (!last.Item2.Contains("already running", StringComparison.OrdinalIgnoreCase) || DateTime.UtcNow >= end) return last;
            Thread.Sleep(500);
        }
        return last;
    }

    (int, string) RunOnce(string[] args, TimeSpan limit)
    {
        try
        {
            var psi = new ProcessStartInfo(_cli[0])
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in _cli.Skip(1).Concat(args)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(limit))
            {
                try { p.Kill(true); } catch { }
                return (1, "Windscribe didn't answer in time");
            }
            p.WaitForExit();
            return (p.ExitCode, (o.Result + e.Result).Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (1, $"couldn't run Windscribe's command line ({ex.Message})");
        }
    }

    static readonly Regex LeadIn = new(@"^(?::|to\b)\s*", RegexOptions.IgnoreCase);
    static readonly Regex Bracketed = new(@"\s*[\[(].*$");
    static readonly Regex Size = new(@"([\d][\d.,\s]*)\s*([KMGT]?i?B|bytes?)\b", RegexOptions.IgnoreCase);

    /// <summary>windscribe-cli status, either layout, into the state.</summary>
    public static void ParseStatus(string text, VpnState st)
    {
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || !line.Contains(':')) continue;
            bool star = line.StartsWith('*');
            line = line.TrimStart('*').Trim();
            int colon = line.IndexOf(':');
            var key = line[..colon].Trim().ToLowerInvariant();
            var val = line[(colon + 1)..].Trim();
            var low = val.ToLowerInvariant();
            switch (key)
            {
                case "login state" or "login":
                    st.LoggedIn = low == "logged in";
                    if (low.StartsWith("error")) st.Error = val;
                    break;
                case "connect state" or "connection":
                    if (low.StartsWith("connected"))
                    {
                        st.Connected = true;
                        st.Checking = star || low.Contains("checking");
                        st.Interference = low.Contains("interference");
                        st.Location = Place(val["connected".Length..]);
                    }
                    else if (low.StartsWith("connecting"))
                    {
                        st.Connecting = true;
                        st.Location = Place(val["connecting".Length..]);
                    }
                    else if (low.StartsWith("error") || low.StartsWith("disconnected due")) st.Error = val;
                    break;
                case "firewall state" or "firewall": st.Firewall = val; break;
                case "internet connectivity" or "internet": st.Internet = low.StartsWith("available"); break;
                case "data usage":
                    var parts = val.Split('/', 2);
                    st.DataUsed = ParseSize(parts[0]);
                    st.DataLimit = parts.Length > 1 && parts[1].Contains("unlimited", StringComparison.OrdinalIgnoreCase) ? null
                                 : parts.Length > 1 ? ParseSize(parts[1]) : null;
                    break;
                case "protocol": st.Protocol = val; break;
            }
        }
    }

    static string Place(string rest) => Bracketed.Replace(LeadIn.Replace(rest.Trim(), ""), "").Trim();

    /// <summary>"1.2 GB", "10.00 GiB", "512 bytes", "1,5 GB" (a decimal comma) - 1024-based.</summary>
    public static long? ParseSize(string text)
    {
        var m = Size.Match(text ?? "");
        if (!m.Success) return null;
        var num = m.Groups[1].Value.Replace(" ", "").Replace("\u00a0", "");
        num = num.Contains(',') && !num.Contains('.') ? num.Replace(',', '.') : num.Replace(",", "");
        long unit = m.Groups[2].Value.ToLowerInvariant() switch
        {
            "b" or "byte" or "bytes" => 1, "kb" or "kib" => 1L << 10, "mb" or "mib" => 1L << 20,
            "gb" or "gib" => 1L << 30, "tb" or "tib" => 1L << 40, _ => 0,
        };
        if (unit == 0 || !double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
        return (long)(v * unit);
    }
}

/// <summary>Any other VPN: HashBoard can't switch it, it only watches for its network adapter (by name).</summary>
public sealed class AdapterVpn : IVpnProvider
{
    readonly string _match;
    public AdapterVpn(string match) => _match = match ?? "";
    public string Name => "adapter";
    public bool CanConnect => false;
    public VpnState Status()
    {
        var r = VpnAdapters.Find(_match);
        return new VpnState { Installed = _match.Length > 0, AppRunning = true, Connected = r != null, Route = r, Location = r?.Adapter ?? "" };
    }
    public (bool Ok, string Text) Connect(string location) => (false, "HashBoard can't switch this VPN on: switch it on in its own app.");
    public (bool Ok, string Text) Disconnect() => (false, "HashBoard can't switch this VPN off: switch it off in its own app.");
    public (bool Ok, string Text) SetFirewall(bool on) => (false, "Only Windscribe's firewall can be set from HashBoard.");
    public bool StartApp() => false;
}

/// <summary>One place Windscribe can connect to (a city). Value is what "connect" is given.</summary>
public sealed record VpnLocation(string Country, string Cc, string City, string Value, IReadOnlyList<string> Nicks, bool Pro, double? TzHours);

/// <summary>
/// Windscribe's locations, from its public server list (no account involved), so a location is picked from a list,
/// never typed. Fetched at most once a day; the last good copy is used when it can't be. Only cities outside the UK
/// (getting past its blocks is what the VPN is for) whose country allows P2P, in Windscribe's own order.
/// </summary>
public static class VpnLocations
{
    public const string Url = "https://assets.windscribe.com/serverlist/mob-v2/0/0";
    static readonly HashSet<string> SkipCountries = new(StringComparer.OrdinalIgnoreCase) { "GB" };
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static List<VpnLocation> Parse(string json)
    {
        var rows = new List<VpnLocation>();
        var seen = new HashSet<string>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return rows;
        foreach (var c in data.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            var cc = Str(c, "country_code").ToUpperInvariant();
            if (SkipCountries.Contains(cc) || !Truthy(c, "p2p") || (c.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number && s.GetInt32() != 1)) continue;
            double? tz = double.TryParse(Str(c, "tz_offset").Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : null;
            var country = Str(c, "name") is { Length: > 0 } n ? n : cc;
            bool premiumOnly = Truthy(c, "premium_only");
            var cities = new Dictionary<string, (List<string> Nicks, bool Pro)>();
            var order = new List<string>();
            if (c.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
                foreach (var g in groups.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object) continue;
                    var city = Str(g, "city").Trim();
                    if (city.Length == 0) continue;
                    if (!cities.TryGetValue(city, out var row)) { row = (new List<string>(), true); order.Add(city); }
                    if (Str(g, "nick") is { Length: > 0 } nick) row.Nicks.Add(nick);
                    if (!Truthy(g, "pro") && !premiumOnly) row.Pro = false;
                    cities[city] = row;
                }
            foreach (var city in order)
                if (seen.Add(cc + "|" + city.ToLowerInvariant()))
                    rows.Add(new VpnLocation(country, cc, city, city, cities[city].Nicks, cities[city].Pro, tz));
        }
        return rows;
    }

    /// <summary>(rows, when fetched, problem or ""): the copy from today, else a fresh one, else the last good copy.</summary>
    public static (List<VpnLocation> Rows, DateTime? At, string Problem) Load(string cachePath, bool force = false, Func<string>? fetch = null, DateTime? now = null)
    {
        var at = now ?? DateTime.Now;
        (DateTime At, List<VpnLocation> Rows)? cached = null;
        try
        {
            if (File.Exists(cachePath))
            {
                var c = JsonSerializer.Deserialize<Cache>(File.ReadAllText(cachePath));
                if (c?.Rows is { Count: > 0 }) cached = (c.At, c.Rows);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        if (cached is { } fresh && !force && at - fresh.At < TimeSpan.FromHours(24)) return (fresh.Rows, fresh.At, "");
        try
        {
            var rows = Parse((fetch ?? (() => Http.GetStringAsync(Url).GetAwaiter().GetResult()))());
            if (rows.Count == 0) throw new InvalidDataException("it came back empty");
            try { File.WriteAllText(cachePath, JsonSerializer.Serialize(new Cache { At = at, Rows = rows })); } catch (IOException) { }
            return (rows, at, "");
        }
        catch (Exception ex)
        {
            if (cached is { } old) return (old.Rows, old.At, $"Windscribe's list couldn't be fetched just now ({ex.Message}), so this is the copy from before.");
            return (new List<VpnLocation>(), null, $"Windscribe's list of locations couldn't be fetched ({ex.Message}).");
        }
    }

    sealed class Cache { public DateTime At { get; set; } public List<VpnLocation> Rows { get; set; } = new(); }

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), _ => "" } : "";

    static bool Truthy(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.String => (v.GetString() ?? "") is { Length: > 0 } s && s != "0", _ => false,
        };
}

/// <summary>A Windows service's state, asked with query rights only (any user may). null when it isn't there.</summary>
public static class WinService
{
    public const int Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;

    public static int? State(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr scm = OpenSCManagerW(null, null, 0x0001), svc = IntPtr.Zero;   // SC_MANAGER_CONNECT
        if (scm == IntPtr.Zero) return null;
        try
        {
            svc = OpenServiceW(scm, name, 0x0004);                              // SERVICE_QUERY_STATUS
            if (svc == IntPtr.Zero) return null;
            return QueryServiceStatus(svc, out var st) ? (int)st.CurrentState : null;
        }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus { public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, SpecificExitCode, CheckPoint, WaitHint; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool QueryServiceStatus(IntPtr svc, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CloseServiceHandle(IntPtr h);
}
