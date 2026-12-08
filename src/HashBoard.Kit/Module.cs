using System.Windows;
using System.Windows.Controls;

namespace HashBoard.Kit;

/// <summary>
/// What a module is: its id (also its hb command and its page's key), name, description, the services it brings and
/// its sidebar page. Private = the owner's own, never put in a public module source.
/// </summary>
public sealed record ModuleInfo(string Id, string Name, string Description, string[] Services, string? Page, string PageTitle = "", bool Private = false)
{
    /// <summary>Its sidebar icon: one Segoe MDL2 Assets character.</summary>
    public string Glyph { get; init; } = "";
    /// <summary>Its hb commands for hb help, one per line (e.g. "hb of status   what the download is doing"). Blank = none.</summary>
    public string Commands { get; init; } = "";
}

/// <summary>
/// A HashBoard module: a .dll in its own folder under HashBoard's modules folder (app\modules\&lt;id&gt;\), built
/// against this kit only, holding one public class with a public parameterless constructor that implements this.
/// HashBoard loads it at start, before anything else. It runs with HashBoard's own rights, which is why modules only
/// come from sources the owner chose to trust.
/// </summary>
public interface IHashBoardModule
{
    ModuleInfo Info { get; }
    /// <summary>Its sidebar page, made once when the window opens (so it can carry on in the background), or null.</summary>
    UserControl? CreatePage();
    /// <summary>True while it is busy: a dot shows by its sidebar entry.</summary>
    bool Busy { get; }
    /// <summary>hb &lt;id&gt; ...: args[0] is the module's id. Caller says who asked, e.g. "agent in ScanGo (1b0fb5e5)".</summary>
    ModuleReply Command(IReadOnlyList<string> args, string caller);
}

public sealed record ModuleReply(bool Ok, string Text);

/// <summary>
/// Optional (kit 1.4): hb commands that have to wait for something (a file to finish, a program to answer) before they
/// can reply. HashBoard awaits it on its UI thread without blocking the window, so the command may take seconds.
/// When a module has this, HashBoard calls it instead of <see cref="IHashBoardModule.Command"/> for every hb command.
/// </summary>
public interface IModuleCommandAsync
{
    Task<ModuleReply> CommandAsync(IReadOnlyList<string> args, string caller);
}

/// <summary>Optional, for a module's page: Refresh is called when it is shown, once a second while it is, and when HashBoard's data changes.</summary>
public interface IModulePage
{
    void Refresh();
}

/// <summary>Optional: the services a module brings. Adding the module sets up any of them that aren't there yet (stopped).</summary>
public interface IModuleServices
{
    IEnumerable<ServiceSpec> DefaultServices();
}

/// <summary>Optional: signs that a module's work is going on, for the busy guard (asked once a minute, while the module is added).</summary>
public interface IModuleBusySigns
{
    IEnumerable<ModuleBusySign> BusySigns(DateTime now);
}

/// <summary>A sign of work for the busy guard. NeedsScreen = the work runs on the desktop (a browser job), so the screen stays on.</summary>
public sealed record ModuleBusySign(string Reason, bool NeedsScreen);

/// <summary>Optional: what the module is doing, for Running now (the phone, Home, hb tasks). Asked every few seconds.</summary>
public interface IModuleTasks
{
    IEnumerable<ModuleTask> Tasks(DateTime now);
}

/// <summary>One thing being done. Fraction 0..1 or null; Running false = just finished (Failed says how).</summary>
public sealed record ModuleTask(string Source, string Name, double? Fraction, string Detail, bool Running, bool Failed = false);

/// <summary>Optional: the module's setup guides (shown like HashBoard's media setup: checks, fixes, one Windows prompt).</summary>
public interface IModuleSetup
{
    IEnumerable<SetupGuide> SetupGuides();
}

/// <summary>Optional: called once HashBoard has started (the kit is ready), on the UI thread.</summary>
public interface IModuleStart
{
    void Started();
}

/// <summary>Optional: a module's own checks, run in HashBoard's screen check (HashBoard.exe --data X --snap Y --modules Z).</summary>
public interface IModuleScreenCheck
{
    void ScreenCheck(ModuleCheck check);
}

/// <summary>What a module's screen check can use.</summary>
public sealed class ModuleCheck
{
    public required Window Window { get; init; }
    /// <summary>Records one PASS/FAIL line in ui-check.txt.</summary>
    public required Action<string, bool> Check { get; init; }
    /// <summary>Lets the window run until the task finishes (use Task.Delay to wait).</summary>
    public required Action<Task> Pump { get; init; }
    /// <summary>Saves a picture of the window under that name.</summary>
    public required Action<string> Shot { get; init; }
    /// <summary>Saves a picture of one element (e.g. a setup window's content) under that name.</summary>
    public required Action<FrameworkElement, string> ShotOf { get; init; }
    /// <summary>Runs an hb command as an agent would; returns its exit code and text.</summary>
    public required Func<string[], (int Code, string Text)> Hb { get; init; }
    /// <summary>Shows a page in the main window.</summary>
    public required Action<string> Navigate { get; init; }
    /// <summary>A page by its key (a module's page id).</summary>
    public required Func<string, UserControl?> Page { get; init; }
    /// <summary>Whether a module's page is in the sidebar now.</summary>
    public required Func<string, bool> NavShown { get; init; }
    /// <summary>Whether a module is added.</summary>
    public required Func<string, bool> IsAdded { get; init; }
    /// <summary>Adds a module (its services, its page in the sidebar; IModuleStart.Started runs). Null, or why not.</summary>
    public required Func<string, string?> AddModule { get; init; }
    /// <summary>Runs HashBoard's start-up look at modules again (a module whose service is already set up is added by itself).</summary>
    public required Action ReloadModules { get; init; }
    /// <summary>Opens a setup guide's window off-screen, already showing <paramref name="guide"/>'s current checks (its buttons do nothing).</summary>
    public required Func<SetupGuide, Window> OpenSetupPretend { get; init; }
}

/// <summary>
/// module.json, beside a module's .dll: who made it and which kit it needs. HashBoard won't load a module whose kit
/// it doesn't have, and the module store uses the same file.
/// </summary>
public sealed class ModuleManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>The kit it was built against, "major.minor".</summary>
    public string Kit { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Its icon: one Segoe MDL2 Assets character.</summary>
    public string Glyph { get; set; } = "";
    /// <summary>The owner's own: never in a public source.</summary>
    public bool Private { get; set; }
    /// <summary>What it adds, in words for the store: "a sidebar page", "hb archivist ...", "the archivist service".</summary>
    public List<string> Adds { get; set; } = new();
    /// <summary>What changed in this version (newest first, a line each).</summary>
    public List<string> Changes { get; set; } = new();
    /// <summary>The .dll HashBoard loads (blank = every .dll in the folder).</summary>
    public string Entry { get; set; } = "";

    public const string FileName = "module.json";
}
