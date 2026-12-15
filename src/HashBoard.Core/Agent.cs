using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HashBoard.Core;

// The built-in agent's groundwork: a package-free connection to the Claude API (hand-written HTTP, as the owner chose),
// the models and their prices, and a monthly spending ledger with a hard cap. The agent itself (catch-up summaries,
// "Help me") is built on top of this.

public sealed class AgentSettings
{
    /// <summary>The agent may make calls at all. Off until the owner has saved a key and chosen a cap.</summary>
    public bool Enabled { get; set; }
    public string Model { get; set; } = "claude-haiku-5-5";
    /// <summary>How hard the model thinks: low | medium | high.</summary>
    public string Effort { get; set; } = "low";
    /// <summary>The most the agent may spend in a calendar month, in US dollars. Calls stop when it is reached.</summary>
    public decimal MonthlyCapUsd { get; set; } = 5m;
    public int MaxOutputTokens { get; set; } = 2000;
    /// <summary>The key's last 4 characters, for telling keys apart. Never the key.</summary>
    public string KeyHint { get; set; } = "";
    public DateTime? KeySaved { get; set; }
    /// <summary>When the key stops working at the provider (the owner sets it when saving the key).</summary>
    public DateTime? KeyExpires { get; set; }
    public bool KeyRejected { get; set; }
    /// <summary>The HashBoard agent's session in the Claude app (local_...), registered by the agent itself.</summary>
    public string SessionId { get; set; } = "";
}

// ------------------------------------------------------------------ the HashBoard agent (a Claude Code session in the Claude app)

/// <summary>The only things HashBoard ever asks its agent. Never free text.</summary>
public enum AgentVerb { Ping, Wake, Help }

public sealed class AgentRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public AgentVerb Verb { get; set; }
    /// <summary>The project name (wake) or checklist item id (help).</summary>
    public string Target { get; set; } = "";
    /// <summary>The project's folders (wake) or the task's text (help).</summary>
    public string Detail { get; set; } = "";
    public string By { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    /// <summary>When the agent's listener picked it up.</summary>
    public DateTime? Delivered { get; set; }
    public DateTime? Done { get; set; }
    public string Result { get; set; } = "";
}

public static class AgentRequests
{
    /// <summary>Text that goes into a request line: letters, digits and plain punctuation only, one line, capped.</summary>
    public static string Safe(string? s, int max = 160)
    {
        var sb = new StringBuilder();
        foreach (var c in s ?? "")
        {
            if (char.IsLetterOrDigit(c) || " .,:;-_()'/\\&+#@".Contains(c)) sb.Append(c);
            else if (char.IsWhiteSpace(c)) sb.Append(' ');
            if (sb.Length >= max) break;
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), " {2,}", " ").Trim();
    }

    /// <summary>The single line the agent's listener prints for a request. Its wording is fixed; only cleaned names go in.</summary>
    public static string Line(AgentRequest r) => r.Verb switch
    {
        AgentVerb.Ping => $"HASHBOARD REQUEST {r.Id}: ping (are you listening?). Asked by {Safe(r.By, 60)}.",
        AgentVerb.Wake => $"HASHBOARD REQUEST {r.Id}: wake the agent of project \"{Safe(r.Target, 60)}\" (its folders: {Safe(r.Detail)}). Asked by {Safe(r.By, 60)}.",
        AgentVerb.Help => $"HASHBOARD REQUEST {r.Id}: help the owner with checklist task {Safe(r.Target, 12)} (\"{Safe(r.Detail, 200)}\"). Asked by {Safe(r.By, 60)}.",
        _ => $"HASHBOARD REQUEST {r.Id}: unknown request; ignore it.",
    };

    public static string Describe(AgentRequest r) => r.Verb switch
    {
        AgentVerb.Ping => "ping",
        AgentVerb.Wake => $"wake {r.Target}'s agent",
        AgentVerb.Help => $"help with task {r.Target}",
        _ => "request",
    };

    public static bool TryParseVerb(string? s, out AgentVerb verb) =>
        Enum.TryParse((s ?? "").Trim(), true, out verb) && Enum.IsDefined(verb);

    /// <summary>A Claude app session id as the app's links take it.</summary>
    public static bool IsSessionId(string? s) =>
        s != null && System.Text.RegularExpressions.Regex.IsMatch(s, "^local_[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
}

/// <summary>A model the owner can pick, with its price per million tokens (input, output), in US dollars.</summary>
public sealed record ClaudeModel(string Id, string Name, decimal InPerM, decimal OutPerM, string Note);

public static class ClaudeModels
{
    // Prices from Anthropic's model list (November 2026). Haiku's are for prompts up to 100K tokens, which is all the
    // agent sends.
    public static readonly IReadOnlyList<ClaudeModel> All = new[]
    {
        new ClaudeModel("claude-haiku-5-5", "Claude Haiku 5.5", 0.10m, 0.50m, "fast and very cheap; good for summaries"),
        new ClaudeModel("claude-sonnet-5-5", "Claude Sonnet 5.5", 2m, 10m, "balanced"),
        new ClaudeModel("claude-opus-5-5", "Claude Opus 5.5", 4m, 20m, "the most capable everyday model"),
        new ClaudeModel("claude-fable-5-2", "Claude Fable 5.2", 8m, 40m, "the most capable, and the dearest"),
    };

    public static ClaudeModel? Find(string? id) => All.FirstOrDefault(m => m.Id == id);

    public static decimal Cost(string model, long inputTokens, long outputTokens)
    {
        var m = Find(model) ?? All[^1];         // an unknown model is priced as the dearest, never as free
        return (inputTokens * m.InPerM + outputTokens * m.OutPerM) / 1_000_000m;
    }
}

public sealed record ClaudeReply(string Text, string StopReason, string Model, long InputTokens, long OutputTokens)
{
    public bool Refused => StopReason == "refusal";
    public bool CutShort => StopReason == "max_tokens";
}

public sealed class ClaudeException : Exception
{
    public ClaudeException(string message, int status, bool retry) : base(message) { Status = status; Retryable = retry; }
    public int Status { get; }
    public bool Retryable { get; }
    public bool KeyRejected => Status == 401;
}

/// <summary>
/// One call to the Messages API (POST /v1/messages), with the request shape from Anthropic's reference for API version
/// 2026-10-21. The key goes only in the x-api-key header; it is never logged. Busy or failing servers are retried twice.
/// </summary>
public sealed class ClaudeClient
{
    public const string ApiVersion = "2026-10-21";
    readonly HttpClient _http;
    readonly string _base;

    public ClaudeClient(HttpClient http, string baseUrl = "https://api.anthropic.com")
    {
        _http = http;
        _base = baseUrl.TrimEnd('/');
    }

    /// <summary>Waits between tries; tests make it instant.</summary>
    public Func<int, TimeSpan> Backoff { get; init; } = attempt => TimeSpan.FromSeconds(attempt == 1 ? 2 : 8);

    public static string Body(string model, string effort, string system, string user, int maxTokens)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            // Thinking depth is set with effort; thinking itself is left at the model's default (Opus 5.5 can't turn it off).
            ["output_config"] = new JsonObject { ["effort"] = effort },
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        if (!string.IsNullOrWhiteSpace(system)) body["system"] = system;
        // Claude Fable 5.2 may decline; Anthropic's reference says to opt in to a server-side fallback for it.
        if (model == "claude-fable-5-2") body["fallbacks"] = new JsonArray(new JsonObject { ["model"] = "claude-opus-4-8" });
        return body.ToJsonString();
    }

    public async Task<ClaudeReply> AskAsync(string key, string model, string effort, string system, string user, int maxTokens, CancellationToken ct)
    {
        string body = Body(model, effort, system, user, maxTokens);
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _base + "/v1/messages") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", ApiVersion);
            if (model == "claude-fable-5-2") req.Headers.Add("anthropic-beta", "server-side-fallback-2026-07-01");
            try
            {
                return await SendOnce(req, ct);
            }
            catch (ClaudeException ex) when (ex.Retryable && attempt < 3)
            {
                await Task.Delay(Backoff(attempt), ct);
            }
        }
    }

    async Task<ClaudeReply> SendOnce(HttpRequestMessage req, CancellationToken ct)
    {
        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ClaudeException("Claude took too long to answer.", 0, true); }
        catch (HttpRequestException ex) { throw new ClaudeException("Couldn't reach Claude: " + ex.Message, 0, true); }
        using (res)
        {
            string text = await res.Content.ReadAsStringAsync(ct);
            int status = (int)res.StatusCode;
            if (res.IsSuccessStatusCode) return Parse(text);
            string detail = ErrorMessage(text);
            string message = res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Claude turned the key down. It may have expired or been revoked: save a new one.",
                HttpStatusCode.TooManyRequests => "Claude is rate-limiting this key for now.",
                _ when status == 529 => "Claude is overloaded right now.",
                _ => $"Claude said {status}" + (detail.Length > 0 ? ": " + detail : "."),
            };
            throw new ClaudeException(message, status, status is 408 or 429 or 529 || status >= 500);
        }
    }

    static string ErrorMessage(string body)
    {
        try
        {
            var root = JsonNode.Parse(body);
            var msg = root?["error"]?["message"]?.GetValue<string>() ?? "";
            return msg.Length > 240 ? msg[..240] : msg;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return ""; }
    }

    public static ClaudeReply Parse(string json)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("not an object");
            var sb = new StringBuilder();
            if (root["content"] is JsonArray content)
                foreach (var block in content)
                    if (block?["type"]?.GetValue<string>() == "text" && block["text"]?.GetValue<string>() is string t)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(t);
                    }
            long Num(string name) => root["usage"]?[name] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
            return new ClaudeReply(sb.ToString(), root["stop_reason"]?.GetValue<string>() ?? "", root["model"]?.GetValue<string>() ?? "",
                Num("input_tokens") + Num("cache_creation_input_tokens") + Num("cache_read_input_tokens"), Num("output_tokens"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new ClaudeException("Claude's answer couldn't be read.", 200, false);
        }
    }
}

/// <summary>What the agent has spent, month by month, and the cap that stops it.</summary>
public sealed class SpendLedger
{
    public sealed class Month
    {
        public string Key { get; set; } = "";
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public decimal Usd { get; set; }
        public int Calls { get; set; }
        /// <summary>Who spent it this month: the agent, or a module's id (what each used, never what was asked).</summary>
        public Dictionary<string, WhoSpent> ByWho { get; set; } = new();
    }

    public sealed class WhoSpent
    {
        public decimal Usd { get; set; }
        public int Calls { get; set; }
    }

    public List<Month> Months { get; set; } = new();

    static string KeyOf(DateTime when) => when.ToString("yyyy-MM");

    public Month This(DateTime now)
    {
        var k = KeyOf(now);
        var m = Months.FirstOrDefault(x => x.Key == k);
        if (m == null) { m = new Month { Key = k }; Months.Add(m); }
        return m;
    }

    /// <summary>Whether a call that could cost up to <paramref name="worstCaseUsd"/> still fits under the cap.</summary>
    public bool Allows(DateTime now, decimal capUsd, decimal worstCaseUsd) =>
        capUsd > 0 && This(now).Usd + worstCaseUsd <= capUsd;

    public void Record(DateTime now, ClaudeReply reply, string modelAsked, string who = "agent")
    {
        var m = This(now);
        string model = ClaudeModels.Find(reply.Model) != null ? reply.Model : modelAsked;
        var cost = ClaudeModels.Cost(model, reply.InputTokens, reply.OutputTokens);
        m.InputTokens += reply.InputTokens;
        m.OutputTokens += reply.OutputTokens;
        m.Usd += cost;
        m.Calls++;
        who = string.IsNullOrWhiteSpace(who) ? "agent" : who;
        if (!m.ByWho.TryGetValue(who, out var w)) m.ByWho[who] = w = new WhoSpent();
        w.Usd += cost;
        w.Calls++;
        while (Months.Count > 24) Months.RemoveAt(0);
    }

    /// <summary>The most a call can cost: its input (estimated generously at 3 characters a token) and every output token allowed.</summary>
    public static decimal WorstCase(string model, int inputChars, int maxOutputTokens) =>
        ClaudeModels.Cost(model, inputChars / 3 + 64, maxOutputTokens);
}
