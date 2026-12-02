using System.Windows;
using System.Windows.Controls;
using HashBoard.Core;

namespace HashBoard.Pages;

public sealed record AgentRow(string Id, string Project, string Sub);

public partial class JigglerPage : UserControl, IPage
{
    bool _loaded;
    int _nightTick;

    public JigglerPage()
    {
        InitializeComponent();
        var p = App.Host.Settings.Jiggler;
        (p.UntilMode ? ModeUntil : ModeFor).IsChecked = true;
        HoursBox.Text = p.Hours.ToString();
        MinutesBox.Text = p.Minutes.ToString();
        UntilBox.Text = p.Until;
        IntervalBox.Text = p.IntervalSeconds.ToString();
        (p.Visible ? MotionVisible : MotionInvisible).IsChecked = true;
        AutoStopSwitch.IsChecked = p.AutoStop;
        NightSwitch.IsChecked = p.NightMode;
        BuildScreenList();
        GuardSwitch.IsChecked = p.BusyGuard;
        BuildGuardFolders();
        _loaded = true;
        Mode_Changed(this, new RoutedEventArgs());
    }

    /// <summary>One switch per screen: on = night mode covers it. Read each time night mode comes on.</summary>
    void BuildScreenList()
    {
        ScreenPanel.Children.Clear();
        var skip = App.Host.Settings.Jiggler.NightSkipScreens;
        var screens = System.Windows.Forms.Screen.AllScreens.OrderBy(s => s.Primary ? 0 : 1).ThenBy(s => s.Bounds.X).ToList();
        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            var box = new CheckBox
            {
                Style = (Style)FindResource("Switch"),
                Margin = new Thickness(0, 8, 0, 0),
                Tag = s.DeviceName,
                Content = $"Screen {i + 1}{(s.Primary ? " (main)" : "")}  ·  {s.Bounds.Width} x {s.Bounds.Height}",
                IsChecked = !skip.Contains(s.DeviceName, StringComparer.OrdinalIgnoreCase),
            };
            box.Click += Screen_Click;
            ScreenPanel.Children.Add(box);
        }
    }

    void Guard_Click(object sender, RoutedEventArgs e)
    {
        App.Host.Settings.Jiggler.BusyGuard = GuardSwitch.IsChecked == true;
        App.Host.SaveSettings();
        App.Host.Guard.Check();
        Refresh();
    }

    void BuildGuardFolders()
    {
        GuardFolders.Children.Clear();
        var folders = App.Host.Settings.Jiggler.BusyWatchFolders;
        if (folders.Count == 0)
            GuardFolders.Children.Add(new TextBlock { Text = "None yet. Add the folder a downloader writes into while it works.", Style = (Style)FindResource("MutedText") });
        foreach (var folder in folders)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var remove = new Button { Content = "Remove", Style = (Style)FindResource("BtnGhost"), Tag = folder };
            remove.Click += GuardRemove_Click;
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            row.Children.Add(new TextBlock { Text = folder, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            GuardFolders.Children.Add(row);
        }
    }

    void GuardAdd_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "A folder a downloader writes into while it works" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var folders = App.Host.Settings.Jiggler.BusyWatchFolders;
        var full = dialog.FolderName.TrimEnd('\\');
        if (!folders.Contains(full, StringComparer.OrdinalIgnoreCase)) folders.Add(full);
        App.Host.SaveSettings();
        BuildGuardFolders();
        App.Host.Guard.Check();
    }

    void GuardRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string folder }) return;
        App.Host.Settings.Jiggler.BusyWatchFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
        App.Host.SaveSettings();
        BuildGuardFolders();
    }

    void Screen_Click(object sender, RoutedEventArgs e)
    {
        var p = App.Host.Settings.Jiggler;
        p.NightSkipScreens = ScreenPanel.Children.OfType<CheckBox>().Where(b => b.IsChecked != true).Select(b => (string)b.Tag).ToList();
        App.Host.SaveSettings();
    }

    void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        bool until = ModeUntil.IsChecked == true;
        ForPanel.Visibility = until ? Visibility.Collapsed : Visibility.Visible;
        UntilPanel.Visibility = until ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Refresh()
    {
        var host = App.Host;
        var now = DateTime.Now;
        var s = host.Jiggle.Snapshot();

        GuardStatus.Text = host.Guard.Describe();
        Dot.Fill = Ui.Res(s.Running ? "Accent" : "Border");
        StateText.Text = s.Running ? "Jiggling" : "Off";
        StartBtn.Content = s.Running ? "Stop" : "Start";
        StartBtn.Style = (Style)FindResource(s.Running ? "BtnBase" : "BtnPrimary");
        OptionsCard.IsEnabled = !s.Running;
        OptionsCard.Opacity = s.Running ? 0.55 : 1;

        if (s.Running)
        {
            Countdown.Text = DurationParser.Clock(s.StopAt - now);
            Countdown.Visibility = Visibility.Visible;
            string watch = !s.AutoStop && !s.NightMode ? "It will keep going even if you use the PC."
                : s.Armed ? "It stops the moment someone really uses the mouse or keyboard."
                : "Hands off: it starts watching for real input in a few seconds.";
            string last = s.LastWiggleAt is DateTime w ? $", last at {w:HH:mm:ss}" : "";
            string rearm = s.HookRearms > 0 ? $" Input watcher re-armed {s.HookRearms}x." : "";
            if (s.BlockedBy != null)
                rearm += $" Nudges are blocked right now: {s.BlockedBy} is in front and runs as administrator, and Windows doesn't let "
                    + "ordinary programs move the mouse over it. The PC is kept awake anyway, through Windows' own keep-awake request.";
            string who = (s.ManagedBy == ManagedBy.Agent ? " Started by an agent." : "") + (s.NightMode ? " Night mode is on." : "");
            Detail.Text = $"Stops at {s.StopAt:HH:mm} ({(s.StopAt.Date == now.Date ? "today" : s.StopAt.ToString("ddd"))}). "
                + $"Nudged {s.WiggleCount} time{(s.WiggleCount == 1 ? "" : "s")}{last}, every {s.IntervalSeconds}s, {(s.Visible ? "visibly" : "invisibly")}. {watch}{who}{rearm}";
        }
        else
        {
            Countdown.Visibility = Visibility.Collapsed;
            Detail.Text = s.StopReason == "not started yet"
                ? "Not keeping this PC awake. It will sleep on its normal Windows timer."
                : $"Last run {s.StopReason} at {s.StateSince:HH:mm:ss} after {s.WiggleCount} nudge{(s.WiggleCount == 1 ? "" : "s")}. Not keeping this PC awake.";
        }

        if (++_nightTick % 5 == 1)
        {
            // Counting the scripts reads the folder, so only every few seconds.
            var scripts = host.Night.LoadScripts();
            int pairs = scripts.Count(x => x.Dual);
            NightInfo.Text = $"{scripts.Count} script{(scripts.Count == 1 ? "" : "s")} ready{(pairs > 0 ? $", {pairs} of them for two screens" : "")}. Each screen plays a different one. Any real mouse or keyboard use ends it, even with the switch above off; so does Esc.";
        }

        var agents = host.Jiggle.Agents.OrderBy(a => a.AttachedAt)
            .Select(a => new AgentRow(a.Id, string.IsNullOrWhiteSpace(a.Project) ? "(no project name)" : a.Project,
                $"since {(a.AttachedAt.Date == now.Date ? a.AttachedAt.ToString("HH:mm") : a.AttachedAt.ToString("ddd HH:mm"))}  ·  {a.Id}")).ToList();
        Ui.SetRows(AgentList, agents);
        AgentsEmpty.Visibility = agents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Start_Click(object sender, RoutedEventArgs e)
    {
        var host = App.Host;
        ErrorText.Visibility = Visibility.Collapsed;
        if (host.Jiggle.Snapshot().Running) { host.Jiggle.Stop("stopped manually"); return; }

        void Fail(string message) { ErrorText.Text = message; ErrorText.Visibility = Visibility.Visible; }
        var now = DateTime.Now;
        var p = host.Settings.Jiggler;
        bool until = ModeUntil.IsChecked == true;
        DateTime stopAt;
        if (until)
        {
            if (!UntilParser.TryParse(UntilBox.Text, now, out stopAt)) { Fail("Enter the time as 24-hour HH:mm, for example 07:00."); return; }
            p.Until = UntilBox.Text.Trim();
        }
        else
        {
            if (!Ui.TryInt(HoursBox.Text, 0, 999, out int h) || !Ui.TryInt(MinutesBox.Text, 0, 999, out int m) || (h == 0 && m == 0))
            { Fail("Enter how long to run: hours and/or minutes, as whole numbers."); return; }
            stopAt = now + new TimeSpan(h, m, 0);
            p.Hours = h; p.Minutes = m;
        }
        if (!Ui.TryInt(IntervalBox.Text, 1, 3600, out int interval)) { Fail("Enter the gap between nudges in whole seconds (1 or more)."); return; }

        p.UntilMode = until;
        p.IntervalSeconds = interval;
        p.Visible = MotionVisible.IsChecked == true;
        p.AutoStop = AutoStopSwitch.IsChecked == true;
        p.NightMode = NightSwitch.IsChecked == true;
        host.SaveSettings();
        host.Jiggle.StartUser(stopAt, interval, p.Visible, p.AutoStop, 5, p.NightMode);
    }

    void NightPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!App.Host.Night.Active) App.Host.Night.Start(preview: true);
    }

    void NightFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(App.Host.Night.ScriptsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{App.Host.Night.ScriptsDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ErrorText.Text = "Could not open the folder: " + ex.Message; ErrorText.Visibility = Visibility.Visible; }
    }

    void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AgentRow row }
            && Ui.Confirm($"Disconnect \"{row.Project}\"?\n\nOnly this one session is removed. The jiggler and any other sessions are left as they are."))
            App.Host.Jiggle.Forget(row.Id);
    }
}
