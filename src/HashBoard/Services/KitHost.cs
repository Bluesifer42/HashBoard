using System.Diagnostics;
using System.IO;
using System.Windows;
using HashBoard.Core;
using HashBoard.Pages;

namespace HashBoard.Services;

/// <summary>HashBoard's side of the module kit: what a module reaches through Kit.Host.</summary>
public sealed class KitHost : IKitHost
{
    readonly AppHost _host;

    public KitHost(AppHost host)
    {
        _host = host;
        Services = new KitServices(host);
    }

    public string AppVersion => AppHost.Version;
    public string DataDir => AppPaths.DataDir;
    public bool ScreenCheck => App.ScreenCheck;

    public string DataFolder(string moduleId)
    {
        if (!ModuleLoader.ValidId(moduleId)) throw new ArgumentException($"\"{moduleId}\" isn't a module id.");
        var dir = AppPaths.File(Path.Combine("modules", moduleId));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Log(string text) => HashBoard.Services.Log.Write(text);
    public void Notify(string kind, string title, string body, bool toast = false) => _host.Notifier.Add(kind, title, body, toast);

    public string AddTodo(string text, string why, string steps = "", string? project = null, string addedBy = "module")
    {
        if (!TodoRules.TryParseWhy(why, out var w)) w = TodoWhy.Other;
        var p = project != null ? _host.Projects.Find(project) : null;
        var t = _host.Projects.AddTodo(text, w, steps, p?.Id, addedBy);
        _host.Notifier.Add("todo", "For you: " + t.Text, $"{TodoRules.WhyText(w)}{(p != null ? " · " + p.Name : "")} · added by {addedBy}", toast: false);
        return t.Id;
    }

    public bool HasOpenTodo(string text) => _host.Projects.Todos.Any(t => t.Done == null && t.Text == text.Trim());

    public void TrackKey(string name, string provider, string usedIn, DateTime rotated, int everyDays, int warnDays = 14)
    {
        var keys = _host.Scheduler.Keys;
        var k = keys.FirstOrDefault(x => x.Name == name);
        if (k == null) keys.Add(new KeyRecord { Name = name, Provider = provider, UsedIn = usedIn, LastRotated = rotated.Date, RotateEveryDays = everyDays, WarnDays = warnDays });
        else KeyMath.MarkRotated(k, rotated.Date);
        _host.Scheduler.SaveKeys();
    }

    public IKitServices Services { get; }

    public IReadOnlyList<ModuleTask> RunningNow(DateTime now) =>
        _host.Tasks.Current(now).Select(t => new ModuleTask(t.Source, t.Name, t.Fraction, t.Detail, t.Running, t.Failed)).ToList();

    public string TasksText(IEnumerable<ModuleTask> tasks) =>
        TaskHub.Text(tasks.Select(t => new TaskInfo(t.Source, t.Name, t.Fraction, t.Detail, t.Running, t.Failed)));

    public void OpenSetup(string guideId)
    {
        if (_host.Setup.Find(guideId) is { } g) SetupWindow.Open(g, Application.Current.MainWindow);
    }

    public Task<AdminResult> RunAdminAsync(string title, IReadOnlyList<AdminChange> changes) => AdminRunner.RunAsync(title, changes);
    public string AdminScript(string title, IReadOnlyList<AdminChange> changes) => AdminRunner.Script(title, changes, @"%TEMP%\hashboard-setup-<time>.txt");

    public Task<bool> RescanMediaAsync() => _host.Watching.RescanAsync();

    public string TailnetName => Tailnet.Name;

    public byte[] Protect(byte[] data) => Native.Dpapi.Protect(data);
    public byte[]? Unprotect(byte[] data)
    {
        try { return Native.Dpapi.Unprotect(data); } catch (Exception) { return null; }
    }

    public void ShowPage(string key)
    {
        _host.ShowWindow();
        (Application.Current.MainWindow as MainWindow)?.Navigate(key);
    }

    public void Refresh() => (Application.Current.MainWindow as MainWindow)?.RefreshNow();

    public IKitVpn Vpn => _vpn ??= new KitVpn(_host);
    KitVpn? _vpn;

    public IKitJiggler Jiggler => _jiggler ??= new KitJiggler(_host);
    KitJiggler? _jiggler;

    public IKitAi Ai => _ai ??= new KitAi(_host);
    KitAi? _ai;

    sealed class KitAi : IKitAi
    {
        readonly AppHost _host;
        public KitAi(AppHost host) => _host = host;

        public KitAiStatus Status() => AiStatus(_host);

        public async Task<KitAiReply> AskAsync(string who, string system, string prompt, int maxTokens = 0, CancellationToken ct = default) =>
            await AiAsk(_host, who, system, prompt, maxTokens, ct);
    }

    /// <summary>How Claude stands (used by modules through the kit and by hb ai).</summary>
    public static KitAiStatus AiStatus(AppHost host)
    {
        var a = host.Agent; var cfg = host.Settings.Agent; var now = DateTime.Now;
        return new KitAiStatus
        {
            Ready = a.NotReady == null, Why = a.NotReady ?? "",
            Model = ClaudeModels.Find(cfg.Model)?.Id ?? "claude-haiku-5-5",
            KeyExpires = cfg.KeyExpires, SpentUsd = a.Ledger.This(now).Usd, CapUsd = cfg.MonthlyCapUsd,
            HasKey = a.HasKey, KeyRejected = cfg.KeyRejected, Enabled = cfg.Enabled,
        };
    }

    /// <summary>One call to Claude for a module or program: never throws, says why when it can't.</summary>
    public static async Task<KitAiReply> AiAsk(AppHost host, string who, string system, string prompt, int maxTokens, CancellationToken ct)
    {
        who = CleanWho(who);
        try
        {
            var r = await host.Agent.AskAsync(system ?? "", prompt ?? "", ct, who, maxTokens);
            if (r.Refused) return new KitAiReply { Ok = false, Later = false, Why = "Claude declined to answer that.", Model = r.Model, InputTokens = r.InputTokens, OutputTokens = r.OutputTokens };
            return new KitAiReply { Ok = true, Text = r.Text, Model = r.Model, InputTokens = r.InputTokens, OutputTokens = r.OutputTokens };
        }
        catch (ClaudeException ex)
        {
            // Worth trying again later: nothing was sent (no key, switched off, the cap) or Claude/the network wasn't up to it.
            bool later = ex.Status == 0 || ex.Status is 401 or 403 or 408 or 429 || ex.Status >= 500;
            return new KitAiReply { Ok = false, Why = ex.Message, Later = later };
        }
        catch (OperationCanceledException) { return new KitAiReply { Ok = false, Why = "It was cancelled.", Later = true }; }
    }

    /// <summary>A name safe to keep in the spending ledger: lowercase letters, digits and dashes, 31 characters at most.</summary>
    public static string CleanWho(string? who)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in (who ?? "").Trim().ToLowerInvariant())
            if (char.IsAsciiLetterOrDigit(c) || c == '-') sb.Append(c); else if (c is ' ' or '_' or '.') sb.Append('-');
        var t = sb.ToString().Trim('-');
        return t.Length == 0 ? "unknown" : t.Length > 31 ? t[..31] : t;
    }

    sealed class KitJiggler : IKitJiggler
    {
        readonly AppHost _host;
        public KitJiggler(AppHost host) => _host = host;
        public bool Running => _host.Jiggle.Snapshot().Running;
        public bool Night => _host.Jiggle.Snapshot() is { Running: true, NightMode: true };
        public IReadOnlyList<string> NightSkipScreens => _host.Settings.Jiggler.NightSkipScreens.ToList();
        public string? SetNight(bool on) => _host.Jiggle.SetNightMode(on) ? null : "The jiggler isn't running.";
        public string Status() => _host.Jiggle.Coordinator.Status(DateTime.Now);
    }

    sealed class KitVpn : IKitVpn
    {
        readonly AppHost _host;
        public KitVpn(AppHost host) => _host = host;
        public string Proxy => _host.Vpn.Proxy;
        public KitVpnStatus Status()
        {
            var c = _host.Vpn.Control; var st = c.Last;
            return new KitVpnStatus
            {
                Provider = c.Settings.Provider, On = st.Connected, Connecting = !st.Hung && (st.Connecting || c.Busy.Length > 0),
                Location = st.Connected ? st.Location : c.Settings.Location, Automatic = c.Settings.Automatic,
                DataLeft = st.DataLeft, Problem = c.Problem(),
            };
        }
        public async Task<(bool Ok, string Why)> NeedAsync(string who, TimeSpan wait)
        {
            var (route, why) = await _host.Vpn.Control.NeedAsync(who, wait);
            _host.Vpn.Poke();
            return (route != null, why);
        }
        public void Done(string who)
        {
            _host.Vpn.Control.Done(who);
            _host.Vpn.Poke();
        }
    }

    /// <summary>A kit service spec as HashBoard's own service definition, on top of an existing one (blank = keep).</summary>
    public static ServiceDef ToDef(ServiceSpec s, ServiceDef? existing)
    {
        var d = existing != null ? System.Text.Json.JsonSerializer.Deserialize<ServiceDef>(System.Text.Json.JsonSerializer.Serialize(existing))! : new ServiceDef();
        static string Pick(string mine, string theirs) => mine.Trim().Length > 0 ? mine.Trim() : theirs;
        d.Name = Pick(s.Name, d.Name);
        d.Group = Pick(s.Group, d.Group);
        d.Command = Pick(s.Command, d.Command);
        d.WorkingDir = Pick(s.WorkingDir, d.WorkingDir);
        d.Environment = Pick(s.Environment, d.Environment);
        d.HealthUrl = Pick(s.HealthUrl, d.HealthUrl);
        d.OpenUrl = Pick(s.OpenUrl, d.OpenUrl);
        d.ProgressUrl = Pick(s.ProgressUrl, d.ProgressUrl);
        d.Caution = Pick(s.Caution, d.Caution);
        d.Module = Pick(s.Module, d.Module);
        if (existing == null) { d.AutoStart = s.AutoStart; d.StopTimeoutSeconds = s.StopTimeoutSeconds; }
        return d;
    }

    public static ServiceView View(ServiceRuntime rt) => new(rt.Def.Name, rt.Def.Group, rt.Def.Module, rt.Def.Command, rt.Def.WorkingDir, rt.Def.Environment,
        rt.State.ToString(), ServiceRules.IsUp(rt.State), rt.Def.AutoStart, rt.Def.HealthUrl, rt.Def.OpenUrl, rt.Def.Caution);
}

sealed class KitServices : IKitServices
{
    readonly AppHost _host;
    public KitServices(AppHost host) => _host = host;

    public IReadOnlyList<ServiceView> All => _host.Services.Items.Select(KitHost.View).ToList();
    public ServiceView? Find(string name) => _host.Services.Find(name) is { } rt ? KitHost.View(rt) : null;

    public string? Save(ServiceSpec spec)
    {
        if (spec.Name.Trim().Length == 0) return "A service needs a name.";
        var existing = _host.Services.Find(spec.Name)?.Def;
        return _host.Services.Save(KitHost.ToDef(spec, existing));
    }

    public string? Start(string name) => _host.Services.Find(name) is { } rt ? _host.Services.StartService(rt) : $"There's no service called \"{name}\".";

    public async Task<string?> Stop(string name, string why)
    {
        if (_host.Services.Find(name) is not { } rt) return $"There's no service called \"{name}\".";
        await _host.Services.StopService(rt, why);
        return null;
    }

    public async Task<string?> Restart(string name) =>
        _host.Services.Find(name) is { } rt ? await _host.Services.RestartService(rt) : $"There's no service called \"{name}\".";

    public string Logs(string name, int lines = 50) => _host.Services.Find(name) is { } rt ? _host.Services.TailLog(rt, lines) : "";
}

/// <summary>This PC's tailnet name, read from tailscale.exe at most every 10 minutes (in the background).</summary>
static class Tailnet
{
    static string _name = "";
    static DateTime _at;
    static bool _asking;

    public static string Name
    {
        get
        {
            if (!_asking && DateTime.Now - _at > TimeSpan.FromMinutes(10))
            {
                _asking = true;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
                        if (!File.Exists(exe)) { _name = ""; return; }
                        using var p = Process.Start(new ProcessStartInfo(exe, "status --json") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
                        if (p == null) return;
                        var output = p.StandardOutput.ReadToEndAsync();
                        if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return; }
                        var ts = MediaSetup.ParseTailscale(output.Result);
                        _name = ts.Running ? ts.DnsName : "";
                    }
                    catch (Exception) { }
                    finally { _at = DateTime.Now; _asking = false; }
                });
            }
            return _name;
        }
    }
}
