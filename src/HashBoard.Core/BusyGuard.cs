namespace HashBoard.Core;

/// <summary>What the busy guard holds: nothing, "keep the PC awake", or "keep the PC awake with the screen on".</summary>
public enum AwakeHold { None, System, Screen }

/// <summary>One sign that work is going on. NeedsScreen = the job stalls if the screen turns off (e.g. a job in a browser that needs the page on screen).</summary>
public sealed record BusySignal(string Reason, bool NeedsScreen);

/// <summary>
/// Decides what to hold from the latest signs of work. It keeps holding for a few minutes after the last sign, so a
/// short pause between steps doesn't let the PC drop off; the screen stays on for that long after the last screen job too.
/// </summary>
public sealed class BusyDecider
{
    public TimeSpan Linger { get; init; } = TimeSpan.FromMinutes(5);
    DateTime? _lastBusy, _lastScreen;

    public AwakeHold Hold { get; private set; }
    public string Reason { get; private set; } = "";
    /// <summary>True while it is only holding on for a few minutes after work stopped.</summary>
    public bool WindingDown { get; private set; }

    public AwakeHold Update(IReadOnlyList<BusySignal> signals, DateTime now)
    {
        if (signals.Count > 0) { _lastBusy = now; Reason = string.Join("; ", signals.Select(s => s.Reason).Distinct()); }
        if (signals.Any(s => s.NeedsScreen)) _lastScreen = now;
        bool busy = _lastBusy is DateTime b && now - b < Linger;
        bool screen = _lastScreen is DateTime sc && now - sc < Linger;
        Hold = !busy ? AwakeHold.None : screen ? AwakeHold.Screen : AwakeHold.System;
        WindingDown = Hold != AwakeHold.None && signals.Count == 0;
        if (Hold == AwakeHold.None) Reason = "";
        return Hold;
    }
}

/// <summary>Spots what changed since the last look, from numbers alone (sizes or times): nothing is opened or read.</summary>
public sealed class GrowthTracker
{
    readonly Dictionary<string, long> _last = new(StringComparer.OrdinalIgnoreCase);
    bool _primed;

    /// <summary>Keys whose value went up since the last call, plus new keys (a new file appearing). The first call only takes a baseline.</summary>
    public List<string> Grew(IReadOnlyDictionary<string, long> values)
    {
        var grew = new List<string>();
        if (_primed)
            foreach (var (key, value) in values)
                if (_last.TryGetValue(key, out var before) ? value > before : value > 0) grew.Add(key);
        _last.Clear();
        foreach (var (key, value) in values) _last[key] = value;
        _primed = true;
        return grew;
    }
}
