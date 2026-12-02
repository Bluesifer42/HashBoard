using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using HashBoard.Core;
using Microsoft.Win32;

namespace HashBoard.Services;

/// <summary>
/// Keeps the PC awake while work is going on, and lets it sleep normally once everything is quiet. One look a minute,
/// at sizes and times only — no file is ever opened:
///   - agents working: their session files grow;
///   - watched download folders: files in them change;
///   - someone watching Jellyfin (what the who's-watching check last heard);
///   - work that installed modules report (a job in a browser also keeps the screen on, because it stalls if the screen turns off).
/// It holds Windows' own keep-awake request (no mouse movement, no settings changed) and releases it when idle.
/// </summary>
public sealed class BusyGuardService : IDisposable
{
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    const uint Continuous = 0x80000000, SystemRequired = 0x1, DisplayRequired = 0x2;
    const int MaxFolderFiles = 5000;

    readonly AppHost _host;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly GrowthTracker _sessions = new(), _folders = new();
    readonly BusyDecider _decider = new();
    AwakeHold _applied = AwakeHold.None;
    bool _standingBy;

    public BusyGuardService(AppHost host)
    {
        _host = host;
        _timer.Tick += (_, _) => Check();
    }

    public event Action? Changed;
    public AwakeHold Hold => _applied;
    public string Reason => _decider.Reason;
    JigglerPrefs Prefs => _host.Settings.Jiggler;

    /// <summary>
    /// True while a jiggler runs: the guard then looks at nothing and holds one thing - Windows' keep-awake request with
    /// the screen on, under the jiggler, because Windows throws the jiggler's nudges away while an administrator window
    /// (Task Manager, an installer) is in front and would otherwise let the PC sleep. It never changes the jiggler.
    /// </summary>
    public bool StandingBy => _standingBy;

    const string UnderJiggler = "the jiggler is running (this holds the PC awake even when an administrator window blocks its nudges)";

    public void Start()
    {
        // The moment the jiggler starts or stops, step aside or take over again (not up to a minute later).
        _host.Jiggle.Changed += () => { if (_host.Jiggle.Snapshot().Running != _standingBy) Check(); };
        _timer.Start();
        Check();
    }

    /// <summary>One look. Runs on the UI thread, which lives as long as the app, so the keep-awake request stays held.</summary>
    public void Check()
    {
        // A running jiggler is in charge. The guard never changes, stops or overrides it; it only holds Windows' own
        // keep-awake request underneath it (even with the busy guard switched off, since this is the jiggler's safety
        // net), and takes over its own looking again once the jiggler has stopped.
        if (_host.Jiggle.Snapshot().Running)
        {
            if (!_standingBy) { _standingBy = true; Log.Write("busy guard: standing by while the jiggler runs"); Changed?.Invoke(); }
            Apply(AwakeHold.Screen, UnderJiggler);
            return;
        }
        if (_standingBy)
        {
            _standingBy = false;
            if (Prefs.BusyGuard) Log.Write("busy guard: the jiggler stopped, so it is looking again");
            Changed?.Invoke();
        }
        if (!Prefs.BusyGuard) { Apply(AwakeHold.None, ""); return; }
        var signals = new List<BusySignal>();
        try { signals.AddRange(Look()); }
        catch (Exception ex) { Log.Write("busy guard look failed: " + ex.Message); }
        Apply(_decider.Update(signals, DateTime.Now), _decider.Reason);
    }

    IEnumerable<BusySignal> Look()
    {
        // Agents working: their session files grow. Sizes only, so bulk "touches" of old files don't count.
        if (SessionRoot() is string root)
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
                foreach (var f in dir.EnumerateFiles("*.jsonl")) sizes[f.FullName] = f.Length;
            int n = _sessions.Grew(sizes).Count;
            if (n > 0) yield return new BusySignal(n == 1 ? "an agent is working" : $"{n} agents are working", false);
        }

        // Watched download folders: a file in them changed (downloaders often reserve the full size up front, so times, not sizes).
        var latest = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Prefs.BusyWatchFolders)
            if (Directory.Exists(folder)) latest[folder] = LatestChange(folder);
        foreach (var folder in _folders.Grew(latest))
            yield return new BusySignal($"files changing in {Path.GetFileName(folder.TrimEnd('\\'))}", false);

        // Someone watching Jellyfin (the PC must not sleep mid-film; the screen may turn off).
        if (JellyfinWatch.Busy(_host.Watching.Now(DateTime.Now)) is BusySignal watching) yield return watching;

        // Installed modules' own signs of work (a job in a browser asks for the screen too).
        foreach (var m in ModuleLoader.Loaded)
        {
            if (m is not IModuleBusySigns bs || !_host.Modules.IsAdded(m.Info.Id)) continue;
            List<BusySignal> signs;
            try { signs = bs.BusySigns(DateTime.Now).Select(s => new BusySignal(s.Reason, s.NeedsScreen)).ToList(); }
            catch (Exception ex) { Log.Write($"busy guard: the {m.Info.Id} module's check failed: {ex.Message}"); continue; }
            foreach (var s in signs) yield return s;
        }
    }

    static long LatestChange(string folder)
    {
        long latest = 0; int n = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            latest = Math.Max(latest, f.LastWriteTimeUtc.Ticks);
            if (++n >= MaxFolderFiles) break;
        }
        return latest;
    }

    /// <summary>Where Claude Code keeps its sessions; only folder and file names, sizes are looked at.</summary>
    static string? SessionRoot()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var root = !string.IsNullOrWhiteSpace(config) ? Path.Combine(config, "projects")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        return Directory.Exists(root) ? root : null;
    }

    /// <summary>The Downloads folder, wherever the owner moved it.</summary>
    public static string? DownloadsFolder()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string raw)
            {
                var path = Environment.ExpandEnvironmentVariables(raw);
                if (Directory.Exists(path)) return path;
            }
        }
        catch (Exception) { /* fall back below */ }
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(fallback) ? fallback : null;
    }

    void Apply(AwakeHold hold, string reason)
    {
        if (hold == _applied) return;
        SetThreadExecutionState(hold switch
        {
            AwakeHold.Screen => Continuous | SystemRequired | DisplayRequired,
            AwakeHold.System => Continuous | SystemRequired,
            _ => Continuous,
        });
        Log.Write(hold == AwakeHold.None
            ? "busy guard: let go; the PC sleeps on its normal timer"
            : $"busy guard: holding ({(hold == AwakeHold.Screen ? "PC awake, screen on" : "PC awake")}) - {reason}");
        _applied = hold;
        Changed?.Invoke();
    }

    public string Describe()
    {
        if (_standingBy) return "Busy guard: standing by while the jiggler runs, holding Windows' keep-awake request under it "
            + "(screen on), so the PC stays awake even while an administrator window blocks the nudges.";
        if (!Prefs.BusyGuard) return "Busy guard: off.";
        string reason = _decider.Reason + (_decider.WindingDown ? ", just finished; letting go in a few minutes" : "");
        return _applied switch
        {
            AwakeHold.Screen => $"Busy guard: keeping the PC awake with the screen on - {reason}.",
            AwakeHold.System => $"Busy guard: keeping the PC awake (the screen may turn off) - {reason}.",
            _ => "Busy guard: nothing running, so the PC sleeps on its normal timer.",
        };
    }

    public void Dispose()
    {
        _timer.Stop();
        SetThreadExecutionState(Continuous);
    }
}
