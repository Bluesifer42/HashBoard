using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HashBoard.Core;

/// <summary>
/// One thing a tool is doing (or has just finished), for the "Running now" card on the phone: a download, a
/// conversion, a backup. Fraction is 0..1, or null when the tool doesn't know how far along it is.
/// </summary>
public sealed record TaskInfo(string Source, string Name, double? Fraction, string Detail, bool Running, bool Failed = false);

/// <summary>
/// A tool tells HashBoard what it is doing through a small progress page on this PC (a service's progress
/// address), in this shape:
///   {"tasks":[{"name":"Ex Machina (2015)","done":0.42,"detail":"2.1 MB/s, about 12 min left","state":"running"}]}
/// state is running (the default), done or failed; done is 0..1 and optional.
/// </summary>
public static class TaskFeed
{
    public const int MaxTasks = 20;

    public static List<TaskInfo> Parse(string source, string json)
    {
        var list = new List<TaskInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return list;
            foreach (var t in tasks.EnumerateArray())
            {
                if (list.Count >= MaxTasks || t.ValueKind != JsonValueKind.Object) break;
                string name = Text(t, "name", 120);
                if (name.Length == 0) continue;
                double? done = t.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var f)
                    ? Math.Clamp(f, 0, 1) : null;
                string state = Text(t, "state", 20).ToLowerInvariant();
                list.Add(new TaskInfo(source, name, done, Text(t, "detail", 160), state is "" or "running", state == "failed"));
            }
        }
        catch (JsonException) { }
        return list;
    }

    static string Text(JsonElement t, string name, int max)
    {
        var s = t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        s = new string(s.Where(c => !char.IsControl(c)).ToArray());
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>Progress addresses must be on this PC: what is running here is nobody else's business.</summary>
    public static bool IsLocal(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
        && (u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>"about 12 min left" / "about 2 h 5 min left" / "almost done".</summary>
    public static string Left(TimeSpan left) =>
        left.TotalMinutes < 1 ? "almost done"
        : left.TotalHours < 1 ? $"about {Math.Ceiling(left.TotalMinutes):0} min left"
        : $"about {(int)left.TotalHours} h {left.Minutes} min left";
}
