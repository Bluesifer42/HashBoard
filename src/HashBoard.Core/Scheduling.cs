namespace HashBoard.Core;

public enum Repeat { Once, EveryMinutes, EveryHours, EveryDays, EveryWeeks, EveryMonths }

public enum ActionKind { Notify, JigglerStart, JigglerStop }

public sealed class ScheduleItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>The first time it was due. Repeats are counted from here so "the 31st monthly" never drifts.</summary>
    public DateTime Anchor { get; set; }
    public DateTime NextDue { get; set; }
    public Repeat Repeat { get; set; } = Repeat.Once;
    public int Every { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public ActionKind Action { get; set; } = ActionKind.Notify;
    /// <summary>Extra for the action, e.g. how long to run the jiggler ("8h").</summary>
    public string ActionArg { get; set; } = "";
    public DateTime? LastFired { get; set; }
    /// <summary>A one-off that has already happened.</summary>
    public bool Done { get; set; }
}

public sealed record Fired(ScheduleItem Item, DateTime DueAt, bool Late);

public static class Recurrence
{
    public static DateTime Occurrence(DateTime anchor, Repeat repeat, int every, long n) => repeat switch
    {
        Repeat.EveryMinutes => anchor.AddMinutes((double)n * every),
        Repeat.EveryHours => anchor.AddHours((double)n * every),
        Repeat.EveryDays => anchor.AddDays((double)n * every),
        Repeat.EveryWeeks => anchor.AddDays(7.0 * n * every),
        Repeat.EveryMonths => anchor.AddMonths(checked((int)(n * every))),
        _ => anchor,
    };

    /// <summary>The first occurrence strictly after <paramref name="after"/>.</summary>
    public static DateTime NextAfter(DateTime anchor, Repeat repeat, int every, DateTime after)
    {
        if (repeat == Repeat.Once || anchor > after) return anchor;
        every = Math.Max(1, every);
        long n;
        if (repeat == Repeat.EveryMonths)
        {
            n = Math.Max(0, ((after.Year - anchor.Year) * 12L + after.Month - anchor.Month) / every - 1);
        }
        else
        {
            double minutes = repeat switch
            {
                Repeat.EveryMinutes => every,
                Repeat.EveryHours => every * 60.0,
                Repeat.EveryDays => every * 1440.0,
                _ => every * 10080.0,
            };
            n = Math.Max(0, (long)((after - anchor).TotalMinutes / minutes) - 1);
        }
        DateTime due;
        do { due = Occurrence(anchor, repeat, every, n++); } while (due <= after);
        return due;
    }

    public static string Describe(Repeat repeat, int every)
    {
        if (repeat == Repeat.Once) return "once";
        string unit = repeat switch
        {
            Repeat.EveryMinutes => "minute",
            Repeat.EveryHours => "hour",
            Repeat.EveryDays => "day",
            Repeat.EveryWeeks => "week",
            _ => "month",
        };
        return every <= 1 ? $"every {unit}" : $"every {every} {unit}s";
    }
}

/// <summary>The schedule itself. Pure logic: the app calls Tick with the current time and acts on what comes back.</summary>
public sealed class Scheduler
{
    /// <summary>Anything fired this long after it was due counts as "missed while HashBoard was off".</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(2);

    public List<ScheduleItem> Items { get; set; } = new();

    /// <summary>Fire everything that is due. A repeat that was missed several times fires once, then moves on to its next future time.</summary>
    public List<Fired> Tick(DateTime now)
    {
        var fired = new List<Fired>();
        foreach (var it in Items)
        {
            if (!it.Enabled || it.Done || it.NextDue > now) continue;
            fired.Add(new Fired(it, it.NextDue, now - it.NextDue > LateAfter));
            it.LastFired = now;
            if (it.Repeat == Repeat.Once) it.Done = true;
            else it.NextDue = Recurrence.NextAfter(it.Anchor, it.Repeat, it.Every, now);
        }
        return fired;
    }

    public IEnumerable<ScheduleItem> Upcoming() =>
        Items.Where(i => i.Enabled && !i.Done).OrderBy(i => i.NextDue);
}

public static class TimeText
{
    /// <summary>"in 3 h 20 min", "tomorrow 09:00", "Mon 14 Dec 09:00", "2 h ago".</summary>
    public static string Relative(DateTime when, DateTime now)
    {
        var d = when - now;
        if (d < TimeSpan.Zero)
        {
            var a = -d;
            if (a.TotalMinutes < 1) return "just now";
            if (a.TotalHours < 1) return $"{(int)a.TotalMinutes} min ago";
            if (a.TotalDays < 1) return $"{(int)a.TotalHours} h ago";
            return $"{(int)a.TotalDays} d ago";
        }
        if (d.TotalMinutes < 1) return "in under a minute";
        if (d.TotalHours < 1) return $"in {(int)d.TotalMinutes} min";
        if (when.Date == now.Date) return $"in {(int)d.TotalHours} h {d.Minutes} min";
        if (when.Date == now.Date.AddDays(1)) return $"tomorrow {when:HH:mm}";
        if (d.TotalDays < 7) return $"{when:ddd HH:mm}";
        return when.Year == now.Year ? $"{when:ddd d MMM HH:mm}" : $"{when:d MMM yyyy HH:mm}";
    }

    public static string Days(int days) => days == 1 ? "1 day" : $"{days} days";
}
