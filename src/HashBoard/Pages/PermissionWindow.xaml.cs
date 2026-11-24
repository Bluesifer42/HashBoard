using System.Windows;
using System.Windows.Threading;
using HashBoard.Services;

namespace HashBoard.Pages;

/// <summary>
/// The "an agent wants to do this - allow it?" box. It sits on top of everything but never takes the
/// keyboard and has no default button, so it can only be answered by deliberately clicking it.
/// If nobody answers in time it closes and counts as "no answer", which is never treated as a yes.
/// </summary>
public partial class PermissionWindow : Window
{
    readonly TaskCompletionSource<bool?> _result = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    int _left;

    /// <summary>Set by the screenshot/test run so its boxes never appear on the real screen.</summary>
    public static bool OffScreen { get; set; }

    public Task<bool?> Result => _result.Task;
    public FrameworkElement RootElement => Root;

    public PermissionWindow(string title, string body, string who, int seconds)
    {
        InitializeComponent();
        Icon = IconFactory.WindowIcon();
        if (OffScreen) { WindowStartupLocation = WindowStartupLocation.Manual; Left = -6000; Top = -6000; ShowInTaskbar = false; }
        TitleText.Text = title;
        BodyText.Text = body;
        WhoText.Text = who;
        _left = Math.Max(1, seconds);
        ShowCount();
        _timer.Tick += (_, _) =>
        {
            if (--_left <= 0) Finish(null);
            else ShowCount();
        };
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); _result.TrySetResult(null); };
    }

    void ShowCount() => CountText.Text = $"closes in {_left}s (counts as no answer)";

    void Finish(bool? answer)
    {
        _timer.Stop();
        _result.TrySetResult(answer);
        Close();
    }

    void Allow_Click(object sender, RoutedEventArgs e) => Finish(true);
    void Deny_Click(object sender, RoutedEventArgs e) => Finish(false);
}
