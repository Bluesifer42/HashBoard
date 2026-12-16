using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Pages;
using HashBoard.Services;

namespace HashBoard;

/// <summary>A screen in the main window. Refresh is called when it is shown, once a second, and when data changes.</summary>
public interface IPage { void Refresh(); }

public partial class MainWindow : Window
{
    readonly Dictionary<string, UserControl> _pages = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    UserControl? _current;
    int _tick;

    public FrameworkElement RootElement => Root;

    public MainWindow()
    {
        InitializeComponent();
        Icon = IconFactory.WindowIcon();
        VersionText.Text = "v" + AppHost.Version;

        _pages["home"] = new HomePage();
        _pages["foryou"] = new ForYouPage();
        _pages["projects"] = new ProjectsPage();
        _pages["services"] = new ServicesPage();
        _pages["media"] = new MediaPage();
        _pages["vpn"] = new VpnPage();
        _pages["jiggler"] = new JigglerPage();
        _pages["scheduler"] = new SchedulerPage();
        _pages["keys"] = new KeysPage();
        _pages["notes"] = new NotesPage();
        _pages["modules"] = new ModulesPage();
        _pages["settings"] = new SettingsPage();
        AddModulePages();
        NavHome.IsChecked = true;
        ApplyTools();

        var host = App.Host;
        host.Jiggle.Changed += RefreshAll;
        host.Scheduler.Changed += RefreshAll;
        host.Services.Changed += RefreshAll;
        host.Notifier.Changed += RefreshAll;
        host.Projects.Changed += RefreshAll;
        host.Sessions.Changed += RefreshAll;
        host.Phone.Changed += RefreshAll;
        host.Modules.Changed += ApplyTools;
        host.Store.Changed += RefreshAll;
        host.Vpn.Changed += RefreshAll;
        _timer.Tick += (_, _) =>
        {
            if (++_tick % 10 == 0) host.Jiggle.Prune();
            if (IsVisible) RefreshAll();
        };
        _timer.Start();
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshAll(); };
        StateChanged += (_, _) => ApplyWindowState();
        RefreshAll();
    }

    /// <summary>The installed modules' pages and sidebar entries (each entry shows only while its module is added).</summary>
    readonly Dictionary<string, (RadioButton Nav, System.Windows.Shapes.Ellipse Dot, IHashBoardModule Module)> _moduleNav = new();

    void AddModulePages()
    {
        foreach (var m in ModuleLoader.Loaded)
        {
            if (m.Info.Page is not string key) continue;
            UserControl? page;
            try { page = m.CreatePage(); }
            catch (Exception ex)
            {
                ModuleLoader.Problems.Add($"{m.Info.Name}: its page didn't open: {ex.Message}");
                Log.Write($"modules: {m.Info.Id} page failed: {ex}");
                continue;
            }
            if (page == null) continue;
            _pages[key] = page;
            var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, Fill = (Brush)FindResource("Accent") };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = m.Info.Glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15, Width = 26, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = m.Info.PageTitle.Length > 0 ? m.Info.PageTitle : m.Info.Name, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(dot);
            var nav = new RadioButton { Style = (Style)FindResource("NavBtn"), GroupName = "nav", Tag = key, Content = row, Visibility = Visibility.Collapsed };
            nav.Checked += Nav_Checked;
            ModuleNav.Children.Add(nav);
            _moduleNav[key] = (nav, dot, m);
        }
    }

    /// <summary>Whether a module's page is in the sidebar now (for the screen check).</summary>
    public bool ModuleNavShown(string key) => _moduleNav.TryGetValue(key, out var e) && e.Nav.Visibility == Visibility.Visible;

    public void Navigate(string key)
    {
        if (!_pages.TryGetValue(key, out var page)) return;
        _current = page;
        PageHost.Content = page;
        var nav = _moduleNav.TryGetValue(key, out var mod) ? mod.Nav : key switch
        {
            "foryou" => NavForYou, "projects" => NavProjects, "services" => NavServices, "media" => NavMedia, "vpn" => NavVpn, "jiggler" => NavJiggler, "scheduler" => NavScheduler,
            "keys" => NavKeys, "notes" => NavNotes, "modules" => NavModules, "settings" => NavSettings, _ => NavHome,
        };
        if (nav.IsChecked != true) nav.IsChecked = true;
        if (key == "home") App.Host.Notifier.MarkSeen();
        RefreshAll();
    }

    public T Page<T>(string key) where T : UserControl => (T)_pages[key];
    public UserControl? PageOrNull(string key) => _pages.GetValueOrDefault(key);

    /// <summary>The page being shown (its key).</summary>
    public string CurrentPage => _pages.FirstOrDefault(kv => ReferenceEquals(kv.Value, _current)).Key ?? "home";

    /// <summary>Shows only the tools chosen in Settings. A hidden tool keeps working; only its page is hidden.</summary>
    public void ApplyTools()
    {
        var s = App.Host.Settings;
        foreach (var (key, nav) in new (string, RadioButton)[] { ("foryou", NavForYou), ("projects", NavProjects), ("services", NavServices), ("media", NavMedia), ("vpn", NavVpn), ("jiggler", NavJiggler), ("scheduler", NavScheduler), ("keys", NavKeys), ("notes", NavNotes) })
        {
            bool show = s.Shows(key);
            nav.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show && ReferenceEquals(_current, _pages.GetValueOrDefault(key))) Navigate("home");
        }
        // A module's page is in the sidebar only while the module is added.
        foreach (var (key, e) in _moduleNav)
        {
            bool shown = App.Host.Modules.IsAdded(e.Module.Info.Id);
            e.Nav.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (!shown && ReferenceEquals(_current, _pages.GetValueOrDefault(key))) Navigate("home");
        }
        RefreshAll();
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string key } && _pages.Count > 0) Navigate(key);
    }

    /// <summary>Refreshes the page being shown and the sidebar now (a module asking, through the kit).</summary>
    public void RefreshNow() => RefreshAll();

    void RefreshAll()
    {
        var host = App.Host;
        if (_current is IPage page) page.Refresh();
        else if (_current is IModulePage modulePage) { try { modulePage.Refresh(); } catch (Exception ex) { Log.Write("modules: a page's refresh failed: " + ex.Message); } }

        JiggleDot.Visibility = host.Jiggle.Snapshot().Running ? Visibility.Visible : Visibility.Collapsed;
        VpnDot.Visibility = host.Vpn.Control.Last.Connected ? Visibility.Visible : Visibility.Collapsed;
        MediaDot.Visibility = host.Watching.Now(DateTime.Now).Watching ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (_, e) in _moduleNav)
        {
            bool busy;
            try { busy = e.Module.Busy; } catch (Exception) { busy = false; }
            e.Dot.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }

        int unread = ReferenceEquals(_current, _pages.GetValueOrDefault("home")) && IsVisible ? 0 : host.Notifier.Unread;
        UnreadBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        UnreadText.Text = unread > 99 ? "99+" : unread.ToString(CultureInfo.InvariantCulture);

        bool down = host.Services.Items.Any(i => i.State == ServiceState.Crashed);
        bool shaky = host.Services.Items.Any(i => i.State is ServiceState.Unhealthy or ServiceState.Restarting);
        ServicesDot.Visibility = down || shaky ? Visibility.Visible : Visibility.Collapsed;
        ServicesDot.Fill = (Brush)FindResource(down ? "Danger" : "Warn");

        var today = DateTime.Now;
        bool overdue = host.Scheduler.Keys.Any(k => KeyMath.State(k, today) == KeyState.Overdue);
        bool soon = host.Scheduler.Keys.Any(k => KeyMath.State(k, today) == KeyState.DueSoon);
        KeysDot.Visibility = overdue || soon ? Visibility.Visible : Visibility.Collapsed;
        KeysDot.Fill = (Brush)FindResource(overdue ? "Danger" : "Warn");

        int forYou = host.Projects.OpenTodos;
        ForYouBadge.Visibility = forYou > 0 ? Visibility.Visible : Visibility.Collapsed;
        ForYouText.Text = forYou > 99 ? "99+" : forYou.ToString(CultureInfo.InvariantCulture);
        ProjectsDot.Visibility = host.Sessions.Waiting(today).Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        int updates = host.Store.Updates().Count;
        UpdatesBadge.Visibility = updates > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatesText.Text = updates.ToString(CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------ files dropped anywhere on the window
    /// <summary>"Copy" to Explorer: HashBoard moves the files itself, so Explorer never deletes a source.</summary>
    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Files dropped outside a project's own drop target go into the focus project's inbox.</summary>
    async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var focus = App.Host.Projects.Focus;
        if (focus == null) { ShowDropNotice("Drop files on a project (on the Projects page), or pick a project in focus to drop them anywhere here."); return; }
        var summary = await ProjectsPage.DropInto(focus, files);
        if (summary != null) ShowDropNotice(summary);
    }

    async void ShowDropNotice(string text)
    {
        DropNoticeText.Text = text;
        DropNotice.Visibility = Visibility.Visible;
        var mine = text;
        await Task.Delay(8000);
        if (DropNoticeText.Text == mine) DropNotice.Visibility = Visibility.Collapsed;
    }

    void DropNotice_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => DropNotice.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------ window chrome
    void ApplyWindowState()
    {
        // A maximised borderless window hangs over the screen edges by the resize border; pull it back in.
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
        MaxBtn.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximise";
    }

    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.Quitting)
        {
            if (App.Host.Settings.CloseToTray && App.Host.Tray != null)
            {
                // Closing the window only puts HashBoard away; it keeps running by the clock.
                e.Cancel = true;
                Hide();
                return;
            }
            e.Cancel = true;
            Application.Current.Dispatcher.BeginInvoke(App.Host.RequestQuit);
            return;
        }
        base.OnClosing(e);
    }
}

/// <summary>Small shared helpers for the screens.</summary>
public static class Ui
{
    static readonly string[] DateFormats = { "d/M/yyyy", "dd/MM/yyyy", "d/M/yy", "yyyy-MM-dd", "d-M-yyyy", "d.M.yyyy" };

    public static bool TryDate(string? text, out DateTime date) =>
        DateTime.TryParseExact((text ?? "").Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static bool TryTime(string? text, out TimeSpan time)
    {
        time = default;
        return TimeSpan.TryParseExact((text ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out time)
               && time < TimeSpan.FromDays(1);
    }

    public static string Date(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    public static string LongDate(DateTime d) => d.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture);

    public static bool TryInt(string? text, int min, int max, out int value) =>
        int.TryParse((text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    public static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    /// <summary>A row of either/or chips. <paramref name="picked"/> runs only when the owner picks one, not while filling.</summary>
    public static void FillChips(Panel panel, IEnumerable<(string Label, object? Tag)> items, object? selected, Action<object?> picked)
    {
        panel.Children.Clear();
        string group = "chips-" + Guid.NewGuid().ToString("N");
        foreach (var (label, tag) in items)
        {
            var rb = new RadioButton { Style = Style("Chip"), GroupName = group, Content = label, Tag = tag, IsChecked = Equals(tag, selected) };
            rb.Checked += (_, _) => picked(tag);
            panel.Children.Add(rb);
        }
    }

    public static TextBlock Muted(string text, double top = 0) =>
        new() { Text = text, Style = Style("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };

    public static Button Ghost(string text, RoutedEventHandler click, object? tag = null, string? tip = null)
    {
        var b = new Button { Content = text, Style = Style("BtnGhost"), Tag = tag, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
        b.Click += click;
        return b;
    }

    /// <summary>Opens a link or a folder with whatever Windows uses for it. Returns null, or what went wrong.</summary>
    public static string? Open(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Puts text on the clipboard. Returns false if the clipboard was busy.</summary>
    public static bool Copy(string text)
    {
        try { Clipboard.SetText(text); return true; } catch { return false; }
    }

    /// <summary>Show rows in a list, but only rebuild it when something actually changed (so buttons don't vanish mid-click).</summary>
    public static void SetRows<T>(ItemsControl list, List<T> rows)
    {
        if (list.ItemsSource is List<T> old && old.SequenceEqual(rows)) return;
        list.ItemsSource = rows;
    }

    static MessageBoxResult Box(string question, string title, MessageBoxButton buttons, MessageBoxResult fallback) =>
        Application.Current.MainWindow is { IsVisible: true } owner
            ? MessageBox.Show(owner, question, title, buttons, MessageBoxImage.Question, fallback)
            : MessageBox.Show(question, title, buttons, MessageBoxImage.Question, fallback, MessageBoxOptions.DefaultDesktopOnly);

    public static bool Confirm(string question, string title = "HashBoard") =>
        Box(question, title, MessageBoxButton.YesNo, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>True = yes, false = no, null = cancel.</summary>
    public static bool? YesNoCancel(string question, string title = "HashBoard") =>
        Box(question, title, MessageBoxButton.YesNoCancel, MessageBoxResult.Cancel) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };
}

/// <summary>
/// Developer check: "HashBoard.exe --data &lt;temp folder&gt; --snap &lt;folder&gt;" fills a throwaway data folder with
/// sample entries, saves a picture of every screen and exits. It never touches the real data.
/// </summary>
public static class Snapshotter
{
    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) yield return hit;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    /// <summary>A module that exists only in the screen check: it brings a service and a page, and answers hb sample ping.</summary>
    public sealed class SampleModule : IHashBoardModule, IModuleServices, IModuleBusySigns
    {
        public ModuleInfo Info { get; } = new("sample", "Sample module", "Exists only in the screen check: it brings the sample-hub service and a page.",
            new[] { "sample-hub" }, Page: "sample", PageTitle: "Sample") { Commands = "hb sample ping              the sample module answers" };
        public UserControl? CreatePage() => new UserControl { Content = new TextBlock { Text = "The sample module's page", Margin = new Thickness(30) } };
        public bool Busy => false;
        public ModuleReply Command(IReadOnlyList<string> args, string caller) =>
            args.Count > 1 && args[1] == "ping" ? new(true, "pong for " + caller) : new(false, "Use: hb sample ping");
        public IEnumerable<ServiceSpec> DefaultServices() => new[] { new ServiceSpec { Name = "sample-hub", Group = "Media", Command = "ping -n 120 127.0.0.1" } };
        /// <summary>While set, the sample module reports a job in a browser (it needs the screen on).</summary>
        public static bool Working { get; set; }
        public IEnumerable<ModuleBusySign> BusySigns(DateTime now) => Working ? new[] { new ModuleBusySign("the sample module's browser job is running", true) } : Array.Empty<ModuleBusySign>();
    }

    public const string Sentinel = "SENTINEL-snap-do-not-show";
    static string FakeRoot => AppPaths.File("fake");
    public static string FakeScanGo => Path.Combine(FakeRoot, "projects", "ScanGo");
    public static string FakeBacklot => Path.Combine(FakeRoot, "projects", "Backlot");
    static readonly string[] ScanGoIds = { "11111111-1111-4111-8111-111111111111", "22222222-2222-4222-8222-222222222222", "33333333-3333-4333-8333-333333333333" };

    /// <summary>
    /// A made-up agent session store inside the test data folder, with sentinel text in every message, prompt, tool
    /// input and tool result. Settings point at it before HashBoard loads, so the real store is never looked at.
    /// </summary>
    public static void PrepareFakeSessions()
    {
        var store = Path.Combine(FakeRoot, "sessions");
        var wt = Path.Combine(FakeScanGo, ".claude", "worktrees", "fix-login");
        foreach (var d in new[] { store, wt, FakeBacklot }) Directory.CreateDirectory(d);
        var now = DateTime.Now;
        string Utc(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string Msg(string type, DateTime at, string message) => $"{{\"type\":\"{type}\",\"isSidechain\":false,\"timestamp\":\"{Utc(at)}\",\"message\":{message}}}";
        string Prompt(DateTime at) => Msg("user", at, $"{{\"role\":\"user\",\"content\":\"please {Sentinel}\"}}");
        string Said(DateTime at, string stop) => Msg("assistant", at, $"{{\"role\":\"assistant\",\"stop_reason\":\"{stop}\",\"content\":[{{\"type\":\"text\",\"text\":\"{Sentinel}\"}}]}}");
        string Ask(DateTime at) => Msg("assistant", at, $"{{\"role\":\"assistant\",\"stop_reason\":\"tool_use\",\"content\":[{{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"AskUserQuestion\",\"input\":{{\"q\":\"{Sentinel}\"}}}}]}}");
        string Title(string t) => $"{{\"type\":\"custom-title\",\"customTitle\":\"{t}\"}}";
        void Write(string cwd, string id, DateTime modified, params string[] lines)
        {
            var folder = Path.Combine(store, ClaudeCodeSource.Encode(cwd));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, id + ".jsonl");
            File.WriteAllText(file, string.Join("\n", lines) + "\n");
            File.SetLastWriteTime(file, modified);
        }
        Write(FakeScanGo, ScanGoIds[0], now.AddMinutes(-40), Prompt(now.AddMinutes(-45)), Said(now.AddMinutes(-40), "end_turn"), Title("Driver payouts by distance"));
        Write(FakeScanGo, ScanGoIds[1], now.AddMinutes(-3), Prompt(now.AddMinutes(-5)), Ask(now.AddMinutes(-3)), Title("Play Store release notes"));
        Write(wt, ScanGoIds[2], now.AddDays(-2), Prompt(now.AddDays(-2).AddMinutes(-10)), Said(now.AddDays(-2), "end_turn"), Title("Fix the login page"));
        Write(FakeBacklot, "44444444-4444-4444-8444-444444444444", now.AddHours(-5), Prompt(now.AddHours(-5)), Said(now.AddHours(-5), "end_turn"), Title("Cutting Room timeline"));
        var settingsPath = AppPaths.File("settings.json");
        var settings = JsonFile.Load<Settings>(settingsPath);
        settings.Projects.SessionsFolder = store;
        JsonFile.Save(settingsPath, settings);
    }

    public static void Run(MainWindow w, string dir)
    {
        Directory.CreateDirectory(dir);
        PermissionWindow.OffScreen = true;
        VoiceService.PretendHotkey = true;     // a test run never takes F9 away from the PC
        Pill.OffScreen = true;
        var host = App.Host;
        var now = DateTime.Now;
        if (host.Scheduler.Keys.Count == 0 && host.Scheduler.Schedule.Items.Count == 0)
        {
            host.Scheduler.Keys.AddRange(new[]
            {
                new KeyRecord { Name = "Anthropic API", Provider = "Anthropic", UsedIn = "Backlot, Marketeer, torrent-mover", LastRotated = now.Date.AddDays(-97), RotateEveryDays = 90 },
                new KeyRecord { Name = "fal.ai", Provider = "fal", UsedIn = "Backlot", LastRotated = now.Date.AddDays(-81), RotateEveryDays = 90 },
                new KeyRecord { Name = "Whisper service key", Provider = "transcribe-with-whisper", UsedIn = "Quick Transcribe Note, Backlot", LastRotated = now.Date.AddDays(-12), RotateEveryDays = 180 },
            });
            DateTime At(int days, int h, int m) => now.Date.AddDays(days).AddHours(h).AddMinutes(m);
            host.Scheduler.Schedule.Items.AddRange(new[]
            {
                new ScheduleItem { Title = "Keep awake overnight", Anchor = At(0, 23, 0), NextDue = At(0, 23, 0), Repeat = Repeat.EveryDays, Action = ActionKind.JigglerStart, ActionArg = "8h" },
                new ScheduleItem { Title = "Run the ecosystem overview", Notes = "Weekly consistency pass.", Anchor = At(3, 10, 0), NextDue = At(3, 10, 0), Repeat = Repeat.EveryWeeks },
                new ScheduleItem { Title = "Check F: drive health", Anchor = At(1, 9, 30), NextDue = At(1, 9, 30), Repeat = Repeat.EveryMonths },
                new ScheduleItem { Title = "Renew domain", Anchor = At(-2, 12, 0), NextDue = At(-2, 12, 0), Done = true, LastFired = At(-2, 12, 0) },
            });
            host.Scheduler.SaveKeys();
            host.Scheduler.SaveSchedule();
            host.Notifier.Add("key", "Anthropic API key: 7 days overdue", "Rotate it, then press \"Rotated today\" in HashBoard.", toast: false);
            host.Notifier.Add("schedule", "Check F: drive health", "", toast: false);
            host.Jiggle.Coordinator.Registry.Attach("auto-1b0fb5e5-0deb-4b64", "HashBoard", 0, now.AddMinutes(-42));
            host.Jiggle.Coordinator.Registry.Attach("auto-77c2a90e-51d3-4e1a", "torrent-mover", 0, now.AddMinutes(-9));
        }
        if (host.Services.Items.Count == 0)
        {
            foreach (var d in new[]
            {
                new ServiceDef { Name = "admin-server", Group = "ScanGo", Command = "ping -n 120 127.0.0.1", WorkingDir = @"C:\Windows" },
                new ServiceDef { Name = "admin-client", Group = "ScanGo", Command = "ping -n 120 127.0.0.1", DependsOn = { "admin-server" } },
                new ServiceDef { Name = "jellyfin", Group = "Media", Command = "ping -n 120 127.0.0.1", Caution = "someone may be watching a film", AutoStart = true },
                new ServiceDef { Name = "torrent page", Group = "Media", Command = "ping -n 120 127.0.0.1" },
                new ServiceDef { Name = "broken example", Group = "Media", Command = "echo could not find the config file & exit 3", MaxRestarts = 0 },
                new ServiceDef { Name = "nightrole-server", Group = "NightRole", Command = "ping -n 120 127.0.0.1", AskBeforeStart = true },
            }) host.Services.Save(d);
        }

        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -6000; w.Top = -6000; w.ShowInTaskbar = false; w.ShowActivated = false;
        w.Show();

        void Shot(string name)
        {
            w.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            var root = w.RootElement;
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(Path.Combine(dir, name + ".png"));
            enc.Save(fs);
        }

        void Pump(Task t)
        {
            var frame = new DispatcherFrame();
            t.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
            Dispatcher.PushFrame(frame);
        }
        var demo = host.Services.Items.Where(i => i.Def.Name is "admin-client" or "jellyfin" or "broken example").ToList();
        foreach (var rt in demo) host.Services.StartService(rt);
        Pump(Task.Delay(3500));

        w.Navigate("home"); Shot("1-home");
        w.Navigate("services"); Pump(Task.Delay(1200)); Shot("9-services");
        w.Page<ServicesPage>("services").OpenEditor(host.Services.Find("jellyfin")); Shot("10-services-edit");

        // Press the screen's real buttons (not the manager behind them) and write down what happened.
        var page = w.Page<ServicesPage>("services");
        var results = new List<string>();
        void Check(string what, bool ok) => results.Add((ok ? "PASS " : "FAIL ") + what);
        Button? RowButton(string service, string label) => Descendants<Button>(page)
            .FirstOrDefault(b => b.IsVisible && b.DataContext is ServiceRow r && r.Name == service && b.Content as string == label);
        void Click(Button? b) => b?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        w.Navigate("services"); Pump(Task.Delay(400));
        Click(RowButton("torrent page", "Start")); Pump(Task.Delay(1500));
        Check("Start button on a row starts that service", host.Services.Find("torrent page")?.State == ServiceState.Running);
        Check("...and the row now offers Stop and Restart", RowButton("torrent page", "Stop") != null);
        Click(RowButton("torrent page", "Stop")); Pump(Task.Delay(2500));
        Check("Stop button on a row stops it", host.Services.Find("torrent page")?.State == ServiceState.Stopped);

        page.OpenEditor(null);
        Click(Descendants<Button>(page).FirstOrDefault(b => b.IsVisible && b.Content as string == "Save")); Pump(Task.Delay(200));
        Check("Save with nothing filled in is refused with a message", page.EdError.IsVisible && host.Services.Items.Count == 6);
        page.EdName.Text = "made in the form"; page.EdGroup.Text = "Media"; page.EdCommand.Text = "echo hello from the form";
        page.EdDepends.Text = "jellyfin, no-such-service";
        Click(Descendants<Button>(page).FirstOrDefault(b => b.IsVisible && b.Content as string == "Save")); Pump(Task.Delay(200));
        Check("a 'start after' name that doesn't exist is refused: " + page.EdError.Text, page.EdError.IsVisible && host.Services.Find("made in the form") == null);
        page.EdDepends.Text = "jellyfin";
        Click(Descendants<Button>(page).FirstOrDefault(b => b.IsVisible && b.Content as string == "Save")); Pump(Task.Delay(400));
        var made = host.Services.Find("made in the form");
        Check("Save adds the new service and closes the form", made != null && !page.Editor.IsVisible && made.Def.DependsOn.SequenceEqual(new[] { "jellyfin" }));
        Check("...and it shows in the list under its group", RowButton("made in the form", "Start") != null);
        Click(RowButton("made in the form", "Start")); Pump(Task.Delay(2000));
        Check("starting it runs the command and records the output", made != null && made.State == ServiceState.Finished && host.Services.TailLog(made, 5).Contains("hello from the form"));
        Pump(Task.Delay(800));
        int allLines = page.LogBox.Text.Split((char)10).Length;
        page.SearchBox.Text = "HELLO"; Pump(Task.Delay(800));
        var found = page.LogBox.Text.Split((char)10);
        Check($"searching the log keeps only matching lines ({allLines} lines -> {found.Length})", found.Length < allLines && found.All(l => l.Contains("hello", StringComparison.OrdinalIgnoreCase)));
        page.SearchBox.Text = "zzz-not-there"; Pump(Task.Delay(800));
        Check("a search with no matches says so", page.LogBox.Text.Contains("nothing in this log matches"));
        page.SearchBox.Text = ""; Pump(Task.Delay(800));
        var asked = host.AskPermission("Let an agent start \"nightrole-server\"?", "It is marked \"ask before starting\", so it is your call.", "Asked by an agent working in \"Nightrole\" (session 1b0fb5e5).", 30);
        Pump(Task.Delay(400));
        var box = Application.Current.Windows.OfType<PermissionWindow>().FirstOrDefault();
        if (box != null)
        {
            box.UpdateLayout();
            var img = new RenderTargetBitmap((int)Math.Ceiling(box.RootElement.ActualWidth), (int)Math.Ceiling(box.RootElement.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            img.Render(box.RootElement);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(img));
            using (var fs = File.Create(Path.Combine(dir, "11-permission.png"))) png.Save(fs);
        }
        Check("the permission box does not take the keyboard and has no default button", box != null && !box.IsActive && !box.AllowBtn.IsDefault && !box.AllowBtn.Focusable);
        Click(box?.AllowBtn); Pump(Task.Delay(300));
        Check("clicking Allow answers yes and closes the box", asked.IsCompleted && asked.Result == true && !Application.Current.Windows.OfType<PermissionWindow>().Any());
        asked = host.AskPermission("x", "y", "z", 30); Pump(Task.Delay(300));
        Click(Application.Current.Windows.OfType<PermissionWindow>().FirstOrDefault()?.DenyBtn); Pump(Task.Delay(300));
        Check("clicking Don't allow answers no", asked.IsCompleted && asked.Result == false);
        asked = host.AskPermission("x", "y", "z", 2); Pump(Task.Delay(3200));
        Check("no answer in time closes it and is NOT a yes", asked.IsCompleted && asked.Result == null && !Application.Current.Windows.OfType<PermissionWindow>().Any());
        // The Copy check uses the real clipboard, so whatever text was on it is put back afterwards.
        string? before = null; try { if (Clipboard.ContainsText()) before = Clipboard.GetText(); } catch { }
        Click(Descendants<Button>(page).FirstOrDefault(b => b.IsVisible && b.Content as string == "Copy")); Pump(Task.Delay(300));
        string clip = ""; try { clip = Clipboard.GetText(); } catch { }
        Check("Copy puts the service state and its log on the clipboard", clip.Contains("[made in the form]") && clip.Contains("hello from the form"));
        try { if (before != null) Clipboard.SetText(before); else Clipboard.Clear(); } catch { }
        // Night mode, drawn on overlays parked far off-screen and fast-forwarded by hand: nothing touches a real monitor.
        void ShotOf(FrameworkElement root, string name)
        {
            root.UpdateLayout();
            w.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var img = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            img.Render(root);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(img));
            using var fs = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(fs);
        }
        var nightScripts = host.Night.LoadScripts();
        var single = nightScripts.FirstOrDefault(x => x.Name == "late-shift") ?? nightScripts.First(x => !x.Dual);
        var (d1, one) = host.Night.BuildVirtual(new[] { (1920, 1080, true) }, new[] { single }, 4);
        var fake = new DateTime(2026, 11, 23, 3, 0, 0);
        d1.Start(fake);
        for (int i = 0; i < 40 * 70 && d1.StoriesFinished == 0; i++) d1.Step(fake = fake.AddMilliseconds(25));
        ShotOf(one[0].RootElement, "12-night-one-screen");
        Check($"night mode: an overlay drew {one[0].LineCount} lines of \"{single.Name}\" at the right size", one[0].LineCount >= 5 && one[0].Cols > 100);
        foreach (var o in one) o.Close();

        var pair = nightScripts.FirstOrDefault(x => x.Name == "war-games") ?? nightScripts.FirstOrDefault(x => x.Dual);
        if (pair != null)
        {
            var (d2, two) = host.Night.BuildVirtual(new[] { (1080, 1920, true), (1920, 1080, false) }, new[] { pair }, 4);
            d2.Start(fake);
            for (int i = 0; i < 40 * 150 && d2.StoriesFinished == 0; i++) d2.Step(fake = fake.AddMilliseconds(25));
            var mapScreen = two.First(x => x.Aspect > 1); var consoleScreen = two.First(x => x.Aspect < 1);
            ShotOf(mapScreen.RootElement, "13-night-map-screen");
            ShotOf(consoleScreen.RootElement, "14-night-console-screen");
            Check($"night mode: \"{pair.Name}\" put its map on the landscape screen and its console on the portrait one", mapScreen.InMap && !consoleScreen.InMap && consoleScreen.LineCount > 0);
            Check("night mode: the map screen shows only the map (no text under it)", mapScreen.LineCount == 0);
            foreach (var o in two) o.Close();
        }
        Check("night mode follows the jiggler's setting (and is not showing now)", !host.Night.Active);

        // Pause all: the pop-up, then pausing for real, the banner, and its Resume button.
        var upBefore = host.Services.Running().Select(r => r.Def.Name).OrderBy(n => n).ToList();
        var pauseBox = new PauseWindow(host.Services.Running(), null, new List<ServiceRuntime>())
            { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowActivated = false };
        pauseBox.Show();
        pauseBox.UntilChoice.IsChecked = true;
        pauseBox.UntilBox.Text = "45m";
        ShotOf(pauseBox.RootElement, "15-pause");
        Check("pause pop-up: lists what will stop, warns about caution notes, previews '45m' as a time",
            pauseBox.ListText.Text.Contains("jellyfin") && pauseBox.CautionText.IsVisible && pauseBox.UntilHint.Text.StartsWith("back at "));
        pauseBox.Close();
        Pump(host.Services.PauseAll(DateTime.Now.AddMinutes(45)));
        Pump(Task.Delay(400));
        Check($"pause all stops everything that was running ({string.Join(", ", upBefore)})",
            upBefore.Count > 0 && host.Services.Running().Count == 0 && host.Services.Paused?.Services.Count == upBefore.Count);
        w.Navigate("services"); Pump(Task.Delay(300));
        Check("the Services page shows the paused banner", page.PausedBanner.IsVisible && page.PausedTitle.Text.Contains("paused until"));
        Shot("16-services-paused");
        Click(Descendants<Button>(page).FirstOrDefault(b => b.IsVisible && b.Content as string == "Resume now")); Pump(Task.Delay(1500));
        w.Navigate("services"); Pump(Task.Delay(300));
        Check("Resume now starts the same ones again and the banner goes",
            host.Services.Paused == null && !page.PausedBanner.IsVisible && upBefore.All(n => ServiceRules.IsUp(host.Services.Find(n)!.State)));

        try { CheckProjects(); }
        catch (Exception ex) { Check("the projects screen check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckProjects() {
        // Projects and agent sessions, against the fake store only.
        Check("sessions: the screen check is looking at the fake store, not the real one",
            host.Sessions.Root.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase));
        int openedAtStart = SessionFiles.Opened;
        var scango = new Project { Name = "ScanGo", NextStep = "Ship 1.4 to the Play Store", Folders = { new ProjectFolder { Path = FakeScanGo } }, AccessAsked = true };
        var backlot = new Project { Name = "Backlot", NextStep = "Finish the Cutting Room", Folders = { new ProjectFolder { Path = FakeBacklot } }, AccessAsked = true };
        var oldIdea = new Project { Name = "Storeforge", State = ProjectState.Active, Touched = now.AddDays(-30), Created = now.AddDays(-60), AccessAsked = true };
        foreach (var p in new[] { scango, backlot, oldIdea }) host.Projects.Save(p);
        host.Projects.SetFocus(scango);
        string Cli(params string[] args) => host.Handle(new IpcRequest { Args = args, Cwd = FakeScanGo, SessionId = "abcdef1234567890" }).Text;
        Cli("todo", "add", "Approve the Play Store listing", "--why", "permission", "--note", "1. Open the Play Console 2. Check the screenshots 3. Press Send for review");
        Cli("todo", "add", "Plug the test phone in and run the release build", "--why", "presence", "--project", "Backlot");
        host.Projects.AddTodo("Check the payout numbers by hand", TodoWhy.Verification, "", scango.Id, "you");
        Cli("note", "add", "The Play Store review asked for a new screenshot of the map.", "--title", "Play Store review");
        Cli("project", "update", "Backlot", "--next", "Wire the audio mixer");
        var todoList = Cli("todo", "list");
        Check("hb todo add files an agent's item under the project its folder is in, and lists it",
            host.Projects.Todos.Any(t => t.ProjectId == scango.Id && t.AddedBy.Contains("ScanGo")) && todoList.Contains("Approve the Play Store listing"));
        var doneId = host.Projects.Todos.First(t => t.Text.StartsWith("Plug")).Id[..6];
        Cli("todo", "done", doneId);
        Check("hb todo done marks it done by the start of its id", host.Projects.Todos.First(t => t.Text.StartsWith("Plug")).Done != null);
        var payout = host.Projects.Todos.First(t => t.Text.StartsWith("Check the payout"));
        var noted = Cli("todo", "note", payout.Id[..6], "Compare three payouts with the distances on the map");
        Check("hb todo note saves steps on an item; hb todo list shows an item's steps numbered under it: " + noted,
            noted.StartsWith("Saved 1 step") && payout.WhyNote.StartsWith("Compare three") && todoList.Contains("\n          2. Check the screenshots"));
        Check("hb note add files the note under ScanGo; hb project update changes the next step",
            host.Notes.LoadAll().Any(n => n.ProjectId == scango.Id && n.Source == "agent") && backlot.NextStep == "Wire the audio mixer");
        // hb key: names and dates for the Keys page, never a key
        int keysBefore = host.Scheduler.Keys.Count;
        var keyAdd = host.Handle(new IpcRequest { Args = new[] { "key", "add", "Marketeer Railway Anthropic", "--provider", "Anthropic", "--used-in", "marketeer-web on Railway",
            "--rotated", DateTime.Today.AddDays(-80).ToString("yyyy-MM-dd"), "--every", "90", "--warn", "14" }, Cwd = FakeScanGo, SessionId = "abcdef1234567890" });
        var addedKey = KeyRules.Find(host.Scheduler.Keys, "marketeer railway anthropic");
        Check("hb key add tracks a key's name, place and dates, and says when it is due: " + keyAdd.Text,
            keyAdd.Code == 0 && addedKey is { Provider: "Anthropic", RotateEveryDays: 90 } && addedKey.LastRotated == DateTime.Today.AddDays(-80)
            && keyAdd.Text.Contains("due in 10 days") && File.ReadAllText(AppPaths.File("keys.json")).Contains("Marketeer Railway Anthropic"));
        var keyLeak = host.Handle(new IpcRequest { Args = new[] { "key", "add", "Leaky", "--note", "sk-ant-api03-AbCdEf0123456789xyz" } });
        var keyTwice = host.Handle(new IpcRequest { Args = new[] { "key", "add", "marketeer railway anthropic" } });
        var keyFuture = host.Handle(new IpcRequest { Args = new[] { "key", "add", "Later", "--rotated", DateTime.Today.AddDays(3).ToString("yyyy-MM-dd") } });
        Check("hb key add refuses anything that looks like a key, a name already tracked, and a date in the future",
            keyLeak.Code == 1 && keyLeak.Text.Contains("nothing was saved") && keyTwice.Code == 1 && keyTwice.Text.Contains("already tracked")
            && keyFuture.Code == 1 && host.Scheduler.Keys.Count == keysBefore + 1 && !File.ReadAllText(AppPaths.File("keys.json")).Contains("sk-ant"));
        var keyRot = Cli("key", "rotated", "Marketeer Railway Anthropic");
        var keyListed = Cli("key", "list");
        Check("hb key rotated starts its reminder again; hb key list shows it: " + keyRot,
            addedKey!.LastRotated == DateTime.Today && keyRot.Contains("Next due " + DateTime.Today.AddDays(90).ToString("yyyy-MM-dd"))
            && keyListed.Contains("Marketeer Railway Anthropic  (Anthropic)") && keyListed.Contains("used in: marketeer-web on Railway")
            && Cli("key", "rotated", "Nope").Contains("No key called"));
        host.Notes.Save(new UserNote { Title = "Pricing idea", Body = "Distance-based fee table for drivers.", ProjectId = scango.Id });

        host.Sessions.ScanSoon(); Pump(Task.Delay(2500));
        var projPage = w.Page<ProjectsPage>("projects");
        w.Navigate("projects"); projPage.Select(scango.Id); Pump(Task.Delay(400));
        string PageText(DependencyObject root) => string.Join("\n", Descendants<TextBlock>(root).Select(t => t.Text)
            .Concat(Descendants<TextBox>(root).Select(t => t.Text)));
        var nothingText = PageText(projPage);
        Check($"privacy: at Nothing, no session files were opened ({SessionFiles.Opened - openedAtStart}) and no titles show",
            SessionFiles.Opened == openedAtStart && !nothingText.Contains("Driver payouts") && nothingText.Contains("Session 11111111"));
        Check("sessions: ScanGo's own two and its worktree's one are found; Backlot's is not among them",
            host.Sessions.For(scango).Count == 3 && host.Sessions.For(backlot).Count == 1);
        Shot("17-projects-nothing");

        scango.Access = SessionAccess.Track;
        host.Projects.Save(scango);
        host.Sessions.AccessChanged(scango);
        Pump(Task.Delay(2500));
        projPage.Refresh(); Pump(Task.Delay(300));
        var trackText = PageText(projPage);
        Check($"privacy: Track opens only ScanGo's 3 sessions ({SessionFiles.Opened - openedAtStart}) and shows their titles and status",
            SessionFiles.Opened - openedAtStart == 3 && trackText.Contains("Driver payouts by distance") && trackText.Contains("Needs your answer"));
        Shot("18-projects-track");
        w.Navigate("home"); Pump(Task.Delay(300));
        var homeText = PageText(w.Page<HomePage>("home"));
        Check("home: the agent with a question shows under Agents waiting; Storeforge has gone quiet; two items for you",
            homeText.Contains("Play Store release notes") && homeText.Contains("Storeforge") && w.Page<HomePage>("home").ForYouCount.Text == "2");
        Check("home: Agents waiting says which projects it can't see (set to Nothing) instead of claiming nobody is waiting",
            homeText.Contains("Can't see the agents of 2 projects set to Nothing (Backlot, Storeforge)") && !homeText.Contains("No agent is waiting for you."));
        Shot("19-home-work");
        var screens = new Rect(0, 0, 1920, 1080);
        Check("window memory: a place on a connected screen is used; one on a screen that's gone is not",
            WindowMemory.OnScreen(new WindowPlace { HasBounds = true, Left = 1800, Top = 100, Width = 900, Height = 700 }, screens)
            && !WindowMemory.OnScreen(new WindowPlace { HasBounds = true, Left = 2200, Top = 100, Width = 900, Height = 700 }, screens)
            && !WindowMemory.OnScreen(new WindowPlace(), screens));
        WindowMemory.Save(w);
        Check("window memory: it saves whether the window is open and which page it's on", WindowMemory.Load().Page == "home");
        w.Navigate("foryou"); Pump(Task.Delay(300)); Shot("20-for-you");
        var fyPage = w.Page<ForYouPage>("foryou");
        Check("for you: the add section is closed until you open it", fyPage.AddCard.Visibility != Visibility.Visible && (fyPage.AddToggle.Content as string ?? "").Contains("Add an item"));
        fyPage.ShowAdd(true); Pump(Task.Delay(200));
        Check("for you: opening it shows the add box and its new-item choices", fyPage.AddCard.IsVisible && (fyPage.AddToggle.Content as string ?? "").Contains("Hide"));
        Shot("20a-for-you-adding");
        fyPage.ShowAdd(false); Pump(Task.Delay(200));
        Check("for you: each open item has Help me, and its steps show as a numbered list",
            Descendants<Button>(fyPage).Count(b => b.Content as string == "Help me" && b.IsVisible) == 2 && PageText(fyPage).Contains("2.  Check the screenshots"));
        var play = host.Projects.Todos.First(t => t.Text.StartsWith("Approve the Play Store"));
        var copyBtns = Descendants<Button>(fyPage).Where(b => b.Content as string == "" && b.IsVisible).ToList();
        Check("for you: each item has a Copy button, and its text is selectable (read-only text boxes)",
            copyBtns.Count == 2 && Descendants<TextBox>(fyPage).Any(x => x.IsReadOnly && x.IsVisible && x.Text == play.Text));
        var playCopy = ForYouPage.CopyText(play, host.Projects.Get(play.ProjectId)?.Name);
        Check("for you: Copy gives the whole item - what, why, project, who and when as a date, then numbered steps",
            playCopy.StartsWith(play.Text + Environment.NewLine + "Needs your OK") && playCopy.Contains(play.Created.ToString("d MMM yyyy"))
            && playCopy.Contains(Environment.NewLine + Environment.NewLine + "1. Open the Play Console" + Environment.NewLine + "2. Check the screenshots")
            && (play.ProjectId == null || playCopy.Contains(host.Projects.Get(play.ProjectId)!.Name)));
        // The button itself, on the real clipboard (whatever was on it is put back afterwards).
        string? clipWas = null; try { if (Clipboard.ContainsText()) clipWas = Clipboard.GetText(); } catch { }
        var playBtn = copyBtns.FirstOrDefault(b => (b.DataContext as TodoRow)?.Id == play.Id);
        playBtn?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        // Other programs (clipboard history and the like) open the clipboard the moment it changes, so reading it
        // straight back can find it busy for a moment: try a few times.
        string clipNow = "";
        for (int i = 0; i < 20 && clipNow != playCopy; i++) { try { clipNow = Clipboard.GetText(); } catch { } if (clipNow != playCopy) Pump(Task.Delay(100)); }
        Check("for you: pressing Copy puts that item on the clipboard and shows a tick"
                + (clipNow == playCopy ? "" : $" (clipboard had {clipNow.Length} characters; status: {fyPage.HelpStatus.Text})"),
            playBtn != null && clipNow == playCopy && playBtn.Content as string == "");
        Shot("20c-for-you-copied");
        try { if (clipWas != null) Clipboard.SetText(clipWas); else Clipboard.Clear(); } catch { }
        var helpMsg = ForYouPage.AskHelp(payout);
        var helpReq = host.Agent.Requests.LastOrDefault(r => r.Verb == AgentVerb.Help && r.Target == payout.Id[..8]);
        Check("for you: Help me asks the HashBoard agent to walk you through that item: " + helpMsg,
            helpReq != null && helpReq.By == "you" && helpReq.Detail == payout.Text && helpMsg.Contains("isn't listening"));
        if (helpReq != null) host.Agent.Finish(helpReq.Id, "snap test", "you");
        // The filters above the list (the add box's chips only set up a new item).
        RadioButton? Chip(Panel panel, string start) => panel.Children.OfType<RadioButton>().FirstOrDefault(r => (r.Content as string ?? "").StartsWith(start));
        Check("for you: filter chips list the projects and reasons with counts",
            Chip(fyPage.FilterProjects, "All projects (2)") != null && Chip(fyPage.FilterProjects, "ScanGo (2)") != null && Chip(fyPage.FilterWhy, "Needs your OK (1)") != null);
        Chip(fyPage.FilterWhy, "Needs your OK")!.IsChecked = true; Pump(Task.Delay(300)); fyPage.Refresh();
        Check("for you: a reason filter shows only those items, and says how many it is showing",
            fyPage.List.Items.Count == 1 && PageText(fyPage).Contains("Approve the Play Store listing") && !PageText(fyPage).Contains("Check the payout")
            && fyPage.CountText.Text.Contains("SHOWING 1"));
        Shot("20b-for-you-filtered");
        Chip(fyPage.FilterWhy, "Any reason")!.IsChecked = true; Pump(Task.Delay(300));
        fyPage.ShowDone.IsChecked = true; fyPage.Refresh(); Pump(Task.Delay(300));
        Chip(fyPage.FilterProjects, "Backlot")!.IsChecked = true; Pump(Task.Delay(300)); fyPage.Refresh();
        Check("for you: a project filter shows only that project's items (with Show done, Backlot's done one)",
            fyPage.List.Items.Count == 1 && PageText(fyPage).Contains("Plug the test phone in"));
        Chip(fyPage.FilterProjects, "All projects")!.IsChecked = true; fyPage.ShowDone.IsChecked = false; Pump(Task.Delay(300)); fyPage.Refresh();
        Check("for you: All projects shows everything open again", fyPage.List.Items.Count == 2 && !fyPage.CountText.Text.Contains("SHOWING"));
        Check("privacy: no sentinel text anywhere on Projects, Home or For you",
            !(trackText + homeText + PageText(w.Page<ForYouPage>("foryou"))).Contains("SENTINEL"));

        scango.Access = SessionAccess.None;
        host.Projects.Save(scango);
        host.Sessions.AccessChanged(scango);
        w.Navigate("projects"); projPage.Refresh(); Pump(Task.Delay(200));
        Check("privacy: back to Nothing hides the titles at once", !PageText(projPage).Contains("Driver payouts"));

        var access = new AccessWindow("ScanGo", 3) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowActivated = false };
        access.Show(); ShotOf(access.RootElement, "21-access"); access.Close();

        // Drop three things on ScanGo: a file whose name is taken in the inbox, a plain file, and a folder.
        // Outside the data folder: files inside HashBoard's own data are (rightly) never moved.
        var downloads = AppPaths.DataDir.TrimEnd('\\') + "-downloads";
        Directory.CreateDirectory(Path.Combine(downloads, "a folder"));
        File.WriteAllText(Path.Combine(downloads, "report.txt"), "new report");
        File.WriteAllText(Path.Combine(downloads, "photo.txt"), "photo");
        var inbox = ProjectRules.InboxFor(scango, host.Settings.Projects.InboxName)!;
        Directory.CreateDirectory(inbox);
        File.WriteAllText(Path.Combine(inbox, "report.txt"), "the one already there");
        var dropTask = ProjectsPage.DropInto(scango, new[] { Path.Combine(downloads, "report.txt"), Path.Combine(downloads, "photo.txt"), Path.Combine(downloads, "a folder") });
        Pump(dropTask);
        string Read(string path) => File.Exists(path) ? File.ReadAllText(path) : "(missing)";
        Check("drop: a clashing name becomes report (2).txt and the file already there is untouched: " + dropTask.Result,
            Read(Path.Combine(inbox, "report.txt")) == "the one already there" && Read(Path.Combine(inbox, "report (2).txt")) == "new report");
        Check("drop: the files left Downloads; the folder was refused and left alone: " + dropTask.Result,
            !File.Exists(Path.Combine(downloads, "photo.txt")) && File.Exists(Path.Combine(inbox, "photo.txt")) && Directory.Exists(Path.Combine(downloads, "a folder"))
            && dropTask.Result!.Contains("folders are not moved"));
        var photoMove = host.Projects.MovesFor(scango).First(m => m.Dest.EndsWith("photo.txt"));
        Check("drop: Undo puts it back where it came from", host.Projects.Undo(photoMove) == null && File.Exists(Path.Combine(downloads, "photo.txt")) && !File.Exists(Path.Combine(inbox, "photo.txt")));
        projPage.Refresh(); Pump(Task.Delay(300)); projPage.Detail.ScrollToEnd(); Pump(Task.Delay(200)); Shot("22-projects-inbox");
        var listText = Cli("project", "list");
        Check("hb project list shows HashBoard's own data and no session titles", listText.Contains("ScanGo") && !listText.Contains("Driver payouts") && !listText.Contains("SENTINEL"));

        // An agent making sure its project is in the dashboard.
        IpcResponse AgentIn(string cwd, params string[] args) => host.Handle(new IpcRequest { Args = args, Cwd = cwd, SessionId = "feedface12345678" });
        var mkt = Directory.CreateDirectory(Path.Combine(FakeRoot, "projects", "Marketeer")).FullName;
        int projBefore = host.Projects.Items.Count, todosBefore = host.Projects.Todos.Count;
        var already = AgentIn(Directory.CreateDirectory(Path.Combine(FakeScanGo, "app")).FullName, "project", "add", "ScanGo");
        Check("hb project add: from a folder already in a project it changes nothing", already.Code == 0 && already.Text.Contains("Already") && host.Projects.Items.Count == projBefore);
        var added = AgentIn(mkt, "project", "add", "Marketeer");
        var mp = host.Projects.Find("Marketeer");
        Check("hb project add: a new project gets the agent's folder, starts at Nothing, and choosing access goes on the owner's checklist: " + added.Text,
            added.Code == 0 && mp != null && mp.Access == SessionAccess.None && !mp.AccessAsked && mp.Folders.Single().Path == ProjectRules.Normal(mkt)
            && host.Projects.Todos.Any(t => t.ProjectId == mp.Id && t.Why == TodoWhy.Permission && t.Done == null && t.Text.Contains("Choose what HashBoard may see")));
        var noOk = AgentIn(mkt, "project", "access", "Marketeer", "track");
        Check("hb project access: refused without the owner's approval, and nothing changes", noOk.Code == 1 && noOk.Text.Contains("owner") && mp!.Access == SessionAccess.None && !mp.AccessAsked);
        Check("hb project access: an unknown level is refused", AgentIn(mkt, "project", "access", "Marketeer", "everything", "--owner-approved").Code == 1 && mp.Access == SessionAccess.None);
        var okAccess = AgentIn(mkt, "project", "access", "Marketeer", "track", "--owner-approved");
        Check("hb project access: with the owner's approval it is set, the question counts as answered, and its checklist item closes: " + okAccess.Text,
            okAccess.Code == 0 && mp.Access == SessionAccess.Track && mp.AccessAsked
            && host.Projects.Todos.Where(t => t.ProjectId == mp.Id && t.Text.StartsWith(ProjectRules.AccessTodoStart)).All(t => t.Done != null)
            && host.Notifier.Notes.Any(n => n.Title.Contains("Marketeer") && n.Title.Contains("Track")));
        var again = AgentIn(mkt, "project", "add", "Marketeer");
        Check("hb project add: running it again changes nothing", again.Text.Contains("Already") && host.Projects.Items.Count == projBefore + 1);
        var elsewhere = Directory.CreateDirectory(Path.Combine(FakeRoot, "elsewhere", "Backlot-copy")).FullName;
        int folders = host.Projects.Find("Backlot")!.Folders.Count;
        var other = AgentIn(elsewhere, "project", "add", "Backlot");
        Check("hb project add: a known name in a new folder is NOT widened by the agent; the owner is asked on the checklist",
            other.Code == 0 && host.Projects.Find("Backlot")!.Folders.Count == folders && host.Projects.Todos.Any(t => t.Done == null && t.Text.Contains(elsewhere)));
        var parent = AgentIn(Path.Combine(FakeRoot, "projects"), "project", "add", "Overview");
        Check("hb project add: a folder holding other projects is added on its own, not swallowing them",
            host.Projects.Find("Overview")?.Folders.Single().IncludeSubfolders == false && ProjectRules.ForPath(host.Projects.Items, FakeScanGo)?.Name == "ScanGo");
        var tradeDir = Directory.CreateDirectory(Path.Combine(FakeRoot, "projects", "trading-tool")).FullName;
        const string tradeSid = "feedface-1111-2222-3333-444455556666";
        var fromParent = host.Handle(new IpcRequest { Args = new[] { "project", "add", "Trading", "--folder", tradeDir }, Cwd = Path.Combine(FakeRoot, "projects"), SessionId = tradeSid });
        var trade = host.Projects.Find("Trading");
        Check("hb project add: an agent working from another folder gets its own session linked to the project it added (still at Nothing): " + fromParent.Text,
            fromParent.Code == 0 && trade != null && trade.Access == SessionAccess.None
            && trade.Sessions.Any(s => s.Key == "claude:" + tradeSid && !s.Ignored && s.Access == null));
        var fromInside = AgentIn(mkt, "project", "add", "Marketeer");
        Check("hb project add: an agent inside the project's folder is not linked (its folder finds it)", !host.Projects.Find("Marketeer")!.Sessions.Any());
        var someSession = host.Sessions.Rows.First().Listing;
        var noOkLink = AgentIn(mkt, "project", "link", "Trading", someSession.Id[..8]);
        var okLink = AgentIn(mkt, "project", "link", "Trading", someSession.Id[..8], "--owner-approved");
        Check("hb project link: refused without the owner's yes; with it, the session shows on the project's page: " + okLink.Text,
            noOkLink.Code == 1 && okLink.Code == 0 && trade!.Sessions.Any(s => s.Key == someSession.Key));
        foreach (var name in new[] { "Marketeer", "Overview", "Trading" }) if (host.Projects.Find(name) is Project gone) host.Projects.Delete(gone);
        foreach (var t in host.Projects.Todos.Where(t => t.AddedBy.Contains("feedface")).ToList()) host.Projects.DeleteTodo(t);
        Check("hb project add: the test's projects and checklist items are cleaned up again", host.Projects.Items.Count == projBefore && host.Projects.Todos.Count == todosBefore);
        }

        try { CheckPhone(); }
        catch (Exception ex) { Check("the phone screen check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckPhone()
        {
            var cfg = host.Settings.Phone;
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start(); int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            cfg.Enabled = true; cfg.Port = port;
            // No input hooks or night overlay from a test run: the phone starts the jiggler with these settings.
            host.Settings.Jiggler.AutoStop = false; host.Settings.Jiggler.NightMode = false; host.Settings.Jiggler.Visible = false;
            host.Phone.Start();
            Check("phone: the dashboard listens on this PC only (127.0.0.1)", host.Phone.Running);
            using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(10) };
            (int code, string body, System.Net.Http.HttpResponseMessage resp) Call(string method, string path, string? json = null, string? key = null)
            {
                var req = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(method), path);
                if (json != null) req.Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");
                if (key != null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                var send = http.SendAsync(req); Pump(send);
                var read = send.Result.Content.ReadAsStringAsync(); Pump(read);
                return ((int)send.Result.StatusCode, read.Result, send.Result);
            }
            var page = Call("GET", "/");
            Check("phone: the page is served, with a strict content policy", page.code == 200 && page.body.Contains("PAIR THIS PHONE")
                && page.resp.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.First().Contains("frame-ancestors 'none'"));
            Check("phone: nothing is answered without a paired phone's key", Call("GET", "/api/state").code == 401);
            Check("icons: the owner's artwork is built in (phone app sizes and the window icon) and the phone app offers it as maskable",
                IconFactory.Art("app-192.png")?.Length > 20000 && IconFactory.Art("app-512.png")?.Length > 100000 && IconFactory.Art("app-apple-touch.png") != null
                && IconFactory.Art("app-maskable-512.png") is { Length: > 100000 } mk && !mk.SequenceEqual(IconFactory.Art("app-512.png")!)
                && Call("GET", "/icon-maskable-512.png?v=2").code == 200
                && IconFactory.Art("hashboard.ico") != null && IconFactory.WindowIcon() is BitmapFrame { Decoder: IconBitmapDecoder }
                && Call("GET", "/manifest.webmanifest").body.Contains("\"maskable\"") && Call("GET", "/apple-touch-icon.png").code == 200);
            Check("phone: pairing with no code waiting is refused", Call("POST", "/api/pair", "{\"code\":\"ABCDEFGHJK\",\"name\":\"x\"}").code == 403);
            var pairCode = host.Phone.Pairing.NewCode(DateTime.Now);
            var pairJson = System.Text.Json.JsonSerializer.Serialize(new { code = pairCode, name = "Test phone" });
            var paired = Call("POST", "/api/pair", pairJson);
            var key = paired.code == 200 ? System.Text.Json.JsonDocument.Parse(paired.body).RootElement.GetProperty("key").GetString() : null;
            Check("phone: the code on the PC's screen pairs the phone and gives it a key", key is { Length: >= 40 } && host.Phone.Book.Phones.Any(p => p.Name == "Test phone"));
            Check("phone: the same code can't be used twice", Call("POST", "/api/pair", pairJson).code == 403);

            // The private page for the built-in agent's key. The check after saving goes to a closed local port, never to Anthropic.
            host.Agent.BaseUrl = "http://127.0.0.1:1";
            const string phoneFakeKey = "sk-ant-api03-snap-fake-key-000000000000-ABCD";
            Check("phone: the agent key page is served", Call("GET", "/agent-key").code == 200 && Call("GET", "/agent-key").body.Contains("ANTHROPIC KEY"));
            Check("phone: saving a key without a paired phone's key is refused", Call("POST", "/api/agent-key", $"{{\"key\":\"{phoneFakeKey}\"}}").code == 401 && !host.Agent.HasKey);
            Check("phone: something that isn't an API key is refused", Call("POST", "/api/agent-key", "{\"key\":\"hello there\"}", key).code == 400 && !host.Agent.HasKey);
            var saved = Call("POST", "/api/agent-key", $"{{\"key\":\"{phoneFakeKey}\",\"expires\":\"{DateTime.Today.AddDays(30):yyyy-MM-dd}\"}}", key);
            Check("phone: a paired phone saves the key into the encrypted slot; it is never sent back, logged or stored in the clear: " + saved.body,
                saved.code == 200 && host.Agent.HasKey && host.Settings.Agent.KeyHint == "ABCD" && host.Settings.Agent.KeyExpires == DateTime.Today.AddDays(30)
                && !saved.body.Contains("sk-ant") && !File.ReadAllText(AppPaths.File("settings.json")).Contains("sk-ant")
                && !File.ReadAllText(AppPaths.File("hashboard.log")).Contains("sk-ant")
                && host.Notifier.Notes.Any(n => n.Title.Contains("saved from Test phone")));
            host.Agent.ForgetKey();
            host.Agent.BaseUrl = "https://api.anthropic.com";

            // Requests to the HashBoard agent from the phone, and the agent's side through hb.
            var scangoName = host.Projects.Items.FirstOrDefault()?.Name ?? "ScanGo";
            var woke = Call("POST", "/api/agent", $"{{\"action\":\"wake\",\"project\":\"{scangoName}\"}}", key);
            Check("agent: the phone's Wake queues a request for the HashBoard agent (it isn't listening yet, and says so)",
                woke.code == 200 && woke.body.Contains("listening right now") && host.Agent.Requests.Any(r => r.Verb == AgentVerb.Wake && r.Target == scangoName && r.Delivered == null));
            Check("agent: Wake twice in a row is one request", Call("POST", "/api/agent", $"{{\"action\":\"wake\",\"project\":\"{scangoName}\"}}", key).code == 200
                && host.Agent.Requests.Count(r => r.Verb == AgentVerb.Wake && r.Done == null) == 1);
            Check("agent: an unknown request or project is refused", Call("POST", "/api/agent", "{\"action\":\"delete-everything\"}", key).code == 400
                && Call("POST", "/api/agent", "{\"action\":\"wake\",\"project\":\"No such\"}", key).code == 404);
            var hello = host.Handle(new IpcRequest { Args = new[] { "agent", "hello", "--session", "local_00000000-1111-2222-3333-444444444444" } });
            var polled = host.Handle(new IpcRequest { Args = new[] { "agent", "poll" } });
            var again2 = host.Handle(new IpcRequest { Args = new[] { "agent", "poll" } });
            Check("agent: the listener gets each request once, as a HASHBOARD REQUEST line, and HashBoard then counts it as listening",
                hello.Code == 0 && polled.Text.StartsWith("HASHBOARD REQUEST ") && polled.Text.Contains("wake the agent of project") && again2.Text.Length == 0 && host.Agent.Listening);
            var reqId = host.Agent.Requests.Last(r => r.Verb == AgentVerb.Wake).Id;
            var doneR = host.Handle(new IpcRequest { Args = new[] { "agent", "done", reqId[..5], "woke the ScanGo agent" } });
            var st3 = Call("GET", "/api/state", key: key);
            Check("agent: the agent marks it done, and the phone shows that and that the agent is listening",
                doneR.Code == 0 && host.Agent.Requests.First(r => r.Id == reqId).Done != null && st3.body.Contains("woke the ScanGo agent") && st3.body.Contains("\"listening\":true"));
            Check("agent: a fake session id is refused at hello", host.Handle(new IpcRequest { Args = new[] { "agent", "hello", "--session", "local_x; evil" } }).Code == 1);
            var shot = Call("POST", "/api/screen", "{\"screen\":0}", key);
            Check("phone: a paired phone gets a picture of the screen (or the plain locked-screen answer)",
                (shot.code == 200 && shot.body.Contains("data:image/jpeg;base64,")) || (shot.code == 409 && shot.body.Contains("locked")));
            Check("phone: the screen and clicks need a paired phone, and a click needs a spot on the picture",
                Call("POST", "/api/screen", "{}").code == 401 && Call("POST", "/api/click", "{\"x\":0.5,\"y\":0.5}").code == 401
                && Call("POST", "/api/click", "{\"screen\":0}", key).code == 400 && Call("POST", "/api/click", "{\"screen\":0,\"x\":2,\"y\":0.5}", key).code == 400);
            var askAdd = host.Handle(new IpcRequest { Args = new[] { "screen", "ask", "Press Sign in on the test page", "--window", "No such window xyz" } });
            var askId = host.ScreenAsks.Waiting.Last().Id;
            var stAsk = Call("GET", "/api/state", key: key);
            Check("screen ask: an agent puts a click on the phone dashboard, and is told it can't click it itself",
                askAdd.Code == 0 && askAdd.Text.Contains("never click it yourself") && askAdd.Text.Contains("isn't") == false
                && askAdd.Text.Contains("No window with") && stAsk.body.Contains("Press Sign in on the test page") && stAsk.body.Contains("\"asks\":[{"));
            var askShot = Call("POST", "/api/screen", $"{{\"ask\":\"{askId[..12]}\"}}", key);
            Check("screen ask: with its window not open, the phone gets the main screen and is told why",
                (askShot.code == 200 && askShot.body.Contains("No such window xyz")) || askShot.code == 409);
            var dismissed = Call("POST", "/api/ask-dismiss", $"{{\"ask\":\"{askId[..12]}\"}}", key);
            var stAsk2 = Call("GET", "/api/state", key: key);
            var askStatus = host.Handle(new IpcRequest { Args = new[] { "screen", "status", askId[..8] } });
            Check("screen ask: \"Not needed\" takes it off the dashboard and the agent sees it was cancelled",
                dismissed.code == 200 && !stAsk2.body.Contains("Press Sign in on the test page") && askStatus.Text.Contains("cancelled"));
            Check("phone: typing needs a paired phone and something to type (nothing is typed by the check)",
                Call("POST", "/api/type", "{\"text\":\"x\"}").code == 401 && Call("POST", "/api/type", "{\"text\":\"\"}", key).code == 400
                && Call("POST", "/api/type", "{\"text\":\"" + new string('a', 501) + "\"}", key).code == 400);
            host.Settings.Phone.ScreenControl = false;
            Check("phone: with the switch off in Settings, the screen and clicks are refused",
                Call("POST", "/api/screen", "{}", key).code == 403 && Call("POST", "/api/click", "{\"screen\":0,\"x\":0.5,\"y\":0.5}", key).code == 403
                && Call("POST", "/api/type", "{\"text\":\"x\"}", key).code == 403
                && Call("POST", "/api/type", "{\"text\":\"\",\"clear\":true}", key).code == 403
                && Call("POST", "/api/type", "{\"text\":\"\",\"clear\":true}").code == 401);
            host.Settings.Phone.ScreenControl = true;
            Check("phone: the Type box has Clear box and \"Clear the box first\"",
                Call("GET", "/").body is var pg && pg.Contains("id=\"typeWipeNow\"") && pg.Contains("id=\"typeWipe\"") && pg.Contains("clear: true"));
            var st = Call("GET", "/api/state", key: key);
            Check("phone: with the key it sees services, the jiggler and the checklist, and no session titles",
                st.code == 200 && st.body.Contains("torrent page") && st.body.Contains("Approve the Play Store listing") && !st.body.Contains("SENTINEL") && !st.body.Contains("Driver payouts"));
            Check("phone: it shows the projects (state, next step, focus, open items) and still no agent chat titles",
                st.body.Contains("\"projects\":[") && st.body.Contains("Ship 1.4 to the Play Store") && st.body.Contains("\"focus\":true")
                && !st.body.Contains("SENTINEL") && !st.body.Contains("Driver payouts"));
            Check("phone: each checklist item carries its detail (steps split from the note, the reason in a sentence, who added it and when)",
                st.body.Contains("\"steps\":[\"Open the Play Console\",\"Check the screenshots\",\"Press Send for review\"]")
                && st.body.Contains("\"whyLong\":\"Something is waiting for your OK") && st.body.Contains("\"addedBy\":\"an agent in") && st.body.Contains("\"added\":\""));
            Check("phone: no Help me on the phone (it's for when you're at the PC), and the phone can't ask for one",
                !Call("GET", "/").body.Contains("\"Help me\"") && Call("POST", "/api/agent", "{\"action\":\"help\",\"todo\":\"abcd\"}", key).code == 400);
            Check("phone: a service without HTTPS on the tailnet gets no Open button", st.body.Contains("\"port\":0") && !st.body.Contains("\"port\":8"));
            var tp = host.Services.Find("torrent page")!;
            var tpCopy = System.Text.Json.JsonSerializer.Deserialize<ServiceDef>(System.Text.Json.JsonSerializer.Serialize(tp.Def))!;
            tpCopy.HealthUrl = "http://127.0.0.1:8788/"; tpCopy.TailnetHttps = true;
            host.Services.Save(tpCopy);
            var st2 = Call("GET", "/api/state", key: key);
            Check("phone: a service with HTTPS on the tailnet tells the phone its port (for its Open button)", st2.body.Contains("\"port\":8788"));
            tpCopy.TailnetHttps = false; tpCopy.HealthUrl = ""; host.Services.Save(tpCopy);
            var started = Call("POST", "/api/service", "{\"name\":\"torrent page\",\"action\":\"start\"}", key); Pump(Task.Delay(800));
            Check("phone: Start starts a service", started.code == 200 && host.Services.Find("torrent page")!.State == ServiceState.Running);
            // Running now: a service's progress page on this PC (a fake one here) shows on the phone while it runs.
            var fakeProg = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); fakeProg.Start();
            int progPort = ((System.Net.IPEndPoint)fakeProg.LocalEndpoint).Port;
            const string progJson = "{\"tasks\":[{\"name\":\"Big Buck Bunny (2008)\",\"done\":0.42,\"detail\":\"1.20 of 2.86 GB, 3.1 MB/s, about 9 min left\",\"state\":\"running\"},"
                + "{\"name\":\"Broken one\",\"detail\":\"no peers\",\"state\":\"failed\"}]}";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    System.Net.Sockets.TcpClient c;
                    try { c = await fakeProg.AcceptTcpClientAsync(); } catch { return; }
                    using (c)
                    {
                        var s = c.GetStream(); var buf = new byte[4096]; await s.ReadAsync(buf);
                        var b = System.Text.Encoding.UTF8.GetBytes(progJson);
                        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n"));
                        await s.WriteAsync(b);
                    }
                }
            });
            var farProg = host.Handle(new IpcRequest { Args = new[] { "service", "set", "torrent page", "--progress", "http://example.com/progress" } });
            var setProg = host.HandleAsync(new IpcRequest { Args = new[] { "service", "set", "torrent page", "--progress", $"http://127.0.0.1:{progPort}/api/progress" } }); Pump(setProg);
            host.Tasks.Poll();
            for (int i = 0; i < 30 && !host.Tasks.Current(DateTime.Now).Any(t => t.Name.StartsWith("Big Buck")); i++) Pump(Task.Delay(100));
            var stTasks = Call("GET", "/api/state", key: key);
            var tasksText = host.Handle(new IpcRequest { Args = new[] { "tasks" } }).Text;
            Check("running now: a running service's progress page on this PC shows on the phone (how far, what's left, a failed one); one elsewhere is refused: " + tasksText,
                farProg.Code == 1 && setProg.Result.Code == 0
                && stTasks.body.Contains("\"source\":\"torrent page\",\"name\":\"Big Buck Bunny (2008)\",\"pct\":42,\"detail\":\"1.20 of 2.86 GB, 3.1 MB/s, about 9 min left\",\"running\":true")
                && stTasks.body.Contains("\"name\":\"Broken one\",\"pct\":null,\"detail\":\"no peers\",\"running\":false,\"failed\":true")
                && Call("GET", "/").body.Contains("RUNNING NOW") && tasksText.Contains("running   torrent page: Big Buck Bunny (2008)  42%"));
            Check("phone: stopping a service with a caution note needs the phone's confirmation",
                Call("POST", "/api/service", "{\"name\":\"jellyfin\",\"action\":\"stop\"}", key).code == 409 && ServiceRules.IsUp(host.Services.Find("jellyfin")!.State));
            var stopped = Call("POST", "/api/service", "{\"name\":\"torrent page\",\"action\":\"stop\",\"confirmed\":true}", key);
            Check("phone: Stop stops it", stopped.code == 200 && host.Services.Find("torrent page")!.State == ServiceState.Stopped);
            host.Tasks.Poll(); fakeProg.Stop();
            Check("running now: a stopped service's tasks go away", !host.Tasks.Current(DateTime.Now).Any(t => t.Source == "torrent page"));
            var until = DateTime.Now.AddHours(3).ToString("HH:mm");
            var jig = Call("POST", "/api/jiggle", $"{{\"action\":\"start\",\"until\":\"{until}\"}}", key);
            Check("phone: the jiggler can be started until a time", jig.code == 200 && host.Jiggle.Snapshot().Running && host.Jiggle.Snapshot().StopAt.ToString("HH:mm") == until);
            host.Guard.Check();
            Check("busy guard: stands aside while the jiggler runs, holding Windows' keep-awake request under it (screen on) and leaving the jiggler as it is: " + host.Guard.Describe(),
                host.Guard.StandingBy && host.Guard.Hold == AwakeHold.Screen && host.Jiggle.Snapshot().StopAt.ToString("HH:mm") == until);
            var later = DateTime.Now.AddHours(5).ToString("HH:mm");
            int nudges = host.Jiggle.Snapshot().WiggleCount;
            Call("POST", "/api/jiggle", $"{{\"action\":\"start\",\"until\":\"{later}\"}}", key);
            Check("phone: a running jiggler's end time moves without restarting it",
                host.Jiggle.Snapshot().StopAt.ToString("HH:mm") == later && host.Jiggle.Snapshot().WiggleCount == nudges);
            Call("POST", "/api/jiggle", "{\"action\":\"stop\"}", key);
            Check("phone: ...and stops", !host.Jiggle.Snapshot().Running);
            Check("busy guard: looks again as soon as the jiggler stops", !host.Guard.StandingBy);
            host.Phone.Remove(host.Phone.Book.Phones.First(p => p.Name == "Test phone"));
            Check("phone: a removed phone's key stops working at once", Call("GET", "/api/state", key: key).code == 401);

            // Two devices pairing each other: two codes waiting at once.
            var c1 = host.Phone.Pairing.NewCode(DateTime.Now, TimeSpan.FromHours(2));
            var c2 = host.Phone.Pairing.NewCode(DateTime.Now, TimeSpan.FromHours(2));
            var p2 = Call("POST", "/api/pair", System.Text.Json.JsonSerializer.Serialize(new { code = c2, name = "iPad" }));
            var p1 = Call("POST", "/api/pair", System.Text.Json.JsonSerializer.Serialize(new { code = c1, name = "Samsung" }));
            Check("phone: two waiting codes pair two devices, one each", p1.code == 200 && p2.code == 200
                && host.Phone.Book.Phones.Count(p => p.Name is "iPad" or "Samsung") == 2 && host.Phone.Pairing.Waiting(DateTime.Now) == 0);
            foreach (var p in host.Phone.Book.Phones.Where(p => p.Name is "iPad" or "Samsung").ToList()) host.Phone.Remove(p);
            var pngPath = Path.Combine(dir, "24-pair-code.png");
            QrImage.SavePng(QrCode.Encode($"https://example-pc.tail0000.ts.net:{port}/pair#ABCDEFGHJK"), "HashBoard pairing code 1 of 2\nWorks once, until 20:00", pngPath);
            Check("phone: a pairing code is saved as a labelled picture", File.Exists(pngPath) && new FileInfo(pngPath).Length > 2000);
            var refused = host.HandleAsync(new IpcRequest { Args = new[] { "phone", "pair", "--count", "2" } }); Pump(refused);
            Check("hb phone pair needs the owner's approval", refused.Result.Code == 1 && refused.Result.Text.Contains("owner-approved") && host.Phone.Pairing.Waiting(DateTime.Now) == 0);

            host.Phone.Pairing.NewCode(DateTime.Now);
            w.Navigate("settings"); Pump(Task.Delay(300));
            var sp = w.Page<SettingsPage>("settings");
            sp.PairQr.Source = QrImage.Render(QrCode.Encode($"https://example-pc.tail0000.ts.net:{port}/pair#ABCDEFGHJK"));
            sp.PairPanel.Visibility = Visibility.Visible;
            sp.PairText.Text = "Scan this with the phone's camera (Tailscale must be on there). The code works once, for 10 minutes.";
            sp.PairText.Visibility = Visibility.Visible;
            sp.UpdateLayout();
            var scroller = Descendants<ScrollViewer>(sp).First();
            var top = sp.PhoneSwitch.TransformToAncestor((Visual)scroller.Content).Transform(new Point(0, 0)).Y;
            scroller.ScrollToVerticalOffset(top - 150); Pump(Task.Delay(300));
            Shot("23-settings-phone");
            host.Phone.Pairing.Cancel();
            host.Phone.Stop();
        }

        try { CheckVoice(); }
        catch (Exception ex) { Check("the voice screen check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckVoice()
        {
            var voice = host.Voice;
            var vcfg = host.Settings.Voice;
            // No microphone and no network: recorded audio is played through the same path, and a pretend service answers.
            short[] Sound(params (double Seconds, double Amp)[] parts)
            {
                var r = new Random(5);
                var all = new List<short>();
                foreach (var (sec, amp) in parts)
                    for (int i = 0; i < (int)(sec * 16000); i++)
                        all.Add((short)Math.Clamp(amp * Math.Sin(2 * Math.PI * 220 * i / 16000.0) + r.Next(-50, 51), -32768, 32767));
                return all.ToArray();
            }
            var speech = Sound((2, 0), (14, 12000), (1, 0), (5, 12000), (1, 0));
            var sent = new List<int>();
            voice.FakeService = (wav, ct) =>
            {
                sent.Add(wav.Length);
                return Task.FromResult(new TranscribeResult(sent.Count % 2 == 1 ? "First part of the reply about the payout screen." : "And the second part, after a pause.", false, 1));
            };
            var np = w.Page<NotesPage>("notes");
            w.Navigate("notes"); Pump(Task.Delay(200));
            Check("voice: with no key it says what is missing and records nothing", voice.NotReady != null && !voice.StartRecording(null) && !voice.Recording);

            vcfg.ServiceUrl = "https://transcribe.example.test";
            vcfg.Enabled = true;
            voice.ApplyHotkey();
            const string fakeKey = "sk-snap-fake-key-0000-1234";
            voice.SaveKey(fakeKey);
            var keyFile = AppPaths.File("voice-key.dat");
            Check("voice: the key is kept encrypted (never readable in the file) and only its last 4 characters are shown",
                File.Exists(keyFile) && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(keyFile)).Contains("sk-snap") && vcfg.KeyHint == "1234"
                && !File.ReadAllText(AppPaths.File("settings.json")).Contains("sk-snap"));
            Check("voice: saving the key adds a dates-only reminder on the Keys screen", host.Scheduler.Keys.Any(k => k.Name == "Voice notes (transcription)"));
            var vs = host.Handle(new IpcRequest { Args = new[] { "voice", "status" } }).Text;
            Check("hb voice status says a key is saved but never shows it", vs.Contains("...1234") && !vs.Contains("sk-snap") && vs.Contains("F9"));
            Check("hb voice can't start the microphone", host.Handle(new IpcRequest { Args = new[] { "voice", "start" } }).Code == 1 && !voice.Recording);

            var reply = new UserNote { Title = "Reply to the ScanGo agent", Body = "Point 2: agreed, ship it." };
            host.Notes.Save(reply);
            np.ShowNote(reply.Id); Pump(Task.Delay(200));
            Pump(voice.FeedForTest(speech, null));
            var after = host.Notes.Load(reply.Id);
            Check("voice: the recording went as two parts and both texts landed in the open note as one new paragraph",
                sent.Count == 2 && after?.Body == "Point 2: agreed, ship it.\r\n\r\nFirst part of the reply about the payout screen. And the second part, after a pause."
                && np.BodyBox.Text == after.Body);
            Check("voice: no audio was written to disk anywhere in the data folder",
                !Directory.EnumerateFiles(AppPaths.DataDir, "*", SearchOption.AllDirectories).Any(f =>
                    Path.GetExtension(f).ToLowerInvariant() is ".wav" or ".pcm" or ".raw" or ".mp3" or ".webm"
                    || StartsWithRiff(f)));
            static bool StartsWithRiff(string f)
            {
                try
                {
                    using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var b = new byte[4];
                    return fs.Read(b, 0, 4) == 4 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F';
                }
                catch (IOException) { return false; }
            }
            Shot("25-notes-voice");

            // Copying the reply out means it is finished: the next recording starts a new note.
            string? clipBefore = null; try { if (Clipboard.ContainsText()) clipBefore = Clipboard.GetText(); } catch { }
            Click(Descendants<Button>(np).FirstOrDefault(b => b.IsVisible && b.Content as string == "Copy")); Pump(Task.Delay(200));
            Check("voice: after Copy, the open note is no longer where the next recording goes", np.VoiceNoteId == null);
            sent.Clear();
            Pump(voice.FeedForTest(speech, null));
            var fresh = host.Notes.LoadAll().FirstOrDefault(n => n.Source == "voice" && n.Id != reply.Id);
            Check("voice: ...it starts a new voice note for the focus project and opens it",
                fresh != null && fresh.ProjectId == host.Projects.Focus?.Id && fresh.ProjectId != null && np.VoiceNoteId == fresh.Id && fresh.Body.StartsWith("First part"));

            Click(Descendants<Button>(np).FirstOrDefault(b => b.IsVisible && b.Content as string == "Copy")); Pump(Task.Delay(200));
            try { if (clipBefore != null) Clipboard.SetText(clipBefore); else Clipboard.Clear(); } catch { }
            int notesBefore = host.Notes.LoadAll().Count;
            sent.Clear();
            Pump(voice.FeedForTest(Sound((20, 0)), null));
            Check("voice: a recording with nothing said sends nothing and leaves no empty note behind",
                sent.Count == 0 && host.Notes.LoadAll().Count == notesBefore && voice.LastInfo?.Contains("Nothing was heard") == true);

            // The service turns the key down: the part waits in memory; a new key sends it.
            voice.FakeService = (wav, ct) => throw new TranscribeException("The service turned the key down. It may have been revoked: paste a new one on the Notes page.", 401, false);
            np.ShowNote(reply.Id); Pump(Task.Delay(200));
            Pump(voice.FeedForTest(Sound((1, 0), (3, 12000), (1, 0)), null));
            Pump(Task.Delay(300));
            Check("voice: a turned-down key holds the part in memory and says so", voice.Held && voice.WaitingParts == 1 && vcfg.KeyRejected && np.VoiceProblemPanel.IsVisible);
            Shot("26-notes-voice-waiting");
            voice.FakeService = (wav, ct) => Task.FromResult(new TranscribeResult("Sent after the new key.", false, 1));
            voice.SaveKey(fakeKey);
            Pump(Task.Delay(800));
            Check("voice: saving a new key sends the waiting part", !voice.Held && voice.WaitingParts == 0 && host.Notes.Load(reply.Id)!.Body.EndsWith("Sent after the new key."));

            Click(np.VoiceSetupBtn); Pump(Task.Delay(300));
            Check("voice: the settings show the service and never the key", np.VoiceSetup.IsVisible && np.VoiceUrlBox.Text == vcfg.ServiceUrl && np.VoiceKeyBox.Password.Length == 0);
            Shot("27-voice-settings");
            Click(np.VoiceSetupBtn);

            Pill.Show(voice); Pump(Task.Delay(300));
            if (Pill.Window?.Content is FrameworkElement pill) ShotOf(pill, "28-voice-pill");
            Pill.Close();
            voice.FakeService = null;
        }

        try { CheckAgent(); }
        catch (Exception ex) { Check("the agent screen check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckAgent()
        {
            var agent = host.Agent;
            var acfg = host.Settings.Agent;
            Check("agent: with no key it says so and makes no call", agent.NotReady != null && !agent.HasKey);
            const string fakeKey = "sk-ant-snap-fake-key-000000000000-WXYZ";
            agent.SaveKey(fakeKey, DateTime.Today.AddDays(30));
            Check("agent: the key is kept encrypted, only its last 4 show, and its expiry goes on the Keys screen (dates only)",
                agent.HasKey && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(AppPaths.File("agent-key.dat"))).Contains("sk-ant")
                && acfg.KeyHint == "WXYZ" && !File.ReadAllText(AppPaths.File("settings.json")).Contains("sk-ant")
                && host.Scheduler.Keys.FirstOrDefault(k => k.Name == AgentService.KeyName) is { RotateEveryDays: 30 });
            Check("agent: switched off, it still makes no call", agent.NotReady?.Contains("switched off") == true);
            acfg.Enabled = true; acfg.MonthlyCapUsd = 0.01m;
            int calls = 0;
            agent.FakeCall = (sys, user, ct) => { calls++; return Task.FromResult(new ClaudeReply("Nothing new on ScanGo.", "end_turn", "claude-haiku-5-5", 900, 40)); };
            var ask = agent.AskAsync("Summarise.", "ScanGo: no changes.", CancellationToken.None); Pump(ask);
            Check("agent: a call within the cap is made and its cost recorded",
                ask.Result.Text == "Nothing new on ScanGo." && calls == 1 && agent.Ledger.This(DateTime.Now).Calls >= 1 && agent.Ledger.This(DateTime.Now).Usd > 0);
            acfg.MonthlyCapUsd = 0.0005m;
            var capped = agent.AskAsync("Summarise.", "x", CancellationToken.None); Pump(capped.ContinueWith(_ => { }));
            Check("agent: a call that could go over the monthly cap is not sent", capped.IsFaulted && capped.Exception!.InnerException!.Message.Contains("cap") && calls == 1);
            acfg.MonthlyCapUsd = 5m;
            agent.FakeCall = (sys, user, ct) => throw new ClaudeException("Claude turned the key down.", 401, false);
            var rejected = agent.AskAsync("s", "u", CancellationToken.None); Pump(rejected.ContinueWith(_ => { }));
            Check("agent: a turned-down key stops the agent and says so", rejected.IsFaulted && acfg.KeyRejected && agent.NotReady!.Contains("turned the saved key down")
                && host.Notifier.Notes.Any(n => n.Title.Contains("stopped working")));
            agent.SaveKey(fakeKey, null);
            // One key for everything: programs and modules ask through HashBoard (hb ai / kit 1.5) and never hold the key.
            agent.FakeCall = (sys, user, ct) => Task.FromResult(new ClaudeReply("Answer for " + user, "end_turn", "claude-haiku-5-5", 100, 10));
            var aiSt = host.HandleAsync(new IpcRequest { Args = new[] { "ai", "status", "--json" } }); Pump(aiSt);
            var aiAsk = host.HandleAsync(new IpcRequest { Args = new[] { "ai", "ask", "--who", "Archivist!", "--json" }, Input = "which film?" }); Pump(aiAsk);
            var aiNone = host.HandleAsync(new IpcRequest { Args = new[] { "ai", "ask", "--who", "x" } }); Pump(aiNone);
            Check("ai: hb ai status says it is ready, with the model and cap, and never shows the key",
                aiSt.Result.Code == 0 && aiSt.Result.Text.Contains("\"ready\":true") && aiSt.Result.Text.Contains("claude-haiku-5-5") && aiSt.Result.Text.Contains("\"hasKey\":true") && !aiSt.Result.Text.Contains("sk-ant"));
            Check("ai: hb ai ask answers the piped question and counts it under a cleaned module name",
                aiAsk.Result.Code == 0 && aiAsk.Result.Text.Contains("Answer for which film?") && agent.Ledger.This(DateTime.Now).ByWho.ContainsKey("archivist")
                && agent.UsedByLine(DateTime.Now).Contains("archivist") && !aiAsk.Result.Text.Contains("sk-ant"));
            Check("ai: a question with nothing piped in is refused", aiNone.Result.Code == 1);
            Check("ai: a module name is cleaned before it is kept (letters, digits, dashes)",
                KitHost.CleanWho("Archivist!") == "archivist" && KitHost.CleanWho("My Module_1.x") == "my-module-1-x" && KitHost.CleanWho("  ") == "unknown" && KitHost.CleanWho(new string('a', 80)).Length == 31);
            var kitReply = KitHost.AiAsk(host, "sample", "s", "kit question", 0, CancellationToken.None); Pump(kitReply);
            Check("ai: a module's call (kit 1.5) is answered, and when Claude can't be used it gets a reason, not an exception",
                kitReply.Result.Ok && kitReply.Result.Text.Contains("kit question") && KitHost.AiStatus(host).Ready);
            agent.FakeCall = (sys, user, ct) => throw new ClaudeException("Claude is overloaded right now.", 529, true);
            var kitFail = KitHost.AiAsk(host, "sample", "s", "q", 0, CancellationToken.None); Pump(kitFail);
            Check("ai: a failed call comes back as Ok=false with the reason", !kitFail.Result.Ok && kitFail.Result.Why.Contains("overloaded") && kitFail.Result.Later);
            var keyFile = AppPaths.File("ai-test-key.txt");
            File.WriteAllText(keyFile, "sk-ant-import-fake-key-0000000000000-ABCD\r\n");
            var noOk = host.HandleAsync(new IpcRequest { Args = new[] { "ai", "key", "--from-file", keyFile } }); Pump(noOk);
            var yesOk = host.HandleAsync(new IpcRequest { Args = new[] { "ai", "key", "--from-file", keyFile, "--expires", "2027-03-31", "--owner-approved" } }); Pump(yesOk);
            Check("ai: saving a key from a file needs the owner's approval; the reply and settings never carry the key",
                noOk.Result.Code == 1 && yesOk.Result.Code == 0 && !yesOk.Result.Text.Contains("sk-ant") && acfg.KeyHint == "ABCD" && acfg.KeyExpires == new DateTime(2027, 3, 31)
                && !File.ReadAllText(AppPaths.File("settings.json")).Contains("sk-ant") && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(AppPaths.File("agent-key.dat"))).Contains("sk-ant"));
            File.WriteAllText(keyFile, "this is a sentence and not a key at all");
            var bad = host.HandleAsync(new IpcRequest { Args = new[] { "ai", "key", "--from-file", keyFile, "--owner-approved" } }); Pump(bad);
            Check("ai: a file that holds more than a key is not taken", bad.Result.Code == 1 && acfg.KeyHint == "ABCD");
            File.Delete(keyFile);
            host.Scheduler.Keys.Add(new KeyRecord { Name = "Built-in agent (Claude API)", Provider = "Anthropic", UsedIn = "HashBoard built-in agent" });
            agent.SaveKey(fakeKey, null);
            Check("ai: the Keys screen has one Anthropic entry (an old per-agent entry is renamed in place, not duplicated)",
                host.Scheduler.Keys.Count(k => k.Name == AgentService.KeyName) == 1 && host.Scheduler.Keys.All(k => k.Name != "Built-in agent (Claude API)")
                && host.Handle(new IpcRequest { Args = new[] { "help" } }).Text.Contains("hb ai ask"));
            agent.FakeCall = null;
            w.Navigate("settings"); Pump(Task.Delay(300));
            var sp = w.Page<SettingsPage>("settings");
            var scr = Descendants<ScrollViewer>(sp).First();
            scr.ScrollToVerticalOffset(sp.AgentCard.TransformToAncestor((Visual)scr.Content).Transform(new Point(0, 0)).Y - 60); Pump(Task.Delay(300));
            Shot("32-settings-agent");
        }

        try { CheckModules(); }
        catch (Exception ex) { Check("the module check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckModules()
        {
            // The module kit, with the sample module that exists only in this check (real modules are separate builds).
            host.Services.Save(new ServiceDef { Name = "sample-hub", Group = "Media", Command = "ping -n 120 127.0.0.1" });
            host.Modules.Start();
            w.ApplyTools(); Pump(Task.Delay(200));
            Check("modules: a service of a module that was already set up brings the module in by itself, and belongs to it",
                host.Modules.IsAdded("sample") && host.Services.Find("sample-hub")?.Def.Module == "sample" && w.ModuleNavShown("sample"));
            var ping = host.Handle(new IpcRequest { Args = new[] { "sample", "ping" } });
            Check("modules: hb <module id> ... reaches the module: " + ping.Text, ping.Code == 0 && ping.Text.StartsWith("pong"));
            Check("modules: hb help lists the installed modules' commands", host.Handle(new IpcRequest { Args = new[] { "help" } }).Text.Contains("hb sample ping"));
            host.Services.StartService(host.Services.Find("sample-hub")!); Pump(Task.Delay(1500));
            var removing = host.Modules.Remove("sample"); Pump(removing);
            Check("modules: removing it stops its service and puts it away; its page leaves the sidebar",
                removing.Result == null && !host.Modules.IsAdded("sample") && host.Services.Find("sample-hub") == null && !w.ModuleNavShown("sample")
                && File.Exists(AppPaths.File(Path.Combine("modules", "sample-services.json"))));
            Check("modules: hb <module id> says so when the module isn't added", host.Handle(new IpcRequest { Args = new[] { "sample", "ping" } }).Code == 1);
            host.Modules.Start();
            Check("modules: a module removed on purpose stays removed after a restart", !host.Modules.IsAdded("sample"));
            Check("modules: adding it again brings the service back as it was (stopped) and the page with it",
                host.Modules.Add("sample") == null && host.Services.Find("sample-hub") is { Def.Module: "sample", State: ServiceState.Stopped } && w.ModuleNavShown("sample"));
            var removing2 = host.Modules.Remove("sample"); Pump(removing2);
            File.Delete(AppPaths.File(Path.Combine("modules", "sample-services.json")));
            Check("modules: a fresh install: adding a module sets up its own services (stopped) when they aren't there yet",
                removing2.Result == null && host.Services.Find("sample-hub") == null && host.Modules.Add("sample") == null
                && host.Services.Find("sample-hub") is { Def.Module: "sample", State: ServiceState.Stopped });
            var guardWas = host.Settings.Jiggler.BusyGuard;
            host.Settings.Jiggler.BusyGuard = true;
            SampleModule.Working = true; host.Guard.Check();
            Check("modules: a module's own sign of work reaches the busy guard, and a browser job keeps the screen on: " + host.Guard.Reason,
                host.Guard.Hold == AwakeHold.Screen && host.Guard.Reason.Contains("sample module"));
            SampleModule.Working = false;
            host.Settings.Jiggler.BusyGuard = guardWas;
            var mods = Path.Combine(AppPaths.DataDir, "modules-test");
            Directory.CreateDirectory(Path.Combine(mods, "x.pending")); File.WriteAllText(Path.Combine(mods, "x.pending", "new.dll.txt"), "new");
            Directory.CreateDirectory(Path.Combine(mods, "x")); File.WriteAllText(Path.Combine(mods, "x", "old.dll.txt"), "old");
            ModuleLoader.ApplyPending(mods);
            Check("modules: a new build dropped in as <id>.pending replaces the old one at the next start",
                File.Exists(Path.Combine(mods, "x", "new.dll.txt")) && !File.Exists(Path.Combine(mods, "x", "old.dll.txt")) && !Directory.Exists(Path.Combine(mods, "x.pending")));
            w.Navigate("settings"); Pump(Task.Delay(300));
            var setp = w.Page<SettingsPage>("settings");
            var scr = Descendants<ScrollViewer>(setp).First();
            scr.ScrollToVerticalOffset(setp.ModulesCard.TransformToAncestor((Visual)scr.Content).Transform(new Point(0, 0)).Y - 100); Pump(Task.Delay(300));
            Shot("29-settings-modules");
        }

        // Each installed module's own checks (a module build's check script passes --modules with its folder).
        foreach (var m in ModuleLoader.Loaded)
        {
            if (m is not IModuleScreenCheck mc) continue;
            try
            {
                mc.ScreenCheck(new ModuleCheck
                {
                    Window = w, Check = Check, Pump = Pump, Shot = Shot, ShotOf = ShotOf,
                    Hb = args => { var r = host.HandleAsync(new IpcRequest { Args = args }); Pump(r); return (r.Result.Code, r.Result.Text); },
                    Navigate = w.Navigate, Page = key => w.PageOrNull(key), NavShown = w.ModuleNavShown, IsAdded = host.Modules.IsAdded,
                    AddModule = id => { var why = host.Modules.Add(id); w.ApplyTools(); return why; },
                    ReloadModules = () => { host.Modules.Start(); w.ApplyTools(); },
                    OpenSetupPretend = g =>
                    {
                        var sw = new SetupWindow(g) { Pretend = true, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowActivated = false, ShowInTaskbar = false, Height = 1500 };
                        sw.Show(); sw.ShowAll();
                        return sw;
                    },
                });
            }
            catch (Exception ex) { Check($"the {m.Info.Name} module's screen check stopped with an error: {ex.GetType().Name}: {ex.Message}", false); }
        }

        // The module store: a source folder made here with a throwaway key; installs go to a test modules folder.
        try { CheckStore(); }
        catch (Exception ex) { Check("the module store check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckStore()
        {
            var store = host.Store;
            store.ModulesRoot = Path.Combine(AppPaths.DataDir, "store-modules");
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            using var otherKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var source = Path.Combine(AppPaths.DataDir, "store-source");
            var build = Directory.CreateDirectory(Path.Combine(AppPaths.DataDir, "store-build")).FullName;
            void Build(string version, string kit = "1.0")
            {
                File.WriteAllText(Path.Combine(build, "module.json"),
                    $$"""{"id":"demo","name":"Demo tools","version":"{{version}}","kit":"{{kit}}","publisher":"HashBoard","description":"A module that exists only in the screen check.","glyph":"","adds":["a sidebar page","hb demo ..."],"changes":["Version {{version}}"]}""");
                File.WriteAllText(Path.Combine(build, "HashBoard.Demo.dll"), "stands in for the module's dll " + version);
                ModuleSourceRules.Publish(source, build, key, "Screen-check modules", "HashBoard", DateTime.Now);
            }
            Build("0.2.0");

            w.Navigate("modules"); Pump(Task.Delay(200));
            var mp = w.Page<ModulesPage>("modules");
            mp.ShowTab("sources");
            var preview = mp.PreviewSource(source); Pump(preview);
            var fp = ModuleSourceRules.Fingerprint(ModuleSourceRules.PublicKey(key));
            Check("module store: a source is read first and its key's fingerprint shown before it is trusted",
                mp.PreviewCard.Visibility == Visibility.Visible && mp.PreviewKey.Text == fp && store.Sources.Count == 0);
            Shot("37-modules-add-source");
            mp.TrustPreview(); Pump(Task.Delay(200));
            Check("module store: trusting it pins that key", store.Sources.Count == 1 && store.Sources[0].Key == ModuleSourceRules.PublicKey(key));
            mp.ShowTab("browse"); Pump(Task.Delay(200));
            var offer = store.FindOffer("demo");
            Check("module store: Browse lists what the source offers, ready to install", offer is { Module.Version: "0.2.0" } && mp.BrowseList.Children.Count == 1);
            Shot("38-modules-browse");

            // An older copy is installed already: the new one goes in beside it for the next start, and the old one is kept for Roll back.
            var current = Directory.CreateDirectory(Path.Combine(store.ModulesRoot, "demo")).FullName;
            File.WriteAllText(Path.Combine(current, "module.json"), """{"id":"demo","name":"Demo tools","version":"0.1.0","kit":"1.0"}""");
            var install = store.InstallAsync(offer!); Pump(install);
            Check("module store: installing checks the package against the signed list and puts it in place for the next start" + (install.Result != null ? ": " + install.Result : ""),
                install.Result == null && File.Exists(Path.Combine(store.ModulesRoot, "demo.pending", "HashBoard.Demo.dll"))
                && store.Pending.Contains("demo") && store.CanRollBack("demo") && ModuleStore.PreviousVersion("demo") == "0.1.0");
            mp.Rebuild(); Pump(Task.Delay(100));
            Check("module store: a banner offers the restart that finishes it", mp.RestartBanner.Visibility == Visibility.Visible && mp.RestartTitle.Text.Contains("Demo tools"));
            mp.RestartBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check("module store: the restart button restarts HashBoard (here it only records the press)", store.RestartPressed);

            var roll = store.RollBack("demo");
            Check("module store: Roll back puts the kept version in place for the next start, and keeps the newer one",
                roll == null && ModuleLoader.ReadManifest(Path.Combine(store.ModulesRoot, "demo.pending"))?.Version == "0.1.0");

            // A package changed on the server after the list was signed is refused.
            var zip = Path.Combine(source, "packages", "demo-0.2.0.zip");
            var good = File.ReadAllBytes(zip);
            var bad = (byte[])good.Clone(); bad[^5] ^= 0x5A; File.WriteAllBytes(zip, bad);
            var tampered = store.InstallAsync(offer!); Pump(tampered);
            Check("module store: a package that isn't what the signed list describes is refused: " + tampered.Result, tampered.Result?.Contains("isn't what the source's signed list describes") == true);
            File.WriteAllBytes(zip, good);

            // A list re-signed with another key is not believed.
            var idxPath = Path.Combine(source, ModuleSourceRules.IndexName);
            var goodIdx = File.ReadAllBytes(idxPath); var goodSig = File.ReadAllText(Path.Combine(source, ModuleSourceRules.SignatureName));
            var forged = ModuleSourceRules.Parse(goodIdx); forged.Key = ModuleSourceRules.PublicKey(otherKey);
            ModuleSourceRules.WriteSigned(source, forged, otherKey);
            var check = store.CheckAsync(announce: false); Pump(check);
            Check("module store: a list signed with a different key than the trusted one is not believed: " + store.Sources[0].LastError, store.Sources[0].LastError.Contains("different key"));
            File.WriteAllBytes(idxPath, goodIdx); File.WriteAllText(Path.Combine(source, ModuleSourceRules.SignatureName), goodSig);

            Build("0.3.0", kit: "9.0");
            var check2 = store.CheckAsync(announce: false); Pump(check2);
            var future = store.InstallAsync(store.FindOffer("demo")!); Pump(future);
            Check("module store: a module needing a newer kit than this HashBoard has is refused, saying why", future.Result?.Contains("needs module kit 9.0") == true);

            var cliList = host.HandleAsync(new IpcRequest { Args = new[] { "module", "list" } }); Pump(cliList);
            var cliInstall = host.HandleAsync(new IpcRequest { Args = new[] { "module", "install", "demo" } }); Pump(cliInstall);
            var cliSource = host.HandleAsync(new IpcRequest { Args = new[] { "module", "source", "add", source } }); Pump(cliSource);
            Check("module store: agents can list modules, but installing is the owner's and trusting a source needs his OK",
                cliList.Result.Code == 0 && cliList.Result.Text.Contains("sample") && cliInstall.Result.Code == 1 && cliInstall.Result.Text.Contains("owner's")
                && cliSource.Result.Code == 1 && cliSource.Result.Text.Contains("--owner-approved"));

            // Removing a module: its services stop and are put away, and its files go at the next start.
            if (!host.Modules.IsAdded("sample")) host.Modules.Add("sample");
            var remove = store.UninstallAsync("sample", deleteData: false); Pump(remove);
            Check("module store: removing a module takes it off the sidebar now and marks its files to go at the next start",
                remove.Result == null && !host.Modules.IsAdded("sample") && File.Exists(Path.Combine(store.ModulesRoot, "sample.remove")));
            Directory.CreateDirectory(Path.Combine(store.ModulesRoot, "sample"));
            ModuleLoader.ApplyPending(store.ModulesRoot);
            Check("module store: at the next start the removed module's files go, and the waiting install goes in",
                !Directory.Exists(Path.Combine(store.ModulesRoot, "sample")) && !File.Exists(Path.Combine(store.ModulesRoot, "sample.remove"))
                && ModuleLoader.ReadManifest(Path.Combine(store.ModulesRoot, "demo"))?.Version == "0.1.0");

            var setupList = host.HandleAsync(new IpcRequest { Args = new[] { "setup", "list" } }); Pump(setupList);
            Check("setup: hb setup list shows every guide (media is HashBoard's own)", setupList.Result.Code == 0 && setupList.Result.Text.Contains("media"));
            mp.ShowTab("installed"); Pump(Task.Delay(200));
            Shot("39-modules-installed");
        }

        // Media server setup: a made-up report for the picture (this PC's real setup is only read by hb media status, below).
        try { CheckMedia(); }
        catch (Exception ex) { Check("the media setup check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckMedia()
        {
            var fakeRules = MediaSetup.ParseNetsh("Rule Name: Jellyfin (8096 LAN+Tailscale)\nEnabled: Yes\nDirection: In\nProfiles: Domain,Private,Public\nRemoteIP: LocalSubnet,100.64.0.0/10\nProtocol: TCP\nLocalPort: 8096\nAction: Allow\n"
                + "Rule Name: HashBoard: Jellyfin (home network)\nEnabled: Yes\nDirection: In\nProfiles: Private\nRemoteIP: LocalSubnet\nProtocol: TCP\nLocalPort: 8096\nAction: Allow\n");
            var fake = new MediaReport
            {
                JellyfinExe = @"D:\Jellyfin\server\jellyfin\jellyfin.exe", ServiceName = "jellyfin", ServiceAutoStart = true, ServiceRunning = true,
                Answer = new JellyfinInfo("Home Media", "10.11.11", true), OldStartups = { "task:JellyfinServer" }, HashBoardAtSignIn = true,
                Networks = { new NetProfile("Home Wi-Fi", "Wi-Fi", 12, "Private"), new NetProfile("Tailscale", "Tailscale", 20, "Private") },
                Rules = fakeRules, Tailscale = new TailscaleState(true, true, "my-pc.tail1234.ts.net", "100.101.102.103", ""), LanAddresses = { "192.168.1.50" },
            };
            var mg = new MediaGuide(host);
            mg.Use(fake);
            var mw = new SetupWindow(mg) { Pretend = true, WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowActivated = false, ShowInTaskbar = false, Height = 1500 };
            mw.Show();
            mw.ShowAll(); Pump(Task.Delay(300));
            var steps = mw.Steps;
            Check("media setup: the window lists the admin steps (old rule out, three rules in, old task out) and shows the commands behind them",
                steps.Count == 5 && mw.AdminBtn.IsEnabled && mw.ScriptBox.Text.Contains("New-NetFirewallRule -DisplayName 'HashBoard: Jellyfin (tailnet)'"));
            Check("media setup: a row per check, and the anywhere address as a QR code for the phone",
                mw.ChecksPanel.Children.Count == MediaSetup.Rows(fake).Count && mw.ExtraCard.Visibility == Visibility.Visible && mg.QrCaption.Contains("anywhere"));
            ShotOf(mw.Root, "33-media-setup");
            mw.Close();
            var status = host.HandleAsync(new IpcRequest { Args = new[] { "media", "status" } }); Pump(status);
            Check("media setup: hb media status reads this PC without changing anything (" + status.Result.Text.Split('\n').Length + " lines)",
                status.Result.Code == 0 && status.Result.Text.Contains("Jellyfin") && status.Result.Text.Contains("Tailscale"));
            CheckWatching(fake);
        }

        // Who's watching and the Media page: a stand-in Jellyfin service and made-up answers (the real Jellyfin is never asked; no real key).
        void CheckWatching(MediaReport fakeReport)
        {
            var watch = host.Watching;
            host.Services.Save(new ServiceDef { Name = "jellyfin (test)", Group = "Media", Command = "cmd /c \"ping -n 900 127.0.0.1 >nul & rem stands in for jellyfin.exe\"" });
            var jrt = host.Services.Find("jellyfin (test)")!;
            host.Services.StartService(jrt);
            for (int i = 0; i < 40 && !ServiceRules.IsUp(jrt.State); i++) Pump(Task.Delay(100));
            const string fakeJellyKey = "0123456789abcdef0123456789abWXYZ";
            const string fakeSessions = """
                [{"UserName":"Sam","DeviceName":"Fire TV","Client":"Android TV","PlayState":{"PositionTicks":30000000000,"IsPaused":false,"PlayMethod":"DirectPlay"},
                  "NowPlayingItem":{"Name":"Ex Machina","Type":"Movie","ProductionYear":2015,"RunTimeTicks":60000000000}},
                 {"UserName":"Blue","DeviceName":"Galaxy S21","Client":"Jellyfin Android"}]
                """;
            // A made-up library: one folder with two files of known size, one that doesn't exist.
            var mediaFake = Path.Combine(AppPaths.DataDir, "media-fake");
            var filmsDir = Directory.CreateDirectory(Path.Combine(mediaFake, "Films")).FullName;
            File.WriteAllBytes(Path.Combine(filmsDir, "a.mkv"), new byte[300_000]);
            File.WriteAllBytes(Path.Combine(filmsDir, "b.mkv"), new byte[200_000]);
            var gone = Path.Combine(mediaFake, "Unplugged");
            var jdata = Directory.CreateDirectory(Path.Combine(mediaFake, "jellyfin-data")).FullName;
            string J(string p) => System.Text.Json.JsonSerializer.Serialize(p);
            var fakeAnswers = new Dictionary<string, string>
            {
                ["/Library/VirtualFolders"] = $$"""[{"Name":"Films","CollectionType":"movies","Locations":[{{J(filmsDir)}}]},{"Name":"Shows","CollectionType":"tvshows","Locations":[{{J(gone)}}]}]""",
                ["/Items/Counts"] = """{"MovieCount":312,"SeriesCount":41,"EpisodeCount":2104}""",
                ["/System/ActivityLog/Entries"] = $$"""{"Items":[{"Name":"Sam is playing Ex Machina on Fire TV","Type":"VideoPlayback","Date":"{{DateTime.UtcNow.AddMinutes(-3):yyyy-MM-ddTHH:mm:ssZ}}"},{"Name":"Failed login try from 192.168.1.77","Type":"AuthenticationFailed","Date":"{{DateTime.UtcNow.AddMinutes(-1):yyyy-MM-ddTHH:mm:ssZ}}"}]}""",
                ["/System/Info"] = $$"""{"ServerName":"Home Media","Version":"10.11.11","ProgramDataPath":{{J(jdata)}},"CachePath":"","LogPath":"","TranscodingTempPath":""}""",
            };
            string? sentKey = null;
            string answer = fakeSessions;
            int code = 200;
            var asked = new List<string>();
            watch.FakeAsk = (path, k) =>
            {
                sentKey = k;
                asked.Add(path);
                if (path.StartsWith("/Sessions")) return Task.FromResult((code, answer));
                var hit = fakeAnswers.FirstOrDefault(kv => path.StartsWith(kv.Key));
                return Task.FromResult(hit.Key == null ? (404, "") : (code, hit.Value));
            };
            try
            {
                Pump(watch.RefreshAsync());
                Check("who's watching: with no key it says so, shows nothing on the phone and holds nothing: " + watch.Describe(DateTime.Now),
                    !watch.HasKey && sentKey == null && !watch.Now(DateTime.Now).Known && !host.Tasks.Current(DateTime.Now).Any(t => t.Source == "Jellyfin")
                    && host.CautionFor(jrt) == "");

                var mp = w.Page<MediaPage>("media");
                mp.ShowSetupReport(fakeReport);
                w.Navigate("media"); Pump(Task.Delay(300));
                Check("media page: in the sidebar; with no key the key card is shown with its green button to Jellyfin's API keys page: " + watch.KeysPageUrl,
                    w.CurrentPage == "media" && mp.KeyCard.Visibility == Visibility.Visible && mp.KeysPageBtn.Style == Ui.Style("BtnPrimary")
                    && watch.KeysPageUrl.EndsWith("/web/#/dashboard/keys") && Descendants<TextBlock>(mp.PlayingPanel).Any(t => t.Text.Contains("can't see what's playing")));
                Shot("34-media-no-key");
                mp.KeyBox.Password = "not a key";
                Pump(mp.SaveKey());
                Check("media page: something that isn't a key is refused", !watch.HasKey && mp.KeyError.Visibility == Visibility.Visible);
                mp.KeyBox.Password = fakeJellyKey;
                Pump(mp.SaveKey()); Pump(Task.Delay(200));
                var keyFile = AppPaths.File("jellyfin-key.dat");
                Check("who's watching: the pasted key is kept encrypted (never in the clear), only its last 4 shown, and Jellyfin is asked with it at once: " + mp.KeyText.Text,
                    watch.HasKey && sentKey == fakeJellyKey && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(keyFile)).Contains(fakeJellyKey)
                    && host.Settings.Jellyfin.KeyHint == "WXYZ" && !File.ReadAllText(AppPaths.File("settings.json")).Contains(fakeJellyKey)
                    && mp.KeyText.Text.Contains("...WXYZ") && mp.KeyText.Text.Contains("The key works") && mp.KeyBox.Password.Length == 0
                    && mp.KeyCard.Visibility == Visibility.Collapsed && mp.KeyError.Visibility == Visibility.Collapsed);
                Check("who's watching: the key's dates go on the Keys page (a yearly reminder; Jellyfin keys don't expire)",
                    host.Scheduler.Keys.Any(k => k.Name == WatchingService.KeyName && k.RotateEveryDays == 365));
                var running = host.Tasks.Current(DateTime.Now).Where(t => t.Source == "Jellyfin").ToList();
                Check("who's watching: the film shows under Running now (for the phone) with who and where; the app open on a menu doesn't",
                    running.Count == 1 && running[0] is { Name: "Ex Machina (2015)", Detail: "Sam on Fire TV", Fraction: 0.5, Running: true });
                w.Navigate("media"); Pump(Task.Delay(200));     // the sidebar is refreshed with the page
                var playing = Descendants<TextBlock>(mp.PlayingPanel).Select(t => t.Text).ToList();
                Check("media page: now playing shows the title, who, where and how it's sent, with a progress bar; the sidebar dot is on: " + string.Join(" | ", playing) + $" (rows {mp.PlayingPanel.Children.Count}, dot {w.MediaDot.Visibility})",
                    playing.Contains("Ex Machina (2015)") && playing.Any(t => t.Contains("Sam on Fire TV") && t.Contains("Direct play")) && playing.Contains("50%")
                    && mp.PlayingPanel.Children.Count == 1 && w.MediaDot.Visibility == Visibility.Visible);
                Pump(mp.LoadLibraryNow());
                Pump(mp.CountSizesNow()); Pump(Task.Delay(200));
                var library = Descendants<TextBlock>(mp.LibraryPanel).Select(t => t.Text.Length > 0 ? t.Text : string.Concat(t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text))).ToList();
                Check("media page: the library's counts, its libraries and folders, each folder's size and files (a missing one is said), Jellyfin's own folder, and the drives: "
                      + mp.CountsText.Text + " | " + mp.SizesText.Text.Replace("\n", " ") + " | " + string.Join(" / ", library),
                    mp.CountsText.Text == "312 films  ·  41 shows  ·  2,104 episodes" && library.Any(t => t.StartsWith("Films") && t.Contains("Films"))
                    && library.Contains("500 KB  ·  2 files") && library.Contains("not found") && library.Any(t => t.Contains("Settings and database"))
                    && mp.SizesText.Text.Contains("Sizes counted at") && mp.SizesText.Text.Contains("free of")
                    && asked.Any(p => p.StartsWith("/Library/VirtualFolders")) && asked.Any(p => p.StartsWith("/System/ActivityLog/Entries")));
                var activity = Descendants<TextBlock>(mp.ActivityPanel).ToList();
                Check("media page: Jellyfin's recent activity, newest first, a failed sign-in in the warning colour",
                    activity.Any(t => t.Text.StartsWith("Failed login") && t.Foreground == Ui.Res("Warn")) && activity.Any(t => t.Text.StartsWith("Sam is playing")));
                Check("media page: the setup checks as a list (fixes are in Media setup), and the key's state",
                    mp.SetupPanel.Children.Count == MediaSetup.Rows(fakeReport).Count && mp.KeyText.Text.Contains("...WXYZ") && mp.ForgetKeyBtn.Visibility == Visibility.Visible);
                for (int i = 0; i < 3; i++) { Pump(Task.Delay(1100)); mp.Refresh(); }
                Check("media page: right now shows this PC's network and Jellyfin's load", mp.LoadPanel.Children.Count >= 1);
                Check("media page: every button keeps the theme (a button whose style is cleared shows as a plain Windows button)",
                    Descendants<Button>(mp).All(b => b.Style != null) && mp.SetupBtn.Style == Ui.Style("BtnPrimary"));
                // A healthy setup: every rule in place, home network private, Tailscale on, Jellyfin answering.
                var calm = new MediaReport
                {
                    JellyfinExe = @"D:\Jellyfin\jellyfin.exe", ServiceName = "jellyfin (test)", ServiceAutoStart = true, ServiceRunning = true,
                    Answer = new JellyfinInfo("Home Media", "10.11.11", true), HashBoardAtSignIn = true,
                    Networks = { new NetProfile("Home Wi-Fi", "Wi-Fi", 12, "Private") },
                    Rules = MediaSetup.WantedRules(8096).Select(s => new FirewallRule(s.Name, true, "In", s.Tailnet ? "Domain,Private,Public" : "Private",
                        s.Tailnet ? $"{MediaSetup.TailnetV4},{MediaSetup.TailnetV6}" : "LocalSubnet", s.Protocol, s.Port.ToString(), "Allow", "Any", MediaSetup.Group)).ToList(),
                    Tailscale = new TailscaleState(true, true, "my-pc.tail1234.ts.net", "100.101.102.103", ""), LanAddresses = { "192.168.1.50" },
                };
                mp.ShowSetupReport(calm); mp.Refresh();
                var calmBad = MediaSetup.Rows(calm).Where(r => r.State == SetupState.Bad).Select(r => r.Title).ToList();
                Check("media page: with a healthy setup, Media setup is an ordinary themed button (not green, never unthemed)" + (calmBad.Count > 0 ? ": still flagged: " + string.Join("; ", calmBad) : ""),
                    calmBad.Count == 0 && mp.SetupBtn.Style == Ui.Style("BtnBase"));
                mp.ShowSetupReport(fakeReport); mp.Refresh();
                Check("media page: and green again when something is badly wrong", mp.SetupBtn.Style == Ui.Style("BtnPrimary"));
                mp.ShowSetupReport(fakeReport);
                Shot("35-media-page");
                mp.Scroller.ScrollToEnd(); Pump(Task.Delay(300));
                Shot("36-media-page-end");
                mp.Scroller.ScrollToHome();
                if (!host.Guard.StandingBy)
                {
                    host.Guard.Check();
                    Check("who's watching: the busy guard keeps the PC awake while it plays (the screen may turn off): " + host.Guard.Reason,
                        host.Guard.Hold != AwakeHold.None && host.Guard.Reason.Contains("Sam watching Jellyfin"));
                }
                var restart = host.HandleAsync(new IpcRequest { Args = new[] { "service", "restart", "jellyfin (test)" } }); Pump(restart);
                Check("who's watching: hb service restart refuses without --yes and says who is watching, even with no caution note: " + restart.Result.Text,
                    restart.Result.Code == 1 && restart.Result.Text.Contains("Right now: Sam on Fire TV is watching Ex Machina (2015)") && ServiceRules.IsUp(jrt.State));
                var said = host.HandleAsync(new IpcRequest { Args = new[] { "media", "watching" } }); Pump(said);
                Check("who's watching: hb media watching says who, what and how far in", said.Result.Code == 0 && said.Result.Text.Contains("Sam on Fire TV: Ex Machina (2015)  50%"));

                answer = "[]";
                Pump(watch.RefreshAsync());
                Check("who's watching: once nobody is watching, the phone shows nothing and there is nothing to warn about",
                    watch.Now(DateTime.Now) is { Known: true, Watching: false } && !host.Tasks.Current(DateTime.Now).Any(t => t.Source == "Jellyfin") && host.CautionFor(jrt) == "");
                jrt.Def.Caution = "Someone may be watching something.";
                Check("who's watching: a caution note says when it last checked: " + host.CautionFor(jrt), host.CautionFor(jrt).Contains("Right now nobody is watching (checked"));
                jrt.Def.Caution = "";

                code = 401;
                Pump(watch.RefreshAsync()); mp.Refresh();
                Check("who's watching: a key Jellyfin turns down is noticed and said (the key card comes back), and then it stops asking: " + mp.KeyText.Text,
                    host.Settings.Jellyfin.KeyRejected && !watch.Now(DateTime.Now).Known && mp.KeyText.Text.Contains("turned down") && watch.NotReady!.Contains("turned the saved key down")
                    && mp.KeyCard.Visibility == Visibility.Visible && mp.KeyIntro.Text.StartsWith("Jellyfin turned down the saved key"));
                sentKey = null;
                Pump(watch.RefreshAsync());
                Check("who's watching: after that it doesn't send the key again until a new one is saved", sentKey == null);
                watch.ForgetKey(); mp.Refresh();
                Check("who's watching: Forget key removes it", !watch.HasKey && !File.Exists(keyFile) && host.Settings.Jellyfin.KeyHint == "" && mp.ForgetKeyBtn.Visibility != Visibility.Visible);

                // Settings > Backup: the passphrase button is the green one until a passphrase is set; every button keeps the theme.
                var sp = w.Page<SettingsPage>("settings");
                w.Navigate("settings"); Pump(Task.Delay(200));
                bool noPass = host.Backup.Passphrase != PassphraseStatus.Set;
                Check("settings: with no passphrase, \"Set a passphrase\" is the green button and Back up now steps back",
                    !noPass || (sp.PassphraseBtn.Style == Ui.Style("BtnPrimary") && (string)sp.PassphraseBtn.Content == "Set a passphrase" && sp.BackupNowBtn.Style == Ui.Style("BtnGhost")));
                host.Backup.SetPassphrase("screen check passphrase, not a real one");
                w.Navigate("home"); w.Navigate("settings"); Pump(Task.Delay(200));
                Check("settings: once it is set, it reads \"Change passphrase\" and Back up now is an ordinary themed button; no button loses the theme",
                    (string)sp.PassphraseBtn.Content == "Change passphrase" && sp.BackupNowBtn.Style == Ui.Style("BtnBase") && Descendants<Button>(sp).All(b => b.Style != null));

                // Settings > Running: the Start menu shortcut (a throwaway folder here, never the real Start menu).
                void Flip(CheckBox box, bool on) { box.IsChecked = on; box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); }
                bool safeFolder = StartMenu.Folder.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase);
                Check("start menu: the screen check uses a throwaway folder, not the real Start menu", safeFolder);
                if (safeFolder)
                {
                    Flip(sp.StartMenuSwitch, true);
                    Check("start menu: switching it on writes a shortcut that opens this HashBoard",
                        StartMenu.Present && string.Equals(Native.ShellLink.Target(StartMenu.ShortcutPath), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                        && host.Settings.StartMenu && sp.StartMenuSwitch.IsChecked == true);
                    Native.ShellLink.Write(StartMenu.ShortcutPath, Path.Combine(AppPaths.DataDir, "moved-away", "HashBoard.exe"), "old");
                    StartMenu.KeepCurrent(true);
                    Check("start menu: a shortcut to a HashBoard that has moved is renewed at start",
                        string.Equals(Native.ShellLink.Target(StartMenu.ShortcutPath), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase));
                    Flip(sp.StartMenuSwitch, false);
                    StartMenu.KeepCurrent(host.Settings.StartMenu);
                    Check("start menu: switching it off removes it, and it stays off at the next start",
                        !StartMenu.Present && !host.Settings.StartMenu && sp.StartMenuSwitch.IsChecked == false);
                    Flip(sp.StartMenuSwitch, true);
                }
            }
            finally
            {
                watch.FakeAsk = null;
                if (watch.HasKey) watch.ForgetKey();
                Pump(host.Services.StopService(jrt));
                w.Navigate("home");
            }
        }

        try { CheckVpn(); }
        catch (Exception ex) { Check("the VPN screen check stopped with an error: " + ex.GetType().Name + ": " + ex.Message, false); }
        void CheckVpn()
        {
            // a pretend Windscribe (App.ScreenCheck): nothing real is connected, the route listens on a spare port
            var vpn = host.Vpn;
            var vp = w.Page<VpnPage>("vpn");
            IpcResponse Hb(params string[] args) { var t = host.HandleAsync(new IpcRequest { Args = args }); Pump(t); return t.Result; }
            for (int i = 0; i < 20 && vpn.Control.CheckedAt == default; i++) Pump(Task.Delay(200));
            w.Navigate("vpn"); Pump(Task.Delay(400));
            Check("vpn page: in the sidebar; off, with no place chosen yet, so Connect waits for one: " + vp.StateText.Text + " | " + vp.AutoText.Text,
                w.CurrentPage == "vpn" && vp.StateText.Text == "Off" && !vp.SwitchBtn.IsEnabled && vp.AutoText.Text.Contains("Choose a location"));
            var chips = vp.LocationChips.Children.OfType<RadioButton>().Select(r => (string)r.Content).ToList();
            Check("vpn page: Windscribe's places as chips (the Pro-only one left out on a free plan): " + string.Join(", ", chips),
                chips.Contains("New York") && chips.Contains("Amsterdam") && !chips.Contains("Tokyo"));
            var refused = Hb("vpn", "set", "--location", "New York");
            Check("hb vpn set: the owner's (refused without --owner-approved)", refused.Code == 1 && refused.Text.Contains("owner's decision"));
            var set = Hb("vpn", "set", "--location", "New York", "--owner-approved");
            Check("hb vpn set: a place from Windscribe's list is saved; a made-up one is refused",
                set.Code == 0 && host.Settings.Vpn.Location == "New York" && Hb("vpn", "set", "--location", "Atlantis", "--owner-approved").Code == 1);
            w.Navigate("vpn"); Pump(Task.Delay(300));
            Shot("40-vpn-off");
            vp.SwitchBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            for (int i = 0; i < 40 && !vpn.Control.Last.Connected; i++) Pump(Task.Delay(200));
            Pump(vpn.CheckAsync());
            w.Navigate("vpn"); Pump(Task.Delay(300));
            Check("vpn page: Connect switches it on (the owner's connection: it stays on); the sidebar dot shows it: " + vp.StateText.Text + " | " + vp.AutoText.Text,
                vp.StateText.Text == "On - New York" && vp.AutoText.Text.StartsWith("You connected it") && w.VpnDot.Visibility == Visibility.Visible
                && (string)vp.SwitchBtn.Content == "Disconnect");
            Check("vpn page: the allowance, and the route check in places only: " + vp.AllowanceText.Text + " | " + vp.ProofText.Text,
                vp.AllowanceText.Text.Contains("left") && vp.ProofText.Text.Contains("US (EWR)") && !vp.ProofText.Text.Contains("198.51"));
            vp.LookBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            for (int i = 0; i < 100 && !vp.LookedText.Text.StartsWith("Checked "); i++) Pump(Task.Delay(100));
            Check("vpn page: Check now reads the figures at once and says when: " + vp.LookedText.Text,
                vp.LookRow.Visibility == Visibility.Visible && vp.LookedText.Text.StartsWith("Checked ") && vp.LookedText.Text.Contains("own figures") && vp.LookBtn.IsEnabled);
            Shot("40b-vpn-checked");
            var need = Hb("vpn", "need", "--for", "screen check", "--json");
            Check("hb vpn need: answers with the route to use: " + need.Text,
                need.Code == 0 && need.Text.Contains("\"proxy\":\"socks5h://127.0.0.1:39129\"") && need.Text.Contains("\"on\":true"));
            var done = Hb("vpn", "done", "--for", "screen check");
            Pump(Task.Delay(300));
            Check("hb vpn done: noted; the owner's own connection still isn't switched off: " + done.Text,
                done.Code == 0 && done.Text.Contains("has finished") && vpn.Control.Last.Connected);
            var status = Hb("vpn");
            Check("hb vpn status: on, where, the allowance: " + status.Text.Replace("\n", " | "),
                status.Code == 0 && status.Text.Contains("On - New York") && status.Text.Contains("left") && Hb("status").Text.Contains("VPN: On - New York"));
            Check("kit 1.1: a module sees the VPN and its route", Board.Host.Vpn.Status() is { On: true, Location: "New York" } && Board.Host.Vpn.Proxy.EndsWith(":39129"));
            w.Navigate("vpn"); Pump(Task.Delay(300));
            var users = Descendants<TextBlock>(vp.UsersPanel).Select(t => string.Concat(t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text))).ToList();
            Check("vpn page: who asked for it is listed: " + string.Join(" | ", users), users.Any(u => u.Contains("screen check")));
            Shot("41-vpn-on");
            Check("hb vpn off: the owner's", Hb("vpn", "off").Code == 1 && vpn.Control.Last.Connected);
            Pump(vpn.DisconnectAsync()); Pump(Task.Delay(300));
            Check("vpn: the owner's Disconnect switches it off", !vpn.Control.Last.Connected);
            Check("vpn route: listening on the screen check's own port, never the real one", vpn.Gate.Listening && vpn.Port == 39129);
            w.Navigate("home");
        }
        File.WriteAllLines(Path.Combine(dir, "ui-check.txt"), results);
        Pump(Task.WhenAll(host.Services.Items.Select(i => host.Services.StopService(i))));
        w.Navigate("jiggler"); Shot("2-jiggler-idle");
        host.Jiggle.StartUser(now.AddHours(8), 30, false, false);     // auto-stop off: no input hooks during a screenshot run
        w.Navigate("jiggler"); Shot("3-jiggler-running");
        host.Jiggle.Stop("stopped manually");
        w.Navigate("scheduler"); Shot("4-scheduler");
        w.Page<SchedulerPage>("scheduler").OpenEditor(null); Shot("5-scheduler-new");
        w.Navigate("keys"); Shot("6-keys");
        w.Page<KeysPage>("keys").OpenEditor(host.Scheduler.Keys[0]); Shot("7-keys-edit");
        w.Navigate("settings"); Shot("8-settings");
        var snapNote = new UserNote { Title = "Call with Sam", Body = "Agent says the Scran release slips to Friday.\nAsk about the Stripe fee on the Scran plan." };
        host.Notes.Save(snapNote);
        host.Notes.Save(new UserNote { Title = "", Body = "Remember to check the backup once it finishes" });
        w.Navigate("notes"); Pump(Task.Delay(400)); Shot("12-notes");
        w.Page<NotesPage>("notes").ShowNote(snapNote.Id); Pump(Task.Delay(300)); Shot("13-notes-open");

        App.Quitting = true;
        Application.Current.Shutdown();
    }
}
