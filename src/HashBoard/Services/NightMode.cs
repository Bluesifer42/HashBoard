using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// One monitor's night-mode screen: black, borderless, on top of everything, with green monospace text.
/// It is also the "surface" the script player draws on. Margins and font size come from the window's
/// real size, so portrait and landscape monitors both look right.
/// </summary>
public sealed class NightOverlay : Window, INightSurface
{
    static readonly FontFamily Mono = new("Consolas");
    static readonly Dictionary<string, Brush> Brushes = new();

    static Brush Paint(string hex)
    {
        if (!Brushes.TryGetValue(hex, out var b))
        {
            b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            Brushes[hex] = b;
        }
        return b;
    }

    readonly Grid _root = new() { Background = System.Windows.Media.Brushes.Black };
    readonly ScrollViewer _scroll;
    readonly StackPanel _dialog = new();
    StackPanel _panel;
    int _maxLines = 300;
    double _fontSize = 18;
    TextBlock? _mapBase, _mapOver;

    /// <summary>The monitor's bounds in real pixels.</summary>
    public System.Drawing.Rectangle Bounds { get; }
    public bool IsPrimary { get; }
    public double Aspect => Bounds.Height == 0 ? 1 : Bounds.Width / (double)Bounds.Height;
    public int Cols { get; private set; } = 120;
    public FrameworkElement RootElement => _root;
    public int LineCount => _dialog.Children.Count + (ReferenceEquals(_panel, _dialog) ? 0 : _panel.Children.Count);
    public bool InMap => _mapBase != null;

    public NightOverlay(System.Drawing.Rectangle bounds, bool isPrimary, bool offScreen)
    {
        Bounds = bounds;
        IsPrimary = isPrimary;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = System.Windows.Media.Brushes.Black;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = !offScreen;
        Cursor = Cursors.None;
        Title = "HashBoard night mode";
        WindowStartupLocation = WindowStartupLocation.Manual;
        // A first guess in WPF units (exact at 100% scaling); Place() then pins the exact pixels.
        Left = offScreen ? -20000 : bounds.Left;
        Top = offScreen ? -20000 : bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;

        _panel = _dialog;
        _scroll = new ScrollViewer
        {
            Background = System.Windows.Media.Brushes.Transparent,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Margin = new Thickness(120, 80, 120, 80),
            Focusable = false,
            Content = _dialog,
        };
        _root.Children.Add(_scroll);
        Content = _root;
        SizeChanged += (_, _) => Relayout();
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>Pins the window to its monitor's exact pixels, whatever the scaling, rotation or position.</summary>
    public void Place()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            const uint SWP_NOACTIVATE = 0x0010;
            SetWindowPos(hwnd, new IntPtr(-1), Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height, SWP_NOACTIVATE);
        }
        catch (Exception ex) { Log.Write("night overlay placement failed: " + ex.Message); }
    }

    /// <summary>Where the window really is, in pixels (for the self-check).</summary>
    public System.Drawing.Rectangle ActualPixels()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        return hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var r)
            ? System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : System.Drawing.Rectangle.Empty;
    }

    /// <summary>Margins, font size and how many characters fit, from the window's actual size.</summary>
    public void Relayout()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        bool portrait = h > w;
        // 18pt on a screen whose short side is 1080; scale with the short side so a portrait 1080x1920 matches.
        double font = Math.Clamp(Math.Round(Math.Min(w, h) / 60.0), 13, 28);
        double hm = Math.Round(w * (portrait ? 0.06 : 0.0625));
        double vm = Math.Round(h * (portrait ? 0.05 : 0.074));
        _scroll.Margin = new Thickness(hm, vm, hm, vm);
        _fontSize = font;
        Cols = (int)Math.Floor((w - 2 * hm) / (font * 0.55));       // Consolas is about 0.55em wide
        foreach (var child in _dialog.Children.OfType<TextBlock>()) child.FontSize = font;
        if (!ReferenceEquals(_panel, _dialog))
            foreach (var child in _panel.Children.OfType<TextBlock>()) child.FontSize = font;
    }

    // ------------------------------------------------------------ INightSurface
    public object AddLine(NightColor color, bool wrap)
    {
        var tb = new TextBlock
        {
            FontFamily = Mono, FontSize = _fontSize,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Margin = new Thickness(0, 0, 0, Math.Round(_fontSize / 3)),
            Foreground = Paint(color switch { NightColor.Dialog => "#33ff66", NightColor.User => "#7ee0e0", _ => "#5fae5f" }),
        };
        while (_panel.Children.Count >= _maxLines) _panel.Children.RemoveAt(0);
        _panel.Children.Add(tb);
        return tb;
    }

    public void SetText(object line, string text) { if (line is TextBlock tb) tb.Text = text; }

    public void ScrollToBottom() => _scroll.ScrollToBottom();

    public void Clear()
    {
        if (_mapBase != null)
        {
            _scroll.Content = _dialog;
            _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            _panel = _dialog;
            _maxLines = 300;
            _mapBase = _mapOver = null;
        }
        _dialog.Children.Clear();
    }

    /// <summary>The map view: two stacked monospace layers scaled to fit the screen, with a six-line log underneath.</summary>
    public void EnterMap()
    {
        if (_mapBase != null) return;
        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;       // so the map gets a real height to fit
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        TextBlock Layer(string hex) => new() { FontFamily = Mono, FontSize = 16, TextWrapping = TextWrapping.NoWrap, Foreground = Paint(hex) };
        _mapBase = Layer("#2f9e4f");
        _mapOver = Layer("#c8ffd4");
        var layers = new Grid();
        layers.Children.Add(_mapBase);
        layers.Children.Add(_mapOver);
        var box = new Viewbox { Stretch = Stretch.Uniform, Child = layers };
        var log = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetRow(box, 0);
        Grid.SetRow(log, 1);
        grid.Children.Add(box);
        grid.Children.Add(log);
        _dialog.Children.Clear();
        _panel = log;
        _maxLines = 6;
        _scroll.Content = grid;
    }

    public void SetMap(string baseText, string overText)
    {
        if (_mapBase == null || _mapOver == null) return;
        _mapBase.Text = baseText;
        _mapOver.Text = overText;
    }
}

/// <summary>Runs night mode: one overlay per monitor, a player choosing and typing the scripts, 40 steps a second.</summary>
public sealed class NightModeService
{
    readonly AppHost _host;
    readonly List<NightOverlay> _windows = new();
    NightDirector? _director;
    DispatcherTimer? _timer;
    bool _preview;

    public NightModeService(AppHost host) => _host = host;

    public bool Active => _director != null;
    /// <summary>Your scripts live here as .txt files; add, edit or remove them freely.</summary>
    public string ScriptsDir { get; } = AppPaths.File("night-scripts");

    public List<NightScript> LoadScripts()
    {
        var loaded = new List<NightScript>();
        try
        {
            if (Directory.Exists(ScriptsDir))
                foreach (var file in Directory.GetFiles(ScriptsDir, "*.txt").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var script = NightScript.Parse(File.ReadAllText(file, Encoding.UTF8), Path.GetFileNameWithoutExtension(file));
                        if (script.Playable) loaded.Add(script);
                    }
                    catch (Exception ex) { Log.Write($"night script {Path.GetFileName(file)} skipped: {ex.Message}"); }
                }
        }
        catch (Exception ex) { Log.Write("night scripts folder unreadable: " + ex.Message); }
        if (loaded.Count == 0) loaded.AddRange(NightScript.BuiltIn());
        return loaded;
    }

    /// <summary>Follows the jiggler: on while it runs with night mode ticked, off the moment it stops.</summary>
    public void Sync(JiggleSnapshot s)
    {
        if (s.Running && s.NightMode) { if (!Active) Start(preview: false); }
        else if (Active && !_preview) Stop();
    }

    /// <summary>
    /// Covers every monitor. With the jiggler running, real input ends it (the jiggler stops, and this follows).
    /// A preview has no jiggler behind it, so any key or click on the overlay closes it.
    /// </summary>
    public void Start(bool preview, string? forceScript = null)
    {
        if (Active) return;
        var scripts = LoadScripts();
        if (scripts.Count == 0) return;
        _preview = preview;
        try
        {
            // Screens the owner chose to leave alone (e.g. the one running a browser job) are skipped.
            var skip = _host.Settings.Jiggler.NightSkipScreens;
            var screens = System.Windows.Forms.Screen.AllScreens
                .Where(s => !skip.Contains(s.DeviceName, StringComparer.OrdinalIgnoreCase))
                .OrderBy(s => s.Primary ? 0 : 1).ThenBy(s => s.Bounds.X).ToList();
            if (screens.Count == 0) { Log.Write("night mode: every screen is set to be left alone, so nothing is covered"); return; }
            bool hasPrimary = screens.Any(s => s.Primary);
            foreach (var screen in screens)
            {
                // If the main screen is left alone, the first covered screen plays the main part.
                bool lead = screen.Primary || (!hasPrimary && ReferenceEquals(screen, screens[0]));
                var w = new NightOverlay(screen.Bounds, lead, offScreen: false);
                w.KeyDown += (_, e) =>
                {
                    if (_preview) Stop();
                    else if (e.Key == Key.Escape) _host.Jiggle.Stop("Esc pressed during night mode");
                };
                w.MouseDown += (_, _) => { if (_preview) Stop(); };
                _windows.Add(w);
            }
            foreach (var w in _windows) { w.Show(); w.Place(); w.Relayout(); }
            _windows.FirstOrDefault(w => w.IsPrimary)?.Activate();      // so Esc reaches it

            _director = new NightDirector(scripts, _windows);
            _director.Start(DateTime.Now, forceScript);
            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(25) };
            _timer.Tick += (_, _) => _director?.Step(DateTime.Now);
            _timer.Start();
            Log.Write($"night mode on: {_windows.Count} screen(s), {scripts.Count} script(s){(preview ? " (preview)" : "")}");
        }
        catch (Exception ex)
        {
            Log.Write("night mode failed to start: " + ex);
            Stop();
        }
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        _director = null;
        _preview = false;
        foreach (var w in _windows) { try { w.Close(); } catch { } }
        if (_windows.Count > 0) Log.Write("night mode off");
        _windows.Clear();
    }

    /// <summary>For the self-check: is every overlay sitting exactly on its monitor?</summary>
    public List<(System.Drawing.Rectangle Monitor, System.Drawing.Rectangle Window, bool Primary, int Lines, string? Playing)> Describe() =>
        _windows.Select(w => (w.Bounds, w.ActualPixels(), w.IsPrimary, w.LineCount, _director?.Playing(w))).ToList();

    /// <summary>
    /// For screenshots and tests: overlays of the given pixel sizes parked far off-screen, with a player the caller
    /// steps by hand. Nothing appears on a real monitor.
    /// </summary>
    public (NightDirector Director, List<NightOverlay> Screens) BuildVirtual(IEnumerable<(int Width, int Height, bool Primary)> sizes, IEnumerable<NightScript> scripts, int seed)
    {
        var list = sizes.Select(s => new NightOverlay(new System.Drawing.Rectangle(0, 0, s.Width, s.Height), s.Primary, offScreen: true)).ToList();
        foreach (var w in list) { w.Show(); w.UpdateLayout(); w.Relayout(); }
        return (new NightDirector(scripts, list, new Random(seed)), list);
    }
}
