using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

/// <summary>
/// Media: Jellyfin at a glance. What is playing (who, where, how far, how it is sent), this PC's network and Jellyfin's
/// load right now, what is in the library and how much room it takes (its folders and drives), Jellyfin's recent
/// activity, and the setup checks with the key HashBoard reads Jellyfin with. Everything here only reads.
/// </summary>
public partial class MediaPage : UserControl, IPage
{
    readonly MediaMeters _meters = new();
    DateTime _lastMeters, _lastSessions, _lastLibrary;
    bool _replacing, _loadingLibrary, _checking;
    string _playingSig = "", _keyNote = "";

    List<JellyfinLibrary>? _libraries;
    List<(string Label, long Count)>? _counts;
    List<JellyfinActivity>? _activity;
    JellyfinServer? _server;
    string _libraryWhy = "";
    MediaReport? _report;

    // Folder sizes are kept while HashBoard runs (a big library takes a while to count), and counted again after an hour.
    static readonly Dictionary<string, (long Bytes, int Files, bool Exists)> Sizes = new(StringComparer.OrdinalIgnoreCase);
    static DateTime? _sizesAt;
    static bool _counting;

    public MediaPage()
    {
        InitializeComponent();
        // the same Open buttons as the Services page has for it
        OpenHost.Content = HashBoard.Kit.KitUi.OpenButtons(() => MediaSetupService.JellyfinService(App.Host)?.Def.Name, () => App.Host.Watching.HomeUrl);
        MediaGuide.Reported += r => { _report = r; ShowSetup(); };
        App.Host.Watching.Changed += () => { if (IsVisible) { ShowKey(); ShowPlaying(); } };
    }

    /// <summary>Called every second while the page is shown; the slower parts keep their own pace.</summary>
    public void Refresh()
    {
        var now = DateTime.Now;
        ShowStatus();
        ShowKey();
        ShowPlaying();
        if (now - _lastMeters >= TimeSpan.FromSeconds(2)) { _lastMeters = now; ShowLoad(); }
        if (now - _lastSessions >= TimeSpan.FromSeconds(10)) { _lastSessions = now; _ = App.Host.Watching.RefreshAsync(); }
        if (now - _lastLibrary >= TimeSpan.FromMinutes(5) && !_loadingLibrary) { _lastLibrary = now; _ = LoadLibrary(); }
        if (_report == null && !_checking) _ = CheckSetup();
        if (!_counting && Folders().Count > 0 && (_sizesAt is not DateTime at || now - at > TimeSpan.FromHours(1))) _ = CountSizes();
    }

    // ------------------------------------------------------------------ Jellyfin itself

    void ShowStatus()
    {
        var rt = MediaSetupService.JellyfinService(App.Host);
        if (rt == null)
        {
            StatusDot.Fill = Ui.Res("Muted");
            StatusText.Text = "HashBoard doesn't run Jellyfin yet. Media setup finds it (or installs it) and sets it up.";
            SetupBtn.Style = Ui.Style("BtnPrimary");
            return;
        }
        string version = _server?.Version is { Length: > 0 } v ? v : _report?.Answer?.Version ?? "";
        string name = _server?.Name is { Length: > 0 } n ? n : _report?.Answer?.ServerName ?? "";
        bool up = ServiceRules.IsUp(rt.State);
        StatusDot.Fill = Ui.Res(rt.State switch
        {
            ServiceState.Running => "Accent", ServiceState.Crashed => "Danger",
            ServiceState.Starting or ServiceState.Unhealthy or ServiceState.Restarting or ServiceState.Stopping => "Warn", _ => "Muted",
        });
        StatusText.Text = up
            ? $"Jellyfin{(version.Length > 0 ? " " + version : "")}{(name.Length > 0 ? $" (\"{name}\")" : "")} is running"
              + (rt.StartedAt is DateTime st ? $", up {ServiceRules.Uptime(DateTime.Now - st)}" : "") + $"  ·  port {App.Host.Watching.JellyfinPort}  ·  service \"{rt.Def.Name}\""
            : $"Jellyfin is {ServiceRules.StateText(rt.State).ToLowerInvariant()}. Start it on the Services page (service \"{rt.Def.Name}\").";
        bool needsSetup = _report != null && MediaSetup.Rows(_report).Any(r => r.State == SetupState.Bad);
        SetupBtn.Style = Ui.Style(needsSetup ? "BtnPrimary" : "BtnBase");     // never null: that drops the theme and shows a plain Windows button
    }

    void Setup_Click(object sender, RoutedEventArgs e) => SetupWindow.Open(App.Host.Setup.Find("media"), Window.GetWindow(this));

    // ------------------------------------------------------------------ the key

    void ShowKey()
    {
        var w = App.Host.Watching;
        var cfg = App.Host.Settings.Jellyfin;
        bool haveService = MediaSetupService.JellyfinService(App.Host) != null;
        bool needKey = !w.HasKey || cfg.KeyRejected || _replacing;
        KeyCard.Visibility = needKey && haveService ? Visibility.Visible : Visibility.Collapsed;
        KeyIntro.Text = (cfg.KeyRejected && w.HasKey ? $"Jellyfin turned down the saved key (ending in ...{cfg.KeyHint}), so HashBoard can't see what's playing. " : "")
            + "Jellyfin needs to give HashBoard a key. Press the green button, sign in to Jellyfin, press + (new key), name it HashBoard, then copy the key and paste it here. "
            + "The key stays encrypted on this PC and is never shown. Signing in to Jellyfin stays yours: HashBoard never handles its password.";
        CancelKeyBtn.Visibility = _replacing && w.HasKey && !cfg.KeyRejected ? Visibility.Visible : Visibility.Collapsed;
        KeyText.Foreground = Ui.Res(cfg.KeyRejected ? "Warn" : "Text");
        KeyText.Text = !w.HasKey ? "HashBoard has no Jellyfin key yet."
            : cfg.KeyRejected ? $"Jellyfin turned down HashBoard's key (ending in ...{cfg.KeyHint})."
            : $"HashBoard's Jellyfin key: ending in ...{cfg.KeyHint}{(cfg.KeySaved is DateTime d ? $", saved {d:d MMM}" : "")}, kept encrypted on this PC." + (_keyNote.Length > 0 ? " " + _keyNote : "");
        ReplaceKeyBtn.Visibility = ForgetKeyBtn.Visibility = w.HasKey ? Visibility.Visible : Visibility.Collapsed;
    }

    void KeyError_(string? text)
    {
        KeyError.Text = text ?? "";
        KeyError.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void KeysPage_Click(object sender, RoutedEventArgs e) => Ui.Open(App.Host.Watching.KeysPageUrl);

    async void SaveKey_Click(object sender, RoutedEventArgs e) => await SaveKey();

    /// <summary>Saves the pasted key and asks Jellyfin with it straight away (the Save key button).</summary>
    public async Task SaveKey()
    {
        var key = KeyBox.Password.Trim();
        if (JellyfinWatch.KeyProblem(key) is string bad) { KeyError_(bad); return; }
        string answer;
        try { answer = await App.Host.Watching.SaveKey(key); }
        catch (Exception ex) { KeyError_("The key couldn't be saved: " + ex.Message); return; }
        KeyBox.Clear();
        bool rejected = App.Host.Settings.Jellyfin.KeyRejected;
        KeyError_(rejected ? answer : null);
        _keyNote = rejected ? "" : answer;
        _replacing = false;
        _playingSig = "";
        _lastLibrary = DateTime.MinValue;
        Refresh();
    }

    void CancelKey_Click(object sender, RoutedEventArgs e) { _replacing = false; KeyBox.Clear(); KeyError_(null); ShowKey(); }
    void ReplaceKey_Click(object sender, RoutedEventArgs e) { _replacing = true; _keyNote = ""; ShowKey(); KeyCard.BringIntoView(); KeyBox.Focus(); }

    void ForgetKey_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Forget HashBoard's Jellyfin key?\n\nHashBoard stops seeing what's playing. The key still works in Jellyfin until you delete it there (Dashboard > API Keys).")) return;
        App.Host.Watching.ForgetKey();
        _keyNote = "";
        Refresh();
    }

    // ------------------------------------------------------------------ now playing

    void ShowPlaying()
    {
        var w = App.Host.Watching;
        var now = w.Now(DateTime.Now);
        var sig = now.Known + "|" + now.Why + "|" + string.Join("|", now.Streams.Select(s => JellyfinWatch.Line(s) + s.Method + s.Bitrate + (s.Fraction is double f ? Math.Round(f * 1000) : -1)));
        if (sig == _playingSig) return;
        _playingSig = sig;
        PlayingPanel.Children.Clear();
        if (!now.Known)
        {
            PlayingPanel.Children.Add(Ui.Muted("HashBoard can't see what's playing: " + (w.NotReady ?? (now.Why.Length > 0 ? now.Why : "it hasn't asked Jellyfin yet")).TrimEnd('.') + ".", 8));
            return;
        }
        if (now.Streams.Count == 0) { PlayingPanel.Children.Add(Ui.Muted("Nobody is watching right now.", 8)); return; }
        foreach (var s in now.Streams)
        {
            var box = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            box.Children.Add(new TextBlock { Text = s.Title, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
            var meta = new List<string> { JellyfinWatch.Who(s) };
            if (s.Client.Length > 0 && s.Client != s.Device) meta.Add(s.Client);
            if (s.Method.Length > 0) meta.Add(s.Method);
            if (s.Bitrate is long b) meta.Add(JellyfinWatch.Rate(b / 8.0));
            if (s.Paused) meta.Add("paused");
            box.Children.Add(new TextBlock { Text = string.Join("  ·  ", meta), Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            if (s.Fraction is double f) box.Children.Add(Bar(f, $"{f * 100:0}%", s.Paused));
            PlayingPanel.Children.Add(box);
        }
    }

    /// <summary>A thin progress bar with its number beside it.</summary>
    static FrameworkElement Bar(double fraction, string label, bool dim)
    {
        var grid = new Grid { Height = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, fraction), GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1 - fraction), GridUnitType.Star) });
        var done = new Border { Background = Ui.Res(dim ? "Muted" : "Accent"), CornerRadius = new CornerRadius(3) };
        var rest = new Border { Background = Ui.Res("Field"), CornerRadius = new CornerRadius(3) };
        Grid.SetColumn(rest, 1);
        grid.Children.Add(done);
        grid.Children.Add(rest);
        var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var text = new TextBlock { Text = label, Style = Ui.Style("MutedText"), Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(text, Dock.Right);
        line.Children.Add(text);
        grid.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(grid);
        return line;
    }

    // ------------------------------------------------------------------ right now: network and load

    void ShowLoad()
    {
        var net = _meters.Network();
        var procs = _meters.Processes();
        LoadPanel.Children.Clear();
        if (net.Count == 0) LoadPanel.Children.Add(Row("Network", "measuring...", muted: true));
        foreach (var n in net)
            LoadPanel.Children.Add(Row(n.Name, $"up {JellyfinWatch.Rate(n.UpPerSecond)}    down {JellyfinWatch.Rate(n.DownPerSecond)}"));
        if (!procs.Any(p => p.Name == "Jellyfin")) LoadPanel.Children.Add(Row("Jellyfin", "not running", muted: true));
        foreach (var p in procs)
            LoadPanel.Children.Add(Row(p.Name, $"{p.CpuPercent:0}% CPU    {JellyfinWatch.Size(p.MemoryBytes)} memory" + (p.Count > 1 ? $"    ({p.Count} running)" : "")));
    }

    static FrameworkElement Row(string label, string value, bool muted = false, Brush? brush = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var l = new TextBlock { Text = label, Width = 170, Style = Ui.Style("MutedText"), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(l, Dock.Left);
        row.Children.Add(l);
        var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
        if (muted) v.Style = Ui.Style("MutedText");
        if (brush != null) v.Foreground = brush;
        row.Children.Add(v);
        return row;
    }

    // ------------------------------------------------------------------ the library and the activity log

    async Task LoadLibrary()
    {
        _loadingLibrary = true;
        try
        {
            var w = App.Host.Watching;
            T? Parse<T>(int code, string body, Func<string, T> parse) where T : class
            {
                if (code == 0) { _libraryWhy = body; return null; }
                if (code != 200) { _libraryWhy = $"Jellyfin answered {code}"; return null; }
                try { return parse(body); } catch (Exception) { _libraryWhy = "Jellyfin's answer couldn't be read"; return null; }
            }
            _libraryWhy = "";
            var (c1, b1) = await w.GetAsync("/Library/VirtualFolders");
            _libraries = Parse(c1, b1, JellyfinWatch.ParseLibraries) ?? _libraries;
            var (c2, b2) = await w.GetAsync("/Items/Counts");
            _counts = Parse(c2, b2, JellyfinWatch.ParseCounts) ?? _counts;
            var (c3, b3) = await w.GetAsync("/System/ActivityLog/Entries?startIndex=0&limit=12");
            _activity = Parse(c3, b3, JellyfinWatch.ParseActivity) ?? _activity;
            var (c4, b4) = await w.GetAsync("/System/Info");
            _server = Parse(c4, b4, JellyfinWatch.ParseServer) ?? _server;
        }
        finally { _loadingLibrary = false; }
        ShowLibrary();
        ShowActivity();
    }

    /// <summary>Every folder the page counts: the libraries' folders, then Jellyfin's own.</summary>
    List<string> Folders()
    {
        var list = new List<string>();
        if (_libraries != null) list.AddRange(_libraries.SelectMany(l => l.Folders));
        if (_server != null) list.AddRange(new[] { _server.Data, _server.Cache, _server.Logs, _server.Transcodes }.Where(p => p.Length > 0));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    void ShowLibrary()
    {
        LibraryPanel.Children.Clear();
        CountsText.Text = _counts is { Count: > 0 } c ? string.Join("  ·  ", c.Select(x => $"{x.Count:N0} {x.Label}")) : "";
        CountsText.Visibility = CountsText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_libraries == null)
        {
            LibraryPanel.Children.Add(Ui.Muted(_loadingLibrary || _libraryWhy.Length == 0 ? "Asking Jellyfin..." : $"HashBoard can't read the library: {_libraryWhy.TrimEnd('.')}.", 8));
            SizesText.Text = "";
            return;
        }
        if (_libraries.Count == 0) LibraryPanel.Children.Add(Ui.Muted("Jellyfin has no libraries yet (Jellyfin: Dashboard > Libraries).", 8));
        foreach (var lib in _libraries)
        {
            var head = new TextBlock { Margin = new Thickness(0, 14, 0, 0), TextWrapping = TextWrapping.Wrap };
            head.Inlines.Add(new System.Windows.Documents.Run(lib.Name) { FontWeight = FontWeights.SemiBold });
            head.Inlines.Add(new System.Windows.Documents.Run("   " + lib.Kind) { Foreground = Ui.Res("Muted") });
            LibraryPanel.Children.Add(head);
            if (lib.Folders.Count == 0) LibraryPanel.Children.Add(Ui.Muted("no folders", 4));
            foreach (var f in lib.Folders) LibraryPanel.Children.Add(FolderRow(f, f));
        }
        if (_server != null)
        {
            LibraryPanel.Children.Add(new TextBlock { Text = "Jellyfin's own folders", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 0) });
            foreach (var (label, path) in new[] { ("Settings and database", _server.Data), ("Cache", _server.Cache), ("Logs", _server.Logs), ("Converting (temporary)", _server.Transcodes) })
                if (path.Length > 0) LibraryPanel.Children.Add(FolderRow(path, label));
        }

        var drives = Folders().Select(f => (Root: System.IO.Path.GetPathRoot(f) ?? "", Space: MediaMeters.Drive(f)))
            .Where(d => d.Root.Length > 0 && d.Space != null).GroupBy(d => d.Root, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(d => $"{d.Root.TrimEnd('\\')} {JellyfinWatch.Size(d.Space!.Value.Free)} free of {JellyfinWatch.Size(d.Space.Value.Total)}");
        string drivesLine = string.Join("  ·  ", drives);
        SizesText.Text = (_counting ? "Counting folder sizes (a big library takes a moment)..." : _sizesAt is DateTime at ? $"Sizes counted at {at:HH:mm}." : "")
            + (drivesLine.Length > 0 ? "\nDrives: " + drivesLine : "");
        RecountBtn.IsEnabled = !_counting;
    }

    /// <summary>A folder with its size and number of files once counted. Shown with a label, or the folder itself.</summary>
    static FrameworkElement FolderRow(string path, string label)
    {
        string size = Sizes.TryGetValue(path, out var s) ? (s.Exists ? $"{JellyfinWatch.Size(s.Bytes)}  ·  {s.Files:N0} file{(s.Files == 1 ? "" : "s")}" : "not found") : "";
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var right = new TextBlock { Text = size, Style = Ui.Style("MutedText"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        if (s.Exists == false && Sizes.ContainsKey(path)) right.Foreground = Ui.Res("Warn");
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        var left = new TextBlock { TextWrapping = TextWrapping.Wrap, ToolTip = path };
        if (label != path)
        {
            left.Inlines.Add(new System.Windows.Documents.Run(label + "   "));
            left.Inlines.Add(new System.Windows.Documents.Run(path) { Foreground = Ui.Res("Muted") });
        }
        else left.Text = path;
        row.Children.Add(left);
        return row;
    }

    async Task CountSizes()
    {
        var folders = Folders();
        if (_counting || folders.Count == 0) return;
        _counting = true;
        ShowLibrary();
        try
        {
            var results = await Task.Run(() => folders.Select(f => (f, MediaMeters.FolderSize(f, CancellationToken.None))).ToList());
            foreach (var (f, r) in results) Sizes[f] = r;
            _sizesAt = DateTime.Now;
        }
        finally { _counting = false; }
        ShowLibrary();
    }

    void Recount_Click(object sender, RoutedEventArgs e) { if (!_counting) _ = CountSizes(); }

    /// <summary>Screen check: counts now (after any count already going) and waits for it.</summary>
    public async Task CountSizesNow()
    {
        while (_counting) await Task.Delay(50);
        await CountSizes();
    }

    /// <summary>Screen check: asks Jellyfin for the library and the activity log now.</summary>
    public Task LoadLibraryNow() { _lastLibrary = DateTime.Now; return LoadLibrary(); }

    void ShowActivity()
    {
        ActivityPanel.Children.Clear();
        if (_activity == null) { ActivityPanel.Children.Add(Ui.Muted(_libraryWhy.Length > 0 ? $"HashBoard can't read Jellyfin's activity: {_libraryWhy.TrimEnd('.')}." : "Asking Jellyfin...", 8)); return; }
        if (_activity.Count == 0) { ActivityPanel.Children.Add(Ui.Muted("Nothing yet.", 8)); return; }
        var today = DateTime.Now.Date;
        foreach (var a in _activity.Take(10))
            ActivityPanel.Children.Add(Row(a.At.Date == today ? a.At.ToString("HH:mm") : a.At.ToString("ddd d MMM HH:mm"), a.Text, brush: a.Warning ? Ui.Res("Warn") : null));
    }

    // ------------------------------------------------------------------ setup

    async Task CheckSetup()
    {
        _checking = true;
        CheckBtn.IsEnabled = false;
        if (_report == null) { SetupPanel.Children.Clear(); SetupPanel.Children.Add(Ui.Muted("Checking Jellyfin, its service, the firewall, the network and Tailscale...", 8)); }
        try { _report = await MediaSetupService.CheckAsync(App.Host); }
        catch (Exception ex) { SetupPanel.Children.Clear(); SetupPanel.Children.Add(Ui.Muted("The check stopped: " + ex.Message, 8)); return; }
        finally { _checking = false; CheckBtn.IsEnabled = true; }
        ShowSetup();
        ShowStatus();
    }

    /// <summary>Shows a setup report (a real check's, or the screen check's made-up one).</summary>
    public void ShowSetupReport(MediaReport r) { _report = r; ShowSetup(); }

    void ShowSetup()
    {
        if (_report == null) return;
        SetupPanel.Children.Clear();
        foreach (var row in MediaSetup.Rows(_report))
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9, Margin = new Thickness(0, 5, 12, 0), VerticalAlignment = VerticalAlignment.Top,
                Fill = Ui.Res(row.State switch { SetupState.Ok => "Accent", SetupState.Warn => "Warn", SetupState.Bad => "Danger", _ => "Muted" }),
            };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = row.Title, TextWrapping = TextWrapping.Wrap });
            if (row.State is SetupState.Bad or SetupState.Warn && row.Detail.Length > 0)
                text.Children.Add(new TextBlock { Text = row.Detail, Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(dot, Dock.Left);
            line.Children.Add(dot);
            line.Children.Add(text);
            SetupPanel.Children.Add(line);
        }
    }

    void Check_Click(object sender, RoutedEventArgs e) { if (!_checking) _ = CheckSetup(); }
}
