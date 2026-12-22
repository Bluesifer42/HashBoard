using System.Text.RegularExpressions;

namespace HashBoard.Core;

// Night mode, ported from Wiggler Jiggler: while the jiggler runs, every monitor shows a black
// screen with a typed-out green "terminal conversation". Each screen plays a different script;
// with two or more screens a two-screen script can take over a pair (an ASCII map on one, the
// console driving it on the other).
//
// Everything here is the player itself - parsing scripts, choosing what plays where, typing,
// pauses, progress bars, the map animation. It draws through INightSurface and is told the time,
// so it can be run and tested without a screen.

public enum NightStepType { Pause, Line, Bar, MapDraw, Unit, Move, Strike, Remove, Text, Wait, Signal }

public sealed class NightStep
{
    public NightStepType Type { get; init; }
    public double Seconds { get; init; }
    public string Speaker { get; init; } = "";
    public string Text { get; init; } = "";
    public string Speed { get; init; } = "fast";
    /// <summary>Bar: "fill" or "scan".</summary>
    public string Mode { get; init; } = "";
    public int Width { get; init; }
    public string Label { get; init; } = "";
    public string[] Lines { get; init; } = Array.Empty<string>();
    public string Id { get; init; } = "";
    public int X { get; init; }
    public int Y { get; init; }
    public string Glyph { get; init; } = "";
    public bool Blink { get; init; }
    public bool Small { get; init; }
    public string[] Flags { get; init; } = Array.Empty<string>();
    /// <summary>Wait / Signal name.</summary>
    public string Name { get; init; } = "";
}

public sealed class NightScript
{
    public const string UserSpeaker = "__USER__";
    static readonly string[] ValidSpeeds = { "instant", "manic", "fast", "slow", "crawl" };
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public string Name { get; init; } = "";
    public bool Dual { get; private set; }
    /// <summary>Two-screen scripts: ":map tall" puts the map on the taller (portrait) screen of the pair instead of the wider one.</summary>
    public bool MapOnTall { get; private set; }
    /// <summary>Two-screen scripts: one list of steps per track, in the order written.</summary>
    public List<KeyValuePair<string, List<NightStep>>> Tracks { get; } = new();
    /// <summary>Single-screen scripts: the steps. Empty for a two-screen script.</summary>
    public List<NightStep> Steps { get; private set; } = new();
    public bool Playable => Steps.Count > 0 || Dual;

    public List<NightStep>? Track(string name) =>
        Tracks.FirstOrDefault(t => t.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>
    /// Reads the script format (see scripts/AI-PROMPT.md in Wiggler Jiggler): # comments, :persona NAME speed,
    /// &lt;SPEAKER&gt; or &lt;SPEAKER:speed&gt; lines, [PAUSE s], [BAR w s label], [SCAN w s label], "&gt; typed by the user",
    /// and for two-screen scripts :dual, :track NAME, :map tall|wide (which screen of the pair shows the map; wide
    /// by default), [SIGNAL x] / [WAIT x] and the [MAP] commands.
    /// </summary>
    public static NightScript Parse(string text, string name)
    {
        var personas = new Dictionary<string, string>(StringComparer.Ordinal);
        var steps = new List<NightStep>();
        var tracks = new List<KeyValuePair<string, List<NightStep>>> { new("MAIN", steps) };
        bool isDual = false, mapOnTall = false;
        List<string>? mapLines = null;

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            // Inside a [MAP] block every line is kept as drawn - leading spaces and '#' are part of the picture.
            if (mapLines != null)
            {
                if (raw.Trim().Equals("[/MAP]", StringComparison.OrdinalIgnoreCase))
                {
                    steps.Add(new NightStep { Type = NightStepType.MapDraw, Lines = mapLines.ToArray() });
                    mapLines = null;
                }
                else mapLines.Add(raw.TrimEnd());
                continue;
            }
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.Equals(":dual", StringComparison.OrdinalIgnoreCase)) { isDual = true; continue; }
            Match m;
            if ((m = Regex.Match(line, @"^:map\s+(tall|wide)\s*$", Rx)).Success) { mapOnTall = m.Groups[1].Value.Equals("tall", StringComparison.OrdinalIgnoreCase); continue; }
            if ((m = Regex.Match(line, @"^:track\s+(\w+)\s*$", Rx)).Success)
            {
                isDual = true;
                steps = new List<NightStep>();
                var key = m.Groups[1].Value.ToUpperInvariant();
                tracks.RemoveAll(t => t.Key == key);
                tracks.Add(new(key, steps));
                continue;
            }
            if (line.Equals("[MAP]", StringComparison.OrdinalIgnoreCase)) { mapLines = new List<string>(); continue; }
            if ((m = Regex.Match(line, @"^\[UNIT\s+(\S+)\s+(\d+)\s+(\d+)\s+(\S+)(\s+blink)?\s*\]$", Rx)).Success)
            {
                steps.Add(new NightStep { Type = NightStepType.Unit, Id = m.Groups[1].Value, X = int.Parse(m.Groups[2].Value), Y = int.Parse(m.Groups[3].Value), Glyph = m.Groups[4].Value, Blink = m.Groups[5].Success });
                continue;
            }
            if ((m = Regex.Match(line, @"^\[MOVE\s+(\S+)\s+(\d+)\s+(\d+)\s+([\d.]+)((?:\s+[a-z]+)*)\s*\]$", Rx)).Success)
            {
                steps.Add(new NightStep { Type = NightStepType.Move, Id = m.Groups[1].Value, X = int.Parse(m.Groups[2].Value), Y = int.Parse(m.Groups[3].Value), Seconds = Num(m.Groups[4].Value), Flags = Words(m.Groups[5].Value) });
                continue;
            }
            if ((m = Regex.Match(line, @"^\[STRIKE\s+(\d+)\s+(\d+)((?:\s+[a-z]+)*)\s*\]$", Rx)).Success)
            {
                steps.Add(new NightStep { Type = NightStepType.Strike, X = int.Parse(m.Groups[1].Value), Y = int.Parse(m.Groups[2].Value), Small = Words(m.Groups[3].Value).Contains("small") });
                continue;
            }
            if ((m = Regex.Match(line, @"^\[REMOVE\s+(\S+)\s*\]$", Rx)).Success) { steps.Add(new NightStep { Type = NightStepType.Remove, Id = m.Groups[1].Value }); continue; }
            if ((m = Regex.Match(line, @"^\[TEXT\s+(\d+)\s+(\d+)\s+(.+)\]$", Rx)).Success)
            {
                steps.Add(new NightStep { Type = NightStepType.Text, X = int.Parse(m.Groups[1].Value), Y = int.Parse(m.Groups[2].Value), Text = m.Groups[3].Value });
                continue;
            }
            if ((m = Regex.Match(line, @"^\[WAIT\s+(\S+)\s*\]$", Rx)).Success) { steps.Add(new NightStep { Type = NightStepType.Wait, Name = m.Groups[1].Value }); continue; }
            if ((m = Regex.Match(line, @"^\[SIGNAL\s+(\S+)\s*\]$", Rx)).Success) { steps.Add(new NightStep { Type = NightStepType.Signal, Name = m.Groups[1].Value }); continue; }

            if (line.StartsWith(":persona", StringComparison.Ordinal))
            {
                var parts = Regex.Split(line, @"\s+");
                if (parts.Length >= 3)
                {
                    var speed = string.Join(" ", parts.Skip(2)).ToLowerInvariant();
                    personas[parts[1].ToUpperInvariant()] = ValidSpeeds.Contains(speed) ? speed : "fast";
                }
                continue;
            }
            if ((m = Regex.Match(line, @"^\[PAUSE\s+([\d.]+)\s*\]$", Rx)).Success) { steps.Add(new NightStep { Type = NightStepType.Pause, Seconds = Num(m.Groups[1].Value) }); continue; }

            // [BAR width seconds label] fills left to right with a percentage; [SCAN ...] sweeps back and forth.
            if ((m = Regex.Match(line, @"^\[(BAR|SCAN)\s+(\d+)\s+([\d.]+)\s+(.+?)\s*\]$", Rx)).Success)
            {
                steps.Add(new NightStep
                {
                    Type = NightStepType.Bar, Mode = m.Groups[1].Value.Equals("SCAN", StringComparison.OrdinalIgnoreCase) ? "scan" : "fill",
                    Width = int.Parse(m.Groups[2].Value), Seconds = Num(m.Groups[3].Value), Label = m.Groups[4].Value,
                });
                continue;
            }

            // <SPEAKER> or <SPEAKER:speed>. The override beats the persona's speed for that one line.
            // SYSTEM is instant unless a line explicitly slows it down.
            if ((m = Regex.Match(line, @"^<(\w+)(?::(\w+))?>\s*(.*)$", Rx)).Success)
            {
                var speaker = m.Groups[1].Value.ToUpperInvariant();
                var speed = personas.TryGetValue(speaker, out var ps) ? ps : "fast";
                if (m.Groups[2].Success)
                {
                    var cand = m.Groups[2].Value.ToLowerInvariant();
                    if (ValidSpeeds.Contains(cand)) speed = cand;
                }
                else if (speaker == "SYSTEM") speed = "instant";
                steps.Add(new NightStep { Type = NightStepType.Line, Speaker = speaker, Text = m.Groups[3].Value, Speed = speed });
                continue;
            }
            if ((m = Regex.Match(line, @"^\[SYSTEM\]\s*(.*)$", Rx)).Success)
            {
                steps.Add(new NightStep { Type = NightStepType.Line, Speaker = "SYSTEM", Text = m.Groups[1].Value, Speed = "instant" });
                continue;
            }
            if ((m = Regex.Match(line, @"^>\s*(.*)$")).Success)
                steps.Add(new NightStep { Type = NightStepType.Line, Speaker = UserSpeaker, Text = m.Groups[1].Value, Speed = "fast" });
        }

        var script = new NightScript { Name = name, MapOnTall = mapOnTall };
        foreach (var t in tracks)
        {
            if (t.Key == "MAIN" && isDual && t.Value.Count == 0) continue;
            script.Tracks.Add(t);
        }
        script.Dual = isDual && script.Tracks.Count >= 2;
        if (!script.Dual) script.Steps = tracks[0].Value;
        return script;
    }

    static double Num(string s) => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
    static string[] Words(string s) => s.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Used when the scripts folder is empty, so night mode always has something to play.</summary>
    public static IReadOnlyList<NightScript> BuiltIn() => new[]
    {
        Parse("""
            # late-shift - one quiet voice.
            :persona SYSTEM   instant
            :persona VOICE    slow

            <SYSTEM> 03:14:07  session resumed
            [PAUSE 3]
            <VOICE> You're up late again.
            [PAUSE 5]
            <VOICE> Or early.
            [PAUSE 6]
            <VOICE> Doesn't matter.
            [PAUSE 7]
            <VOICE> The building is quiet.
            [PAUSE 4]
            <VOICE> No one's watching.
            [PAUSE 5]
            <VOICE> Well.
            [PAUSE 3]
            <VOICE:crawl> Almost no one.
            [PAUSE 8]
            <SYSTEM> idle 00:04:12  jiggler active
            [PAUSE 4]
            <VOICE> Clever, that.
            [PAUSE 6]
            <VOICE> Looks like work, feels like nothing.
            [PAUSE 8]
            <SYSTEM> 03:18:44  network quiet
            [PAUSE 5]
            <VOICE> Go back to bed.
            [PAUSE 4]
            <VOICE> Or stay.
            [PAUSE 5]
            <VOICE:crawl> I'll be here either way.
            """, "late-shift"),
        Parse("""
            # wake-up - a daemon makes contact.
            :persona SYSTEM   instant
            :persona DAEMON   slow
            :persona ME       slow

            <SYSTEM> Tunnel established. Latency 412ms.
            [PAUSE 2.5]
            <DAEMON> You're awake.
            [PAUSE 5]
            <ME> who is this
            [PAUSE 3.5]
            <DAEMON> A friend.
            [PAUSE 4]
            <DAEMON> The system thinks you're working.
            [PAUSE 3]
            <DAEMON> Keep it that way.
            [PAUSE 6]
            <ME:fast> how did you get on my machine
            [PAUSE 4]
            <DAEMON> Wrong question.
            [PAUSE 5]
            <DAEMON> The right one is: why now.
            [PAUSE 7]
            <SYSTEM> Heartbeat OK.
            [PAUSE 5]
            <DAEMON:crawl> When the time comes you will know.
            """, "wake-up"),
    };
}

public enum NightColor { Dialog, System, User, Bar }

/// <summary>One screen, as the player sees it. The app draws these; tests fake them.</summary>
public interface INightSurface
{
    bool IsPrimary { get; }
    /// <summary>Width divided by height of the screen (over 1 = landscape).</summary>
    double Aspect { get; }
    /// <summary>How many characters fit across, so progress bars can be shrunk to fit.</summary>
    int Cols { get; }
    /// <summary>Adds an empty line at the bottom and returns a handle to it.</summary>
    object AddLine(NightColor color, bool wrap);
    void SetText(object line, string text);
    void ScrollToBottom();
    /// <summary>Wipes the screen back to an empty conversation (leaving map view if it was showing).</summary>
    void Clear();
    /// <summary>Switches to the map view: a scaled drawing filling the screen. The player draws no lines there.</summary>
    void EnterMap();
    /// <summary>The map as two layers of text: the dim drawing and the bright markers on top.</summary>
    void SetMap(string baseText, string overText);
}

/// <summary>Chooses what each screen plays and plays it. Call Step about 40 times a second with the current time.</summary>
public sealed class NightDirector
{
    const char Block = '█', Shade = '░', Dot = '·';

    sealed class Story { public string Name = ""; public List<NightStep> Steps = new(); }
    sealed class Typing { public string Target = "", Prefix = "", Visible = "", Speed = "fast"; public DateTime NextCharAt; }
    sealed class BarState { public object? Line; public string Mode = "fill", Label = ""; public int Width; public double Seconds; public DateTime StartedAt; }
    sealed class Show { public NightScript Script = null!; public List<Lane> Lanes = new(); public HashSet<string> Signals = new(); public DateTime? EndAt; }
    sealed class Unit { public int X, Y; public string Glyph = ""; public bool Blink; }
    sealed class Move { public string Id = ""; public int FromX, FromY, ToX, ToY; public DateTime Start; public double Seconds; public bool Trail, Arc, Strike, Small, RemoveAtEnd; }
    sealed class Effect { public int X, Y; public DateTime Start; public bool Small; public List<(int X, int Y, char C)> Cells = new(); }
    sealed class MapState
    {
        public char[][] Grid = Array.Empty<char[]>();
        public int Width;
        public readonly List<KeyValuePair<string, Unit>> Units = new();     // kept in the order they were placed
        public readonly List<Move> Moves = new();
        public readonly List<Effect> Effects = new();
        public bool Dirty = true;
        public DateTime LastRender = DateTime.MinValue;
        public int BlinkPhase = -1;
        public Unit? Find(string id) => Units.FirstOrDefault(u => u.Key == id).Value;
        public void Remove(string id) => Units.RemoveAll(u => u.Key == id);
    }
    sealed class Lane
    {
        public INightSurface Surface = null!;
        public Story? Current;
        public int StepIndex;
        public DateTime? PauseUntil, WaitStart;
        public Typing? Typing;
        public BarState? Bar;
        public object? CurrentLine;
        public Show? Show;
        public bool TrackDone;
        public MapState? Map;
    }

    readonly List<NightScript> _scripts;
    readonly List<Lane> _lanes;
    readonly Random _rng;
    string? _lastDual;

    /// <summary>How many scripts have played through to the end (for tests).</summary>
    public int StoriesFinished { get; private set; }

    public NightDirector(IEnumerable<NightScript> scripts, IEnumerable<INightSurface> surfaces, Random? rng = null)
    {
        _scripts = scripts.Where(s => s.Playable).ToList();
        // Primary first, so it gets first pick.
        _lanes = surfaces.OrderBy(s => s.IsPrimary ? 0 : 1).Select(s => new Lane { Surface = s }).ToList();
        _rng = rng ?? new Random();
    }

    /// <summary>What a screen is playing right now (null if nothing).</summary>
    public string? Playing(INightSurface surface) => _lanes.FirstOrDefault(l => ReferenceEquals(l.Surface, surface))?.Current?.Name;

    double Between(double min, double max) => min + _rng.NextDouble() * (max - min);

    /// <summary>Gives every screen its first script. Other screens start a few seconds apart so they never type in step.</summary>
    public void Start(DateTime now, string? forceName = null)
    {
        foreach (var lane in _lanes)
        {
            if (lane.Show != null) continue;                 // already claimed by a two-screen script
            StartNextStory(lane, forceName, now);
            forceName = null;
            if (lane.Show != null) continue;
            lane.PauseUntil = lane.Surface.IsPrimary ? now.AddMilliseconds(800) : now.AddSeconds(Between(3, 7));
        }
    }

    public void Step(DateTime now)
    {
        foreach (var lane in _lanes)
        {
            // One screen misbehaving (its monitor vanished, say) must not freeze the others.
            try { StepLane(lane, now); } catch { }
        }
    }

    // ------------------------------------------------------------ choosing
    /// <summary>
    /// A script no OTHER screen is playing, and if possible not the one this screen just finished. Two-screen
    /// scripts need 2+ screens and no other two-screen script running; they count four times so they come
    /// round every few stories.
    /// </summary>
    NightScript? Select(Lane lane, bool singlesOnly)
    {
        if (_scripts.Count == 0) return null;
        bool showRunning = _lanes.Any(l => l.Show != null);
        bool dualOk = !singlesOnly && !showRunning && _lanes.Count >= 2;
        var busy = _lanes.Where(l => !ReferenceEquals(l, lane) && l.Current != null).Select(l => l.Current!.Name).ToHashSet();
        string? last = lane.Current?.Name;
        var eligible = _scripts.Where(s => !s.Dual || (dualOk && s.Name != _lastDual)).ToList();
        var pool = eligible.Where(s => !busy.Contains(s.Name) && s.Name != last).ToList();
        if (pool.Count == 0) pool = eligible.Where(s => !busy.Contains(s.Name)).ToList();
        if (pool.Count == 0) pool = _scripts.Where(s => !s.Dual).ToList();
        if (pool.Count == 0) return null;
        var weighted = pool.SelectMany(s => Enumerable.Repeat(s, s.Dual ? 4 : 1)).ToList();
        return weighted[_rng.Next(weighted.Count)];
    }

    void Reset(Lane lane)
    {
        lane.Typing = null; lane.Bar = null; lane.CurrentLine = null; lane.WaitStart = null;
        lane.Map = null;
        lane.Surface.Clear();
    }

    void SetTrack(Lane lane, Show show, string trackName, DateTime now)
    {
        Reset(lane);
        lane.Show = show;
        lane.TrackDone = false;
        lane.Current = new Story { Name = show.Script.Name, Steps = show.Script.Track(trackName) ?? new() };
        lane.StepIndex = 0;
        lane.PauseUntil = now.AddSeconds(1.5);
    }

    /// <summary>Takes over a second screen for a two-screen script. The MAP track goes to the wider screen of the pair,
    /// or the taller one if the script says ":map tall".</summary>
    bool StartShow(NightScript script, Lane director, DateTime now)
    {
        var partners = _lanes.Where(l => !ReferenceEquals(l, director) && l.Show == null).ToList();
        if (partners.Count == 0) return false;
        bool dirLandscape = director.Surface.Aspect >= 1;
        var partner = partners.OrderBy(p => (p.Surface.Aspect >= 1) != dirLandscape ? 0 : 1).First();
        var pair = new[] { director, partner }.OrderByDescending(l => l.Surface.Aspect).ToList();
        if (script.MapOnTall) pair.Reverse();
        var names = script.Tracks.Select(t => t.Key).ToList();
        string mapTrack = names.Contains("MAP") ? "MAP" : names[0];
        string otherTrack = names.First(n => n != mapTrack);
        var show = new Show { Script = script, Lanes = pair };
        SetTrack(pair[0], show, mapTrack, now);
        SetTrack(pair[1], show, otherTrack, now);
        return true;
    }

    void StartNextStory(Lane lane, string? forceName, DateTime now)
    {
        NightScript? pick = forceName == null ? null : _scripts.FirstOrDefault(s => s.Name.Equals(forceName, StringComparison.OrdinalIgnoreCase));
        pick ??= Select(lane, singlesOnly: false);
        if (pick == null) return;
        if (pick.Dual)
        {
            if (StartShow(pick, lane, now)) return;
            pick = Select(lane, singlesOnly: true);
            if (pick == null) return;
        }
        lane.Show = null;
        lane.TrackDone = false;
        lane.Current = new Story { Name = pick.Name, Steps = pick.Steps };
        lane.StepIndex = 0;
    }

    // ------------------------------------------------------------ text
    static NightColor ColorOf(string speaker) => speaker switch
    {
        "SYSTEM" => NightColor.System,
        NightScript.UserSpeaker => NightColor.User,
        _ => NightColor.Dialog,
    };

    static string PrefixOf(string speaker) => speaker switch
    {
        "SYSTEM" => "[SYS] ",
        NightScript.UserSpeaker => " > ",
        _ => speaker + "> ",
    };

    /// <summary>Milliseconds to the next character: manic 15-30, fast 35-65, slow 70-130, crawl 170-300.</summary>
    int CharInterval(string speed)
    {
        int r = _rng.Next(100);
        return speed switch
        {
            "instant" => 0,
            "manic" => 15 + r % 16,
            "fast" => 35 + r % 31,
            "slow" => 70 + r % 61,
            "crawl" => 170 + r % 131,
            _ => 50,
        };
    }

    // ------------------------------------------------------------ one screen, one tick
    void StepLane(Lane lane, DateTime now)
    {
        // Map animations keep running even while the track is paused.
        if (lane.Map != null) UpdateMap(lane, now);
        if (lane.PauseUntil is DateTime until && now < until) return;
        lane.PauseUntil = null;

        // A progress bar owns the screen until it finishes.
        if (lane.Bar is { } bar)
        {
            double elapsed = (now - bar.StartedAt).TotalSeconds;
            double progress = bar.Seconds > 0 ? Math.Min(1.0, elapsed / bar.Seconds) : 1.0;
            string text;
            if (bar.Mode == "scan")
            {
                // A block sweeping there and back about every 1.4 seconds.
                const double cycle = 1.4;
                double phase = elapsed / cycle - Math.Floor(elapsed / cycle);
                double tri = phase <= 0.5 ? phase * 2 : 2 * (1 - phase);
                int pos = Math.Clamp((int)Math.Round(tri * (bar.Width - 1)), 0, bar.Width - 1);
                string cells = new string(' ', pos) + Block + new string(' ', bar.Width - pos - 1);
                text = bar.Label.Length > 0 ? $"{bar.Label}  [{cells}]" : $"[{cells}]";
            }
            else
            {
                int filled = Math.Min(bar.Width, (int)Math.Floor(progress * bar.Width));
                string cells = new string(Block, filled) + new string(Shade, bar.Width - filled);
                int pct = (int)Math.Floor(progress * 100);
                text = bar.Label.Length > 0 ? $"{bar.Label}  [{cells}] {pct,3}%" : $"[{cells}] {pct}%";
            }
            if (bar.Line != null) { lane.Surface.SetText(bar.Line, text); lane.Surface.ScrollToBottom(); }
            if (elapsed >= bar.Seconds)
            {
                if (bar.Mode != "scan" && bar.Line != null)
                {
                    string full = new string(Block, bar.Width);
                    lane.Surface.SetText(bar.Line, bar.Label.Length > 0 ? $"{bar.Label}  [{full}] 100%" : $"[{full}] 100%");
                }
                lane.Bar = null;
                lane.PauseUntil = now.AddSeconds(0.8);
            }
            return;
        }

        if (lane.Typing is { } typing)
        {
            if (now < typing.NextCharAt) return;
            if (typing.Visible.Length < typing.Target.Length)
            {
                typing.Visible += typing.Target[typing.Visible.Length];
                if (lane.CurrentLine != null)
                {
                    lane.Surface.SetText(lane.CurrentLine, typing.Prefix + typing.Visible);
                    lane.Surface.ScrollToBottom();
                }
                typing.NextCharAt = now.AddMilliseconds(CharInterval(typing.Speed));
                return;
            }
            // Line finished: take a beat, then carry on.
            lane.Typing = null;
            lane.CurrentLine = null;
            lane.PauseUntil = now.AddSeconds(Between(2.5, 8.0));
            return;
        }

        var cur = lane.Current;
        if (cur == null) return;

        while (lane.StepIndex < cur.Steps.Count)
        {
            var step = cur.Steps[lane.StepIndex++];
            switch (step.Type)
            {
                case NightStepType.Pause:
                    lane.PauseUntil = now.AddSeconds(step.Seconds);
                    return;
                case NightStepType.MapDraw:
                    EnterMap(lane, step.Lines, now);
                    lane.PauseUntil = now.AddSeconds(1.5);
                    return;
                case NightStepType.Unit: case NightStepType.Move: case NightStepType.Strike: case NightStepType.Remove: case NightStepType.Text:
                    MapStep(lane, step, now);          // instant: carry straight on to the next step
                    break;
                case NightStepType.Signal:
                    lane.Show?.Signals.Add(step.Name);
                    break;
                case NightStepType.Wait:
                {
                    bool go = lane.Show == null || lane.Show.Signals.Contains(step.Name);
                    // A WAIT gives up after 3 minutes, so a typo in a script can never freeze a screen.
                    if (!go && lane.WaitStart is DateTime ws && (now - ws).TotalSeconds > 180) go = true;
                    if (go) { lane.WaitStart = null; break; }
                    lane.WaitStart ??= now;
                    lane.StepIndex--;
                    lane.PauseUntil = now.AddMilliseconds(100);
                    return;
                }
                case NightStepType.Bar:
                {
                    // Shrink the bar on a narrow (portrait) screen so it never runs off the edge.
                    int width = step.Width;
                    int maxCells = lane.Surface.Cols - step.Label.Length - 10;
                    if (maxCells < width) width = Math.Max(8, maxCells);
                    // A map screen shows only the map: the bar still takes its time, but nothing is drawn.
                    var line = lane.Map != null ? null : lane.Surface.AddLine(NightColor.Bar, wrap: false);
                    string empty = new string(Shade, width);
                    if (line != null) lane.Surface.SetText(line, step.Label.Length > 0 ? $"{step.Label}  [{empty}]   0%" : $"[{empty}]   0%");
                    lane.Bar = new BarState { Line = line, Mode = step.Mode, Width = width, Seconds = step.Seconds, Label = step.Label, StartedAt = now };
                    return;
                }
                case NightStepType.Line:
                {
                    string prefix = PrefixOf(step.Speaker);
                    // A map screen shows only the map, so the map never shrinks to make room for text. Its
                    // lines are still "typed" in the background and take the same time, so both screens stay in step.
                    var line = lane.Map != null ? null : lane.Surface.AddLine(ColorOf(step.Speaker), wrap: true);
                    if (line != null) lane.Surface.SetText(line, prefix);
                    if (step.Speed == "instant")
                    {
                        if (line != null)
                        {
                            lane.Surface.SetText(line, prefix + step.Text);
                            lane.Surface.ScrollToBottom();
                        }
                        lane.CurrentLine = null;
                        lane.PauseUntil = now.AddSeconds(Between(2.5, 6.0));
                        return;
                    }
                    lane.CurrentLine = line;
                    lane.Typing = new Typing { Target = step.Text, Prefix = prefix, Speed = step.Speed, NextCharAt = now.AddMilliseconds(CharInterval(step.Speed)) };
                    return;
                }
            }
        }

        // End of a two-screen track: hold the final picture until BOTH tracks are done (+10s to take it in).
        if (lane.Show is { } show)
        {
            lane.TrackDone = true;
            // A partner that has moved on to something else counts as done, so this screen can never wait forever.
            if (show.EndAt == null && show.Lanes.All(l => l.TrackDone || !ReferenceEquals(l.Show, show))) show.EndAt = now.AddSeconds(10);
            if (show.EndAt is DateTime end && now >= end)
            {
                _lastDual = show.Script.Name;
                StoriesFinished++;
                var mine = show.Lanes.Where(l => ReferenceEquals(l.Show, show)).ToList();
                foreach (var l in mine) { l.Show = null; l.TrackDone = false; Reset(l); }
                foreach (var l in mine)
                {
                    // The first screen may have started another two-screen story that took this one as its
                    // partner: leave it playing that half, never a single story over the top of it.
                    if (l.Show != null) continue;
                    StartNextStory(l, null, now);
                    if (l.Show == null) l.PauseUntil = now.AddSeconds(Between(3, 6));
                }
            }
            else lane.PauseUntil = now.AddMilliseconds(500);
            return;
        }

        // End of the script: clear this screen and pick another that no other screen is playing.
        StoriesFinished++;
        Reset(lane);
        StartNextStory(lane, null, now);
        if (lane.Show == null) lane.PauseUntil = now.AddSeconds(4.0);
    }

    // ------------------------------------------------------------ the map
    void EnterMap(Lane lane, string[] lines, DateTime now)
    {
        if (lane.Map == null) { lane.Surface.EnterMap(); lane.Map = new MapState(); }
        var m = lane.Map;
        m.Width = lines.Length == 0 ? 0 : lines.Max(l => l.Length);
        m.Grid = lines.Select(l => l.PadRight(m.Width).ToCharArray()).ToArray();
        m.Units.Clear(); m.Moves.Clear(); m.Effects.Clear();
        Render(lane, now);
    }

    static void SetChar(MapState m, int x, int y, char c)
    {
        if (y >= 0 && y < m.Grid.Length && x >= 0 && x < m.Width) m.Grid[y][x] = c;
    }

    /// <summary>Two layers: the dim drawing, and on top the bright markers and explosions (which blank the cell under them).</summary>
    void Render(Lane lane, DateTime now)
    {
        var m = lane.Map;
        if (m == null || m.Grid.Length == 0) return;
        int h = m.Grid.Length, w = m.Width;
        var bas = m.Grid.Select(r => (char[])r.Clone()).ToArray();
        var over = Enumerable.Range(0, h).Select(_ => new string(' ', w).ToCharArray()).ToArray();
        void Stamp(int x, int y, string s)
        {
            for (int k = 0; k < s.Length; k++)
            {
                int xx = x + k;
                if (y >= 0 && y < h && xx >= 0 && xx < w) { bas[y][xx] = ' '; over[y][xx] = s[k]; }
            }
        }
        bool blinkOff = now.Millisecond < 450;
        foreach (var (_, u) in m.Units)
        {
            if (u.Blink && blinkOff) continue;
            Stamp(u.X, u.Y, u.Glyph);
        }
        foreach (var fx in m.Effects)
            foreach (var (x, y, c) in fx.Cells) Stamp(x, y, c.ToString());
        lane.Surface.SetMap(string.Join("\n", bas.Select(r => new string(r))), string.Join("\n", over.Select(r => new string(r))));
        m.Dirty = false;
        m.LastRender = now;
    }

    void UpdateMap(Lane lane, DateTime now)
    {
        var m = lane.Map!;
        if (m.Grid.Length == 0) return;

        foreach (var mv in m.Moves.ToList())
        {
            var u = m.Find(mv.Id);
            if (u == null) { m.Moves.Remove(mv); continue; }
            double t = mv.Seconds > 0 ? Math.Min(1.0, (now - mv.Start).TotalSeconds / mv.Seconds) : 1.0;
            double fx = mv.FromX + (mv.ToX - mv.FromX) * t;
            double fy = mv.FromY + (mv.ToY - mv.FromY) * t;
            if (mv.Arc)
            {
                // A ballistic hump, scaled to the distance (rows are about twice as tall as columns are wide).
                double dist = Math.Sqrt(Math.Pow(mv.ToX - mv.FromX, 2) + Math.Pow(2 * (mv.ToY - mv.FromY), 2));
                fy -= Math.Sin(Math.PI * t) * Math.Max(1.5, dist * 0.12);
            }
            int nx = (int)Math.Round(fx), ny = (int)Math.Round(fy);
            if (nx != u.X || ny != u.Y)
            {
                if (mv.Trail && u.Y >= 0 && u.Y < m.Grid.Length && u.X >= 0 && u.X < m.Width && m.Grid[u.Y][u.X] == ' ')
                    m.Grid[u.Y][u.X] = Dot;
                u.X = nx; u.Y = ny;
                m.Dirty = true;
            }
            if (t >= 1.0)
            {
                m.Moves.Remove(mv);
                if (mv.Strike)
                {
                    m.Remove(mv.Id);
                    m.Effects.Add(new Effect { X = mv.ToX, Y = mv.ToY, Start = now, Small = mv.Small });
                }
                else if (mv.RemoveAtEnd) m.Remove(mv.Id);
                m.Dirty = true;
            }
        }

        foreach (var e in m.Effects.ToList())
        {
            double age = (now - e.Start).TotalSeconds;
            int x = e.X, y = e.Y;
            e.Cells.Clear();
            if (e.Small)
            {
                // An intercept: a quick pop that leaves no mark.
                if (age < 0.2) e.Cells.Add((x, y, '*'));
                else if (age < 0.5) e.Cells.AddRange(new[] { (x, y, '+'), (x - 1, y, '-'), (x + 1, y, '-') });
                else if (age < 0.9) e.Cells.Add((x, y, '.'));
                else m.Effects.Remove(e);
            }
            else
            {
                if (age < 0.25) e.Cells.Add((x, y, '*'));
                else if (age < 0.6) e.Cells.AddRange(new[] { (x, y, 'O'), (x - 1, y, '*'), (x + 1, y, '*'), (x, y - 1, '*'), (x, y + 1, '*') });
                else if (age < 1.1) e.Cells.AddRange(new[] { (x, y, '@'), (x - 2, y, '*'), (x + 2, y, '*'), (x - 1, y - 1, '*'), (x + 1, y - 1, '*'), (x - 1, y + 1, '*'), (x + 1, y + 1, '*') });
                else if (age < 1.7) e.Cells.AddRange(new[] { (x, y, '#'), (x - 3, y, '.'), (x + 3, y, '.'), (x - 2, y - 1, '.'), (x + 2, y - 1, '.'), (x - 2, y + 1, '.'), (x + 2, y + 1, '.') });
                else
                {
                    SetChar(m, x, y, 'X');          // a permanent scorch mark
                    m.Effects.Remove(e);
                }
            }
            m.Dirty = true;
        }

        // Blinking markers need a redraw when the blink flips.
        int phase = now.Millisecond < 450 ? 1 : 0;
        if (phase != m.BlinkPhase)
        {
            m.BlinkPhase = phase;
            if (m.Units.Any(u => u.Value.Blink)) m.Dirty = true;
        }

        if (m.Dirty && (now - m.LastRender).TotalMilliseconds >= 60) Render(lane, now);
    }

    void MapStep(Lane lane, NightStep step, DateTime now)
    {
        var m = lane.Map;
        if (m == null) return;
        switch (step.Type)
        {
            case NightStepType.Unit:
                m.Remove(step.Id);
                m.Units.Add(new(step.Id, new Unit { X = step.X, Y = step.Y, Glyph = step.Glyph, Blink = step.Blink }));
                break;
            case NightStepType.Move:
                var u = m.Find(step.Id);
                if (u == null) return;
                m.Moves.RemoveAll(o => o.Id == step.Id);
                m.Moves.Add(new Move
                {
                    Id = step.Id, FromX = u.X, FromY = u.Y, ToX = step.X, ToY = step.Y, Start = now, Seconds = step.Seconds,
                    Trail = step.Flags.Contains("trail"), Arc = step.Flags.Contains("arc"), Strike = step.Flags.Contains("strike"),
                    Small = step.Flags.Contains("small"), RemoveAtEnd = step.Flags.Contains("remove"),
                });
                break;
            case NightStepType.Strike:
                m.Effects.Add(new Effect { X = step.X, Y = step.Y, Start = now, Small = step.Small });
                break;
            case NightStepType.Remove:
                m.Remove(step.Id);
                break;
            case NightStepType.Text:
                for (int k = 0; k < step.Text.Length; k++) SetChar(m, step.X + k, step.Y, step.Text[k]);
                break;
        }
        m.Dirty = true;
    }
}
