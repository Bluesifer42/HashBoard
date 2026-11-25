using System.Windows;

namespace HashBoard.Kit;

// The setup engine: a guide checks one thing on this PC (read-only), says what it found in a row per check, offers a
// button for each fix it can do itself, walks the owner through what only he can do, and collects every change that
// needs admin rights into one Windows prompt. HashBoard shows any guide in the same window as its media setup.

public enum CheckState { Ok, Warn, Bad, Info }

/// <summary>One check's result, with what can be done about it.</summary>
public sealed class SetupCheck
{
    public SetupCheck(CheckState state, string title, string detail = "")
    {
        State = state;
        Title = title;
        Detail = detail;
    }

    public CheckState State { get; }
    public string Title { get; }
    public string Detail { get; }
    /// <summary>Buttons: fixes HashBoard can do itself, or opening something.</summary>
    public List<SetupAction> Actions { get; } = new();
    /// <summary>Numbered steps only the owner can do (signing in somewhere, a setting in another app).</summary>
    public List<string> Steps { get; } = new();
    /// <summary>Values with a Copy button beside them (program paths, addresses).</summary>
    public List<SetupCopy> Copies { get; } = new();

    public static SetupCheck Ok(string title, string detail = "") => new(CheckState.Ok, title, detail);
    public static SetupCheck Warn(string title, string detail = "") => new(CheckState.Warn, title, detail);
    public static SetupCheck Bad(string title, string detail = "") => new(CheckState.Bad, title, detail);
    public static SetupCheck Info(string title, string detail = "") => new(CheckState.Info, title, detail);

    /// <summary>A fix button. <paramref name="run"/> returns null when it worked, else why not; the checks then run again.</summary>
    public SetupCheck Do(string label, Func<SetupContext, Task<string?>> run, bool primary = false, string? confirm = null, int settleMs = 0)
    {
        Actions.Add(new SetupAction { Label = label, Run = run, Primary = primary, Confirm = confirm, SettleMs = settleMs });
        return this;
    }

    /// <summary>A button that opens a web page, a folder or a program (nothing to check again afterwards).</summary>
    public SetupCheck Open(string label, string target)
    {
        Actions.Add(new SetupAction { Label = label, Recheck = false, Run = _ => Task.FromResult(KitUi.Open(target)) });
        return this;
    }

    public SetupCheck Walk(params string[] steps) { Steps.AddRange(steps); return this; }
    public SetupCheck Copy(string label, string value) { Copies.Add(new SetupCopy(label, value)); return this; }
}

/// <summary>A button on a check.</summary>
public sealed class SetupAction
{
    public required string Label { get; init; }
    /// <summary>Returns null when it worked, else why not (shown under the checks).</summary>
    public required Func<SetupContext, Task<string?>> Run { get; init; }
    public bool Primary { get; init; }
    /// <summary>A yes/no question asked first.</summary>
    public string? Confirm { get; init; }
    /// <summary>How long to wait before checking again (e.g. a service starting up).</summary>
    public int SettleMs { get; init; }
    /// <summary>False when there is nothing to check again (it only opened something).</summary>
    public bool Recheck { get; init; } = true;
}

public sealed record SetupCopy(string Label, string Value);

/// <summary>A tick box above the admin list that changes what goes in it (e.g. "this is my home network: make it private").</summary>
public sealed class SetupOption
{
    public SetupOption(string key, string text, bool on)
    {
        Key = key;
        Text = text;
        On = on;
    }

    public string Key { get; }
    public string Text { get; }
    public bool On { get; set; }
}

/// <summary>What a fix button can use while it runs.</summary>
public sealed class SetupContext
{
    public required Window Owner { get; init; }
    /// <summary>A yes/no question over the setup window.</summary>
    public required Func<string, bool> Confirm { get; init; }
    /// <summary>Lets the owner pick a file: (title, filter like "Zip files (*.zip)|*.zip") → its path, or null.</summary>
    public required Func<string, string, string?> PickFile { get; init; }
}

/// <summary>
/// A setup guide. Keep whatever the checks found in the guide itself: <see cref="RefreshAsync"/> looks (never
/// changes anything), <see cref="Checks"/> describes what was found, as often as asked.
/// </summary>
public abstract class SetupGuide
{
    /// <summary>Its id (hb setup status &lt;id&gt;); a module's guide uses the module's id.</summary>
    public abstract string Id { get; }
    /// <summary>The window's heading, e.g. "Archivist setup".</summary>
    public abstract string Title { get; }
    /// <summary>A sentence or two under the heading: what this sets up and what it never does.</summary>
    public virtual string Intro => "";
    public virtual string AdminHeading => "NEEDS YOUR OK: ONE WINDOWS PROMPT";
    /// <summary>True when this guide ever needs admin rights (its window then always shows the Windows-prompt card).</summary>
    public virtual bool UsesAdmin => false;

    /// <summary>When the checks last ran (default = not yet).</summary>
    public DateTime CheckedAt { get; protected set; }

    /// <summary>Looks at this PC. Read-only. Runs off the UI thread only if the guide does so itself.</summary>
    public abstract Task RefreshAsync();
    /// <summary>The checks' results, from what the last <see cref="RefreshAsync"/> found.</summary>
    public abstract IReadOnlyList<SetupCheck> Checks();

    /// <summary>Tick boxes above the admin list. Return the same objects each time (their On is the owner's choice).</summary>
    public virtual IReadOnlyList<SetupOption> AdminOptions() => Array.Empty<SetupOption>();
    /// <summary>Changes that need admin rights, given the options as they are ticked now.</summary>
    public virtual IReadOnlyList<AdminChange> AdminChanges() => Array.Empty<AdminChange>();
    /// <summary>Called after the admin changes ran.</summary>
    public virtual void AdminRan(AdminResult result) { }

    /// <summary>An extra card below (e.g. addresses and a QR code for phones), built from the last checks, or null.</summary>
    public virtual string? ExtraHeading => null;
    public virtual FrameworkElement? ExtraContent() => null;

    /// <summary>Raised after each <see cref="RefreshAsync"/> by the window (pages showing a summary listen).</summary>
    public event Action<SetupGuide>? Refreshed;
    public void RaiseRefreshed() => Refreshed?.Invoke(this);

    /// <summary>Something here is wrong (a red row).</summary>
    public bool NeedsAttention => Checks().Any(c => c.State == CheckState.Bad);

    /// <summary>The checks as text, for hb setup status.</summary>
    public virtual string Describe()
    {
        var lines = Checks().Select(c => $"{c.State switch { CheckState.Ok => "ok  ", CheckState.Warn => "!!  ", CheckState.Bad => "NO  ", _ => "--  " }}{c.Title}"
            + (c.Detail.Length > 0 ? $"\n      {c.Detail}" : "")
            + string.Concat(c.Steps.Select((s, i) => $"\n      {i + 1}. {s}"))).ToList();
        var admin = AdminChanges();
        if (admin.Count > 0) lines.Add("\nNeeds the owner's OK in one Windows prompt:\n" + string.Join("\n", admin.Select(s => "  - " + s.What)));
        return string.Join("\n", lines);
    }
}
