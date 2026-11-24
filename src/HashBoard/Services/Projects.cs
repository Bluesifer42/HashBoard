using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>Projects, the "For you" checklist and the inbox move log. Everything here runs on the UI thread except file moves.</summary>
public sealed class ProjectService
{
    readonly AppHost _host;
    readonly string _movesPath = AppPaths.File("moves.json");
    readonly object _movesLock = new();

    public FolderStore<Project> Store { get; } = new(AppPaths.File("projects"));
    public FolderStore<TodoItem> TodoStore { get; } = new(AppPaths.File("todos"));
    public List<Project> Items { get; private set; } = new();
    public List<TodoItem> Todos { get; private set; } = new();
    public MoveLog Moves { get; }
    public event Action? Changed;

    public ProjectService(AppHost host)
    {
        _host = host;
        Reload();
        Moves = JsonFile.Load<MoveLog>(_movesPath);
        // A move still marked "Moving" means HashBoard stopped half-way: where the file is now says how it ended.
        bool settled = false;
        foreach (var r in Moves.Items.Where(r => r.Status == MoveStatus.Moving))
        {
            r.Status = Inbox.Settle(r, File.Exists);
            if (r.Status == MoveStatus.Failed) r.Error = "HashBoard stopped during the move; the file was left where it was";
            settled = true;
        }
        if (settled) SaveMoves();
    }

    ProjectSettings Cfg => _host.Settings.Projects;

    public void Reload()
    {
        Items = Store.LoadAll().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Todos = TodoStore.LoadAll();
    }

    public Project? Get(string? id) => id == null ? null : Items.FirstOrDefault(p => p.Id == id);
    public Project? Find(string? name) => ProjectRules.Find(Items, name);
    public Project? Focus => Get(Cfg.FocusProjectId);

    /// <summary>The project for an agent: by name if given, else the folder it works in, else the focus project.</summary>
    public Project? ForAgent(string? name, string? cwd) =>
        !string.IsNullOrWhiteSpace(name) ? Find(name) : ProjectRules.ForPath(Items, cwd) ?? Focus;

    // ------------------------------------------------------------ projects
    /// <summary>Adds or updates a project. Returns null, or what to fix.</summary>
    public string? Save(Project p)
    {
        var error = ProjectRules.ValidateName(p.Name, Items, p.Id);
        if (error != null) return error;
        p.Name = p.Name.Trim();
        p.Folders = p.Folders.Where(f => !string.IsNullOrWhiteSpace(f.Path)).ToList();
        try { Store.Save(p); }
        catch (Exception ex) { return "Could not save the project: " + ex.Message; }
        if (!Items.Contains(p)) Items.Add(p);
        Items = Items.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        Changed?.Invoke();
        return null;
    }

    /// <summary>
    /// Sets what HashBoard may see of a project's agent chats (the owner on the Projects page, or an agent the owner
    /// said yes to in chat). The question counts as answered, its checklist item is closed, and lowering it drops
    /// anything already read at once.
    /// </summary>
    public string? SetAccess(Project p, SessionAccess level, string by)
    {
        p.Access = level;
        p.AccessAsked = true;
        if (Save(p) is string error) return error;
        foreach (var t in Todos.Where(t => t.Done == null && t.ProjectId == p.Id && t.Text.StartsWith(ProjectRules.AccessTodoStart, StringComparison.Ordinal)).ToList())
            SetDone(t, true, by);
        _host.Sessions.AccessChanged(p);
        return null;
    }

    /// <summary>Marks that the owner did something with it, for "gone quiet".</summary>
    public void Touch(Project p)
    {
        p.Touched = DateTime.Now;
        try { Store.Save(p); } catch (Exception ex) { Log.Write("project save failed: " + ex.Message); }
    }

    /// <summary>Moves it to the trash folder. Its notes, checklist items and the files in its folders are left alone.</summary>
    public void Delete(Project p)
    {
        try { Store.Trash(p.Id); } catch (Exception ex) { Log.Write("project trash failed: " + ex.Message); return; }
        Items.Remove(p);
        if (Cfg.FocusProjectId == p.Id) { Cfg.FocusProjectId = null; _host.SaveSettings(); }
        Changed?.Invoke();
    }

    public void SetFocus(Project? p)
    {
        Cfg.FocusProjectId = p?.Id;
        _host.SaveSettings();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------ the checklist
    public int OpenTodos => Todos.Count(t => t.Done == null);

    public TodoItem AddTodo(string text, TodoWhy why, string whyNote, string? projectId, string addedBy)
    {
        var t = new TodoItem
        {
            Text = text.Trim().Length > TodoRules.MaxText ? text.Trim()[..TodoRules.MaxText] : text.Trim(),
            Why = why, WhyNote = TodoRules.Clip(whyNote, TodoRules.MaxNote), ProjectId = projectId, AddedBy = addedBy,
        };
        TodoStore.Save(t);
        Todos.Add(t);
        Changed?.Invoke();
        return t;
    }

    /// <summary>Sets (or clears) the steps/directions on an item, e.g. when an agent writes a walkthrough for it.</summary>
    public void SetNote(TodoItem t, string note)
    {
        t.WhyNote = TodoRules.Clip(note, TodoRules.MaxNote);
        t.Updated = DateTime.Now;
        try { TodoStore.Save(t); } catch (Exception ex) { Log.Write("checklist save failed: " + ex.Message); }
        Changed?.Invoke();
    }

    public void SetDone(TodoItem t, bool done, string by)
    {
        t.Done = done ? DateTime.Now : null;
        t.DoneBy = done ? by : "";
        try { TodoStore.Save(t); } catch (Exception ex) { Log.Write("checklist save failed: " + ex.Message); }
        Changed?.Invoke();
    }

    public void DeleteTodo(TodoItem t)
    {
        try { TodoStore.Trash(t.Id); } catch (Exception ex) { Log.Write("checklist trash failed: " + ex.Message); return; }
        Todos.Remove(t);
        Changed?.Invoke();
    }

    // ------------------------------------------------------------ dropping files into the inbox
    /// <summary>What happened to each dropped path. Refused ones were never touched.</summary>
    public sealed record DropResult(string Path, MoveRecord? Move, string? Refused);

    /// <summary>
    /// Moves dropped files into the project's inbox, one at a time, on a background thread. Each file is checked
    /// again right before it moves, never overwrites anything, and is logged before and after so a move can be undone.
    /// </summary>
    public async Task<List<DropResult>> Drop(Project p, IReadOnlyList<string> paths)
    {
        var results = new List<DropResult>();
        var inbox = ProjectRules.InboxFor(p, Cfg.InboxName);
        if (inbox == null) { results.AddRange(paths.Select(x => new DropResult(x, null, "this project has no folder yet"))); return results; }
        string inboxName = Cfg.InboxName;
        string sessionStore = _host.Sessions.Root;
        await Task.Run(() =>
        {
            try { Directory.CreateDirectory(inbox); }
            catch (Exception ex) { results.AddRange(paths.Select(x => new DropResult(x, null, "the inbox folder could not be made: " + ex.Message))); return; }
            EnsureGitIgnore(p, inbox, inboxName);
            foreach (var src in paths)
            {
                bool isDir = Directory.Exists(src);
                var refused = Inbox.Refuse(src, isDir, inbox, AppPaths.DataDir, sessionStore);
                if (refused == null && !File.Exists(src)) refused = "it is no longer there";
                if (refused != null) { results.Add(new DropResult(src, null, refused)); continue; }
                var rec = new MoveRecord { Source = src, Dest = Inbox.FreeName(inbox, Path.GetFileName(src), x => File.Exists(x) || Directory.Exists(x)), ProjectId = p.Id };
                lock (_movesLock) { Moves.Add(rec); SaveMoves(); }
                try { File.Move(src, rec.Dest, overwrite: false); rec.Status = MoveStatus.Done; }
                catch (Exception ex) { rec.Status = MoveStatus.Failed; rec.Error = ex.Message; }
                lock (_movesLock) SaveMoves();
                Log.Write($"inbox: {(rec.Status == MoveStatus.Done ? "moved" : "could not move")} a file into {p.Name}'s inbox{(rec.Error.Length > 0 ? ": " + rec.Error : "")}");
                results.Add(new DropResult(src, rec, null));
            }
        });
        Touch(p);
        Changed?.Invoke();
        return results;
    }

    /// <summary>Puts a moved file back where it came from. Returns null, or why not.</summary>
    public string? Undo(MoveRecord r)
    {
        var why = Inbox.CanUndo(r, File.Exists);
        if (why != null) return why;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(r.Source)!);
            File.Move(r.Dest, r.Source, overwrite: false);
            r.Status = MoveStatus.Undone;
        }
        catch (Exception ex) { return ex.Message; }
        lock (_movesLock) SaveMoves();
        Changed?.Invoke();
        return null;
    }

    public List<MoveRecord> MovesFor(Project p, int take = 20)
    {
        lock (_movesLock) return Moves.Items.Where(m => m.ProjectId == p.Id).Take(take).ToList();
    }

    /// <summary>In a git project, the inbox is added to .gitignore once, so dropped files are never committed by accident.</summary>
    static void EnsureGitIgnore(Project p, string inbox, string inboxName)
    {
        try
        {
            var root = p.Folders.Select(f => f.Path).FirstOrDefault(f => !string.IsNullOrWhiteSpace(f));
            if (root == null) return;
            root = ProjectRules.Normal(root);
            if (!(Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")))) return;
            if (!ProjectRules.Normal(inbox).Equals(Path.Combine(root, inboxName.Trim()), StringComparison.OrdinalIgnoreCase)) return;
            var gi = Path.Combine(root, ".gitignore");
            var existing = File.Exists(gi) ? File.ReadAllText(gi) : "";
            var line = Inbox.GitIgnoreLine(existing, inboxName);
            if (line == null) return;
            var sep = existing.Length == 0 || existing.EndsWith('\n') ? "" : Environment.NewLine;
            File.AppendAllText(gi, $"{sep}# HashBoard's inbox for dropped files{Environment.NewLine}{line}{Environment.NewLine}");
            Log.Write($"inbox: added {line} to {p.Name}'s .gitignore");
        }
        catch (Exception ex) { Log.Write("inbox: .gitignore not updated: " + ex.Message); }
    }

    void SaveMoves()
    {
        try { JsonFile.Save(_movesPath, Moves); } catch (Exception ex) { Log.Write("move log save failed: " + ex.Message); }
    }
}

/// <summary>
/// Looks at the agent sessions every 30 seconds, on a background thread, using a copy of the projects so nothing
/// changes under it. Only sessions the owner allowed are opened; nothing from them is logged or sent anywhere.
/// </summary>
public sealed class SessionHub : IDisposable
{
    readonly AppHost _host;
    readonly string _obsPath = AppPaths.File("session-observations.json");
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    SessionScanner _scanner;
    bool _scanning, _again;
    string? _savedObs;
    List<UserNote> _notes = new();

    public List<SessionRow> Rows { get; private set; } = new();
    public DateTime? LastScan { get; private set; }
    public string Root { get; private set; }
    public event Action? Changed;

    public SessionHub(AppHost host)
    {
        _host = host;
        Root = ClaudeCodeSource.DefaultRoot(host.Settings.Projects.SessionsFolder);
        _scanner = new SessionScanner(new ClaudeCodeSource(Root), JsonFile.Load<SessionObservations>(_obsPath));
        _timer.Tick += (_, _) => ScanSoon();
    }

    public void Start() { _timer.Start(); ScanSoon(); }

    /// <summary>The sessions folder setting changed: start again from there.</summary>
    public void Reconfigure()
    {
        var root = ClaudeCodeSource.DefaultRoot(_host.Settings.Projects.SessionsFolder);
        if (root.Equals(Root, StringComparison.OrdinalIgnoreCase)) return;
        Root = root;
        _scanner = new SessionScanner(new ClaudeCodeSource(Root), _scanner.Observations);
        Rows = new();
        ScanSoon();
    }

    /// <summary>
    /// Access was lowered: anything this project may no longer show disappears now, not at the next look.
    /// </summary>
    public void AccessChanged(Project p)
    {
        Rows = Rows.Select(r => r.Match.BelongsTo(p.Id) && ShowingIn(r).Count == 0
            ? r with { Details = null, Access = SessionAccess.None } : r).ToList();
        Changed?.Invoke();
        ScanSoon();
    }

    public async void ScanSoon()
    {
        if (_scanning) { _again = true; return; }
        _scanning = true;
        try
        {
            do
            {
                _again = false;
                var projects = JsonSerializer.Deserialize<List<Project>>(JsonSerializer.Serialize(_host.Projects.Items, JsonFile.Options), JsonFile.Options)!;
                var now = DateTime.Now;
                var scanner = _scanner;
                var rows = await Task.Run(() =>
                {
                    var result = scanner.Scan(projects, now);
                    // Written only when a size or growth time changed, not every 30 seconds.
                    var json = JsonSerializer.Serialize(scanner.Observations, JsonFile.Options);
                    if (json != _savedObs)
                    {
                        try { JsonFile.Save(_obsPath, scanner.Observations); _savedObs = json; } catch { }
                    }
                    return result;
                });
                if (!ReferenceEquals(scanner, _scanner)) { _again = true; continue; }
                Rows = rows;
                LastScan = now;
                try { _notes = _host.Notes.LoadAll(); } catch { }
                Changed?.Invoke();
            } while (_again);
        }
        catch (Exception ex) { Log.Write("session scan failed: " + ex.GetType().Name + ": " + ex.Message); }
        finally { _scanning = false; }
    }

    public string? OpenUri(SessionListing l) => _scanner.Source.OpenUri(l);
    public string? NewSessionUri(string folder) => _scanner.Source.NewSessionUri(folder);

    /// <summary>How many sessions would be this project's, from names, sizes and dates only (for the access question).</summary>
    public Task<int> CountFor(Project p)
    {
        var copy = JsonSerializer.Deserialize<Project>(JsonSerializer.Serialize(p, JsonFile.Options), JsonFile.Options)!;
        var source = _scanner.Source;
        return Task.Run(() =>
        {
            try
            {
                var one = new List<Project> { copy };
                return source.List().Count(l => SessionMatcher.Match(l, source.FoldersOf(l), one).Kind is MatchKind.Exact or MatchKind.Child);
            }
            catch { return 0; }
        });
    }

    /// <summary>
    /// The project's own sessions (sure matches, including ones it shares with projects in the same folder), newest
    /// first - each as THIS project may show it: titles and status only if its own access is Track or more.
    /// </summary>
    public List<SessionRow> For(Project p) => Rows
        .Where(r => r.Match.BelongsTo(p.Id) && r.Match.Kind is MatchKind.Linked or MatchKind.Exact or MatchKind.Child)
        .Select(r =>
        {
            var level = SessionGate.AccessOf(p, r.Listing.Key, Sharing(r));
            return level >= SessionAccess.Track && r.Details != null ? r with { Access = level } : r with { Details = null, Access = SessionAccess.None };
        })
        .OrderByDescending(r => r.Details?.LastActivity ?? r.Approx ?? DateTime.MinValue).ToList();

    /// <summary>Every project a session surely belongs to (one agent can work on several projects in one folder).</summary>
    public List<Project> Sharing(SessionRow r) => r.Match.Owners.Select(id => _host.Projects.Get(id)).OfType<Project>().ToList();

    /// <summary>The projects a session may be shown in: those it belongs to whose own access lets HashBoard show it.</summary>
    public List<Project> ShowingIn(SessionRow r)
    {
        var sharing = Sharing(r);
        return sharing.Where(p => SessionGate.AccessOf(p, r.Listing.Key, sharing) >= SessionAccess.Track).ToList();
    }

    /// <summary>Sessions that might be this project's but need the owner to say so.</summary>
    public List<SessionRow> UnsureFor(Project p) => Rows
        .Where(r => r.Match.Kind == MatchKind.Unsure && !p.Sessions.Any(s => s.Key == r.Listing.Key && s.Ignored)
                    && (r.Match.ProjectId == p.Id || r.Match.Folders.Any(f => ProjectRules.ForPath(new[] { p }, f) != null)))
        .ToList();

    /// <summary>
    /// Sessions (with Track access) that are waiting for the owner: questions first, then tools waiting for an OK,
    /// then finished turns; the longest waiting first within each.
    /// </summary>
    public List<SessionRow> Waiting(DateTime now) => Rows
        .Where(r => r.Details?.IsWaiting(now, _host.Settings.Projects.WaitingHours) == true && ShowingIn(r).Count > 0)
        .OrderBy(r => r.Details!.StatusAt(now) switch { SessionStatus.NeedsAnswer => 0, SessionStatus.ToolRunning => 1, _ => 2 })
        .ThenBy(r => r.Details!.StatusSince ?? DateTime.MaxValue).ToList();

    /// <summary>
    /// The newest sign of life for a project: its sessions (exact times with Track, else approximate), its notes,
    /// its checklist, and the last time the owner did something with it here.
    /// </summary>
    public (DateTime at, bool approx) LastActivity(Project p)
    {
        DateTime best = p.Touched;
        bool approx = false;
        foreach (var r in For(p))
        {
            if (r.Details?.LastActivity is DateTime exact) { if (exact > best) { best = exact; approx = false; } }
            else if (r.Approx is DateTime guess && guess > best) { best = guess; approx = true; }
        }
        foreach (var n in _notes.Where(n => n.ProjectId == p.Id)) if (n.Updated > best) { best = n.Updated; approx = false; }
        foreach (var t in _host.Projects.Todos.Where(t => t.ProjectId == p.Id))
        {
            var at = t.Done ?? t.Created;
            if (at > best) { best = at; approx = false; }
        }
        return (best, approx);
    }

    public List<Project> GoneQuiet(DateTime now)
    {
        int days = _host.Settings.Projects.QuietDays;
        return _host.Projects.Items.Where(p => ProjectRules.IsQuiet(p, LastActivity(p).at, now, days))
            .OrderBy(p => LastActivity(p).at).ToList();
    }

    public void Dispose() => _timer.Stop();
}
