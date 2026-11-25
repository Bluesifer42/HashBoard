using System.Text.Json;

namespace HashBoard.Core;

// Who is watching Jellyfin: HashBoard asks Jellyfin on this PC (its /Sessions list, with an API key the owner made in
// Jellyfin) once every half minute while Jellyfin runs. That feeds Running now on the phone, keeps the PC awake while
// a film plays, and warns before Jellyfin is stopped or restarted. This file is the logic only.

/// <summary>The Jellyfin key's last 4 characters and its state. Never the key itself (that is kept encrypted, apart).</summary>
public sealed class JellyfinSettings
{
    public string KeyHint { get; set; } = "";
    public DateTime? KeySaved { get; set; }
    /// <summary>Set when Jellyfin turned the key down (401/403), cleared when a key is saved again.</summary>
    public bool KeyRejected { get; set; }
}

/// <summary>Something playing on Jellyfin: who, on what, what it is, how far in, how it is sent (and at what bitrate when converted).</summary>
public sealed record JellyfinStream(string User, string Device, string Client, string Title, bool Paused, bool Transcoding, double? Fraction,
    string Method = "", long? Bitrate = null);

/// <summary>A Jellyfin library: its name, what kind it is and the folders it reads.</summary>
public sealed record JellyfinLibrary(string Name, string Kind, IReadOnlyList<string> Folders);

/// <summary>One line of Jellyfin's activity log (playback, sign-ins, failed sign-ins...).</summary>
public sealed record JellyfinActivity(DateTime At, string Text, string Type, bool Warning);

/// <summary>What Jellyfin says about itself with a key: version and where it keeps its own things.</summary>
public sealed record JellyfinServer(string Name, string Version, string Data, string Cache, string Logs, string Transcodes);

/// <summary>What HashBoard knows right now: Known = it asked Jellyfin recently and got an answer (or Jellyfin isn't running).</summary>
public sealed record JellyfinNow(bool Known, IReadOnlyList<JellyfinStream> Streams, string Why, DateTime? At)
{
    public static readonly JellyfinNow Unknown = new(false, Array.Empty<JellyfinStream>(), "", null);
    public bool Watching => Known && Streams.Count > 0;
}

public static class JellyfinWatch
{
    /// <summary>How recent Jellyfin's last answer must be to count (it is asked every 30 seconds).</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);
    /// <summary>Sessions that did something in this many seconds; a paused film keeps its session that long.</summary>
    public const int ActiveSeconds = 900;

    public static string SessionsUrl(int port) => $"http://127.0.0.1:{(port > 0 ? port : 8096)}/Sessions?activeWithinSeconds={ActiveSeconds}";

    /// <summary>The header Jellyfin 10.11 expects for an API key.</summary>
    public static string AuthHeader(string key) => $"MediaBrowser Token=\"{key}\"";

    /// <summary>Reads Jellyfin's /Sessions answer: only sessions with something playing (or paused) count.</summary>
    public static List<JellyfinStream> ParseSessions(string json)
    {
        var list = new List<JellyfinStream>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("Jellyfin's answer wasn't a list of sessions.");
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("NowPlayingItem", out var item) || item.ValueKind != JsonValueKind.Object) continue;
            var title = Title(item);
            if (title.Length == 0) continue;
            bool paused = false;
            long? position = null;
            string method = "";
            if (s.TryGetProperty("PlayState", out var ps) && ps.ValueKind == JsonValueKind.Object)
            {
                paused = ps.TryGetProperty("IsPaused", out var p) && p.ValueKind == JsonValueKind.True;
                position = Long(ps, "PositionTicks");
                method = Str(ps, "PlayMethod");
            }
            long? length = Long(item, "RunTimeTicks");
            double? fraction = position is long pos && length is long len && len > 0 ? Math.Clamp((double)pos / len, 0, 1) : null;
            bool hasInfo = s.TryGetProperty("TranscodingInfo", out var ti) && ti.ValueKind == JsonValueKind.Object;
            bool transcoding = method.Equals("Transcode", StringComparison.OrdinalIgnoreCase) || (hasInfo && method.Length == 0);
            long? bitrate = hasInfo ? Long(ti, "Bitrate") : null;
            list.Add(new JellyfinStream(Cut(Str(s, "UserName"), 40), Cut(Str(s, "DeviceName"), 40), Cut(Str(s, "Client"), 40), title, paused, transcoding, fraction,
                MethodText(method, transcoding), bitrate is > 0 ? bitrate : null));
            if (list.Count >= 20) break;
        }
        return list;
    }

    /// <summary>"Ex Machina (2015)", "Severance S1E3: In Perpetuity", "Artist - Song", or just the name.</summary>
    public static string Title(JsonElement item)
    {
        string name = Str(item, "Name"), type = Str(item, "Type");
        if (type.Equals("Episode", StringComparison.OrdinalIgnoreCase) && Str(item, "SeriesName") is { Length: > 0 } series)
        {
            var se = Long(item, "ParentIndexNumber") is long sn && Long(item, "IndexNumber") is long en ? $" S{sn}E{en}" : "";
            return Cut($"{series}{se}{(name.Length > 0 ? ": " + name : "")}", 120);
        }
        if (type.Equals("Audio", StringComparison.OrdinalIgnoreCase))
        {
            var artist = Str(item, "AlbumArtist");
            if (artist.Length == 0 && item.TryGetProperty("Artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
                artist = arts.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString() ?? "").FirstOrDefault(a => a.Length > 0) ?? "";
            return Cut(artist.Length > 0 && name.Length > 0 ? $"{artist} - {name}" : name, 120);
        }
        if (name.Length == 0) return "";
        return Cut(type.Equals("Movie", StringComparison.OrdinalIgnoreCase) && Long(item, "ProductionYear") is long y && y > 1800 ? $"{name} ({y})" : name, 120);
    }

    /// <summary>"Diane on Fire TV", "someone on Fire TV", "Diane".</summary>
    public static string Who(JellyfinStream s)
    {
        string user = s.User.Length > 0 ? s.User : "someone";
        string device = s.Device.Length > 0 ? s.Device : s.Client;
        return device.Length > 0 ? $"{user} on {device}" : user;
    }

    /// <summary>One line for a person: "Diane on Fire TV: Ex Machina (2015), paused".</summary>
    public static string Line(JellyfinStream s) => $"{Who(s)}: {s.Title}{(s.Paused ? ", paused" : "")}";

    /// <summary>"Nobody is watching", or who is watching what.</summary>
    public static string Summary(IReadOnlyList<JellyfinStream> streams) => streams.Count switch
    {
        0 => "Nobody is watching",
        1 => $"{Who(streams[0])} is {(streams[0].Paused ? "paused on" : "watching")} {streams[0].Title}",
        _ => $"{streams.Count} are watching: " + string.Join("; ", streams.Select(Line)),
    };

    /// <summary>The live part of Jellyfin's caution before it is stopped or restarted. Empty when HashBoard doesn't know.</summary>
    public static string CautionLine(JellyfinNow now, DateTime at)
    {
        if (!now.Known) return "";
        if (now.Streams.Count > 0) return $"Right now: {Summary(now.Streams)}.";
        return now.At is DateTime t ? $"Right now nobody is watching (checked {Ago(at - t)})." : "Right now nobody is watching.";
    }

    /// <summary>For Running now on the phone (and hb tasks).</summary>
    public static IEnumerable<TaskInfo> Tasks(JellyfinNow now) => !now.Known ? Enumerable.Empty<TaskInfo>() : now.Streams.Select(s =>
        new TaskInfo("Jellyfin", s.Title, s.Fraction, Who(s) + (s.Paused ? ", paused" : "") + (s.Transcoding ? ", transcoding" : ""), Running: true));

    /// <summary>A film playing (or paused) keeps the PC awake; the screen may turn off, Jellyfin doesn't need it.</summary>
    public static BusySignal? Busy(JellyfinNow now)
    {
        if (!now.Watching) return null;
        var who = now.Streams.Select(s => s.User.Length > 0 ? s.User : "someone").Distinct().ToList();
        string names = who.Count == 1 ? who[0] : string.Join(", ", who.Take(who.Count - 1)) + " and " + who[^1];
        return new BusySignal($"{names} watching Jellyfin", false);
    }

    /// <summary>Something that is plainly not an API key (Jellyfin's are 32 hex characters).</summary>
    public static string? KeyProblem(string key)
    {
        key = key.Trim();
        if (key.Length == 0) return "Paste the key first.";
        if (key.Length < 16 || key.Length > 128 || key.Any(c => char.IsWhiteSpace(c) || c == '"' || char.IsControl(c)))
            return "That doesn't look like a Jellyfin API key (32 letters and digits). Copy the whole key from Jellyfin: Dashboard > API Keys.";
        return null;
    }

    // ------------------------------------------------------------------ the Media page: the library, the activity log, Jellyfin itself

    /// <summary>"Direct play" (the device plays the file as it is), "Direct stream" (repackaged), "Transcoding" (converted on the fly).</summary>
    public static string MethodText(string method, bool transcoding) => method.ToLowerInvariant() switch
    {
        "directplay" => "Direct play",
        "directstream" => "Direct stream",
        "transcode" => "Transcoding",
        _ => transcoding ? "Transcoding" : "",
    };

    /// <summary>/Library/VirtualFolders: each library's name, kind and folders.</summary>
    public static List<JellyfinLibrary> ParseLibraries(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("Jellyfin's answer wasn't a list of libraries.");
        var list = new List<JellyfinLibrary>();
        foreach (var l in doc.RootElement.EnumerateArray())
        {
            if (l.ValueKind != JsonValueKind.Object) continue;
            var folders = l.TryGetProperty("Locations", out var locs) && locs.ValueKind == JsonValueKind.Array
                ? locs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => Cut(x.GetString() ?? "", 260)).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
            var name = Cut(Str(l, "Name"), 80);
            if (name.Length > 0) list.Add(new JellyfinLibrary(name, KindText(Str(l, "CollectionType")), folders));
            if (list.Count >= 50) break;
        }
        return list;
    }

    public static string KindText(string collectionType) => collectionType.ToLowerInvariant() switch
    {
        "movies" => "Films",
        "tvshows" => "TV shows",
        "music" => "Music",
        "musicvideos" => "Music videos",
        "homevideos" => "Home videos and photos",
        "books" => "Books",
        "boxsets" => "Collections",
        "" => "Mixed",
        var other => char.ToUpperInvariant(other[0]) + other[1..],
    };

    /// <summary>/Items/Counts: what is in the library, in words, leaving out what there is none of.</summary>
    public static List<(string Label, long Count)> ParseCounts(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException("Jellyfin's answer wasn't the counts.");
        var list = new List<(string, long)>();
        foreach (var (field, one, many) in new[]
        {
            ("MovieCount", "film", "films"), ("SeriesCount", "show", "shows"), ("EpisodeCount", "episode", "episodes"),
            ("AlbumCount", "album", "albums"), ("SongCount", "song", "songs"), ("MusicVideoCount", "music video", "music videos"),
            ("BookCount", "book", "books"), ("BoxSetCount", "collection", "collections"),
        })
            if (Long(doc.RootElement, field) is long n && n > 0) list.Add((n == 1 ? one : many, n));
        return list;
    }

    /// <summary>/System/ActivityLog/Entries: newest first. Failed sign-ins and anything Jellyfin marks as a warning or error are flagged.</summary>
    public static List<JellyfinActivity> ParseActivity(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new FormatException("Jellyfin's answer wasn't its activity log.");
        var list = new List<JellyfinActivity>();
        foreach (var e in items.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var text = Cut(Str(e, "Name"), 160);
            if (text.Length == 0 || !DateTime.TryParse(Str(e, "Date"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)) continue;
            var type = Str(e, "Type");
            var severity = Str(e, "Severity");
            bool warning = type.Contains("Failed", StringComparison.OrdinalIgnoreCase) || severity is "Warning" or "Error" or "Critical";
            list.Add(new JellyfinActivity(DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime(), text, type, warning));
            if (list.Count >= 30) break;
        }
        return list.OrderByDescending(a => a.At).ToList();
    }

    /// <summary>/System/Info (needs the key): its name, version and its own folders.</summary>
    public static JellyfinServer ParseServer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) throw new FormatException("Jellyfin's answer wasn't its system info.");
        return new JellyfinServer(Cut(Str(r, "ServerName"), 80), Cut(Str(r, "Version"), 30), Cut(Str(r, "ProgramDataPath"), 260),
            Cut(Str(r, "CachePath"), 260), Cut(Str(r, "LogPath"), 260), Cut(Str(r, "TranscodingTempPath"), 260));
    }

    /// <summary>"14.2 Mbit/s", "640 kbit/s", "0 kbit/s" (network speeds are in bits).</summary>
    public static string Rate(double bytesPerSecond)
    {
        double bits = Math.Max(0, bytesPerSecond) * 8;
        return bits >= 1e9 ? $"{bits / 1e9:0.00} Gbit/s" : bits >= 1e6 ? $"{bits / 1e6:0.0} Mbit/s" : $"{bits / 1e3:0} kbit/s";
    }

    /// <summary>"1.23 TB", "512 GB", "34 MB", "12 KB".</summary>
    public static string Size(long bytes)
    {
        double b = Math.Max(0, bytes);
        return b >= 1e12 ? $"{b / 1e12:0.00} TB" : b >= 1e9 ? $"{b / 1e9:0.0} GB" : b >= 1e6 ? $"{b / 1e6:0} MB" : $"{b / 1e3:0} KB";
    }

    static string Ago(TimeSpan t) => t.TotalSeconds < 5 ? "just now" : t.TotalSeconds < 90 ? $"{(int)t.TotalSeconds} s ago" : $"{(int)t.TotalMinutes} min ago";
    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
    static long? Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    static string Cut(string s, int max)
    {
        s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length > max ? s[..(max - 1)] + "…" : s;
    }
}
