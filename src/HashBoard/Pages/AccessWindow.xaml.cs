using System.Windows;
using System.Windows.Input;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

/// <summary>
/// Asked once, when a project gets its first folder: how much may HashBoard see of its agent sessions?
/// "Nothing" is preselected, there is no timeout, and closing the box any other way also means Nothing.
/// </summary>
public partial class AccessWindow : Window
{
    public SessionAccess Choice { get; private set; } = SessionAccess.None;
    public FrameworkElement RootElement => Root;

    public AccessWindow(string project, int found)
    {
        InitializeComponent();
        Icon = IconFactory.WindowIcon();
        TitleText.Text = $"How much may HashBoard see of {project}'s agent sessions?";
        BodyText.Text = found == 0
            ? "No agent sessions were found in its folder yet. So far HashBoard has only looked at file names, sizes and dates."
            : $"HashBoard found {found} agent session{(found == 1 ? "" : "s")} started in its folder. So far it has only looked at file names, sizes and dates.";
    }

    void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        Choice = TrackChoice.IsChecked == true ? SessionAccess.Track : AgentChoice.IsChecked == true ? SessionAccess.AgentRead : SessionAccess.None;
        DialogResult = true;
    }
}
