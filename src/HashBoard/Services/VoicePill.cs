using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HashBoard.Services;

/// <summary>
/// The little recording sign at the bottom of the screen: shown while a voice note records and while its text is on
/// the way, so the owner can see it from any app. It never takes the keyboard and clicks pass straight through it.
/// </summary>
public static class Pill
{
    static PillWindow? _w;

    public static Window? Window => _w;
    /// <summary>Test runs park the sign far off-screen, so nothing appears on a real monitor.</summary>
    public static bool OffScreen { get; set; }

    public static void Show(VoiceService voice)
    {
        _w ??= new PillWindow(voice);
        _w.Wake();
    }

    public static void Close()
    {
        _w?.Close();
        _w = null;
    }
}

sealed class PillWindow : Window
{
    const int GwlExStyle = -20, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0x61, 0x6B)));
    static readonly Brush Amber = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xB8, 0x4B)));
    static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x97)));

    readonly VoiceService _voice;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly Ellipse _dot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _text = new() { Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xEA, 0xF0)), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    readonly Border _level = new() { Height = 4, Width = 0, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(2), Background = Green };
    readonly Grid _meter;
    DateTime? _doneSince;

    public PillWindow(VoiceService voice)
    {
        _voice = voice;
        Title = "HashBoard voice note";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        _meter = new Grid { Width = 70, Height = 4, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x3C)) };
        _meter.Children.Add(_level);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_dot);
        row.Children.Add(_text);
        row.Children.Add(_meter);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x16, 0x1B, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x3C)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16, 9, 16, 9),
            Child = row,
        };
        _timer.Tick += (_, _) => Update();
        SizeChanged += (_, _) => Place();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExNoActivate | WsExToolWindow | WsExTransparent);
        };
    }

    static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public void Wake()
    {
        _doneSince = null;
        Update();
        if (!IsVisible) Show();
        Place();
        _timer.Start();
    }

    void Place()
    {
        if (Pill.OffScreen) { Left = -6000; Top = -6000; return; }
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Bottom - ActualHeight - 28;
    }

    void Update()
    {
        if (_voice.Recording)
        {
            _dot.Fill = Red;
            _dot.Opacity = _voice.Speaking ? 1 : 0.55;
            _text.Text = $"Recording {_voice.Elapsed:m\\:ss} into \"{_voice.RecordingInto}\"  ·  {_voice.HotkeyText} stops";
            _meter.Visibility = Visibility.Visible;
            // Speech sits far below full scale, so the bar is stretched to be readable.
            _level.Width = Math.Min(1, Math.Sqrt(_voice.Level) * 3) * _meter.Width;
            _doneSince = null;
            return;
        }
        _meter.Visibility = Visibility.Collapsed;
        _dot.Opacity = 1;
        if (_voice.Held)
        {
            _dot.Fill = Amber;
            _text.Text = "A part is waiting: retry or discard it on the Notes page";
            _doneSince = null;
            return;
        }
        int waiting = _voice.WaitingParts;
        if (waiting > 0)
        {
            _dot.Fill = Amber;
            _text.Text = $"Turning speech into text ({waiting} part{(waiting == 1 ? "" : "s")} left)...";
            _doneSince = null;
            return;
        }
        _dot.Fill = Green;
        _text.Text = _voice.LastInfo ?? "Done.";
        _doneSince ??= DateTime.Now;
        if (DateTime.Now - _doneSince > TimeSpan.FromSeconds(3))
        {
            _timer.Stop();
            Hide();
        }
    }
}
