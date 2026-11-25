using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

public sealed record ServiceRow(Guid Id, string Name, string Sub, Brush SubBrush, Brush Dot, Brush Bar,
    string Action, bool ActionEnabled, Visibility RestartVisibility);

public sealed class ServiceGroupRow
{
    public string Title { get; init; } = "";
    public string Key { get; init; } = "";
    public List<ServiceRow> Items { get; init; } = new();
    public Visibility StartVisibility { get; init; }
    public Visibility StopVisibility { get; init; }
}

public partial class ServicesPage : UserControl, IPage
{
    readonly LogTail _tail = new();
    readonly DispatcherTimer _logTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    Guid? _selected;
    ServiceDef? _editing;
    string _listSignature = "", _shownQuery = "";
    int _shownVersion = -1;
    Guid? _shownFor;

    public ServicesPage()
    {
        InitializeComponent();
        _logTimer.Tick += (_, _) => RefreshLog();
        IsVisibleChanged += (_, _) => { if (IsVisible) _logTimer.Start(); else _logTimer.Stop(); };
    }

    ServiceManager Manager => App.Host.Services;
    ServiceRuntime? Selected => _selected is Guid id ? Manager.Items.FirstOrDefault(i => i.Def.Id == id) : null;

    public static string DotKey(ServiceState s) => s switch
    {
        ServiceState.Running => "Accent",
        ServiceState.Starting or ServiceState.Unhealthy or ServiceState.Stopping or ServiceState.Restarting => "Warn",
        ServiceState.Crashed => "Danger",
        _ => "Border",
    };

    // ------------------------------------------------------------ list
    public void Refresh()
    {
        var now = DateTime.Now;
        var items = Manager.Items;
        if (_selected == null && items.Count > 0 && Editor.Visibility != Visibility.Visible) _selected = items[0].Def.Id;
        if (_selected != null && Selected == null) _selected = items.FirstOrDefault()?.Def.Id;

        var groups = new List<ServiceGroupRow>();
        foreach (var g in items.GroupBy(i => string.IsNullOrWhiteSpace(i.Def.Group) ? "" : i.Def.Group.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var rows = g.Select(i =>
            {
                bool up = ServiceRules.IsUp(i.State);
                int port = ServiceRules.Port(i.Def);
                string sub = up && string.IsNullOrEmpty(i.Detail)
                    ? ServiceRules.StateText(i.State) + (i.StartedAt is DateTime s ? $" for {ServiceRules.Uptime(now - s)}" : "") + (port > 0 ? $"  ·  port {port}" : "")
                    : ServiceRules.StateText(i.State) + (string.IsNullOrEmpty(i.Detail) ? "" : ": " + i.Detail);
                bool busy = i.State == ServiceState.Stopping;
                if (!up && i.Def.AskBeforeStart && string.IsNullOrEmpty(i.Detail)) sub += "  \u00B7  asks before starting";
                return new ServiceRow(i.Def.Id, i.Def.Name, sub,
                    Ui.Res(i.State is ServiceState.Crashed ? "Danger" : i.State is ServiceState.Unhealthy or ServiceState.Restarting ? "Warn" : "Muted"),
                    Ui.Res(DotKey(i.State)), i.Def.Id == _selected ? Ui.Res("Accent") : Brushes.Transparent,
                    up || i.State is ServiceState.Restarting or ServiceState.Stopping ? "Stop" : "Start", !busy,
                    up ? Visibility.Visible : Visibility.Hidden);
            }).ToList();
            bool anyUp = g.Any(i => ServiceRules.IsUp(i.State)), anyDown = g.Any(i => !ServiceRules.IsUp(i.State) && i.State != ServiceState.Stopping);
            groups.Add(new ServiceGroupRow
            {
                Key = g.Key, Title = g.Key.Length == 0 ? "UNGROUPED" : g.Key.ToUpperInvariant(), Items = rows,
                StartVisibility = anyDown && rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed,
                StopVisibility = anyUp && rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed,
            });
        }
        // Rebuild the list only when something in it changed, so a button never disappears mid-click.
        string sig = string.Join("|", groups.Select(g => g.Title + g.StartVisibility + g.StopVisibility + ":" + string.Join(";", g.Items)));
        if (sig != _listSignature) { _listSignature = sig; Groups.ItemsSource = groups; }
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var paused = Manager.Paused;
        PausedBanner.Visibility = paused == null ? Visibility.Collapsed : Visibility.Visible;
        if (paused != null)
        {
            var names = Manager.PausedItems().Select(i => i.Def.Name).ToList();
            PausedTitle.Text = $"{names.Count} service{(names.Count == 1 ? " is" : "s are")} paused {PauseRules.Describe(paused, now)}"
                + (paused.ResumeAt is DateTime at ? $" ({DurationParser.Short(at - now)} left)" : "");
            PausedNames.Text = string.Join(", ", names);
        }
        PauseAllBtn.IsEnabled = Manager.Running().Count > 0;

        RefreshDetail(now);
    }

    void MediaSetup_Click(object sender, RoutedEventArgs e) => MediaSetupWindow.Open(Window.GetWindow(this));

    async void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        var running = Manager.Running();
        if (running.Count == 0) { ShowError("Nothing is running, so there is nothing to pause."); return; }
        var box = new PauseWindow(running, Manager.Paused, Manager.PausedItems()) { Owner = Window.GetWindow(this) };
        if (box.ShowDialog() != true) return;
        var stopped = await Manager.PauseAll(box.ResumeAt);
        App.Host.Notifier.Add("service", $"Paused {stopped.Count} service{(stopped.Count == 1 ? "" : "s")}",
            Manager.Paused is PauseState p ? $"{string.Join(", ", stopped.Select(s => s.Def.Name))}. They start again {PauseRules.Comeback(p, DateTime.Now)}." : "", toast: false);
        Refresh();
    }

    void Resume_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        var problems = Manager.ResumeAll();
        if (problems.Count > 0) ShowError(string.Join("\n", problems));
        Refresh();
    }

    void RefreshDetail(DateTime now)
    {
        bool editing = Editor.Visibility == Visibility.Visible;
        var rt = Selected;
        Detail.Visibility = !editing && rt != null ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = !editing && rt == null ? Visibility.Visible : Visibility.Collapsed;
        if (editing || rt == null) return;

        var d = rt.Def;
        DDot.Fill = Ui.Res(DotKey(rt.State));
        DName.Text = d.Name;
        bool up = ServiceRules.IsUp(rt.State);
        DState.Text = ServiceRules.StateText(rt.State)
            + (up && rt.StartedAt is DateTime s ? $" for {ServiceRules.Uptime(now - s)} (since {(s.Date == now.Date ? s.ToString("HH:mm") : s.ToString("ddd d MMM HH:mm"))})" : "")
            + (string.IsNullOrEmpty(rt.Detail) ? "" : " - " + rt.Detail);
        DState.Foreground = Ui.Res(rt.State is ServiceState.Crashed ? "Danger" : rt.State is ServiceState.Unhealthy or ServiceState.Restarting ? "Warn" : "Text");

        var meta = new List<string>();
        if (rt.Processes > 0) meta.Add($"{rt.Processes} process{(rt.Processes == 1 ? "" : "es")}, {rt.MemoryBytes / 1048576.0:N0} MB");
        int port = ServiceRules.Port(d);
        if (port > 0) meta.Add("port " + port);
        if (d.DependsOn.Count > 0) meta.Add("starts after " + string.Join(", ", d.DependsOn));
        if (d.AutoStart) meta.Add("starts with HashBoard");
        if (d.AskBeforeStart) meta.Add("asks before starting");
        if (!string.IsNullOrWhiteSpace(d.Caution)) meta.Add("caution: " + d.Caution.Trim());
        DMeta.Text = string.Join("  ·  ", meta);
        DMeta.Visibility = meta.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DCommand.Text = (string.IsNullOrWhiteSpace(d.WorkingDir) ? "" : d.WorkingDir.Trim() + "> ") + d.Command;
        OpenBtn.Visibility = string.IsNullOrWhiteSpace(d.OpenUrl) && string.IsNullOrWhiteSpace(d.HealthUrl) ? Visibility.Collapsed : Visibility.Visible;
        OpenBtn.IsEnabled = up;
        ChromeBtn.Visibility = OpenBtn.Visibility;
        ChromeBtn.IsEnabled = up;
    }

    // ------------------------------------------------------------ log
    void RefreshLog()
    {
        var rt = Selected;
        if (rt == null || Detail.Visibility != Visibility.Visible) return;
        _tail.Point(rt.LogPath);
        _tail.Poll();
        string query = SearchBox.Text.Trim();
        bool newService = _shownFor != rt.Def.Id;
        if (!newService && query == _shownQuery && (_tail.Buffer.Version == _shownVersion || FollowSwitch.IsChecked != true)) return;
        _shownFor = rt.Def.Id; _shownQuery = query; _shownVersion = _tail.Buffer.Version;

        var lines = _tail.Buffer.Filter(query, 3000);
        LogBox.Text = lines.Count > 0 ? string.Join("\n", lines)
            : query.Length > 0 ? "(nothing in this log matches)" : "(nothing in the log yet)";
        if (FollowSwitch.IsChecked == true || newService) LogBox.ScrollToEnd();
    }

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _shownQuery = "\0";          // force a redraw even while Follow is off
        RefreshLog();
    }

    void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (FollowSwitch.IsChecked == true) { _shownVersion = -1; RefreshLog(); }
    }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } rt) return;
        string head = $"[{rt.Def.Name}] {DState.Text}";
        try
        {
            Clipboard.SetText(head + Environment.NewLine + LogBox.Text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
            CopyBtn.Content = "Copied";
        }
        catch (Exception ex) { ShowError("Could not copy: " + ex.Message); return; }
        await Task.Delay(1500);
        CopyBtn.Content = "Copy";
    }

    void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        var rt = Selected;
        if (rt == null) return;
        if (!File.Exists(rt.LogPath)) { ShowError("There is no log file yet - it is created the first time the service starts."); return; }
        try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{rt.LogPath}\"") { UseShellExecute = true }); }
        catch (Exception ex) { ShowError("Could not open the log: " + ex.Message); }
    }

    // ------------------------------------------------------------ actions
    void ShowError(string? message)
    {
        ActionError.Text = message ?? "";
        ActionError.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    ServiceRuntime? RowOf(object sender) =>
        sender is FrameworkElement { DataContext: ServiceRow row } ? Manager.Items.FirstOrDefault(i => i.Def.Id == row.Id) : null;

    void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if (RowOf(sender) is not { } rt) return;
        if (Editor.Visibility == Visibility.Visible) CloseEditor();
        _selected = rt.Def.Id;
        Refresh();
        RefreshLog();
    }

    /// <summary>Asks first where the service is marked for it. False = you said no.</summary>
    bool OkToStart(ServiceRuntime rt)
    {
        var locked = Manager.LockedToStart(rt);
        return locked.Count == 0 || Ui.Confirm($"Start {string.Join(" and ", locked.Select(n => $"\"{n}\""))}?\n\n{(locked.Count == 1 ? "It is" : "They are")} marked \"ask before starting\".");
    }

    static bool OkToStop(IEnumerable<ServiceRuntime> list, string verb)
    {
        var notes = list.Where(r => ServiceRules.IsUp(r.State)).Select(r => (r, c: App.Host.CautionFor(r))).Where(x => x.c.Length > 0).ToList();
        if (notes.Count == 0) return true;
        string text = string.Join("\n", notes.Select(x => $"{x.r.Def.Name}: {x.c}"));
        return Ui.Confirm($"{verb}?\n\n{text}");
    }

    async void RowAction_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } rt) return;
        ShowError(null);
        _selected = rt.Def.Id;
        if (ServiceRules.IsUp(rt.State) || rt.State == ServiceState.Restarting)
        {
            if (!OkToStop(new[] { rt }, $"Stop \"{rt.Def.Name}\"")) return;
            await Manager.StopService(rt);
        }
        else if (OkToStart(rt)) ShowError(Manager.StartService(rt));
        Refresh();
    }

    async void RowRestart_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } rt) return;
        ShowError(null);
        _selected = rt.Def.Id;
        if (!OkToStop(new[] { rt }, $"Restart \"{rt.Def.Name}\"")) return;
        ShowError(await Manager.RestartService(rt));
        Refresh();
    }

    List<ServiceRuntime> GroupOf(object sender) =>
        sender is FrameworkElement { DataContext: ServiceGroupRow g }
            ? Manager.Items.Where(i => (string.IsNullOrWhiteSpace(i.Def.Group) ? "" : i.Def.Group.Trim()).Equals(g.Key, StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<ServiceRuntime>();

    void GroupStart_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        var errors = new List<string>();
        foreach (var rt in GroupOf(sender))
        {
            if (ServiceRules.IsUp(rt.State) || rt.State == ServiceState.Stopping) continue;
            if (!OkToStart(rt)) continue;
            if (Manager.StartService(rt) is string err) errors.Add(err);
        }
        if (errors.Count > 0) ShowError(string.Join("\n", errors));
        Refresh();
    }

    async void GroupStop_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        var list = GroupOf(sender).Where(r => ServiceRules.IsUp(r.State) || r.State == ServiceState.Restarting).ToList();
        if (list.Count == 0 || !OkToStop(list, "Stop these")) return;
        // Stop in reverse, so something that depends on another goes first.
        list.Reverse();
        await Task.WhenAll(list.Select(r => Manager.StopService(r)));
        Refresh();
    }

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } rt) return;
        string url = string.IsNullOrWhiteSpace(rt.Def.OpenUrl) ? rt.Def.HealthUrl : rt.Def.OpenUrl;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError("Could not open the browser: " + ex.Message); }
    }

    void OpenChrome_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } rt) return;
        string url = string.IsNullOrWhiteSpace(rt.Def.OpenUrl) ? rt.Def.HealthUrl : rt.Def.OpenUrl;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        ShowError(null);
        var chrome = FindChrome();
        if (chrome == null) { ShowError("Chrome was not found on this PC, so nothing was opened."); return; }
        try { Process.Start(new ProcessStartInfo(chrome) { UseShellExecute = false, ArgumentList = { uri.AbsoluteUri } }); }
        catch (Exception ex) { ShowError("Could not open Chrome: " + ex.Message); }
    }

    /// <summary>Where chrome.exe is installed: the registered App Path first, then the usual install folders.</summary>
    static string? FindChrome()
    {
        foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
        {
            try
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe");
                if (key?.GetValue(null) is string registered && File.Exists(registered)) return registered;
            }
            catch (Exception) { /* not registered here - try the next place */ }
        }
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
        {
            var folder = Environment.GetFolderPath(root);
            if (string.IsNullOrEmpty(folder)) continue;
            var path = Path.Combine(folder, "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } rt) return;
        ShowError(null);
        if (ServiceRules.IsUp(rt.State) || rt.State is ServiceState.Stopping or ServiceState.Restarting) { ShowError($"Stop \"{rt.Def.Name}\" before deleting it."); return; }
        if (!Ui.Confirm($"Delete \"{rt.Def.Name}\" from HashBoard?\n\nOnly its entry here is removed. Its files and its log are left alone.")) return;
        ShowError(Manager.Remove(rt));
        _selected = null;
        Refresh();
    }

    // ------------------------------------------------------------ editor
    void New_Click(object sender, RoutedEventArgs e) => OpenEditor(null);
    void Edit_Click(object sender, RoutedEventArgs e) { if (Selected is { } rt) OpenEditor(rt); }
    void Cancel_Click(object sender, RoutedEventArgs e) => CloseEditor();

    void CloseEditor()
    {
        Editor.Visibility = Visibility.Collapsed;
        _editing = null;
        Refresh();
    }

    public void OpenEditor(ServiceRuntime? rt)
    {
        ShowError(null);
        var d = rt?.Def ?? new ServiceDef { Group = Selected?.Def.Group ?? "" };
        _editing = d;
        EdHeading.Text = rt == null ? "New service" : $"Edit {d.Name}";
        EdRunningNote.Visibility = rt != null && (ServiceRules.IsUp(rt.State) || rt.State == ServiceState.Stopping) ? Visibility.Visible : Visibility.Collapsed;
        EdName.Text = d.Name;
        EdGroup.Text = d.Group;
        EdCommand.Text = d.Command;
        EdFolder.Text = d.WorkingDir;
        EdEnv.Text = d.Environment.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        EdHealth.Text = d.HealthUrl;
        EdOpen.Text = d.OpenUrl;
        EdDepends.Text = string.Join(", ", d.DependsOn);
        SwAuto.IsChecked = d.AutoStart;
        SwRestart.IsChecked = d.RestartOnCrash;
        EdMaxRestarts.Text = d.MaxRestarts.ToString();
        SwLock.IsChecked = d.AskBeforeStart;
        SwTailnet.IsChecked = d.TailnetHttps;
        EdCaution.Text = d.Caution;
        EdStopCmd.Text = d.StopCommand;
        EdStopWait.Text = d.StopTimeoutSeconds.ToString();
        EdError.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Editor.ScrollToTop();
        Refresh();
        EdName.Focus();
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Folder to run the service in" };
        if (Directory.Exists(EdFolder.Text.Trim())) dlg.InitialDirectory = EdFolder.Text.Trim();
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) EdFolder.Text = dlg.FolderName;
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        void Fail(string message) { EdError.Text = message; EdError.Visibility = Visibility.Visible; }
        if (!Ui.TryInt(EdMaxRestarts.Text, 0, 50, out int maxRestarts)) { Fail("\"At most ... times\" needs a whole number from 0 to 50."); return; }
        if (!Ui.TryInt(EdStopWait.Text, 1, 600, out int stopWait)) { Fail("The seconds to wait when stopping need a whole number from 1 to 600."); return; }
        string folder = EdFolder.Text.Trim().Trim('"');
        if (folder.Length > 0 && !Directory.Exists(folder)) { Fail($"That folder doesn't exist: {folder}"); return; }

        // Work on a copy, so a rejected edit leaves the real one untouched.
        var d = new ServiceDef
        {
            Id = _editing.Id,
            Name = EdName.Text.Trim(),
            Group = EdGroup.Text.Trim(),
            Command = EdCommand.Text.Trim(),
            WorkingDir = folder,
            Environment = EdEnv.Text.Replace("\r\n", "\n").Trim(),
            HealthUrl = EdHealth.Text.Trim(),
            OpenUrl = EdOpen.Text.Trim(),
            DependsOn = EdDepends.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            AutoStart = SwAuto.IsChecked == true,
            RestartOnCrash = SwRestart.IsChecked == true,
            MaxRestarts = maxRestarts,
            AskBeforeStart = SwLock.IsChecked == true,
            Caution = EdCaution.Text.Trim(),
            StopCommand = EdStopCmd.Text.Trim(),
            StopTimeoutSeconds = stopWait,
            Module = _editing.Module,               // things this screen doesn't edit are kept as they were
            TailnetHttps = _editing.TailnetHttps,
        };
        bool wantTailnet = SwTailnet.IsChecked == true;
        if (wantTailnet && !d.TailnetHttps)
        {
            int port = ServiceRules.Port(d);
            if (port <= 0) { Fail("For HTTPS on your tailnet, give it a health check or Open address with its port (e.g. http://127.0.0.1:8787/health)."); return; }
            if (!Ui.Confirm($"Let your phones open \"{d.Name}\" over HTTPS on your tailnet?\n\nThis runs:  tailscale serve --bg --https={port} http://127.0.0.1:{port}\n\n"
                    + "Only devices signed in to your Tailscale account can reach it; never the open internet. The service must listen on 127.0.0.1."))
                return;
        }
        var error = Manager.Save(d);
        if (error != null) { Fail(error); return; }
        if (wantTailnet != d.TailnetHttps && Manager.Items.FirstOrDefault(i => i.Def.Id == d.Id) is ServiceRuntime saved)
        {
            var (ok, text) = await Manager.SetTailnetHttps(saved, wantTailnet);
            if (!ok) { Fail(text); return; }
            App.Host.Notifier.Add("service", d.Name, text, toast: false);
        }
        _selected = d.Id;
        _shownFor = null;
        CloseEditor();
    }
}
