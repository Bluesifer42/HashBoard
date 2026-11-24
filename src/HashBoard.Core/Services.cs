using System.Text;
using System.Text.RegularExpressions;

namespace HashBoard.Core;

// The Services screen's rules, with nothing Windows-specific in them: what a service is,
// what order things start in, when a crashed one is restarted, how health and logs are read.

public sealed class ServiceDef
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    /// <summary>The command line, exactly as you would type it in a console.</summary>
    public string Command { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    /// <summary>Extra environment variables, one NAME=value per line.</summary>
    public string Environment { get; set; } = "";
    /// <summary>A web address that answers when the service is up (optional).</summary>
    public string HealthUrl { get; set; } = "";
    /// <summary>What the Open button shows in your browser (optional).</summary>
    public string OpenUrl { get; set; } = "";
    /// <summary>
    /// A page on this PC where the tool says what it is doing (see TaskFeed), shown on the phone under "Running now"
    /// while the service runs (optional).
    /// </summary>
    public string ProgressUrl { get; set; } = "";
    /// <summary>Names of services that must be started first.</summary>
    public List<string> DependsOn { get; set; } = new();
    /// <summary>Start it when HashBoard first opens after you sign in to Windows.</summary>
    public bool AutoStart { get; set; }
    public bool RestartOnCrash { get; set; } = true;
    public int MaxRestarts { get; set; } = 3;
    /// <summary>Locked: only a person at the HashBoard window can start it, and is asked first.</summary>
    public bool AskBeforeStart { get; set; }
    /// <summary>Shown before stopping or restarting, e.g. "someone may be watching a film".</summary>
    public string Caution { get; set; } = "";
    /// <summary>Run to shut it down cleanly, for things that are not simply killed (optional).</summary>
    public string StopCommand { get; set; } = "";
    public int StopTimeoutSeconds { get; set; } = 10;
    /// <summary>The module this service belongs to ("" = HashBoard itself). Removing the module puts it away.</summary>
    public string Module { get; set; } = "";
    /// <summary>
    /// Its page is reachable from the owner's devices over HTTPS on the tailnet (tailscale serve on the same port,
    /// never Funnel). The service itself listens on 127.0.0.1 only; Tailscale is the front door.
    /// </summary>
    public bool TailnetHttps { get; set; }
}

public enum ServiceState { Stopped, Starting, Running, Unhealthy, Stopping, Restarting, Crashed, Finished }

public static class ServiceRules
{
    public static bool IsUp(ServiceState s) => s is ServiceState.Starting or ServiceState.Running or ServiceState.Unhealthy;

    /// <summary>Reads NAME=value lines. Blank lines and lines starting with # are skipped.</summary>
    public static Dictionary<string, string> ParseEnv(string? text, out string? error)
    {
        error = null;
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            n++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) { error ??= $"Line {n} of the environment box isn't NAME=value: \"{line}\""; continue; }
            env[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return env;
    }

    /// <summary>The port it listens on, taken from its web addresses (0 if none given).</summary>
    public static int Port(ServiceDef d)
    {
        foreach (var url in new[] { d.HealthUrl, d.OpenUrl })
            if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https") return u.Port;
        return 0;
    }

    /// <summary>A Tailscale address (100.64.0.0/10, or fd7a:115c:a1e0::/48): where tailscale serve listens.</summary>
    public static bool IsTailscaleAddress(System.Net.IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        var b = a.GetAddressBytes();
        if (b.Length == 4) return b[0] == 100 && (b[1] & 0xC0) == 64;
        return b.Length == 16 && b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
    }

    /// <summary>
    /// Whether something else already listens on the service's port. For a service with HTTPS on the tailnet,
    /// Tailscale's own listener on the tailnet addresses is its front door, not a clash.
    /// </summary>
    public static bool PortTaken(ServiceDef d, int port, IEnumerable<System.Net.IPEndPoint> listeners) =>
        listeners.Any(e => e.Port == port && !(d.TailnetHttps && IsTailscaleAddress(e.Address)));

    public static ServiceDef? Find(IEnumerable<ServiceDef> all, string name) =>
        all.FirstOrDefault(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Everything that has to be started for <paramref name="target"/>, dependencies first, target last.</summary>
    public static List<ServiceDef> StartOrder(IReadOnlyCollection<ServiceDef> all, ServiceDef target, out string? error)
    {
        var order = new List<ServiceDef>();
        var visiting = new HashSet<Guid>();
        string? problem = null;

        void Visit(ServiceDef d)
        {
            if (problem != null || order.Contains(d)) return;
            if (!visiting.Add(d.Id)) { problem = $"\"{d.Name}\" ends up depending on itself."; return; }
            foreach (var depName in d.DependsOn)
            {
                var dep = Find(all, depName);
                if (dep == null) { problem = $"\"{d.Name}\" needs \"{depName}\" started first, but there is no service with that name."; return; }
                Visit(dep);
                if (problem != null) return;
            }
            visiting.Remove(d.Id);
            order.Add(d);
        }

        Visit(target);
        error = problem;
        return order;
    }

    /// <summary>Null when the definition is fine, otherwise what to fix.</summary>
    public static string? Validate(ServiceDef d, IReadOnlyCollection<ServiceDef> all)
    {
        if (string.IsNullOrWhiteSpace(d.Name)) return "Give the service a name.";
        if (all.Any(o => o.Id != d.Id && o.Name.Equals(d.Name.Trim(), StringComparison.OrdinalIgnoreCase))) return $"There is already a service called \"{d.Name.Trim()}\".";
        if (string.IsNullOrWhiteSpace(d.Command)) return "Enter the command that starts it.";
        ParseEnv(d.Environment, out var envError);
        if (envError != null) return envError;
        foreach (var (label, url) in new[] { ("health check", d.HealthUrl), ("Open", d.OpenUrl) })
            if (!string.IsNullOrWhiteSpace(url) && !(Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
                return $"The {label} address should look like http://localhost:3000/ (got \"{url.Trim()}\").";
        if (d.MaxRestarts is < 0 or > 50) return "\"Restart at most\" should be between 0 and 50.";
        if (d.StopTimeoutSeconds is < 1 or > 600) return "\"Wait when stopping\" should be between 1 and 600 seconds.";
        var others = all.Where(o => o.Id != d.Id).Append(d).ToList();
        StartOrder(others, d, out var orderError);
        return orderError;
    }

    public static string StateText(ServiceState s) => s switch
    {
        ServiceState.Starting => "Starting",
        ServiceState.Running => "Running",
        ServiceState.Unhealthy => "Not answering",
        ServiceState.Stopping => "Stopping",
        ServiceState.Restarting => "Restarting",
        ServiceState.Crashed => "Crashed",
        ServiceState.Finished => "Finished",
        _ => "Stopped",
    };

    public static string Uptime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalMinutes < 1) return "under a minute";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes} min";
        if (t.TotalDays < 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        return $"{(int)t.TotalDays} d {t.Hours} h";
    }
}

/// <summary>
/// Crash restarts: at most N within ten minutes, waiting a little longer each time. After that it is
/// left stopped and you are told - a service that keeps dying is not restarted forever.
/// </summary>
public sealed class RestartTracker
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    readonly List<DateTime> _attempts = new();

    public int Recent(DateTime now)
    {
        _attempts.RemoveAll(t => now - t > Window);
        return _attempts.Count;
    }

    /// <summary>True (with how long to wait) if another restart is allowed; records the attempt.</summary>
    public bool TryRestart(DateTime now, int max, out TimeSpan delay, out int attempt)
    {
        attempt = Recent(now) + 1;
        delay = TimeSpan.FromSeconds(5 * attempt);
        if (attempt > max) return false;
        _attempts.Add(now);
        return true;
    }

    public void Reset() => _attempts.Clear();
}

/// <summary>Turns a run of health-check answers into Starting / Running / Not answering. It only reports - it never restarts anything.</summary>
public sealed class HealthTracker
{
    public static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(90);
    const int FailsBeforeUnhealthy = 3;

    public bool EverOk { get; private set; }
    public int Fails { get; private set; }

    public void Apply(bool ok)
    {
        if (ok) { EverOk = true; Fails = 0; }
        else Fails++;
    }

    public ServiceState State(DateTime now, DateTime startedAt)
    {
        if (EverOk) return Fails >= FailsBeforeUnhealthy ? ServiceState.Unhealthy : ServiceState.Running;
        return now - startedAt < StartGrace ? ServiceState.Starting : ServiceState.Unhealthy;
    }

    public void Reset() { EverOk = false; Fails = 0; }
}

/// <summary>The last few thousand lines of a service's output, cleaned of colour codes, searchable.</summary>
public sealed class LogBuffer
{
    static readonly Regex Ansi = new(@"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])", RegexOptions.Compiled);

    readonly int _capacity;
    readonly List<string> _lines = new();
    readonly StringBuilder _partial = new();

    public LogBuffer(int capacity = 5000) => _capacity = capacity;

    /// <summary>Goes up whenever the contents change.</summary>
    public int Version { get; private set; }
    public IReadOnlyList<string> Lines => _lines;

    public void Append(string chunk)
    {
        if (chunk.Length == 0) return;
        _partial.Append(chunk);
        var text = _partial.ToString();
        int start = 0, nl;
        while ((nl = text.IndexOf('\n', start)) >= 0)
        {
            Add(text[start..nl]);
            start = nl + 1;
        }
        _partial.Clear();
        _partial.Append(text, start, text.Length - start);
        if (_partial.Length > 8192) { Add(_partial.ToString()); _partial.Clear(); }   // a very long line with no end
        Version++;
    }

    public void AddLine(string line) { Add(line); Version++; }

    void Add(string raw)
    {
        var line = Ansi.Replace(raw.TrimEnd('\r'), "");
        int cr = line.LastIndexOf('\r');            // progress bars redraw a line with \r: keep the final version
        if (cr >= 0) line = line[(cr + 1)..];
        _lines.Add(line);
        if (_lines.Count > _capacity) _lines.RemoveRange(0, _lines.Count - _capacity);
    }

    public void Clear() { _lines.Clear(); _partial.Clear(); Version++; }

    public List<string> Filter(string? query, int max)
    {
        IEnumerable<string> src = _lines;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            src = src.Where(l => l.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        var list = src.ToList();
        return list.Count > max ? list.GetRange(list.Count - max, max) : list;
    }
}
