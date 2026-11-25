using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Native;

namespace HashBoard.Services;

/// <summary>
/// Who is watching Jellyfin. Every 30 seconds while HashBoard's Jellyfin service runs, it asks Jellyfin on this PC
/// (/Sessions, with the API key the owner made in Jellyfin). The answer stays in memory: Running now on the phone,
/// the busy guard and the warning before Jellyfin is stopped or restarted read it. Titles are never logged.
/// The key is kept encrypted for this Windows account (like the other keys); only its last 4 characters are in settings.
/// </summary>
public sealed class WatchingService
{
    readonly AppHost _host;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    string KeyPath => AppPaths.File("jellyfin-key.dat");
    public const string KeyName = "Jellyfin (who's watching)";

    JellyfinNow _now = JellyfinNow.Unknown;
    bool _asking;
    string _lastProblem = "";

    public WatchingService(AppHost host)
    {
        _host = host;
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public event Action? Changed;
    JellyfinSettings Cfg => _host.Settings.Jellyfin;
    public bool HasKey => File.Exists(KeyPath);
    /// <summary>Screen check: answers here (path and query, key) instead of asking Jellyfin.</summary>
    public Func<string, string, Task<(int Code, string Body)>>? FakeAsk { get; set; }

    public void Start()
    {
        // 0.15.0 put "Services > Media setup" in the key's note; the key lives on the Media page now.
        if (_host.Scheduler.Keys.FirstOrDefault(k => k.Name == KeyName) is { } old && old.Notes.Contains("(Services > Media setup)"))
        {
            old.Notes = old.Notes.Replace("(Services > Media setup)", "(the Media page)");
            _host.Scheduler.SaveKeys();
        }
        _timer.Start();
        _ = RefreshAsync();
    }

    /// <summary>What is known now. An answer older than two minutes no longer counts.</summary>
    public JellyfinNow Now(DateTime at) => _now.Known && _now.At is DateTime t && at - t > JellyfinWatch.Fresh
        ? JellyfinNow.Unknown with { Why = "Jellyfin hasn't answered for a few minutes" } : _now;

    /// <summary>Why HashBoard can't tell who is watching, or null when it can.</summary>
    public string? NotReady =>
        !HasKey ? "No Jellyfin API key is saved yet."
        : Cfg.KeyRejected ? "Jellyfin turned the saved key down. Make a new one in Jellyfin and save it here."
        : MediaSetupService.JellyfinService(_host) == null ? "HashBoard doesn't run Jellyfin."
        : null;

    /// <summary>Asks Jellyfin now (it is also asked every 30 seconds). Never throws.</summary>
    public async Task<JellyfinNow> RefreshAsync()
    {
        if (_asking) return _now;
        _asking = true;
        try { Set(await Ask()); }
        catch (Exception ex) { Set(JellyfinNow.Unknown with { Why = "the check stopped: " + ex.Message }); }
        finally { _asking = false; }
        return _now;
    }

    async Task<JellyfinNow> Ask()
    {
        var rt = MediaSetupService.JellyfinService(_host);
        if (rt == null) return JellyfinNow.Unknown with { Why = "HashBoard doesn't run Jellyfin" };
        // Jellyfin not running: nobody can be watching, and that is certain.
        if (rt.State is ServiceState.Stopped or ServiceState.Finished or ServiceState.Crashed)
            return new JellyfinNow(true, Array.Empty<JellyfinStream>(), "Jellyfin isn't running", DateTime.Now);
        if (!ServiceRules.IsUp(rt.State)) return JellyfinNow.Unknown with { Why = "Jellyfin is starting or stopping" };
        if (Cfg.KeyRejected) return JellyfinNow.Unknown with { Why = "Jellyfin turned the saved key down" };
        if (!HasKey) return JellyfinNow.Unknown with { Why = "no Jellyfin API key is saved" };

        var (code, body) = await GetAsync($"/Sessions?activeWithinSeconds={JellyfinWatch.ActiveSeconds}");
        if (code == 0) return JellyfinNow.Unknown with { Why = body };
        if (code is 401 or 403) return JellyfinNow.Unknown with { Why = "Jellyfin turned the saved key down" };
        if (code != 200) return JellyfinNow.Unknown with { Why = $"Jellyfin answered {code}" };
        try { return new JellyfinNow(true, JellyfinWatch.ParseSessions(body), "", DateTime.Now); }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException) { return JellyfinNow.Unknown with { Why = "Jellyfin's answer couldn't be read" }; }
    }

    /// <summary>
    /// Reads something from Jellyfin on this PC with the saved key (GET only; it never changes anything there).
    /// Code 0 = not asked or no answer, with the reason as the body. A 401/403 marks the key as turned down, once.
    /// </summary>
    public async Task<(int Code, string Body)> GetAsync(string pathAndQuery)
    {
        var rt = MediaSetupService.JellyfinService(_host);
        if (rt == null) return (0, "HashBoard doesn't run Jellyfin");
        if (!ServiceRules.IsUp(rt.State)) return (0, "Jellyfin isn't running");
        if (Cfg.KeyRejected) return (0, "Jellyfin turned the saved key down");
        var key = ReadKey();
        if (key == null) return (0, "no Jellyfin API key is saved");
        int code; string body;
        if (FakeAsk != null) (code, body) = await FakeAsk(pathAndQuery, key);
        else
        {
            int port = ServiceRules.Port(rt.Def);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{(port > 0 ? port : 8096)}{pathAndQuery}");
                req.Headers.TryAddWithoutValidation("Authorization", JellyfinWatch.AuthHeader(key));
                using var res = await _http.SendAsync(req);
                code = (int)res.StatusCode;
                body = code == 200 ? await res.Content.ReadAsStringAsync() : "";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return (0, "Jellyfin didn't answer"); }
        }
        if (code is 401 or 403 && !Cfg.KeyRejected)
        {
            Cfg.KeyRejected = true;
            _host.SaveSettings();
            _host.Notifier.Add("media", "Jellyfin turned HashBoard's key down",
                "HashBoard can't see who is watching until you make a new API key in Jellyfin and save it (the Media page).", toast: false);
            Changed?.Invoke();
        }
        return (code, body);
    }

    /// <summary>
    /// Asks Jellyfin to look for new files now (POST /Library/Refresh: a library scan, nothing else), for a module that
    /// just put a film in the library. False when it couldn't ask (no key, not running) or Jellyfin said no.
    /// </summary>
    public async Task<bool> RescanAsync()
    {
        var rt = MediaSetupService.JellyfinService(_host);
        if (rt == null || !ServiceRules.IsUp(rt.State) || Cfg.KeyRejected) return false;
        var key = ReadKey();
        if (key == null) return false;
        if (FakeAsk != null) return (await FakeAsk("POST /Library/Refresh", key)).Code is 200 or 204;
        int port = ServiceRules.Port(rt.Def);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{(port > 0 ? port : 8096)}/Library/Refresh");
            req.Headers.TryAddWithoutValidation("Authorization", JellyfinWatch.AuthHeader(key));
            using var res = await _http.SendAsync(req);
            Log.Write($"media: asked Jellyfin to scan its library ({(int)res.StatusCode})");
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }

    /// <summary>Where to make a key in Jellyfin (its API keys page).</summary>
    public string KeysPageUrl => $"http://localhost:{JellyfinPort}/web/#/dashboard/keys";
    public string HomeUrl => $"http://localhost:{JellyfinPort}";
    public int JellyfinPort => MediaSetupService.JellyfinService(_host) is { } rt && ServiceRules.Port(rt.Def) is > 0 and var p ? p : 8096;

    void Set(JellyfinNow now)
    {
        bool changed = now.Known != _now.Known || now.Streams.Count != _now.Streams.Count
            || !now.Streams.Select(JellyfinWatch.Line).SequenceEqual(_now.Streams.Select(JellyfinWatch.Line));
        _now = now;
        // The log gets counts and reasons only, never who or what.
        var problem = now.Known ? "" : now.Why;
        if (problem != _lastProblem) { if (problem.Length > 0 && HasKey) Log.Write("who's watching: can't tell: " + problem); _lastProblem = problem; }
        if (changed)
        {
            if (now.Known) Log.Write($"who's watching: {now.Streams.Count} stream{(now.Streams.Count == 1 ? "" : "s")}");
            Changed?.Invoke();
        }
    }

    /// <summary>The caution before stopping or restarting this service: its own note, plus who is watching if it is Jellyfin.</summary>
    public string CautionFor(ServiceRuntime rt, DateTime at)
    {
        var own = rt.Def.Caution.Trim();
        if (MediaSetupService.JellyfinService(_host) != rt) return own;
        var live = JellyfinWatch.CautionLine(Now(at), at);
        if (Now(at).Watching) return live + (own.Length > 0 ? " " + own : "");
        return own.Length == 0 ? "" : (own + (live.Length > 0 ? " " + live : ""));
    }

    // ------------------------------------------------------------------ the key

    public async Task<string> SaveKey(string key)
    {
        key = key.Trim();
        var tmp = KeyPath + ".tmp";
        File.WriteAllBytes(tmp, Dpapi.Protect(Encoding.UTF8.GetBytes(key)));
        File.Move(tmp, KeyPath, true);
        Cfg.KeyHint = key.Length >= 4 ? key[^4..] : "";
        Cfg.KeySaved = DateTime.Now;
        Cfg.KeyRejected = false;
        _host.SaveSettings();
        TrackKey();
        Log.Write("who's watching: a Jellyfin API key was saved");
        var now = await RefreshAsync();
        Changed?.Invoke();
        return Cfg.KeyRejected ? "Jellyfin turned that key down. Check you copied the whole key."
            : now.Known ? $"The key works. {JellyfinWatch.Summary(now.Streams)}."
            : $"Saved, but HashBoard couldn't check it yet: {now.Why}.";
    }

    public void ForgetKey()
    {
        try { if (File.Exists(KeyPath)) File.Delete(KeyPath); } catch (IOException ex) { Log.Write("who's watching: " + ex.Message); }
        Cfg.KeyHint = "";
        Cfg.KeySaved = null;
        Cfg.KeyRejected = false;
        _host.SaveSettings();
        Set(JellyfinNow.Unknown with { Why = "no Jellyfin API key is saved" });
        Log.Write("who's watching: the Jellyfin API key was forgotten");
        Changed?.Invoke();
    }

    string? ReadKey()
    {
        try { return File.Exists(KeyPath) ? Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(KeyPath))) : null; }
        catch (Exception ex) { Log.Write("who's watching: the saved key couldn't be opened: " + ex.Message); return null; }
    }

    /// <summary>A dates-only entry on the Keys screen. Jellyfin's keys don't expire, so it is a yearly reminder to replace it.</summary>
    void TrackKey()
    {
        var keys = _host.Scheduler.Keys;
        var k = keys.FirstOrDefault(x => x.Name == KeyName);
        if (k == null)
        {
            keys.Add(new KeyRecord
            {
                Name = KeyName, Provider = "Jellyfin (this PC)", UsedIn = "HashBoard: who's watching, Running now on the phone",
                RotateEveryDays = 365, WarnDays = 14,
                Notes = "Jellyfin's keys don't expire; this is a yearly reminder to replace it. Make a new one in Jellyfin (Dashboard > API Keys), "
                      + "save it in HashBoard (the Media page), then delete the old one in Jellyfin. Remove this entry if you'd rather not be reminded.",
            });
        }
        else KeyMath.MarkRotated(k, DateTime.Today);
        _host.Scheduler.SaveKeys();
    }

    /// <summary>For hb media watching and the setup window.</summary>
    public string Describe(DateTime at)
    {
        var now = Now(at);
        if (now.Known) return now.Streams.Count == 0 ? $"Nobody is watching{(now.Why.Length > 0 ? $" ({now.Why})" : "")}."
            : $"{now.Streams.Count} watching:\n" + string.Join("\n", now.Streams.Select(s => "  " + JellyfinWatch.Line(s)
                + (s.Fraction is double f ? $"  {f * 100:0}%" : "") + (s.Transcoding ? "  (transcoding)" : "")));
        return "HashBoard can't tell who is watching: " + (NotReady ?? (now.Why.Length > 0 ? now.Why : "it hasn't asked Jellyfin yet")).TrimEnd('.') + ".";
    }
}
