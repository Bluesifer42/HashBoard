using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

/// <summary>One line in the list of notes.</summary>
public sealed record NoteListRow(string Id, string Heading, string When, string Preview);

public partial class NotesPage : UserControl, IPage, IVoiceTarget
{
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    UserNote? _current;     // the note in the editor, or null when none is open
    bool _saved;            // true when the open note is already in the store
    bool _dirty;            // true when the editor has text the store doesn't have yet
    bool _filling;          // true while the editor is being filled from a note: that is not an edit
    bool _listing;          // true while the list is being rebuilt: that is not a selection
    string? _filter;        // show only this project's notes (null = all)
    string _filterSig = "";
    string? _copiedId;      // the open note was copied out (to paste into an agent): the next F9 starts a new note

    public NotesPage()
    {
        InitializeComponent();
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveCurrent(); };
        // Notes can be added elsewhere (or on disk), so the list is read again each time the screen is shown.
        IsVisibleChanged += (_, _) => { if (IsVisible) { Reload(_current?.Id); RefreshVoice(); } };
        App.Host.Voice.Target = this;
        App.Host.Voice.Changed += RefreshVoice;
        Reload(null);
        RefreshVoice();
    }

    NoteStore Store => App.Host.Notes;
    VoiceService Voice => App.Host.Voice;

    /// <summary>Only the voice line changes by itself (the recording clock).</summary>
    public void Refresh() => RefreshVoice();

    // ------------------------------------------------------------------ the list

    void Reload(string? selectId)
    {
        var projects = App.Host.Projects.Items;
        if (_filter != null && projects.All(p => p.Id != _filter)) _filter = null;
        var sig = string.Join("|", projects.Select(p => p.Id + p.Name)) + "#" + _filter;
        if (sig != _filterSig)
        {
            _filterSig = sig;
            Ui.FillChips(FilterPanel, new[] { ("All", (object?)null) }.Concat(projects.Select(p => (p.Name, (object?)p.Id))), _filter, id =>
            {
                _filter = (string?)id;
                _filterSig = "";
                Reload(_current?.Id);
            });
        }
        FilterPanel.Visibility = projects.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var all = Store.LoadAll().Where(n => _filter == null || n.ProjectId == _filter).ToList();
        var rows = NoteStore.Search(all, SearchBox.Text)
            .Select(n => new NoteListRow(n.Id, Heading(n), n.Updated.ToString("ddd d MMM HH:mm"), Preview(n)))
            .ToList();
        _listing = true;
        NoteList.ItemsSource = rows;
        NoteList.SelectedItem = rows.FirstOrDefault(r => r.Id == selectId);
        _listing = false;
        CountText.Text = all.Count == 1 ? "1 note" : $"{all.Count} notes";
    }

    static string Heading(UserNote n)
    {
        if (n.Title.Trim().Length > 0) return n.Title.Trim();
        var firstLine = n.Body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (firstLine == null) return "(empty note)";
        return firstLine.Length > 60 ? firstLine[..60] + "..." : firstLine;
    }

    static string Preview(UserNote n)
    {
        // With no title, the first line is already the heading, so the preview starts after it.
        var lines = n.Body.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (n.Title.Trim().Length == 0 && lines.Count > 0) lines.RemoveAt(0);
        var flat = string.Join(" ", lines);
        return flat.Length > 90 ? flat[..90] + "..." : flat;
    }

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (NoteList == null) return;
        Reload(_current?.Id);
    }

    /// <summary>Opens a note in the editor, clearing the search first so it is in the list.</summary>
    public void ShowNote(string id)
    {
        _filter = null;
        _filterSig = "";
        SearchBox.Text = "";
        Reload(id);
        if (NoteList.SelectedItem is not NoteListRow) return;
        var note = Store.LoadAll().FirstOrDefault(n => n.Id == id);
        if (note != null) Open(note, saved: true);
    }

    void NoteList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_listing) return;
        FlushPending();
        if (NoteList.SelectedItem is not NoteListRow row) return;
        var note = Store.LoadAll().FirstOrDefault(n => n.Id == row.Id);
        if (note != null) Open(note, saved: true);
    }

    // ------------------------------------------------------------------ the editor

    void Open(UserNote note, bool saved)
    {
        _filling = true;
        _current = note;
        _saved = saved;
        TitleBox.Text = note.Title;
        BodyBox.Text = note.Body;
        _filling = false;
        _dirty = false;
        Editor.Visibility = Visibility.Visible;
        Empty.Visibility = Visibility.Collapsed;
        StatusText.Text = saved ? $"Saved {note.Updated:HH:mm}" : "Not saved yet. Start typing to keep it.";
        var projects = App.Host.Projects.Items;
        ProjectPanel.Visibility = projects.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Ui.FillChips(ProjectPanel, new[] { ("No project", (object?)null) }.Concat(projects.Select(p => (p.Name, (object?)p.Id))), note.ProjectId, id =>
        {
            if (_current == null) return;
            _current.ProjectId = (string?)id;
            CopyAllBtn.Visibility = id == null ? Visibility.Collapsed : Visibility.Visible;
            _dirty = true;
            FlushPending();
        });
        CopyAllBtn.Visibility = note.ProjectId == null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Opens a new, empty note filed under a project.</summary>
    public void NewFor(string? projectId)
    {
        FlushPending();
        NoteList.SelectedItem = null;
        Open(new UserNote { ProjectId = projectId }, saved: false);
        TitleBox.Focus();
    }

    void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.ProjectId is not string pid) return;
        FlushPending();
        var notes = Store.LoadAll().Where(n => n.ProjectId == pid).OrderBy(n => n.Created).ToList();
        var text = string.Join("\r\n\r\n---\r\n\r\n", notes.Select(n => (n.Title.Trim().Length > 0 ? n.Title.Trim() + "\r\n\r\n" : "") + n.Body.Trim()));
        bool copied = notes.Count > 0 && Ui.Copy(text);
        if (copied) _copiedId = _current.Id;
        StatusText.Text = notes.Count == 0 ? "No saved notes for this project yet."
            : copied ? $"Copied {notes.Count} note{(notes.Count == 1 ? "" : "s")} for {App.Host.Projects.Get(pid)?.Name}, oldest first.{NextF9}" : "The clipboard was busy. Try again.";
        RefreshVoice();
    }

    string NextF9 => App.Host.Settings.Voice.Enabled ? $" The next {Voice.HotkeyText} starts a new note." : "";

    // ------------------------------------------------------------------ voice notes

    public string? VoiceNoteId => _current != null && _copiedId != _current.Id ? _current.Id : null;

    public bool TryAppend(string noteId, string text, bool newRecording, bool lowConfidence)
    {
        if (_current?.Id != noteId) return false;
        var add = VoiceText.Addition(BodyBox.Text, text, newRecording, lowConfidence);
        if (add.Length == 0) return true;
        bool atEnd = BodyBox.CaretIndex >= BodyBox.Text.Length;
        BodyBox.AppendText(add);        // counts as an edit, so it is saved like typing
        if (atEnd) { BodyBox.CaretIndex = BodyBox.Text.Length; BodyBox.ScrollToEnd(); }
        _copiedId = null;
        FlushPending();
        return true;
    }

    public void ShowNew(UserNote note)
    {
        _copiedId = null;
        ShowNote(note.Id);
    }

    public void Dropped(string noteId)
    {
        if (_current?.Id != noteId) return;
        _saveTimer.Stop();
        Close();
        Reload(null);
    }

    void RefreshVoice()
    {
        var v = Voice;
        var cfg = App.Host.Settings.Voice;
        VoiceSwitch.IsChecked = cfg.Enabled;
        VoiceSwitch.Content = $"Voice notes ({v.HotkeyText})";
        VoiceStatus.Text = v.Recording ? v.StatusLine()
            : _current != null && cfg.Enabled && v.HotkeyActive && v.NotReady == null && !v.Held && v.WaitingParts == 0
                ? (VoiceNoteId != null ? $"Press {v.HotkeyText} in any app to add to this note." : $"Press {v.HotkeyText} in any app to start a new note (this one was copied).")
                : v.StatusLine();
        VoiceProblemPanel.Visibility = v.Held ? Visibility.Visible : Visibility.Collapsed;
        bool here = v.Recording && _current != null && v.RecordingNoteId == _current.Id;
        RecordBtn.Content = here ? "Stop recording" : v.Recording ? "Recording elsewhere..." : "Record";
        RecordBtn.IsEnabled = !v.Recording || here;
        RecordBtn.ToolTip = cfg.Enabled ? $"Or press {v.HotkeyText} from any app" : "Speak into this note";
        VoiceKeyText.Text = v.HasKey
            ? $"A key ending in ...{cfg.KeyHint} is saved{(cfg.KeySaved is DateTime d ? $" (since {d:d MMM})" : "")}. It is kept encrypted on this PC and never shown."
              + (cfg.KeyRejected ? " The service turned it down last time: paste a new one." : "")
            : "No key saved yet. Make one for HashBoard in your transcription service's dashboard, then paste it here.";
        VoiceCheckBtn.IsEnabled = VoiceForgetBtn.IsEnabled = v.HasKey;
    }

    void FillVoiceSetup()
    {
        var cfg = App.Host.Settings.Voice;
        VoiceUrlBox.Text = cfg.ServiceUrl;
        VoiceHotkeyBox.Text = cfg.Hotkey;
        VoiceHintsBox.Text = cfg.Vocabulary;
        List<string> mics;
        try { mics = WaveInDevices(); } catch (Exception) { mics = new(); }
        Ui.FillChips(VoiceMicPanel, new[] { ("Windows default", (object?)"") }.Concat(mics.Select(m => (m, (object?)m))),
            mics.Contains(cfg.Microphone) ? cfg.Microphone : "", m =>
            {
                cfg.Microphone = (string?)m ?? "";
                App.Host.SaveSettings();
            });
        VoiceSetupError.Visibility = Visibility.Collapsed;
    }

    static List<string> WaveInDevices() => HashBoard.Native.WaveIn.Devices();

    void VoiceError(string? text)
    {
        VoiceSetupError.Text = text ?? "";
        VoiceSetupError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void VoiceSetup_Click(object sender, RoutedEventArgs e)
    {
        bool open = VoiceSetup.Visibility != Visibility.Visible;
        if (open) FillVoiceSetup();
        VoiceSetup.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        VoiceSetupBtn.Content = open ? "Hide settings" : "Voice settings";
    }

    void VoiceSwitch_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Host.Settings.Voice;
        cfg.Enabled = VoiceSwitch.IsChecked == true;
        App.Host.SaveSettings();
        Voice.ApplyHotkey();
        if (cfg.Enabled && Voice.NotReady != null && VoiceSetup.Visibility != Visibility.Visible) VoiceSetup_Click(sender, e);
        RefreshVoice();
    }

    void VoiceUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = VoiceUrlBox.Text.Trim().TrimEnd('/');
        if (TranscribeClient.CheckUrl(url) is string bad) { VoiceError(bad); return; }
        var cfg = App.Host.Settings.Voice;
        if (Voice.HasKey && !string.Equals(cfg.ServiceUrl, url, StringComparison.OrdinalIgnoreCase)
            && !Ui.Confirm($"Send your saved key and your voice to {new Uri(url).Host} from now on?\n\nOnly do this if it is your own transcription service."))
            return;
        cfg.ServiceUrl = url;
        App.Host.SaveSettings();
        VoiceError(null);
        RefreshVoice();
    }

    void VoiceKeySave_Click(object sender, RoutedEventArgs e)
    {
        var key = VoiceKeyBox.Password.Trim();
        if (key.Length < 8 || key.Any(char.IsWhiteSpace)) { VoiceError("That doesn't look like a key. Copy the whole key from the service's dashboard."); return; }
        try { Voice.SaveKey(key); }
        catch (Exception ex) { VoiceError("The key couldn't be saved: " + ex.Message); return; }
        VoiceKeyBox.Clear();
        VoiceError(null);
        VoiceKeyCheck_Click(sender, e);
    }

    async void VoiceKeyCheck_Click(object sender, RoutedEventArgs e)
    {
        VoiceCheckBtn.IsEnabled = false;
        VoiceKeyText.Text = "Asking the service (no audio is sent)...";
        var answer = await Voice.CheckKey();
        RefreshVoice();
        VoiceKeyText.Text += " " + answer;
    }

    void VoiceKeyForget_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Forget the saved transcription key?\n\nVoice notes stop working until you paste a key again. The key itself is not changed at the service.")) return;
        Voice.ForgetKey();
        RefreshVoice();
    }

    void VoiceHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (!Hotkey.TryParse(VoiceHotkeyBox.Text, out var key))
        {
            VoiceError("That can't be a hotkey. Use a function key like F9, or Ctrl/Alt/Shift with a letter, e.g. Ctrl+Shift+Space.");
            return;
        }
        App.Host.Settings.Voice.Hotkey = key.Text;
        App.Host.SaveSettings();
        Voice.ApplyHotkey();
        VoiceHotkeyBox.Text = key.Text;
        VoiceError(Voice.HotkeyError);
        RefreshVoice();
    }

    void VoiceHints_Click(object sender, RoutedEventArgs e)
    {
        var text = VoiceHintsBox.Text.Trim();
        if (text.Length > 200) { VoiceError("Keep the hints under 200 characters (the service's limit)."); return; }
        App.Host.Settings.Voice.Vocabulary = text;
        App.Host.SaveSettings();
        VoiceError(null);
    }

    void VoiceRetry_Click(object sender, RoutedEventArgs e) => Voice.Retry();

    void VoiceDiscard_Click(object sender, RoutedEventArgs e)
    {
        if (Ui.Confirm("Discard the part that couldn't be sent?\n\nIts audio is dropped for good. The rest carry on.")) Voice.DiscardFailed();
    }

    void Record_Click(object sender, RoutedEventArgs e)
    {
        if (Voice.Recording) { Voice.StopRecording(); return; }
        if (_current == null) return;
        FlushPending();
        _copiedId = null;
        Voice.StartRecording(_current.Id);
        RefreshVoice();
    }

    void Close()
    {
        _current = null;
        _saved = false;
        _dirty = false;
        Editor.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
    }

    void New_Click(object sender, RoutedEventArgs e)
    {
        NewFor(_filter);
    }

    void Edited(object sender, TextChangedEventArgs e)
    {
        if (_filling || _current == null) return;
        _dirty = true;
        _copiedId = null;       // still being worked on, so F9 keeps adding to it
        StatusText.Text = "Typing...";
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    void FlushPending()
    {
        _saveTimer.Stop();
        SaveCurrent();
    }

    /// <summary>
    /// Writes the open note to the store, then updates the list in place. A note emptied on purpose goes to the trash,
    /// so nothing is lost by accident.
    /// </summary>
    void SaveCurrent()
    {
        if (_current == null || !_dirty) return;
        _current.Title = TitleBox.Text;
        _current.Body = BodyBox.Text;
        try
        {
            if (_current.IsEmpty)
            {
                if (_saved) Store.Trash(_current.Id);
                _saved = false;
                _dirty = false;
                StatusText.Text = "Nothing written, so it isn't kept.";
            }
            else
            {
                Store.Save(_current);
                _saved = true;
                _dirty = false;
                StatusText.Text = $"Saved {_current.Updated:HH:mm}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _dirty = true;
            StatusText.Text = "Couldn't save yet: " + ex.Message + " It will try again as you type.";
            return;
        }
        Reload(_saved ? _current.Id : null);
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        var text = TitleBox.Text.Trim().Length == 0 ? BodyBox.Text : TitleBox.Text.Trim() + "\r\n\r\n" + BodyBox.Text;
        try
        {
            Clipboard.SetText(text);
            if (_current != null) _copiedId = _current.Id;
            StatusText.Text = "Copied to the clipboard." + NextF9;
            RefreshVoice();
        }
        catch (Exception)
        {
            StatusText.Text = "The clipboard was busy. Try again.";
        }
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        _saveTimer.Stop();
        if (!_saved)
        {
            Close();     // never saved, so there is nothing to delete
            return;
        }
        if (!Ui.Confirm("Move this note to the trash?\n\nIt is kept in the notes\\trash folder, so you can still get it back."))
            return;
        try { Store.Trash(_current.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "Couldn't move it to the trash: " + ex.Message;
            return;
        }
        Close();
        Reload(null);
    }

    void Page_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FlushPending();
            e.Handled = true;
        }
    }
}
