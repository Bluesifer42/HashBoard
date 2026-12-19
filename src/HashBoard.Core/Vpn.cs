using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace HashBoard.Core;

/// <summary>The owner's VPN choices (VPN page). Saved in settings.json, so they are in the backup.</summary>
public sealed class VpnSettings
{
    /// <summary>windscribe (HashBoard drives it), adapter (any other VPN: HashBoard only watches its adapter), none.</summary>
    public string Provider { get; set; } = "windscribe";
    /// <summary>Where Windscribe connects (a city from its list). Automatic mode never connects without one.</summary>
    public string Location { get; set; } = "";
    /// <summary>Switch on when something needs the VPN, and off again once nothing has for LingerMinutes.</summary>
    public bool Automatic { get; set; } = true;
    public int LingerMinutes { get; set; } = 10;
    /// <summary>For "adapter": part of the VPN adapter's name (or description).</summary>
    public string Adapter { get; set; } = "";
    /// <summary>windscribe-cli.exe, when it isn't in Windscribe's usual place.</summary>
    public string CliPath { get; set; } = "";

    public static readonly int[] LingerChoices = { 5, 10, 30, 60 };
    public static string[] Providers => new[] { "windscribe", "adapter", "none" };
}

/// <summary>What survives a restart (vpn-state.json; not in the backup: it is about this PC right now).</summary>
public sealed class VpnSaved
{
    /// <summary>HashBoard switched the VPN on (so it may switch it off). False = the owner did: it stays on.</summary>
    public bool AutoConnected { get; set; }
    /// <summary>Kept on until then (the linger), so a restart doesn't switch it off under someone's feet.</summary>
    public DateTime KeepUntil { get; set; }
    /// <summary>The home connection's address, to prove the VPN route doesn't leave from it. Never shown or logged.</summary>
    public string HomeIp { get; set; } = "";
    public string HomeLoc { get; set; } = "";
    public DateTime HomeAt { get; set; }
}

/// <summary>The last check of where the VPN route really leaves from (Cloudflare's trace page). Places only.</summary>
public sealed record VpnProof(DateTime At, bool Ok, string RoutePlace, string HomePlace, string Detail, int Epoch);

/// <summary>Someone who asked for the VPN (a program through the route, Archivist, a module, a grab).</summary>
public sealed record VpnAsker(string Who, DateTime At);

/// <summary>
/// The VPN's rules, kept from Archivist and now shared by everything on the PC that needs a VPN:
///   * automatic: something that needs the VPN switches it on (one connect, however many ask at once; at most one
///     try a minute; never without a chosen location), and it goes off once nothing has needed it for the linger time
///     and no connection through the route is open;
///   * a connection the owner made himself is never switched off (it is HashBoard's only when HashBoard asked for it
///     within the last two minutes before it came up, or when automatic was switched on while it was already up);
///   * when the owner switches it off, it stays off until something new asks for it;
///   * proof: after it comes up (and every 15 minutes) the route is checked to leave from somewhere other than home.
/// The provider (Windscribe's command line) is slow, so callers run Tick and Connect off the UI thread.
/// </summary>
public sealed class VpnController
{
    public static readonly TimeSpan OwnerWindow = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RetryGap = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ProofEvery = TimeSpan.FromMinutes(15);

    readonly Func<VpnSettings> _settings;
    readonly Func<VpnSettings, IVpnProvider> _makeProvider;
    readonly Func<DateTime> _now;
    readonly string? _statePath;
    readonly Func<int> _openConnections;
    readonly object _lock = new();
    IVpnProvider? _provider;
    string _providerKey = "";
    bool _looked, _suppressed, _proofRunning;
    DateTime _askedAt, _retryAt, _proofDue, _fastUntil, _lastRefresh, _savedAt;
    int _epoch;
    readonly Dictionary<string, DateTime> _askers = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Who still needs it, and until when (their linger), so one finishing doesn't switch it off under another.</summary>
    readonly Dictionary<string, DateTime> _holds = new(StringComparer.OrdinalIgnoreCase);

    public VpnSaved Saved { get; }
    public VpnState Last { get; private set; } = new();
    public DateTime CheckedAt { get; private set; }
    public string Busy { get; private set; } = "";
    public string ConnectError { get; private set; } = "";
    public VpnProof? Proof { get; private set; }
    /// <summary>Asks the trace page (bound to the route, or not): (address, place) - for the proof; tests replace it.</summary>
    public Func<IPAddress?, CancellationToken, Task<(string Ip, string Place)>> Trace { get; set; } = VpnTrace.AskAsync;
    public event Action? Changed;
    public Action<string> Log { get; set; } = _ => { };

    public VpnController(Func<VpnSettings> settings, Func<VpnSettings, IVpnProvider> makeProvider, string? statePath,
                         Func<int> openConnections, Func<DateTime>? now = null)
    {
        _settings = settings; _makeProvider = makeProvider; _statePath = statePath; _openConnections = openConnections;
        _now = now ?? (() => DateTime.Now);
        _firstRun = statePath != null && !File.Exists(statePath);
        Saved = statePath != null && File.Exists(statePath) ? JsonFile.Load<VpnSaved>(statePath) : new VpnSaved();
    }

    /// <summary>The very first start (no saved state yet): a VPN that is already on under automatic was switched on by
    /// what managed it before HashBoard (Archivist), so it is automatic's, not the owner's.</summary>
    bool _firstRun;

    public VpnSettings Settings => _settings();
    public bool AutoOn => Settings.Automatic && Settings.Provider == "windscribe";
    public TimeSpan Linger => TimeSpan.FromMinutes(Math.Clamp(Settings.LingerMinutes, 1, 240));
    /// <summary>Tick quickly (every 2 s) for a while after a connect or disconnect, so the page catches up.</summary>
    public bool Fast => _now() < _fastUntil || Busy.Length > 0;
    public bool Up => Last.Connected && Last.Route != null;
    /// <summary>When it last came up (as HashBoard saw it).</summary>
    public DateTime UpSince { get; private set; }
    /// <summary>How long it has been up; null while it isn't. Unknown (up before HashBoard looked) counts as long.</summary>
    public TimeSpan? UpFor => Up ? (UpSince == default ? TimeSpan.MaxValue : _now() - UpSince) : null;

    public IVpnProvider Provider
    {
        get
        {
            lock (_lock)
            {
                var s = Settings;
                var key = $"{s.Provider}|{s.Adapter}|{s.CliPath}";
                if (_provider == null || key != _providerKey) { _provider = _makeProvider(s); _providerKey = key; }
                return _provider;
            }
        }
    }

    /// <summary>Everyone who asked for the VPN in the last hour, newest first.</summary>
    public IReadOnlyList<VpnAsker> Askers()
    {
        lock (_lock)
        {
            var cut = _now() - TimeSpan.FromHours(1);
            return _askers.Where(kv => kv.Value > cut).Select(kv => new VpnAsker(kv.Key, kv.Value)).OrderByDescending(a => a.At).ToList();
        }
    }

    // ------------------------------------------------------------------ looking
    /// <summary>Ask the provider how things are (slow: off the UI thread).</summary>
    public VpnState Refresh()
    {
        var st = Settings.Provider == "none" ? new VpnState() : Provider.Status();
        var now = _now();
        bool changed;
        lock (_lock)
        {
            bool wasUp = Last.Connected;
            changed = wasUp != st.Connected || Last.Location != st.Location || Last.Connecting != st.Connecting || Last.AppRunning != st.AppRunning
                      || Last.Hung != st.Hung;
            if (st.Hung && !Last.Hung) Log("vpn: Windscribe's tunnel service has hung (stuck starting): it can't connect until WireguardService.exe is ended");
            else if (!st.Hung && Last.Hung) Log("vpn: Windscribe's tunnel service is no longer stuck");
            if (_firstRun)
            {
                _firstRun = false;
                if (st.Connected && AutoOn) { Saved.AutoConnected = true; Saved.KeepUntil = now + Linger; }
                SaveState(true);
            }
            if (!wasUp && st.Connected)
            {
                // came up: HashBoard's own only if it asked just before (after a restart, the saved flag stands)
                if (Saved.AutoConnected && _looked && now - _askedAt > OwnerWindow) { Saved.AutoConnected = false; SaveState(true); }
                _epoch++; _proofDue = now + TimeSpan.FromSeconds(4); Proof = null; UpSince = now;
                _retryAt = DateTime.MinValue;        // it worked: the next time something needs it, connect at once
                VpnDns.Forget();
                Log($"vpn: up ({st.Location})");
            }
            else if (wasUp && !st.Connected)
            {
                _epoch++; Proof = null;
                if (Saved.AutoConnected) { Saved.AutoConnected = false; SaveState(true); }
                VpnDns.Forget();
                Log("vpn: down");
            }
            _looked = true; Last = st; CheckedAt = now; _lastRefresh = now;
        }
        if (changed) Changed?.Invoke();
        return st;
    }

    /// <summary>The regular look (every 10 s, or 2 s while fast): refresh; reconnect for open connections; switch off
    /// HashBoard's own connection once nothing needs it; prove the route.</summary>
    public void Tick()
    {
        Refresh();
        var now = _now();
        if (AutoOn)
        {
            int open = _openConnections();
            if (!Last.Connected && open > 0 && !_suppressed) AutoConnect();
            if (Last.Connected && Saved.AutoConnected && now >= Saved.KeepUntil && open == 0 && Busy.Length == 0 && !_proofRunning)
            {
                Log("vpn: nothing has needed it for a while: switching it off");
                Disconnect(auto: true);
            }
        }
        if (Up && !_proofRunning && (Proof == null || Proof.Epoch != _epoch || now >= _proofDue))
            _ = CheckAsync();
        else if (!Last.Connected && Settings.Provider != "none" && !_proofRunning && string.IsNullOrEmpty(Saved.HomeIp) && now >= _proofDue)
        {
            _proofDue = now + TimeSpan.FromMinutes(5);
            _ = LearnHomeAsync();
        }
    }

    // ------------------------------------------------------------------ needing it
    /// <summary>
    /// Someone needs the VPN: keep it on for the linger time, switch it on (automatic), and wait for it - up to wait.
    /// The route when up; otherwise why not. Never anything that would send the traffic the home way.
    /// </summary>
    public async Task<(VpnRoute? Route, string Why)> NeedAsync(string who, TimeSpan wait, CancellationToken ct = default)
    {
        var s = Settings;
        if (s.Provider == "none") return (null, "no VPN is chosen (HashBoard's VPN page)");
        Wanted(who);
        var start = _now();
        var end = start + wait;
        while (true)
        {
            if (Up)
            {
                if (Proof is { Ok: false } p && p.Epoch == _epoch)
                    return (null, "the VPN route was found leaving from your home connection, so nothing goes through it (HashBoard's VPN page)");
                return (Last.Route, "");
            }
            if (!AutoOn && !Last.Connected)
                return (null, s.Provider == "adapter" ? "the VPN is off (switch it on in its own app)" : "the VPN is off, and automatic is off (HashBoard's VPN page)");
            if (_now() - start > TimeSpan.FromSeconds(3) && Busy.Length == 0 && (Last.Hung || Last.LoggedIn == false || Last.Error.Length > 0 || s.Location.Length == 0 || !Last.Installed))
                return (null, WhyDown());
            if (_now() >= end || ct.IsCancellationRequested) return (null, Busy.Length > 0 ? "the VPN didn't come up in time (" + Busy.TrimEnd('.') + ")" : WhyDown());
            if (Busy.Length == 0 && _now() - _lastRefresh > TimeSpan.FromSeconds(2))
            {
                bool mine;
                lock (_lock) { mine = _now() - _lastRefresh > TimeSpan.FromSeconds(2); if (mine) _lastRefresh = _now(); }
                if (mine) await Task.Run(Refresh, ct).ConfigureAwait(false);
                if (!Last.Connected && AutoOn && !_suppressed) AutoConnect();
            }
            try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return (null, "stopped waiting"); }
        }
    }

    /// <summary>Keep it on for the linger time from now, and switch it on if it is off (automatic).</summary>
    public void Wanted(string who)
    {
        var now = _now();
        lock (_lock)
        {
            _suppressed = false;
            var key = string.IsNullOrWhiteSpace(who) ? "a program" : who.Trim();
            _askers[key] = now;
            _holds[key] = now + Linger;
            var until = now + Linger;
            if (until > Saved.KeepUntil) { Saved.KeepUntil = until; SaveState(false); }
        }
        if (AutoOn && !Last.Connected) AutoConnect();
    }

    /// <summary>
    /// Someone that asked for the VPN has finished (a grab, a download). If nothing else still needs it, it goes off
    /// <see cref="DoneGrace"/> later instead of after the linger: long enough for the next job in a queue to ask again
    /// without the VPN dropping in between. Things that never say they're done keep the linger as before.
    /// </summary>
    public void Done(string who)
    {
        var now = _now();
        lock (_lock)
        {
            _holds.Remove(string.IsNullOrWhiteSpace(who) ? "a program" : who.Trim());
            foreach (var gone in _holds.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _holds.Remove(gone);
            var until = _holds.Count > 0 ? _holds.Values.Max() : now + DoneGrace;
            if (until < Saved.KeepUntil) { Saved.KeepUntil = until; SaveState(true); }
            _fastUntil = now + DoneGrace + TimeSpan.FromSeconds(15);     // look often, so it goes off on time
        }
        Log($"vpn: {who} has finished with it");
    }

    /// <summary>How long after the last "done" the VPN goes off (when nothing else needs it).</summary>
    public static readonly TimeSpan DoneGrace = TimeSpan.FromSeconds(20);

    void AutoConnect()
    {
        var now = _now();
        lock (_lock)
        {
            if (Last.Connected || Busy.Length > 0 || Settings.Location.Length == 0 || now < _retryAt) return;
            _retryAt = now + RetryGap;
            _askedAt = now;
            Saved.AutoConnected = true; SaveState(true);
        }
        Log($"vpn: switching it on ({Settings.Location}) because something needs it");
        _ = Task.Run(() => ConnectNow(Settings.Location));
    }

    // ------------------------------------------------------------------ the owner's buttons (and automatic's)
    /// <summary>The owner's Connect: his connection, so it stays on until he disconnects. Returns at once.</summary>
    public (bool Ok, string Text) Connect(string? location = null)
    {
        var p = Provider;
        if (!p.CanConnect) return (false, "HashBoard can't switch this VPN on: switch it on in its own app.");
        if (!Last.Installed && p is WindscribeVpn w && !w.Installed) return (false, "Windscribe isn't installed.");
        var loc = string.IsNullOrWhiteSpace(location) ? Settings.Location : location.Trim();
        lock (_lock)
        {
            if (Busy.Length > 0) return (false, Busy);
            _suppressed = false;
            if (Saved.AutoConnected) { Saved.AutoConnected = false; SaveState(true); }
            _askedAt = DateTime.MinValue;
        }
        _ = Task.Run(() => ConnectNow(loc));
        return (true, loc.Length > 0 ? $"Connecting to {loc}..." : "Connecting...");
    }

    void ConnectNow(string location)
    {
        var p = Provider;
        try
        {
            SetBusy("Connecting...");
            ConnectError = "";
            if (p is WindscribeVpn w && !w.AppRunning())
            {
                SetBusy("Starting Windscribe...");
                w.StartApp();
                for (int i = 0; i < 40; i++)
                {
                    Thread.Sleep(1000);
                    var st = Refresh();
                    if (st.AppRunning && st.LoggedIn != null) break;
                }
                if (Last.LoggedIn == false) { ConnectError = "Windscribe isn't signed in - sign in in the Windscribe app."; return; }
            }
            SetBusy(location.Length > 0 ? $"Connecting to {location}..." : "Connecting...");
            var (ok, text) = p.Connect(location);
            if (!ok)
            {
                var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "it didn't say why";
                ConnectError = line.Length > 200 ? line[..200] : line;
                Log("vpn: connect failed: " + ConnectError);
            }
        }
        finally
        {
            _fastUntil = _now() + TimeSpan.FromSeconds(60);
            SetBusy("");
        }
    }

    /// <summary>Switch it off. The owner's: it then stays off until something new needs it.</summary>
    public (bool Ok, string Text) Disconnect(bool auto = false)
    {
        var p = Provider;
        if (!p.CanConnect) return (false, "HashBoard can't switch this VPN off: switch it off in its own app.");
        lock (_lock)
        {
            if (!auto) _suppressed = true;
            if (Saved.AutoConnected) { Saved.AutoConnected = false; SaveState(true); }
            _fastUntil = _now() + TimeSpan.FromSeconds(60);
        }
        if (p is WindscribeVpn w && !w.AppRunning()) return (true, "Windscribe isn't running, so the VPN is off.");
        var (ok, text) = p.Disconnect();
        Refresh();
        return (ok || !Last.Connected, ok ? "Disconnected." : text);
    }

    public (bool Ok, string Text) SetFirewall(bool on)
    {
        var p = Provider;
        if (p is WindscribeVpn w && !w.AppRunning()) return (false, "Windscribe isn't running.");
        var r = p.SetFirewall(on);
        _fastUntil = _now() + TimeSpan.FromSeconds(20);
        return r;
    }

    /// <summary>Automatic was just switched on: a connection that is already up becomes HashBoard's to switch off.</summary>
    public void Adopt()
    {
        lock (_lock)
        {
            if (!Last.Connected) return;
            Saved.AutoConnected = true;
            var until = _now() + Linger;
            if (until > Saved.KeepUntil) Saved.KeepUntil = until;
            SaveState(true);
        }
    }

    void SetBusy(string text) { Busy = text; Changed?.Invoke(); }

    // ------------------------------------------------------------------ words
    /// <summary>Why the VPN isn't usable right now, in plain words ("" when it is).</summary>
    public string WhyDown()
    {
        var s = Settings; var st = Last;
        if (s.Provider == "none") return "No VPN is chosen.";
        if (s.Provider == "adapter")
            return s.Adapter.Length == 0 ? "Say which network adapter is the VPN." : st.Connected ? "" : $"The VPN adapter (\"{s.Adapter}\") isn't up.";
        if (!st.Installed) return "Windscribe isn't installed.";
        if (st.Hung && !st.Connected) return HungWords;
        if (Busy.Length > 0) return "";
        if (ConnectError.Length > 0 && !st.Connected) return "Windscribe couldn't connect: " + ConnectError;
        if (!st.AppRunning) return "Windscribe isn't running.";
        if (st.LoggedIn == false) return "Windscribe isn't signed in - sign in in the Windscribe app.";
        if (st.Error.Length > 0) return "Windscribe says: " + st.Error;
        if (st.Connected && st.Route == null) return "Windscribe says it's connected, but its network adapter can't be found.";
        if (!st.Connected && AutoOn && s.Location.Length == 0) return "Choose a location for automatic mode.";
        return st.Connected ? "" : "The VPN is off.";
    }

    public const string HungWords = "Windscribe's tunnel has hung in Windows (WireguardService.exe is stuck starting), so it can't "
        + "connect. End WireguardService.exe in Task Manager's Details tab (it asks for admin) or restart the PC: HashBoard "
        + "then connects again by itself.";

    /// <summary>The problem worth showing: under automatic, "off" or "not running" is just how it rests.</summary>
    public string Problem()
    {
        var w = WhyDown();
        if (AutoOn && !Last.Connected && w is "The VPN is off." or "Windscribe isn't running.") return "";
        if (Proof is { Ok: false } p && p.Epoch == _epoch) return p.Detail;
        return w;
    }

    public string AutoNote()
    {
        var s = Settings; var now = _now();
        if (s.Provider != "windscribe") return "";
        if (!s.Automatic) return "Only when you connect it.";
        if (Last.Connected && !Saved.AutoConnected) return "You connected it, so it stays on until you disconnect it.";
        if (Last.Connected)
        {
            if (_openConnections() > 0) return "On while programs are using it.";
            var left = Saved.KeepUntil - now;
            if (left > TimeSpan.Zero && left <= DoneGrace) return "Finished: going off in a few seconds unless something else needs it.";
            return left > TimeSpan.Zero ? $"Off in about {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} min unless something needs it." : "Going off now.";
        }
        if (Busy.Length > 0) return "Switching on for something that needs it.";
        if (s.Location.Length == 0) return "Choose a location first: automatic never connects without one.";
        if (_suppressed) return "You switched it off, so it stays off until something new needs it.";
        return "Off until something needs it.";
    }

    // ------------------------------------------------------------------ proof
    /// <summary>Check where the route really leaves from: bound to the VPN adapter, and plainly (home).</summary>
    public async Task<VpnProof?> CheckAsync()
    {
        var route = Last.Route;
        if (route == null || _proofRunning) return Proof;
        _proofRunning = true;
        int epoch = _epoch;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var viaVpn = Trace(route.Local, cts.Token);
            var plain = Trace(null, cts.Token);
            (string Ip, string Place) v = ("", ""), h = ("", "");
            try { v = await viaVpn.ConfigureAwait(false); } catch (Exception) { }
            try { h = await plain.ConfigureAwait(false); } catch (Exception) { }
            var now = _now();
            if (v.Ip.Length == 0)
            {
                // couldn't ask through the route (a blip): not a failed proof, so nothing is blocked; try again soon
                Proof = new VpnProof(now, true, "", Saved.HomeLoc, "The check couldn't get through the VPN route just now; it tries again in a few minutes.", epoch);
                _proofDue = now + TimeSpan.FromMinutes(2);
                Changed?.Invoke();
                return Proof;
            }
            bool ok = Saved.HomeIp.Length == 0 || v.Ip != Saved.HomeIp;
            if (ok && h.Ip.Length > 0 && h.Ip != v.Ip)
            {
                Saved.HomeIp = h.Ip; Saved.HomeLoc = h.Place; Saved.HomeAt = now; SaveState(true);
            }
            string homePlace = Saved.HomeLoc.Length > 0 ? Saved.HomeLoc : h.Place;
            string detail = !ok ? $"The VPN route leaves from your home connection ({homePlace}): nothing is sent through it until that's fixed."
                : h.Ip == v.Ip ? $"Proven: the VPN route leaves from {v.Place}. Everything on this PC is going through the VPN right now (Windscribe's split tunnelling is off)."
                : $"Proven: the VPN route leaves from {v.Place}; your home connection is in {(homePlace.Length > 0 ? homePlace : "another place")}.";
            Proof = new VpnProof(now, ok, v.Place, homePlace, detail, epoch);
            _proofDue = now + ProofEvery;
            Log("vpn: route check " + (Proof.Ok ? "OK" : "NOT OK"));
            Changed?.Invoke();
            return Proof;
        }
        finally { _proofRunning = false; }
    }

    async Task LearnHomeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var h = await Trace(null, cts.Token).ConfigureAwait(false);
            if (h.Ip.Length > 0 && !Last.Connected) { Saved.HomeIp = h.Ip; Saved.HomeLoc = h.Place; Saved.HomeAt = _now(); SaveState(true); }
        }
        catch (Exception) { }
    }

    void SaveState(bool now)
    {
        if (_statePath == null) return;
        if (!now && _now() - _savedAt < TimeSpan.FromSeconds(30)) return;
        _savedAt = _now();
        try { JsonFile.Save(_statePath, Saved); } catch (Exception) { }
    }
}

/// <summary>Cloudflare's trace page (https://1.1.1.1/cdn-cgi/trace): the address a connection arrives from, and where
/// (country and Cloudflare's nearest place). Bound to an address = through that adapter.</summary>
public static class VpnTrace
{
    public static async Task<(string Ip, string Place)> AskAsync(IPAddress? bind, CancellationToken ct)
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (bind != null) sock.Bind(new IPEndPoint(bind, 0));
        await sock.ConnectAsync(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443), ct).ConfigureAwait(false);
        using var ns = new NetworkStream(sock, false);
        using var tls = new SslStream(ns);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "1.1.1.1" }, ct).ConfigureAwait(false);
        await tls.WriteAsync(Encoding.ASCII.GetBytes("GET /cdn-cgi/trace HTTP/1.1\r\nHost: 1.1.1.1\r\nConnection: close\r\n\r\n"), ct).ConfigureAwait(false);
        var ms = new MemoryStream();
        await tls.CopyToAsync(ms, ct).ConfigureAwait(false);
        return Read(Encoding.ASCII.GetString(ms.ToArray()));
    }

    public static (string Ip, string Place) Read(string text)
    {
        string ip = "", loc = "", colo = "";
        foreach (var line in text.Split('\n'))
        {
            var i = line.IndexOf('=');
            if (i <= 0) continue;
            var k = line[..i].Trim(); var v = line[(i + 1)..].Trim();
            if (k == "ip") ip = v; else if (k == "loc") loc = v; else if (k == "colo") colo = v;
        }
        return (ip, colo.Length > 0 ? $"{loc} ({colo})" : loc);
    }
}
