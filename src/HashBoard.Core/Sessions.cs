namespace HashBoard.Core;

// Agent sessions, provider-neutral. Nothing here knows how any one tool stores its sessions; ClaudeCode.cs does.
//
// The rule this file exists to enforce: HashBoard may LIST sessions (file names, sizes, dates) for everyone, but it
// may only OPEN a session file when the owner gave that project Track access or more. A SessionPermit is the only
// way to open one, and only SessionGate (in this assembly) can make a permit.

/// <summary>One session as seen from outside: no file has been opened to make this.</summary>
public sealed record SessionListing(string Source, string Id, string StoreFolder, string FilePath, long Size, DateTime Modified)
{
    /// <summary>"claude:1b0fb5e5-..."</summary>
    public string Key => Source + ":" + Id;
    /// <summary>The first 8 characters of the id: safe to show and log.</summary>
    public string ShortId => Id.Length > 8 ? Id[..8] : Id;
}

public enum MatchKind { Linked, Exact, Child, Unsure, Unassigned }

/// <summary>
/// Which project a session belongs to, and how sure HashBoard is. <paramref name="AlsoIds"/> are other projects it
/// surely belongs to as well: projects that share the same folder (e.g. three apps of one ecosystem worked on by one
/// agent), or that the owner linked it to too. Each of them still applies its own access level.
/// </summary>
public sealed record SessionMatch(SessionListing Listing, string? ProjectId, MatchKind Kind, IReadOnlyList<string> Folders,
    IReadOnlyList<string>? AlsoIds = null)
{
    public IReadOnlyList<string> Also => AlsoIds ?? Array.Empty<string>();
    /// <summary>Every project it surely belongs to, the main one first.</summary>
    public IEnumerable<string> Owners => ProjectId == null ? Also : Also.Prepend(ProjectId);
    public bool BelongsTo(string projectId) => ProjectId == projectId || Also.Contains(projectId);
}

/// <summary>Proof that the owner allowed this one session to be opened. Made only by <see cref="SessionGate"/>.</summary>
public sealed class SessionPermit
{
    internal SessionPermit(string key, SessionAccess level) { Key = key; Level = level; }
    public string Key { get; }
    public SessionAccess Level { get; }
}

public static class SessionGate
{
    /// <summary>
    /// The access a session has in a project: None if the project said "not this project"; else the session's own
    /// setting if one was made - in this project or any project it is shared with, the most careful one winning,
    /// because it is the same session - else the project's level.
    /// </summary>
    public static SessionAccess AccessOf(Project p, string key, IEnumerable<Project>? sharing = null)
    {
        var link = p.Sessions.FirstOrDefault(l => l.Key == key);
        if (link?.Ignored == true) return SessionAccess.None;
        var own = (sharing ?? Array.Empty<Project>()).Append(p).Distinct()
            .SelectMany(x => x.Sessions.Where(l => l.Key == key && !l.Ignored && l.Access != null).Select(l => l.Access!.Value))
            .ToList();
        return own.Count > 0 ? own.Min() : p.Access;
    }

    /// <summary>
    /// A permit only for a session that is surely this project's (linked by the owner, or the exact or a confirmed
    /// child folder) and that the owner gave Track access or more. Unsure and unassigned sessions never get one.
    /// </summary>
    public static bool TryPermit(SessionMatch m, Project? p, out SessionPermit? permit, IEnumerable<Project>? sharing = null)
    {
        permit = null;
        if (p == null || !m.BelongsTo(p.Id)) return false;
        if (m.Kind is not (MatchKind.Linked or MatchKind.Exact or MatchKind.Child)) return false;
        var level = AccessOf(p, m.Listing.Key, sharing);
        if (level < SessionAccess.Track) return false;
        permit = new SessionPermit(m.Listing.Key, level);
        return true;
    }
}

/// <summary>How many session files HashBoard has opened since it started. Shown to the owner on the Projects page.</summary>
public static class SessionFiles
{
    static int _opened;
    public static int Opened => Volatile.Read(ref _opened);
    internal static void CountOpen() => Interlocked.Increment(ref _opened);
}

public enum SessionStatus { Unknown, Working, NeedsAnswer, WaitingForYou, ToolRunning, StoppedError, StoppedMidTurn }

/// <summary>What the newest message in a session was, which is all the waiting rules need.</summary>
public enum LastRecord { None, Ended, Asked, ToolCall, Refused, Open, User, Error, Queued }

/// <summary>What HashBoard knows about a session it was allowed to read. Never any message text.</summary>
public sealed class SessionDetails
{
    public string Title { get; set; } = "Untitled session";
    public LastRecord Last { get; set; }
    /// <summary>When the newest record was written (from the record's own time stamp).</summary>
    public DateTime? LastActivity { get; set; }
    /// <summary>When the newest message was written: the status has held since then.</summary>
    public DateTime? StatusSince { get; set; }

    /// <summary>
    /// The waiting rules. Worked out at the time asked, so an unchanged file needs no second look: a tool call
    /// becomes "tool running" after 90 seconds, and a prompt with no answer for 5 minutes is "stopped mid-turn".
    /// </summary>
    public SessionStatus StatusAt(DateTime now)
    {
        var age = now - (StatusSince ?? LastActivity ?? now);
        return Last switch
        {
            LastRecord.Error or LastRecord.Refused => SessionStatus.StoppedError,
            LastRecord.Asked => SessionStatus.NeedsAnswer,
            LastRecord.ToolCall => age > TimeSpan.FromSeconds(90) ? SessionStatus.ToolRunning : SessionStatus.Working,
            LastRecord.Ended => SessionStatus.WaitingForYou,
            LastRecord.Queued => SessionStatus.Working,
            // An answer still being written has no stop reason yet; an old one without one is not worth guessing at.
            LastRecord.Open => age > TimeSpan.FromMinutes(5) ? SessionStatus.Unknown : SessionStatus.Working,
            LastRecord.User => age > TimeSpan.FromMinutes(5) ? SessionStatus.StoppedMidTurn : SessionStatus.Working,
            _ => SessionStatus.Unknown,
        };
    }

    /// <summary>
    /// Whether it belongs on a "waiting for you" list: a question or a tool waiting within 24 hours, a finished
    /// turn within <paramref name="waitingHours"/>.
    /// </summary>
    public bool IsWaiting(DateTime now, int waitingHours)
    {
        var since = StatusSince ?? LastActivity;
        if (since == null) return false;
        return StatusAt(now) switch
        {
            SessionStatus.NeedsAnswer or SessionStatus.ToolRunning => now - since <= TimeSpan.FromHours(24),
            SessionStatus.WaitingForYou => now - since <= TimeSpan.FromHours(Math.Max(1, waitingHours)),
            _ => false,
        };
    }
    public string Branch { get; set; } = "";
    public string Cwd { get; set; } = "";
    /// <summary>Records read to work this out, and how much of the file's end was read.</summary>
    public int Records { get; set; }
    public long BytesRead { get; set; }

    public static string StatusText(SessionStatus s) => s switch
    {
        SessionStatus.Working => "Working",
        SessionStatus.NeedsAnswer => "Needs your answer",
        SessionStatus.WaitingForYou => "Waiting for you",
        SessionStatus.ToolRunning => "Tool running, or waiting for your OK",
        SessionStatus.StoppedError => "Stopped (error)",
        SessionStatus.StoppedMidTurn => "Stopped mid-turn",
        _ => "Unknown",
    };
}

/// <summary>Where a tool keeps its sessions, and how to read them.</summary>
public interface ISessionSource
{
    string Name { get; }
    /// <summary>Every session: names, sizes and dates only. Never opens a file.</summary>
    List<SessionListing> List();
    /// <summary>The real folders a session could have been started in (more than one = unsure).</summary>
    IReadOnlyList<string> FoldersOf(SessionListing listing);
    /// <summary>Reads the end of one session file. Needs the owner's permit for exactly this session.</summary>
    SessionDetails? Read(SessionListing listing, SessionPermit permit, DateTime now);
    string? OpenUri(SessionListing listing);
    string? NewSessionUri(string folder);
}

public static class SessionMatcher
{
    /// <summary>
    /// Which project a session belongs to. An owner's link wins; then the exact folder; then a folder inside one
    /// (the deepest project folder wins); a parent folder that doesn't include subfolders never claims it.
    /// If the session's folder name could mean more than one real folder, it is Unsure until the owner links it.
    /// </summary>
    public static SessionMatch Match(SessionListing l, IReadOnlyList<string> folders, IReadOnlyList<Project> projects)
    {
        bool Ignores(Project p) => p.Sessions.Any(s => s.Key == l.Key && s.Ignored);
        var free = projects.Where(p => !Ignores(p)).ToList();
        // Projects sharing the session's one folder (same depth) all own it, e.g. ScanGo, Scran and ScranPOS in one folder.
        var sharing = folders.Count == 1 ? ProjectRules.AllForPath(free, folders[0]) : new List<Project>();

        var linked = free.Where(p => p.Sessions.Any(s => s.Key == l.Key)).ToList();
        if (linked.Count > 0)
            return new SessionMatch(l, linked[0].Id, MatchKind.Linked, folders,
                linked.Skip(1).Concat(sharing).Select(p => p.Id).Where(id => id != linked[0].Id).Distinct().ToList());

        if (folders.Count == 0) return new SessionMatch(l, null, MatchKind.Unassigned, folders);
        var claims = folders
            .Select(f => (folder: f, project: ProjectRules.ForPath(free, f)))
            .ToList();
        var owners = claims.Select(c => c.project?.Id).Distinct().ToList();
        if (folders.Count > 1)
            // Twins: the same folder name could be two real places. Even if both are in one project, say so.
            return new SessionMatch(l, owners.Count == 1 ? owners[0] : null, MatchKind.Unsure, folders);
        var (folder, project) = claims[0];
        if (project == null) return new SessionMatch(l, null, MatchKind.Unassigned, folders);
        bool exact = project.Folders.Any(f =>
        {
            try { return ProjectRules.Normal(f.Path).Equals(ProjectRules.Normal(folder), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        });
        return new SessionMatch(l, project.Id, exact ? MatchKind.Exact : MatchKind.Child, folders,
            sharing.Where(p => p.Id != project.Id).Select(p => p.Id).ToList());
    }
}

/// <summary>
/// Many tools (and Windows itself) touch every file in one go now and then, which would make every session look
/// active at that minute. A "sweep" is 6 or more files in 2 or more folders changed within 10 minutes of each
/// other; those times are ignored.
/// </summary>
public static class SweepFilter
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public const int MinFiles = 6, MinFolders = 2;

    public static HashSet<string> SweptKeys(IEnumerable<SessionListing> all)
    {
        var sorted = all.OrderBy(l => l.Modified).ToList();
        var swept = new HashSet<string>();
        int start = 0;
        for (int end = 0; end < sorted.Count; end++)
        {
            while (sorted[end].Modified - sorted[start].Modified > Window) start++;
            int count = end - start + 1;
            if (count < MinFiles) continue;
            var slice = sorted.GetRange(start, count);
            if (slice.Select(s => s.StoreFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= MinFolders)
                foreach (var s in slice) swept.Add(s.Key);
        }
        return swept;
    }
}

/// <summary>One session as the Projects screen shows it. Details only exist for sessions the owner allowed.</summary>
public sealed record SessionRow(SessionMatch Match, DateTime? Approx, SessionDetails? Details, SessionAccess Access)
{
    public SessionListing Listing => Match.Listing;
}

/// <summary>
/// One look at every session: list (names, sizes, dates), match each to a project, and read only those with a permit.
/// A reading is kept until the file changes; anything that loses its permit is forgotten at once.
/// </summary>
public sealed class SessionScanner
{
    readonly ISessionSource _source;
    readonly Dictionary<string, (long size, DateTime modified, SessionDetails details)> _cache = new();

    public SessionScanner(ISessionSource source, SessionObservations? observations = null)
    {
        _source = source;
        Observations = observations ?? new SessionObservations();
    }

    public ISessionSource Source => _source;
    public SessionObservations Observations { get; }

    public List<SessionRow> Scan(IReadOnlyList<Project> projects, DateTime now)
    {
        var listings = _source.List();
        Observations.Update(listings, now);
        var swept = SweepFilter.SweptKeys(listings);
        var rows = new List<SessionRow>(listings.Count);
        var keep = new HashSet<string>();
        foreach (var l in listings)
        {
            var match = SessionMatcher.Match(l, _source.FoldersOf(l), projects);
            // Read it if any project it surely belongs to allows that (each project still shows it at its own level).
            SessionPermit? permit = null;
            var sharing = projects.Where(p => match.BelongsTo(p.Id)).ToList();
            foreach (var owner in sharing)
                if (SessionGate.TryPermit(match, owner, out var pm, sharing) && (permit == null || pm!.Level > permit.Level)) permit = pm;
            var access = permit?.Level ?? SessionAccess.None;
            SessionDetails? details = null;
            if (permit != null)
            {
                keep.Add(l.Key);
                if (_cache.TryGetValue(l.Key, out var c) && c.size == l.Size && c.modified == l.Modified) details = c.details;
                else if ((details = _source.Read(l, permit, now)) != null) _cache[l.Key] = (l.Size, l.Modified, details);
            }
            rows.Add(new SessionRow(match, Observations.Approx(l, swept), details, access));
        }
        foreach (var k in _cache.Keys.Where(k => !keep.Contains(k)).ToList()) _cache.Remove(k);
        return rows;
    }

    /// <summary>Drop every reading now (used when the owner lowers access).</summary>
    public void Forget() => _cache.Clear();
}

/// <summary>What HashBoard noticed about a session between looks: its size, and when it last saw it grow.</summary>
public sealed class SessionObservation
{
    public long Size { get; set; }
    public DateTime? GrewAt { get; set; }
}

public sealed class SessionObservations
{
    public Dictionary<string, SessionObservation> Items { get; set; } = new();

    /// <summary>Records each session's size; one that grew since the last look gets "grew at now".</summary>
    public void Update(IEnumerable<SessionListing> listings, DateTime now)
    {
        var seen = new HashSet<string>();
        foreach (var l in listings)
        {
            seen.Add(l.Key);
            if (Items.TryGetValue(l.Key, out var o))
            {
                if (l.Size > o.Size) o.GrewAt = now;
                o.Size = l.Size;
            }
            else Items[l.Key] = new SessionObservation { Size = l.Size };
        }
        foreach (var gone in Items.Keys.Where(k => !seen.Contains(k)).ToList()) Items.Remove(gone);
    }

    /// <summary>
    /// The best guess at when a session was last active without reading it: when HashBoard saw it grow, or the
    /// file's own time unless that time is part of a sweep. Null if there is no trustworthy time.
    /// </summary>
    public DateTime? Approx(SessionListing l, HashSet<string> swept)
    {
        DateTime? grew = Items.TryGetValue(l.Key, out var o) ? o.GrewAt : null;
        DateTime? file = swept.Contains(l.Key) ? null : l.Modified;
        return grew > file || file == null ? grew : file;
    }
}
