using System.IO;
using System.Text.Json;

namespace HashBoard.Core;

/// <summary>
/// Claude Code's sessions (the desktop app's Code tab and the terminal): one <c>&lt;session id&gt;.jsonl</c> file per
/// session, in a folder named after the folder the session was started in (every character that is not a plain
/// letter or digit becomes "-"). This is the only code that knows that layout.
/// </summary>
public sealed class ClaudeCodeSource : ISessionSource
{
    const int FirstWindow = 256 * 1024, MaxWindow = 8 * 1024 * 1024;
    static readonly TimeSpan ResolveFor = TimeSpan.FromMinutes(10);
    readonly Dictionary<string, (DateTime at, List<string> folders)> _resolved = new(StringComparer.OrdinalIgnoreCase);
    readonly object _lock = new();

    public ClaudeCodeSource(string root) => Root = root;

    public string Name => "claude";
    public string Root { get; }

    /// <summary>The setting if given, else CLAUDE_CONFIG_DIR\projects, else the user's .claude\projects.</summary>
    public static string DefaultRoot(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        var cfg = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(cfg)) return Path.Combine(cfg.Trim(), "projects");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
    }

    /// <summary>D:\Projects\HashBoard -> D--Projects-HashBoard</summary>
    public static string Encode(string path) => new(path.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());

    public List<SessionListing> List()
    {
        var result = new List<SessionListing>();
        if (!Directory.Exists(Root)) return result;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Root))
            {
                var folder = Path.GetFileName(dir);
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var file in files)
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (!Guid.TryParse(id, out _)) continue;
                    try
                    {
                        var info = new FileInfo(file);      // size and time only: the file is not opened
                        result.Add(new SessionListing(Name, id, folder, file, info.Length, info.LastWriteTime));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    public IReadOnlyList<string> FoldersOf(SessionListing listing)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
            if (_resolved.TryGetValue(listing.StoreFolder, out var hit) && now - hit.at < ResolveFor) return hit.folders;
        var found = Resolve(listing.StoreFolder);
        lock (_lock) _resolved[listing.StoreFolder] = (now, found);
        return found;
    }

    /// <summary>
    /// The real folders whose name encodes to <paramref name="encoded"/>. Walks down from the drive root and only
    /// into folders whose encoded name is a start of it, so it looks at a handful of folders, not the whole disk.
    /// More than one answer means the name is ambiguous (D:\a-b and D:\a\b both encode to D--a-b).
    /// </summary>
    public static List<string> Resolve(string encoded, Func<string, IEnumerable<string>>? listDirs = null)
    {
        var found = new List<string>();
        if (encoded.Length < 4 || !char.IsAsciiLetter(encoded[0]) || encoded[1] != '-' || encoded[2] != '-') return found;
        listDirs ??= dir => Directory.EnumerateDirectories(dir);
        string root = char.ToUpperInvariant(encoded[0]) + ":\\";
        void Walk(string dir, int depth)
        {
            if (depth > 20 || found.Count >= 4) return;
            List<string> children;
            try { children = listDirs(dir).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return; }
            foreach (var child in children)
            {
                var e = Encode(child);
                if (e.Equals(encoded, StringComparison.OrdinalIgnoreCase)) found.Add(child);
                else if (encoded.StartsWith(e + "-", StringComparison.OrdinalIgnoreCase)) Walk(child, depth + 1);
            }
        }
        Walk(root, 0);
        return found;
    }

    public string? OpenUri(SessionListing listing) => $"claude://resume?session={Uri.EscapeDataString(listing.Id)}";
    public string? NewSessionUri(string folder) => $"claude://code/new?folder={Uri.EscapeDataString(folder)}";

    // ------------------------------------------------------------ reading (with a permit only)

    public SessionDetails? Read(SessionListing listing, SessionPermit permit, DateTime now)
    {
        if (permit == null || permit.Key != listing.Key || listing.Source != Name)
            throw new InvalidOperationException("This session was not opened: the permit is for a different session.");
        SessionFiles.CountOpen();
        try
        {
            using var fs = new FileStream(listing.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadTail(fs, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Reads the end of a session file: 256 KB first, doubling up to 8 MB until it has what it needs. Partial lines at
    /// either end are skipped. Only an allowed list of fields is ever turned into text; message text, prompts, tool
    /// inputs and tool results are stepped over without being read into strings.
    /// </summary>
    public static SessionDetails ReadTail(Stream fs, DateTime now)
    {
        long len = fs.Length;
        int window = FirstWindow;
        List<Rec> records;
        long took;
        while (true)
        {
            took = Math.Min(len, window);
            var buf = new byte[took];
            fs.Seek(len - took, SeekOrigin.Begin);
            int got = 0, n;
            while (got < took && (n = fs.Read(buf, got, (int)took - got)) > 0) got += n;
            records = Parse(buf.AsSpan(0, got), fromStart: took == len);
            bool hasMessage = records.Any(r => !r.Sidechain && r.Type is "user" or "assistant");
            bool hasTitle = records.Any(r => r.CustomTitle != null || r.AiTitle != null);
            if ((hasMessage && hasTitle) || took == len || window >= MaxWindow) break;
            window *= 2;
        }
        var d = Decide(records, now);
        d.BytesRead = took;
        return d;
    }

    sealed class Rec
    {
        public string? Type, Subtype, Cwd, Branch, CustomTitle, AiTitle, Operation, Role, StopReason;
        public DateTime? At;
        public bool Sidechain, HasToolUse, HasToolResult, AsksUser;
    }

    static List<Rec> Parse(ReadOnlySpan<byte> buf, bool fromStart)
    {
        var list = new List<Rec>();
        int start = 0;
        bool first = true;
        while (start < buf.Length)
        {
            int nl = buf[start..].IndexOf((byte)'\n');
            if (nl < 0) break;                                    // last line not finished: being written, skip it
            var line = buf.Slice(start, nl);
            start += nl + 1;
            if (first && !fromStart) { first = false; continue; } // may begin mid-line
            first = false;
            if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
            if (line.IsEmpty) continue;
            try { if (ParseLine(line) is Rec r) list.Add(r); }
            catch (JsonException) { }
            catch (InvalidOperationException) { }
        }
        return list;
    }

    static string? Str(ref Utf8JsonReader r)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString();
        r.Skip();
        return null;
    }

    static Rec? ParseLine(ReadOnlySpan<byte> line)
    {
        var r = new Utf8JsonReader(line, new JsonReaderOptions { MaxDepth = 512 });
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return null;
        var rec = new Rec();
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            if (r.TokenType != JsonTokenType.PropertyName) { r.Skip(); continue; }
            if (r.ValueTextEquals("type"u8)) { r.Read(); rec.Type = Str(ref r); }
            else if (r.ValueTextEquals("subtype"u8)) { r.Read(); rec.Subtype = Str(ref r); }
            else if (r.ValueTextEquals("timestamp"u8))
            {
                r.Read();
                if (Str(ref r) is string ts && DateTime.TryParse(ts, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
                    rec.At = at.Kind == DateTimeKind.Utc ? at.ToLocalTime() : at;
            }
            else if (r.ValueTextEquals("isSidechain"u8)) { r.Read(); rec.Sidechain = r.TokenType == JsonTokenType.True; }
            else if (r.ValueTextEquals("cwd"u8)) { r.Read(); rec.Cwd = Str(ref r); }
            else if (r.ValueTextEquals("gitBranch"u8)) { r.Read(); rec.Branch = Str(ref r); }
            else if (r.ValueTextEquals("customTitle"u8)) { r.Read(); rec.CustomTitle = Str(ref r); }
            else if (r.ValueTextEquals("aiTitle"u8)) { r.Read(); rec.AiTitle = Str(ref r); }
            else if (r.ValueTextEquals("operation"u8)) { r.Read(); rec.Operation = Str(ref r); }
            else if (r.ValueTextEquals("message"u8))
            {
                r.Read();
                if (r.TokenType == JsonTokenType.StartObject) ReadMessage(ref r, rec); else r.Skip();
            }
            else { r.Read(); r.Skip(); }
        }
        return rec;
    }

    static void ReadMessage(ref Utf8JsonReader r, Rec rec)
    {
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            if (r.TokenType != JsonTokenType.PropertyName) { r.Skip(); continue; }
            if (r.ValueTextEquals("role"u8)) { r.Read(); rec.Role = Str(ref r); }
            else if (r.ValueTextEquals("stop_reason"u8)) { r.Read(); rec.StopReason = Str(ref r); }
            else if (r.ValueTextEquals("content"u8))
            {
                r.Read();
                if (r.TokenType == JsonTokenType.StartArray) ReadContent(ref r, rec); else r.Skip();   // a plain-text prompt is stepped over
            }
            else { r.Read(); r.Skip(); }
        }
    }

    /// <summary>Content blocks: only what KIND each block is, and whether a tool call is a question for the owner.</summary>
    static void ReadContent(ref Utf8JsonReader r, Rec rec)
    {
        while (r.Read() && r.TokenType != JsonTokenType.EndArray)
        {
            if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                if (r.TokenType != JsonTokenType.PropertyName) { r.Skip(); continue; }
                if (r.ValueTextEquals("type"u8))
                {
                    r.Read();
                    if (r.TokenType == JsonTokenType.String)
                    {
                        if (r.ValueTextEquals("tool_use"u8)) rec.HasToolUse = true;
                        else if (r.ValueTextEquals("tool_result"u8)) rec.HasToolResult = true;
                    }
                    else r.Skip();
                }
                else if (r.ValueTextEquals("name"u8))
                {
                    r.Read();
                    if (r.TokenType == JsonTokenType.String && (r.ValueTextEquals("AskUserQuestion"u8) || r.ValueTextEquals("ExitPlanMode"u8)))
                        rec.AsksUser = true;
                    else r.Skip();
                }
                else { r.Read(); r.Skip(); }
            }
        }
    }

    /// <summary>The waiting rules, from the newest records.</summary>
    static SessionDetails Decide(List<Rec> records, DateTime now)
    {
        var d = new SessionDetails { Records = records.Count };
        d.Title = records.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.CustomTitle))?.CustomTitle?.Trim()
               ?? records.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.AiTitle))?.AiTitle?.Trim()
               ?? "Untitled session";
        d.LastActivity = records.Where(r => r.At != null).Select(r => r.At).Max();
        d.Cwd = records.LastOrDefault(r => !string.IsNullOrEmpty(r.Cwd))?.Cwd ?? "";
        d.Branch = records.LastOrDefault(r => !string.IsNullOrEmpty(r.Branch))?.Branch ?? "";

        int last = records.FindLastIndex(r => !r.Sidechain && r.Type is "user" or "assistant");
        if (last < 0) { d.Last = LastRecord.None; return d; }
        var msg = records[last];
        var after = records.Skip(last + 1).Where(r => !r.Sidechain).ToList();
        d.StatusSince = msg.At ?? d.LastActivity;
        bool apiError = after.Any(r => r.Type == "system" && r.Subtype == "api_error");
        bool queued = after.LastOrDefault(r => r.Type == "queue-operation")?.Operation == "enqueue";

        d.Last = msg.Type switch
        {
            _ when apiError => LastRecord.Error,
            "assistant" when msg.StopReason == "refusal" => LastRecord.Refused,
            "assistant" when msg.HasToolUse && msg.AsksUser => LastRecord.Asked,
            "assistant" when msg.HasToolUse || msg.StopReason == "tool_use" => LastRecord.ToolCall,
            "assistant" when msg.StopReason is "end_turn" or "stop_sequence" => queued ? LastRecord.Queued : LastRecord.Ended,
            "assistant" => LastRecord.Open,
            _ => LastRecord.User,
        };
        return d;
    }
}
