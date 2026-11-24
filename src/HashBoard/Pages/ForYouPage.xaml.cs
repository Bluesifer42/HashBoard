using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HashBoard.Core;

namespace HashBoard.Pages;

public sealed record TodoRow(string Id, string Text, string Sub, bool Done, double Fade, string Steps, Visibility StepsShown, Visibility HelpShown);

/// <summary>The "For you" checklist: what only the owner can do at the laptop.</summary>
public partial class ForYouPage : UserControl, IPage
{
    // what a new item gets (the chips in the add box)
    TodoWhy _why = TodoWhy.Presence;
    string? _projectId;
    string _projectsSig = "";
    // what the list shows (the filter chips above it)
    const string AllProjects = "*";
    string _fProject = AllProjects;     // "*" = all, "" = no project, else a project id
    TodoWhy? _fWhy;                      // null = any reason
    string _filterSig = "";

    public ForYouPage()
    {
        InitializeComponent();
        Ui.FillChips(WhyPanel, Enum.GetValues<TodoWhy>().Select(w => (Cap(TodoRules.WhyText(w)), (object?)w)), _why, t => _why = (TodoWhy)t!);
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public void Refresh()
    {
        var host = App.Host;
        var now = DateTime.Now;
        // The project chips only change when projects do (rebuilding them every second would undo a click).
        var sig = string.Join("|", host.Projects.Items.Select(p => p.Id + p.Name));
        if (sig != _projectsSig)
        {
            _projectsSig = sig;
            _projectId ??= host.Projects.Focus?.Id;
            Ui.FillChips(ProjectPanel, new[] { ("No project", (object?)null) }.Concat(host.Projects.Items.Select(p => (p.Name, (object?)p.Id))),
                _projectId, id => _projectId = (string?)id);
        }

        var all = host.Projects.Todos;
        int open = all.Count(t => t.Done == null);
        var shown = all.Where(t => ShowDone.IsChecked == true || t.Done == null).ToList();

        // Filters: by project and by reason. Each chip's count follows the other filter.
        string Key(TodoItem t) => host.Projects.Get(t.ProjectId) != null ? t.ProjectId! : "";
        if (_fProject is not (AllProjects or "") && host.Projects.Get(_fProject) == null) _fProject = AllProjects;
        bool ProjOk(TodoItem t) => _fProject == AllProjects || Key(t) == _fProject;
        bool WhyOk(TodoItem t) => _fWhy == null || t.Why == _fWhy;
        var projCounts = shown.Where(WhyOk).GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        var projChips = new List<(string Label, object? Tag)> { ($"All projects ({shown.Count(WhyOk)})", AllProjects) };
        foreach (var p in host.Projects.Items.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            if (projCounts.TryGetValue(p.Id, out var n) || p.Id == _fProject) projChips.Add(($"{p.Name} ({n})", p.Id));
        if (projCounts.TryGetValue("", out var none) || _fProject == "") projChips.Add(($"No project ({none})", ""));
        var whyCounts = shown.Where(ProjOk).GroupBy(t => t.Why).ToDictionary(g => g.Key, g => g.Count());
        var whyChips = new List<(string Label, object? Tag)> { ($"Any reason ({shown.Count(ProjOk)})", null) };
        foreach (var w in Enum.GetValues<TodoWhy>())
            if (whyCounts.TryGetValue(w, out var n) || _fWhy == w) whyChips.Add(($"{Cap(TodoRules.WhyText(w))} ({n})", w));
        // rebuilt only when a label or the choice changes, and after the click has finished
        var fsig = string.Join("|", projChips.Select(c => c.Label)) + "#" + string.Join("|", whyChips.Select(c => c.Label)) + "#" + _fProject + "#" + _fWhy;
        if (fsig != _filterSig)
        {
            _filterSig = fsig;
            Ui.FillChips(FilterProjects, projChips, _fProject, t => { _fProject = (string)t!; Dispatcher.InvokeAsync(Refresh); });
            Ui.FillChips(FilterWhy, whyChips, _fWhy, t => { _fWhy = (TodoWhy?)t; Dispatcher.InvokeAsync(Refresh); });
        }
        FilterProjects.Visibility = FilterWhy.Visibility = shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool filtered = _fProject != AllProjects || _fWhy != null;

        var rows = TodoRules.Ordered(shown.Where(t => ProjOk(t) && WhyOk(t))).Select(t =>
        {
            var p = host.Projects.Get(t.ProjectId);
            var parts = new List<string> { TodoRules.WhyText(t.Why) };
            if (p != null) parts.Add(p.Name);
            parts.Add(t.AddedBy == "you" ? "added by you" : "added by an " + t.AddedBy);
            parts.Add(TimeText.Relative(t.Created, now));
            if (t.Done is DateTime d) parts.Add($"done {TimeText.Relative(d, now)}{(t.DoneBy is "" or "you" ? "" : " by an " + t.DoneBy)}");
            var steps = TodoRules.Steps(t.WhyNote);
            string stepText = steps.Count == 1 ? steps[0] : string.Join("\n", steps.Select((s, i) => $"{i + 1}.  {s}"));
            return new TodoRow(t.Id, t.Text, string.Join("  ·  ", parts), t.Done != null, t.Done != null ? 0.55 : 1,
                stepText, steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed, t.Done == null ? Visibility.Visible : Visibility.Collapsed);
        }).ToList();
        Ui.SetRows(List, rows);
        CountText.Text = (open == 0 ? "NOTHING OPEN" : $"{open} OPEN") + (filtered ? $"  ·  SHOWING {rows.Count}" : "");
        Empty.Text = filtered && shown.Count > 0 ? "Nothing matches these filters." : "Nothing is waiting for you.";
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Asks the HashBoard agent (the Claude session that listens for HashBoard) to walk you through an item. Its steps
    /// appear in its chat and are saved on the item. Returns what to tell you.
    /// </summary>
    public static string AskHelp(TodoItem t)
    {
        var agent = App.Host.Agent;
        agent.Queue(AgentVerb.Help, t.Id[..8], t.Text, "you");
        return agent.Reachable
            ? "Asked the HashBoard agent to walk you through it. The steps will appear in its chat in the Claude app and on this item."
            : "Queued, but the HashBoard agent isn't listening right now. Open its chat in the Claude app and it will pick this up.";
    }

    /// <summary>
    /// The whole item as plain text for the clipboard: what to do, then why, project, who added it and when (as dates,
    /// not "2 h ago"), then its steps.
    /// </summary>
    public static string CopyText(TodoItem t, string? projectName)
    {
        const string When = "d MMM yyyy, HH:mm";
        var parts = new List<string> { Cap(TodoRules.WhyText(t.Why)) };
        if (projectName != null) parts.Add(projectName);
        parts.Add((t.AddedBy == "you" ? "added by you" : "added by an " + t.AddedBy) + " " + t.Created.ToString(When));
        if (t.Done is DateTime d) parts.Add($"done {d.ToString(When)}{(t.DoneBy is "" or "you" ? "" : " by an " + t.DoneBy)}");
        var text = t.Text + "\n" + string.Join("  ·  ", parts);
        var steps = TodoRules.Steps(t.WhyNote);
        if (steps.Count > 0) text += "\n\n" + (steps.Count == 1 ? steps[0] : string.Join("\n", steps.Select((s, i) => $"{i + 1}. {s}")));
        return text.Replace("\n", Environment.NewLine);
    }

    const string CopyGlyph = "", CopiedGlyph = "";

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } t) return;
        bool ok = Ui.Copy(CopyText(t, App.Host.Projects.Get(t.ProjectId)?.Name));
        if (!ok) { HelpStatus.Text = "The clipboard was busy. Try again."; HelpStatus.Visibility = Visibility.Visible; return; }
        if (sender is not Button b) return;
        b.Content = CopiedGlyph;                    // a tick for a moment, where you clicked
        var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        back.Tick += (_, _) => { back.Stop(); b.Content = CopyGlyph; };
        back.Start();
    }

    void Help_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } t) return;
        HelpStatus.Text = AskHelp(t);
        HelpStatus.Visibility = Visibility.Visible;
    }

    void Add()
    {
        var text = AddBox.Text.Trim();
        if (text.Length == 0) { AddError.Text = "Type what you need to do first."; AddError.Visibility = Visibility.Visible; return; }
        AddError.Visibility = Visibility.Collapsed;
        App.Host.Projects.AddTodo(text, _why, "", _projectId, "you");
        AddBox.Text = "";
        Refresh();
    }

    void Add_Click(object sender, RoutedEventArgs e) => Add();
    void AddBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { Add(); e.Handled = true; } }

    /// <summary>Opens or closes the add section (closed by default, so the list comes first).</summary>
    public void ShowAdd(bool open)
    {
        AddCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AddToggle.Content = open ? "−  Hide" : "+  Add an item";
        if (open) AddBox.Focus();
    }

    void AddToggle_Click(object sender, RoutedEventArgs e) => ShowAdd(AddCard.Visibility != Visibility.Visible);
    void AddBox_Changed(object sender, TextChangedEventArgs e) => AddHint.Visibility = AddBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    void ShowDone_Click(object sender, RoutedEventArgs e) => Refresh();

    TodoItem? ItemOf(object sender) =>
        sender is FrameworkElement { DataContext: TodoRow row } ? App.Host.Projects.Todos.FirstOrDefault(t => t.Id == row.Id) : null;

    void Done_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } t) return;
        App.Host.Projects.SetDone(t, t.Done == null, "you");
        Refresh();
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } t) return;
        if (t.Done == null && !Ui.Confirm($"Remove \"{t.Text}\" from the list without doing it?\n\nIt is kept in the todos\\trash folder.")) return;
        App.Host.Projects.DeleteTodo(t);
        Refresh();
    }
}
