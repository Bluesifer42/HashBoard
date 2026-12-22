using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// The phone dashboard's web server. It listens on 127.0.0.1 only, so nothing outside this PC can reach it; the
/// owner's phone gets to it through their own Tailscale network (tailscale serve, HTTPS). Every request that does
/// something needs a paired phone's key. Requests are answered on the UI thread, like everything else here.
/// </summary>
public sealed class PhoneServer : IDisposable
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    readonly AppHost _host;
    readonly string _bookPath = AppPaths.File("phones.json");
    TcpListener? _listener;
    CancellationTokenSource? _cts;
    DateTime _lastBookSave;

    public PhoneBook Book { get; }
    public PhonePairing Pairing { get; } = new();
    public string? Error { get; private set; }
    public bool Running => _listener != null;
    public int Port => _host.Settings.Phone.Port;
    public event Action? Changed;

    public PhoneServer(AppHost host)
    {
        _host = host;
        Book = JsonFile.Load<PhoneBook>(_bookPath);
        PairedAddresses = Book.Addresses();
    }

    public void Start()
    {
        if (!_host.Settings.Phone.Enabled || Running) return;
        try
        {
            var l = new TcpListener(IPAddress.Loopback, Port);
            l.Start();
            _listener = l;
            _cts = new CancellationTokenSource();
            _ = AcceptLoop(l, _cts.Token);
            Error = null;
            Log.Write($"phone dashboard listening on 127.0.0.1:{Port}");
        }
        catch (SocketException ex)
        {
            _listener = null;
            Error = $"Port {Port} is already in use on this PC ({ex.SocketErrorCode}).";
            Log.Write("phone dashboard could not start: " + Error);
        }
        Changed?.Invoke();
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        Pairing.Cancel();
        Changed?.Invoke();
    }

    /// <summary>The paired devices' tailnet addresses, as a snapshot any thread may read (the service pages' doors do).</summary>
    public IReadOnlySet<string> PairedAddresses { get => _addresses; private set => _addresses = value; }
    volatile IReadOnlySet<string> _addresses = new HashSet<string>();

    public void SaveBook()
    {
        PairedAddresses = Book.Addresses();
        try { JsonFile.Save(_bookPath, Book); _lastBookSave = DateTime.Now; } catch (Exception ex) { Log.Write("phones save failed: " + ex.Message); }
    }

    public void Remove(PairedPhone p)
    {
        Book.Phones.Remove(p);
        SaveBook();
        _host.Notifier.Add("phone", $"Phone \"{p.Name}\" was removed", "It can no longer use the phone dashboard.", toast: false);
        Changed?.Invoke();
    }

    // ------------------------------------------------------------ the wire
    async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => Serve(client, ct));
        }
    }

    async Task Serve(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stream = client.GetStream();
        try
        {
            var buf = new byte[HttpRequestHead.MaxHead];
            int len = 0, headEnd = -1;
            while (headEnd < 0)
            {
                if (len == buf.Length) { await Write(stream, Reply.Text(431, "Request too big.")); return; }
                int n = await stream.ReadAsync(buf.AsMemory(len), timeout.Token);
                if (n == 0) return;
                len += n;
                headEnd = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8);
            }
            var req = HttpRequestHead.Parse(Encoding.ASCII.GetString(buf, 0, headEnd), out int status);
            if (req == null) { await Write(stream, Reply.Text(status, "Not served.")); return; }
            var body = new byte[req.ContentLength];
            int have = Math.Min(len - (headEnd + 4), body.Length);
            Array.Copy(buf, headEnd + 4, body, 0, have);
            while (have < body.Length)
            {
                int n = await stream.ReadAsync(body.AsMemory(have), timeout.Token);
                if (n == 0) return;
                have += n;
            }
            var reply = await Application.Current.Dispatcher.InvokeAsync(() => Route(req, body)).Task.Unwrap();
            await Write(stream, reply, head: req.Method == "HEAD");
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex) { Log.Write("phone dashboard request failed: " + ex.GetType().Name + ": " + ex.Message); }
    }

    sealed record Reply(int Status, string Type, byte[] Body, bool Page = false)
    {
        public static Reply Text(int status, string text) => new(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
        public static Reply Of(object value, int status = 200) => new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, Json));
        public static Reply Fail(int status, string message) => Of(new { error = message }, status);
    }

    static async Task Write(NetworkStream stream, Reply r, bool head = false)
    {
        string reason = r.Status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict", 411 => "Length Required", 413 => "Payload Too Large", 431 => "Request Header Fields Too Large", _ => "Error" };
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {r.Status} {reason}\r\nContent-Type: {r.Type}\r\nContent-Length: {r.Body.Length}\r\nConnection: close\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n");
        sb.Append(r.Page
            ? "Cache-Control: no-cache\r\nContent-Security-Policy: default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n"
            : "Cache-Control: no-store\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (!head) await stream.WriteAsync(r.Body);
    }

    /// <summary>The key proved who this is, so the tailnet address it came from is that device's: it opens the service pages too.</summary>
    bool LearnAddress(PairedPhone who, HttpRequestHead req) =>
        Book.Learn(who, DeviceGate.DeviceAddress(req.Header("X-Forwarded-For")));

    // ------------------------------------------------------------ what it answers (on the UI thread)
    async Task<Reply> Route(HttpRequestHead req, byte[] body)
    {
        var now = DateTime.Now;
        switch (req.Method, req.Path)
        {
            case ("GET" or "HEAD", "/" or "/pair"): return new Reply(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(PhonePage.Html), Page: true);
            case ("GET" or "HEAD", "/agent-key"): return new Reply(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(PhonePage.AgentKeyHtml), Page: true);
            case ("GET" or "HEAD", "/manifest.webmanifest"):
                return new Reply(200, "application/manifest+json", JsonSerializer.SerializeToUtf8Bytes(new
                {
                    name = "HashBoard", short_name = "HashBoard", start_url = "/", scope = "/", display = "standalone",
                    background_color = "#0E1116", theme_color = "#0E1116",
                    // Android shows only the middle of a "maskable" icon, so it gets its own copy: the artwork shrunk
                    // into that middle on a blurred copy of itself. "?v=" makes a phone fetch the new pictures.
                    icons = new[]
                    {
                        new { src = "/icon-192.png?v=2", sizes = "192x192", type = "image/png", purpose = "any" },
                        new { src = "/icon-512.png?v=2", sizes = "512x512", type = "image/png", purpose = "any" },
                        new { src = "/icon-maskable-192.png?v=2", sizes = "192x192", type = "image/png", purpose = "maskable" },
                        new { src = "/icon-maskable-512.png?v=2", sizes = "512x512", type = "image/png", purpose = "maskable" },
                    },
                }));
            case ("GET" or "HEAD", "/icon-192.png"): return new Reply(200, "image/png", IconFactory.Art("app-192.png") ?? IconFactory.Png(192, false));
            case ("GET" or "HEAD", "/icon-512.png"): return new Reply(200, "image/png", IconFactory.Art("app-512.png") ?? IconFactory.Png(512, false));
            case ("GET" or "HEAD", "/apple-touch-icon.png"): return new Reply(200, "image/png", IconFactory.Art("app-apple-touch.png") ?? IconFactory.Png(180, false));
            case ("GET" or "HEAD", "/icon-maskable-192.png"): return new Reply(200, "image/png", IconFactory.Art("app-maskable-192.png") ?? IconFactory.Png(192, false));
            case ("GET" or "HEAD", "/icon-maskable-512.png"): return new Reply(200, "image/png", IconFactory.Art("app-maskable-512.png") ?? IconFactory.Png(512, false));
            case ("POST", "/api/pair"):
            {
                var j = ReadJson(body);
                var key = Pairing.TryPair(Str(j, "code"), Str(j, "name"), now, Book, out var error);
                if (key == null) return Reply.Fail(403, error!);
                var phone = Book.Phones[^1];
                LearnAddress(phone, req);
                SaveBook();
                _host.Notifier.Add("phone", $"A phone was paired: {phone.Name}", "It can now see your services, the jiggler and your checklist. Remove it in Settings > Phone if this wasn't you.");
                Changed?.Invoke();
                return Reply.Of(new { key, name = phone.Name });
            }
        }
        if (!req.Path.StartsWith("/api/", StringComparison.Ordinal)) return Reply.Text(404, "Not found.");

        var who = PhonePairing.Check(Book, req.Header("Authorization"));
        if (who == null) return Reply.Fail(401, "This phone is not paired, or was removed. Pair it again from HashBoard on the PC.");
        who.LastSeen = now;
        if (LearnAddress(who, req) || now - _lastBookSave > TimeSpan.FromMinutes(2)) SaveBook();

        switch (req.Method, req.Path)
        {
            case ("GET", "/api/state"): return Reply.Of(State(now));
            case ("POST", "/api/service"): return await ServiceAction(ReadJson(body), who);
            case ("POST", "/api/jiggle"): return JiggleAction(ReadJson(body), who, now);
            case ("POST", "/api/agent-key"): return await AgentKey(ReadJson(body), who, now);
            case ("POST", "/api/agent"): return AgentAction(ReadJson(body), who);
            case ("POST", "/api/screen"): return await ScreenShot(ReadJson(body), who, now);
            case ("POST", "/api/click"): return await ScreenClick(ReadJson(body), who);
            case ("POST", "/api/ask-dismiss"): return AskAction(ReadJson(body));
            case ("POST", "/api/type"):
            {
                // The owner's own text (often a password): typed into the PC, then dropped. Never logged, kept or sent back.
                try { return await ScreenType(ReadJson(body), who); }
                finally { Array.Clear(body); }
            }
            default: return Reply.Fail(404, "Unknown request.");
        }
    }

    /// <summary>
    /// A paired phone saves the built-in agent's API key. The key goes straight into the encrypted key slot; it is never
    /// logged, never sent back, and the PC is told which phone saved it.
    /// </summary>
    async Task<Reply> AgentKey(JsonElement j, PairedPhone who, DateTime now)
    {
        var key = Str(j, "key")?.Trim() ?? "";
        if (key.Length < 20 || key.Length > 400 || key.Any(char.IsWhiteSpace) || !key.StartsWith("sk-ant-", StringComparison.Ordinal))
            return Reply.Fail(400, "That doesn't look like an Anthropic API key (they start with sk-ant-). Copy the whole key and try again.");
        DateTime? expires = null;
        var exp = Str(j, "expires")?.Trim() ?? "";
        if (exp.Length > 0)
        {
            if (!DateTime.TryParseExact(exp, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var e))
                return Reply.Fail(400, "The expiry date couldn't be read.");
            if (e.Date <= now.Date) return Reply.Fail(400, "That expiry date has already passed.");
            expires = e.Date;
        }
        try { _host.Agent.SaveKey(key, expires); }
        catch (Exception ex) { return Reply.Fail(500, "HashBoard couldn't save it: " + ex.Message); }
        string hint = key[^4..];
        _host.Notifier.Add("agent", $"The built-in agent's key was saved from {who.Name}",
            $"A key ending in ...{hint}{(expires is DateTime x ? $", expiring {x:d MMM yyyy}" : "")}. If this wasn't you: Settings > Claude > Forget key.", toast: true);
        Log.Write($"agent: a key was saved from the paired phone {who.Name}");
        string check = await _host.Agent.CheckKey();
        return Reply.Of(new { ok = true, hint, check });
    }

    // ------------------------------------------------------------ see the screen and tap (Settings > Phone)
    readonly Dictionary<string, DateTime> _lastLook = new();

    static int Num(JsonElement j, string name, int fallback) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    static double? Frac(JsonElement j, string name) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d >= 0 && d <= 1 ? d : null;

    const string SecureScreen = "Windows isn't letting HashBoard see the screen. The PC is probably locked, or showing a Windows sign-in, "
        + "Windows Hello or administrator prompt. No ordinary program can see or click those.";

    string? ScreenRefusal()
    {
        if (!_host.Settings.Phone.ScreenControl) return "Seeing and clicking the screen is switched off in HashBoard's Settings > Phone.";
        return null;
    }

    /// <summary>What to show and click: an agent's ask with a window brings that window forward and uses its area;
    /// otherwise the chosen screen.</summary>
    (Native.ScreenControl.ScreenInfo Area, List<Native.ScreenControl.ScreenInfo> Screens, int Index, ScreenAsk? Ask, string Note) Pick(JsonElement j)
    {
        var screens = Native.ScreenControl.Screens();
        var ask = Str(j, "ask") is string aid ? _host.ScreenAsks.Find(aid) : null;
        if (ask != null && ask.Window.Length > 0)
        {
            if (Native.ScreenControl.FindWindow(ask.Window) is { } w)
            {
                Native.ScreenControl.BringToFront(w.Handle);
                if (Native.ScreenControl.WindowArea(w.Handle) is { } area) return (area, screens, -1, ask, "");
            }
            else return (screens[0], screens, 0, ask, $"The window \"{ask.Window}\" isn't open, so this is the main screen.");
        }
        int n = Num(j, "screen", 0);
        if (n < 0 || n >= screens.Count) n = 0;
        return (screens[n], screens, n, ask, "");
    }

    async Task<Reply> ScreenShot(JsonElement j, PairedPhone who, DateTime now)
    {
        if (ScreenRefusal() is string no) return Reply.Fail(403, no);
        var (s, screens, n, _, note) = Pick(j);
        // Tell the PC when a phone starts looking (once per 10 minutes per phone), so a look is never silent.
        if (!_lastLook.TryGetValue(who.Id, out var last) || now - last > TimeSpan.FromMinutes(10))
        {
            _host.Notifier.Add("phone", $"Your phone ({who.Name}) is looking at the screen", "From the phone dashboard. Switch it off in Settings > Phone if this wasn't you.", toast: false);
            Log.Write($"phone: {who.Name} opened the screen view");
        }
        _lastLook[who.Id] = now;
        var snap = _host.Jiggle.Snapshot();
        bool night = snap.Running && snap.NightMode;
        try
        {
            var jpg = await Task.Run(() => Native.ScreenControl.Capture(s));
            return Reply.Of(new
            {
                img = "data:image/jpeg;base64," + Convert.ToBase64String(jpg),
                screen = n,
                window = n < 0,
                w = s.W, h = s.H,
                screens = screens.Select(x => new { index = x.Index, name = x.Name }),
                night,
                note,
                blocked = snap.Running ? snap.BlockedBy ?? "" : "",
                at = DateTime.Now.ToString("HH:mm:ss"),
            });
        }
        catch (Exception ex)
        {
            Log.Write("phone: screen picture failed: " + ex.GetType().Name);
            return Reply.Fail(409, SecureScreen);
        }
    }

    async Task<Reply> ScreenClick(JsonElement j, PairedPhone who)
    {
        if (ScreenRefusal() is string no) return Reply.Fail(403, no);
        var snap = _host.Jiggle.Snapshot();
        if (snap.Running && snap.NightMode) return Reply.Fail(409, "Night mode is covering the screen. Turn night mode off first.");
        if (Frac(j, "x") is not double fx || Frac(j, "y") is not double fy) return Reply.Fail(400, "Tap on the picture to choose where to click.");
        int want = Num(j, "screen", 0);
        var (s, screens, n, ask, _) = Pick(j);
        if (n >= 0 && n != want) return Reply.Fail(400, "That screen isn't there any more. Refresh the picture.");
        var (x, y) = Native.ScreenControl.Point(s, fx, fy);
        bool right = Str(j, "button") == "right";
        await Task.Run(() => Native.ScreenControl.Click(x, y, right));
        Log.Write($"phone: {who.Name} {(right ? "right-clicked" : "clicked")} at {x},{y}{(ask != null ? " for ask " + ask.Id[..8] : "")}");
        string done = "";
        // a right-click only opens a menu; the agent's one press is still to come
        if (ask != null && ask.Open && !right)
        {
            _host.ScreenAsks.MarkClicked(ask, "phone " + who.Name);
            done = " Done: " + ask.Text;
        }
        string blocked = snap.Running && !string.IsNullOrEmpty(snap.BlockedBy)
            ? $" If nothing happened: {snap.BlockedBy} runs as administrator, and Windows doesn't let HashBoard click on it." : "";
        return Reply.Of(new { ok = true, message = (right ? "Right-clicked." : "Clicked.") + done + blocked, done = done.Length > 0 });
    }

    async Task<Reply> ScreenType(JsonElement j, PairedPhone who)
    {
        if (ScreenRefusal() is string no) return Reply.Fail(403, no);
        var snap = _host.Jiggle.Snapshot();
        if (snap.Running && snap.NightMode) return Reply.Fail(409, "Night mode is covering the screen. Turn night mode off first.");
        var text = Str(j, "text") ?? "";
        bool enter = Flag(j, "enter"), clear = Flag(j, "clear");
        if (text.Length == 0 && !enter && !clear) return Reply.Fail(400, "Type something first.");
        if (text.Length > 500) return Reply.Fail(400, "That's too long to type (500 characters at most).");
        // the window the agent asked about goes to the front first, so the text lands in it
        if (Str(j, "ask") is string aid && _host.ScreenAsks.Find(aid) is { Window.Length: > 0 } ask && Native.ScreenControl.FindWindow(ask.Window) is { } w)
            Native.ScreenControl.BringToFront(w.Handle);
        int expected = text.Length * 2 + (enter ? 2 : 0) + (clear ? Native.ScreenControl.ClearEvents : 0);
        int count = text.Length;
        int sent = await Task.Run(() => Native.ScreenControl.Type(text, enter, clear));
        Log.Write($"phone: {who.Name} {(clear ? "cleared a box" + (count > 0 ? " and " : "") : "")}{(count > 0 || !clear ? $"typed {count} character(s)" : "")}{(enter ? " and Enter" : "")} on the PC");
        text = "";
        if (sent < expected) return Reply.Fail(409, "Windows didn't take all of it. An administrator window or a Windows sign-in or Windows Hello prompt may be in front; those can't be typed into from here.");
        string done = count == 0 && clear ? "Cleared the box" : clear ? "Cleared the box and typed" : "Typed";
        return Reply.Of(new { ok = true, message = done + (enter ? " and pressed Enter." : ".") });
    }

    Reply AskAction(JsonElement j)
    {
        var ask = _host.ScreenAsks.Find(Str(j, "ask"));
        if (ask == null) return Reply.Fail(404, "That request isn't there any more.");
        if (ask.Open) _host.ScreenAsks.Cancel(ask);
        return Reply.Of(new { ok = true, message = "Taken off: " + ask.Text });
    }

    static JsonElement ReadJson(byte[] body)
    {
        try { using var doc = JsonDocument.Parse(body.Length == 0 ? "{}"u8.ToArray() : body); return doc.RootElement.Clone(); }
        catch (JsonException) { return default; }
    }

    static string? Str(JsonElement j, string name) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool Flag(JsonElement j, string name) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    object State(DateTime now)
    {
        var s = _host.Jiggle.Snapshot();
        var paused = _host.Services.Paused;
        return new
        {
            pc = Environment.MachineName,
            version = AppHost.Version,
            at = now.ToString("HH:mm:ss"),
            screenControl = _host.Settings.Phone.ScreenControl,
            // agents' "needs your click": shown on the dashboard as the live window, ready to tap
            asks = _host.Settings.Phone.ScreenControl ? _host.ScreenAsks.Waiting.Select(x => new
            {
                id = x.Id[..12], text = x.Text, window = x.Window, project = x.Project,
                by = x.AddedBy, age = TimeText.Relative(x.Created, now),
            }).ToArray() : Array.Empty<object>(),
            jiggler = new
            {
                running = s.Running,
                until = s.Running ? s.StopAt.ToString("HH:mm") + (s.StopAt.Date == now.Date ? "" : " " + s.StopAt.ToString("ddd")) : "",
                left = s.Running ? DurationParser.Short(s.StopAt - now) : "",
                night = s.Running && s.NightMode,
                byAgent = s.Running && s.ManagedBy == ManagedBy.Agent,
                guard = !s.Running && _host.Guard.Hold != AwakeHold.None ? _host.Guard.Reason : "",
                blocked = s.Running ? s.BlockedBy ?? "" : "",
            },
            services = _host.Services.Items.Select(i => new
            {
                name = i.Def.Name,
                group = string.IsNullOrWhiteSpace(i.Def.Group) ? "" : i.Def.Group.Trim(),
                up = ServiceRules.IsUp(i.State),
                busy = i.State is ServiceState.Stopping or ServiceState.Restarting or ServiceState.Starting,
                state = ServiceRules.StateText(i.State),
                light = i.State switch { ServiceState.Running => "ok", ServiceState.Crashed => "bad", ServiceState.Starting or ServiceState.Unhealthy or ServiceState.Stopping or ServiceState.Restarting => "warn", _ => "off" },
                detail = ServiceRules.IsUp(i.State) && i.StartedAt is DateTime st && i.Detail.Length == 0 ? "up " + ServiceRules.Uptime(now - st) : i.Detail,
                caution = _host.CautionFor(i),
                paused = paused?.Services.Contains(i.Def.Id) == true && !ServiceRules.IsUp(i.State),
                port = i.Def.TailnetHttps ? ServiceRules.Port(i.Def) : 0,     // it has its own HTTPS page on the tailnet
            }),
            pausedUntil = paused == null ? "" : PauseRules.Describe(paused, now),
            // the VPN: on/off, where, the allowance, what is using it (program names only)
            vpn = _host.Settings.Shows("vpn") ? new
            {
                provider = _host.Vpn.Control.Settings.Provider,
                state = _host.Vpn.Headline(),
                on = _host.Vpn.Control.Last.Connected,
                note = _host.Vpn.Control.AutoNote(),
                allowance = _host.Vpn.Allowance(),
                problem = _host.Vpn.Control.Problem(),
                users = _host.Vpn.Gate.Users().Where(u => now - u.LastUsed < TimeSpan.FromHours(1)).Select(u => u.Name)
                        .Concat(_host.Vpn.Control.Askers().Select(a => a.Who)).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray(),
            } : null,
            // Running now: downloads and other jobs tools are doing (and ones that just finished)
            tasks = _host.Tasks.Current(now).Select(t => new
            {
                source = t.Source,
                name = t.Name,
                pct = t.Fraction is double f ? (int?)Math.Round(f * 100) : null,
                detail = t.Detail,
                running = t.Running,
                failed = t.Failed,
            }),
            // HashBoard's own project data only. Nothing from the agent chats (titles stay on the PC), apart from
            // "quiet for N days", which comes from file dates alone.
            projects = _host.Projects.Items
                .OrderBy(p => p.State == ProjectState.Active ? 0 : 1).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p =>
                {
                    var (at, _) = _host.Sessions.LastActivity(p);
                    bool quiet = ProjectRules.IsQuiet(p, at, now, _host.Settings.Projects.QuietDays);
                    return new
                    {
                        name = p.Name,
                        state = ProjectRules.StateText(p.State),
                        focus = p.Id == _host.Settings.Projects.FocusProjectId,
                        next = p.NextStep,
                        open = _host.Projects.Todos.Count(t => t.ProjectId == p.Id && t.Done == null),
                        quietDays = quiet ? (int)(now - at).TotalDays : 0,
                    };
                }),
            todos = TodoRules.Ordered(_host.Projects.Todos.Where(t => t.Done == null)).Select(t => new
            {
                id = t.Id[..8],
                text = t.Text,
                why = TodoRules.WhyText(t.Why),
                project = _host.Projects.Get(t.ProjectId)?.Name ?? "",
                age = TimeText.Relative(t.Created, now),
                // for the detail you open by tapping it: read what to do before you're back at the laptop
                whyLong = TodoRules.WhyExplained(t.Why),
                steps = TodoRules.Steps(t.WhyNote),
                addedBy = t.AddedBy == "you" ? "you" : "an " + t.AddedBy,
                added = t.Created.ToString(t.Created.Year == now.Year ? "ddd d MMM, HH:mm" : "d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            }),
            agent = new
            {
                listening = _host.Agent.Reachable,
                registered = AgentRequests.IsSessionId(_host.Agent.SessionId),
                status = _host.Agent.AgentStatusLine(),
                recent = _host.Agent.Requests.TakeLast(3).Reverse().Select(r => new
                {
                    what = AgentRequests.Describe(r),
                    state = r.Done != null ? (r.Result.Length > 0 ? r.Result : "done") : r.Delivered != null ? "working on it" : "waiting",
                    age = TimeText.Relative(r.Created, now),
                }),
            },
        };
    }

    /// <summary>The phone asks the HashBoard agent for something (a fixed set), or opens it on the PC as a backup.</summary>
    Reply AgentAction(JsonElement j, PairedPhone who)
    {
        string by = "phone " + who.Name;
        switch (Str(j, "action"))
        {
            case "wake":
            {
                var p = _host.Projects.Find(Str(j, "project") ?? "");
                if (p == null) return Reply.Fail(404, "There is no project with that name.");
                var r = _host.Agent.Queue(AgentVerb.Wake, p.Name, string.Join("; ", p.Folders.Select(f => f.Path)), by);
                return Reply.Of(new { message = _host.Agent.Reachable ? $"Asked the HashBoard agent to wake {p.Name}'s agent." : $"Queued for the HashBoard agent, but it isn't listening right now. Tap \"Open on the PC\" to bring it back.", id = r.Id });
            }
            // No "help" here: a walkthrough is for when you're at the laptop, so Help me is on the PC's For you page.
            case "ping":
            {
                var r = _host.Agent.Queue(AgentVerb.Ping, "", "", by);
                return Reply.Of(new { message = _host.Agent.Reachable ? "Pinged the HashBoard agent." : "The HashBoard agent isn't listening right now.", id = r.Id });
            }
            case "open":
                return Reply.Of(new { message = _host.Agent.OpenSession() });
            default:
                return Reply.Fail(400, "Unknown request.");
        }
    }

    async Task<Reply> ServiceAction(JsonElement j, PairedPhone who)
    {
        var rt = _host.Services.Find(Str(j, "name") ?? "");
        if (rt == null) return Reply.Fail(404, "There is no service with that name.");
        var action = Str(j, "action");
        bool up = ServiceRules.IsUp(rt.State);
        if (action is "stop" or "restart" && up && !Flag(j, "confirmed") && MediaSetupService.JellyfinService(_host) == rt) await _host.Watching.RefreshAsync();
        string caution = _host.CautionFor(rt);
        bool careful = caution.Length > 0;
        string from = $"from your phone ({who.Name})";
        switch (action)
        {
            case "start":
            {
                if (up) return Reply.Of(new { ok = true, message = $"{rt.Def.Name} is already running." });
                var err = _host.Services.StartService(rt);
                if (err != null) return Reply.Fail(409, err);
                _host.Notifier.Add("service", $"{rt.Def.Name} was started {from}", "", toast: false);
                return Reply.Of(new { ok = true, message = $"Starting {rt.Def.Name}." });
            }
            case "stop" or "restart":
            {
                if (careful && !Flag(j, "confirmed")) return Reply.Fail(409, $"{rt.Def.Name} has a caution note: {caution}");
                if (action == "stop")
                {
                    if (!up && rt.State != ServiceState.Restarting) return Reply.Of(new { ok = true, message = $"{rt.Def.Name} is not running." });
                    await _host.Services.StopService(rt, "stopped " + from);
                    _host.Notifier.Add("service", $"{rt.Def.Name} was stopped {from}", "", toast: false);
                    return Reply.Of(new { ok = true, message = $"Stopped {rt.Def.Name}." });
                }
                var rerr = await _host.Services.RestartService(rt);
                if (rerr != null) return Reply.Fail(409, rerr);
                _host.Notifier.Add("service", $"{rt.Def.Name} was restarted {from}", "", toast: false);
                return Reply.Of(new { ok = true, message = $"Restarted {rt.Def.Name}." });
            }
            default: return Reply.Fail(400, "Use start, stop or restart.");
        }
    }

    Reply JiggleAction(JsonElement j, PairedPhone who, DateTime now)
    {
        var jig = _host.Jiggle;
        bool running = jig.Snapshot().Running;
        string from = $"from your phone ({who.Name})";
        switch (Str(j, "action"))
        {
            case "start":
            {
                // "until" moves the end of a running jiggler without interrupting it, or starts one that runs until then.
                DateTime? until = null;
                if (Str(j, "until") is string u && u.Length > 0)
                {
                    if (!UntilParser.TryParse(u, now, out var at)) return Reply.Fail(400, "Give the time as 24-hour HH:mm, e.g. 07:00.");
                    until = at;
                }
                if (running)
                {
                    if (until == null) return Reply.Of(new { ok = true, message = "It is already keeping the PC awake." });
                    jig.SetStopAt(until.Value);
                    _host.Notifier.Add("jiggler", $"The jiggler now runs until {until:HH:mm} (changed {from})", "", toast: false);
                    return Reply.Of(new { ok = true, message = $"Now keeping it awake until {until:HH:mm}." });
                }
                var p = _host.Settings.Jiggler;
                if (until != null) jig.StartUser(until.Value, p.IntervalSeconds, p.Visible, p.AutoStop, 5, p.NightMode);
                else jig.StartWithPrefs(p);
                _host.Notifier.Add("jiggler", $"The jiggler was started {from}", $"Until {jig.Snapshot().StopAt:HH:mm}.", toast: false);
                return Reply.Of(new { ok = true, message = $"Keeping the PC awake until {jig.Snapshot().StopAt:HH:mm}." });
            }
            case "stop":
                if (!running) return Reply.Of(new { ok = true, message = "It isn't running." });
                jig.Stop("stopped " + from);
                return Reply.Of(new { ok = true, message = "Stopped. The PC sleeps on its normal timer now." });
            case "mode":
            {
                bool night = Str(j, "mode") == "night";
                if (!jig.SetNightMode(night)) return Reply.Fail(409, "The jiggler isn't running.");
                return Reply.Of(new { ok = true, message = night ? "Night mode is on." : "Night mode is off." });
            }
            default: return Reply.Fail(400, "Use start, stop or mode.");
        }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// The owner's Tailscale, used only to make the phone dashboard reachable on their own tailnet (tailscale serve,
/// HTTPS). Never Funnel. Turning it on or off changes their Tailscale setup, so only the owner's button does it.
/// </summary>
public static class Tailscale
{
    public static string? Exe()
    {
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            var p = Path.Combine(dir, "Tailscale", "tailscale.exe");
            if (File.Exists(p)) return p;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var p = Path.Combine(dir.Trim(), "tailscale.exe"); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }

    /// <summary>Runs the Tailscale command line and returns (exit code, output). Never throws.</summary>
    static (int code, string output) Run(params string[] args)
    {
        var exe = Exe();
        if (exe == null) return (-1, "Tailscale is not installed on this PC.");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return (-1, "Tailscale did not answer in time."); }
            return (p.ExitCode, (stdout.Result + stderr.Result).Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    /// <summary>This PC's name on the tailnet (e.g. desktop-91ihvl8.tailxxxx.ts.net), or null with why.</summary>
    public static string? DnsName(out string? why)
    {
        why = null;
        var (code, output) = Run("status", "--json");
        if (code != 0) { why = output.Length > 0 ? output : "Tailscale is not running."; return null; }
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.TryGetProperty("BackendState", out var st) && st.GetString() != "Running") { why = "Tailscale is not connected (" + st.GetString() + ")."; return null; }
            var name = doc.RootElement.GetProperty("Self").GetProperty("DNSName").GetString()?.TrimEnd('.');
            if (string.IsNullOrEmpty(name)) { why = "Tailscale did not say this PC's name (is MagicDNS on?)."; return null; }
            return name;
        }
        catch (Exception ex) { why = "Could not read Tailscale's status: " + ex.Message; return null; }
    }

    /// <summary>True if tailscale serve already sends HTTPS on this port to the phone dashboard.</summary>
    public static bool Serving(int port) => Target(port) == $"http://127.0.0.1:{port}";

    /// <summary>Where tailscale serve sends HTTPS on this port ("http://127.0.0.1:8788"), or null if nowhere or it can't say.</summary>
    public static string? Target(int port)
    {
        var (code, output) = Run("serve", "status", "--json");
        return code == 0 ? DeviceGate.ServeTarget(output, port) : null;
    }

    /// <summary>HTTPS on this port goes to the same port on this PC, or to another one (a service page's door).</summary>
    public static (bool ok, string message) ServeOn(int port, int? to = null)
    {
        var (code, output) = Run("serve", "--bg", $"--https={port}", $"http://127.0.0.1:{to ?? port}");
        return (code == 0, output);
    }

    public static (bool ok, string message) ServeOff(int port)
    {
        var (code, output) = Run("serve", $"--https={port}", "off");
        return (code == 0, output);
    }
}
