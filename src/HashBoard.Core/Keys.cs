namespace HashBoard.Core;

/// <summary>
/// One API key to keep track of. HashBoard records WHEN it was rotated and where it is used.
/// It never holds the key itself - there is deliberately no field for it.
/// </summary>
public sealed class KeyRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "";
    /// <summary>Projects / places that use this key, so you know what to update when it changes.</summary>
    public string UsedIn { get; set; } = "";
    public DateTime LastRotated { get; set; } = DateTime.Today;
    public int RotateEveryDays { get; set; } = 90;
    public int WarnDays { get; set; } = 14;
    public string Notes { get; set; } = "";
    /// <summary>Which reminder was last sent, so each stage is announced once.</summary>
    public string LastRemindStage { get; set; } = "";
}

public enum KeyState { Ok, DueSoon, Overdue }

public static class KeyMath
{
    public static DateTime DueDate(KeyRecord k) => k.LastRotated.Date.AddDays(Math.Max(1, k.RotateEveryDays));

    /// <summary>Whole days until it is due; negative once overdue.</summary>
    public static int DaysLeft(KeyRecord k, DateTime today) => (int)(DueDate(k) - today.Date).TotalDays;

    public static KeyState State(KeyRecord k, DateTime today)
    {
        int left = DaysLeft(k, today);
        if (left < 0) return KeyState.Overdue;
        return left <= Math.Max(0, k.WarnDays) ? KeyState.DueSoon : KeyState.Ok;
    }

    /// <summary>
    /// Reminder stages: once when the key enters its warning window, again at 7, 3 and 1 days and on
    /// the day, then every day while overdue. Empty means nothing to say yet.
    /// </summary>
    public static string RemindStage(KeyRecord k, DateTime today)
    {
        int left = DaysLeft(k, today);
        if (left < 0) return "overdue-" + today.ToString("yyyyMMdd");
        if (left > Math.Max(0, k.WarnDays)) return "";
        foreach (int t in new[] { 0, 1, 3, 7 })
            if (left <= t) return "due-" + t;
        return "due-window";
    }

    public static bool ShouldRemind(KeyRecord k, DateTime today)
    {
        var stage = RemindStage(k, today);
        return stage.Length > 0 && stage != k.LastRemindStage;
    }

    public static string DueText(KeyRecord k, DateTime today)
    {
        int left = DaysLeft(k, today);
        if (left < 0) return $"{TimeText.Days(-left)} overdue";
        if (left == 0) return "due today";
        return $"due in {TimeText.Days(left)}";
    }

    public static void MarkRotated(KeyRecord k, DateTime today)
    {
        k.LastRotated = today.Date;
        k.LastRemindStage = "";
    }
}

/// <summary>Checks for what agents send with hb key: names and dates only, never a key.</summary>
public static class KeyRules
{
    // Well-known key and token prefixes, and any long run of letters AND digits (a key, a token, a JWT...).
    static readonly System.Text.RegularExpressions.Regex Known = new(
        @"(sk-[A-Za-z0-9_\-]{10,}|sk_(live|test)_[A-Za-z0-9]{10,}|rk_(live|test)_[A-Za-z0-9]{10,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}"
        + @"|xox[abprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_\-]{30,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})");
    static readonly System.Text.RegularExpressions.Regex Run = new(@"[A-Za-z0-9_\-+/=]{32,}");

    /// <summary>True when the text holds something that looks like a key or token, so it is refused, not stored.</summary>
    public static bool LooksLikeSecret(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (Known.IsMatch(s)) return true;
        foreach (System.Text.RegularExpressions.Match m in Run.Matches(s))
            if (m.Value.Any(char.IsDigit) && m.Value.Any(char.IsLetter)) return true;
        return false;
    }

    /// <summary>The tracked key with this name (any case), or null.</summary>
    public static KeyRecord? Find(IEnumerable<KeyRecord> keys, string name) =>
        keys.FirstOrDefault(k => string.Equals(k.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>"today", "yesterday" or yyyy-MM-dd; never a date after today.</summary>
    public static bool TryDate(string? s, DateTime today, out DateTime date)
    {
        date = today.Date;
        var t = (s ?? "").Trim().ToLowerInvariant();
        if (t is "" or "today") return true;
        if (t == "yesterday") { date = today.Date.AddDays(-1); return true; }
        if (!DateTime.TryParseExact(t, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d) || d.Date > today.Date) return false;
        date = d.Date;
        return true;
    }
}
