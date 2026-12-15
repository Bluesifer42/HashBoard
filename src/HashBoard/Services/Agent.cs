using System.IO;
using System.Net.Http;
using System.Text;
using HashBoard.Core;
using HashBoard.Native;

namespace HashBoard.Services;

/// <summary>
/// HashBoard's one Anthropic account: the API key (encrypted for this Windows account, never shown or logged), the
/// model, effort and monthly cap the owner chose, and the spending ledger. The key belongs to whoever runs this HashBoard,
/// and it serves the built-in agent and every installed module alike, but only HashBoard ever holds it: they ask, HashBoard
/// calls. Every call goes through <see cref="AskAsync"/>, which refuses when it is off, has no key, or would go over the cap.
/// </summary>
public sealed class AgentService
{
    readonly AppHost _host;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    string KeyPath => AppPaths.File("agent-key.dat");
    string LedgerPath => AppPaths.File("agent-spend.json");
    public const string KeyName = "Anthropic key (HashBoard)";
    /// <summary>What the Keys-screen entry was called before one key served every module.</summary>
    const string OldKeyName = "Built-in agent (Claude API)";

    public AgentService(AppHost host)
    {
        _host = host;
        Ledger = JsonFile.Load<SpendLedger>(LedgerPath);
    }

    public SpendLedger Ledger { get; }
    public string BaseUrl { get; set; } = "https://api.anthropic.com";
    /// <summary>Test runs answer here instead of calling Claude.</summary>
    public Func<string, string, CancellationToken, Task<ClaudeReply>>? FakeCall { get; set; }
    public event Action? Changed;

    AgentSettings Cfg => _host.Settings.Agent;
    public bool HasKey => File.Exists(KeyPath);

    /// <summary>Why the agent can't make a call right now, or null when it can.</summary>
    public string? NotReady =>
        !HasKey ? "No API key is saved yet."
        : Cfg.KeyRejected ? "Claude turned the saved key down. Save a new key."
        : !Cfg.Enabled ? "The agent is switched off."
        : Cfg.MonthlyCapUsd <= 0 ? "Set a monthly cap first."
        : null;

    public string SpendLine(DateTime now)
    {
        var m = Ledger.This(now);
        return $"This month: ${m.Usd:0.0000} of ${Cfg.MonthlyCapUsd:0.00}" + (m.Calls > 0 ? $" ({m.Calls} call{(m.Calls == 1 ? "" : "s")}, {m.InputTokens:n0} tokens in, {m.OutputTokens:n0} out)." : ".");
    }

    // ------------------------------------------------------------------ the key

    public void SaveKey(string key, DateTime? expires)
    {
        key = key.Trim();
        var tmp = KeyPath + ".tmp";
        File.WriteAllBytes(tmp, Dpapi.Protect(Encoding.UTF8.GetBytes(key)));
        File.Move(tmp, KeyPath, true);
        Cfg.KeyHint = key.Length >= 4 ? key[^4..] : "";
        Cfg.KeySaved = DateTime.Now;
        Cfg.KeyExpires = expires?.Date;
        Cfg.KeyRejected = false;
        _host.SaveSettings();
        TrackKey(expires);
        Log.Write("agent: an API key was saved");
        Changed?.Invoke();
    }

    public void ForgetKey()
    {
        try { if (File.Exists(KeyPath)) File.Delete(KeyPath); } catch (IOException ex) { Log.Write("agent: " + ex.Message); }
        Cfg.KeyHint = "";
        Cfg.KeySaved = null;
        Cfg.KeyExpires = null;
        Cfg.KeyRejected = false;
        Cfg.Enabled = false;
        _host.SaveSettings();
        Log.Write("agent: the API key was forgotten");
        Changed?.Invoke();
    }

    string? ReadKey()
    {
        try { return File.Exists(KeyPath) ? Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(KeyPath))) : null; }
        catch (Exception ex) { Log.Write("agent: the saved key couldn't be opened: " + ex.Message); return null; }
    }

    /// <summary>A dates-only entry on the Keys screen, so the key's expiry is reminded like the others.</summary>
    void TrackKey(DateTime? expires)
    {
        var keys = _host.Scheduler.Keys;
        var k = keys.FirstOrDefault(x => x.Name == KeyName) ?? keys.FirstOrDefault(x => x.Name == OldKeyName);
        if (k == null)
        {
            k = new KeyRecord { Name = KeyName, Provider = "Anthropic" };
            keys.Add(k);
        }
        // One key for everything that uses Claude through HashBoard (an old entry is renamed in place, not duplicated).
        k.Name = KeyName;
        keys.RemoveAll(x => !ReferenceEquals(x, k) && x.Name == OldKeyName);
        k.UsedIn = "HashBoard: the built-in agent and every module that asks Claude something";
        k.Notes = "HashBoard keeps this key encrypted on this PC; modules never see it. When you replace it at Anthropic, save the new one in Settings > Agent.";
        KeyMath.MarkRotated(k, DateTime.Today);
        int life = expires is DateTime e ? Math.Max(1, (int)(e.Date - DateTime.Today).TotalDays) : 90;
        k.RotateEveryDays = life;
        k.WarnDays = Math.Min(14, Math.Max(1, life / 3));
        _host.Scheduler.SaveKeys();
    }

    /// <summary>Asks Claude whether the key works, by listing models (no tokens, no cost).</summary>
    public async Task<string> CheckKey()
    {
        var key = ReadKey();
        if (key == null) return "No key is saved yet.";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl.TrimEnd('/') + "/v1/models");
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", ClaudeClient.ApiVersion);
            using var res = await _http.SendAsync(req);
            if (res.IsSuccessStatusCode) { if (Cfg.KeyRejected) { Cfg.KeyRejected = false; _host.SaveSettings(); } Changed?.Invoke(); return "The key works (checked without using any tokens)."; }
            if ((int)res.StatusCode == 401) { Cfg.KeyRejected = true; _host.SaveSettings(); Changed?.Invoke(); return "Claude turned the key down. It may have expired or been revoked."; }
            return $"Claude answered {(int)res.StatusCode}. Try again in a moment.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return "Couldn't reach Claude: " + ex.Message; }
    }

    // ------------------------------------------------------------------ the HashBoard agent in the Claude app

    string RequestsPath => AppPaths.File("agent-requests.json");
    List<AgentRequest>? _requests;
    public List<AgentRequest> Requests => _requests ??= JsonFile.Load<List<AgentRequest>>(RequestsPath);
    /// <summary>When the agent's listener (hb agent listen) last asked for work.</summary>
    public DateTime? LastListen { get; private set; }
    public bool Listening => LastListen is DateTime t && DateTime.Now - t < TimeSpan.FromSeconds(8);
    public string SessionId => Cfg.SessionId;

    void SaveRequests()
    {
        while (Requests.Count > 200) Requests.RemoveAt(0);
        try { JsonFile.Save(RequestsPath, Requests); } catch (Exception ex) { Log.Write("agent: requests save failed: " + ex.Message); }
    }

    /// <summary>Puts a request in the agent's queue (the same one twice within 10 minutes is not repeated).</summary>
    public AgentRequest Queue(AgentVerb verb, string target, string detail, string by)
    {
        var now = DateTime.Now;
        var same = Requests.LastOrDefault(r => r.Done == null && r.Verb == verb && r.Target == target && now - r.Created < TimeSpan.FromMinutes(10));
        if (same != null) return same;
        var r = new AgentRequest { Verb = verb, Target = target, Detail = detail, By = by, Created = now };
        Requests.Add(r);
        SaveRequests();
        Log.Write($"agent request {r.Id}: {AgentRequests.Describe(r)} (asked by {by})");
        Changed?.Invoke();
        return r;
    }

    /// <summary>The listener's poll: hands over every request it hasn't had yet, as one line each.</summary>
    public List<string> TakeUndelivered()
    {
        bool wasListening = Listening;
        LastListen = DateTime.Now;
        var fresh = Requests.Where(r => r.Delivered == null && r.Done == null).ToList();
        foreach (var r in fresh) r.Delivered = LastListen;
        if (fresh.Count > 0) SaveRequests();
        if (fresh.Count > 0 || !wasListening) Changed?.Invoke();
        return fresh.Select(AgentRequests.Line).ToList();
    }

    public string? Finish(string idPrefix, string result, string by)
    {
        idPrefix = idPrefix.Trim().ToLowerInvariant();
        if (idPrefix.Length < 4) return "Give at least the first 4 characters of the request's id.";
        var matches = Requests.Where(r => r.Id.StartsWith(idPrefix, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0) return $"There is no request {idPrefix}.";
        if (matches.Count > 1) return $"{idPrefix} matches more than one request; give more of its id.";
        var r = matches[0];
        r.Done = DateTime.Now;
        r.Result = result.Trim().Length > 300 ? result.Trim()[..300] : result.Trim();
        SaveRequests();
        _host.Notifier.Add("agent", "HashBoard agent: " + AgentRequests.Describe(r), r.Result.Length > 0 ? r.Result : "Done.", toast: false);
        Changed?.Invoke();
        return null;
    }

    public string? Hello(string sessionId)
    {
        if (!AgentRequests.IsSessionId(sessionId)) return "That isn't a Claude app session id (local_ followed by its id).";
        if (Cfg.SessionId != sessionId)
        {
            Cfg.SessionId = sessionId;
            _host.SaveSettings();
            Log.Write("agent: the HashBoard agent registered its session");
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>The backup: opens the HashBoard agent's session in the Claude app on this PC.</summary>
    public string OpenSession()
    {
        if (!AgentRequests.IsSessionId(Cfg.SessionId)) return "The HashBoard agent hasn't registered its session yet.";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("claude://code/continue?session=" + Cfg.SessionId + "&source=hashboard") { UseShellExecute = true });
            Log.Write("agent: opened the HashBoard agent's session in the Claude app");
            return "Opened the HashBoard agent in the Claude app on the PC.";
        }
        catch (Exception ex) { return "The Claude app didn't open: " + ex.Message; }
    }

    /// <summary>It picked a request up a short while ago and hasn't finished it: it is working, not gone.</summary>
    public bool Working => Requests.Any(r => r.Delivered is DateTime d && r.Done == null && DateTime.Now - d < TimeSpan.FromMinutes(15));

    /// <summary>Listening, or busy with a request (it starts listening again when it is done).</summary>
    public bool Reachable => Listening || Working;

    public string AgentStatusLine() =>
        Listening ? "The HashBoard agent is listening."
        : Working ? "The HashBoard agent is working on a request; it picks up the next one when it's done."
        : AgentRequests.IsSessionId(Cfg.SessionId) ? "The HashBoard agent isn't listening right now" + (LastListen is DateTime t ? $" (last heard {TimeText.Relative(t, DateTime.Now)})" : "") + "."
        : "No HashBoard agent has registered yet.";

    // ------------------------------------------------------------------ calls

    readonly object _spendLock = new();

    /// <summary>
    /// One call to Claude, within the cap. <paramref name="who"/> says who is asking (the agent, or a module's id) so the
    /// month's spending can be told apart. <paramref name="maxTokens"/> 0 = the owner's default. Throws
    /// <see cref="ClaudeException"/> with a plain reason when it can't.
    /// </summary>
    public async Task<ClaudeReply> AskAsync(string system, string user, CancellationToken ct, string who = "agent", int maxTokens = 0)
    {
        if (NotReady is string why) throw new ClaudeException(why, 0, false);
        var now = DateTime.Now;
        string model = ClaudeModels.Find(Cfg.Model)?.Id ?? "claude-haiku-5-5";
        int max = Math.Clamp(maxTokens > 0 ? maxTokens : Cfg.MaxOutputTokens, 256, 16000);
        decimal worst = SpendLedger.WorstCase(model, system.Length + user.Length, max);
        lock (_spendLock)
            if (!Ledger.Allows(now, Cfg.MonthlyCapUsd, worst))
                throw new ClaudeException($"That could go over this month's cap of ${Cfg.MonthlyCapUsd:0.00} (${Ledger.This(now).Usd:0.00} spent so far), so it wasn't sent.", 0, false);
        try
        {
            ClaudeReply reply;
            if (FakeCall != null) reply = await FakeCall(system, user, ct);
            else
            {
                var key = ReadKey() ?? throw new ClaudeException("The saved key couldn't be opened. Save it again.", 0, false);
                reply = await new ClaudeClient(_http, BaseUrl).AskAsync(key, model, Cfg.Effort, system, user, max, ct);
            }
            lock (_spendLock)
            {
                Ledger.Record(now, reply, model, who);
                try { JsonFile.Save(LedgerPath, Ledger); } catch (Exception ex) { Log.Write("agent: spend save failed: " + ex.Message); }
            }
            Changed?.Invoke();
            return reply;
        }
        catch (ClaudeException ex) when (ex.KeyRejected)
        {
            Cfg.KeyRejected = true;
            _host.SaveSettings();
            _host.Notifier.Add("agent", "Your Anthropic key stopped working", ex.Message, toast: true);
            Changed?.Invoke();
            throw;
        }
    }

    /// <summary>Who asked what this month, for the settings page (what each used, never what was asked).</summary>
    public string UsedByLine(DateTime now)
    {
        var by = Ledger.This(now).ByWho.Where(w => w.Value.Calls > 0).OrderByDescending(w => w.Value.Usd).ToList();
        return by.Count == 0 ? "" : "Used this month by: " + string.Join(", ", by.Select(w => $"{w.Key} ({w.Value.Calls} call{(w.Value.Calls == 1 ? "" : "s")}, ${w.Value.Usd:0.0000})"));
    }

    /// <summary>
    /// Saves the key a text file holds (the owner moving a key that used to sit in a tool's own file): the file is read and
    /// the key goes straight into the encrypted store, never into a reply or the log. Null, or why not.
    /// </summary>
    public string? ImportKeyFile(string path, DateTime? expires)
    {
        string text;
        try { text = File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return "That file couldn't be read: " + ex.Message; }
        if (text.Length < 20 || text.Contains(' ') || text.Contains('\n')) return "That file doesn't look like it holds just an API key.";
        SaveKey(text, expires);
        return null;
    }
}
