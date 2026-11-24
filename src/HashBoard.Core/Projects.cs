using System.IO;

namespace HashBoard.Core;

// Projects: what each one is doing and what has gone quiet. Plain data and rules only; the app does the rest.

public enum ProjectState { Active, Paused, Shipped, Idea }

/// <summary>
/// How much HashBoard may see of a project's agent sessions. None = file names, sizes and dates only.
/// Track = titles and "waiting for you" on this PC. AgentRead = Track, and the catch-up agent may read them.
/// </summary>
public enum SessionAccess { None = 0, Track = 1, AgentRead = 2 }

public sealed class ProjectSettings
{
    /// <summary>An Active project with nothing happening for this many days is "gone quiet".</summary>
    public int QuietDays { get; set; } = 14;
    /// <summary>The folder dropped files go into, inside the project's first folder.</summary>
    public string InboxName { get; set; } = "_inbox";
    public string? FocusProjectId { get; set; }
    /// <summary>Where agent sessions are kept, if not the usual place.</summary>
    public string SessionsFolder { get; set; } = "";
    /// <summary>A finished agent turn counts as "waiting for you" for this long.</summary>
    public int WaitingHours { get; set; } = 48;
    /// <summary>Open sessions in the Claude app with its (undocumented) links. Off until checked on this PC.</summary>
    public bool OpenInClaude { get; set; }
}

public sealed class ProjectFolder
{
    public string Path { get; set; } = "";
    /// <summary>Off for a parent folder such as D:\Projects, so the projects inside it are not swallowed.</summary>
    public bool IncludeSubfolders { get; set; } = true;
}

/// <summary>How one agent session is tied to a project, when the owner said so.</summary>
public sealed class SessionLink
{
    /// <summary>"source:session id", e.g. "claude:1b0fb5e5-...".</summary>
    public string Key { get; set; } = "";
    /// <summary>This session's own access; null = the project's.</summary>
    public SessionAccess? Access { get; set; }
    /// <summary>"Not this project": never matched to it again.</summary>
    public bool Ignored { get; set; }
    /// <summary>The project's main agent (opened by "Open agent").</summary>
    public bool Main { get; set; }
}

public sealed class Project : IFolderItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public ProjectState State { get; set; } = ProjectState.Active;
    public string NextStep { get; set; } = "";
    public List<ProjectFolder> Folders { get; set; } = new();
    /// <summary>Names of services on the Services page that belong to it.</summary>
    public List<string> Services { get; set; } = new();
    public List<SessionLink> Sessions { get; set; } = new();
    /// <summary>The project's session access; each session can override it.</summary>
    public SessionAccess Access { get; set; } = SessionAccess.None;
    /// <summary>The access question has been answered (or closed, which means None).</summary>
    public bool AccessAsked { get; set; }
    /// <summary>Where dropped files go; empty = the inbox folder inside the first folder.</summary>
    public string InboxFolder { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Updated { get; set; } = DateTime.Now;
    /// <summary>The last time the owner did something with it in HashBoard (next step, a note, a drop...).</summary>
    public DateTime Touched { get; set; } = DateTime.Now;
}

public static class ProjectRules
{
    public const int MaxName = 60;

    public static string? ValidateName(string? name, IEnumerable<Project> all, string? selfId)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return "Give the project a name.";
        if (n.Length > MaxName) return $"Keep the name to {MaxName} characters.";
        if (all.Any(p => p.Id != selfId && p.Name.Trim().Equals(n, StringComparison.OrdinalIgnoreCase))) return $"There is already a project called \"{n}\".";
        return null;
    }

    /// <summary>A full path without a trailing slash, for comparing.</summary>
    public static string Normal(string path)
    {
        var full = System.IO.Path.GetFullPath(path.Trim().Trim('"'));
        var root = System.IO.Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }

    /// <summary>True if <paramref name="path"/> is the folder, or (when it includes subfolders) inside it.</summary>
    public static bool Covers(ProjectFolder folder, string path)
    {
        if (string.IsNullOrWhiteSpace(folder.Path) || string.IsNullOrWhiteSpace(path)) return false;
        string f, p;
        try { f = Normal(folder.Path); p = Normal(path); } catch { return false; }
        if (p.Equals(f, StringComparison.OrdinalIgnoreCase)) return true;
        if (!folder.IncludeSubfolders) return false;
        var prefix = f.EndsWith('\\') ? f : f + "\\";
        return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The project a path belongs to: the deepest folder that covers it wins. Null if none.</summary>
    public static Project? ForPath(IEnumerable<Project> projects, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        Project? best = null;
        int bestLen = -1;
        foreach (var p in projects)
            foreach (var f in p.Folders)
                if (Covers(f, path) && NormalLength(f.Path) > bestLen) { best = p; bestLen = NormalLength(f.Path); }   // a trailing \ doesn't make it deeper
        return best;
    }

    /// <summary>
    /// Every project a path belongs to: all whose covering folder is equally deep (several projects can share one
    /// folder). The first is the one <see cref="ForPath"/> picks.
    /// </summary>
    public static List<Project> AllForPath(IEnumerable<Project> projects, string? path)
    {
        var hits = new List<(Project p, int len)>();
        if (string.IsNullOrWhiteSpace(path)) return new();
        foreach (var p in projects)
        {
            int best = -1;
            foreach (var f in p.Folders) if (Covers(f, path)) best = Math.Max(best, NormalLength(f.Path));
            if (best >= 0) hits.Add((p, best));
        }
        if (hits.Count == 0) return new();
        int deepest = hits.Max(h => h.len);
        var all = hits.Where(h => h.len == deepest).Select(h => h.p).ToList();
        var first = ForPath(projects, path);
        if (first != null && all.Remove(first)) all.Insert(0, first);
        return all;
    }

    static int NormalLength(string path) { try { return Normal(path).Length; } catch { return path.Length; } }

    public static Project? Find(IEnumerable<Project> projects, string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : projects.FirstOrDefault(p => p.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Where dropped files go, or null if the project has no folder yet.</summary>
    public static string? InboxFor(Project p, string inboxName)
    {
        if (!string.IsNullOrWhiteSpace(p.InboxFolder)) return p.InboxFolder.Trim();
        var first = p.Folders.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.Path));
        return first == null ? null : System.IO.Path.Combine(Normal(first.Path), string.IsNullOrWhiteSpace(inboxName) ? "_inbox" : inboxName.Trim());
    }

    /// <summary>
    /// "Gone quiet": an Active project with no sign of activity for <paramref name="quietDays"/> days or more.
    /// Paused, shipped and idea projects are never quiet - they are meant to be still.
    /// </summary>
    public static bool IsQuiet(Project p, DateTime lastActivity, DateTime now, int quietDays) =>
        p.State == ProjectState.Active && quietDays > 0 && now - lastActivity >= TimeSpan.FromDays(quietDays);

    public static string StateText(ProjectState s) => s switch
    {
        ProjectState.Active => "Active",
        ProjectState.Paused => "Paused",
        ProjectState.Shipped => "Shipped",
        _ => "Idea",
    };

    public static bool TryParseState(string? text, out ProjectState state) =>
        Enum.TryParse(text?.Trim(), true, out state) && Enum.IsDefined(state);

    /// <summary>none | track | read (the three levels the owner chooses between).</summary>
    public static bool TryParseAccess(string? text, out SessionAccess access)
    {
        access = SessionAccess.None;
        switch ((text ?? "").Trim().ToLowerInvariant())
        {
            case "none": case "nothing": access = SessionAccess.None; return true;
            case "track": access = SessionAccess.Track; return true;
            case "read": case "agent": case "agentread": case "agent-read": access = SessionAccess.AgentRead; return true;
            default: return false;
        }
    }

    public static string AccessText(SessionAccess a) => a switch
    {
        SessionAccess.Track => "Track on this PC",
        SessionAccess.AgentRead => "Let the dashboard agent read them",
        _ => "Nothing",
    };

    /// <summary>How the checklist item asking the owner to choose a project's access begins.</summary>
    public const string AccessTodoStart = "Choose what HashBoard may see of the agent chats for";
}

// ------------------------------------------------------------------ the "For you" checklist

/// <summary>Why it needs you in person.</summary>
public enum TodoWhy { Presence, Permission, Verification, Other }

/// <summary>Something only the owner can do at the laptop, added by an agent or by hand.</summary>
public sealed class TodoItem : IFolderItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    public TodoWhy Why { get; set; } = TodoWhy.Presence;
    public string WhyNote { get; set; } = "";
    public string? ProjectId { get; set; }
    /// <summary>"you", or which agent: its folder and short session id.</summary>
    public string AddedBy { get; set; } = "you";
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Updated { get; set; } = DateTime.Now;
    public DateTime? Done { get; set; }
    public string DoneBy { get; set; } = "";
}

public static class TodoRules
{
    public const int MaxText = 500;

    public static string WhyText(TodoWhy w) => w switch
    {
        TodoWhy.Presence => "needs you there",
        TodoWhy.Permission => "needs your OK",
        TodoWhy.Verification => "needs you to check",
        _ => "other",
    };

    /// <summary>presence / permission / verification / other, plus a few everyday words for them.</summary>
    public static bool TryParseWhy(string? text, out TodoWhy why)
    {
        why = TodoWhy.Presence;
        switch ((text ?? "").Trim().ToLowerInvariant())
        {
            case "": case "presence": case "present": case "there": case "physical": why = TodoWhy.Presence; return true;
            case "permission": case "ok": case "approve": case "approval": why = TodoWhy.Permission; return true;
            case "verification": case "verify": case "check": case "test": why = TodoWhy.Verification; return true;
            case "other": why = TodoWhy.Other; return true;
            default: return false;
        }
    }

    /// <summary>An item by the start of its id (at least 4 characters, and only one may match).</summary>
    public static TodoItem? FindByPrefix(IEnumerable<TodoItem> items, string? prefix, out string? error)
    {
        error = null;
        var p = (prefix ?? "").Trim().ToLowerInvariant();
        if (p.Length < 4) { error = "Give at least the first 4 characters of the item's id (hb todo list shows them)."; return null; }
        var hits = items.Where(i => i.Id.StartsWith(p, StringComparison.Ordinal)).ToList();
        if (hits.Count == 1) return hits[0];
        error = hits.Count == 0 ? $"No checklist item starts with \"{p}\"." : $"\"{p}\" matches {hits.Count} items; give more of the id.";
        return null;
    }

    /// <summary>The longest a note (the steps or directions on an item) may be.</summary>
    public const int MaxNote = 2000;

    public static string Clip(string? text, int max)
    {
        var s = (text ?? "").Trim();
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>The reason in a sentence, for the item's detail view.</summary>
    public static string WhyExplained(TodoWhy w) => w switch
    {
        TodoWhy.Presence => "You need to be at the laptop for this.",
        TodoWhy.Permission => "Something is waiting for your OK before it carries on.",
        TodoWhy.Verification => "Something needs you to check it with your own eyes.",
        _ => "It needs you at the laptop.",
    };

    static readonly System.Text.RegularExpressions.Regex Bullet = new(@"^(?:\d{1,2}[.)]|[-*•])\s+");

    /// <summary>
    /// A note as separate steps: one per line, or "1. ... 2. ... 3. ..." written on one line (split only where the
    /// numbers run in order, so "use node 18. then" stays whole). Leading numbers and bullets are taken off.
    /// </summary>
    public static List<string> Steps(string? note)
    {
        var n = (note ?? "").Trim().Replace("\r", "");
        if (n.Length == 0) return new();
        var lines = n.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 1 && System.Text.RegularExpressions.Regex.IsMatch(n, @"^1[.)]\s"))
        {
            lines = new();
            int from = 0;
            for (int k = 2; ; k++)
            {
                var m = new System.Text.RegularExpressions.Regex($@"\s{k}[.)]\s").Match(n, from + 1);
                if (!m.Success) { lines.Add(n[from..].Trim()); break; }
                lines.Add(n[from..m.Index].Trim());
                from = m.Index + 1;
            }
        }
        return lines.Select(l => Bullet.Replace(l, "").Trim()).Where(l => l.Length > 0).ToList();
    }

    /// <summary>Open items first, oldest first (the longest waiting at the top); done ones after, newest first.</summary>
    public static List<TodoItem> Ordered(IEnumerable<TodoItem> items) =>
        items.Where(i => i.Done == null).OrderBy(i => i.Created)
            .Concat(items.Where(i => i.Done != null).OrderByDescending(i => i.Done)).ToList();
}

// ------------------------------------------------------------------ dropping files into a project's inbox

public enum MoveStatus { Moving, Done, Failed, Undone }

/// <summary>One file HashBoard moved (or tried to). Kept in moves.json so a move can be undone.</summary>
public sealed class MoveRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Source { get; set; } = "";
    public string Dest { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public DateTime At { get; set; } = DateTime.Now;
    public MoveStatus Status { get; set; } = MoveStatus.Moving;
    public string Error { get; set; } = "";
}

public sealed class MoveLog
{
    public const int Keep = 2000;
    public List<MoveRecord> Items { get; set; } = new();

    public void Add(MoveRecord r)
    {
        Items.Insert(0, r);
        if (Items.Count > Keep) Items.RemoveRange(Keep, Items.Count - Keep);
    }
}

/// <summary>Moving dropped files into a project's inbox: never overwrites, never deletes, can be undone.</summary>
public static class Inbox
{
    public const int ConfirmOverFiles = 20;
    public const long ConfirmOverBytes = 2L << 30;

    /// <summary>"report.pdf", or "report (2).pdf" if that is taken, and so on.</summary>
    public static string FreeName(string folder, string fileName, Func<string, bool> exists)
    {
        var first = Path.Combine(folder, fileName);
        if (!exists(first)) return first;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int n = 2; n < 10000; n++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({n}){ext}");
            if (!exists(candidate)) return candidate;
        }
        return Path.Combine(folder, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    static bool Inside(string path, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            var p = ProjectRules.Normal(path);
            var f = ProjectRules.Normal(folder);
            return p.Equals(f, StringComparison.OrdinalIgnoreCase) || p.StartsWith(f.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Why this dropped path is not moved, or null if it can be.</summary>
    public static string? Refuse(string path, bool isFolder, string inbox, string dataDir, string? sessionStore)
    {
        if (isFolder) return "folders are not moved (yet): drop the files inside it";
        if (Inside(path, inbox)) return "it is already in the inbox";
        if (Inside(path, dataDir)) return "it is part of HashBoard's own data";
        if (Inside(path, sessionStore)) return "it is part of the agent session store";
        return null;
    }

    /// <summary>Undo puts a file back only if nothing has taken its old place since.</summary>
    public static string? CanUndo(MoveRecord r, Func<string, bool> exists) =>
        r.Status != MoveStatus.Done ? "only a finished move can be undone"
        : !exists(r.Dest) ? "the file is no longer in the inbox"
        : exists(r.Source) ? "something else is now where it came from"
        : null;

    /// <summary>
    /// A record still "Moving" means HashBoard stopped mid-move. Whichever side has the file says how it ended.
    /// </summary>
    public static MoveStatus Settle(MoveRecord r, Func<string, bool> exists) =>
        r.Status != MoveStatus.Moving ? r.Status
        : exists(r.Dest) && !exists(r.Source) ? MoveStatus.Done
        : MoveStatus.Failed;

    /// <summary>The inbox line for a git project's .gitignore, or null if it is already ignored there.</summary>
    public static string? GitIgnoreLine(string? existingGitIgnore, string inboxName)
    {
        var name = inboxName.Trim().Trim('/', '\\');
        var lines = (existingGitIgnore ?? "").Split('\n').Select(l => l.Trim().TrimStart('/').TrimEnd('/'));
        return lines.Any(l => l.Equals(name, StringComparison.OrdinalIgnoreCase)) ? null : name + "/";
    }
}
