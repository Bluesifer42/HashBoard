using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HashBoard.Core;
using HashBoard.Services;

namespace HashBoard.Pages;

public sealed record ProjectRow(string Id, string Name, string Sub, string Star, Brush Edge, string Chip, Brush ChipBg, Brush ChipFg, Visibility ChipVisibility);

/// <summary>
/// Projects: a list on the left (each row takes dropped files), one project on the right. The text boxes are filled
/// only when another project is picked; the live parts (sessions, moves, services) are rebuilt only when they change.
/// </summary>
public partial class ProjectsPage : UserControl, IPage
{
    string? _selectedId, _shownId;
    string _dynSig = "";
    List<UserNote> _notes = new();
    DateTime? _notesAt;

    public ProjectsPage()
    {
        InitializeComponent();
        FillSettings();
    }

    ProjectService Projects => App.Host.Projects;
    SessionHub Hub => App.Host.Sessions;
    ProjectSettings Cfg => App.Host.Settings.Projects;
    Project? Selected => Projects.Get(_selectedId);

    public void Select(string? id) { _selectedId = id; Refresh(); }

    // ------------------------------------------------------------------ the list
    public void Refresh()
    {
        var now = DateTime.Now;
        var focus = Projects.Focus;
        var waitingKeys = Hub.Waiting(now).SelectMany(r => Hub.ShowingIn(r).Select(p => p.Id)).ToHashSet();
        var rows = Projects.Items.Select(p =>
        {
            var (at, approx) = Hub.LastActivity(p);
            bool quiet = ProjectRules.IsQuiet(p, at, now, Cfg.QuietDays);
            int open = Projects.Todos.Count(t => t.ProjectId == p.Id && t.Done == null);
            string chip = waitingKeys.Contains(p.Id) ? "waiting" : quiet ? $"quiet {(int)(now - at).TotalDays} d" : open > 0 ? $"{open} for you" : "";
            string sub = ProjectRules.StateText(p.State) + "  ·  " + (p.NextStep.Length > 0 ? p.NextStep : "no next step");
            return new ProjectRow(p.Id, p.Name, sub, p == focus ? "\uE735" : "",
                Ui.Res(p.Id == _selectedId ? "Accent" : "Border"), chip,
                Ui.Res(waitingKeys.Contains(p.Id) ? "AccentSoft" : "Surface2"), Ui.Res(waitingKeys.Contains(p.Id) ? "Accent" : quiet ? "Warn" : "Muted"),
                chip.Length > 0 ? Visibility.Visible : Visibility.Collapsed);
        }).ToList();
        Ui.SetRows(List, rows);
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var p = Selected;
        Detail.Visibility = p != null ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = p == null ? Visibility.Visible : Visibility.Collapsed;
        if (p == null) { _shownId = null; return; }
        if (p.Id != _shownId) FillDetail(p);
        RefreshLive(p, now);
    }

    void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProjectRow row }) Select(row.Id);
    }

    void New_Click(object sender, RoutedEventArgs e)
    {
        int n = 1;
        string name;
        do name = n == 1 ? "New project" : $"New project {n}"; while (Projects.Find(name) != null && ++n < 1000);
        var p = new Project { Name = name };
        var error = Projects.Save(p);
        if (error != null) { ShowListStatus(error, true); return; }
        Select(p.Id);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    void ShowListStatus(string text, bool bad = false)
    {
        ListStatus.Text = text;
        ListStatus.Foreground = Ui.Res(bad ? "Danger" : "Muted");
        ListStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ the text parts (filled when another project is picked)
    void FillDetail(Project p)
    {
        _shownId = p.Id;
        _dynSig = "";
        _notesAt = null;
        NameBox.Text = p.Name;
        NameError.Visibility = Visibility.Collapsed;
        NextBox.Text = p.NextStep;
        FocusSwitch.IsChecked = Cfg.FocusProjectId == p.Id;
        DropResult.Visibility = Visibility.Collapsed;
        Ui.FillChips(StatePanel, Enum.GetValues<ProjectState>().Select(s => (ProjectRules.StateText(s), (object?)s)), p.State, s =>
        {
            p.State = (ProjectState)s!;
            p.Touched = DateTime.Now;
            Projects.Save(p);
        });
        Detail.ScrollToTop();
    }

    void Name_LostFocus(object sender, RoutedEventArgs e) => SaveName();
    void Name_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { SaveName(); e.Handled = true; } }

    void SaveName()
    {
        if (Selected is not { } p || NameBox.Text.Trim() == p.Name) return;
        var old = p.Name;
        p.Name = NameBox.Text.Trim();
        var error = Projects.Save(p);
        if (error != null) p.Name = old;
        NameError.Text = error ?? "";
        NameError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void Next_LostFocus(object sender, RoutedEventArgs e) => SaveNext();
    void Next_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { SaveNext(); e.Handled = true; } }
    void Next_Changed(object sender, TextChangedEventArgs e) => NextHint.Visibility = NextBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void SaveNext()
    {
        if (Selected is not { } p || NextBox.Text.Trim() == p.NextStep) return;
        p.NextStep = NextBox.Text.Trim();
        p.Touched = DateTime.Now;
        Projects.Save(p);
    }

    void Focus_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } p) Projects.SetFocus(FocusSwitch.IsChecked == true ? p : null);
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        if (!Ui.Confirm($"Delete the project \"{p.Name}\"?\n\nOnly HashBoard's record of it goes (into projects\\trash). Its folders, files, notes, checklist items and agent sessions are not touched."))
            return;
        Projects.Delete(p);
        _selectedId = null;
        Hub.ScanSoon();
        Refresh();
    }

    // ------------------------------------------------------------------ the live parts
    void RefreshLive(Project p, DateTime now)
    {
        if (_notesAt == null || Hub.LastScan > _notesAt) { _notes = App.Host.Notes.LoadAll().Where(n => n.ProjectId == p.Id).OrderBy(n => n.Created).ToList(); _notesAt = Hub.LastScan ?? now; }
        var sessions = Hub.For(p);
        var unsure = Hub.UnsureFor(p);
        var moves = Projects.MovesFor(p, 8);
        var todos = Projects.Todos.Where(t => t.ProjectId == p.Id && t.Done == null).OrderBy(t => t.Created).ToList();
        var services = App.Host.Services.Items;
        // Rebuilt only when something shown here changes, and at most once a minute for the "x min ago" times.
        string sig = string.Join("|",
            p.Updated.Ticks, p.Access, Cfg.OpenInClaude, Cfg.FocusProjectId, now.ToString("HH:mm"), SessionFiles.Opened, Hub.LastScan,
            string.Join(",", p.Folders.Select(f => f.Path + f.IncludeSubfolders)),
            string.Join(",", p.Services), string.Join(",", services.Select(s => s.Def.Name + s.State)),
            string.Join(",", sessions.Select(r => r.Listing.Key + r.Listing.Size + r.Access + (r.Details?.StatusAt(now)))),
            string.Join(",", unsure.Select(r => r.Listing.Key)),
            string.Join(",", moves.Select(m => m.Id + m.Status)), string.Join(",", todos.Select(t => t.Id)),
            string.Join(",", _notes.Select(n => n.Id + n.Updated.Ticks)));
        if (sig == _dynSig) return;
        _dynSig = sig;

        var (at, approx) = Hub.LastActivity(p);
        bool quiet = ProjectRules.IsQuiet(p, at, now, Cfg.QuietDays);
        ActivityText.Text = $"Last sign of activity: {TimeText.Relative(at, now)}{(approx ? " (approximate)" : "")}."
            + (quiet ? $" It has gone quiet: nothing for {Cfg.QuietDays} days or more." : "");
        ActivityText.Foreground = Ui.Res(quiet ? "Warn" : "Muted");
        FocusSwitch.IsChecked = Cfg.FocusProjectId == p.Id;

        BuildFolders(p);
        BuildServices(p);
        BuildSessions(p, sessions, unsure, now);
        BuildInbox(p, moves, now);
        BuildTodos(todos, now);
        BuildNotes();
    }

    static Grid Row(UIElement main, params UIElement[] right)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(main);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var r in right) panel.Children.Add(r);
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(panel, 1);
        g.Children.Add(panel);
        return g;
    }

    static StackPanel TwoLines(string top, string bottom, bool bold = true)
    {
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = top, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
        if (bottom.Length > 0) s.Children.Add(new TextBlock { Text = bottom, Style = Ui.Style("MutedText"), TextWrapping = TextWrapping.Wrap });
        return s;
    }

    // folders
    void BuildFolders(Project p)
    {
        FolderList.Children.Clear();
        if (p.Folders.Count == 0) FolderList.Children.Add(Ui.Muted("No folder yet. Add the project's folder so its agent sessions, inbox and activity can be found."));
        foreach (var f in p.Folders)
        {
            var sub = new CheckBox { Style = Ui.Style("Switch"), Content = "and its subfolders", IsChecked = f.IncludeSubfolders, Margin = new Thickness(10, 0, 6, 0), Tag = f };
            sub.Click += (_, _) => { f.IncludeSubfolders = sub.IsChecked == true; Projects.Save(p); Hub.ScanSoon(); };
            bool exists = Directory.Exists(f.Path);
            FolderList.Children.Add(Row(TwoLines(f.Path, exists ? "" : "This folder is not there right now.", bold: false), sub,
                Ui.Ghost("Open", (_, _) => Ui.Open(f.Path)), Ui.Ghost("Remove", (_, _) => { p.Folders.Remove(f); Projects.Save(p); Hub.ScanSoon(); })));
        }
    }

    async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = $"A folder that belongs to {p.Name}" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var path = ProjectRules.Normal(dialog.FolderName);
        if (p.Folders.Any(f => ProjectRules.Normal(f.Path).Equals(path, StringComparison.OrdinalIgnoreCase))) return;
        // A folder that holds many projects (like D:\Projects) should not swallow them all.
        bool holdsOthers = Projects.Items.Any(o => o != p && o.Folders.Any(f => ProjectRules.Covers(new ProjectFolder { Path = path }, f.Path)));
        p.Folders.Add(new ProjectFolder { Path = path, IncludeSubfolders = !holdsOthers });
        p.Touched = DateTime.Now;
        Projects.Save(p);
        if (!p.AccessAsked)
        {
            int found = await Hub.CountFor(p);
            var box = new AccessWindow(p.Name, found) { Owner = Window.GetWindow(this) };
            box.ShowDialog();
            Projects.SetAccess(p, box.Choice, "you");
        }
        Hub.ScanSoon();
    }

    // services
    void BuildServices(Project p)
    {
        ServiceList.Children.Clear();
        var services = App.Host.Services;
        foreach (var name in p.Services.ToList())
        {
            var rt = services.Find(name);
            var dot = new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = Ui.Res(rt == null ? "Border" : ServicesPage.DotKey(rt.State)), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(dot);
            line.Children.Add(TwoLines(name, rt == null ? "not on the Services page any more" : ServiceRules.StateText(rt.State), bold: false));
            ServiceList.Children.Add(Row(line, Ui.Ghost("Remove", (_, _) => { p.Services.Remove(name); Projects.Save(p); })));
        }
        var addable = services.Items.Select(i => i.Def.Name).Where(n => !p.Services.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        ServiceAdd.Children.Clear();
        if (p.Services.Count == 0 && addable.Count == 0) ServiceAdd.Children.Add(Ui.Muted("No services set up on the Services page."));
        foreach (var n in addable)
            ServiceAdd.Children.Add(new Button { Content = "+ " + n, Style = Ui.Style("BtnGhost"), Margin = new Thickness(0, 0, 6, 6) }.With(b => b.Click += (_, _) => { p.Services.Add(n); Projects.Save(p); }));
    }

    // agent sessions
    static string AccessText(SessionAccess a) => a switch
    {
        SessionAccess.Track => "Track on this PC",
        SessionAccess.AgentRead => "Let the dashboard agent read them",
        _ => "Nothing",
    };

    void BuildSessions(Project p, List<SessionRow> sessions, List<SessionRow> unsure, DateTime now)
    {
        AccessInfo.Text = p.Access switch
        {
            SessionAccess.None => $"HashBoard has only looked at the session files' names, sizes and dates. {sessions.Count} session{(sessions.Count == 1 ? "" : "s")} found.",
            SessionAccess.Track => "HashBoard reads each session's title and whether it is waiting for you, on this PC only. Message text is never read.",
            _ => "Like Track. When the catch-up agent is added, it may also read these sessions to tell you what changed.",
        };
        Ui.FillChips(AccessPanel, Enum.GetValues<SessionAccess>().Select(a => (AccessText(a), (object?)a)), p.Access, picked =>
        {
            var level = (SessionAccess)picked!;
            if (level > p.Access && !Ui.Confirm($"{AccessText(level)} for {p.Name}?\n\nHashBoard will read the titles and the waiting status of its {sessions.Count} agent session(s) on this PC. "
                    + "The text of messages, prompts and tool results is never read." + (level == SessionAccess.AgentRead ? "\n\nThe catch-up agent does not exist yet; until it does, this works like Track." : "")))
            { _dynSig = ""; Refresh(); return; }
            Projects.SetAccess(p, level, "you");
        });

        SessionList.Children.Clear();
        foreach (var r in sessions.Take(30))
        {
            var link = p.Sessions.FirstOrDefault(s => s.Key == r.Listing.Key);
            string title = r.Details?.Title ?? $"Session {r.Listing.ShortId}";
            string where = r.Match.Kind == MatchKind.Child ? "  ·  in a subfolder" : r.Match.Kind == MatchKind.Linked ? "  ·  linked by you" : "";
            var others = r.Match.Owners.Where(id => id != p.Id).Select(id => Projects.Get(id)?.Name).OfType<string>().ToList();
            if (others.Count > 0) where += "  ·  shared with " + string.Join(", ", others);
            string status = r.Details is { } d
                ? $"{SessionDetails.StatusText(d.StatusAt(now))}  ·  {(d.LastActivity is DateTime la ? TimeText.Relative(la, now) : "no time")}"
                : r.Approx is DateTime ap ? $"active about {TimeText.Relative(ap, now)} (approximate)" : "no reliable time";
            var controls = new List<UIElement>();
            bool tracked = r.Access >= SessionAccess.Track;
            var track = new CheckBox { Style = Ui.Style("Switch"), Content = "Track", IsChecked = tracked, Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "This session only, whatever the project's setting" };
            track.Click += (_, _) =>
            {
                bool on = track.IsChecked == true;
                if (on && !Ui.Confirm($"Track this one session ({r.Listing.ShortId}) on this PC?\n\nHashBoard will read its title and whether it is waiting for you. Message text is never read."))
                { track.IsChecked = false; return; }
                // The same session in every project that shares it (e.g. one agent for ScanGo, Scran and ScranPOS).
                foreach (var q in Hub.Sharing(r).Where(q => q.Id != p.Id).Prepend(p))
                {
                    var l = q.Sessions.FirstOrDefault(s => s.Key == r.Listing.Key);
                    if (l == null) { l = new SessionLink { Key = r.Listing.Key }; q.Sessions.Add(l); }
                    l.Access = on ? SessionAccess.Track : SessionAccess.None;
                    Projects.Save(q);
                    Hub.AccessChanged(q);
                }
            };
            controls.Add(track);
            controls.Add(Ui.Ghost(link?.Main == true ? "\uE735" : "\uE734", (_, _) =>
            {
                bool wasMain = link?.Main == true;
                foreach (var s in p.Sessions) s.Main = false;
                var l = link ?? new SessionLink { Key = r.Listing.Key };
                if (link == null) p.Sessions.Add(l);
                l.Main = !wasMain;
                Projects.Save(p);
            }, tip: "The project's main agent").With(b => b.FontFamily = new FontFamily("Segoe MDL2 Assets")));
            if (Cfg.OpenInClaude && Hub.OpenUri(r.Listing) is string uri) controls.Add(Ui.Ghost("Open", (_, _) => Ui.Open(uri)));
            controls.Add(Ui.Ghost("Not this project", (_, _) =>
            {
                var l = link ?? new SessionLink { Key = r.Listing.Key };
                if (link == null) p.Sessions.Add(l);
                l.Ignored = true; l.Main = false; l.Access = null;
                Projects.Save(p);
                Hub.AccessChanged(p);
            }));
            SessionList.Children.Add(Row(TwoLines(title, status + where), controls.ToArray()));
        }
        if (sessions.Count > 30) SessionList.Children.Add(Ui.Muted($"...and {sessions.Count - 30} older ones."));
        if (sessions.Count == 0) SessionList.Children.Add(Ui.Muted(p.Folders.Count == 0 ? "Add a folder to find this project's agent sessions." : "No agent sessions found in these folders yet.", 4));

        UnsureList.Children.Clear();
        if (unsure.Count > 0)
        {
            UnsureList.Children.Add(Ui.Muted("These might be this project's: their folder name could mean more than one real folder. They are not read until you say.", 10));
            foreach (var r in unsure.Take(10))
            {
                UnsureList.Children.Add(Row(TwoLines($"Session {r.Listing.ShortId}", "could be " + string.Join(" or ", r.Match.Folders), bold: false),
                    Ui.Ghost("It's this project", (_, _) => { p.Sessions.RemoveAll(s => s.Key == r.Listing.Key); p.Sessions.Add(new SessionLink { Key = r.Listing.Key }); Projects.Save(p); Hub.ScanSoon(); }),
                    Ui.Ghost("Not this project", (_, _) => { p.Sessions.RemoveAll(s => s.Key == r.Listing.Key); p.Sessions.Add(new SessionLink { Key = r.Listing.Key, Ignored = true }); Projects.Save(p); Hub.ScanSoon(); })));
            }
        }
        NewSessionBtn.Visibility = Cfg.OpenInClaude && p.Folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PrivacyText.Text = $"Session files opened since HashBoard started: {SessionFiles.Opened} (all projects)."
            + (Hub.LastScan is DateTime ls ? $" Last look at {ls:HH:mm:ss}." : " First look is under way.");
    }

    void NewSession_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } p && p.Folders.FirstOrDefault() is { } f && Hub.NewSessionUri(f.Path) is string uri) Ui.Open(uri);
    }

    // inbox
    void BuildInbox(Project p, List<MoveRecord> moves, DateTime now)
    {
        var inbox = ProjectRules.InboxFor(p, Cfg.InboxName);
        DropText.Text = inbox == null ? "Add a folder first: the inbox lives inside the project's first folder."
            : $"Drop files here to move them into {inbox}. Nothing is overwritten, and a move can be undone.";
        MoveList.Children.Clear();
        foreach (var m in moves)
        {
            string name = Path.GetFileName(m.Status == MoveStatus.Failed ? m.Source : m.Dest);
            string what = m.Status switch
            {
                MoveStatus.Done => $"moved {TimeText.Relative(m.At, now)} from {Path.GetDirectoryName(m.Source)}",
                MoveStatus.Undone => "moved back",
                MoveStatus.Failed => "not moved: " + m.Error,
                _ => "moving...",
            };
            var right = m.Status == MoveStatus.Done ? new UIElement[] { Ui.Ghost("Undo", (_, _) =>
            {
                var why = Projects.Undo(m);
                ShowDrop(why == null ? $"{name} is back where it came from." : $"Not undone: {why}.", why != null);
            }) } : Array.Empty<UIElement>();
            MoveList.Children.Add(Row(TwoLines(name, what, bold: false), right));
        }
    }

    void OpenInbox_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p || ProjectRules.InboxFor(p, Cfg.InboxName) is not string inbox) return;
        try { Directory.CreateDirectory(inbox); } catch { }
        if (Ui.Open(inbox) is string err) ShowDrop("Could not open it: " + err, true);
    }

    void ShowDrop(string text, bool bad = false)
    {
        DropResult.Text = text;
        DropResult.Foreground = Ui.Res(bad ? "Danger" : "Text");
        DropResult.Visibility = Visibility.Visible;
    }

    // checklist and notes
    void BuildTodos(List<TodoItem> todos, DateTime now)
    {
        TodoList.Children.Clear();
        if (todos.Count == 0) TodoList.Children.Add(Ui.Muted("Nothing waiting for you here."));
        foreach (var t in todos)
            TodoList.Children.Add(Row(TwoLines(t.Text, $"{TodoRules.WhyText(t.Why)}  ·  added by {(t.AddedBy == "you" ? "you" : "an " + t.AddedBy)}  ·  {TimeText.Relative(t.Created, now)}", bold: false),
                Ui.Ghost("Done", (_, _) => Projects.SetDone(t, true, "you"))));
    }

    void BuildNotes()
    {
        NoteList.Children.Clear();
        if (_notes.Count == 0) NoteList.Children.Add(Ui.Muted("No notes for this project yet."));
        foreach (var n in _notes.OrderByDescending(n => n.Updated).Take(12))
        {
            string head = n.Title.Trim().Length > 0 ? n.Title.Trim() : n.Body.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "(empty note)";
            if (head.Length > 80) head = head[..80] + "...";
            NoteList.Children.Add(Row(TwoLines(head, $"{n.Updated:ddd d MMM HH:mm}{(n.Source == "agent" ? "  ·  from an agent" : "")}", bold: false),
                Ui.Ghost("Open", (_, _) => { var w = (MainWindow)Window.GetWindow(this)!; w.Navigate("notes"); w.Page<NotesPage>("notes").ShowNote(n.Id); })));
        }
    }

    void NewNote_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        var w = (MainWindow)Window.GetWindow(this)!;
        w.Navigate("notes");
        w.Page<NotesPage>("notes").NewFor(p.Id);
    }

    void CopyNotes_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        var notes = App.Host.Notes.LoadAll().Where(n => n.ProjectId == p.Id).OrderBy(n => n.Created).ToList();
        if (notes.Count == 0) { ShowDrop("There are no notes for this project to copy."); return; }
        var text = string.Join("\r\n\r\n---\r\n\r\n", notes.Select(n => (n.Title.Trim().Length > 0 ? n.Title.Trim() + "\r\n\r\n" : "") + n.Body.Trim()));
        ShowDrop(Ui.Copy(text) ? $"Copied {notes.Count} note{(notes.Count == 1 ? "" : "s")}, oldest first." : "The clipboard was busy. Try again.");
    }

    // ------------------------------------------------------------------ dropping files
    static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    /// <summary>Always "Copy" to Explorer: HashBoard moves the file itself, so Explorer never deletes a source on its own.</summary>
    void Row_DragOver(object sender, DragEventArgs e) { e.Effects = HasFiles(e) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    void Zone_DragOver(object sender, DragEventArgs e) { e.Effects = HasFiles(e) && Selected != null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }

    async void Row_Drop(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: ProjectRow row } || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        if (Projects.Get(row.Id) is not { } p) return;
        var summary = await DropInto(p, files);
        if (summary != null) ShowListStatus(summary);
    }

    async void Zone_Drop(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        if (Selected is not { } p || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var summary = await DropInto(p, files);
        if (summary != null) ShowDrop(summary);
    }

    /// <summary>Asks first above 20 files or 2 GB, moves them, and says what happened. Null if the owner said no.</summary>
    public static async Task<string?> DropInto(Project p, string[] files)
    {
        long bytes = 0;
        foreach (var f in files) { try { if (File.Exists(f)) bytes += new FileInfo(f).Length; } catch { } }
        if ((files.Length > Inbox.ConfirmOverFiles || bytes > Inbox.ConfirmOverBytes)
            && !Ui.Confirm($"Move {files.Length} item{(files.Length == 1 ? "" : "s")} ({bytes / 1048576.0:N0} MB) into {p.Name}'s inbox?")) return null;
        var results = await App.Host.Projects.Drop(p, files);
        int moved = results.Count(r => r.Move?.Status == MoveStatus.Done);
        var problems = results.Where(r => r.Move?.Status != MoveStatus.Done)
            .Select(r => $"{Path.GetFileName(r.Path.TrimEnd('\\'))}: {r.Refused ?? r.Move?.Error}").ToList();
        return $"Moved {moved} file{(moved == 1 ? "" : "s")} into {p.Name}'s inbox." + (problems.Count > 0 ? $" Not moved: {string.Join("; ", problems.Take(5))}{(problems.Count > 5 ? "..." : "")}." : "");
    }

    // ------------------------------------------------------------------ settings for all projects
    void FillSettings()
    {
        QuietBox.Text = Cfg.QuietDays.ToString();
        WaitingBox.Text = Cfg.WaitingHours.ToString();
        InboxBox.Text = Cfg.InboxName;
        SessionsBox.Text = Cfg.SessionsFolder;
        OpenSwitch.IsChecked = Cfg.OpenInClaude;
    }

    void Settings_LostFocus(object sender, RoutedEventArgs e)
    {
        string? error = null;
        if (Ui.TryInt(QuietBox.Text, 1, 3650, out int days)) Cfg.QuietDays = days; else error = "Gone quiet: a whole number of days, 1 or more.";
        if (Ui.TryInt(WaitingBox.Text, 1, 720, out int hours)) Cfg.WaitingHours = hours; else error ??= "Waiting: a whole number of hours, 1 to 720.";
        var inbox = InboxBox.Text.Trim();
        if (inbox.Length > 0 && inbox.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && inbox is not ("." or "..")) Cfg.InboxName = inbox;
        else error ??= "The inbox folder name can't be empty or contain \\ / : * ? \" < > |.";
        var folder = SessionsBox.Text.Trim().Trim('"');
        if (folder.Length == 0 || Directory.Exists(folder)) Cfg.SessionsFolder = folder; else error ??= "That sessions folder doesn't exist.";
        App.Host.SaveSettings();
        App.Host.Sessions.Reconfigure();
        SettingsError.Text = error ?? "";
        SettingsError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        _dynSig = "";
    }

    void SessionsBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Where agent sessions are kept" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        SessionsBox.Text = dialog.FolderName;
        Settings_LostFocus(sender, e);
    }

    void OpenSwitch_Click(object sender, RoutedEventArgs e)
    {
        Cfg.OpenInClaude = OpenSwitch.IsChecked == true;
        App.Host.SaveSettings();
        _dynSig = "";
        Refresh();
    }
}

static class UiExtensions
{
    /// <summary>Set something up inline: new Button { ... }.With(b => b.Click += ...).</summary>
    public static T With<T>(this T item, Action<T> setup) { setup(item); return item; }
}
