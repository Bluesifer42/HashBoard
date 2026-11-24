using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;

namespace HashBoard.Pages;

public sealed record SchedRow(Guid Id, string Title, string Sub, string When, string WhenExact, Brush WhenBrush,
    bool Enabled, double Opacity, Visibility ToggleVisibility, Visibility DoneVisibility, Visibility Actions);

public partial class SchedulerPage : UserControl, IPage
{
    ScheduleItem? _editing;
    bool _ready;

    public SchedulerPage()
    {
        InitializeComponent();
        _ready = true;
    }

    public void Refresh()
    {
        var now = DateTime.Now;
        // While the editor is open the list is narrow, so the row buttons step aside.
        var actions = Editor.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        var rows = App.Host.Scheduler.Schedule.Items
            .OrderBy(i => i.Done ? 2 : i.Enabled ? 0 : 1).ThenBy(i => i.NextDue)
            .Select(i =>
            {
                string action = i.Action switch
                {
                    ActionKind.JigglerStart => "starts the jiggler" + (DurationParser.TryParse(i.ActionArg, out var d) ? $" for {DurationParser.Short(d)}" : ""),
                    ActionKind.JigglerStop => "stops the jiggler",
                    _ => "reminder",
                };
                string sub = $"{Recurrence.Describe(i.Repeat, i.Every)}  ·  {action}" + (string.IsNullOrWhiteSpace(i.Notes) ? "" : "  ·  " + i.Notes.ReplaceLineEndings(" "));
                bool live = i.Enabled && !i.Done;
                string when = i.Done ? "finished" : !i.Enabled ? "switched off" : TimeText.Relative(i.NextDue, now);
                string exact = i.Done ? (i.LastFired is DateTime lf ? "fired " + lf.ToString("ddd d MMM HH:mm") : "")
                    : i.NextDue.ToString(i.NextDue.Year == now.Year ? "ddd d MMM, HH:mm" : "d MMM yyyy, HH:mm");
                return new SchedRow(i.Id, i.Title, sub, when, exact, Ui.Res(live ? "Text" : "Muted"),
                    i.Enabled, live ? 1.0 : 0.55, i.Done ? Visibility.Collapsed : Visibility.Visible, i.Done ? Visibility.Visible : Visibility.Collapsed, actions);
            }).ToList();
        Ui.SetRows(List, rows);
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    ScheduleItem? Find(object sender) =>
        sender is FrameworkElement { DataContext: SchedRow row } ? App.Host.Scheduler.Schedule.Items.FirstOrDefault(i => i.Id == row.Id) : null;

    void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (Find(sender) is not { } item) return;
        item.Enabled = !item.Enabled;
        // Switching a repeat back on resumes from its next future time rather than firing for the gap.
        if (item.Enabled && item.Repeat != Repeat.Once && item.NextDue <= DateTime.Now)
            item.NextDue = Recurrence.NextAfter(item.Anchor, item.Repeat, item.Every, DateTime.Now);
        App.Host.Scheduler.SaveSchedule();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Find(sender) is not { } item || !Ui.Confirm($"Delete \"{item.Title}\"?")) return;
        App.Host.Scheduler.Schedule.Items.Remove(item);
        if (ReferenceEquals(_editing, item)) CloseEditor();
        App.Host.Scheduler.SaveSchedule();
    }

    void Edit_Click(object sender, RoutedEventArgs e) { if (Find(sender) is { } item) OpenEditor(item); }
    void New_Click(object sender, RoutedEventArgs e) => OpenEditor(null);
    void Cancel_Click(object sender, RoutedEventArgs e) => CloseEditor();

    void CloseEditor() { Editor.Visibility = Visibility.Collapsed; _editing = null; Refresh(); }

    public void OpenEditor(ScheduleItem? item)
    {
        _editing = item;
        EdHeading.Text = item == null ? "New scheduled item" : "Edit scheduled item";
        var when = item?.NextDue ?? DateTime.Today.AddDays(1).AddHours(9);
        if (item is { Done: true }) when = DateTime.Today.AddDays(1).Add(item.Anchor.TimeOfDay);
        EdTitle.Text = item?.Title ?? "";
        EdNotes.Text = item?.Notes ?? "";
        EdDate.Text = Ui.Date(when);
        EdTime.Text = when.ToString("HH:mm");
        EdEvery.Text = Math.Max(1, item?.Every ?? 1).ToString();
        EdArg.Text = string.IsNullOrWhiteSpace(item?.ActionArg) ? "8h" : item!.ActionArg;
        (item?.Repeat switch
        {
            Repeat.EveryDays => RepDay, Repeat.EveryWeeks => RepWeek, Repeat.EveryMonths => RepMonth,
            Repeat.EveryHours => RepHour, Repeat.EveryMinutes => RepMin, _ => RepOnce,
        }).IsChecked = true;
        (item?.Action switch { ActionKind.JigglerStart => ActJigStart, ActionKind.JigglerStop => ActJigStop, _ => ActNotify }).IsChecked = true;
        EdError.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Choice_Changed(this, new RoutedEventArgs());
        Refresh();
        EdTitle.Focus();
    }

    Repeat SelectedRepeat() =>
        RepDay.IsChecked == true ? Repeat.EveryDays : RepWeek.IsChecked == true ? Repeat.EveryWeeks : RepMonth.IsChecked == true ? Repeat.EveryMonths
        : RepHour.IsChecked == true ? Repeat.EveryHours : RepMin.IsChecked == true ? Repeat.EveryMinutes : Repeat.Once;

    void Choice_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var rep = SelectedRepeat();
        EveryPanel.Visibility = rep == Repeat.Once ? Visibility.Collapsed : Visibility.Visible;
        EveryUnit.Text = rep switch
        {
            Repeat.EveryDays => "day(s)", Repeat.EveryWeeks => "week(s)", Repeat.EveryMonths => "month(s)",
            Repeat.EveryHours => "hour(s)", Repeat.EveryMinutes => "minute(s)", _ => "",
        };
        ArgPanel.Visibility = ActJigStart.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        void Fail(string message) { EdError.Text = message; EdError.Visibility = Visibility.Visible; }
        var now = DateTime.Now;
        string title = EdTitle.Text.Trim();
        if (title.Length == 0) { Fail("Give it a name in \"What\"."); return; }
        if (!Ui.TryDate(EdDate.Text, out var date)) { Fail("Enter the date as dd/mm/yyyy, for example " + Ui.Date(now.AddDays(1)) + "."); return; }
        if (!Ui.TryTime(EdTime.Text, out var time)) { Fail("Enter the time as 24-hour HH:mm, for example 09:00."); return; }
        var rep = SelectedRepeat();
        int every = 1;
        if (rep != Repeat.Once && !Ui.TryInt(EdEvery.Text, 1, 10000, out every)) { Fail("\"Every\" needs a whole number, 1 or more."); return; }
        var action = ActJigStart.IsChecked == true ? ActionKind.JigglerStart : ActJigStop.IsChecked == true ? ActionKind.JigglerStop : ActionKind.Notify;
        string arg = "";
        if (action == ActionKind.JigglerStart)
        {
            arg = EdArg.Text.Trim();
            if (!DurationParser.TryParse(arg, out _)) { Fail("Enter how long to run the jiggler, for example 8h or 1h30m."); return; }
        }
        var anchor = date.Date + time;
        if (rep == Repeat.Once && anchor <= now) { Fail("That date and time has already passed."); return; }

        var item = _editing ?? new ScheduleItem();
        item.Title = title;
        item.Notes = EdNotes.Text.Trim();
        item.Anchor = anchor;
        item.Repeat = rep;
        item.Every = every;
        item.NextDue = Recurrence.NextAfter(anchor, rep, every, now);
        item.Action = action;
        item.ActionArg = arg;
        item.Done = false;
        if (_editing == null) { item.Enabled = true; App.Host.Scheduler.Schedule.Items.Add(item); }
        CloseEditor();
        App.Host.Scheduler.SaveSchedule();
    }
}
