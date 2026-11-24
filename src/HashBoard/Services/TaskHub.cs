using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// "Running now": what tools are doing, for the phone. Tools inside HashBoard (a module' page) add a provider;
/// services with a progress address on this PC are asked every 10 seconds while they run. Everything here happens on
/// the UI thread apart from the web requests themselves.
/// </summary>
public sealed class TaskHub
{
    readonly AppHost _host;
    readonly List<Func<DateTime, IEnumerable<TaskInfo>>> _providers = new();
    readonly Dictionary<Guid, (DateTime At, List<TaskInfo> Tasks)> _fromServices = new();
    readonly HashSet<Guid> _asking = new();
    readonly DispatcherTimer _timer;
    static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 256 * 1024 };

    public TaskHub(AppHost host)
    {
        _host = host;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += (_, _) => Poll();
    }

    public void Start() { Poll(); _timer.Start(); }

    /// <summary>A tool inside HashBoard says what it is doing whenever it is asked.</summary>
    public void Add(Func<DateTime, IEnumerable<TaskInfo>> provider) => _providers.Add(provider);

    /// <summary>Asks each running service that has a progress address on this PC what it is doing.</summary>
    public void Poll()
    {
        var live = new HashSet<Guid>();
        foreach (var rt in _host.Services.Items)
        {
            var d = rt.Def;
            if (string.IsNullOrWhiteSpace(d.ProgressUrl) || !TaskFeed.IsLocal(d.ProgressUrl.Trim()) || !ServiceRules.IsUp(rt.State)) continue;
            live.Add(d.Id);
            if (!_asking.Add(d.Id)) continue;                 // the last question hasn't come back yet
            var id = d.Id; var name = d.Name; var url = d.ProgressUrl.Trim();
            _ = Task.Run(async () =>
            {
                List<TaskInfo>? got = null;
                try { got = TaskFeed.Parse(name, await Http.GetStringAsync(url)); } catch (Exception) { }
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    _asking.Remove(id);
                    if (got != null) _fromServices[id] = (DateTime.Now, got);
                });
            });
        }
        foreach (var gone in _fromServices.Keys.Where(k => !live.Contains(k)).ToList()) _fromServices.Remove(gone);
    }

    /// <summary>What is running now, and what has just finished. Answers older than a minute are left out.</summary>
    public List<TaskInfo> Current(DateTime now)
    {
        var list = new List<TaskInfo>();
        foreach (var p in _providers)
            try { list.AddRange(p(now)); } catch (Exception ex) { Log.Write("tasks: a provider failed: " + ex.Message); }
        foreach (var (at, tasks) in _fromServices.Values)
            if (now - at < TimeSpan.FromMinutes(1)) list.AddRange(tasks);
        return list;
    }

    /// <summary>The same, as lines of text (for hb tasks).</summary>
    public static string Text(IEnumerable<TaskInfo> tasks)
    {
        var lines = tasks.Select(t => $"{(t.Running ? "running " : t.Failed ? "failed  " : "finished")}  {t.Source}: {t.Name}"
            + (t.Fraction is double f ? $"  {f * 100:0}%" : "") + (t.Detail.Length > 0 ? $"  ({t.Detail})" : "")).ToList();
        return lines.Count == 0 ? "Nothing is running." : string.Join("\n", lines);
    }
}
