using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// What a module is: its id (also its hb command and its page's key), name, description, the services it brings and
/// its sidebar page. Private = the owner's own, never shared or put in a public build.
/// </summary>
public sealed record ModuleInfo(string Id, string Name, string Description, string[] Services, string? Page, string PageTitle = "", bool Private = false)
{
    /// <summary>Its sidebar icon: one Segoe MDL2 Assets character.</summary>
    public string Glyph { get; init; } = "";
    /// <summary>Its hb commands for hb help, one per line (e.g. "hb of status   what the download is doing"). Blank = none.</summary>
    public string Commands { get; init; } = "";
}

/// <summary>
/// A HashBoard module: a .dll in its own folder under HashBoard's modules folder (app\modules\&lt;id&gt;\), holding one
/// public class with a public parameterless constructor that implements this. HashBoard loads it at start, before
/// anything else. A module may use everything public in HashBoard and HashBoard.Core (App.Host, Ui, Log, JsonFile,
/// AppPaths, the Theme's styles...). It runs with HashBoard's own rights, so only the owner's own modules go there.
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

/// <summary>Optional: the services a module brings. Adding the module sets up any of them that aren't there yet (stopped).</summary>
public interface IModuleServices
{
    IEnumerable<ServiceDef> DefaultServices();
}

/// <summary>Optional: signs that a module's work is going on, for the busy guard (asked once a minute, while the module is added).</summary>
public interface IModuleBusySigns
{
    IEnumerable<BusySignal> BusySigns(DateTime now);
}

/// <summary>Optional: a module's own checks, run in HashBoard's screen check (HashBoard.exe --data X --snap Y --modules Z).</summary>
public interface IModuleScreenCheck
{
    void ScreenCheck(ModuleCheck check);
}

/// <summary>What a module's screen check can use.</summary>
public sealed class ModuleCheck
{
    public required MainWindow Window { get; init; }
    /// <summary>Records one PASS/FAIL line in ui-check.txt.</summary>
    public required Action<string, bool> Check { get; init; }
    /// <summary>Lets the window run until the task finishes (use Task.Delay to wait).</summary>
    public required Action<Task> Pump { get; init; }
    /// <summary>Saves a picture of the window under that name.</summary>
    public required Action<string> Shot { get; init; }
    /// <summary>Runs an hb command as an agent would; returns its exit code and text.</summary>
    public required Func<string[], (int Code, string Text)> Hb { get; init; }
}

/// <summary>
/// Finds and loads the module .dlls. A new build of a module is dropped in as app\modules\&lt;id&gt;.pending\ (its
/// files are locked while HashBoard runs); the next start swaps it in before anything is loaded.
/// </summary>
public static class ModuleLoader
{
    static readonly Regex IdRule = new("^[a-z][a-z0-9-]{0,29}$");
    static readonly string[] Reserved = { "home", "foryou", "projects", "services", "jiggler", "scheduler", "keys", "notes", "settings", "media" };
    static readonly List<IHashBoardModule> _loaded = new();
    static readonly List<string> _folders = new();
    static bool _hooked;

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "modules");
    public static IReadOnlyList<IHashBoardModule> Loaded => _loaded;
    /// <summary>Why a module didn't load, in words (shown on Settings > Modules).</summary>
    public static List<string> Problems { get; } = new();

    public static IHashBoardModule? Find(string id) => _loaded.FirstOrDefault(m => m.Info.Id == id);

    /// <summary>Loads every module in the modules folder (and in extra, a test build's folder), once, at start.</summary>
    public static void LoadAll(string? extra = null)
    {
        ApplyPending(Folder);
        if (!_hooked) { AssemblyLoadContext.Default.Resolving += Resolve; _hooked = true; }
        foreach (var root in new[] { Folder, extra })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            // A folder with .dlls in it is one module; otherwise each subfolder is one.
            var dirs = Directory.GetFiles(root, "*.dll").Length > 0 ? new[] { root }
                : Directory.GetDirectories(root).Where(d => !Path.GetFileName(d).Contains('.')).ToArray();
            foreach (var dir in dirs) LoadFolder(Path.GetFullPath(dir));
        }
        if (_loaded.Count > 0) Log.Write("modules loaded: " + string.Join(", ", _loaded.Select(m => m.Info.Id)));
    }

    /// <summary>A module made inside HashBoard itself (the screen check's sample module).</summary>
    public static string? Add(IHashBoardModule m)
    {
        var why = Accept(m);
        if (why == null) _loaded.Add(m);
        return why;
    }

    static string? Accept(IHashBoardModule m)
    {
        var info = m.Info;
        if (!IdRule.IsMatch(info.Id)) return $"\"{info.Id}\" isn't a usable module id (small letters, digits and -, up to 30).";
        if (Reserved.Contains(info.Id)) return $"\"{info.Id}\" is one of HashBoard's own names.";
        if (Find(info.Id) != null) return $"Two modules are called \"{info.Id}\"; only the first was loaded.";
        if (info.Page != null && info.Page != info.Id) return $"{info.Name}: its page must be called \"{info.Id}\", like the module.";
        return null;
    }

    static void LoadFolder(string dir)
    {
        foreach (var dll in Directory.GetFiles(dir, "*.dll"))
        {
            string name;
            try { name = AssemblyName.GetAssemblyName(dll).Name ?? ""; }
            catch (Exception) { continue; }        // not a .NET assembly (a native helper): nothing to look at
            if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == name)) continue;   // HashBoard's own, or already in
            Assembly asm;
            try { asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll); }
            catch (Exception ex) { Problems.Add($"{Path.GetFileName(dll)} couldn't be loaded: {ex.Message}"); continue; }
            if (!_folders.Contains(dir)) _folders.Add(dir);
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                if (asm.GetReferencedAssemblies().Any(r => r.Name == "HashBoard"))
                    Problems.Add($"{Path.GetFileName(dll)} was built for a different HashBoard: rebuild it. ({ex.LoaderExceptions.FirstOrDefault(e => e != null)?.Message})");
                continue;
            }
            foreach (var t in types.Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true } && typeof(IHashBoardModule).IsAssignableFrom(t)))
            {
                try
                {
                    var m = (IHashBoardModule)Activator.CreateInstance(t)!;
                    if (Accept(m) is string why) { Problems.Add(why); continue; }
                    _loaded.Add(m);
                    Log.Write($"modules: loaded {m.Info.Name} ({m.Info.Id}) from {dir}");
                }
                catch (Exception ex)
                {
                    Problems.Add($"{t.Name} in {Path.GetFileName(dll)} didn't start: {(ex is TargetInvocationException { InnerException: { } inner } ? inner.Message : ex.Message)}");
                }
            }
        }
    }

    /// <summary>A module's own helper .dlls are looked for in the folders modules were loaded from.</summary>
    static Assembly? Resolve(AssemblyLoadContext ctx, AssemblyName name)
    {
        foreach (var dir in _folders)
        {
            var path = Path.Combine(dir, name.Name + ".dll");
            if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
        }
        return null;
    }

    /// <summary>Swaps in modules\&lt;id&gt;.pending\ (a new build dropped there while HashBoard ran).</summary>
    public static void ApplyPending(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var pending in Directory.GetDirectories(root, "*.pending"))
        {
            var target = pending[..^".pending".Length];
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                Directory.Move(pending, target);
                Log.Write($"modules: installed the new build of {Path.GetFileName(target)}");
            }
            catch (Exception ex) { Problems.Add($"The new build of {Path.GetFileName(target)} couldn't be put in place: {ex.Message}"); }
        }
    }
}

public sealed class ModuleService
{
    readonly AppHost _host;

    public ModuleService(AppHost host) => _host = host;

    /// <summary>The modules this copy of HashBoard has loaded.</summary>
    public static IReadOnlyList<ModuleInfo> Catalog => ModuleLoader.Loaded.Select(m => m.Info).ToList();

    public event Action? Changed;

    public static ModuleInfo? Find(string id) => ModuleLoader.Find(id)?.Info;
    public bool IsAdded(string id) => Find(id) != null && _host.Settings.Modules.Contains(id);
    public List<ServiceRuntime> ServicesOf(string id) => _host.Services.Items.Where(i => i.Def.Module == id).ToList();

    static string ParkedPath(string id) => AppPaths.File(Path.Combine("modules", id + "-services.json"));

    /// <summary>
    /// At start: a module whose services are already set up (from before modules existed) is added by itself and
    /// takes them over, without restarting anything. A module removed on purpose stays removed.
    /// </summary>
    public void Start()
    {
        var s = _host.Settings;
        bool changed = false;
        foreach (var m in Catalog)
        {
            if (s.ModulesRemoved.Contains(m.Id)) continue;
            var mine = _host.Services.Items.Where(i => i.Def.Module == m.Id || m.Services.Contains(i.Def.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var rt in mine.Where(rt => rt.Def.Module != m.Id))
            {
                rt.Def.Module = m.Id;
                _host.Services.Save(rt.Def);
                Log.Write($"modules: {rt.Def.Name} now belongs to the {m.Name} module");
            }
            if (!s.Modules.Contains(m.Id) && mine.Count > 0) { s.Modules.Add(m.Id); changed = true; Log.Write($"modules: {m.Name} added (its services were already here)"); }
        }
        // A module that isn't installed here stays in the settings but isn't shown; its services stay on the Services page.
        if (changed) _host.SaveSettings();
    }

    /// <summary>Adds a module: its put-away services come back (stopped). Null, or why not.</summary>
    public string? Add(string id)
    {
        var m = Find(id);
        if (m == null) return "That module isn't installed in HashBoard's modules folder.";
        var s = _host.Settings;
        if (!s.Modules.Contains(id)) s.Modules.Add(id);
        s.ModulesRemoved.Remove(id);
        var parked = File.Exists(ParkedPath(id)) ? JsonFile.Load<List<ServiceDef>>(ParkedPath(id)) : new();
        var problems = new List<string>();
        foreach (var def in parked)
        {
            if (_host.Services.Items.Any(i => i.Def.Id == def.Id || i.Def.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase))) continue;
            def.Module = id;
            if (_host.Services.Save(def) is string err) problems.Add($"{def.Name}: {err}");
        }
        if (problems.Count == 0 && File.Exists(ParkedPath(id))) { try { File.Delete(ParkedPath(id)); } catch (IOException) { } }
        // A fresh install: the module's own services are set up (stopped) when they aren't here yet.
        int made = 0;
        if (ModuleLoader.Find(id) is IModuleServices ms)
        {
            try
            {
                foreach (var def in ms.DefaultServices())
                {
                    if (_host.Services.Items.Any(i => i.Def.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    def.Module = id;
                    if (_host.Services.Save(def) is string err) problems.Add($"{def.Name}: {err}"); else made++;
                }
            }
            catch (Exception ex) { problems.Add($"its services couldn't be set up: {ex.Message}"); }
        }
        _host.SaveSettings();
        Log.Write($"modules: {m.Name} added" + (parked.Count > 0 ? $", {parked.Count} service(s) back" : "") + (made > 0 ? $", {made} service(s) set up" : ""));
        Changed?.Invoke();
        return problems.Count == 0 ? null : "Some services couldn't come back: " + string.Join("; ", problems);
    }

    /// <summary>
    /// Removes a module: its services are stopped (the caller asked the owner first) and put away with their settings,
    /// so adding the module again brings them back. Its own files are left alone.
    /// </summary>
    public async Task<string?> Remove(string id)
    {
        var m = Find(id);
        if (m == null) return "That module isn't installed in HashBoard's modules folder.";
        var mine = ServicesOf(id);
        var outside = _host.Services.Items.Where(i => i.Def.Module != id && i.Def.DependsOn.Any(d => mine.Any(x => x.Def.Name.Equals(d, StringComparison.OrdinalIgnoreCase)))).Select(i => i.Def.Name).ToList();
        if (outside.Count > 0) return $"{string.Join(", ", outside)} need{(outside.Count == 1 ? "s" : "")} this module's services. Remove that from their \"Start after\" first.";
        foreach (var rt in mine.Where(rt => ServiceRules.IsUp(rt.State) || rt.State == ServiceState.Stopping))
            await _host.Services.StopService(rt, $"the {m.Name} module was removed");
        Directory.CreateDirectory(Path.GetDirectoryName(ParkedPath(id))!);
        var parked = File.Exists(ParkedPath(id)) ? JsonFile.Load<List<ServiceDef>>(ParkedPath(id)) : new();
        parked.AddRange(mine.Select(rt => rt.Def).Where(d => parked.All(p => p.Id != d.Id)));
        JsonFile.Save(ParkedPath(id), parked);
        var problems = new List<string>();
        foreach (var rt in mine) if (_host.Services.Remove(rt) is string err) problems.Add($"{rt.Def.Name}: {err}");
        var s = _host.Settings;
        s.Modules.Remove(id);
        if (!s.ModulesRemoved.Contains(id)) s.ModulesRemoved.Add(id);
        _host.SaveSettings();
        Log.Write($"modules: {m.Name} removed, {mine.Count} service(s) put away");
        Changed?.Invoke();
        return problems.Count == 0 ? null : "Some services couldn't be put away: " + string.Join("; ", problems);
    }

    /// <summary>hb &lt;module id&gt; ...: the module answers. Null when no loaded module has that id.</summary>
    public ModuleReply? Command(IReadOnlyList<string> args, string caller)
    {
        if (args.Count == 0 || ModuleLoader.Find(args[0].ToLowerInvariant()) is not { } mod) return null;
        if (!IsAdded(mod.Info.Id)) return new(false, $"The {mod.Info.Name} module isn't added (Settings > Modules).");
        try { return mod.Command(args, caller); }
        catch (Exception ex)
        {
            Log.Write($"modules: {mod.Info.Id} command failed: {ex}");
            return new(false, $"The {mod.Info.Name} module hit an error: {ex.Message}");
        }
    }

    /// <summary>The loaded modules' hb commands, for hb help.</summary>
    public static string HelpText()
    {
        var lines = ModuleLoader.Loaded.Where(m => m.Info.Commands.Trim().Length > 0)
            .SelectMany(m => m.Info.Commands.Split('\n').Select(l => "  " + l.TrimEnd())).ToList();
        return lines.Count == 0 ? "" : "\nModules installed here:\n" + string.Join("\n", lines) + "\n";
    }
}
