namespace HashBoard.Core;

/// <summary>The services "Pause all" stopped, so the same ones can be started again together.</summary>
public sealed class PauseState
{
    public List<Guid> Services { get; set; } = new();
    public DateTime PausedAt { get; set; }
    /// <summary>When they start again by themselves. Null means: when you resume them.</summary>
    public DateTime? ResumeAt { get; set; }
}

public static class PauseRules
{
    /// <summary>
    /// "22:30" is a time of day (tomorrow if it has already passed today); "45m", "2h", "1h30m" or a bare
    /// number of minutes is how long. Anything over a week is refused as a likely typo.
    /// </summary>
    public static bool TryParseUntil(string? text, DateTime now, out DateTime at)
    {
        at = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.Contains(':')) return UntilParser.TryParse(t, now, out at);
        if (!DurationParser.TryParse(t, out var span) || span > TimeSpan.FromDays(7)) return false;
        at = now + span;
        return true;
    }

    public static bool Due(PauseState? p, DateTime now) => p?.ResumeAt is DateTime at && now >= at;

    /// <summary>"until 22:30", "until 07:00 tomorrow", "until you resume them".</summary>
    public static string Describe(PauseState p, DateTime now) => p.ResumeAt is DateTime at ? "until " + When(at, now) : "until you resume them";

    /// <summary>"at 22:30", "at 07:00 tomorrow", "when you resume them".</summary>
    public static string Comeback(PauseState p, DateTime now) => p.ResumeAt is DateTime at ? "at " + When(at, now) : "when you resume them";

    /// <summary>"22:30", "07:00 tomorrow", "09:00 Fri 27 Nov".</summary>
    public static string When(DateTime at, DateTime now) =>
        $"{at:HH:mm}{(at.Date == now.Date ? "" : at.Date == now.Date.AddDays(1) ? " tomorrow" : at.ToString(" ddd d MMM"))}";

    /// <summary>
    /// Pausing again while already paused adds to the list (so one resume brings everything back) and the
    /// newest choice of when to resume wins.
    /// </summary>
    public static PauseState Merge(PauseState? earlier, IEnumerable<Guid> stopping, DateTime now, DateTime? resumeAt) => new()
    {
        Services = (earlier?.Services ?? new List<Guid>()).Union(stopping).ToList(),
        PausedAt = earlier?.PausedAt ?? now,
        ResumeAt = resumeAt,
    };

    /// <summary>Taking one service out (started by hand, or deleted). Returns null once nothing is left paused.</summary>
    public static PauseState? Without(PauseState? p, Guid id)
    {
        if (p == null) return null;
        p.Services.Remove(id);
        return p.Services.Count == 0 ? null : p;
    }
}
