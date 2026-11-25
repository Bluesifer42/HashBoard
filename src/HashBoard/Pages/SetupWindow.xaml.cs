using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HashBoard.Services;
using Microsoft.Win32;

namespace HashBoard.Pages;

/// <summary>
/// Any setup guide's window (HashBoard's media setup, a module's): the checks, a button for each fix the guide can do
/// itself, the steps only the owner can do, the admin changes behind one Windows prompt (with the exact commands to
/// look at first), and the guide's own extra card.
/// </summary>
public partial class SetupWindow : Window
{
    static readonly Dictionary<string, SetupWindow> Open_ = new(StringComparer.OrdinalIgnoreCase);

    public SetupGuide Guide { get; }

    /// <summary>Screen check: the window shows what the guide holds already, and its buttons do nothing real.</summary>
    public bool Pretend { get; init; }

    public SetupWindow(SetupGuide guide)
    {
        Guide = guide;
        InitializeComponent();
        Title = guide.Title;
        TitleText.Text = guide.Title;
        IntroText.Text = guide.Intro;
        IntroText.Visibility = guide.Intro.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AdminHeading.Text = guide.AdminHeading;
        Loaded += async (_, _) =>
        {
            if (Pretend) return;
            if (guide.CheckedAt == default) await Recheck();
            else ShowAll();
        };
        Closed += (_, _) => { if (Open_.TryGetValue(guide.Id, out var w) && w == this) Open_.Remove(guide.Id); };
    }

    /// <summary>The open window for that guide, if any.</summary>
    public static SetupWindow? Current(string id) => Open_.GetValueOrDefault(id);

    public static void Open(SetupGuide? guide, Window? owner)
    {
        if (guide == null) return;
        if (Open_.TryGetValue(guide.Id, out var open))
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var w = new SetupWindow(guide);
        Open_[guide.Id] = w;
        if (owner is { IsVisible: true }) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Height = Math.Min(820, SystemParameters.WorkArea.Height - 40);
        w.Show();
    }

    public async Task Recheck()
    {
        RecheckBtn.IsEnabled = false;
        CheckedText.Text = "Checking...";
        try
        {
            await Guide.RefreshAsync();
            ShowAll();
            Guide.RaiseRefreshed();
        }
        catch (Exception ex) { CheckedText.Text = "The check stopped: " + ex.Message; }
        finally { RecheckBtn.IsEnabled = true; }
    }

    /// <summary>Shows what the guide holds now (after a check, or made up by the screen check).</summary>
    public void ShowAll()
    {
        CheckedText.Text = Guide.CheckedAt == default ? "" : $"checked at {Guide.CheckedAt:HH:mm:ss}";
        ShowChecks();
        ShowAdmin();
        ShowExtra();
    }

    // ------------------------------------------------------------------ the checks

    void ShowChecks()
    {
        ChecksPanel.Children.Clear();
        foreach (var row in Guide.Checks())
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, Margin = new Thickness(0, 5, 12, 0), VerticalAlignment = VerticalAlignment.Top,
                Fill = Ui.Res(row.State switch { CheckState.Ok => "Accent", CheckState.Warn => "Warn", CheckState.Bad => "Danger", _ => "Muted" }),
            };
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = row.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (row.Detail.Length > 0) text.Children.Add(new TextBlock { Text = row.Detail, Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            for (int i = 0; i < row.Steps.Count; i++)
                text.Children.Add(new TextBlock { Text = $"{i + 1}.  {row.Steps[i]}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, i == 0 ? 6 : 3, 0, 0) });
            foreach (var c in row.Copies)
            {
                var line = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                var copy = Ui.Ghost("Copy", (_, _) => Ui.Copy(c.Value));
                DockPanel.SetDock(copy, Dock.Right);
                line.Children.Add(copy);
                if (c.Label.Length > 0)
                {
                    var label = new TextBlock { Text = c.Label, Style = Ui.Style("MutedText"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                    DockPanel.SetDock(label, Dock.Left);
                    line.Children.Add(label);
                }
                line.Children.Add(new TextBox { Text = c.Value, Style = Ui.Style("Selectable"), FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center });
                text.Children.Add(line);
            }
            if (row.Actions.Count > 0)
            {
                var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var act in row.Actions)
                {
                    var b = new Button { Content = act.Label, Tag = act, Margin = new Thickness(0, 0, 8, 0), Style = Ui.Style(act.Primary ? "BtnPrimary" : "BtnBase") };
                    b.Click += Action_Click;
                    buttons.Children.Add(b);
                }
                text.Children.Add(buttons);
            }
            var lineRow = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(dot, Dock.Left);
            lineRow.Children.Add(dot);
            lineRow.Children.Add(text);
            ChecksPanel.Children.Add(lineRow);
        }
    }

    async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SetupAction act } || Pretend) return;
        if (act.Confirm != null && !Ui.Confirm(act.Confirm)) return;
        string? error;
        var ctx = new SetupContext
        {
            Owner = this,
            Confirm = q => Ui.Confirm(q),
            PickFile = (title, filter) => { var d = new OpenFileDialog { Title = title, Filter = filter }; return d.ShowDialog(this) == true ? d.FileName : null; },
        };
        // Some fixes take a while (a service restart can take half a minute): show it's working, and keep the other
        // buttons from starting a second fix meanwhile.
        ChecksPanel.IsEnabled = false;
        RecheckBtn.IsEnabled = false;
        ActionError.Visibility = Visibility.Collapsed;
        CheckedText.Text = act.Label + "...";
        try { error = await act.Run(ctx); }
        catch (Exception ex) { error = ex.Message; }
        finally { ChecksPanel.IsEnabled = true; RecheckBtn.IsEnabled = true; }
        CheckedText.Text = Guide.CheckedAt == default ? "" : $"checked at {Guide.CheckedAt:HH:mm:ss}";
        ActionError.Text = error ?? "";
        ActionError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        if (!act.Recheck) return;
        if (act.SettleMs > 0) await Task.Delay(act.SettleMs);
        await Recheck();
    }

    // ------------------------------------------------------------------ the admin changes

    public IReadOnlyList<AdminChange> Steps => Guide.AdminChanges();

    void ShowAdmin()
    {
        var options = Guide.AdminOptions();
        AdminCard.Visibility = Guide.UsesAdmin || options.Count > 0 || Steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AdminOptions.Children.Clear();
        foreach (var o in options)
        {
            var box = new CheckBox { Style = Ui.Style("Switch"), IsChecked = o.On, Margin = new Thickness(0, 10, 0, 0), Content = o.Text };
            box.Click += (_, _) => { o.On = box.IsChecked == true; ShowAdminList(); };
            AdminOptions.Children.Add(box);
        }
        ShowAdminList();
    }

    void ShowAdminList()
    {
        var steps = Steps;
        AdminList.Children.Clear();
        if (steps.Count == 0) AdminList.Children.Add(Ui.Muted("Nothing here needs admin rights now.", 8));
        foreach (var s in steps)
            AdminList.Children.Add(new TextBlock { Text = "•  " + s.What, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        AdminBtn.IsEnabled = steps.Count > 0;
        ScriptBtn.IsEnabled = steps.Count > 0;
        ScriptBox.Text = steps.Count > 0 ? AdminRunner.Script(Guide.Title.ToLowerInvariant(), steps, @"%TEMP%\hashboard-setup-<time>.txt") : "";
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
        var result = await AdminRunner.RunAsync(Guide.Title.ToLowerInvariant(), steps);
        AdminResult.Text = result.Message + (result.Lines.Count > 0 ? "\n" + string.Join("\n", result.Lines) : "");
        AdminResult.Foreground = Ui.Res(!result.Ran || result.Lines.Any(l => l.StartsWith("FAIL")) ? "Warn" : "Accent");
        if (result.Ran) App.Host.Notifier.Add("setup", $"{Guide.Title}: the admin steps ran", result.Message, toast: false);
        try { Guide.AdminRan(result); } catch (Exception ex) { Log.Write($"setup {Guide.Id}: after the admin run: {ex.Message}"); }
        await Recheck();
    }

    // ------------------------------------------------------------------ the guide's own card

    void ShowExtra()
    {
        FrameworkElement? content = null;
        try { content = Guide.ExtraContent(); } catch (Exception ex) { Log.Write($"setup {Guide.Id}: its extra card failed: {ex.Message}"); }
        ExtraCard.Visibility = content != null ? Visibility.Visible : Visibility.Collapsed;
        ExtraHeading.Text = Guide.ExtraHeading ?? "";
        ExtraHeading.Visibility = string.IsNullOrEmpty(Guide.ExtraHeading) ? Visibility.Collapsed : Visibility.Visible;
        ExtraHost.Content = content;
    }

    void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not (Button or TextBox)) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Recheck_Click(object sender, RoutedEventArgs e) => _ = Recheck();
}
