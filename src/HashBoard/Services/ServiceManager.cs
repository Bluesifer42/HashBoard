using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Native;
using Microsoft.Win32;

namespace HashBoard.Services;

/// <summary>One service as it is right now.</summary>
public sealed class ServiceRuntime
{
    public ServiceDef Def { get; internal set; } = new();
    public ServiceState State { get; internal set; } = ServiceState.Stopped;
    /// <summary>A plain-words note about the state ("crashed (exit code 1); restarting in 5s").</summary>
    public string Detail { get; internal set; } = "";
    public DateTime? StartedAt { get; internal set; }
    public int? LastExitCode { get; internal set; }
    public int RootPid { get; internal set; }
    public int Processes { get; internal set; }
    public long MemoryBytes { get; internal set; }
    public string LogPath { get; internal set; } = "";

    internal bool WantRunning;
    internal JobObject? Job;
    internal IntPtr RootHandle;
    internal readonly HealthTracker Health = new();
    internal readonly RestartTracker Restarts = new();
    internal DateTime? RestartAt;
    internal DateTime HealthSince, NextProbe;
    internal bool Probing;
}

public sealed class ServiceStateItem
{
    public Guid Id { get; set; }
    public int RootPid { get; set; }
    public DateTime? StartedAt { get; set; }
    public bool WantRunning { get; set; }
}

public sealed class ServiceStateFile
{
    public string SessionId { get; set; } = "";
    public List<ServiceStateItem> Items { get; set; } = new();
}

/// <summary>Reads the end of a service's log file as it grows.</summary>
public sealed class LogTail
{
    const int FirstRead = 256 * 1024, MaxRead = 512 * 1024;
    string? _path;
    long _pos = -1;
    bool _skipPartial;
    readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

    public LogBuffer Buffer { get; } = new(5000);

    public void Point(string? path)
    {
        if (path == _path) return;
        _path = path; _pos = -1; _skipPartial = false;
        _decoder.Reset();
        Buffer.Clear();
    }

    public void Poll()
    {
        if (string.IsNullOrEmpty(_path) || !File.Exists(_path)) return;
        try
        {
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (_pos < 0) { _pos = Math.Max(0, len - FirstRead); _skipPartial = _pos > 0; }
            if (len < _pos) { _pos = 0; _decoder.Reset(); Buffer.AddLine("--- the log file was trimmed here ---"); }
            if (len == _pos) return;
            int want = (int)Math.Min(MaxRead, len - _pos);
            var bytes = new byte[want];
            fs.Seek(_pos, SeekOrigin.Begin);
            int got = 0, n;
            while (got < want && (n = fs.Read(bytes, got, want - got)) > 0) got += n;
            _pos += got;
            var chars = new char[_decoder.GetCharCount(bytes, 0, got)];
            int c = _decoder.GetChars(bytes, 0, got, chars, 0);
            var text = new string(chars, 0, c);
            if (_skipPartial)
            {
                int nl = text.IndexOf('\n');
                text = nl >= 0 ? text[(nl + 1)..] : "";
                _skipPartial = false;
            }
            Buffer.Append(text);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Starts, stops and watches your services. Everything here runs on the UI thread; the slow parts
/// (waiting for something to close, health checks) are awaited so the window never freezes.
/// </summary>
public sealed class ServiceManager : IDisposable
{
    const long TrimWhenOver = 20L * 1024 * 1024, RotateWhenOver = 5L * 1024 * 1024;

    readonly AppHost _host;
    readonly string _defsPath = AppPaths.File("services.json");
    readonly string _statePath = AppPaths.File("services-state.json");
    readonly string _logDir = AppPaths.File("logs");
    readonly string _pausePath = AppPaths.File("pause.json");
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(4) };
    readonly string _sessionId;
    readonly List<ServiceRuntime> _autoStart = new();
    DateTime _autoStartAt;
    int _tick;

    public List<ServiceRuntime> Items { get; } = new();
    public event Action? Changed;
    /// <summary>What "Pause all" stopped and when it comes back. Null when nothing is paused.</summary>
    public PauseState? Paused { get; private set; }

    public ServiceManager(AppHost host)
    {
        _host = host;
        // "Ignore Ctrl+C" is a setting a process inherits from whatever launched it, and passes on to what it
        // launches. Clear it here so every service we start can be asked to close with Ctrl+C.
        SetConsoleCtrlHandler(IntPtr.Zero, false);
        _sessionId = SessionId();
        var state = JsonFile.Load<ServiceStateFile>(_statePath);
        bool sameSession = state.SessionId == _sessionId;
        if (File.Exists(_pausePath))
        {
            var p = JsonFile.Load<PauseState>(_pausePath);
            Paused = p.Services.Count > 0 ? p : null;
        }
        foreach (var def in JsonFile.Load<List<ServiceDef>>(_defsPath))
        {
            var rt = new ServiceRuntime { Def = def, LogPath = LogPathFor(def) };
            Items.Add(rt);
            var saved = state.Items.FirstOrDefault(i => i.Id == def.Id);

            // Still running from before HashBoard was closed? Pick it straight back up.
            var job = JobObject.Open(JobName(def));
            if (job != null && job.ActiveProcesses > 0)
            {
                Adopt(rt, job, saved, "picked up again after HashBoard restarted");
                continue;
            }
            job?.Dispose();
            if (sameSession && saved is { WantRunning: true })
            {
                rt.State = ServiceState.Crashed;
                rt.Detail = "stopped while HashBoard was closed";
                rt.StartedAt = saved.StartedAt;
                _host.Notifier.Add("service", $"{def.Name} stopped while HashBoard was closed", "It was running when HashBoard closed and is not running now.", toast: false);
            }
            // A paused service stays paused across a PC restart; it comes back when the pause ends.
            else if (!sameSession && def.AutoStart && Paused?.Services.Contains(def.Id) != true) _autoStart.Add(rt);
        }
        _autoStartAt = DateTime.Now.AddSeconds(3);
        _timer.Tick += (_, _) => Tick();
    }

    public void Start() { SaveState(); _timer.Start(); }

    // ------------------------------------------------------------ naming
    static string JobName(ServiceDef d) => $@"Local\HashBoard-{AppPaths.InstanceKey}-svc-{d.Id:N}";

    string LogPathFor(ServiceDef d)
    {
        var safe = new string(d.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        return Path.Combine(_logDir, (safe.Length == 0 ? d.Id.ToString("N") : safe) + ".log");
    }

    /// <summary>
    /// An id that lasts exactly as long as your Windows sign-in (a volatile registry value: Windows drops it
    /// at sign-out or shutdown). It tells "HashBoard was restarted" apart from "the PC was restarted".
    /// </summary>
    static string SessionId()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(@"Software\HashBoard\Session", true, RegistryOptions.Volatile);
            if (k.GetValue(AppPaths.InstanceKey) is string existing && existing.Length > 0) return existing;
            var fresh = Guid.NewGuid().ToString("N");
            k.SetValue(AppPaths.InstanceKey, fresh);
            return fresh;
        }
        catch (Exception ex)
        {
            Log.Write("session id fallback: " + ex.Message);
            return "boot-" + (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).ToString("yyyyMMddHH");
        }
    }

    public ServiceRuntime? Find(string name) =>
        Items.FirstOrDefault(i => i.Def.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    IReadOnlyCollection<ServiceDef> Defs => Items.Select(i => i.Def).ToList();
    ServiceRuntime RuntimeOf(ServiceDef d) => Items.First(i => i.Def.Id == d.Id);
    static bool HasHealth(ServiceRuntime rt) => !string.IsNullOrWhiteSpace(rt.Def.HealthUrl);

    void Set(ServiceRuntime rt, ServiceState state, string detail)
    {
        rt.State = state;
        rt.Detail = detail;
    }

    // ------------------------------------------------------------ start
    /// <summary>Services that would be started (in order) and are marked "ask before starting".</summary>
    public List<string> LockedToStart(ServiceRuntime rt) =>
        ServiceRules.StartOrder(Defs, rt.Def, out _)
            .Where(d => d.AskBeforeStart && !ServiceRules.IsUp(RuntimeOf(d).State)).Select(d => d.Name).ToList();

    /// <summary>Starts the service, first starting anything it depends on. Returns null, or why it could not.</summary>
    public string? StartService(ServiceRuntime rt)
    {
        if (rt.State == ServiceState.Stopping) return $"\"{rt.Def.Name}\" is still stopping - try again in a moment.";
        if (ServiceRules.IsUp(rt.State)) return $"\"{rt.Def.Name}\" is already running.";
        var order = ServiceRules.StartOrder(Defs, rt.Def, out var orderError);
        if (orderError != null) return orderError;
        string? error = null;
        foreach (var d in order)
        {
            var r = RuntimeOf(d);
            if (ServiceRules.IsUp(r.State)) continue;
            if (r.State == ServiceState.Stopping) { error = $"\"{d.Name}\" is still stopping - try again in a moment."; break; }
            r.Restarts.Reset();
            error = StartOne(r);
            if (error != null) break;
            // Starting a paused service by hand takes it out of the pause.
            if (Paused?.Services.Contains(r.Def.Id) == true) { Paused = PauseRules.Without(Paused, r.Def.Id); SavePause(); }
        }
        SaveState();
        Changed?.Invoke();
        return error;
    }

    string? StartOne(ServiceRuntime rt)
    {
        var d = rt.Def;
        if (rt.Job != null) return null;
        if (!string.IsNullOrWhiteSpace(d.WorkingDir) && !Directory.Exists(d.WorkingDir)) return $"\"{d.Name}\" was not started: its working folder doesn't exist ({d.WorkingDir}).";
        var env = ServiceRules.ParseEnv(d.Environment, out var envError);
        if (envError != null) return envError;

        JobObject job;
        try
        {
            job = JobObject.Create(JobName(d), out bool existed);
            if (existed && job.ActiveProcesses > 0) { Adopt(rt, job, null, "found already running"); return null; }
        }
        catch (Exception ex) { return $"\"{d.Name}\" was not started: {ex.Message}"; }

        int port = ServiceRules.Port(d);
        if (port > 0 && PortInUse(d, port))
        {
            job.Dispose();
            return $"\"{d.Name}\" was not started: port {port} is already in use. If it is still running somewhere else (Process Compose, a console window), stop it there first.";
        }

        var now = DateTime.Now;
        try
        {
            Directory.CreateDirectory(_logDir);
            rt.LogPath = LogPathFor(d);
            RotateIfBig(rt.LogPath);
            File.AppendAllText(rt.LogPath, $"{Environment.NewLine}--- {now:yyyy-MM-dd HH:mm:ss}  HashBoard started: {d.Command} ---{Environment.NewLine}");
            (rt.RootHandle, rt.RootPid) = Launcher.StartInJob(job, d.Command, d.WorkingDir, env, rt.LogPath);
            rt.Job = job;
        }
        catch (Exception ex)
        {
            job.Dispose();
            return $"\"{d.Name}\" could not be started: {ex.Message}";
        }
        rt.StartedAt = rt.HealthSince = now;
        rt.NextProbe = now.AddSeconds(1);
        rt.WantRunning = true;
        rt.LastExitCode = null;
        rt.RestartAt = null;
        rt.Health.Reset();
        Set(rt, HasHealth(rt) ? ServiceState.Starting : ServiceState.Running, "");
        Log.Write($"service started: {d.Name} (pid {rt.RootPid})");
        return null;
    }

    void Adopt(ServiceRuntime rt, JobObject job, ServiceStateItem? saved, string detail)
    {
        var now = DateTime.Now;
        rt.Job = job;
        rt.WantRunning = true;
        rt.StartedAt = saved?.StartedAt ?? now;
        rt.RootPid = 0;
        if (saved != null && saved.RootPid > 0 && job.ProcessIds.Contains(saved.RootPid))
        {
            rt.RootPid = saved.RootPid;
            rt.RootHandle = Launcher.OpenForExitCode(saved.RootPid);
        }
        rt.HealthSince = now;
        rt.NextProbe = now.AddSeconds(1);
        rt.Health.Reset();
        Set(rt, HasHealth(rt) ? ServiceState.Starting : ServiceState.Running, detail);
        Log.Write($"service adopted: {rt.Def.Name} ({detail})");
    }

    static bool PortInUse(ServiceDef d, int port)
    {
        try { return ServiceRules.PortTaken(d, port, IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()); }
        catch { return false; }
    }

    /// <summary>
    /// Puts HTTPS in front of a service's page on the tailnet (tailscale serve on the same port, never Funnel), or
    /// takes it away. Only paired devices get in (TailnetDoors). The service itself must listen on 127.0.0.1. On success the Open address becomes the HTTPS one.
    /// </summary>
    public async Task<(bool Ok, string Text)> SetTailnetHttps(ServiceRuntime rt, bool on)
    {
        int port = ServiceRules.Port(rt.Def);
        if (port <= 0) return (false, $"\"{rt.Def.Name}\" needs a health check or Open address with its port first (e.g. http://127.0.0.1:8787/health).");
        if (on && _host.Doors.Open(port) is string noDoor) return (false, noDoor);
        var (ok, message, dns) = await Task.Run(() =>
        {
            var r = on ? Tailscale.ServeOn(port, DeviceGate.DoorPort(port)) : Tailscale.ServeOff(port);
            string? name = on && r.ok ? Tailscale.DnsName(out _) : null;
            return (r.ok, r.message, name);
        });
        if (!ok && on) return (false, "Tailscale didn't set it up: " + (message.Length > 0 ? message : "no reason given."));
        var copy = System.Text.Json.JsonSerializer.Deserialize<ServiceDef>(System.Text.Json.JsonSerializer.Serialize(rt.Def))!;
        copy.TailnetHttps = on;
        string url = dns != null ? $"https://{dns}:{port}/" : "";
        if (on && url.Length > 0) copy.OpenUrl = url;
        if (!on && copy.OpenUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && copy.OpenUrl.Contains(".ts.net:", StringComparison.OrdinalIgnoreCase))
            copy.OpenUrl = $"http://127.0.0.1:{port}/";
        if (Save(copy) is string err) return (false, err);
        Log.Write($"{rt.Def.Name}: HTTPS on the tailnet {(on ? "on" : "off")} (port {port})");
        return (true, on ? $"Reachable from your devices at {(url.Length > 0 ? url : $"port {port} on this PC's tailnet name")} (devices paired with HashBoard only)."
                         : "No longer reachable over HTTPS on the tailnet" + (ok ? "." : $" (Tailscale said: {message})."));
    }

    // ------------------------------------------------------------ stop
    /// <summary>
    /// Asks the service to close the polite way (its own stop command if it has one, then Ctrl+C), waits,
    /// and only if it is still there afterwards ends every process it launched.
    /// </summary>
    public async Task StopService(ServiceRuntime rt, string detail = "")
    {
        if (rt.State == ServiceState.Stopping) return;
        rt.WantRunning = false;
        _autoStart.Remove(rt);
        if (rt.Job == null)
        {
            if (rt.State == ServiceState.Restarting) { rt.RestartAt = null; Set(rt, ServiceState.Stopped, "restart cancelled"); }
            SaveState();
            Changed?.Invoke();
            return;
        }

        var job = rt.Job;
        var d = rt.Def;
        int rootPid = rt.RootPid;
        string logPath = rt.LogPath;
        Set(rt, ServiceState.Stopping, "");
        SaveState();
        Changed?.Invoke();
        try { File.AppendAllText(logPath, $"--- {DateTime.Now:yyyy-MM-dd HH:mm:ss}  HashBoard asked it to stop ---{Environment.NewLine}"); } catch { }

        await Task.Run(() =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(d.StopCommand))
                    RunHidden($"({d.StopCommand}) >> \"{logPath}\" 2>&1", d.WorkingDir, Math.Max(1, d.StopTimeoutSeconds) * 1000);
            }
            catch (Exception ex) { Log.Write($"stop command for {d.Name} failed: {ex.Message}"); }
            try
            {
                var pids = job.ProcessIds;
                int target = pids.Contains(rootPid) ? rootPid : pids.FirstOrDefault();
                if (target > 0) SendCtrlC(target);
            }
            catch (Exception ex) { Log.Write($"ctrl+c for {d.Name} failed: {ex.Message}"); }
        });

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, d.StopTimeoutSeconds));
        while (job.ActiveProcesses > 0 && DateTime.UtcNow < deadline) await Task.Delay(200);
        bool forced = false;
        if (job.ActiveProcesses > 0)
        {
            forced = true;
            job.Terminate();
            var hard = DateTime.UtcNow.AddSeconds(5);
            while (job.ActiveProcesses > 0 && DateTime.UtcNow < hard) await Task.Delay(100);
        }
        bool stillThere = job.ActiveProcesses > 0;
        rt.LastExitCode = Launcher.ExitCode(rt.RootHandle);
        Release(rt);
        rt.Restarts.Reset();
        Set(rt, ServiceState.Stopped, stillThere ? "could not be stopped - some of its processes are still running"
            : forced ? (detail.Length > 0 ? detail + "; " : "") + "it did not close by itself in time, so it was ended" : detail);
        Log.Write($"service stopped: {d.Name}{(forced ? " (forced)" : "")}");
        SaveState();
        Changed?.Invoke();
    }

    public async Task<string?> RestartService(ServiceRuntime rt)
    {
        await StopService(rt, "for a restart");
        return StartService(rt);
    }

    // ------------------------------------------------------------ pause all
    /// <summary>Everything running, or about to restart after a crash.</summary>
    public List<ServiceRuntime> Running() =>
        Items.Where(i => ServiceRules.IsUp(i.State) || i.State == ServiceState.Restarting).ToList();

    /// <summary>
    /// Stops everything that is running and remembers exactly what it was, to start the same set again
    /// later (at <paramref name="resumeAt"/>, or when you resume them). Returns what was stopped.
    /// </summary>
    public async Task<List<ServiceRuntime>> PauseAll(DateTime? resumeAt)
    {
        var running = Running();
        if (running.Count == 0 && Paused == null) return running;
        Paused = PauseRules.Merge(Paused, running.Select(r => r.Def.Id), DateTime.Now, resumeAt);
        SavePause();
        Log.Write($"pause all: stopping {running.Count} service(s), {PauseRules.Describe(Paused, DateTime.Now)}");
        running.Reverse();      // things that depend on others go first
        await Task.WhenAll(running.Select(r => StopService(r, "paused")));
        Changed?.Invoke();
        return running;
    }

    /// <summary>Starts again everything "Pause all" stopped. Returns what could not be started.</summary>
    public List<string> ResumeAll()
    {
        var p = Paused;
        if (p == null) return new();
        Paused = null;
        SavePause();
        var problems = new List<string>();
        foreach (var id in p.Services)
        {
            var rt = Items.FirstOrDefault(i => i.Def.Id == id);
            if (rt == null || ServiceRules.IsUp(rt.State)) continue;
            if (StartService(rt) is string err) problems.Add(err);
        }
        Log.Write($"resume all: {p.Services.Count} service(s), {problems.Count} problem(s)");
        Changed?.Invoke();
        return problems;
    }

    /// <summary>Paused services (and what they need first) that are marked "ask before starting".</summary>
    public List<string> PausedAskFirst() =>
        Paused == null ? new() : Paused.Services
            .Select(id => Items.FirstOrDefault(i => i.Def.Id == id)).OfType<ServiceRuntime>()
            .SelectMany(LockedToStart).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public List<ServiceRuntime> PausedItems() =>
        Paused == null ? new() : Paused.Services.Select(id => Items.FirstOrDefault(i => i.Def.Id == id)).OfType<ServiceRuntime>().ToList();

    void SavePause()
    {
        try
        {
            if (Paused == null) { if (File.Exists(_pausePath)) File.Delete(_pausePath); }
            else JsonFile.Save(_pausePath, Paused);
        }
        catch (Exception ex) { Log.Write("pause save failed: " + ex.Message); }
    }

    void Release(ServiceRuntime rt)
    {
        if (rt.RootHandle != IntPtr.Zero) { JobObject.CloseHandle(rt.RootHandle); rt.RootHandle = IntPtr.Zero; }
        rt.Job?.Dispose();
        rt.Job = null;
        rt.Processes = 0;
        rt.MemoryBytes = 0;
        rt.Probing = false;
    }

    static void RunHidden(string command, string? workingDir, int timeoutMs)
    {
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", $"/d /s /c \"{command}\"")
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir) ? workingDir : "",
        };
        psi.Environment.Clear();
        foreach (var kv in Launcher.LoginEnvironment()) psi.Environment[kv.Key] = kv.Value;
        using var p = Process.Start(psi);
        if (p != null && !p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } }
    }

    /// <summary>Ctrl+C can only be sent by a process sharing the target's console, so the little hb.exe does it.</summary>
    static void SendCtrlC(int pid)
    {
        var hb = Path.Combine(AppContext.BaseDirectory, "hb.exe");
        if (!File.Exists(hb)) return;
        var psi = new ProcessStartInfo(hb) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("__ctrlc");
        psi.ArgumentList.Add(pid.ToString());
        using var p = Process.Start(psi);
        if (p == null) return;
        if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } Log.Write($"ctrl+c helper for pid {pid} timed out"); }
        else if (p.ExitCode != 0) Log.Write($"ctrl+c helper for pid {pid} returned {p.ExitCode}");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    // ------------------------------------------------------------ watching
    void Tick()
    {
        try
        {
            var now = DateTime.Now;
            _tick++;
            bool changed = false;
            foreach (var rt in Items)
            {
                if (rt.State == ServiceState.Stopping) continue;
                if (rt.Job != null)
                {
                    if (rt.Job.ActiveProcesses == 0) { OnExited(rt, now); changed = true; continue; }
                    if (HasHealth(rt) && !rt.Probing && now >= rt.NextProbe) _ = Probe(rt);
                    if (_tick % 5 == 0) Measure(rt);
                    if (_tick % 60 == 0) TrimIfHuge(rt.LogPath);
                }
                else if (rt.State == ServiceState.Restarting && rt.RestartAt is DateTime at && now >= at)
                {
                    var err = StartOne(rt);
                    if (err != null) GiveUp(rt, err);
                    SaveState();
                    changed = true;
                }
            }
            if (PauseRules.Due(Paused, now))
            {
                int n = Paused!.Services.Count;
                var problems = ResumeAll();
                _host.Notifier.Add("service", "The pause is over: services started again",
                    problems.Count == 0 ? $"{n} service{(n == 1 ? " was" : "s were")} started again." : string.Join(" ", problems));
                changed = true;
            }
            if (_autoStart.Count > 0 && now >= _autoStartAt)
            {
                var todo = _autoStart.ToList();
                _autoStart.Clear();
                foreach (var rt in todo)
                {
                    if (ServiceRules.IsUp(rt.State)) continue;
                    var err = StartService(rt);
                    if (err != null) _host.Notifier.Add("service", $"{rt.Def.Name} was not started automatically", err);
                }
                changed = true;
            }
            if (changed) Changed?.Invoke();
        }
        catch (Exception ex) { Log.Write("service tick failed: " + ex); }
    }

    void OnExited(ServiceRuntime rt, DateTime now)
    {
        var d = rt.Def;
        int? code = Launcher.ExitCode(rt.RootHandle);
        Release(rt);
        rt.LastExitCode = code;
        if (code == 0)
        {
            rt.WantRunning = false;
            Set(rt, ServiceState.Finished, "ended by itself (exit code 0)");
            Log.Write($"service finished: {d.Name}");
        }
        else
        {
            string why = code is int c ? $"exit code {c}" : "it ended unexpectedly";
            if (d.RestartOnCrash && rt.Restarts.TryRestart(now, d.MaxRestarts, out var delay, out int attempt))
            {
                rt.RestartAt = now + delay;
                Set(rt, ServiceState.Restarting, $"it crashed ({why}); trying again in {(int)delay.TotalSeconds}s (try {attempt} of {d.MaxRestarts})");
                _host.Notifier.Add("service", $"{d.Name} crashed and is being restarted", $"{why}. Try {attempt} of {d.MaxRestarts}.", toast: false);
                Log.Write($"service crashed, restarting: {d.Name} ({why})");
            }
            else
            {
                GiveUp(rt, d.RestartOnCrash && d.MaxRestarts > 0
                    ? $"it kept crashing ({why}), so it was left stopped after {d.MaxRestarts} restarts"
                    : why);
            }
        }
        SaveState();
    }

    void GiveUp(ServiceRuntime rt, string detail)
    {
        rt.WantRunning = false;
        rt.RestartAt = null;
        Set(rt, ServiceState.Crashed, detail);
        _host.Notifier.Add("service", $"{rt.Def.Name} is down", detail + ". Open Services to see its log.");
        Log.Write($"service down: {rt.Def.Name}: {detail}");
    }

    async Task Probe(ServiceRuntime rt)
    {
        rt.Probing = true;
        var job = rt.Job;
        bool ok = false;
        try
        {
            using var cts = new CancellationTokenSource(3000);
            using var resp = await _http.GetAsync(rt.Def.HealthUrl.Trim(), HttpCompletionOption.ResponseHeadersRead, cts.Token);
            ok = (int)resp.StatusCode < 400;
        }
        catch { }
        rt.Probing = false;
        if (rt.Job == null || !ReferenceEquals(rt.Job, job) || rt.State == ServiceState.Stopping) return;

        var now = DateTime.Now;
        rt.Health.Apply(ok);
        var state = rt.Health.State(now, rt.HealthSince);
        rt.NextProbe = now.AddSeconds(state == ServiceState.Running ? 10 : 3);
        if (state == rt.State) return;
        // Health only changes the light. It never restarts anything: a busy server is not a dead one.
        string detail = state != ServiceState.Unhealthy ? ""
            : rt.Health.EverOk ? "running, but it has stopped answering its health check"
            : "running, but not answering its health check";
        Set(rt, state, detail);
        Changed?.Invoke();
    }

    void Measure(ServiceRuntime rt)
    {
        try
        {
            var pids = rt.Job!.ProcessIds;
            long mem = 0;
            foreach (int pid in pids)
            {
                try { using var p = Process.GetProcessById(pid); mem += p.WorkingSet64; } catch { }
            }
            rt.Processes = pids.Length;
            rt.MemoryBytes = mem;
        }
        catch { }
    }

    // ------------------------------------------------------------ logs
    static void RotateIfBig(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > RotateWhenOver) File.Move(path, path + ".old", true);
        }
        catch { }
    }

    /// <summary>A service that runs for months must not fill the disk: keep a copy, then empty the live file.</summary>
    static void TrimIfHuge(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length <= TrimWhenOver) return;
            File.Copy(path, path + ".old", true);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.SetLength(0);
        }
        catch (Exception ex) { Log.Write("log trim failed: " + ex.Message); }
    }

    public string TailLog(ServiceRuntime rt, int lines, string? search = null)
    {
        var tail = new LogTail();
        tail.Point(rt.LogPath);
        tail.Poll();
        return string.Join(Environment.NewLine, tail.Buffer.Filter(search, Math.Clamp(lines, 1, 2000)));
    }

    // ------------------------------------------------------------ editing
    /// <summary>Adds or updates a definition. Returns null, or what to fix.</summary>
    public string? Save(ServiceDef edited)
    {
        var error = ServiceRules.Validate(edited, Defs);
        if (error != null) return error;
        var rt = Items.FirstOrDefault(i => i.Def.Id == edited.Id);
        if (rt == null) Items.Add(new ServiceRuntime { Def = edited, LogPath = LogPathFor(edited) });
        else
        {
            // Other services refer to this one by name: keep them pointing at it after a rename.
            if (!rt.Def.Name.Equals(edited.Name, StringComparison.OrdinalIgnoreCase))
                foreach (var other in Items)
                    for (int i = 0; i < other.Def.DependsOn.Count; i++)
                        if (other.Def.DependsOn[i].Equals(rt.Def.Name, StringComparison.OrdinalIgnoreCase)) other.Def.DependsOn[i] = edited.Name;
            rt.Def = edited;
            if (rt.Job == null) rt.LogPath = LogPathFor(edited);
        }
        SaveDefs();
        return null;
    }

    public string? Remove(ServiceRuntime rt)
    {
        if (rt.Job != null || rt.State is ServiceState.Stopping or ServiceState.Restarting) return $"Stop \"{rt.Def.Name}\" before deleting it.";
        var needs = Items.Where(i => i != rt && i.Def.DependsOn.Any(n => n.Equals(rt.Def.Name, StringComparison.OrdinalIgnoreCase))).Select(i => i.Def.Name).ToList();
        if (needs.Count > 0) return $"\"{rt.Def.Name}\" is needed by {string.Join(", ", needs)}. Remove it from their \"Start after\" first.";
        Items.Remove(rt);
        if (Paused?.Services.Contains(rt.Def.Id) == true) { Paused = PauseRules.Without(Paused, rt.Def.Id); SavePause(); }
        SaveDefs();
        return null;
    }

    void SaveDefs()
    {
        try { JsonFile.Save(_defsPath, Items.Select(i => i.Def).ToList()); } catch (Exception ex) { Log.Write("services save failed: " + ex.Message); }
        SaveState();
        Changed?.Invoke();
    }

    void SaveState()
    {
        try
        {
            JsonFile.Save(_statePath, new ServiceStateFile
            {
                SessionId = _sessionId,
                Items = Items.Select(i => new ServiceStateItem { Id = i.Def.Id, RootPid = i.RootPid, StartedAt = i.StartedAt, WantRunning = i.WantRunning }).ToList(),
            });
        }
        catch (Exception ex) { Log.Write("service state save failed: " + ex.Message); }
    }

    public int RunningCount => Items.Count(i => ServiceRules.IsUp(i.State));
    public bool AnyPaused => Paused != null;

    /// <summary>Closing HashBoard does NOT stop services: it only lets go of them. The next HashBoard picks them up.</summary>
    public void Dispose()
    {
        _timer.Stop();
        SaveState();
        foreach (var rt in Items)
        {
            if (rt.RootHandle != IntPtr.Zero) { JobObject.CloseHandle(rt.RootHandle); rt.RootHandle = IntPtr.Zero; }
            rt.Job?.Dispose();
            rt.Job = null;
        }
        _http.Dispose();
    }
}
