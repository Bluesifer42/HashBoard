using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HashBoard.Core;
using HashBoard.Services;
using Microsoft.Win32;

namespace HashBoard.Pages;

/// <summary>
/// Media server setup: the checks, a button for each fix HashBoard can do itself, the admin steps behind one Windows
/// prompt (with the exact commands to look at first), and what to do on phones, tablets and TVs.
/// </summary>
public partial class MediaSetupWindow : Window
{
    MediaReport? _report;
    bool _tidyOld = true;
    readonly HashSet<int> _makePrivate = new();

    /// <summary>The one open setup window (hb media open brings it up again).</summary>
    public static MediaSetupWindow? Current { get; private set; }

    /// <summary>Screen check: the window shows a made-up report and its buttons do nothing real.</summary>
    public bool Pretend { get; init; }

    public MediaSetupWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => { ShowWatching(); if (_report == null && !Pretend) await Recheck(); };
        App.Host.Watching.Changed += ShowWatching;
        Closed += (_, _) => { App.Host.Watching.Changed -= ShowWatching; if (Current == this) Current = null; };
    }

    public static void Open(Window? owner)
    {
        if (Current != null)
        {
            if (Current.WindowState == WindowState.Minimized) Current.WindowState = WindowState.Normal;
            Current.Activate();
            return;
        }
        Current = new MediaSetupWindow();
        if (owner is { IsVisible: true }) Current.Owner = owner;
        else Current.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Current.Height = Math.Min(820, SystemParameters.WorkArea.Height - 40);
        Current.Show();
    }

    public async Task Recheck()
    {
        RecheckBtn.IsEnabled = false;
        CheckedText.Text = "Checking...";
        try { ShowReport(await MediaSetupService.CheckAsync(App.Host)); }
        catch (Exception ex) { CheckedText.Text = "The check stopped: " + ex.Message; }
        finally { RecheckBtn.IsEnabled = true; }
    }

    /// <summary>Shows a report (the checks' result, or a made-up one in the screen check).</summary>
    public void ShowReport(MediaReport r)
    {
        _report = r;
        CheckedText.Text = $"checked at {r.CheckedAt:HH:mm:ss}";
        ShowChecks(r);
        ShowAdmin(r);
        ShowPhones(r);
    }

    public IReadOnlyList<AdminStep> Steps => _report == null ? Array.Empty<AdminStep>() : MediaSetup.AdminSteps(_report, _tidyOld, _makePrivate);

    // ------------------------------------------------------------------ the checks

    void ShowChecks(MediaReport r)
    {
        ChecksPanel.Children.Clear();
        foreach (var row in MediaSetup.Rows(r))
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, Margin = new Thickness(0, 5, 12, 0), VerticalAlignment = VerticalAlignment.Top,
                Fill = Ui.Res(row.State switch { SetupState.Ok => "Accent", SetupState.Warn => "Warn", SetupState.Bad => "Danger", _ => "Muted" }),
            };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = row.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (row.Detail.Length > 0) text.Children.Add(new TextBlock { Text = row.Detail, Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            if (row.Actions.Length > 0)
            {
                var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var act in row.Actions)
                {
                    var b = new Button { Content = Label(act), Tag = act, Margin = new Thickness(0, 0, 8, 0) };
                    b.Click += Action_Click;
                    buttons.Children.Add(b);
                }
                text.Children.Add(buttons);
            }
            var line = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(dot, Dock.Left);
            line.Children.Add(dot);
            line.Children.Add(text);
            ChecksPanel.Children.Add(line);
        }
    }

    static string Label(MediaAction a) => a switch
    {
        MediaAction.GetJellyfin => "Open jellyfin.org",
        MediaAction.InstallZip => "Install from the .zip...",
        MediaAction.SetUpService => "Set it up",
        MediaAction.AutoStartService => "Start it with HashBoard",
        MediaAction.StartService => "Start it",
        MediaAction.OpenJellyfin => "Open Jellyfin",
        MediaAction.TurnOnSignIn => "Turn it on",
        MediaAction.GetTailscale => "Get Tailscale",
        MediaAction.OpenTailscale => "Open Tailscale",
        _ => a.ToString(),
    };

    async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaAction act } || _report is not { } r || Pretend) return;
        var host = App.Host;
        string? error = null;
        try
        {
            switch (act)
            {
                case MediaAction.GetJellyfin: MediaSetupService.OpenUrl(MediaSetupService.JellyfinDownloads); return;
                case MediaAction.GetTailscale: MediaSetupService.OpenUrl(MediaSetupService.TailscaleDownloads); return;
                case MediaAction.OpenTailscale: MediaSetupService.OpenTailscale(); return;
                case MediaAction.OpenJellyfin: MediaSetupService.OpenUrl($"http://localhost:{r.Port}"); return;
                case MediaAction.InstallZip:
                {
                    var d = new OpenFileDialog { Title = "The Jellyfin .zip you downloaded (Windows, portable)", Filter = "Zip files (*.zip)|*.zip" };
                    if (d.ShowDialog(this) != true) return;
                    var target = MediaSetupService.DefaultBase;
                    if (!Ui.Confirm($"Unpack Jellyfin into {target}\\server and let HashBoard run it?\n\nIts settings and library database go in {target}\\data. Your films and shows stay where they are: you point Jellyfin at them in its first-run setup."))
                        return;
                    var (exe, err) = MediaSetupService.InstallFromZip(d.FileName, target);
                    error = err ?? MediaSetupService.SetUpService(host, exe!, r.Port);
                    break;
                }
                case MediaAction.SetUpService: error = MediaSetupService.SetUpService(host, r.JellyfinExe!, r.Port); break;
                case MediaAction.AutoStartService: error = MediaSetupService.AutoStartService(host); break;
                case MediaAction.StartService: error = MediaSetupService.StartService(host); break;
                case MediaAction.TurnOnSignIn: Autostart.Set(true); break;
            }
        }
        catch (Exception ex) { error = ex.Message; }
        ActionError.Text = error ?? "";
        ActionError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        if (act is MediaAction.SetUpService or MediaAction.StartService or MediaAction.InstallZip) await Task.Delay(4000);   // give Jellyfin a moment to answer
        await Recheck();
    }

    // ------------------------------------------------------------------ the admin steps

    void ShowAdmin(MediaReport r)
    {
        AdminOptions.Children.Clear();
        if (MediaSetup.OldRules(r.Rules).Count > 0)
        {
            var tidy = new CheckBox { Style = Ui.Style("Switch"), IsChecked = _tidyOld, Margin = new Thickness(0, 10, 0, 0),
                Content = "Also remove the older Jellyfin rules (HashBoard's rules replace them)" };
            tidy.Click += (_, _) => { _tidyOld = tidy.IsChecked == true; ShowAdminList(); };
            AdminOptions.Children.Add(tidy);
        }
        foreach (var net in r.Networks.Where(n => n.IsPublic && !n.Alias.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)))
        {
            var box = new CheckBox { Style = Ui.Style("Switch"), IsChecked = _makePrivate.Contains(net.Index), Margin = new Thickness(0, 10, 0, 0),
                Content = $"\"{net.Name}\" ({net.Alias}) is my home network: make it private" };
            box.Click += (_, _) => { if (box.IsChecked == true) _makePrivate.Add(net.Index); else _makePrivate.Remove(net.Index); ShowAdminList(); };
            AdminOptions.Children.Add(box);
        }
        ShowAdminList();
    }

    void ShowAdminList()
    {
        var steps = Steps;
        AdminList.Children.Clear();
        if (steps.Count == 0)
            AdminList.Children.Add(Ui.Muted("Nothing here needs admin rights now.", 8));
        foreach (var s in steps)
            AdminList.Children.Add(new TextBlock { Text = "•  " + s.What, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        AdminBtn.IsEnabled = steps.Count > 0;
        ScriptBtn.IsEnabled = steps.Count > 0;
        ScriptBox.Text = steps.Count > 0 ? MediaSetup.AdminScript(steps, @"%TEMP%\hashboard-media-setup-<time>.txt") : "";
        if (steps.Count == 0) ScriptBox.Visibility = Visibility.Collapsed;
    }

    void Script_Click(object sender, RoutedEventArgs e)
    {
        ScriptBox.Visibility = ScriptBox.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        ScriptBtn.Content = ScriptBox.Visibility == Visibility.Visible ? "Hide the commands" : "Show the commands";
    }

    async void Admin_Click(object sender, RoutedEventArgs e)
    {
        var steps = Steps;
        if (steps.Count == 0 || Pretend) return;
        AdminBtn.IsEnabled = false;
        AdminResult.Visibility = Visibility.Visible;
        AdminResult.Foreground = Ui.Res("Text");
        AdminResult.Text = "Waiting for the Windows prompt (it may be blinking in the taskbar)...";
        var (ran, lines, message) = await MediaSetupService.RunAdminAsync(steps);
        AdminResult.Text = message + (lines.Count > 0 ? "\n" + string.Join("\n", lines) : "");
        AdminResult.Foreground = Ui.Res(!ran || lines.Any(l => l.StartsWith("FAIL")) ? "Warn" : "Accent");
        if (ran) App.Host.Notifier.Add("media", "Media setup: the admin steps ran", message, toast: false);
        await Recheck();
    }

    // ------------------------------------------------------------------ phones, tablets and TVs

    void ShowPhones(MediaReport r)
    {
        PhonesPanel.Children.Clear();
        var (home, anywhere) = MediaSetup.Addresses(r);
        void Address(string label, IReadOnlyList<string> urls)
        {
            if (urls.Count == 0) return;
            PhonesPanel.Children.Add(new TextBlock { Text = label, Style = Ui.Style("Label"), Margin = new Thickness(0, 12, 0, 2) });
            foreach (var u in urls)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
                var copy = Ui.Ghost("Copy", (_, _) => Ui.Copy(u));
                DockPanel.SetDock(copy, Dock.Right);
                row.Children.Add(copy);
                row.Children.Add(new TextBox { Text = u, Style = Ui.Style("Selectable"), FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center });
                PhonesPanel.Children.Add(row);
            }
        }
        Address("AT HOME, ON YOUR OWN NETWORK", home);
        Address("ANYWHERE, WITH TAILSCALE ON", anywhere);
        if (home.Count + anywhere.Count == 0) PhonesPanel.Children.Add(Ui.Muted("The addresses show here once Jellyfin and Tailscale are set up.", 10));

        string name = r.Answer?.ServerName is { Length: > 0 } n ? n : "your Jellyfin server";
        var steps = new[]
        {
            "Phone or tablet: install Tailscale from the app store and sign in with the same account as this PC (needed away from home), then install the Jellyfin app and add the server with an address above.",
            "Fire TV, Android TV, Google TV: install the Jellyfin app; at home it finds the server by itself.",
            $"A TV without the Jellyfin app: look for \"{name}\" in its media or DLNA sources (at home only).",
            "Before using it away from home, make sure Jellyfin's admin password is your own (Jellyfin: Dashboard > Users). HashBoard never handles it.",
        };
        for (int i = 0; i < steps.Length; i++)
            PhonesPanel.Children.Add(new TextBlock { Text = $"{i + 1}.  {steps[i]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, i == 0 ? 14 : 6, 0, 0) });

        var qrUrl = anywhere.FirstOrDefault() ?? home.FirstOrDefault();
        QrPanel.Visibility = qrUrl == null ? Visibility.Collapsed : Visibility.Visible;
        if (qrUrl != null)
        {
            QrImg.Source = QrImage.Render(QrCode.Encode(qrUrl), 4);
            QrText.Text = anywhere.Count > 0 ? "Scan with the phone's camera: the anywhere address" : "Scan with the phone's camera: the home address";
        }
    }

    public bool HasQr => QrPanel.Visibility == Visibility.Visible && QrImg.Source != null;

    // ------------------------------------------------------------------ who's watching

    public void ShowWatching()
    {
        var w = App.Host.Watching;
        var cfg = App.Host.Settings.Jellyfin;
        var now = w.Now(DateTime.Now);
        WatchList.Children.Clear();
        if (now.Known)
        {
            if (now.Streams.Count == 0) WatchList.Children.Add(Ui.Muted(JellyfinWatch.Summary(now.Streams) + (now.Why.Length > 0 ? $" ({now.Why})." : "."), 6));
            foreach (var s in now.Streams)
                WatchList.Children.Add(new TextBlock
                {
                    Text = "•  " + JellyfinWatch.Line(s) + (s.Fraction is double f ? $"  ({f * 100:0}%)" : "") + (s.Transcoding ? ", transcoding" : ""),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                });
        }
        WatchKeyText.Foreground = Ui.Res(cfg.KeyRejected ? "Warn" : "Text");
        WatchKeyText.Text = !w.HasKey ? "No key saved yet, so HashBoard can't see who is watching."
            : cfg.KeyRejected ? $"Jellyfin turned down the saved key (ending in ...{cfg.KeyHint}). Make a new one and save it here."
            : $"A key ending in ...{cfg.KeyHint} is saved{(cfg.KeySaved is DateTime d ? $" (since {d:d MMM})" : "")}."
              + (!now.Known && w.NotReady == null && now.Why.Length > 0 ? $" Right now HashBoard can't tell: {now.Why}." : "");
        WatchForgetBtn.Visibility = w.HasKey ? Visibility.Visible : Visibility.Collapsed;
    }

    void WatchError_(string? text)
    {
        WatchError.Text = text ?? "";
        WatchError.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    async void WatchSave_Click(object sender, RoutedEventArgs e) => await SaveWatchKey();

    /// <summary>Saves the pasted key, then asks Jellyfin with it straight away (the Save key button).</summary>
    public async Task SaveWatchKey()
    {
        var key = WatchKeyBox.Password.Trim();
        if (JellyfinWatch.KeyProblem(key) is string bad) { WatchError_(bad); return; }
        string answer;
        try { answer = await App.Host.Watching.SaveKey(key); }
        catch (Exception ex) { WatchError_("The key couldn't be saved: " + ex.Message); return; }
        WatchKeyBox.Clear();
        WatchError_(App.Host.Settings.Jellyfin.KeyRejected ? answer : null);
        ShowWatching();
        if (!App.Host.Settings.Jellyfin.KeyRejected) WatchKeyText.Text += " " + answer;
    }

    void WatchForget_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Forget the saved Jellyfin key?\n\nHashBoard stops seeing who is watching. The key still works in Jellyfin until you delete it there (Dashboard > API Keys).")) return;
        App.Host.Watching.ForgetKey();
        WatchError_(null);
        ShowWatching();
    }

    void WatchOpen_Click(object sender, RoutedEventArgs e)
    {
        if (Pretend) return;
        int port = MediaSetupService.JellyfinService(App.Host) is { } rt && ServiceRules.Port(rt.Def) is > 0 and var p ? p : _report?.Port ?? 8096;
        MediaSetupService.OpenUrl($"http://localhost:{port}");
    }

    void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not (Button or TextBox)) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Recheck_Click(object sender, RoutedEventArgs e) => _ = Recheck();
}
