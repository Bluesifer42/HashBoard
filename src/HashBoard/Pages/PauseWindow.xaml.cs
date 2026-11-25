using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

/// <summary>
/// "Pause all": stop every running service now and start the same ones again later - in an hour, at a
/// time you type, or when you press Resume. Shows what will stop and any caution notes first.
/// </summary>
public partial class PauseWindow : Window
{
    /// <summary>When to start them again; null means when you resume them. Set when the dialog returns true.</summary>
    public DateTime? ResumeAt { get; private set; }
    public FrameworkElement RootElement => Root;

    public PauseWindow(IReadOnlyList<ServiceRuntime> running, PauseState? already, IReadOnlyList<ServiceRuntime> alreadyItems)
    {
        InitializeComponent();
        Icon = IconFactory.WindowIcon();
        ListText.Text = $"{(running.Count == 1 ? "This stops" : $"These {running.Count} stop")} now and start again together: "
            + string.Join(", ", running.Select(r => r.Def.Name)) + ".";
        if (already != null && alreadyItems.Count > 0)
        {
            AlreadyText.Text = $"Already paused {PauseRules.Describe(already, DateTime.Now)}: {string.Join(", ", alreadyItems.Select(r => r.Def.Name))}. They join this pause.";
            AlreadyText.Visibility = Visibility.Visible;
        }
        var careful = running.Select(r => (r, c: App.Host.CautionFor(r))).Where(x => x.c.Length > 0).Select(x => $"{x.r.Def.Name}: {x.c}").ToList();
        if (careful.Count > 0)
        {
            CautionText.Text = "Check first.  " + string.Join("\n", careful);
            CautionText.Visibility = Visibility.Visible;
        }
        HourChoice.IsChecked = true;
        UntilHint.Text = "a time, e.g. 22:30, or how long: 45m, 2h30m";
    }

    void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not TextBox) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    void Choice_Changed(object sender, RoutedEventArgs e)
    {
        if (UntilPanel == null) return;     // fires during InitializeComponent
        bool until = UntilChoice.IsChecked == true;
        UntilPanel.Visibility = until ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
        if (until) UntilBox.Focus();
    }

    void Until_Changed(object sender, TextChangedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var now = DateTime.Now;
        UntilHint.Text = UntilBox.Text.Trim().Length == 0 ? "a time, e.g. 22:30, or how long: 45m, 2h30m"
            : PauseRules.TryParseUntil(UntilBox.Text, now, out var at)
                ? "back at " + PauseRules.When(at, now)
                : "not a time or a length yet";
    }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.Now;
        if (UntilChoice.IsChecked == true)
        {
            if (!PauseRules.TryParseUntil(UntilBox.Text, now, out var at))
            {
                ErrorText.Text = "Type a 24-hour time like 22:30, or how long like 45m or 2h30m (a week at most).";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            ResumeAt = at;
        }
        else ResumeAt = HourChoice.IsChecked == true ? now.AddHours(1) : null;
        DialogResult = true;
    }
}
