using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Native;
using Microsoft.Win32;

namespace HashBoard.Services;

public static class Log
{
    static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var path = AppPaths.File("hashboard.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                    File.Move(path, AppPaths.File("hashboard.old.log"), true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never take the app down */ }
    }
}

public sealed class NoteLog
{
    public DateTime SeenAt { get; set; }
    public List<Note> Notes { get; set; } = new();
}

/// <summary>Everything HashBoard has told you: kept in a list on the Home screen and, when asked, shown as a Windows notification.</summary>
public sealed class Notifier
{
    const int Keep = 200;
    readonly string _path = AppPaths.File("notifications.json");
    readonly NoteLog _log;

    public Notifier() => _log = JsonFile.Load<NoteLog>(_path);

    public event Action? Changed;
    /// <summary>Hooked up by the tray icon to raise a Windows notification.</summary>
    public Action<string, string>? Toast;

    public IReadOnlyList<Note> Notes => _log.Notes;
    public int Unread => _log.Notes.Count(n => n.At > _log.SeenAt);

    public void Add(string kind, string title, string body = "", bool toast = true)
    {
        _log.Notes.Insert(0, new Note { At = DateTime.Now, Kind = kind, Title = title, Body = body });
        if (_log.Notes.Count > Keep) _log.Notes.RemoveRange(Keep, _log.Notes.Count - Keep);
        Save();
        if (toast) { try { Toast?.Invoke(title, body); } catch (Exception ex) { Log.Write("toast failed: " + ex.Message); } }
        Changed?.Invoke();
    }

    public void MarkSeen()
    {
        if (Unread == 0) return;
        _log.SeenAt = DateTime.Now;
        Save();
        Changed?.Invoke();
    }

    public void Clear()
    {
        _log.Notes.Clear();
        Save();
        Changed?.Invoke();
    }

    void Save() { try { JsonFile.Save(_path, _log); } catch (Exception ex) { Log.Write("notifications save failed: " + ex.Message); } }
}

/// <summary>The jiggler: owns the real mouse + input hooks and ticks the loop four times a second, off the UI thread.</summary>
public sealed class JiggleService : IDisposable
{
    readonly string _path = AppPaths.File("jiggle-agents.json");
    readonly string _runPath = AppPaths.File("jiggler-run.json");
    bool _closing;      // set while HashBoard is closing: the run is paused, not ended
    readonly InputHooks _hooks = new();
    readonly JiggleController _controller;
    readonly Timer _timer;
    readonly Dispatcher _ui;
    int _busy;

    public JiggleCoordinator Coordinator { get; }

    /// <summary>Raised on the UI thread.</summary>
    public event Action? Changed;
    /// <summary>Raised on the UI thread when it stops, with the reason.</summary>
    public event Action<string>? Stopped;

    public JiggleService(Dispatcher ui)
    {
        _ui = ui;
        _controller = new JiggleController(new MouseMover(_hooks), _hooks);
        Coordinator = new JiggleCoordinator(_controller, JsonFile.Load<AgentRegistry>(_path));
        bool wasRunning = false;
        string? blockedBy = null;
        _controller.Changed += () => _ui.BeginInvoke(() =>
        {
            var s = _controller.Snapshot();
            // Say once when nudges start and stop being blocked by an administrator window, not on every nudge.
            if (s.BlockedBy != blockedBy)
            {
                if (s.BlockedBy != null)
                    Log.Write($"jiggler: nudges blocked - {s.BlockedBy} is in front and runs as administrator; Windows' keep-awake request holds the PC awake meanwhile");
                else if (s.Running) Log.Write("jiggler: nudges landing again");
                blockedBy = s.BlockedBy;
            }
            // A run that ends by itself, or is stopped by hand or by input, is forgotten. One paused by a close is kept.
            if (wasRunning && !s.Running && !_closing) { ForgetRunState(); Stopped?.Invoke(s.StopReason); }
            wasRunning = s.Running;
            Changed?.Invoke();
        });
        _timer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref _busy, 1) != 0) return;
            try { _controller.Tick(DateTime.Now); }
            catch (Exception ex) { Log.Write("jiggle tick failed: " + ex); }
            finally { Volatile.Write(ref _busy, 0); }
        }, null, 250, 250);
    }

    public JiggleSnapshot Snapshot() => _controller.Snapshot();
    public IReadOnlyList<AgentEntry> Agents => Coordinator.Registry.Agents;

    public void StartUser(DateTime stopAt, int intervalSeconds, bool visible, bool autoStop, double graceSeconds = 5, bool nightMode = false)
    {
        StartController(stopAt, intervalSeconds, visible, autoStop, graceSeconds, nightMode);
        SaveRunState(new JigglerRun { StopAt = stopAt, IntervalSeconds = intervalSeconds, Visible = visible, AutoStop = autoStop, NightMode = nightMode });
    }

    void StartController(DateTime stopAt, int intervalSeconds, bool visible, bool autoStop, double graceSeconds, bool nightMode) =>
        _controller.Start(new JiggleOptions
        {
            StopAt = stopAt, IntervalSeconds = intervalSeconds, Visible = visible, AutoStop = autoStop,
            ManagedBy = ManagedBy.User, GraceSeconds = graceSeconds, NightMode = nightMode,
        }, DateTime.Now);

    /// <summary>Start with the settings last used on the Jiggler screen (the Home and tray buttons).</summary>
    public void StartWithPrefs(JigglerPrefs p, double graceSeconds = 5)
    {
        var now = DateTime.Now;
        DateTime stopAt = p.UntilMode && UntilParser.TryParse(p.Until, now, out var at)
            ? at : now + new TimeSpan(Math.Max(0, p.Hours), Math.Max(0, p.Minutes), 0);
        if (stopAt <= now) stopAt = now.AddHours(12);
        StartUser(stopAt, p.IntervalSeconds, p.Visible, p.AutoStop, graceSeconds, p.NightMode);
    }

    public void Stop(string reason) => _controller.Stop(reason, DateTime.Now);

    /// <summary>
    /// Night mode on or off while it runs (for agents and the phone: at the PC, real input stops it anyway).
    /// The saved run is updated so a restart keeps the new mode.
    /// </summary>
    public bool SetNightMode(bool on)
    {
        if (!_controller.SetNightMode(on, DateTime.Now)) return false;
        var run = JsonFile.Load<JigglerRun>(_runPath);
        if (run.StopAt > DateTime.Now) { run.NightMode = on; SaveRunState(run); }
        return true;
    }

    /// <summary>A new end time for the running jiggler, without restarting it. The saved run follows.</summary>
    public bool SetStopAt(DateTime stopAt)
    {
        if (!_controller.SetStopAt(stopAt, DateTime.Now)) return false;
        var run = JsonFile.Load<JigglerRun>(_runPath);
        if (run.StopAt > DateTime.Now) { run.StopAt = stopAt; SaveRunState(run); }
        return true;
    }

    /// <summary>Starts again the run the owner started, if its end time has not passed. Called at start-up.</summary>
    public JigglerRun? ResumeIfDue()
    {
        var run = JsonFile.Load<JigglerRun>(_runPath);
        if (run.StopAt <= DateTime.Now) { ForgetRunState(); return null; }
        StartUser(run.StopAt, run.IntervalSeconds, run.Visible, run.AutoStop, 5, run.NightMode);
        return run;
    }

    /// <summary>Forget the saved run: it was stopped, it ended, or HashBoard was quit on purpose.</summary>
    public void ForgetRunState()
    {
        try { if (File.Exists(_runPath)) File.Delete(_runPath); }
        catch (IOException ex) { Log.Write("could not forget the jiggler run: " + ex.Message); }
    }

    void SaveRunState(JigglerRun run)
    {
        try { JsonFile.Save(_runPath, run); }
        catch (Exception ex) { Log.Write("jiggler run save failed: " + ex.Message); }
    }

    public string Attach(string id, string project, AgentStart start)
    {
        var msg = Coordinator.Attach(id, project, 0, start, DateTime.Now);
        SaveAgents();
        return msg;
    }

    public string Detach(string id)
    {
        var msg = Coordinator.Detach(id, DateTime.Now);
        SaveAgents();
        return msg;
    }

    /// <summary>The X on an agent row: forget that one session, leave the jiggler and everyone else alone.</summary>
    public void Forget(string id)
    {
        if (Coordinator.Registry.Detach(id)) SaveAgents();
    }

    public string Reset()
    {
        Coordinator.Registry.Agents.Clear();
        _controller.Stop("reset", DateTime.Now);
        SaveAgents();
        return "Jiggler stopped. Agent list cleared.";
    }

    /// <summary>Drop sessions that are long gone. Call from the UI thread now and then.</summary>
    public void Prune()
    {
        int n = Coordinator.Registry.Prune(pid => { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }, DateTime.Now);
        if (n > 0) SaveAgents();
    }

    void SaveAgents()
    {
        try { JsonFile.Save(_path, Coordinator.Registry); } catch (Exception ex) { Log.Write("agent list save failed: " + ex.Message); }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _timer.Dispose();
        bool wasRunning = Snapshot().Running;
        _closing = true;    // a close pauses the run: it is kept, so the next start carries on until its end time
        _controller.Stop("HashBoard closed", DateTime.Now);
        if (wasRunning) Log.Write("jiggler paused: HashBoard is closing. It carries on when HashBoard opens again, until its end time.");
        _hooks.Stop();
    }
}

/// <summary>Runs the schedule and the key reminders. Everything here happens on the UI thread.</summary>
public sealed class SchedulerService
{
    readonly string _schedulePath = AppPaths.File("schedule.json");
    readonly string _keysPath = AppPaths.File("keys.json");
    readonly AppHost _host;
    readonly DispatcherTimer _timer;

    public Scheduler Schedule { get; }
    public List<KeyRecord> Keys { get; }
    public event Action? Changed;

    public SchedulerService(AppHost host)
    {
        _host = host;
        Schedule = new Scheduler { Items = JsonFile.Load<List<ScheduleItem>>(_schedulePath) };
        Keys = JsonFile.Load<List<KeyRecord>>(_keysPath);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (_, _) => Tick();
    }

    public void Start() { Tick(); _timer.Start(); }
    public void Stop() => _timer.Stop();

    public void Tick()
    {
        try
        {
            var now = DateTime.Now;
            var fired = Schedule.Tick(now);
            foreach (var f in fired) Run(f);
            if (fired.Count > 0) SaveSchedule();
            CheckKeys(now);
        }
        catch (Exception ex) { Log.Write("scheduler tick failed: " + ex); }
    }

    void Run(Fired f)
    {
        var it = f.Item;
        string late = f.Late ? $" (was due {f.DueAt:ddd d MMM HH:mm}, while HashBoard was closed)" : "";
        switch (it.Action)
        {
            case ActionKind.JigglerStart:
                var span = DurationParser.TryParse(it.ActionArg, out var d) ? d : TimeSpan.FromHours(8);
                var p = _host.Settings.Jiggler;
                _host.Jiggle.StartUser(DateTime.Now + span, p.IntervalSeconds, p.Visible, p.AutoStop, 1.5, p.NightMode);
                _host.Notifier.Add("jiggler", $"Jiggler started by schedule: {it.Title}", $"Runs for {DurationParser.Short(span)}.{late}", toast: false);
                break;
            case ActionKind.JigglerStop:
                _host.Jiggle.Stop("stopped by schedule");
                _host.Notifier.Add("jiggler", $"Jiggler stopped by schedule: {it.Title}", late.Trim(), toast: false);
                break;
            default:
                _host.Notifier.Add("schedule", it.Title, (it.Notes + late).Trim());
                break;
        }
    }

    void CheckKeys(DateTime now)
    {
        if (now.Hour < Math.Clamp(_host.Settings.KeyReminderHour, 0, 23)) return;
        bool any = false;
        foreach (var k in Keys)
        {
            if (!KeyMath.ShouldRemind(k, now)) continue;
            k.LastRemindStage = KeyMath.RemindStage(k, now);
            any = true;
            string used = string.IsNullOrWhiteSpace(k.UsedIn) ? "" : $" Used in: {k.UsedIn}.";
            _host.Notifier.Add("key", $"{k.Name} key: {KeyMath.DueText(k, now)}",
                $"Rotate it, then press \"Rotated today\" in HashBoard.{used}");
        }
        if (any) SaveKeys();
    }

    public void SaveSchedule()
    {
        try { JsonFile.Save(_schedulePath, Schedule.Items); } catch (Exception ex) { Log.Write("schedule save failed: " + ex.Message); }
        Changed?.Invoke();
    }

    public void SaveKeys()
    {
        try { JsonFile.Save(_keysPath, Keys); } catch (Exception ex) { Log.Write("keys save failed: " + ex.Message); }
        Changed?.Invoke();
    }
}

/// <summary>"Start with Windows" - a per-user entry that you switch on or off yourself in Settings.</summary>
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "HashBoard";

    public static bool Enabled
    {
        get
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(Name) is string; }
            catch { return false; }
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\" --tray");
        else k.DeleteValue(Name, throwOnMissingValue: false);
    }
}

/// <summary>
/// HashBoard in the Start menu: a per-user shortcut, so Windows search finds it, and so do tools that look an app up by its
/// Start menu name (such as an agent asking to control the screen). On by default; the switch is in Settings.
/// </summary>
public static class StartMenu
{
    /// <summary>The screen check points this at a throwaway folder, so it never touches the real Start menu.</summary>
    public static string? FolderOverride { get; set; }
    public static string Folder => FolderOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public static string ShortcutPath => Path.Combine(Folder, "HashBoard.lnk");

    public static bool Present => File.Exists(ShortcutPath);

    public static void Set(bool on)
    {
        if (on) Native.ShellLink.Write(ShortcutPath, Environment.ProcessPath!, "HashBoard: what's running, what needs you, and each project's agents");
        else if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
    }

    /// <summary>
    /// At start: while the setting is on, puts the shortcut back if it is missing or opens a program that is no longer
    /// there (HashBoard moved). One that opens another HashBoard that still exists is left alone.
    /// </summary>
    public static void KeepCurrent(bool wanted)
    {
        if (!wanted) return;
        string? target = Native.ShellLink.Target(ShortcutPath);
        if (target != null && File.Exists(target)) return;
        Set(true);
        Log.Write(target == null ? "start menu: shortcut added" : "start menu: shortcut pointed at a missing program; renewed");
    }
}

/// <summary>Listens for the "hb" command. Each request is answered on the UI thread by the handler it is given.</summary>
public sealed class PipeServer : IDisposable
{
    readonly Func<IpcRequest, Task<IpcResponse>> _handle;
    readonly CancellationTokenSource _cts = new();

    public PipeServer(Func<IpcRequest, Task<IpcResponse>> handle) => _handle = handle;

    public void Start() => Task.Run(Loop);

    async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(AppPaths.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex) { Log.Write("pipe create failed: " + ex.Message); await Task.Delay(2000); continue; }
            try { await pipe.WaitForConnectionAsync(_cts.Token); }
            catch { pipe.Dispose(); break; }
            _ = Task.Run(() => Serve(pipe));
        }
    }

    void Serve(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                var utf8 = new UTF8Encoding(false);
                using var reader = new StreamReader(pipe, utf8, false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(pipe, utf8, 4096, leaveOpen: true) { AutoFlush = true };
                var line = reader.ReadLine();
                if (line == null) return;
                IpcResponse resp;
                try { resp = _handle(JsonSerializer.Deserialize<IpcRequest>(line) ?? new IpcRequest()).GetAwaiter().GetResult(); }
                catch (Exception ex) { Log.Write("command failed: " + ex); resp = new IpcResponse { Code = 1, Text = "HashBoard hit an error: " + ex.Message }; }
                writer.WriteLine(JsonSerializer.Serialize(resp));
                pipe.WaitForPipeDrain();
            }
            catch (Exception ex) { Log.Write("pipe serve failed: " + ex.Message); }
        }
    }

    public void Dispose() => _cts.Cancel();
}
