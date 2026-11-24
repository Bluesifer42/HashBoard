using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;

namespace HashBoard.Pages;

public sealed record NextRow(string Title, string When);
public sealed record PillRow(string Name, string State, Brush Dot);
public sealed record NoteRow(string When, string Title, string Body, Brush Dot, Visibility BodyVisibility);

public partial class HomePage : UserControl, IPage
{
    public HomePage() => InitializeComponent();

    public void Refresh()
    {
        var host = App.Host;
        var now = DateTime.Now;
        DateText.Text = now.ToString("dddd d MMMM yyyy");

        // Tools hidden from the sidebar are hidden here too.
        var shown = host.Settings;
        JigCard.Visibility = shown.Shows("jiggler") ? Visibility.Visible : Visibility.Collapsed;
        NextCard.Visibility = shown.Shows("scheduler") ? Visibility.Visible : Visibility.Collapsed;
        KeysCard.Visibility = shown.Shows("keys") ? Visibility.Visible : Visibility.Collapsed;
        TopRow.Visibility = shown.Shows("jiggler") || shown.Shows("scheduler") || shown.Shows("keys") ? Visibility.Visible : Visibility.Collapsed;
        ServicesCard.Visibility = shown.Shows("services") ? Visibility.Visible : Visibility.Collapsed;
        ForYouCard.Visibility = shown.Shows("foryou") ? Visibility.Visible : Visibility.Collapsed;
        WaitingCard.Visibility = QuietCard.Visibility = shown.Shows("projects") ? Visibility.Visible : Visibility.Collapsed;
        WorkRow.Visibility = shown.Shows("foryou") || shown.Shows("projects") ? Visibility.Visible : Visibility.Collapsed;
        RefreshWork(now);

        var s = host.Jiggle.Snapshot();
        JigDot.Fill = Ui.Res(s.Running ? "Accent" : "Border");
        JigState.Text = s.Running ? "Jiggling" : "Off";
        JigBtn.Content = s.Running ? "Stop" : "Start";
        JigBtn.Style = (Style)FindResource(s.Running ? "BtnBase" : "BtnPrimary");
        int agents = host.Jiggle.Agents.Count;
        string agentText = agents == 0 ? "" : $" {agents} agent session{(agents == 1 ? "" : "s")} attached.";
        JigDetail.Text = s.Running
            ? $"Keeping this PC awake until {s.StopAt:HH:mm} ({DurationParser.Short(s.StopAt - now)} left).{agentText}"
            : (host.Guard.Hold != AwakeHold.None ? $"Not jiggling, but the busy guard is keeping it awake: {host.Guard.Reason}."
               : s.StopReason == "not started yet" ? "This PC will sleep on its normal timer." : $"Last run {s.StopReason} at {s.StateSince:HH:mm}.") + agentText;

        var next = host.Scheduler.Schedule.Upcoming().Take(4).Select(i => new NextRow(i.Title, TimeText.Relative(i.NextDue, now))).ToList();
        Ui.SetRows(NextList, next);
        NextEmpty.Visibility = next.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var paused = host.Services.Paused?.Services ?? new List<Guid>();
        var pills = host.Services.Items.Select(i => new PillRow(i.Def.Name, i.State == ServiceState.Running ? ""
                : paused.Contains(i.Def.Id) && !ServiceRules.IsUp(i.State) ? "paused" : ServiceRules.StateText(i.State).ToLowerInvariant(),
            Ui.Res(ServicesPage.DotKey(i.State)))).ToList();
        Ui.SetRows(ServiceList, pills);
        ServicesEmpty.Visibility = pills.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var keys = host.Scheduler.Keys;
        int overdue = keys.Count(k => KeyMath.State(k, now) == KeyState.Overdue);
        int soon = keys.Count(k => KeyMath.State(k, now) == KeyState.DueSoon);
        KeysOverdue.Text = overdue.ToString();
        KeysOverdue.Foreground = Ui.Res(overdue > 0 ? "Danger" : "Muted");
        KeysSoon.Text = soon.ToString();
        KeysSoon.Foreground = Ui.Res(soon > 0 ? "Warn" : "Muted");
        KeysOk.Text = (keys.Count - overdue - soon).ToString();
        KeysOk.Foreground = Ui.Res("Text");
        var first = keys.OrderBy(k => KeyMath.DueDate(k)).FirstOrDefault();
        KeysNext.Text = first == null ? "No keys tracked yet." : $"Next: {first.Name}, {KeyMath.DueText(first, now)}.";

        var notes = host.Notifier.Notes.Take(30).Select(n => new NoteRow(
            n.At.Date == now.Date ? n.At.ToString("HH:mm") : n.At.ToString("d MMM HH:mm"),
            n.Title, n.Body,
            Ui.Res(n.Kind switch { "key" => "Warn", "schedule" => "Info", "jiggler" => "Accent", "service" => "Danger", _ => "Muted" }),
            string.IsNullOrWhiteSpace(n.Body) ? Visibility.Collapsed : Visibility.Visible)).ToList();
        Ui.SetRows(NoteList, notes);
        NotesEmpty.Visibility = notes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearBtn.Visibility = notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    string _workSig = "";

    /// <summary>The "what is waiting for you" row. Rebuilt only when something in it changes (or the minute turns).</summary>
    void RefreshWork(DateTime now)
    {
        var host = App.Host;
        var focus = host.Projects.Focus;
        FocusPill.Visibility = focus == null ? Visibility.Collapsed : Visibility.Visible;
        FocusText.Text = focus == null ? "" : "Focus: " + focus.Name;

        var open = TodoRules.Ordered(host.Projects.Todos.Where(t => t.Done == null)).ToList();
        var waiting = host.Sessions.Waiting(now);
        var quiet = host.Sessions.GoneQuiet(now);
        bool anyTracked = host.Projects.Items.Any(p => p.Access >= SessionAccess.Track || p.Sessions.Any(l => l.Access >= SessionAccess.Track));
        // Projects at Nothing: HashBoard may not read their chats, so it can't tell whether their agents are waiting.
        var unseen = host.Projects.Items.Where(p => p.State == ProjectState.Active && p.Access < SessionAccess.Track
                && !p.Sessions.Any(l => l.Access >= SessionAccess.Track))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        string sig = string.Join("|", now.ToString("HH:mm"), host.Settings.Projects.OpenInClaude, anyTracked, string.Join(",", unseen.Select(p => p.Id)),
            string.Join(",", open.Select(t => t.Id)), string.Join(",", waiting.Select(r => r.Listing.Key + r.Details?.StatusAt(now))),
            string.Join(",", quiet.Select(p => p.Id)), host.Projects.Items.Count);
        if (sig == _workSig) return;
        _workSig = sig;

        ForYouCount.Text = open.Count.ToString();
        ForYouCount.Foreground = Ui.Res(open.Count > 0 ? "Accent" : "Muted");
        ForYouList.Children.Clear();
        if (open.Count == 0) ForYouList.Children.Add(Ui.Muted("Nothing needs you at the laptop."));
        foreach (var t in open.Take(3))
            ForYouList.Children.Add(new TextBlock { Text = t.Text, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 4), ToolTip = t.Text });
        if (open.Count > 3) ForYouList.Children.Add(Ui.Muted($"and {open.Count - 3} more"));

        WaitingList.Children.Clear();
        if (waiting.Count == 0)
            WaitingList.Children.Add(Ui.Muted(!anyTracked ? "Agents show here for projects you let HashBoard track (on the Projects page)."
                : unseen.Count > 0 ? "None of the agents HashBoard can see is waiting for you." : "No agent is waiting for you."));
        foreach (var r in waiting.Take(4))
        {
            var names = string.Join(", ", host.Sessions.ShowingIn(r).Select(x => x.Name));
            var d = r.Details!;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            if (host.Settings.Projects.OpenInClaude && host.Sessions.OpenUri(r.Listing) is string uri)
            {
                var b = Ui.Ghost("Open", (_, _) => Ui.Open(uri));
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = $"{(names.Length > 0 ? names : "?")}: {d.Title}", TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = $"{names}: {d.Title}" });
            text.Children.Add(Ui.Muted($"{SessionDetails.StatusText(d.StatusAt(now))}, {(d.StatusSince is DateTime since ? TimeText.Relative(since, now) : "")}"));
            row.Children.Add(text);
            WaitingList.Children.Add(row);
        }
        if (waiting.Count > 4) WaitingList.Children.Add(Ui.Muted($"and {waiting.Count - 4} more"));
        if (anyTracked && unseen.Count > 0)
        {
            string names = string.Join(", ", unseen.Take(3).Select(p => p.Name)) + (unseen.Count > 3 ? $" and {unseen.Count - 3} more" : "");
            WaitingList.Children.Add(Ui.Muted($"Can't see the agents of {unseen.Count} project{(unseen.Count == 1 ? "" : "s")} set to Nothing ({names}). "
                + "To include them, choose Track on the Projects page.", 8));
        }
        NeedsInputBtn.Visibility = host.Settings.Projects.OpenInClaude ? Visibility.Visible : Visibility.Collapsed;

        QuietList.Children.Clear();
        if (quiet.Count == 0)
            QuietList.Children.Add(Ui.Muted(host.Projects.Items.Count == 0 ? "Add your projects on the Projects page to see which have gone quiet." : "Every active project has moved recently."));
        foreach (var p in quiet.Take(4))
        {
            var (at, approx) = host.Sessions.LastActivity(p);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var days = new TextBlock { Text = $"{(int)(now - at).TotalDays} days{(approx ? " (approx.)" : "")}", Style = Ui.Style("MutedText"), Margin = new Thickness(10, 0, 0, 0) };
            DockPanel.SetDock(days, Dock.Right);
            row.Children.Add(days);
            row.Children.Add(new TextBlock { Text = p.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            QuietList.Children.Add(row);
        }
        if (quiet.Count > 4) QuietList.Children.Add(Ui.Muted($"and {quiet.Count - 4} more"));
    }

    void OpenForYou_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)!).Navigate("foryou");
    void OpenProjects_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)!).Navigate("projects");
    void NeedsInput_Click(object sender, RoutedEventArgs e) => Ui.Open("claude://code/needs-input");

    void FocusPill_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (App.Host.Projects.Focus is not { } p) return;
        var w = (MainWindow)Window.GetWindow(this)!;
        w.Navigate("projects");
        w.Page<ProjectsPage>("projects").Select(p.Id);
    }

    void JigBtn_Click(object sender, RoutedEventArgs e)
    {
        var host = App.Host;
        if (host.Jiggle.Snapshot().Running) { host.Jiggle.Stop("stopped manually"); return; }
        host.Jiggle.StartWithPrefs(host.Settings.Jiggler);
    }

    void OpenScheduler_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)!).Navigate("scheduler");
    void OpenServices_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)!).Navigate("services");
    void OpenKeys_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)!).Navigate("keys");

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (Ui.Confirm("Clear the list of recent notifications?")) App.Host.Notifier.Clear();
    }
}
