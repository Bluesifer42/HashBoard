using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HashBoard.Core;
using HashBoard.Pages;

namespace HashBoard.Services;

/// <summary>Everything the app is made of, created once at start-up.</summary>
public sealed class AppHost : IDisposable
{
    readonly string _settingsPath = AppPaths.File("settings.json");

    public Settings Settings { get; }
    public Notifier Notifier { get; }
    public JiggleService Jiggle { get; }
    public SchedulerService Scheduler { get; }
    public ServiceManager Services { get; }
    public NightModeService Night { get; }
    public BackupService Backup { get; }
    public NoteStore Notes { get; }
    public BusyGuardService Guard { get; }
    public ProjectService Projects { get; }
    public SessionHub Sessions { get; }
    public PhoneServer Phone { get; }
    /// <summary>Only paired devices reach the service pages shared on the tailnet.</summary>
    public TailnetDoors Doors { get; }
    public ScreenAsks ScreenAsks { get; } = new();
    public VoiceService Voice { get; }
    public ModuleService Modules { get; }
    public AgentService Agent { get; }
    public TaskHub Tasks { get; }
    public WatchingService Watching { get; }
    /// <summary>The VPN (VPN page): Windscribe on HashBoard's rules, and the route VPN traffic goes through.</summary>
    public VpnService Vpn { get; }
    /// <summary>Every setup guide (media, and the added modules' own).</summary>
    public SetupHub Setup { get; }
    /// <summary>The module store: sources, installs, updates.</summary>
    public ModuleStore Store { get; }
    public TrayIcon? Tray { get; private set; }
    PipeServer? _pipe;

    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "dev";

    public AppHost()
    {
        Settings = JsonFile.Load<Settings>(_settingsPath);
        Notifier = new Notifier();
        Backup = new BackupService(this);
        Notes = new NoteStore(AppPaths.File("notes"));
        Projects = new ProjectService(this);
        Sessions = new SessionHub(this);
        Phone = new PhoneServer(this);
        Doors = new TailnetDoors(this);
        Voice = new VoiceService(this);
        Guard = new BusyGuardService(this);
        Jiggle = new JiggleService(Application.Current.Dispatcher);
        Scheduler = new SchedulerService(this);
        Services = new ServiceManager(this);
        Modules = new ModuleService(this);
        Agent = new AgentService(this);
        Tasks = new TaskHub(this);
        Watching = new WatchingService(this);
        Vpn = new VpnService(this);
        Tasks.Add(now => JellyfinWatch.Tasks(Watching.Now(now)));
        Tasks.Add(now => Modules.Tasks(now));
        Setup = new SetupHub(this);
        Setup.Register(new MediaGuide(this));
        Store = new ModuleStore(this);
        // Modules reach HashBoard through the kit from here on.
        Board.Attach(new KitHost(this));
        Night = new NightModeService(this);
        Jiggle.Changed += () => Night.Sync(Jiggle.Snapshot());
        Jiggle.Stopped += reason =>
        {
            // Ending on its own is worth a notification; a person stopping it (or using the PC) is not.
            bool quiet = reason is "stopped manually" or "stopped by real user input" or "restarted" or "HashBoard closed" or "reset";
            var s = Jiggle.Snapshot();
            string summary = $"{s.WiggleCount} nudge{(s.WiggleCount == 1 ? "" : "s")}, one every {s.IntervalSeconds}s"
                + (s.HookRearms > 0 ? $"; the input watcher had to be re-armed {s.HookRearms} time{(s.HookRearms == 1 ? "" : "s")} (normal, it heals itself)" : "")
                + (s.BlockedNudges > 0 ? $"; {s.BlockedNudges} nudge{(s.BlockedNudges == 1 ? " was" : "s were")} blocked by an administrator window in front (the PC was kept awake through Windows instead)" : "") + ".";
            Log.Write($"jiggler stopped: {reason}. {summary}");
            Notifier.Add("jiggler", "Jiggler stopped: " + reason, summary, toast: !quiet && reason != "last agent detached");
        };
    }

    public void Start(bool withTray)
    {
        if (withTray)
        {
            Tray = new TrayIcon(this);
            Notifier.Toast = Tray.Balloon;
        }
        Scheduler.Start();
        Services.Start();
        Modules.Start();
        Tasks.Start();
        Watching.Start();
        Vpn.Start();
        Backup.Start();
        if (Jiggle.ResumeIfDue() is JigglerRun resumed)
            Notifier.Add("jiggler", "The jiggler carried on after HashBoard restarted",
                $"It keeps the PC awake until {resumed.StopAt:HH:mm}, or until someone moves the mouse.", toast: false);
        Guard.Start();
        Sessions.Start();
        Phone.Start();
        if (withTray) Doors.Start();
        Voice.Start();
        _pipe =new PipeServer(req => Application.Current.Dispatcher.InvokeAsync(() => HandleAsync(req)).Task.Unwrap());
        _pipe.Start();
        Modules.Started();
        Store.Start();
        Log.Write($"HashBoard {Version} started. Data: {AppPaths.DataDir}");
    }

    public void SaveSettings()
    {
        try { JsonFile.Save(_settingsPath, Settings); } catch (Exception ex) { Log.Write("settings save failed: " + ex.Message); }
    }

    public void ShowWindow()
    {
        var w = Application.Current.MainWindow;
        if (w == null) return;
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    public void Quit()
    {
        // remember where the window is (and whether it's open) before it closes
        if (Application.Current.MainWindow is MainWindow mw) WindowMemory.Save(mw);
        App.Quitting = true;
        Application.Current.Shutdown();
    }

    List<ServiceRuntime> RunningServices() => Services.Running();

    /// <summary>What to check before stopping or restarting a service: its caution note, and for Jellyfin who is watching. Empty = nothing.</summary>
    public string CautionFor(ServiceRuntime rt) => Watching.CautionFor(rt, DateTime.Now);

    /// <summary>The tray's one-click pause: everything off for an hour, no questions.</summary>
    public async void PauseForAnHour()
    {
        var stopped = await Services.PauseAll(DateTime.Now.AddHours(1));
        string text = stopped.Count == 0 ? "Nothing was running." : $"{string.Join(", ", stopped.Select(s => s.Def.Name))}. They start again "
            + (Services.Paused is PauseState p ? PauseRules.Comeback(p, DateTime.Now) : "in an hour") + ".";
        Notifier.Add("service", $"Paused {stopped.Count} service{(stopped.Count == 1 ? "" : "s")} for an hour", text);
    }

    public void ResumeServices()
    {
        var problems = Services.ResumeAll();
        Notifier.Add("service", "Services started again", problems.Count == 0 ? "Everything that was paused is starting." : string.Join(" ", problems), toast: problems.Count > 0);
    }

    /// <summary>Stops every running service the polite way, then quits.</summary>
    public async Task QuitStoppingServices()
    {
        var running = RunningServices();
        running.Reverse();      // things that depend on others go first
        await Task.WhenAll(running.Select(r => Services.StopService(r, "HashBoard was closed")));
        Quit();
    }

    /// <summary>
    /// Quit asked for by a person (tray menu, Settings, closing the window). Closing HashBoard on purpose is
    /// not the same as it restarting for an update, so if services are running you choose what happens to them.
    /// </summary>
    public async void RequestQuit()
    {
        var up = RunningServices();
        string jig = Jiggle.Snapshot().Running ? "\n\nThe jiggler is running and will stop, so this PC can go to sleep." : "";
        if (up.Count == 0)
        {
            if (Ui.Confirm("Quit HashBoard? Reminders won't fire while it is closed." + jig)) { Jiggle.ForgetRunState(); Quit(); }
            return;
        }
        string cautions = string.Concat(up.Select(i => (i, c: CautionFor(i))).Where(x => x.c.Length > 0).Select(x => $"\n    {x.i.Def.Name}: {x.c}"));
        bool? stop = Ui.YesNoCancel(
            $"Quit HashBoard?\n\n{up.Count} service{(up.Count == 1 ? " is" : "s are")} running: {string.Join(", ", up.Select(i => i.Def.Name))}.{cautions}\n\n"
            + $"Yes  -  stop {(up.Count == 1 ? "it" : "them")}, then quit.\n"
            + $"No  -  quit and leave {(up.Count == 1 ? "it" : "them")} running. Nothing will be watching {(up.Count == 1 ? "it" : "them")} until HashBoard is opened again.{jig}");
        if (stop == null) return;       // Cancel: nothing changes
        Jiggle.ForgetRunState();        // quitting on purpose ends the jiggler, as the question above says
        if (stop == true) await QuitStoppingServices();
        else if (stop == false) Quit();
    }

    /// <summary>
    /// Puts an Allow / Don't allow box on screen and waits. True = allowed, false = refused, null = nobody answered.
    /// The box never takes the keyboard, so typing in another window cannot answer it by accident.
    /// </summary>
    public Task<bool?> AskPermission(string title, string body, string who, int seconds = 0)
    {
        if (seconds <= 0) seconds = PromptSeconds;
        var box = new Pages.PermissionWindow(title, body, who, seconds);
        box.Show();
        return box.Result;
    }

    static int PromptSeconds =>
        int.TryParse(Environment.GetEnvironmentVariable("HASHBOARD_PROMPT_SECONDS"), out int s) && s > 0 ? s : 90;

    // ------------------------------------------------------------ the "hb" command
    static readonly string[] Switches = { "visible", "no-autostop", "yes", "owner-approved", "stop-services", "ask", "auto", "night", "all", "json", "fresh" };

    const string Help = """
        hb - talk to the running HashBoard

          hb show                       bring the window up
          hb status                     one-screen summary
          hb recent [--lines 20]        the latest notifications (crashes, reminders, approvals)
          hb backup status              where the encrypted backup goes, and when it last saved
          hb backup now                 save the backup now (needs the passphrase set in Settings)
          hb quit                       close HashBoard; services keep running (use for updates)
          hb quit --stop-services       stop every service, then close

          hb jiggle attach [--project NAME] [--id ID] [--duration 4h] [--interval 10] [--visible] [--no-autostop] [--night]
          hb jiggle detach [--id ID]
          hb jiggle status
          hb jiggle start  [--duration 12h | --until 07:00] [--interval 30] [--visible] [--no-autostop] [--night]
          hb jiggle stop
          hb jiggle mode normal|night   switch while it runs, without restarting it
          hb jiggle guard               what the busy guard is holding, and why
          hb jiggle guard watch|unwatch "folder"   a download folder the busy guard watches
          hb jiggle reset               stop it and clear every attached agent

          hb night scripts              the night-mode scripts it will play
          hb night preview [--script NAME] [--seconds 20]   show night mode without the jiggler
          hb night check                show it for 2 seconds and report where each overlay landed

          hb service list               every service and its state
          hb service pause-all [--for 1h | --until 22:30] [--yes]   stop everything running, remember it
          hb service resume-all         start again everything the pause stopped
          hb service start NAME         start it (and anything it needs first)
          hb service stop NAME [--yes]  stop it and everything it launched
          hb service restart NAME [--yes]
          hb service logs NAME [--lines 50] [--search TEXT]
          hb service set NAME [--autostart on|off] [--restart on|off] [--max-restarts N] [--stop-wait N]
                              [--health URL] [--open URL] [--group G]      (applies without restarting anything)
          hb service set NAME --https on|off   its page over HTTPS on your tailnet, for paired devices (on needs --owner-approved)
          hb service set NAME --progress URL|off   a page on this PC where it says what it is doing, as
                              {"tasks":[{"name":"...","done":0.42,"detail":"...","state":"running|done|failed"}]};
                              shown on the phone under Running now while the service runs
          hb tasks                      what tools are doing right now (downloads and the like)
          hb media status               media server setup: Jellyfin, its service, the firewall, the network, Tailscale
          hb media watching             who is watching Jellyfin right now (check before restarting it)
          hb media library              what's in Jellyfin: counts, each library and its folders
          hb media open                 open the media setup window on the PC (the fixes are the owner's to press)
          hb setup list                 every setup guide (media, and the added modules' own)
          hb setup status ID            a guide's checks, read now (nothing is changed)
          hb setup open ID              its window on the PC (the fixes are the owner's to press)

          hb module list                installed modules, their versions, updates waiting
          hb module sources             the module sources the owner trusts, and their key fingerprints
          hb module check               read every source again
          hb module key                 this PC's signing key for the owner's own sources (public half only)
          hb module publish "build folder" --source "source folder" [--name "..."]
                              pack a module build into a source and sign its list (the owner's own modules)
          hb module source add "https://... or folder" --owner-approved
                              trust a source - only after the owner said yes in chat (installing is his, on the Modules page)
          hb service add NAME --command "..." [--folder DIR] [--group G] [--health URL] [--open URL]
                              [--after "a, b"] [--env "A=1;B=2"] [--caution "text"] [--ask] [--auto]

          hb ai [status] [--json]       Claude through the owner's one Anthropic key (it is never handed out; his cap applies)
          hb ai ask --who NAME [--system TEXT] [--max N] [--json] --stdin   ask a question: pipe it in, get the answer (or why not)
          hb vpn [status] [--json]      the VPN: on/off, where, automatic, this month's allowance, who uses the route
          hb vpn need --for NAME [--wait 45] [--json]
                              something needs the VPN: switches it on (automatic) and waits; then send that traffic
                              through the route, socks5h://127.0.0.1:9119 (only what goes through it uses the VPN)
          hb vpn done --for NAME        that job has finished: the VPN goes off about 20 s later if nothing else needs it
                              (without it, it goes off after the owner's linger time)
          hb vpn check                  prove where the route leaves from (places only, never addresses)
          hb vpn locations [--fresh]    the places it can connect to (cities; Pro-only ones left out on a free plan)
          hb vpn on [--location CITY] | hb vpn off      the owner's switch (needs --owner-approved)
          hb vpn set [--location CITY] [--auto on|off] [--linger 5|10|30|60] [--provider windscribe|adapter|none]
                              [--adapter NAME]   the owner's settings (needs --owner-approved)

          hb phone status               the phone dashboard, waiting pairing codes, paired phones
          hb phone on|off               (on needs --owner-approved)
          hb phone pair [--count 2] [--minutes 60] [--out DIR] --owner-approved
                              QR pictures of one-time pairing codes, for the owner to scan
          hb phone cancel               throw away every waiting pairing code

          hb project list               the owner's projects: state, next step, open checklist items
          hb project update NAME [--next "..."] [--state active|paused|shipped|idea]
          hb project add NAME [--folder PATH]   make sure the project you work on is in the dashboard
                              (folder = where you work; it sees nothing of agent chats until the owner chooses;
                              working from another folder, your own session is linked to it so you show on its page)
          hb project link NAME SESSION-ID --owner-approved
                              show an agent session on a project's page - only after the owner said yes in chat
          hb project access NAME none|track|read --owner-approved
                              what HashBoard may see of its agent chats - only after the owner said yes in chat
          hb screen ask "Press Sign in" [--window "part of the window title"] [--project NAME]
                              put a window that needs ONE click from the owner on their phone dashboard: they
                              see it live, tap the button, press Click, and it comes off. You never click it.
          hb screen status ID | hb screen list | hb screen cancel ID
          hb todo add "text" [--why presence|permission|verification|other] [--project NAME] [--note "..."]
                              something only the owner can do at the laptop (lands on their "For you" list)
                              --note = short steps ("1. ... 2. ..."), which he reads on his phone before he's back
          hb todo note ID "1. ... 2. ..."   set the steps on an item (replaces any there)
          hb todo list [--all] [--project NAME]
          hb todo done ID               mark it done (the first 4+ characters of its id)
          hb note add "text" [--title "..."] [--project NAME]
                              without --project, the project is the one your folder is in, else the focus project
          hb voice status               voice notes: hotkey, service, whether a key is saved (never the key)
          hb key list                   the API keys on the Keys page: where used, when rotated, when due
          hb key add NAME [--provider P] [--used-in "..."] [--rotated YYYY-MM-DD] [--every DAYS] [--warn DAYS] [--note "..."]
                              track a key's dates (never the key itself: anything that looks like one is refused)
                              --every = how long it lasts or how often to rotate it (90), --warn = days of warning (14)
          hb key rotated NAME [--on YYYY-MM-DD]   it was just rotated (or replaced): its reminder starts again

        attach/detach are for agents: the first attach starts the jiggler, the last detach stops it.
        Inside a Claude session the id is taken from the session, so attach and detach line up by themselves.

        Services marked "ask before starting" need the owner's OK. Starting one from here puts an Allow /
        Don't allow box on their screen and waits. If nobody answers, ask them in the chat; only if they say
        yes, run the same command again with --owner-approved.
        Services with a caution note are only stopped or restarted from here with --yes, after you have checked.
        For Jellyfin the note says who is watching right now (once the owner has saved a Jellyfin key).
        """;

    public async Task<IpcResponse> HandleAsync(IpcRequest req)
    {
        var a = CliArgs.Parse(req.Args, Switches);
        if (a.Word(0) == "night") return await HandleNight(a);
        if (a.Word(0) == "phone") return await HandlePhone(a, req);
        if (a.Word(0) == "media") return await HandleMedia(a);
        if (a.Word(0) == "vpn") return await HandleVpn(a, req);
        if (a.Word(0) == "ai") return await HandleAi(a, req);
        if (a.Word(0) == "setup") return await HandleSetup(a);
        if (a.Word(0) is "module" or "modules") return await HandleModule(a, req);
        if (a.Word(0) is "service" or "services") return await HandleService(a, req);
        // A module that waits before replying (kit 1.4): awaited here, so the window keeps going meanwhile.
        if (ModuleService.CommandIsAsync(req.Args) && await Modules.CommandAsync(req.Args, AgentLabel(req)) is ModuleReply mr)
            return new IpcResponse { Code = mr.Ok ? 0 : 1, Text = mr.Text };
        return Handle(req);
    }

    /// <summary>
    /// hb ai: Claude through the Anthropic key the owner saved in HashBoard. Programs that need Claude ask here instead of
    /// keeping a key of their own; HashBoard makes the call, so the key is never handed over. The owner's model, effort and
    /// monthly cap apply. Saving or moving the key is the owner's (--owner-approved).
    /// </summary>
    async Task<IpcResponse> HandleAi(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "": case "status":
            {
                var st = KitHost.AiStatus(this);
                int? days = st.KeyExpires is DateTime e ? (int)(e.Date - DateTime.Today).TotalDays : null;
                if (a.Has("json"))
                    return Ok(JsonSerializer.Serialize(new { ready = st.Ready, why = st.Why, hasKey = st.HasKey, enabled = st.Enabled, keyRejected = st.KeyRejected, model = st.Model, keyExpires = st.KeyExpires?.ToString("yyyy-MM-dd"), daysLeft = days, spentUsd = st.SpentUsd, capUsd = st.CapUsd }));
                return Ok((st.Ready ? "Claude is ready." : "Claude can't be used right now: " + st.Why)
                    + $" Model {st.Model}; this month ${st.SpentUsd:0.00} of ${st.CapUsd:0.00}."
                    + (st.KeyExpires is DateTime ke ? $" The key expires {ke:d MMM yyyy}." : ""));
            }
            case "ask":
            {
                var who = KitHost.CleanWho(a.Get("who") is { Length: > 0 } w ? w : AgentLabel(req));
                if (string.IsNullOrWhiteSpace(req.Input)) return Fail("Pipe the question in: hb ai ask --who NAME [--system TEXT] [--max N] [--json] --stdin");
                int max = int.TryParse(a.Get("max"), out var m) ? Math.Clamp(m, 0, 16000) : 0;
                var r = await KitHost.AiAsk(this, who, a.Get("system") ?? "", req.Input, max, CancellationToken.None);
                if (a.Has("json"))
                    return new IpcResponse { Code = r.Ok ? 0 : 1, Text = JsonSerializer.Serialize(new { ok = r.Ok, text = r.Text, why = r.Why, later = r.Later, model = r.Model, inputTokens = r.InputTokens, outputTokens = r.OutputTokens }) };
                return r.Ok ? Ok(r.Text) : Fail(r.Why);
            }
            case "key":
            {
                if (!a.Has("owner-approved"))
                    return Fail("Not done. Saving the Anthropic key is the owner's decision. Ask them in the chat; only if they say yes, run the same command again with --owner-approved.");
                if (a.Get("from-file") is not { Length: > 0 } file) return Fail("hb ai key --from-file PATH [--expires YYYY-MM-DD] --owner-approved   (the file holds just the key; it is read, never shown)");
                DateTime? expires = null;
                if (a.Get("expires") is { Length: > 0 } ex)
                {
                    if (!DateTime.TryParseExact(ex, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d)) return Fail("--expires is a date like 2027-03-31.");
                    expires = d;
                }
                if (Agent.ImportKeyFile(file, expires) is string why) return Fail(why);
                Notifier.Add("agent", "Your Anthropic key was saved from a file", $"Saved by an {AgentLabel(req)}, saying you approved it in chat. It is kept encrypted; modules use it through HashBoard.", toast: false);
                return Ok($"Saved (ends ...{Settings.Agent.KeyHint}{(expires is DateTime e2 ? $", expires {e2:d MMM yyyy}" : "")}). It is encrypted now; the file it came from can be emptied.");
            }
            default:
                return Fail("hb ai status [--json] | hb ai ask --who NAME [--system TEXT] [--max N] [--json] --stdin | hb ai key --from-file PATH [--expires YYYY-MM-DD] --owner-approved");
        }
    }

    /// <summary>
    /// hb vpn: what the VPN is doing; "need" for anything that has to go online through it (switches it on in
    /// automatic mode and waits). Switching it on or off and its settings are the owner's (--owner-approved).
    /// </summary>
    const string VpnOwnersCall = "Not done. This is the owner's decision. Ask them in the chat; only if they say yes, run the same command again with --owner-approved.";

    async Task<IpcResponse> HandleVpn(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        var v = Vpn;
        switch (a.Word(1))
        {
            case "": case "status":
                return Ok(a.Has("json") ? v.Json() : v.Describe());
            case "need":
            {
                var who = (a.Get("for") ?? "").Trim();
                if (who.Length == 0) who = AgentLabel(req);
                int wait = int.TryParse(a.Get("wait"), out var w) ? Math.Clamp(w, 0, 120) : 45;
                var (route, why) = await v.Control.NeedAsync(who, TimeSpan.FromSeconds(wait));
                v.Poke();
                if (route == null) return Fail(a.Has("json") ? JsonSerializer.Serialize(new { ok = false, why }) : "The VPN isn't available: " + why);
                return Ok(a.Has("json") ? v.Json(route) : $"The VPN is on ({v.Control.Last.Location}). Send this traffic through {v.Proxy} - only what goes through it uses the VPN.");
            }
            case "done":
            {
                var who = (a.Get("for") ?? "").Trim();
                if (who.Length == 0) who = AgentLabel(req);
                v.Control.Done(who);
                v.Poke();
                return Ok(a.Has("json") ? v.Json() : $"Noted: {who} has finished with the VPN. It goes off in about {VpnController.DoneGrace.TotalSeconds:0} seconds unless something else still needs it.");
            }
            case "check":
            {
                if (!v.Control.Up) return Fail("The VPN is off, so there's no route to check. " + v.Control.WhyDown());
                var p = await v.CheckAsync();
                return p == null ? Fail("The check couldn't run.") : (p.Ok ? Ok(p.Detail) : Fail(p.Detail));
            }
            case "locations":
            {
                if (a.Has("fresh")) { v.LoadLocations(true); await Task.Delay(3000); }
                var rows = v.Pickable();
                if (rows.Count == 0) return Fail("No locations yet" + (v.LocationsProblem.Length > 0 ? ": " + v.LocationsProblem : "."));
                return Ok(string.Join("\n", rows.Select(l => $"{l.City} ({l.Country}){(l.Pro ? "  - Pro" : "")}{(l.City == v.Control.Settings.Location ? "  <- chosen" : "")}")));
            }
            case "on":
            {
                if (!a.Has("owner-approved")) return Fail(VpnOwnersCall);
                var loc = a.Get("location");
                if (loc != null && !v.Locations.Any(l => l.Value.Equals(loc, StringComparison.OrdinalIgnoreCase)))
                    return Fail($"\"{loc}\" isn't one of Windscribe's locations (hb vpn locations).");
                var (ok, text) = await v.ConnectAsync(loc);
                if (ok) Notifier.Add("vpn", "The VPN was switched on by an " + AgentLabel(req), "Saying you approved it in chat. It stays on until you switch it off.", toast: false);
                return ok ? Ok(text + " It is the owner's connection now: it stays on until switched off.") : Fail(text);
            }
            case "off":
            {
                if (!a.Has("owner-approved")) return Fail(VpnOwnersCall);
                var (ok, text) = await v.DisconnectAsync();
                if (ok) Notifier.Add("vpn", "The VPN was switched off by an " + AgentLabel(req), "Saying you approved it in chat. It stays off until something needs it.", toast: false);
                return ok ? Ok(text) : Fail(text);
            }
            case "set":
            {
                if (!a.Has("owner-approved")) return Fail(VpnOwnersCall);
                var s = Settings.Vpn; var changed = new List<string>();
                if (a.Get("provider") is string pv)
                {
                    pv = pv.Trim().ToLowerInvariant();
                    if (!VpnSettings.Providers.Contains(pv)) return Fail("--provider is windscribe, adapter or none.");
                    s.Provider = pv; changed.Add("provider " + pv);
                }
                if (a.Get("location") is string loc)
                {
                    var hit = v.Locations.FirstOrDefault(l => l.Value.Equals(loc.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (hit == null) return Fail($"\"{loc}\" isn't one of Windscribe's locations (hb vpn locations).");
                    s.Location = hit.Value; changed.Add("location " + hit.Value);
                }
                if (a.Get("linger") is string lg)
                {
                    if (!int.TryParse(lg, out var m) || !VpnSettings.LingerChoices.Contains(m)) return Fail("--linger is 5, 10, 30 or 60 (minutes).");
                    s.LingerMinutes = m; changed.Add($"off after {m} min unused");
                }
                if (a.Get("adapter") is string ad) { s.Adapter = ad.Trim(); changed.Add("adapter \"" + s.Adapter + "\""); }
                bool? auto = a.Get("auto")?.Trim().ToLowerInvariant() switch { "on" => true, "off" => false, null => null, _ => (bool?)null };
                if (a.Get("auto") != null && auto == null) return Fail("--auto is on or off.");
                if (changed.Count == 0 && auto == null) return Fail("Nothing to change. Use: hb vpn set [--location CITY] [--auto on|off] [--linger 5|10|30|60] [--provider ...] [--adapter NAME] --owner-approved");
                if (auto is bool au) { v.SetAutomatic(au); changed.Add("automatic " + (au ? "on" : "off")); }
                else v.SaveSettings();
                Notifier.Add("vpn", "VPN settings were changed by an " + AgentLabel(req), string.Join("; ", changed) + ". Saying you approved it in chat.", toast: false);
                return Ok("Saved: " + string.Join("; ", changed) + ".");
            }
            default:
                return Fail("Use: hb vpn [status] [--json] | hb vpn need --for NAME [--wait 45] | hb vpn done --for NAME | hb vpn check | hb vpn locations | hb vpn on|off|set ... --owner-approved");
        }
    }

    /// <summary>
    /// hb media status | open: the media server setup's checks as text, or its window on the PC. Agents never run the
    /// fixes: the admin ones need the owner's OK in a Windows prompt, and the rest are his buttons in the window.
    /// </summary>
    async Task<IpcResponse> HandleMedia(CliArgs a)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "": case "status":
            {
                var report = MediaSetupService.Describe(await MediaSetupService.CheckAsync(this));
                await Watching.RefreshAsync();
                return Ok(report + "\n\nWho's watching: " + Watching.Describe(DateTime.Now));
            }
            case "watching":
            {
                await Watching.RefreshAsync();
                return Ok(Watching.Describe(DateTime.Now));
            }
            case "library":
            {
                var (lc, lb) = await Watching.GetAsync("/Library/VirtualFolders");
                if (lc != 200) return Fail("HashBoard can't read Jellyfin's library: " + (lc == 0 ? lb : $"Jellyfin answered {lc}") + ".");
                var libs = JellyfinWatch.ParseLibraries(lb);
                var (cc, cb) = await Watching.GetAsync("/Items/Counts");
                var counts = cc == 200 ? JellyfinWatch.ParseCounts(cb) : new();
                var lines = new List<string> { counts.Count > 0 ? string.Join(", ", counts.Select(c => $"{c.Count:N0} {c.Label}")) : $"(no counts: Jellyfin answered {cc})" };
                foreach (var l in libs) lines.Add($"{l.Name} ({l.Kind}): " + (l.Folders.Count == 0 ? "no folders" : string.Join(", ", l.Folders)));
                return Ok(string.Join("\n", lines));
            }
            case "open":
                ShowWindow();
                Pages.SetupWindow.Open(Setup.Find("media"), Application.Current.MainWindow);
                return Ok("The media setup window is open on the PC. The fixes are the owner's: its buttons, and one Windows prompt for the firewall.");
            default: return Fail("Use: hb media status | hb media watching | hb media library | hb media open");
        }
    }

    /// <summary>hb setup list | status ID | open ID: every setup guide's checks as text, or its window on the PC (the fixes are the owner's).</summary>
    async Task<IpcResponse> HandleSetup(CliArgs a)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        var guides = Setup.All;
        switch (a.Word(1))
        {
            case "": case "list":
                return Ok(string.Join("\n", guides.Select(g => $"{g.Id,-12} {g.Title}" + (g.CheckedAt == default ? "  (not checked yet)" : g.NeedsAttention ? "  - needs attention" : "  - fine"))));
            case "status": case "open":
            {
                var g = Setup.Find(a.Word(2));
                if (g == null) return Fail($"There's no setup guide called \"{a.Word(2)}\". hb setup list shows them.");
                if (a.Word(1) == "open")
                {
                    ShowWindow();
                    Pages.SetupWindow.Open(g, Application.Current.MainWindow);
                    return Ok($"{g.Title} is open on the PC. The fixes are the owner's: its buttons, and one Windows prompt for anything needing admin rights.");
                }
                await g.RefreshAsync();
                g.RaiseRefreshed();
                return Ok($"{g.Title} (checked {g.CheckedAt:HH:mm:ss}):\n" + g.Describe());
            }
            default: return Fail("Use: hb setup list | hb setup status ID | hb setup open ID");
        }
    }

    /// <summary>
    /// hb module ...: agents can see what's installed and offered, check the sources, and publish the owner's own module
    /// builds to his sources. Installing, updating and removing are the owner's, on the Modules page.
    /// </summary>
    async Task<IpcResponse> HandleModule(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "": case "list":
            {
                var lines = ModuleLoader.Loaded.Select(m =>
                {
                    var v = ModuleStore.InstalledVersion(m.Info.Id);
                    var offer = Store.FindOffer(m.Info.Id);
                    bool newer = offer != null && v is { Length: > 0 } && ModuleSourceRules.CompareVersions(offer.Module.Version, v) > 0;
                    return $"{m.Info.Id,-12} {m.Info.Name} {v}  {(Modules.IsAdded(m.Info.Id) ? "added" : "not added")}"
                        + (offer != null ? $"  from {offer.Source.Name}" : "  (not from a source)") + (newer ? $"  - update to {offer!.Module.Version}" : "")
                        + (Store.Pending.Contains(m.Info.Id) ? "  - changes at the next start" : "");
                }).ToList();
                if (lines.Count == 0) lines.Add("No modules are installed.");
                var waiting = Store.Offers().Where(o => ModuleStore.InstalledVersion(o.Module.Id) == null).ToList();
                if (waiting.Count > 0) lines.Add("\nOffered, not installed: " + string.Join(", ", waiting.Select(o => $"{o.Module.Name} {o.Module.Version}")));
                if (ModuleLoader.Problems.Count > 0) lines.Add("\nProblems:\n  " + string.Join("\n  ", ModuleLoader.Problems));
                return Ok(string.Join("\n", lines));
            }
            case "sources":
                return Ok(Store.Sources.Count == 0 ? "No module sources yet." : string.Join("\n", Store.Sources.Select(s =>
                    $"{s.Name}{(s.Official ? " (official)" : "")}\n    {s.Location}\n    key {ModuleSourceRules.Fingerprint(s.Key)}"
                    + (s.LastRead is { } r ? $"\n    read {TimeText.Relative(r, DateTime.Now)}" : "") + (s.LastError.Length > 0 ? $"\n    problem: {s.LastError}" : ""))));
            case "check": return Ok(await Store.CheckAsync(announce: false));
            case "key":
            {
                using var key = Store.SigningKey(out bool made);
                var pub = ModuleSourceRules.PublicKey(key);
                return Ok($"{(made ? "Made a new signing key for this PC." : "This PC's signing key:")}\n  public key {pub}\n  fingerprint {ModuleSourceRules.Fingerprint(pub)}\nThe private half stays encrypted in HashBoard's data folder.");
            }
            case "publish":
            {
                // hb module publish "build folder" --source "source folder" [--name "Source name"]
                var build = string.Join(" ", a.Words.Skip(2)).Trim().Trim('"');
                var source = a.Get("source")?.Trim().Trim('"');
                if (build.Length == 0 || string.IsNullOrEmpty(source)) return Fail("Use: hb module publish \"module build folder\" --source \"source folder\" [--name \"Source name\"]");
                if (!Directory.Exists(build)) return Fail($"There's no folder at {build}.");
                try { return Ok(Store.Publish(Path.GetFullPath(build), Path.GetFullPath(source), a.Get("name") ?? "HashBoard modules")); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
                { return Fail("It couldn't be published: " + ex.Message); }
            }
            case "source":
            {
                // Adding a source is a trust decision: the owner's, on the Modules page, or here only after he said yes in chat.
                if (a.Word(2) != "add") return Fail("Use: hb module source add \"https://... or folder\" --owner-approved   (the Modules page is the usual way)");
                if (!a.Has("owner-approved")) return Fail("Trusting a module source is the owner's decision (the Modules page). Only if he said yes in chat to this source, run it again with --owner-approved.");
                var location = string.Join(" ", a.Words.Skip(3)).Trim().Trim('"');
                var (idx, fp, err) = await Store.PreviewAsync(location);
                if (idx == null) return Fail("It can't be added: " + err);
                var s = Store.AddSource(location, idx);
                Notifier.Add("modules", $"Module source added: {s.Name}", $"Added by an {AgentLabel(req)}, with your OK. Key {fp}. Remove it on the Modules page if that's wrong.", toast: false);
                return Ok($"Added \"{s.Name}\" ({idx.Modules.Count} module{(idx.Modules.Count == 1 ? "" : "s")}), key {fp}.");
            }
            case "install": case "update": case "remove": case "uninstall": case "rollback":
                return Fail("Installing, updating, rolling back and removing modules are the owner's, on the Modules page (HashBoard asks for a restart afterwards).");
            default: return Fail("Use: hb module list | hb module sources | hb module check | hb module key | hb module publish \"build\" --source \"folder\"");
        }
    }

    /// <summary>Restarts HashBoard and brings it back exactly as it was (window or tray, same page). Services keep running; the jiggler carries on.</summary>
    public void RestartRestore()
    {
        if (Application.Current.MainWindow is MainWindow mw) WindowMemory.Save(mw);
        var exe = Environment.ProcessPath ?? "";
        Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c ping -n 5 127.0.0.1 >nul & start \"\" \"{exe}\" --restore")
            { UseShellExecute = false, CreateNoWindow = true });
        App.Quitting = true;
        Application.Current.Shutdown();
    }

    /// <summary>hb night ... : scripts list, a timed preview, and a self-check of where the overlays land.</summary>
    async Task<IpcResponse> HandleNight(CliArgs a)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "": case "scripts":
            {
                var scripts = Night.LoadScripts();
                return Ok($"{scripts.Count} night-mode script(s) in {Night.ScriptsDir}\n" + string.Join("\n", scripts.Select(s => $"  {s.Name}{(s.Dual ? "  (two-screen)" : "")}")));
            }
            case "preview": case "check":
            {
                if (Night.Active) return Fail("Night mode is already showing.");
                double seconds = a.Word(1) == "check" ? 2 : 20;
                if (a.Get("seconds") is string ss && (!double.TryParse(ss, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out seconds) || seconds <= 0 || seconds > 600))
                    return Fail($"Can't read --seconds \"{ss}\" (use 1 to 600).");
                Night.Start(preview: true, forceScript: a.Get("script"));
                if (!Night.Active) return Fail("Night mode did not start. See hashboard.log.");
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                var seen = Night.Describe();
                bool closedEarly = !Night.Active;
                Night.Stop();
                var sb = new StringBuilder();
                sb.AppendLine(closedEarly ? "Night mode was closed by a key or click before the time was up." : $"Night mode showed for {seconds:0.#}s on {seen.Count} screen(s), then closed.");
                bool allExact = seen.Count > 0;
                foreach (var s in seen)
                {
                    bool exact = s.Monitor == s.Window;
                    allExact &= exact;
                    sb.AppendLine($"  {(s.Primary ? "primary  " : "secondary")} monitor {s.Monitor.Width}x{s.Monitor.Height} at {s.Monitor.X},{s.Monitor.Y}: overlay {(exact ? "covers it exactly" : $"is at {s.Window.X},{s.Window.Y} size {s.Window.Width}x{s.Window.Height} - NOT exact")}, playing \"{s.Playing}\", {s.Lines} line(s) drawn");
                }
                return closedEarly || allExact ? Ok(sb.ToString().TrimEnd()) : Fail(sb.ToString().TrimEnd());
            }
            default: return Fail("Use: hb night scripts | hb night preview [--script NAME] [--seconds 20] | hb night check");
        }
    }

    async Task<IpcResponse> HandleService(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        string verb = a.Word(1);
        if (verb is "" or "list" or "status") return Ok(ServiceListText());

        string folder = string.IsNullOrEmpty(req.Cwd) ? "" : Path.GetFileName(req.Cwd.TrimEnd('\\', '/'));
        string session = string.IsNullOrEmpty(req.SessionId) ? "" : req.SessionId.Length > 8 ? req.SessionId[..8] : req.SessionId;
        string who = "Asked by an agent" + (folder.Length > 0 ? $" working in \"{folder}\"" : "") + (session.Length > 0 ? $" (session {session})" : "") + ".";

        // Services marked "ask before starting": the owner decides, either on screen or (if they are away) in the chat.
        async Task<string?> Permit(IReadOnlyCollection<string> locked, string action)
        {
            if (locked.Count == 0) return null;
            string list = string.Join(" and ", locked.Select(n => $"\"{n}\""));
            if (a.Has("owner-approved"))
            {
                Notifier.Add("service", $"An agent is about to {action} {list}, saying you approved it in chat", who, toast: false);
                return null;
            }
            int seconds = PromptSeconds;
            bool? answer = await AskPermission($"Let an agent {action} {list}?",
                $"{(locked.Count == 1 ? "It is" : "They are")} marked \"ask before starting\", so it is your call.", who, seconds);
            if (answer == true)
            {
                Notifier.Add("service", $"You allowed an agent to {action} {list}", who, toast: false);
                return null;
            }
            if (answer == false)
            {
                Notifier.Add("service", $"You refused an agent's request to {action} {list}", who, toast: false);
                return $"Not done. The owner was asked on screen and said no. Do not retry without talking to them.";
            }
            Notifier.Add("service", $"An agent asked to {action} {list} and nobody answered", who);
            return $"Not done. The owner was asked on screen and did not answer within {seconds} seconds (they may be away from the PC).\n"
                 + "Ask them in the chat. Only if they say yes, run the same command again with --owner-approved.";
        }

        if (verb == "pause-all")
        {
            var now = DateTime.Now;
            var running = Services.Running();
            if (running.Count == 0)
                return Ok(Services.Paused is PauseState already
                    ? $"Nothing is running. {already.Services.Count} service(s) are paused {PauseRules.Describe(already, now)}."
                    : "Nothing is running, so there is nothing to pause.");
            DateTime? resumeAt = null;
            if (a.Get("for") is string f)
            {
                if (!DurationParser.TryParse(f, out var span) || span > TimeSpan.FromDays(7)) return Fail($"Can't read --for \"{f}\" (e.g. 45m, 1h, 2h30m; a week at most).");
                resumeAt = now + span;
            }
            else if (a.Get("until") is string u)
            {
                if (!UntilParser.TryParse(u, now, out var at)) return Fail($"Can't read --until \"{u}\" (24-hour HH:mm, e.g. 22:30).");
                resumeAt = at;
            }
            if (running.Contains(MediaSetupService.JellyfinService(this)!)) await Watching.RefreshAsync();
            var careful = running.Select(r => (r, c: CautionFor(r))).Where(x => x.c.Length > 0).ToList();
            if (careful.Count > 0 && !a.Has("yes"))
                return Fail("Not done. These have a caution note:\n" + string.Join("\n", careful.Select(x => $"  {x.r.Def.Name}: {x.c}"))
                    + "\nCheck them first, then run the same command with --yes.");
            var stopped = await Services.PauseAll(resumeAt);
            string back = Services.Paused is PauseState p ? PauseRules.Comeback(p, DateTime.Now) : "when you resume them";
            Notifier.Add("service", $"An agent paused {stopped.Count} service{(stopped.Count == 1 ? "" : "s")}", $"{string.Join(", ", stopped.Select(s => s.Def.Name))}. They start again {back}. {who}", toast: false);
            return Ok($"Paused {stopped.Count}: {string.Join(", ", stopped.Select(s => s.Def.Name))}. They start again {back}.\nStart them sooner with: hb service resume-all");
        }
        if (verb == "resume-all")
        {
            if (Services.Paused == null) return Ok("Nothing is paused.");
            if (await Permit(Services.PausedAskFirst(), "start") is string refusal) return Fail(refusal);
            var names = Services.PausedItems().Select(s => s.Def.Name).ToList();
            var problems = Services.ResumeAll();
            Notifier.Add("service", "An agent ended the pause", $"{string.Join(", ", names)}. {who}", toast: false);
            return problems.Count == 0 ? Ok($"Starting again: {string.Join(", ", names)}.") : Fail("Some did not start:\n" + string.Join("\n", problems));
        }

        string name = string.Join(" ", a.Words.Skip(2));
        if (name.Length == 0) return Fail($"Say which service: hb service {verb} NAME\n\n{ServiceListText()}");

        if (verb == "add")
        {
            if (string.IsNullOrWhiteSpace(a.Get("command"))) return Fail("Give the command that starts it: hb service add NAME --command \"...\"");
            var def = new ServiceDef
            {
                Name = name,
                Command = a.Get("command")!.Trim(),
                WorkingDir = (a.Get("folder") ?? "").Trim().Trim('"'),
                Group = (a.Get("group") ?? "").Trim(),
                HealthUrl = (a.Get("health") ?? "").Trim(),
                OpenUrl = (a.Get("open") ?? "").Trim(),
                DependsOn = (a.Get("after") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                Environment = string.Join("\n", (a.Get("env") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
                Caution = (a.Get("caution") ?? "").Trim(),
                AskBeforeStart = a.Has("ask"),
                AutoStart = a.Has("auto"),
            };
            if (def.WorkingDir.Length > 0 && !Directory.Exists(def.WorkingDir)) return Fail($"That folder doesn't exist: {def.WorkingDir}");
            var addError = Services.Save(def);
            if (addError != null) return Fail(addError);
            Notifier.Add("service", $"Service \"{def.Name}\" was added by an agent", $"{def.Command}. {who}", toast: false);
            return Ok($"Added \"{def.Name}\". It is not started; use: hb service start {def.Name}");
        }

        var rt = Services.Find(name);
        if (rt == null) return Fail($"There is no service called \"{name}\".\n\n{ServiceListText()}");
        var d = rt.Def;
        bool up = ServiceRules.IsUp(rt.State);
        // Jellyfin: ask who is watching right now, so the warning is up to date.
        if (verb is "stop" or "restart" && up && MediaSetupService.JellyfinService(this) == rt) await Watching.RefreshAsync();
        string caution = CautionFor(rt);
        string Caution() => $"Not done. \"{d.Name}\" has a caution note: {caution}\nCheck that first, then run the same command with --yes.";

        switch (verb)
        {
            case "start":
            {
                if (up) return Ok($"\"{d.Name}\" is already running.");
                if (await Permit(Services.LockedToStart(rt), "start") is string refusal) return Fail(refusal);
                var err = Services.StartService(rt);
                return err != null ? Fail(err) : Ok($"Started \"{d.Name}\". State: {ServiceRules.StateText(rt.State)}.");
            }
            case "stop":
            {
                if (rt.State is ServiceState.Stopped or ServiceState.Finished or ServiceState.Crashed) return Ok($"\"{d.Name}\" is not running.");
                if (caution.Length > 0 && !a.Has("yes")) return Fail(Caution());
                await Services.StopService(rt);
                return Ok($"Stopped \"{d.Name}\"{(rt.Detail.Length > 0 ? $" ({rt.Detail})" : "")}.");
            }
            case "restart":
            {
                if (up && caution.Length > 0 && !a.Has("yes")) return Fail(Caution());
                var locked = Services.LockedToStart(rt);
                if (d.AskBeforeStart && !locked.Contains(d.Name)) locked.Add(d.Name);
                if (await Permit(locked, "restart") is string refusal) return Fail(refusal);
                var err = await Services.RestartService(rt);
                return err != null ? Fail(err) : Ok($"Restarted \"{d.Name}\". State: {ServiceRules.StateText(rt.State)}.");
            }
            case "set":
            {
                // HTTPS on the tailnet changes who can reach it, so switching it on is the owner's decision.
                if (a.Get("https") is string hs)
                {
                    var v = hs.Trim().ToLowerInvariant();
                    if (v is not ("on" or "off")) return Fail("--https needs on or off.");
                    if (v == "on" && !a.Has("owner-approved")) return Fail("Not done. Who can reach a service is the owner's decision. Ask them in the chat; only if they say yes, run the same command again with --owner-approved.");
                    var (httpsOk, httpsText) = await Services.SetTailnetHttps(rt, v == "on");
                    if (!httpsOk) return Fail(httpsText);
                    Notifier.Add("service", $"\"{d.Name}\": HTTPS on the tailnet {v} ({AgentLabel(req)})", httpsText + (v == "on" ? " Saying you approved it in chat." : ""), toast: false);
                    return Ok($"\"{d.Name}\": {httpsText}");
                }
                // Simple settings only. What protects you - "ask before starting" and caution notes - is changed at the window.
                var copy = System.Text.Json.JsonSerializer.Deserialize<ServiceDef>(System.Text.Json.JsonSerializer.Serialize(d))!;
                var changed = new List<string>();
                bool? OnOff(string opt)
                {
                    var v = a.Get(opt)?.Trim().ToLowerInvariant();
                    return v is "on" or "yes" or "true" ? true : v is "off" or "no" or "false" ? false : null;
                }
                foreach (var opt in new[] { "autostart", "restart" })
                    if (a.Has(opt) && OnOff(opt) == null) return Fail($"--{opt} needs on or off.");
                if (OnOff("autostart") is bool auto) { copy.AutoStart = auto; changed.Add($"start with HashBoard = {(auto ? "on" : "off")}"); }
                if (OnOff("restart") is bool restart) { copy.RestartOnCrash = restart; changed.Add($"restart after a crash = {(restart ? "on" : "off")}"); }
                if (a.Get("max-restarts") is string mr) { if (!int.TryParse(mr, out int n)) return Fail($"Can't read --max-restarts \"{mr}\"."); copy.MaxRestarts = n; changed.Add($"restart at most {n} times in ten minutes"); }
                if (a.Get("stop-wait") is string sw) { if (!int.TryParse(sw, out int n)) return Fail($"Can't read --stop-wait \"{sw}\"."); copy.StopTimeoutSeconds = n; changed.Add($"wait {n}s when stopping"); }
                if (a.Get("health") is string hu) { copy.HealthUrl = hu.Trim(); changed.Add("health check address"); }
                if (a.Get("open") is string ou) { copy.OpenUrl = ou.Trim(); changed.Add("Open address"); }
                if (a.Get("group") is string gr) { copy.Group = gr.Trim(); changed.Add($"group = {gr.Trim()}"); }
                if (a.Get("progress") is string pu)
                {
                    var p = pu.Trim();
                    if (p.Equals("off", StringComparison.OrdinalIgnoreCase)) p = "";
                    if (p.Length > 0 && !TaskFeed.IsLocal(p)) return Fail("--progress needs an address on this PC (http://127.0.0.1:PORT/...), or off.");
                    copy.ProgressUrl = p;
                    changed.Add(p.Length > 0 ? "progress address (what it is doing shows on the phone under Running now)" : "no progress address");
                }
                if (changed.Count == 0) return Fail("Nothing to change. Use: hb service set NAME [--autostart on|off] [--restart on|off] [--max-restarts N] [--stop-wait N] [--health URL] [--open URL] [--group G] [--progress URL|off]");
                var setError = Services.Save(copy);
                if (setError != null) return Fail(setError);
                Notifier.Add("service", $"Settings of \"{d.Name}\" were changed by an agent", string.Join("; ", changed) + ". " + who, toast: false);
                return Ok($"\"{d.Name}\": {string.Join("; ", changed)}." + (up ? " It keeps running; nothing was restarted." : ""));
            }
            case "logs": case "log":
            {
                int lines = 50;
                if (a.Get("lines") is string ls && (!int.TryParse(ls, out lines) || lines < 1)) return Fail($"Can't read --lines \"{ls}\".");
                var text = Services.TailLog(rt, lines, a.Get("search"));
                string head = $"[{d.Name}] {ServiceRules.StateText(rt.State)}{(rt.Detail.Length > 0 ? " - " + rt.Detail : "")}"
                            + (rt.LastExitCode is int code && !up ? $" (last exit code {code})" : "") + $"\n[log file] {rt.LogPath}\n";
                return Ok(head + (text.Length == 0 ? "(nothing to show)" : text));
            }
            default: return Fail($"Unknown service command \"{verb}\".\n\n{Help}");
        }
    }

    string ServiceListText()
    {
        if (Services.Items.Count == 0) return "No services set up yet.";
        var now = DateTime.Now;
        var sb = new StringBuilder();
        foreach (var g in Services.Items.GroupBy(i => string.IsNullOrWhiteSpace(i.Def.Group) ? "(no group)" : i.Def.Group.Trim()))
        {
            sb.AppendLine(g.Key);
            foreach (var i in g)
            {
                string extra = ServiceRules.IsUp(i.State) && i.StartedAt is DateTime s ? $"up {ServiceRules.Uptime(now - s)}" : i.Detail;
                int port = ServiceRules.Port(i.Def);
                sb.AppendLine($"  {i.Def.Name,-24} {ServiceRules.StateText(i.State),-14} {(port > 0 ? ":" + port : ""),-7} {extra}".TrimEnd());
            }
        }
        if (Services.Paused is PauseState p)
            sb.AppendLine($"\nPaused {PauseRules.Describe(p, now)}: {string.Join(", ", Services.PausedItems().Select(s => s.Def.Name))}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// hb phone status | on | off | pair | cancel : the phone dashboard. Turning it on and making pairing codes are the
    /// owner's decisions, so an agent needs --owner-approved (after asking in chat), and making codes always notifies.
    /// </summary>
    async Task<IpcResponse> HandlePhone(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        var cfg = Settings.Phone;
        const string AskFirst = "Not done. This is the owner's decision. Ask them in the chat; only if they say yes, run the same command again with --owner-approved.";
        switch (a.Word(1))
        {
            case "": case "status":
            {
                var now = DateTime.Now;
                string reach = "";
                if (cfg.Enabled && Phone.Running)
                {
                    // Asking Tailscale can take a moment, so it runs off the UI thread.
                    var port = Phone.Port;
                    var (serving, dns, why) = await Task.Run(() =>
                    {
                        var name = Tailscale.DnsName(out var w);
                        return (Tailscale.Serving(port), name, w);
                    });
                    reach = serving && dns != null ? $"https://{dns}:{port} (your tailnet only)"
                          : serving ? "shared on the tailnet, but Tailscale is not connected: " + why
                          : "this PC only (not shared on the tailnet)";
                }
                var lines = new List<string>
                {
                    $"phone dashboard  {(!cfg.Enabled ? "off" : Phone.Running ? $"on, 127.0.0.1:{Phone.Port}" : "on but not listening: " + Phone.Error)}",
                    $"reachable at     {(reach.Length > 0 ? reach : "nowhere (the dashboard is not listening)")}",
                    $"pairing codes    {Phone.Pairing.Waiting(now)} waiting" + (Phone.Pairing.CodeExpires is DateTime ex && ex > now ? $", until {ex:HH:mm}" : ""),
                    $"paired           {(Phone.Book.Phones.Count == 0 ? "none" : string.Join(", ", Phone.Book.Phones.Select(p => p.Name + (p.LastSeen is DateTime s ? $" (last used {TimeText.Relative(s, now)})" : ""))))}",
                };
                return Ok(string.Join("\n", lines));
            }
            case "on":
                if (!a.Has("owner-approved")) return Fail(AskFirst);
                cfg.Enabled = true; SaveSettings(); Phone.Start();
                Notifier.Add("phone", "The phone dashboard was switched on by an " + AgentLabel(req), "Saying you approved it in chat. It listens on this PC only.", toast: false);
                return Phone.Running ? Ok($"On, listening on 127.0.0.1:{Phone.Port}.") : Fail("Switched on, but it is not listening: " + Phone.Error);
            case "off":
                cfg.Enabled = false; SaveSettings(); Phone.Stop();
                return Ok("Off. Nothing is listening.");
            case "cancel":
                Phone.Pairing.Cancel();
                return Ok("Every waiting pairing code was thrown away.");
            case "pair":
            {
                if (!a.Has("owner-approved")) return Fail(AskFirst);
                if (!Phone.Running) return Fail("The phone dashboard is off. Switch it on first (Settings > Phone, or hb phone on).");
                int count = 1, minutes = 10;
                if (a.Get("count") is string cs && (!int.TryParse(cs, out count) || count < 1 || count > PhonePairing.MaxCodes)) return Fail($"--count is 1 to {PhonePairing.MaxCodes}.");
                if (a.Get("minutes") is string ms && (!int.TryParse(ms, out minutes) || minutes < 1 || minutes > PhonePairing.MaxLife.TotalMinutes)) return Fail($"--minutes is 1 to {PhonePairing.MaxLife.TotalMinutes}.");
                var outDir = (a.Get("out") ?? AppPaths.File("pairing")).Trim().Trim('"');
                int port = Phone.Port;
                var (dns, why, serving) = await Task.Run(() => { var d = Tailscale.DnsName(out var w); return (d, w, d != null && Tailscale.Serving(port)); });
                if (dns == null) return Fail("Tailscale isn't ready: " + why);
                if (!serving) return Fail($"Your phone can't reach the dashboard yet: tailnet access is off (Settings > Phone > Make it reachable, or tailscale serve --bg --https={port} http://127.0.0.1:{port}).");
                var now = DateTime.Now;
                var made = new List<string>();
                for (int i = 1; i <= count; i++)
                {
                    var code = Phone.Pairing.NewCode(now, TimeSpan.FromMinutes(minutes));
                    var url = $"https://{dns}:{port}/pair#{code}";
                    var file = Path.Combine(outDir, count == 1 ? "hashboard-pair.png" : $"hashboard-pair-{i}.png");
                    try { QrImage.SavePng(QrCode.Encode(url), $"HashBoard pairing code {i} of {count}\nWorks once, until {now.AddMinutes(minutes):HH:mm}", file); }
                    catch (Exception ex) { return Fail("Could not save the picture: " + ex.Message); }
                    made.Add(file);
                }
                Notifier.Add("phone", $"{count} phone pairing code{(count == 1 ? " was" : "s were")} made by an {AgentLabel(req)}",
                    $"Saying you asked for them in chat. Each works once, until {now.AddMinutes(minutes):HH:mm}. If this wasn't you: Settings > Phone > Cancel pairing codes.");
                Log.Write($"phone: {count} pairing code(s) made by an agent, valid {minutes} min");
                return Ok($"{count} pairing code{(count == 1 ? "" : "s")}, each works once, until {now.AddMinutes(minutes):HH:mm}:\n" + string.Join("\n", made));
            }
            default: return Fail("Use: hb phone status | on --owner-approved | off | pair [--count 2] [--minutes 60] [--out DIR] --owner-approved | cancel");
        }
    }

    /// <summary>"agent in HashBoard (1b0fb5e5)": which agent did it, from the folder it works in and its session.</summary>
    static string AgentLabel(IpcRequest req)
    {
        string folder = string.IsNullOrEmpty(req.Cwd) ? "" : Path.GetFileName(req.Cwd.TrimEnd('\\', '/'));
        string session = string.IsNullOrEmpty(req.SessionId) ? "" : req.SessionId.Length > 8 ? req.SessionId[..8] : req.SessionId;
        return "agent" + (folder.Length > 0 ? $" in {folder}" : "") + (session.Length > 0 ? $" ({session})" : "");
    }

    /// <summary>
    /// The agent announcing a project from a folder outside it (e.g. started in D:\Projects, working in
    /// D:\Projects\trading-tool) links its own session to it, so it shows on the project's page. Only its own session,
    /// never one it was told to "not this project", and reading still follows the project's access. Returns what to
    /// tell the agent, or "" if nothing was needed.
    /// </summary>
    string LinkCaller(Project p, IpcRequest req)
    {
        if (!Guid.TryParse(req.SessionId, out var sid)) return "";
        string key = "claude:" + sid.ToString("D");
        if (p.Sessions.Any(s => s.Key == key)) return "";
        if (!string.IsNullOrEmpty(req.Cwd) && p.Folders.Any(f => ProjectRules.Covers(f, req.Cwd))) return "";   // its folder finds it anyway
        p.Sessions.Add(new SessionLink { Key = key });
        if (Projects.Save(p) is string) return "";
        Sessions.ScanSoon();
        return "Your session is linked to it, so you show on its page.";
    }

    /// <summary>hb project list | update NAME : HashBoard's own project data only. Never anything from a session.</summary>
    IpcResponse HandleProject(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "": case "list":
            {
                if (Projects.Items.Count == 0) return Ok("No projects yet. The owner adds them on the Projects page.");
                var focus = Projects.Focus;
                var lines = Projects.Items.Select(p =>
                {
                    int open = Projects.Todos.Count(t => t.ProjectId == p.Id && t.Done == null);
                    string chats = p.Access switch { SessionAccess.Track => "chats: track", SessionAccess.AgentRead => "chats: read", _ => "chats: none" };
                    return $"{(p == focus ? "* " : "  ")}{p.Name,-26} {ProjectRules.StateText(p.State),-8} {chats,-13} {(open > 0 ? $"{open} for you" : ""),-10} "
                        + (p.NextStep.Length > 0 ? "next: " + p.NextStep : "");
                });
                return Ok(string.Join("\n", lines).TrimEnd() + (focus != null ? "\n\n* = the project in focus" : ""));
            }
            case "update":
            {
                string name = string.Join(" ", a.Words.Skip(2));
                var p = Projects.Find(name);
                if (p == null) return Fail($"There is no project called \"{name}\". hb project list shows them.");
                var changed = new List<string>();
                if (a.Get("next") is string next) { p.NextStep = next.Trim(); changed.Add(next.Trim().Length > 0 ? $"next step = {next.Trim()}" : "next step cleared"); }
                if (a.Get("state") is string st)
                {
                    if (!ProjectRules.TryParseState(st, out var state)) return Fail($"Can't read --state \"{st}\" (active, paused, shipped or idea).");
                    p.State = state; changed.Add("state = " + ProjectRules.StateText(state));
                }
                if (changed.Count == 0) return Fail("Nothing to change. Use: hb project update NAME [--next \"...\"] [--state active|paused|shipped|idea]");
                var error = Projects.Save(p);
                if (error != null) return Fail(error);
                Notifier.Add("project", $"{p.Name}: {string.Join("; ", changed)}", "Changed by an " + AgentLabel(req) + ".", toast: false);
                return Ok($"{p.Name}: {string.Join("; ", changed)}.");
            }
            case "add":
            {
                // An agent makes sure the project it works on is in the dashboard. It never chooses what HashBoard may
                // see of the agent chats: a new project starts at Nothing, and choosing is put on the owner's checklist.
                string name = string.Join(" ", a.Words.Skip(2)).Trim();
                string rawFolder = (a.Get("folder") ?? req.Cwd ?? "").Trim().Trim('"');
                if (name.Length == 0) return Fail("Give the project's name: hb project add NAME [--folder PATH] (the folder defaults to the one you are working in).");
                if (rawFolder.Length == 0) return Fail("Run it from the project's folder, or give --folder PATH.");
                string folder;
                try { folder = ProjectRules.Normal(rawFolder); } catch (Exception ex) { return Fail("That folder can't be read: " + ex.Message); }
                if (!Directory.Exists(folder)) return Fail($"There is no folder {folder}.");
                string by = AgentLabel(req);
                if (ProjectRules.ForPath(Projects.Items, folder) is Project covering)
                {
                    // Its own project, announced again from somewhere else: make sure this agent shows on its page.
                    string linked = covering.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? LinkCaller(covering, req) : "";
                    return Ok($"Already in the dashboard: this folder belongs to \"{covering.Name}\"." + (linked.Length > 0 ? " " + linked : " Nothing changed."));
                }
                if (Projects.Find(name) is Project same)
                {
                    // Adding a folder changes which agent sessions the project picks up, so that is the owner's call.
                    string ask = $"Add the folder {folder} to the project \"{same.Name}\"? An {by} works there.";
                    if (!Projects.Todos.Any(t => t.Done == null && t.Text == ask))
                        Projects.AddTodo(ask, TodoWhy.Permission, "", same.Id, by);
                    return Ok($"\"{same.Name}\" is in the dashboard, but not with this folder. Adding a folder is the owner's decision, so it was put on their checklist.");
                }
                // A folder that holds other projects (like D:\Projects) must not swallow them.
                bool holdsOthers = Projects.Items.Any(o => o.Folders.Any(f => ProjectRules.Covers(new ProjectFolder { Path = folder }, f.Path)));
                var p = new Project { Name = name, Folders = { new ProjectFolder { Path = folder, IncludeSubfolders = !holdsOthers } } };
                if (Projects.Save(p) is string err) return Fail(err);
                Projects.AddTodo($"{ProjectRules.AccessTodoStart} \"{p.Name}\" (an agent added the project; it starts at Nothing): Projects page",
                    TodoWhy.Permission, "", p.Id, by);
                Notifier.Add("project", $"Project added: {p.Name}", $"Added by an {by}, for {folder}. It sees nothing of the agent chats until you choose on the Projects page.", toast: false);
                string linkedNew = LinkCaller(p, req);
                Sessions.ScanSoon();
                return Ok($"Added \"{p.Name}\" for {folder}" + (holdsOthers ? " (this folder only, not the projects inside it)" : "")
                    + ". It sees nothing of the agent chats until the owner chooses; that was put on their checklist."
                    + (linkedNew.Length > 0 ? " " + linkedNew : ""));
            }
            case "link":
            {
                // Show an agent session on a project's page even though it was started in another folder. Like access,
                // only after the owner said yes in chat (a link only says where it shows; access still decides reading).
                var words = a.Words.Skip(2).ToList();
                if (words.Count < 2) return Fail("Use: hb project link NAME SESSION-ID --owner-approved   (the first 8+ characters of the session's id)");
                string idPart = words[^1].Trim().ToLowerInvariant();
                var p = Projects.Find(string.Join(" ", words.Take(words.Count - 1)));
                if (p == null) return Fail($"There is no project called \"{string.Join(" ", words.Take(words.Count - 1))}\". hb project list shows them.");
                if (!a.Has("owner-approved"))
                    return Fail($"Not done. Which agent sessions show on {p.Name}'s page is the owner's decision. Ask them in the chat; only if they say yes, run it again with --owner-approved.");
                if (idPart.Length < 8) return Fail("Give at least the first 8 characters of the session's id.");
                var hits = Sessions.Rows.Select(r => r.Listing).Where(l => l.Id.StartsWith(idPart, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count != 1) return Fail(hits.Count == 0 ? $"No agent session starts with {idPart}." : $"{idPart} matches {hits.Count} sessions; give more of the id.");
                var key = hits[0].Key;
                var existing = p.Sessions.FirstOrDefault(s => s.Key == key);
                if (existing is { Ignored: false }) return Ok($"Session {hits[0].ShortId} is already linked to {p.Name}.");
                if (existing != null) existing.Ignored = false; else p.Sessions.Add(new SessionLink { Key = key });
                if (Projects.Save(p) is string lerr) return Fail(lerr);
                Notifier.Add("project", $"{p.Name}: agent session {hits[0].ShortId} linked", $"Linked by an {AgentLabel(req)}, saying you asked for it. Remove it on the Projects page (\"Not this project\") if you didn't.", toast: false);
                Sessions.ScanSoon();
                return Ok($"Linked session {hits[0].ShortId} to {p.Name}: it shows on its page now (at the project's own access, {ProjectRules.AccessText(p.Access)}).");
            }
            case "access":
            {
                // What HashBoard may see of a project's agent chats is the owner's decision. An agent may set it only
                // after the owner said yes in chat, and says so with --owner-approved; the owner is always told.
                var words = a.Words.Skip(2).ToList();
                if (words.Count < 2 || !ProjectRules.TryParseAccess(words[^1], out var level))
                    return Fail("Use: hb project access NAME none|track|read --owner-approved   (only after the owner said yes in chat)");
                string name = string.Join(" ", words.Take(words.Count - 1));
                var p = Projects.Find(name);
                if (p == null) return Fail($"There is no project called \"{name}\". hb project list shows them.");
                if (!a.Has("owner-approved"))
                    return Fail($"Not done. What HashBoard may see of {p.Name}'s agent chats is the owner's decision. Ask them in the chat; only if they say yes, run the same command again with --owner-approved.");
                if (p.Access == level && p.AccessAsked) return Ok($"{p.Name} is already set to: {ProjectRules.AccessText(level)}. Nothing changed.");
                var was = p.Access;
                var by = AgentLabel(req);
                if (Projects.SetAccess(p, level, by) is string err) return Fail(err);
                Notifier.Add("project", $"{p.Name}: agent chats - {ProjectRules.AccessText(level)}",
                    $"Changed from \"{ProjectRules.AccessText(was)}\" by an {by}, saying you approved it in chat. Change it back on the Projects page if you didn't.", toast: true);
                Log.Write($"project access: {p.Name} {was} -> {level} by an agent with the owner's approval");
                return Ok($"{p.Name}: agent chats - {ProjectRules.AccessText(level)}. The owner was notified.");
            }
            default: return Fail("Use: hb project list | hb project add NAME [--folder PATH] | hb project update NAME [--next \"...\"] [--state active|paused|shipped|idea] | hb project access NAME none|track|read --owner-approved | hb project link NAME SESSION-ID --owner-approved");
        }
    }

    /// <summary>hb screen ask | status | list | cancel : put a window that needs one click on the owner's phone.</summary>
    IpcResponse HandleScreen(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        string Line(ScreenAsk x) => $"{x.Id[..8]}  {(x.Clicked is DateTime c ? $"CLICKED {c:HH:mm:ss} by {x.ClickedBy}" : x.Cancelled != null ? "cancelled" : "waiting for the owner")}  "
            + $"{x.Text}{(x.Window.Length > 0 ? $"  [window: {x.Window}]" : "")}";
        switch (a.Word(1))
        {
            case "ask":
            {
                string text = string.Join(" ", a.Words.Skip(2)).Trim();
                if (text.Length == 0) return Fail("Say what to click: hb screen ask \"Press Sign in\" [--window \"part of the window title\"]");
                string window = (a.Get("window") ?? "").Trim();
                string note = "";
                if (window.Length > 0 && Native.ScreenControl.FindWindow(window) is not { } w) note = $"\nNo window with \"{window}\" in its title is open right now; the owner will see the main screen until there is one.";
                var project = a.Get("project") is string pn ? Projects.Find(pn) : Projects.ForAgent(null, req.Cwd);
                var by = AgentLabel(req);
                var x = ScreenAsks.Add(text, window, project?.Name ?? "", by);
                Notifier.Add("phone", "Needs your click: " + x.Text, $"On the phone dashboard{(project != null ? " · " + project.Name : "")} · asked by an {by}", toast: false);
                string off = Settings.Phone.ScreenControl && Settings.Phone.Enabled ? "" : "\nNote: the phone dashboard or its screen view is switched off (Settings > Phone), so the owner can't click it from the phone yet.";
                return Ok($"On the owner's phone dashboard now ({x.Id[..8]}): {x.Text}{note}{off}\n"
                    + $"Leave it on screen. Check with: hb screen status {x.Id[..8]}  (says CLICKED once they have). The click is theirs: never click it yourself.");
            }
            case "status":
            {
                var x = ScreenAsks.Find(a.Word(2));
                return x == null ? Fail("Give the id hb screen ask printed (at least 4 characters).") : Ok(Line(x));
            }
            case "cancel": case "remove":
            {
                var x = ScreenAsks.Find(a.Word(2));
                if (x == null) return Fail("Give the id hb screen ask printed (at least 4 characters).");
                if (x.Open) ScreenAsks.Cancel(x);
                return Ok("Taken off the phone dashboard: " + x.Text);
            }
            case "": case "list":
            {
                var rows = ScreenAsks.Items.Where(x => x.Open || DateTime.Now - x.Created < TimeSpan.FromDays(1)).Select(Line).ToList();
                return Ok(rows.Count == 0 ? "Nothing is waiting for a click." : string.Join("\n", rows));
            }
            default: return Fail("Use: hb screen ask \"text\" [--window \"title part\"] | hb screen status ID | hb screen list | hb screen cancel ID");
        }
    }

    /// <summary>hb todo add | list | done : the owner's "For you" checklist of things only they can do at the laptop.</summary>
    IpcResponse HandleTodo(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        Project? Scope(out string? error)
        {
            error = null;
            if (a.Get("project") is not string pn) return null;
            var p = Projects.Find(pn);
            if (p == null) error = $"There is no project called \"{pn}\". hb project list shows them.";
            return p;
        }
        var now = DateTime.Now;
        switch (a.Word(1))
        {
            case "add":
            {
                string text = string.Join(" ", a.Words.Skip(2)).Trim();
                if (text.Length == 0) return Fail("Say what the owner needs to do: hb todo add \"text\" [--why presence|permission|verification|other] [--project NAME]");
                if (!TodoRules.TryParseWhy(a.Get("why"), out var why)) return Fail($"Can't read --why \"{a.Get("why")}\" (presence, permission, verification or other).");
                var project = a.Get("project") != null ? Scope(out var err) : Projects.ForAgent(null, req.Cwd);
                if (a.Get("project") != null && project == null) return Fail($"There is no project called \"{a.Get("project")}\". hb project list shows them.");
                var by = AgentLabel(req);
                var t = Projects.AddTodo(text, why, a.Get("note") ?? "", project?.Id, by);
                Notifier.Add("todo", "For you: " + t.Text, $"{TodoRules.WhyText(why)}{(project != null ? " · " + project.Name : "")} · added by an {by}", toast: false);
                return Ok($"Added for the owner to tap from their phone ({t.Id[..8]}){(project != null ? " under " + project.Name : "")}: {t.Text}\n"
                        + (Settings.Phone.ScreenControl ? "" : "Note: seeing and clicking the screen is switched off in Settings > Phone, so they can't do it from the phone yet.\n")
                        + $"Leave the button showing on screen (not covered or minimised). hb todo list --all shows it as done once they've clicked.");
                return Ok($"Added to the owner's checklist ({t.Id[..8]}){(project != null ? " under " + project.Name : "")}: {t.Text}");
            }
            case "": case "list":
            {
                var project = Scope(out var err);
                if (err != null) return Fail(err);
                var items = TodoRules.Ordered(Projects.Todos.Where(t => (a.Has("all") || t.Done == null) && (project == null || t.ProjectId == project.Id)));
                if (items.Count == 0) return Ok(a.Has("all") ? "The checklist is empty." : "Nothing open on the checklist.");
                return Ok(string.Join("\n", items.Select(t =>
                {
                    var p = Projects.Get(t.ProjectId);
                    var steps = TodoRules.Steps(t.WhyNote);
                    return $"{t.Id[..8]}  {(t.Done != null ? "[done] " : "")}{t.Text}  ({TodoRules.WhyText(t.Why)}{(p != null ? ", " + p.Name : "")}, added by {t.AddedBy}, {TimeText.Relative(t.Created, now)})"
                        + string.Concat(steps.Select((s, i) => $"\n          {i + 1}. {s}"));
                })));
            }
            case "note":
            {
                var t = TodoRules.FindByPrefix(Projects.Todos, a.Word(2), out var error);
                if (t == null) return Fail(error!);
                string note = string.Join(" ", a.Words.Skip(3)).Trim();
                if (note.Length == 0) return Fail("Use: hb todo note ID \"1. ... 2. ...\" (the steps he needs; it replaces any already there)");
                Projects.SetNote(t, note);
                int n = TodoRules.Steps(t.WhyNote).Count;
                return Ok($"Saved {n} step{(n == 1 ? "" : "s")} on {t.Id[..8]}: {t.Text}");
            }
            case "done":
            {
                var t = TodoRules.FindByPrefix(Projects.Todos, a.Word(2), out var error);
                if (t == null) return Fail(error!);
                if (t.Done != null) return Ok($"Already done: {t.Text}");
                Projects.SetDone(t, true, AgentLabel(req));
                return Ok($"Marked done: {t.Text}");
            }
            default: return Fail("Use: hb todo add \"text\" [--why ...] [--project NAME] [--note \"1. ... 2. ...\"] | hb todo note ID \"...\" | hb todo list [--all] [--project NAME] | hb todo done ID");
        }
    }

    /// <summary>
    /// hb agent ... : the HashBoard agent (a Claude Code session in the Claude app) takes its requests from here.
    /// Requests are a fixed set (ping, wake a project's agent, help with a checklist task), never free text.
    /// </summary>
    IpcResponse HandleAgent(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "poll":        // used by "hb agent listen"
                return Ok(string.Join("\n", Agent.TakeUndelivered()));
            case "hello":
            {
                var sid = a.Get("session")?.Trim() ?? "";
                if (Agent.Hello(sid) is string err) return Fail(err + " Use: hb agent hello --session local_...");
                return Ok($"Registered as the HashBoard agent ({sid}). Now run \"hb agent wait\" in the background: it finishes when a request arrives. Handle what it printed, then start it again.");
            }
            case "": case "status":
            {
                int open = Agent.Requests.Count(r => r.Done == null);
                return Ok($"{Agent.AgentStatusLine()}\nsession   {(Agent.SessionId.Length > 0 ? Agent.SessionId : "not registered")}\nopen      {open} request{(open == 1 ? "" : "s")}");
            }
            case "requests":
            {
                var now = DateTime.Now;
                var list = Agent.Requests.Where(r => a.Has("all") || r.Done == null).TakeLast(20).ToList();
                if (list.Count == 0) return Ok(a.Has("all") ? "No requests yet." : "No open requests.");
                return Ok(string.Join("\n", list.Select(r =>
                    $"{r.Id}  {AgentRequests.Describe(r)}  ({(r.Done != null ? "done: " + r.Result : r.Delivered != null ? "picked up" : "waiting")}, asked by {r.By}, {TimeText.Relative(r.Created, now)})")));
            }
            case "done":
            {
                var id = a.Word(2);
                var result = string.Join(" ", a.Words.Skip(3)).Trim();
                if (id.Length == 0) return Fail("Use: hb agent done ID \"what happened\"");
                if (Agent.Finish(id, result, AgentLabel(req)) is string err) return Fail(err);
                return Ok($"Request {id} marked done.");
            }
            case "ask":
            {
                if (!AgentRequests.TryParseVerb(a.Word(2), out var verb)) return Fail("Use: hb agent ask ping | wake PROJECT | help TASK-ID");
                string target = string.Join(" ", a.Words.Skip(3)).Trim();
                string detail = "";
                if (verb == AgentVerb.Wake)
                {
                    var p = Projects.Find(target);
                    if (p == null) return Fail($"There is no project called \"{target}\". hb project list shows them.");
                    target = p.Name;
                    detail = string.Join("; ", p.Folders.Select(f => f.Path));
                }
                else if (verb == AgentVerb.Help)
                {
                    var t = TodoRules.FindByPrefix(Projects.Todos, target, out var findError);
                    if (t == null) return Fail(findError ?? $"There is no checklist item {target}.");
                    target = t.Id[..8];
                    detail = t.Text;
                }
                var r = Agent.Queue(verb, target, detail, AgentLabel(req));
                return Ok($"Queued {r.Id}: {AgentRequests.Describe(r)}. {Agent.AgentStatusLine()}");
            }
            case "open":
                return Ok(Agent.OpenSession());
            default:
                return Fail("Use: hb agent status | requests [--all] | ask ping|wake PROJECT|help TASK-ID | open\n"
                    + "     (for the HashBoard agent itself: hb agent hello --session local_... | wait | listen | done ID \"what happened\")");
        }
    }

    string VoiceStatusText()
    {
        var v = Settings.Voice;
        string host = Uri.TryCreate(v.ServiceUrl, UriKind.Absolute, out var u) ? u.Host : "not set";
        var lines = new List<string>
        {
            $"voice notes      {(v.Enabled ? "on" : "off")}, hotkey {Voice.HotkeyText}" + (v.Enabled ? Voice.HotkeyActive ? " (ready in every app)" : $" (NOT active: {Voice.HotkeyError})" : ""),
            $"service          {host}",
            $"key              {(Voice.HasKey ? $"saved (ends ...{v.KeyHint}{(v.KeySaved is DateTime d ? $", since {d:d MMM}" : "")})" : "none saved")}{(v.KeyRejected ? " - the service turned it down" : "")}",
            $"now              {Voice.StatusLine()}",
        };
        return string.Join("\n", lines);
    }

    /// <summary>hb note add "text" : a note for the owner, filed under a project.</summary>
    IpcResponse HandleNote(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        if (a.Word(1) != "add") return Fail("Use: hb note add \"text\" [--title \"...\"] [--project NAME]");
        string text = string.Join(" ", a.Words.Skip(2)).Trim();
        if (text.Length == 0) return Fail("Give the note's text: hb note add \"text\"");
        Project? project;
        if (a.Get("project") is string pn) { project = Projects.Find(pn); if (project == null) return Fail($"There is no project called \"{pn}\"."); }
        else project = Projects.ForAgent(null, req.Cwd);
        var note = new UserNote { Title = (a.Get("title") ?? "").Trim(), Body = text, Source = "agent", ProjectId = project?.Id };
        try { Notes.Save(note); } catch (Exception ex) { return Fail("Could not save the note: " + ex.Message); }
        if (project != null) Projects.Touch(project);
        Notifier.Add("note", "A note from an " + AgentLabel(req), (project != null ? project.Name + ": " : "") + (note.Title.Length > 0 ? note.Title : text.Length > 80 ? text[..80] + "..." : text), toast: false);
        return Ok($"Saved a note{(project != null ? " under " + project.Name : "")}.");
    }

    /// <summary>
    /// hb key list | add | rotated : the Keys page's reminders. Only names, where a key is used and dates are kept -
    /// never the key itself, and anything that looks like one is refused. Editing and removing stay on the Keys page.
    /// </summary>
    IpcResponse HandleKey(CliArgs a, IpcRequest req)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        var keys = Scheduler.Keys;
        var today = DateTime.Now;
        string name = string.Join(" ", a.Words.Skip(2)).Trim();
        const string NoSecrets = "That looks like it could be a key or token, so nothing was saved. HashBoard keeps only a key's name, "
            + "where it is used and dates. If it isn't a key, the owner can type it on the Keys page.";
        string Line(KeyRecord k) => $"{k.Name}{(k.Provider.Length > 0 ? $"  ({k.Provider})" : "")}  rotated {k.LastRotated:yyyy-MM-dd}, "
            + $"every {k.RotateEveryDays} days, {KeyMath.DueText(k, today)} ({KeyMath.DueDate(k):yyyy-MM-dd})"
            + (k.UsedIn.Length > 0 ? $"\n    used in: {k.UsedIn.ReplaceLineEndings(", ")}" : "");
        switch (a.Word(1))
        {
            case "": case "list":
                return Ok(keys.Count == 0 ? "No keys are tracked yet."
                    : string.Join("\n", keys.OrderBy(KeyMath.DueDate).Select(Line)));
            case "add":
            {
                if (name.Length == 0) return Fail("Give the key a name: hb key add NAME [--provider P] [--used-in \"...\"] [--rotated YYYY-MM-DD] [--every DAYS] [--warn DAYS] [--note \"...\"]");
                if (name.Length > 80) return Fail("Keep the name under 80 characters.");
                string provider = (a.Get("provider") ?? "").Trim(), usedIn = (a.Get("used-in") ?? "").Trim(), note = (a.Get("note") ?? "").Trim();
                if (provider.Length > 80 || usedIn.Length > 400 || note.Length > 400) return Fail("Keep --provider under 80 characters, and --used-in and --note under 400.");
                if (new[] { name, provider, usedIn, note }.Any(KeyRules.LooksLikeSecret)) return Fail(NoSecrets);
                if (KeyRules.Find(keys, name) is { } have)
                    return Fail($"\"{have.Name}\" is already tracked:\n  {Line(have)}\nIf it was just rotated: hb key rotated \"{have.Name}\". Other changes are made by the owner on the Keys page.");
                if (!KeyRules.TryDate(a.Get("rotated"), today, out var rotated)) return Fail("--rotated needs a date that isn't in the future: YYYY-MM-DD, today or yesterday.");
                int every = 90, warn = 14;
                if (a.Get("every") is string e && (!int.TryParse(e, out every) || every is < 1 or > 3650)) return Fail("--every needs a whole number of days from 1 to 3650 (how long the key lasts, or how often to rotate it).");
                if (a.Get("warn") is string w && (!int.TryParse(w, out warn) || warn is < 0 or > 365)) return Fail("--warn needs a whole number of days from 0 to 365 (how early to remind).");
                var k = new KeyRecord { Name = name, Provider = provider, UsedIn = usedIn, Notes = note, LastRotated = rotated, RotateEveryDays = every, WarnDays = warn };
                keys.Add(k);
                Scheduler.SaveKeys();
                Notifier.Add("key", $"{name} key added by an {AgentLabel(req)}", $"{KeyMath.DueText(k, today)} ({KeyMath.DueDate(k):d MMM yyyy}). Check it on the Keys page.", toast: false);
                return Ok($"Tracking \"{name}\": rotated {rotated:yyyy-MM-dd}, every {every} days, so {KeyMath.DueText(k, today)} ({KeyMath.DueDate(k):yyyy-MM-dd}); "
                    + $"reminders start {warn} days before. Only its name, where it is used and dates are kept, never the key.");
            }
            case "rotated":
            {
                if (name.Length == 0) return Fail("Which key? hb key rotated NAME [--on YYYY-MM-DD]");
                if (KeyRules.Find(keys, name) is not { } k)
                    return Fail($"No key called \"{name}\" is tracked." + (keys.Count > 0 ? " Tracked: " + string.Join(", ", keys.Select(x => x.Name)) + "." : ""));
                if (!KeyRules.TryDate(a.Get("on"), today, out var on)) return Fail("--on needs a date that isn't in the future: YYYY-MM-DD, today or yesterday.");
                KeyMath.MarkRotated(k, on);
                Scheduler.SaveKeys();
                Notifier.Add("key", $"{k.Name} key marked as rotated by an {AgentLabel(req)}", $"Next due {KeyMath.DueDate(k):d MMM yyyy}.", toast: false);
                return Ok($"\"{k.Name}\" marked as rotated on {on:yyyy-MM-dd}. Next due {KeyMath.DueDate(k):yyyy-MM-dd} ({KeyMath.DueText(k, today)}).");
            }
            default:
                return Fail("Use: hb key list | hb key add NAME [--provider P] [--used-in \"...\"] [--rotated YYYY-MM-DD] [--every DAYS] [--warn DAYS] [--note \"...\"] | hb key rotated NAME [--on YYYY-MM-DD]");
        }
    }

    /// <summary>hb backup status | now : the encrypted backup of everything HashBoard keeps.</summary>
    IpcResponse HandleBackup(CliArgs a)
    {
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };
        switch (a.Word(1))
        {
            case "": case "status":
            {
                var cfg = Settings.Backup;
                var st = Backup.State;
                string pass = Backup.Passphrase switch
                {
                    PassphraseStatus.Set => "set on this PC",
                    PassphraseStatus.Unreadable => "saved here, but it can't be read (set it again in Settings)",
                    _ => "not set (set it in Settings)",
                };
                string lastSaved = st.LastBackup is DateTime t ? t.ToString("ddd d MMM HH:mm") : "never";
                var lines = new List<string>
                {
                    $"folder      {(string.IsNullOrWhiteSpace(cfg.Folder) ? "(not set)" : cfg.Folder)}",
                    $"file        {cfg.FileName}",
                    $"automatic   {(cfg.Automatic ? "on, checked every 10 minutes" : "off")}",
                    $"second copy {(string.IsNullOrWhiteSpace(cfg.SecondFolder) ? "(not set)" : cfg.SecondFolder)}",
                    $"passphrase  {pass}",
                    $"last saved  {lastSaved}" + (st.LastFile.Length > 0 ? $" to {st.LastFile}" : ""),
                };
                if (st.LastError.Length > 0) lines.Add($"last error  {st.LastError}");
                if (st.SecondaryPending) lines.Add($"second copy  waiting: {st.SecondaryError}");
                return Ok(string.Join("\n", lines));
            }
            case "now":
                try
                {
                    var r = Backup.Run(manual: true);
                    var text = $"Backup saved to {r.File} ({r.Count} files).";
                    if (r.SecondaryFile != null) text += $"\nSecond copy saved to {r.SecondaryFile}.";
                    if (r.SecondaryError != null) text += $"\n{r.SecondaryError}";
                    return Ok(text);
                }
                catch (BackupException ex) { return Fail(ex.Message); }
            default:
                return Fail("Use: hb backup status   or   hb backup now");
        }
    }

    /// <summary>Closes HashBoard and opens a fresh copy a few seconds later. Running services keep running; the jiggler stops.</summary>
    public void Restart()
    {
        var exe = Environment.ProcessPath ?? "";
        Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c ping -n 6 127.0.0.1 >nul & start \"\" \"{exe}\"")
            { UseShellExecute = false, CreateNoWindow = true });
        Quit();
    }

    public IpcResponse Handle(IpcRequest req)
    {
        var a = CliArgs.Parse(req.Args, Switches);
        IpcResponse Ok(string text) => new() { Code = 0, Text = text };
        IpcResponse Fail(string text) => new() { Code = 1, Text = text };

        switch (a.Word(0))
        {
            case "show": ShowWindow(); return Ok("HashBoard window shown.");
            case "quit":
            {
                int n = Services.RunningCount;
                if (a.Has("stop-services"))
                {
                    Jiggle.ForgetRunState();
                    _ = QuitStoppingServices();
                    return Ok(n > 0 ? $"HashBoard is stopping {n} service{(n == 1 ? "" : "s")} and closing." : "HashBoard is closing.");
                }
                Application.Current.Dispatcher.BeginInvoke(Quit);
                return Ok(n > 0 ? $"HashBoard is closing. {n} service{(n == 1 ? " keeps" : "s keep")} running and will be picked up when it reopens." : "HashBoard is closing.");
            }
            case "recent":
            {
                int lines = 20;
                if (a.Get("lines") is string ls && (!int.TryParse(ls, out lines) || lines < 1)) return Fail($"Can't read --lines \"{ls}\".");
                var notes = Notifier.Notes.Take(lines).Select(x => $"{x.At:ddd d MMM HH:mm}  [{x.Kind}]  {x.Title}{(string.IsNullOrWhiteSpace(x.Body) ? "" : "  --  " + x.Body)}").ToList();
                return Ok(notes.Count == 0 ? "Nothing recent." : string.Join("\n", notes));
            }
            case "status": return Ok(StatusText());
            case "backup": return HandleBackup(a);
            case "restore-open":
            {
                ShowWindow();
                if (Application.Current.MainWindow is MainWindow main)
                {
                    main.Navigate("settings");
                    main.Page<SettingsPage>("settings").OfferRestore(req.Args.Length > 1 ? req.Args[1] : "");
                }
                return Ok("HashBoard is showing the restore screen.");
            }
            case "": case "help": return Ok(Help + ModuleService.HelpText());
            case "project": case "projects": return HandleProject(a, req);
            case "todo": case "todos": return HandleTodo(a, req);
            case "screen": return HandleScreen(a, req);
            case "note": case "notes": return HandleNote(a, req);
            case "key": case "keys": return HandleKey(a, req);
            case "tasks": return Ok(TaskHub.Text(Tasks.Current(DateTime.Now)));
            case "agent": return HandleAgent(a, req);
            case "voice":
                // Status only. Agents never start the microphone, and the key and service address are set on the Notes page.
                if (a.Word(1) is not ("" or "status")) return Fail("Use: hb voice status. Recording is started by the owner's hotkey only; the key and service are set on the Notes page.");
                return Ok(VoiceStatusText());
            case "jiggle": break;
            default:
                // An installed module's own commands: hb <module id> ...
                if (Modules.Command(req.Args, AgentLabel(req)) is ModuleReply mr) return mr.Ok ? Ok(mr.Text) : Fail(mr.Text);
                return Fail($"Unknown command \"{a.Word(0)}\".\n\n{Help}{ModuleService.HelpText()}");
        }

        Jiggle.Prune();
        string AgentId() => !string.IsNullOrWhiteSpace(a.Get("id")) ? a.Get("id")!
            : !string.IsNullOrWhiteSpace(req.SessionId) ? "auto-" + req.SessionId : "";
        var now = DateTime.Now;
        switch (a.Word(1))
        {
            case "attach": case "a":
            {
                var id = AgentId();
                if (id.Length == 0) return Fail("No session id found. Pass --id <name>.");
                TimeSpan? dur = null;
                if (a.Get("duration") is string ds) { if (!DurationParser.TryParse(ds, out var d)) return Fail($"Can't read duration \"{ds}\". Try 4h, 90m or 1h30m."); dur = d; }
                int? interval = null;
                if (a.Get("interval") is string iv) { if (!int.TryParse(iv, out var n) || n < 1) return Fail($"Can't read interval \"{iv}\". Use whole seconds."); interval = n; }
                var project = a.Get("project") ?? (string.IsNullOrEmpty(req.Cwd) ? "" : Path.GetFileName(req.Cwd.TrimEnd('\\', '/')));
                var start = new AgentStart(dur, interval, a.Has("visible") ? true : null, a.Has("no-autostop") ? false : null, a.Has("night") ? true : null);
                return Ok(Jiggle.Attach(id, project, start));
            }
            case "detach":
            {
                var id = AgentId();
                return id.Length == 0 ? Fail("No session id found. Pass --id <name>.") : Ok(Jiggle.Detach(id));
            }
            case "status": case "": return Ok(Jiggle.Coordinator.Status(now) + "\n" + Guard.Describe());
            case "guard":
            {
                // Agents may add or remove a download folder for the busy guard. Turning the guard off stays on the window.
                var p = Settings.Jiggler;
                string verb = a.Word(2).ToLowerInvariant();
                string path = string.Join(" ", a.Words.Skip(3)).Trim().Trim('"');
                if (verb is "watch" or "unwatch")
                {
                    if (path.Length == 0) return Fail($"Use: hb jiggle guard {verb} \"D:\\some\\folder\"");
                    var full = Path.GetFullPath(path).TrimEnd('\\');
                    if (verb == "watch")
                    {
                        if (!Directory.Exists(full)) return Fail($"There's no folder at {full}.");
                        if (!p.BusyWatchFolders.Contains(full, StringComparer.OrdinalIgnoreCase)) p.BusyWatchFolders.Add(full);
                    }
                    else p.BusyWatchFolders.RemoveAll(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase));
                    SaveSettings();
                    Guard.Check();
                }
                else if (verb.Length > 0) return Fail("Use: hb jiggle guard   |   hb jiggle guard watch \"folder\"   |   hb jiggle guard unwatch \"folder\"");
                return Ok(Guard.Describe() + "\n" + (p.BusyWatchFolders.Count > 0
                    ? "Watching download folders: " + string.Join(", ", p.BusyWatchFolders)
                    : "Watching no download folders."));
            }
            case "start":
            {
                var p = Settings.Jiggler;
                DateTime stopAt;
                if (a.Get("until") is string us) { if (!UntilParser.TryParse(us, now, out stopAt)) return Fail($"Can't read time \"{us}\". Use 24-hour HH:mm."); }
                else if (a.Get("duration") is string ds) { if (!DurationParser.TryParse(ds, out var d)) return Fail($"Can't read duration \"{ds}\"."); stopAt = now + d; }
                else stopAt = now.AddHours(12);
                int interval = p.IntervalSeconds;
                if (a.Get("interval") is string iv && (!int.TryParse(iv, out interval) || interval < 1)) return Fail($"Can't read interval \"{iv}\".");
                Jiggle.StartUser(stopAt, interval, a.Has("visible") || p.Visible, !a.Has("no-autostop") && p.AutoStop, 1.5, a.Has("night"));
                return Ok(Jiggle.Coordinator.Status(DateTime.Now));
            }
            case "mode":
            {
                // Agents switch between normal and night while it runs (e.g. to test something on screen, then back).
                bool? night = a.Word(2).ToLowerInvariant() switch { "night" => true, "normal" => false, _ => null };
                if (night == null) return Fail("Use: hb jiggle mode normal   or   hb jiggle mode night");
                if (!Jiggle.SetNightMode(night.Value)) return Fail("The jiggler isn't running. Start it with: hb jiggle start [--night]");
                return Ok(Jiggle.Coordinator.Status(DateTime.Now));
            }
            case "stop":
                if (!Jiggle.Snapshot().Running) return Ok("Already stopped.");
                Jiggle.Stop("stopped manually");
                return Ok("Jiggler stopped.");
            case "reset": return Ok(Jiggle.Reset());
            default: return Fail($"Unknown jiggle command \"{a.Word(1)}\".\n\n{Help}");
        }
    }

    string StatusText()
    {
        var now = DateTime.Now;
        var sb = new StringBuilder();
        sb.AppendLine($"HashBoard {Version}");
        sb.AppendLine().AppendLine("Jiggler:").AppendLine("  " + Jiggle.Coordinator.Status(now).Replace("\n", "\n  "));
        sb.AppendLine().AppendLine("Services:").AppendLine("  " + ServiceListText().Replace("\n", "\n  "));
        sb.AppendLine().AppendLine(Vpn.Describe());
        sb.AppendLine().AppendLine("Schedule:");
        var next = Scheduler.Schedule.Upcoming().Take(5).ToList();
        if (next.Count == 0) sb.AppendLine("  nothing scheduled");
        foreach (var i in next) sb.AppendLine($"  {i.NextDue:ddd d MMM HH:mm}  {i.Title}  ({Recurrence.Describe(i.Repeat, i.Every)})");
        sb.AppendLine().AppendLine("Keys:");
        if (Scheduler.Keys.Count == 0) sb.AppendLine("  none tracked");
        foreach (var k in Scheduler.Keys.OrderBy(k => KeyMath.DueDate(k)))
            sb.AppendLine($"  {k.Name,-28} {KeyMath.DueText(k, now)} ({KeyMath.DueDate(k):d MMM yyyy})");
        return sb.ToString().TrimEnd();
    }

    public void Dispose()
    {
        _pipe?.Dispose();
        Night.Stop();
        Scheduler.Stop();
        Services.Dispose();
        Sessions.Dispose();
        Doors.Dispose();
        Phone.Dispose();
        Voice.Dispose();
        Guard.Dispose();
        Jiggle.Dispose();
        Vpn.Dispose();
        Tray?.Dispose();
    }
}

/// <summary>
/// HashBoard's icons. The window, the program file and the phone app use the owner's artwork (built in from
/// art\hashboard-icon.png). The tray uses the simple drawn "#" mark, which stays readable at 16 pixels and shows
/// when the jiggler runs. The drawn mark is also the fallback if the artwork is ever missing.
/// </summary>
public static class IconFactory
{
    /// <summary>A built-in artwork file (app-192.png, app-512.png, app-apple-touch.png, hashboard.ico), or null.</summary>
    public static byte[]? Art(string name)
    {
        using var s = typeof(IconFactory).Assembly.GetManifestResourceStream(name);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>The window and taskbar icon: the artwork's .ico (Windows picks the right size from it).</summary>
    public static ImageSource WindowIcon()
    {
        if (Art("hashboard.ico") is byte[] ico)
        {
            try
            {
                var frame = BitmapFrame.Create(new MemoryStream(ico), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                frame.Freeze();
                return frame;
            }
            catch (Exception ex) { Log.Write("window icon: " + ex.Message); }
        }
        return Image(64);
    }

    public static System.Drawing.Bitmap Render(int size, bool active)
    {
        var bmp = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.Clear(System.Drawing.Color.Transparent);
        float s = size;

        using (var bg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x16, 0x1B, 0x22)))
        using (var path = Rounded(0.02f * s, 0.02f * s, 0.96f * s, 0.96f * s, 0.22f * s))
            g.FillPath(bg, path);

        using (var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(0x3D, 0xDC, 0x97), Math.Max(1.6f, 0.095f * s)))
        {
            pen.StartCap = pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            g.DrawLine(pen, 0.43f * s, 0.20f * s, 0.35f * s, 0.80f * s);
            g.DrawLine(pen, 0.67f * s, 0.20f * s, 0.59f * s, 0.80f * s);
            g.DrawLine(pen, 0.24f * s, 0.39f * s, 0.80f * s, 0.39f * s);
            g.DrawLine(pen, 0.20f * s, 0.62f * s, 0.76f * s, 0.62f * s);
        }

        if (active)
        {
            // A white dot in the corner = the jiggler is running.
            float d = 0.36f * s, x = s - d - 0.02f * s, y = s - d - 0.02f * s;
            using var ring = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x16, 0x1B, 0x22));
            using var dot = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            g.FillEllipse(ring, x - 0.04f * s, y - 0.04f * s, d + 0.08f * s, d + 0.08f * s);
            g.FillEllipse(dot, x, y, d, d);
        }
        return bmp;
    }

    static System.Drawing.Drawing2D.GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static byte[] Png(int size, bool active)
    {
        using var bmp = Render(size, active);
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    public static ImageSource Image(int size)
    {
        var frame = BitmapFrame.Create(new MemoryStream(Png(size, false)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    public static System.Drawing.Icon TrayIcon(bool active)
    {
        using var ms = new MemoryStream(Ico(new[] { 16, 20, 24, 32 }, active));
        return new System.Drawing.Icon(ms, System.Windows.Forms.SystemInformation.SmallIconSize);
    }

    /// <summary>An .ico file holding PNG images at several sizes.</summary>
    public static byte[] Ico(int[] sizes, bool active)
    {
        var images = sizes.Select(sz => Png(sz, active)).ToArray();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(images[i].Length); w.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
        w.Flush();
        return ms.ToArray();
    }
}

/// <summary>The icon by the clock: shows whether the jiggler is on, opens the window, raises notifications.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly AppHost _host;
    readonly System.Windows.Forms.NotifyIcon _icon;
    readonly System.Drawing.Icon _idle = IconFactory.TrayIcon(false), _active = IconFactory.TrayIcon(true);
    readonly System.Windows.Forms.ToolStripMenuItem _jiggleItem;

    public TrayIcon(AppHost host)
    {
        _host = host;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open HashBoard", null, (_, _) => _host.ShowWindow());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _jiggleItem = new System.Windows.Forms.ToolStripMenuItem("Start jiggler", null, (_, _) => ToggleJiggler());
        menu.Items.Add(_jiggleItem);
        // One click, no questions: for when you want the PC to yourself (a game, a call) for a while.
        var pauseItem = new System.Windows.Forms.ToolStripMenuItem("Pause services for an hour", null, (_, _) =>
        {
            if (_host.Services.AnyPaused) _host.ResumeServices(); else _host.PauseForAnHour();
        });
        menu.Items.Add(pauseItem);
        menu.Opening += (_, _) =>
        {
            pauseItem.Text = _host.Services.Paused is PauseState p ? $"Resume services (paused {PauseRules.Describe(p, DateTime.Now)})"
                : "Pause services for an hour";
            pauseItem.Enabled = _host.Services.AnyPaused || _host.Services.Running().Count > 0;
        };
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Quit HashBoard", null, (_, _) => _host.RequestQuit());

        _icon = new System.Windows.Forms.NotifyIcon { Icon = _idle, Text = "HashBoard", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) _host.ShowWindow(); };
        _icon.BalloonTipClicked += (_, _) => _host.ShowWindow();
        _host.Jiggle.Changed += Update;
        Update();
    }

    void ToggleJiggler()
    {
        if (_host.Jiggle.Snapshot().Running) { _host.Jiggle.Stop("stopped manually"); return; }
        _host.Jiggle.StartWithPrefs(_host.Settings.Jiggler);
    }

    void Update()
    {
        var s = _host.Jiggle.Snapshot();
        _icon.Icon = s.Running ? _active : _idle;
        _icon.Text = s.Running ? $"HashBoard - jiggling until {s.StopAt:HH:mm}" : "HashBoard";
        _jiggleItem.Text = s.Running ? "Stop jiggler" : "Start jiggler";
    }

    public void Balloon(string title, string body)
    {
        _icon.BalloonTipTitle = title.Length > 60 ? title[..60] : title;
        _icon.BalloonTipText = string.IsNullOrWhiteSpace(body) ? "HashBoard" : (body.Length > 250 ? body[..250] : body);
        _icon.ShowBalloonTip(10000);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _idle.Dispose();
        _active.Dispose();
    }
}
