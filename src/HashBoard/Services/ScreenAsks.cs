using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// An agent's "this needs your click": the owner's phone dashboard shows the live picture of that window (or screen),
/// they tap the button on it, press Click, and it is gone. Agents only ask; the click is always the owner's, from a
/// paired phone. Kept in screen-asks.json so an update or restart doesn't lose one.
/// </summary>
public sealed class ScreenAsk
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    /// <summary>Part of the window's title (e.g. "Cloudflare"); empty = the whole main screen.</summary>
    public string Window { get; set; } = "";
    public string Project { get; set; } = "";
    public string AddedBy { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime? Clicked { get; set; }
    public string ClickedBy { get; set; } = "";
    public DateTime? Cancelled { get; set; }
    public bool Open => Clicked == null && Cancelled == null;
}

public sealed class ScreenAskBook { public List<ScreenAsk> Items { get; set; } = new(); }

public sealed class ScreenAsks
{
    readonly string _path = AppPaths.File("screen-asks.json");
    readonly ScreenAskBook _book;
    public event Action? Changed;

    public ScreenAsks() { _book = JsonFile.Load<ScreenAskBook>(_path); }

    public IReadOnlyList<ScreenAsk> Items => _book.Items;
    public IEnumerable<ScreenAsk> Waiting => _book.Items.Where(a => a.Open).OrderBy(a => a.Created);

    public ScreenAsk? Find(string? prefix)
    {
        var p = (prefix ?? "").Trim().ToLowerInvariant();
        if (p.Length < 4) return null;
        var hits = _book.Items.Where(a => a.Id.StartsWith(p, StringComparison.Ordinal)).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    public ScreenAsk Add(string text, string window, string project, string by)
    {
        var a = new ScreenAsk { Text = TodoRules.Clip(text, 300), Window = TodoRules.Clip(window, 120), Project = project, AddedBy = by };
        _book.Items.Add(a);
        Save();
        return a;
    }

    public void MarkClicked(ScreenAsk a, string by) { a.Clicked = DateTime.Now; a.ClickedBy = by; Save(); }
    public void Cancel(ScreenAsk a) { a.Cancelled = DateTime.Now; Save(); }

    void Save()
    {
        // keep the open ones and the last 50 finished ones
        var keep = _book.Items.Where(x => x.Open).Concat(_book.Items.Where(x => !x.Open).OrderByDescending(x => x.Clicked ?? x.Cancelled).Take(50)).ToList();
        _book.Items = keep.OrderBy(x => x.Created).ToList();
        try { JsonFile.Save(_path, _book); } catch (Exception ex) { Log.Write("screen asks save failed: " + ex.Message); }
        Changed?.Invoke();
    }
}
