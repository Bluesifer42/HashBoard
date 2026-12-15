using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HashBoard.Kit;

/// <summary>
/// The kit's version. The major number changes only when something is taken away or changed (modules must then be
/// rebuilt); the minor number goes up when something is added, which never breaks a module built on an older minor.
/// </summary>
public static class KitVersion
{
    public const int Major = 1;
    public const int Minor = 5;      // 1.1: Board.Host.Vpn; 1.2: Vpn.Done; 1.3: KitUi.OpenButtons / OpenWeb / ChromePath; 1.4: Board.Host.Jiggler, IModuleCommandAsync; 1.5: Board.Host.Ai
    public static string Text => $"{Major}.{Minor}";

    /// <summary>Whether a module that needs kit <paramref name="needed"/> ("1.0") runs on this kit.</summary>
    public static bool Supports(string? needed) => Supports(needed, Major, Minor);

    public static bool Supports(string? needed, int major, int minor)
    {
        if (!TryParse(needed, out int m, out int n)) return false;
        return m == major && n <= minor;
    }

    public static bool TryParse(string? text, out int major, out int minor)
    {
        major = minor = 0;
        var parts = (text ?? "").Trim().Split('.');
        return parts.Length is 1 or 2 && int.TryParse(parts[0], out major) && (parts.Length == 1 || int.TryParse(parts[1], out minor)) && major > 0 && minor >= 0;
    }
}

/// <summary>Where a module reaches HashBoard (Board.Host). Set by HashBoard as it starts, before any module page or command runs.</summary>
public static class Board
{
    static IKitHost? _host;

    /// <summary>HashBoard itself. Use it from pages, commands and checks, not from a module's constructor.</summary>
    public static IKitHost Host => _host ?? throw new InvalidOperationException("HashBoard hasn't started the module kit yet.");
    public static bool Ready => _host != null;

    /// <summary>HashBoard calls this once, as it starts.</summary>
    public static void Attach(IKitHost host)
    {
        if (_host != null && !ReferenceEquals(_host, host)) throw new InvalidOperationException("The module kit is already attached.");
        _host = host;
    }
}

/// <summary>What a module may use of HashBoard.</summary>
/// <summary>What a module may use of HashBoard (through Board.Host).</summary>
public interface IKitHost
{
    /// <summary>HashBoard's version ("0.17.0").</summary>
    string AppVersion { get; }
    /// <summary>HashBoard's data folder (backups take its modules\ folder with them).</summary>
    string DataDir { get; }
    /// <summary>The module's own folder for its settings and state: &lt;data&gt;\modules\&lt;id&gt;\ (made when asked).</summary>
    string DataFolder(string moduleId);
    /// <summary>True while HashBoard runs its screen check, on throwaway data: real files, services and websites are left alone.</summary>
    bool ScreenCheck { get; }

    /// <summary>A line in hashboard.log. Never put secrets, titles of what people watch, or private paths in it.</summary>
    void Log(string text);
    /// <summary>A notification on Home and the phone (toast = also a Windows balloon).</summary>
    void Notify(string kind, string title, string body, bool toast = false);
    /// <summary>Something only the owner can do at the laptop, on his For you checklist. Why: presence, permission,
    /// verification or other. Steps = "1. ... 2. ...". Returns the item's id.</summary>
    string AddTodo(string text, string why, string steps = "", string? project = null, string addedBy = "module");
    /// <summary>Whether an open checklist item with exactly this text is there already (so a module doesn't add it twice).</summary>
    bool HasOpenTodo(string text);
    /// <summary>Tracks a key's dates on the Keys page (never the key itself).</summary>
    void TrackKey(string name, string provider, string usedIn, DateTime rotated, int everyDays, int warnDays = 14);

    /// <summary>HashBoard's services (the Services page).</summary>
    IKitServices Services { get; }
    /// <summary>What tools are doing now (Running now): HashBoard's own, services' and every module's.</summary>
    IReadOnlyList<ModuleTask> RunningNow(DateTime now);
    /// <summary>The same as text, one line each (hb tasks).</summary>
    string TasksText(IEnumerable<ModuleTask> tasks);

    /// <summary>Opens a setup guide's window on the PC (HashBoard's own, e.g. "media", or a module's).</summary>
    void OpenSetup(string guideId);
    /// <summary>Runs changes that need admin rights behind one Windows prompt. Nothing happens if the owner says no.</summary>
    Task<AdminResult> RunAdminAsync(string title, IReadOnlyList<AdminChange> changes);
    /// <summary>The exact script <see cref="RunAdminAsync"/> would run, for "Show the commands".</summary>
    string AdminScript(string title, IReadOnlyList<AdminChange> changes);

    /// <summary>Asks Jellyfin to look for new files now (needs the owner's Jellyfin key on the Media page). False when it couldn't.</summary>
    Task<bool> RescanMediaAsync();
    /// <summary>This PC's name on the tailnet (e.g. "my-pc.tail1234.ts.net"), or "" when Tailscale isn't on.</summary>
    string TailnetName { get; }

    /// <summary>Encrypts for this Windows account only (DPAPI): how a module keeps a key or password on disk.</summary>
    byte[] Protect(byte[] data);
    /// <summary>Null when it can't be read (made by another account or PC, or damaged).</summary>
    byte[]? Unprotect(byte[] data);

    /// <summary>Shows a page in the main window ("home", "services", a module's page id...).</summary>
    void ShowPage(string key);
    /// <summary>Asks the open pages to refresh (e.g. after a module changed something the sidebar shows).</summary>
    void Refresh();

    /// <summary>The VPN (kit 1.1): send only what needs it through its route; everything else stays off it.</summary>
    IKitVpn Vpn { get; }

    /// <summary>The jiggler (kit 1.4): whether it runs, whether night mode covers the screens, and switching night mode while it runs.</summary>
    IKitJiggler Jiggler { get; }

    /// <summary>Claude, through the Anthropic key of whoever runs this HashBoard (kit 1.5). A module asks; it never sees the key.</summary>
    IKitAi Ai { get; }
}

/// <summary>
/// Asking Claude something (kit 1.5). The person using HashBoard enters their own Anthropic key once, in HashBoard's
/// settings; every module that needs Claude goes through here instead of keeping a key of its own. HashBoard makes the
/// call, so the key is never handed to a module, and the person's chosen model, effort and monthly cap apply to all of
/// them. It is never answered with an exception: when Claude can't be used, <see cref="KitAiReply.Ok"/> is false and
/// <see cref="KitAiReply.Why"/> says why in words the person can read.
/// </summary>
public interface IKitAi
{
    /// <summary>Whether a call would be answered now, and how this month stands. Cheap: no call is made.</summary>
    KitAiStatus Status();
    /// <summary>One question. <paramref name="who"/> is your module's id (spending is counted per module); do not put
    /// private text in the log. <paramref name="maxTokens"/> 0 = the person's default.</summary>
    Task<KitAiReply> AskAsync(string who, string system, string prompt, int maxTokens = 0, CancellationToken ct = default);
}

/// <summary>How Claude stands for modules (a class, so later kits can add to it).</summary>
public sealed class KitAiStatus
{
    public bool Ready { get; init; }
    /// <summary>Why it can't be used right now, in words ("" when it can).</summary>
    public string Why { get; init; } = "";
    public string Model { get; init; } = "";
    /// <summary>When the key stops working at Anthropic, if the person said.</summary>
    public DateTime? KeyExpires { get; init; }
    public decimal SpentUsd { get; init; }
    public decimal CapUsd { get; init; }
    /// <summary>Whether the person has saved a key at all.</summary>
    public bool HasKey { get; init; }
    /// <summary>Whether the person has let HashBoard and its modules make calls (their switch on the settings page).</summary>
    public bool Enabled { get; init; }
    /// <summary>Whether Anthropic turned the saved key down last time it was used.</summary>
    public bool KeyRejected { get; init; }
}

/// <summary>An answer from Claude, or the reason there isn't one.</summary>
public sealed class KitAiReply
{
    public bool Ok { get; init; }
    public string Text { get; init; } = "";
    /// <summary>When not Ok: the reason, in words for the person.</summary>
    public string Why { get; init; } = "";
    /// <summary>When not Ok: true if trying again later may work (no key yet, the cap, a busy or unreachable Claude); false if
    /// this question itself failed (Claude declined it, or answered with something unreadable).</summary>
    public bool Later { get; init; }
    public string Model { get; init; } = "";
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
}

/// <summary>
/// The jiggler as a module may see it (kit 1.4). Night mode covers the screens with HashBoard's black overlay; a module
/// whose work needs a screen in view (a screen recording, a browser job) can switch it off for that work and back on
/// after, as agents do with hb jiggle mode. Starting and stopping the jiggler stay the owner's and the agents'.
/// </summary>
public interface IKitJiggler
{
    bool Running { get; }
    /// <summary>True while night mode is on (the jiggler running with the overlay).</summary>
    bool Night { get; }
    /// <summary>Screens night mode leaves uncovered (Windows device names, e.g. \\.\DISPLAY5), chosen on the Jiggler page.</summary>
    IReadOnlyList<string> NightSkipScreens { get; }
    /// <summary>Night mode on or off while the jiggler runs. Null, or why not (it isn't running).</summary>
    string? SetNight(bool on);
    /// <summary>What it is doing, in words (hb jiggle status).</summary>
    string Status();
}

/// <summary>
/// The VPN, as a module may use it (kit 1.1). Whatever needs the VPN goes through the route (a SOCKS5 proxy on this PC,
/// <see cref="Proxy"/>): it only ever leaves through the VPN, and is refused when the VPN can't come up. Automatic mode
/// switches the VPN on when something needs it and off again afterwards; the owner's settings are on the VPN page.
/// </summary>
public interface IKitVpn
{
    /// <summary>What to put in a program's proxy setting, e.g. "socks5h://127.0.0.1:9119". Add a user name to say who
    /// is using it on the VPN page ("socks5h://mymodule:x@127.0.0.1:9119").</summary>
    string Proxy { get; }
    /// <summary>How it is now.</summary>
    KitVpnStatus Status();
    /// <summary>Something needs the VPN: switch it on (automatic) and wait for it, up to <paramref name="wait"/>.
    /// (true, "") when it is up; else (false, why not, in words for the owner).</summary>
    Task<(bool Ok, string Why)> NeedAsync(string who, TimeSpan wait);
    /// <summary>(kit 1.2) That job has finished with the VPN: it goes off about 20 seconds later if nothing else needs
    /// it, instead of after the owner's linger time. Say it once the job (a download, say) is over.</summary>
    void Done(string who);
}

/// <summary>The VPN as it is now. A class (not a record), so later kits can add to it.</summary>
public sealed class KitVpnStatus
{
    /// <summary>windscribe, adapter (another VPN HashBoard only watches) or none.</summary>
    public string Provider { get; init; } = "";
    public bool On { get; init; }
    public bool Connecting { get; init; }
    /// <summary>Where it is connected (or where automatic mode will connect).</summary>
    public string Location { get; init; } = "";
    public bool Automatic { get; init; }
    /// <summary>This month's allowance left, when the plan has one (bytes).</summary>
    public long? DataLeft { get; init; }
    /// <summary>Why it can't be used right now, in words ("" when nothing is wrong).</summary>
    public string Problem { get; init; } = "";
}

/// <summary>HashBoard's services, as a module may see and use them.</summary>
public interface IKitServices
{
    IReadOnlyList<ServiceView> All { get; }
    ServiceView? Find(string name);
    /// <summary>Adds a service, or changes the one with that name. Null, or why not.</summary>
    string? Save(ServiceSpec spec);
    string? Start(string name);
    Task<string?> Stop(string name, string why);
    Task<string?> Restart(string name);
    /// <summary>The last lines of its log.</summary>
    string Logs(string name, int lines = 50);
}

/// <summary>A service as it is now.</summary>
public sealed record ServiceView(string Name, string Group, string Module, string Command, string WorkingDir, string Environment,
    string State, bool Up, bool AutoStart, string HealthUrl, string OpenUrl, string Caution);

/// <summary>A service a module brings or changes. Blank fields keep what is there when changing one.</summary>
public sealed class ServiceSpec
{
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Command { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    /// <summary>"A=1;B=2".</summary>
    public string Environment { get; set; } = "";
    public string HealthUrl { get; set; } = "";
    public string OpenUrl { get; set; } = "";
    /// <summary>A page on this PC where it says what it is doing (Running now).</summary>
    public string ProgressUrl { get; set; } = "";
    public bool AutoStart { get; set; }
    public int StopTimeoutSeconds { get; set; } = 10;
    /// <summary>What to check before stopping it (shown, and agents need --yes).</summary>
    public string Caution { get; set; } = "";
    /// <summary>The module it belongs to (set by HashBoard when the module adds it).</summary>
    public string Module { get; set; } = "";
}

/// <summary>One change that needs admin rights: a line for the owner, and the PowerShell that does it.</summary>
public sealed record AdminChange(string What, string Script);

/// <summary>How an admin run went: whether Windows ran it, its "OK ..." / "FAIL ..." lines, and a sentence.</summary>
public sealed record AdminResult(bool Ran, IReadOnlyList<string> Lines, string Message);

/// <summary>Small JSON files, written so a crash mid-save never leaves half a file (the same rules as HashBoard's own).</summary>
public static class KitJson
{
    /// <summary>Indented, enums as words, and names matched without caring about case (module.json is written in camelCase).</summary>
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    public static T Load<T>(string path) where T : new()
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (JsonException)
        {
            try { File.Copy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); } catch { }
        }
        catch (IOException) { }
        return new T();
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }
}
