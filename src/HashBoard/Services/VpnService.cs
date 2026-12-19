using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// The VPN for everything on this PC that needs one (VPN page): Windscribe driven by HashBoard's rules
/// (<see cref="VpnController"/>), the route other programs send their VPN traffic through (<see cref="VpnGate"/>,
/// SOCKS5 on 127.0.0.1:9119; only those connections use the VPN, never HashBoard's own or anything else's), and the
/// Jackett checks. The slow work (Windscribe's command line) runs on its own thread; Changed is raised on the UI thread.
/// </summary>
public sealed class VpnService : IDisposable
{
    public const string ProxyName = "socks5h://127.0.0.1";
    readonly AppHost _host;
    readonly Dispatcher _ui;
    readonly Thread _loop;
    readonly AutoResetEvent _poke = new(false);
    volatile bool _stop;
    int _queued;
    DateTime _jackettAt;
    DateTime? _jackettSaid;
    int _homeSaidEpoch = -1;
    IVpnProvider? _pretend;

    public VpnController Control { get; }
    public VpnGate Gate { get; }
    public JackettWatch Jackett { get; }
    public int Port { get; }
    /// <summary>What a program puts in its proxy setting to use the VPN route.</summary>
    public string Proxy => $"{ProxyName}:{Port}";
    public List<VpnLocation> Locations { get; private set; } = new();
    public string LocationsProblem { get; private set; } = "";
    public DateTime? LocationsAt { get; private set; }
    public event Action? Changed;

    public VpnService(AppHost host)
    {
        _host = host;
        _ui = Application.Current.Dispatcher;
        Port = App.ScreenCheck ? 39129 : VpnGate.DefaultPort;      // a screen check never takes the real route's port
        Control = new VpnController(() => host.Settings.Vpn, MakeProvider, App.ScreenCheck ? null : AppPaths.File("vpn-state.json"),
                                    () => Gate?.OpenConnections ?? 0) { Log = Log.Write };
        if (App.ScreenCheck) Control.Trace = (bind, ct) => Task.FromResult(bind != null ? ("203.0.113.9", "US (EWR)") : ("198.51.100.7", "GB (MAN)"));
        Gate = new VpnGate((who, ct) => Control.NeedAsync(who, TimeSpan.FromSeconds(45), ct), Log.Write, Port, () => Control.UpFor);
        Jackett = new JackettWatch(Port, App.ScreenCheck ? AppPaths.File("no-jackett.json") : null);   // a screen check leaves the real Jackett alone
        Control.Changed += RaiseChanged;
        _loop = new Thread(Loop) { IsBackground = true, Name = "vpn" };
    }

    IVpnProvider MakeProvider(VpnSettings s)
    {
        if (App.ScreenCheck) return _pretend ??= new PretendVpn();
        return s.Provider switch
        {
            "adapter" => new AdapterVpn(s.Adapter),
            "none" => new AdapterVpn(""),
            _ => new WindscribeVpn(string.IsNullOrWhiteSpace(s.CliPath) ? null : new[] { s.CliPath.Trim() }),
        };
    }

    public void Start()
    {
        Gate.Start();
        _loop.Start();
        LoadLocations(false);
    }

    /// <summary>Look again now (after a button, or a setting changed).</summary>
    public void Poke() => _poke.Set();

    long _looks;

    /// <summary>
    /// The "Check now" button: read the VPN's state and figures at once, instead of at the loop's next look. True once
    /// a look that started after this call has come back (false if the VPN's program took too long to answer).
    /// </summary>
    public async Task<bool> LookNowAsync()
    {
        long before = Interlocked.Read(ref _looks);
        Poke();
        // two looks: one may have been under way already when the button was pressed
        for (int i = 0; i < 150 && Interlocked.Read(ref _looks) < before + 2; i++)
        {
            await Task.Delay(100);
            if (i % 10 == 9) Poke();
        }
        return Interlocked.Read(ref _looks) >= before + 2;
    }

    void Loop()
    {
        Thread.Sleep(1500);
        while (!_stop)
        {
            try
            {
                Control.Tick();
                Interlocked.Increment(ref _looks);
                var now = DateTime.Now;
                if (now - _jackettAt > TimeSpan.FromMinutes(1) && Jackett.Installed)
                {
                    _jackettAt = now;
                    if (Jackett.Look(now) && Jackett.WentHomeAt != _jackettSaid)
                    {
                        _jackettSaid = Jackett.WentHomeAt;
                        Log.Write($"vpn: Jackett went online without the VPN route ({Jackett.WentHomeCount} connection(s))");
                        _ui.BeginInvoke(() => _host.Notifier.Add("vpn", "Jackett went online from your home connection",
                            "It skipped the VPN route. Its proxy setting should be SOCKS5, 127.0.0.1, port " + Port + ". See the VPN page."));
                    }
                }
                if (Control.Proof is { Ok: false } p && p.Epoch != _homeSaidEpoch)
                {
                    _homeSaidEpoch = p.Epoch;
                    _ui.BeginInvoke(() => _host.Notifier.Add("vpn", "The VPN route was leaving from your home connection", p.Detail));
                }
            }
            catch (Exception ex) { Log.Write("vpn: " + ex.GetType().Name + ": " + ex.Message); }
            RaiseChanged();
            _poke.WaitOne(Control.Fast ? 2000 : 10000);
        }
    }

    void RaiseChanged()
    {
        if (Interlocked.Exchange(ref _queued, 1) == 1) return;
        _ui.BeginInvoke(() => { Interlocked.Exchange(ref _queued, 0); Changed?.Invoke(); });
    }

    // ------------------------------------------------------------------ the owner's buttons (page, phone, hb)
    public async Task<(bool Ok, string Text)> ConnectAsync(string? location = null)
    {
        var r = await Task.Run(() => Control.Connect(location));
        Poke();
        return r;
    }

    public async Task<(bool Ok, string Text)> DisconnectAsync()
    {
        var r = await Task.Run(() => Control.Disconnect());
        Poke();
        return r;
    }

    public async Task<VpnProof?> CheckAsync()
    {
        Jackett.Clear();
        var p = await Control.CheckAsync();
        RaiseChanged();
        return p;
    }

    public async Task<(bool Ok, string Text)> SetFirewallAsync(bool on)
    {
        var r = await Task.Run(() => Control.SetFirewall(on));
        Poke();
        return r;
    }

    public void SetAutomatic(bool on)
    {
        bool was = Control.AutoOn;
        _host.Settings.Vpn.Automatic = on;
        _host.SaveSettings();
        if (on && !was) Control.Adopt();
        Poke();
    }

    public void SaveSettings()
    {
        _host.SaveSettings();
        Poke();
    }

    public void LoadLocations(bool fresh)
    {
        if (App.ScreenCheck)
        {
            Locations = new()
            {
                new("United States", "US", "New York", "New York", new[] { "Empire" }, false, -5),
                new("United States", "US", "Atlanta", "Atlanta", new[] { "Peachtree" }, false, -5),
                new("Netherlands", "NL", "Amsterdam", "Amsterdam", new[] { "Canal" }, false, 1),
                new("Japan", "JP", "Tokyo", "Tokyo", new[] { "Mochi" }, true, 9),
            };
            LocationsAt = DateTime.Now;
            return;
        }
        _ = Task.Run(() =>
        {
            var (rows, at, problem) = VpnLocations.Load(AppPaths.File("vpn-locations.json"), fresh);
            Locations = rows; LocationsAt = at; LocationsProblem = problem;
            RaiseChanged();
        });
    }

    /// <summary>The cities the owner can pick: on a free plan only the free ones; nearest first (by time zone).</summary>
    public List<VpnLocation> Pickable()
    {
        bool free = Control.Last.DataLimit != null;
        double here = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalHours;
        return Locations.Where(l => !free || !l.Pro)
                        .OrderBy(l => l.TzHours is double t ? Math.Abs(t - here) : 99).ThenBy(l => l.Country).ThenBy(l => l.City).ToList();
    }

    // ------------------------------------------------------------------ words
    public string Headline()
    {
        var c = Control; var s = c.Settings; var st = c.Last;
        if (s.Provider == "none") return "No VPN";
        if (st.Hung && !st.Connected) return "Stuck connecting";
        if (c.Busy.Length > 0) return c.Busy.TrimEnd('.');
        if (st.Connected) return "On" + (st.Location.Length > 0 ? " - " + st.Location : "");
        if (st.Connecting) return "Connecting" + (st.Location.Length > 0 ? " to " + st.Location : "");
        return "Off";
    }

    public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.00} GB" : $"{bytes / (double)(1L << 20):0} MB";

    public string Allowance()
    {
        var st = Control.Last;
        if (st.DataUsed is not long used) return "";
        return st.DataLimit is long lim ? $"Used {Size(used)} of {Size(lim)} this month ({Size(Math.Max(0, lim - used))} left)." : $"Used {Size(used)} this month (no limit).";
    }

    /// <summary>hb vpn status.</summary>
    public string Describe()
    {
        var c = Control; var s = c.Settings; var st = c.Last;
        var sb = new StringBuilder();
        sb.AppendLine($"VPN: {Headline()}   ({(s.Provider == "windscribe" ? "Windscribe" : s.Provider == "adapter" ? "adapter \"" + s.Adapter + "\"" : "none chosen")})");
        if (s.Provider == "windscribe")
        {
            sb.AppendLine($"  Automatic: {(s.Automatic ? "on, off again after " + s.LingerMinutes + " min unused" : "off (only when the owner connects it)")}. "
                + (s.Location.Length > 0 ? $"Location: {s.Location}." : "No location chosen."));
            if (c.AutoNote() is { Length: > 0 } n) sb.AppendLine("  " + n);
            if (Allowance() is { Length: > 0 } a) sb.AppendLine("  " + a);
        }
        sb.AppendLine($"  Route: {Proxy} {(Gate.Listening ? "(listening)" : "(NOT listening: port " + Port + " is busy)")}; {Gate.OpenConnections} open now.");
        if (c.Proof is { } p) sb.AppendLine($"  Last check {p.At:HH:mm}: {p.Detail}");
        if (c.Problem() is { Length: > 0 } prob) sb.AppendLine("  Problem: " + prob);
        if (Jackett.Installed) sb.AppendLine("  Jackett: " + (Jackett.Problem() is { Length: > 0 } jp ? jp : "goes online through the VPN route."));
        var users = Gate.Users().Take(6).ToList();
        if (users.Count > 0)
            sb.AppendLine("  Used by: " + string.Join("; ", users.Select(u => $"{u.Name} ({u.Connections} connection{(u.Connections == 1 ? "" : "s")}, last {u.LastUsed:HH:mm})")));
        return sb.ToString().TrimEnd();
    }

    /// <summary>hb vpn status --json, and what "need" answers: what a program needs to use the VPN.</summary>
    public string Json(VpnRoute? route = null)
    {
        var c = Control; var st = c.Last; var r = route ?? (c.Up ? st.Route : null);
        return JsonSerializer.Serialize(new
        {
            provider = c.Settings.Provider, on = st.Connected, connecting = !st.Hung && (st.Connecting || c.Busy.Length > 0), location = st.Location,
            chosen = c.Settings.Location, automatic = c.Settings.Automatic, proxy = Proxy, listening = Gate.Listening,
            address = r?.Local.ToString(), dns = r?.Dns.Select(d => d.ToString()).ToArray() ?? Array.Empty<string>(),
            data_used = st.DataUsed, data_limit = st.DataLimit, data_left = st.DataLeft,
            proven = c.Proof?.Ok, problem = c.Problem(), note = c.AutoNote(),
        });
    }

    public void Dispose()
    {
        _stop = true;
        _poke.Set();
        Gate.Dispose();
    }

    /// <summary>A pretend Windscribe for the screen check: connects at once, nothing real is touched.</summary>
    sealed class PretendVpn : IVpnProvider
    {
        bool _on;
        string _loc = "";
        public string Name => "windscribe";
        public bool CanConnect => true;
        public VpnState Status() => new()
        {
            Installed = true, AppRunning = true, LoggedIn = true, Connected = _on, Location = _on ? _loc : "", Firewall = "Off",
            Route = _on ? new VpnRoute(System.Net.IPAddress.Loopback, Array.Empty<System.Net.IPAddress>(), "WindscribeWireguard") : null,
            DataUsed = (long)(6.6 * (1L << 30)), DataLimit = 10L << 30, Protocol = "WireGuard",
        };
        public (bool Ok, string Text) Connect(string location) { _on = true; _loc = location; return (true, "Connection is in progress"); }
        public (bool Ok, string Text) Disconnect() { _on = false; return (true, "Disconnected"); }
        public (bool Ok, string Text) SetFirewall(bool on) => (true, "");
        public bool StartApp() => true;
    }
}
