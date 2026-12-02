using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HashBoard.Core;

// The jiggler, ported from the standalone Wiggler Jiggler (WigglerJiggler.ps1):
// nudge the mouse so Windows never sees the machine as idle, and get out of the
// way the moment a real person touches the mouse or keyboard.

public static class DurationParser
{
    /// <summary>Accepts 30m, 1h30m, 90s, 2h, 1d, 1:30:00, 1:30 (h:m) and a bare number (minutes).</summary>
    public static bool TryParse(string? text, out TimeSpan span)
    {
        span = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().ToLowerInvariant();
        if (s.Contains(':'))
        {
            var parts = s.Split(':');
            if (parts.Length is not (2 or 3)) return false;
            var n = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return false;
            span = parts.Length == 3 ? new TimeSpan(n[0], n[1], n[2]) : new TimeSpan(n[0], n[1], 0);
            return span > TimeSpan.Zero;
        }
        if (double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var minutes))
        {
            span = TimeSpan.FromMinutes(minutes);
            return span > TimeSpan.Zero;
        }
        var m = Regex.Match(s, @"^(?:(\d+)d)?(?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?$");
        if (!m.Success) return false;
        int G(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        span = new TimeSpan(G(1), G(2), G(3), G(4));
        return span > TimeSpan.Zero;
    }

    /// <summary>07:59:12</summary>
    public static string Clock(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return $"{(int)Math.Floor(t.TotalHours):D2}:{t.Minutes:D2}:{t.Seconds:D2}";
    }

    /// <summary>11h02m, 5m, 40s</summary>
    public static string Short(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalHours >= 1) return t.Minutes == 0 ? $"{(int)Math.Floor(t.TotalHours)}h" : $"{(int)Math.Floor(t.TotalHours)}h{t.Minutes:D2}m";
        return t.TotalMinutes >= 1 ? $"{t.Minutes}m" : $"{t.Seconds}s";
    }
}

public static class UntilParser
{
    /// <summary>A 24-hour HH:mm. If that time has already passed today it means tomorrow.</summary>
    public static bool TryParse(string? text, DateTime now, out DateTime at)
    {
        at = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!TimeSpan.TryParseExact(text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var tod)) return false;
        if (tod >= TimeSpan.FromDays(1)) return false;
        at = now.Date + tod;
        if (at <= now) at = at.AddDays(1);
        return true;
    }
}

public interface IMouse
{
    void Move(int dx, int dy);
    /// <summary>
    /// What stopped the last nudge from landing, or null when it landed. Windows silently throws away an ordinary
    /// program's mouse moves while an administrator window (Task Manager, Resource Monitor, an installer) is in front.
    /// </summary>
    string? Blocker => null;
}

/// <summary>Watches for REAL mouse/keyboard input (not the jiggler's own nudges).</summary>
public interface IInputWatch
{
    void Start();
    void Stop();
    void Reset();
    bool RealInputDetected { get; }
    /// <summary>Re-arms the watcher if Windows dropped it; true when it had to.</summary>
    bool CheckHealth();
    int Rearms { get; }
}

public enum ManagedBy { User, Agent }

public sealed class JiggleOptions
{
    public DateTime StopAt { get; set; }
    public int IntervalSeconds { get; set; } = 30;
    public bool Visible { get; set; }
    public bool AutoStop { get; set; } = true;
    public ManagedBy ManagedBy { get; set; } = ManagedBy.User;
    /// <summary>Real input is ignored for this long after starting, so the click that started it doesn't stop it.</summary>
    public double GraceSeconds { get; set; } = 1.5;
    /// <summary>Full-screen terminal overlay while it runs. Real input always ends it, so the screen is never stuck.</summary>
    public bool NightMode { get; set; }
    /// <summary>True when real mouse/keyboard input should stop the jiggler.</summary>
    public bool WatchInput => AutoStop || NightMode;
}

public sealed record JiggleSnapshot(
    bool Running, DateTime StopAt, int IntervalSeconds, bool Visible, bool AutoStop, ManagedBy ManagedBy,
    int WiggleCount, DateTime? LastWiggleAt, string StopReason, DateTime StateSince, int HookRearms, bool Armed, bool NightMode,
    int BlockedNudges = 0, string? BlockedBy = null);

/// <summary>The jiggle loop. Driven by Tick(now) about four times a second; holds no timers of its own.</summary>
public sealed class JiggleController
{
    const int VisibleHop = 25;
    static readonly TimeSpan ReturnAfter = TimeSpan.FromMilliseconds(160);

    readonly object _gate = new();
    readonly IMouse _mouse;
    readonly IInputWatch _watch;
    JiggleOptions _o = new();
    bool _running, _armed;
    DateTime _nextWiggle, _monitorAt, _stateSince = DateTime.Now;
    DateTime? _returnAt, _lastWiggle;
    int _count, _blocked;
    string? _blockedBy;
    string _reason = "not started yet";

    public JiggleController(IMouse mouse, IInputWatch watch) { _mouse = mouse; _watch = watch; }

    /// <summary>Raised on whichever thread caused the change.</summary>
    public event Action? Changed;

    public bool Running { get { lock (_gate) return _running; } }

    public void Start(JiggleOptions options, DateTime now)
    {
        lock (_gate)
        {
            if (_running) StopCore("restarted", now);
            _o = options;
            _o.IntervalSeconds = Math.Max(1, options.IntervalSeconds);
            _count = 0; _blocked = 0; _blockedBy = null; _lastWiggle = null; _returnAt = null; _armed = false;
            _watch.Reset();
            if (_o.WatchInput) { _watch.Start(); _monitorAt = now.AddSeconds(Math.Max(0, _o.GraceSeconds)); }
            else _monitorAt = DateTime.MaxValue;
            _running = true; _stateSince = now; _reason = "";
            Wiggle(now);
            _nextWiggle = now.AddSeconds(_o.IntervalSeconds);
        }
        Changed?.Invoke();
    }

    public void Stop(string reason, DateTime now)
    {
        bool was;
        lock (_gate) { was = _running; if (was) StopCore(reason, now); }
        if (was) Changed?.Invoke();
    }

    /// <summary>
    /// Switches night mode on or off while it runs, without restarting the run: the end time, interval and nudge count
    /// stay. Watching for real input starts or stops only if that changes (night mode always watches). Returns false
    /// when it isn't running.
    /// </summary>
    public bool SetNightMode(bool on, DateTime now)
    {
        lock (_gate)
        {
            if (!_running) return false;
            if (_o.NightMode == on) return true;
            bool watched = _o.WatchInput;
            _o.NightMode = on;
            if (!watched && _o.WatchInput)
            {
                _watch.Reset(); _watch.Start();
                _armed = false; _monitorAt = now.AddSeconds(Math.Max(1.5, _o.GraceSeconds));
            }
            else if (watched && !_o.WatchInput)
            {
                _watch.Stop();
                _armed = false; _monitorAt = DateTime.MaxValue;
            }
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Moves the end time of a running jiggler without restarting it (the phone's "keep it going until..."). Returns
    /// false when it isn't running or the new time has already passed.
    /// </summary>
    public bool SetStopAt(DateTime stopAt, DateTime now)
    {
        lock (_gate)
        {
            if (!_running || stopAt <= now) return false;
            _o.StopAt = stopAt;
        }
        Changed?.Invoke();
        return true;
    }

    public void Tick(DateTime now)
    {
        bool changed = false;
        lock (_gate)
        {
            if (!_running) return;
            if (_o.WatchInput)
            {
                _watch.CheckHealth();
                if (!_armed)
                {
                    // Grace period over: forget whatever moved while it was starting, then watch for real.
                    if (now >= _monitorAt) { _watch.Reset(); _armed = true; changed = true; }
                }
                else if (_watch.RealInputDetected)
                {
                    StopCore("stopped by real user input", now);
                    changed = true;
                }
            }
            if (_running && now >= _o.StopAt) { StopCore("finished (timer ran out)", now); changed = true; }
            if (_running)
            {
                if (_returnAt is DateTime back && now >= back) { _mouse.Move(-VisibleHop, 0); _returnAt = null; }
                if (now >= _nextWiggle)
                {
                    Wiggle(now);
                    _nextWiggle = now.AddSeconds(_o.IntervalSeconds);
                    changed = true;
                }
            }
        }
        if (changed) Changed?.Invoke();
    }

    public JiggleSnapshot Snapshot()
    {
        lock (_gate)
            return new JiggleSnapshot(_running, _o.StopAt, _o.IntervalSeconds, _o.Visible, _o.AutoStop, _o.ManagedBy,
                _count, _lastWiggle, _reason, _stateSince, _watch.Rearms, _armed, _running && _o.NightMode,
                _blocked, _running ? _blockedBy : null);
    }

    void Wiggle(DateTime now)
    {
        if (_o.Visible)
        {
            // Hop out now, come back a moment later so the eye actually sees it.
            if (_returnAt != null) _mouse.Move(-VisibleHop, 0);
            _mouse.Move(VisibleHop, 0);
            _returnAt = now + ReturnAfter;
        }
        else
        {
            _mouse.Move(1, 0);
            _mouse.Move(-1, 0);
        }
        _blockedBy = _mouse.Blocker;
        if (_blockedBy != null) _blocked++;
        _count++;
        _lastWiggle = now;
    }

    void StopCore(string reason, DateTime now)
    {
        if (_returnAt != null) { _mouse.Move(-VisibleHop, 0); _returnAt = null; }
        _watch.Stop();
        _running = false; _armed = false;
        _reason = reason; _stateSince = now;
    }
}

public sealed class AgentEntry
{
    public string Id { get; set; } = "";
    public string Project { get; set; } = "";
    public int Pid { get; set; }
    public DateTime AttachedAt { get; set; }
}

/// <summary>Which agent sessions have asked for the machine to stay awake. The jiggler stops when the last one leaves.</summary>
public sealed class AgentRegistry
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(18);

    public List<AgentEntry> Agents { get; set; } = new();

    public static string Clean(string? text, int max = 64)
    {
        var sb = new StringBuilder();
        foreach (char c in (text ?? "").Trim())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or '-' or '.' ? c : '_');
        var s = sb.ToString().Trim();
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>True when this id was not attached before.</summary>
    public bool Attach(string id, string project, int pid, DateTime now)
    {
        var e = Agents.FirstOrDefault(a => a.Id == id);
        bool isNew = e == null;
        if (e == null) { e = new AgentEntry { Id = id }; Agents.Add(e); }
        e.Project = project; e.Pid = pid; e.AttachedAt = now;
        return isNew;
    }

    public bool Detach(string id) => Agents.RemoveAll(a => a.Id == id) > 0;

    /// <summary>Drop sessions whose owning process has gone, or that are older than 18 hours.</summary>
    public int Prune(Func<int, bool> pidAlive, DateTime now) =>
        Agents.RemoveAll(a => now - a.AttachedAt > Ttl || (a.Pid > 0 && !pidAlive(a.Pid)));
}

public sealed record AgentStart(TimeSpan? Duration, int? IntervalSeconds, bool? Visible, bool? AutoStop, bool? NightMode = null);

/// <summary>Attach / detach / status for agents - the same contract the old WigglerJiggler.exe CLI gave them.</summary>
public sealed class JiggleCoordinator
{
    public static readonly TimeSpan AgentCap = TimeSpan.FromHours(12);
    public const int AgentInterval = 10;

    public JiggleController Controller { get; }
    public AgentRegistry Registry { get; }

    public JiggleCoordinator(JiggleController controller, AgentRegistry registry)
    {
        Controller = controller;
        Registry = registry;
    }

    public string Attach(string id, string project, int pid, AgentStart start, DateTime now)
    {
        id = AgentRegistry.Clean(id);
        if (id.Length == 0) return "No session id. Pass --id <name> (or run inside a Claude session).";
        project = AgentRegistry.Clean(project, 48);
        bool isNew = Registry.Attach(id, project, pid, now);
        int k = Registry.Agents.Count;
        if (Controller.Running)
            return isNew ? $"Attached {id} ({k} agent(s) attached)."
                         : $"Already attached as {id} (jiggling, {k} agent(s) attached).";
        Controller.Start(new JiggleOptions
        {
            StopAt = now + (start.Duration ?? AgentCap),
            IntervalSeconds = start.IntervalSeconds ?? AgentInterval,
            Visible = start.Visible ?? false,
            AutoStop = start.AutoStop ?? true,
            NightMode = start.NightMode ?? false,
            ManagedBy = ManagedBy.Agent,
        }, now);
        return $"Started. Attached {id} ({k} agent(s) attached). Detach with: hb jiggle detach";
    }

    public string Detach(string id, DateTime now)
    {
        id = AgentRegistry.Clean(id);
        if (!Registry.Detach(id)) return $"Not attached as {id}. Nothing to do.";
        int k = Registry.Agents.Count;
        if (k > 0) return $"Detached {id}. {k} agent(s) still attached.";
        var s = Controller.Snapshot();
        if (!s.Running) return $"Detached {id}. Jiggler not running.";
        if (s.ManagedBy != ManagedBy.Agent) return $"Detached {id}. Jiggler running (user-managed) - left alone.";
        Controller.Stop("last agent detached", now);
        return $"Detached {id}. Last agent out - jiggler stopped.";
    }

    public string Status(DateTime now)
    {
        var s = Controller.Snapshot();
        var sb = new StringBuilder();
        if (s.Running)
        {
            sb.Append($"JIGGLING until {s.StopAt:HH:mm} ({DurationParser.Short(s.StopAt - now)} left)");
            sb.Append($" | every {s.IntervalSeconds}s, {(s.Visible ? "visible" : "invisible")}{(s.NightMode ? ", night mode" : "")}, auto-stop {(s.AutoStop || s.NightMode ? "on" : "off")}");
            sb.Append($" | {s.WiggleCount} wiggles");
            if (s.LastWiggleAt is DateTime w) sb.Append($", last {w:HH:mm:ss}");
            sb.Append($" | {(s.ManagedBy == ManagedBy.Agent ? "agent-managed" : "user-managed")}");
            if ((s.AutoStop || s.NightMode) && !s.Armed) sb.Append(" | not yet watching for input");
            if (s.HookRearms > 0) sb.Append($" | input watcher re-armed {s.HookRearms}x");
            if (s.BlockedBy != null) sb.Append($" | nudges blocked: {s.BlockedBy} is in front and runs as administrator (Windows' keep-awake request holds the PC awake meanwhile)");
            else if (s.BlockedNudges > 0) sb.Append($" | {s.BlockedNudges} nudge(s) blocked by an administrator window earlier");
        }
        else
        {
            sb.Append($"IDLE - {s.StopReason}");
            if (s.StopReason != "not started yet") sb.Append($" at {s.StateSince:HH:mm:ss}");
            sb.Append(". NOT keeping the machine awake.");
        }
        sb.AppendLine();
        int k = Registry.Agents.Count;
        if (k == 0) sb.Append("0 agents attached.");
        else
        {
            sb.Append($"{k} agent(s) attached{(s.Running ? "" : " (waiting for a human or agent to restart)")}:");
            foreach (var a in Registry.Agents.OrderBy(a => a.AttachedAt))
                sb.AppendLine().Append($"  {a.Project,-24} {Trunc(a.Id, 28),-28} pid {a.Pid,-7} attached {a.AttachedAt:HH:mm}");
        }
        return sb.ToString();
    }

    static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "~";
}
