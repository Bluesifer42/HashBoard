using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HashBoard.Core;

namespace HashBoard.Pages;

public sealed record KeyRow(Guid Id, string Name, string Provider, string Rotated, string UsedIn, Visibility UsedVisibility,
    string Due, string DueDate, Brush Dot, Brush DueBrush, Visibility Actions);

public partial class KeysPage : UserControl, IPage
{
    KeyRecord? _editing;

    public KeysPage()
    {
        InitializeComponent();
        HourBox.Text = App.Host.Settings.KeyReminderHour.ToString();
    }

    /// <summary>Key reminders are held back until this hour, so nothing pings at midnight.</summary>
    void Hour_LostFocus(object sender, RoutedEventArgs e)
    {
        var s = App.Host.Settings;
        if (Ui.TryInt(HourBox.Text, 0, 23, out int hour)) { s.KeyReminderHour = hour; App.Host.SaveSettings(); }
        HourBox.Text = s.KeyReminderHour.ToString();
    }

    public void Refresh()
    {
        var today = DateTime.Now;
        // While the editor is open the list is narrow, so the row buttons step aside.
        var actions = Editor.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        var rows = App.Host.Scheduler.Keys.OrderBy(k => KeyMath.DueDate(k)).Select(k =>
        {
            var state = KeyMath.State(k, today);
            string colour = state switch { KeyState.Overdue => "Danger", KeyState.DueSoon => "Warn", _ => "Accent" };
            string notes = string.IsNullOrWhiteSpace(k.Notes) ? "" : (string.IsNullOrWhiteSpace(k.UsedIn) ? "" : "  ·  ") + k.Notes.ReplaceLineEndings(" ");
            string used = (string.IsNullOrWhiteSpace(k.UsedIn) ? "" : "Used in: " + k.UsedIn.ReplaceLineEndings(", ")) + notes;
            return new KeyRow(k.Id, k.Name, k.Provider,
                $"Rotated {Ui.LongDate(k.LastRotated)}  ·  every {TimeText.Days(k.RotateEveryDays)}",
                used, used.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
                KeyMath.DueText(k, today), Ui.LongDate(KeyMath.DueDate(k)),
                Ui.Res(colour), Ui.Res(state == KeyState.Ok ? "Text" : colour), actions);
        }).ToList();
        Ui.SetRows(List, rows);
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    KeyRecord? Find(object sender) =>
        sender is FrameworkElement { DataContext: KeyRow row } ? App.Host.Scheduler.Keys.FirstOrDefault(k => k.Id == row.Id) : null;

    void Rotated_Click(object sender, RoutedEventArgs e)
    {
        if (Find(sender) is not { } key) return;
        if (!Ui.Confirm($"Mark \"{key.Name}\" as rotated today?\n\nIts next due date becomes {Ui.LongDate(DateTime.Today.AddDays(Math.Max(1, key.RotateEveryDays)))}.")) return;
        KeyMath.MarkRotated(key, DateTime.Now);
        App.Host.Notifier.Add("key", $"{key.Name} key marked as rotated", $"Next due {Ui.LongDate(KeyMath.DueDate(key))}.", toast: false);
        App.Host.Scheduler.SaveKeys();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Find(sender) is not { } key || !Ui.Confirm($"Stop tracking \"{key.Name}\"?")) return;
        App.Host.Scheduler.Keys.Remove(key);
        if (ReferenceEquals(_editing, key)) CloseEditor();
        App.Host.Scheduler.SaveKeys();
    }

    void Edit_Click(object sender, RoutedEventArgs e) { if (Find(sender) is { } key) OpenEditor(key); }
    void New_Click(object sender, RoutedEventArgs e) => OpenEditor(null);
    void Cancel_Click(object sender, RoutedEventArgs e) => CloseEditor();

    void CloseEditor() { Editor.Visibility = Visibility.Collapsed; _editing = null; Refresh(); }

    public void OpenEditor(KeyRecord? key)
    {
        _editing = key;
        EdHeading.Text = key == null ? "Track a new key" : "Edit key";
        EdName.Text = key?.Name ?? "";
        EdProvider.Text = key?.Provider ?? "";
        EdUsedIn.Text = key?.UsedIn ?? "";
        EdRotated.Text = Ui.Date(key?.LastRotated ?? DateTime.Today);
        EdEvery.Text = (key?.RotateEveryDays ?? 90).ToString();
        EdWarn.Text = (key?.WarnDays ?? 14).ToString();
        EdNotes.Text = key?.Notes ?? "";
        EdError.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Refresh();
        EdName.Focus();
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        void Fail(string message) { EdError.Text = message; EdError.Visibility = Visibility.Visible; }
        string name = EdName.Text.Trim();
        if (name.Length == 0) { Fail("Give the key a name."); return; }
        if (!Ui.TryDate(EdRotated.Text, out var rotated)) { Fail("Enter the date as dd/mm/yyyy, for example " + Ui.Date(DateTime.Today) + "."); return; }
        if (rotated.Date > DateTime.Today) { Fail("\"Last rotated\" can't be in the future."); return; }
        if (!Ui.TryInt(EdEvery.Text, 1, 3650, out int every)) { Fail("\"Rotate every\" needs a whole number of days, 1 or more."); return; }
        if (!Ui.TryInt(EdWarn.Text, 0, 365, out int warn)) { Fail("\"Warn me\" needs a whole number of days, 0 or more."); return; }

        var key = _editing ?? new KeyRecord();
        bool datesChanged = key.LastRotated.Date != rotated.Date || key.RotateEveryDays != every || key.WarnDays != warn;
        key.Name = name;
        key.Provider = EdProvider.Text.Trim();
        key.UsedIn = EdUsedIn.Text.Trim();
        key.LastRotated = rotated.Date;
        key.RotateEveryDays = every;
        key.WarnDays = warn;
        key.Notes = EdNotes.Text.Trim();
        if (datesChanged) key.LastRemindStage = "";
        if (_editing == null) App.Host.Scheduler.Keys.Add(key);
        CloseEditor();
        App.Host.Scheduler.SaveKeys();
    }
}
