using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HashBoard.Core;

/// <summary>Where HashBoard keeps its data, and the names its one running copy is found by.</summary>
public static class AppPaths
{
    /// <summary>The fixed default data folder. The small file inside it names a data folder the owner has moved.</summary>
    public static string DefaultDir => Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HashBoard"));
    public static string LocationFile => Path.Combine(DefaultDir, "location.txt");

    public static string DataDir { get; private set; } = Resolve(null);

    /// <summary>True when a test run or HASHBOARD_DATA chose the folder. Such copies get their own pipe and lock.</summary>
    static bool _overridden;
    public static bool IsRealCopy => !_overridden;

    /// <summary>Pick the data folder (a test run passes its own so it never touches the real one).</summary>
    public static void Use(string? overrideDir, bool create = true)
    {
        _overridden = !string.IsNullOrWhiteSpace(overrideDir) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HASHBOARD_DATA"));
        DataDir = Resolve(overrideDir);
        if (create) Directory.CreateDirectory(DataDir);
    }

    static string Resolve(string? dir) =>
        ResolveDataDir(dir, Environment.GetEnvironmentVariable("HASHBOARD_DATA"), ReadLocation(), DefaultDir);

    /// <summary>Which data folder to use: an explicit one, then HASHBOARD_DATA, then the folder the owner moved it to, then the default.</summary>
    public static string ResolveDataDir(string? explicitDir, string? envDir, string? chosenDir, string defaultDir)
    {
        foreach (var candidate in new[] { explicitDir, envDir, chosenDir })
            if (!string.IsNullOrWhiteSpace(candidate)) return Path.GetFullPath(candidate.Trim());
        return Path.GetFullPath(defaultDir);
    }

    static string? ReadLocation()
    {
        try { return System.IO.File.Exists(LocationFile) ? System.IO.File.ReadAllText(LocationFile).Trim() : null; }
        catch (IOException) { return null; }
    }

    public static string File(string name) => Path.Combine(DataDir, name);

    /// <summary>
    /// Short stable id, so a test copy and the real app never share a pipe or lock. The real app keeps the id of its
    /// default folder even when its data lives elsewhere, so moving the data never cuts it off from running services.
    /// </summary>
    public static string InstanceKey =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((_overridden ? DataDir : DefaultDir).ToLowerInvariant())), 0, 6);

    public static string PipeName => "HashBoard-" + InstanceKey;
    public static string MutexName => @"Local\HashBoard-" + InstanceKey;
}

/// <summary>Small JSON files, written atomically so a crash mid-save never leaves half a file.</summary>
public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Load<T>(string path) where T : new()
    {
        try
        {
            if (System.IO.File.Exists(path))
                return JsonSerializer.Deserialize<T>(System.IO.File.ReadAllText(path), Options) ?? new T();
        }
        catch (JsonException)
        {
            // Keep the unreadable file beside the new one instead of silently overwriting it.
            try { System.IO.File.Copy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); } catch { }
        }
        return new T();
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        if (System.IO.File.Exists(path)) System.IO.File.Replace(tmp, path, null);
        else System.IO.File.Move(tmp, path);
    }
}

public sealed class JigglerPrefs
{
    public bool UntilMode { get; set; }
    public int Hours { get; set; } = 12;
    public int Minutes { get; set; }
    public string Until { get; set; } = "07:00";
    public int IntervalSeconds { get; set; } = 30;
    public bool Visible { get; set; }
    public bool AutoStop { get; set; } = true;
    public bool NightMode { get; set; }
    /// <summary>Screens night mode leaves alone (Windows device names), e.g. the one running a browser job.</summary>
    public List<string> NightSkipScreens { get; set; } = new();
    /// <summary>Keep the PC awake while work is going on (agents, downloads, browser jobs).</summary>
    public bool BusyGuard { get; set; } = true;
    /// <summary>Download folders the busy guard watches for changing files.</summary>
    public List<string> BusyWatchFolders { get; set; } = new();
}

/// <summary>
/// A jiggler run the owner started. It is kept so the run carries on if HashBoard is restarted (an update, or the
/// data being moved) before its end time. Stopping it, its end time, or quitting on purpose forgets it.
/// </summary>
public sealed class JigglerRun
{
    public DateTime StopAt { get; set; }
    public int IntervalSeconds { get; set; } = 30;
    public bool Visible { get; set; }
    public bool AutoStop { get; set; } = true;
    public bool NightMode { get; set; }
}

public sealed class Settings
{
    public bool CloseToTray { get; set; } = true;
    public bool StartMinimized { get; set; }
    /// <summary>Keep a HashBoard shortcut in this user's Start menu (put back at start while on).</summary>
    public bool StartMenu { get; set; } = true;
    /// <summary>Key reminders are held back until this hour, so nothing pings at midnight.</summary>
    public int KeyReminderHour { get; set; } = 9;
    public JigglerPrefs Jiggler { get; set; } = new();
    public BackupSettings Backup { get; set; } = new();
    public ProjectSettings Projects { get; set; } = new();
    public PhoneSettings Phone { get; set; } = new();
    public VoiceSettings Voice { get; set; } = new();
    public AgentSettings Agent { get; set; } = new();
    public JellyfinSettings Jellyfin { get; set; } = new();
    /// <summary>The VPN (VPN page): which one, where, and automatic on/off.</summary>
    public VpnSettings Vpn { get; set; } = new();
    /// <summary>Modules added (by id). A module's services and page are there only while it is added.</summary>
    public List<string> Modules { get; set; } = new();
    /// <summary>Modules the owner removed on purpose, so they are never added back by themselves.</summary>
    public List<string> ModulesRemoved { get; set; } = new();
    /// <summary>The module store: the sources the owner trusts, and installs waiting for the next start.</summary>
    public StoreSettings Store { get; set; } = new();

    /// <summary>The tools that can be hidden from the sidebar (Home and Settings are always shown).</summary>
    public static readonly string[] Tools = { "projects", "foryou", "services", "media", "vpn", "jiggler", "scheduler", "keys", "notes" };
    /// <summary>Tools the owner chose to hide. Hiding only hides the page; the tool keeps working.</summary>
    public List<string> HiddenTools { get; set; } = new();
    public bool Shows(string tool) => !HiddenTools.Contains(tool, StringComparer.OrdinalIgnoreCase);
}

public sealed class Note
{
    public DateTime At { get; set; }
    public string Kind { get; set; } = "app";     // schedule | key | jiggler | app
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
}
