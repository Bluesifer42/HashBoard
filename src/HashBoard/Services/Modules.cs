using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using HashBoard.Core;

namespace HashBoard.Services;

// Modules are separate builds against the module kit (HashBoard.Kit): the contract (IHashBoardModule and friends)
// lives there, so a HashBoard update doesn't mean rebuilding every module. This file finds and loads them, and adds
// or removes them (their services and page). Installing, updating and removing their files is the module store's job.

/// <summary>
/// Finds and loads the module .dlls. A new build of a module is dropped in as app\modules\&lt;id&gt;.pending\ (its
/// files are locked while HashBoard runs); the next start swaps it in before anything is loaded. A module taken away
/// leaves app\modules\&lt;id&gt;.remove, and the next start deletes its files.
/// </summary>
public static class ModuleLoader
{
    static readonly Regex IdRule = new("^[a-z][a-z0-9-]{0,29}$");
    static readonly string[] Reserved = { "home", "foryou", "projects", "services", "jiggler", "scheduler", "keys", "notes", "settings", "media", "vpn", "modules", "setup" };
    static readonly List<IHashBoardModule> _loaded = new();
    static readonly List<string> _folders = new();
    static readonly Dictionary<string, (string Folder, ModuleManifest? Manifest)> _from = new();
    static bool _hooked;

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "modules");
    public static IReadOnlyList<IHashBoardModule> Loaded => _loaded;
    /// <summary>Why a module didn't load, in words (shown on the Modules page).</summary>
    public static List<string> Problems { get; } = new();

    public static IHashBoardModule? Find(string id) => _loaded.FirstOrDefault(m => m.Info.Id == id);
    /// <summary>The module.json a loaded module came with (null for a build without one, e.g. a test build).</summary>
    public static ModuleManifest? ManifestOf(string id) => _from.TryGetValue(id, out var f) ? f.Manifest : null;
    public static string? FolderOf(string id) => _from.TryGetValue(id, out var f) ? f.Folder : null;

    public static bool ValidId(string id) => IdRule.IsMatch(id) && !Reserved.Contains(id);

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

    /// <summary>Reads module.json in a module's folder, or null when there isn't one (or it can't be read).</summary>
    public static ModuleManifest? ReadManifest(string dir)
    {
        var path = Path.Combine(dir, ModuleManifest.FileName);
        if (!File.Exists(path)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<ModuleManifest>(File.ReadAllText(path), KitJson.Options); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException) { Problems.Add($"{Path.GetFileName(dir)}: its module.json couldn't be read: {ex.Message}"); return null; }
    }

    static void LoadFolder(string dir)
    {
        var manifest = ReadManifest(dir);
        if (manifest != null && !KitVersion.Supports(manifest.Kit))
        {
            Problems.Add($"{(manifest.Name.Length > 0 ? manifest.Name : Path.GetFileName(dir))} {manifest.Version} needs module kit {manifest.Kit}; this HashBoard has kit {KitVersion.Text}. "
                + (KitVersion.TryParse(manifest.Kit, out int maj, out _) && maj < KitVersion.Major ? "Get a newer build of the module." : "Update HashBoard."));
            return;
        }
        var dlls = manifest is { Entry.Length: > 0 } ? new[] { Path.Combine(dir, manifest.Entry) } : Directory.GetFiles(dir, "*.dll");
        foreach (var dll in dlls.Where(File.Exists))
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
                var refs = asm.GetReferencedAssemblies();
                if (refs.Any(r => r.Name == "HashBoard") && refs.All(r => r.Name != "HashBoard.Kit"))
                    Problems.Add($"{Path.GetFileName(dll)} was built against HashBoard itself, from before the module kit: rebuild it against HashBoard.Kit.");
                else if (refs.Any(r => r.Name is "HashBoard" or "HashBoard.Kit"))
                    Problems.Add($"{Path.GetFileName(dll)} was built for a different HashBoard: rebuild it. ({ex.LoaderExceptions.FirstOrDefault(e => e != null)?.Message})");
                continue;
            }
            foreach (var t in types.Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true } && typeof(IHashBoardModule).IsAssignableFrom(t)))
            {
                try
                {
                    var m = (IHashBoardModule)Activator.CreateInstance(t)!;
                    if (Accept(m) is string why) { Problems.Add(why); continue; }
                    if (manifest != null && manifest.Id.Length > 0 && manifest.Id != m.Info.Id)
                    {
                        Problems.Add($"{Path.GetFileName(dir)}: its module.json says \"{manifest.Id}\" but the module is \"{m.Info.Id}\"; it wasn't loaded.");
                        continue;
                    }
                    _loaded.Add(m);
                    _from[m.Info.Id] = (dir, manifest);
                    Log.Write($"modules: loaded {m.Info.Name} ({m.Info.Id}{(manifest != null ? " " + manifest.Version : "")}) from {dir}");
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

    /// <summary>
    /// Swaps in modules\&lt;id&gt;.pending\ (a new build dropped there while HashBoard ran), and deletes the files of a
    /// module marked with &lt;id&gt;.remove.
    /// </summary>
    public static void ApplyPending(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var marker in Directory.GetFiles(root, "*.remove"))
        {
            var target = marker[..^".remove".Length];
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                File.Delete(marker);
                Log.Write($"modules: took away the files of {Path.GetFileName(target)}");
            }
            catch (Exception ex) { Problems.Add($"The files of {Path.GetFileName(target)} couldn't be taken away: {ex.Message}"); }
        }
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
    IEnumerable<IHashBoardModule> AddedModules => ModuleLoader.Loaded.Where(m => IsAdded(m.Info.Id));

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

    readonly HashSet<string> _started = new();
    bool _hostStarted;

    /// <summary>Tells the added modules HashBoard has started (the kit is ready). A module added later is told when it is added.</summary>
    public void Started()
    {
        _hostStarted = true;
        foreach (var m in AddedModules) StartOne(m);
    }

    void StartOne(IHashBoardModule m)
    {
        if (m is not IModuleStart ms || !_started.Add(m.Info.Id)) return;
        try { ms.Started(); }
        catch (Exception ex) { Log.Write($"modules: {m.Info.Id} start failed: {ex}"); }
    }

    /// <summary>What the added modules are doing now (Running now).</summary>
    public IEnumerable<TaskInfo> Tasks(DateTime now)
    {
        var list = new List<TaskInfo>();
        foreach (var m in AddedModules)
        {
            if (m is not IModuleTasks mt) continue;
            try { list.AddRange(mt.Tasks(now).Select(t => new TaskInfo(t.Source, t.Name, t.Fraction, t.Detail, t.Running, t.Failed))); }
            catch (Exception ex) { Log.Write($"modules: {m.Info.Id} tasks failed: {ex.Message}"); }
        }
        return list;
    }

    readonly Dictionary<string, List<SetupGuide>> _guides = new();

    /// <summary>The added modules' setup guides (asked for once per module, then kept: a guide holds what it last found).</summary>
    public IEnumerable<SetupGuide> Guides()
    {
        var list = new List<SetupGuide>();
        foreach (var m in AddedModules)
        {
            if (m is not IModuleSetup ms) continue;
            if (!_guides.TryGetValue(m.Info.Id, out var mine))
            {
                try { mine = ms.SetupGuides().ToList(); }
                catch (Exception ex) { Log.Write($"modules: {m.Info.Id} setup guides failed: {ex.Message}"); mine = new(); }
                _guides[m.Info.Id] = mine;
            }
            list.AddRange(mine);
        }
        return list;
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
                foreach (var spec in ms.DefaultServices())
                {
                    if (_host.Services.Items.Any(i => i.Def.Name.Equals(spec.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    var def = KitHost.ToDef(spec, null);
                    def.Module = id;
                    if (_host.Services.Save(def) is string err) problems.Add($"{def.Name}: {err}"); else made++;
                }
            }
            catch (Exception ex) { problems.Add($"its services couldn't be set up: {ex.Message}"); }
        }
        _host.SaveSettings();
        if (_hostStarted && ModuleLoader.Find(id) is { } loaded) StartOne(loaded);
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
        if (!IsAdded(mod.Info.Id)) return new(false, $"The {mod.Info.Name} module isn't added (the Modules page).");
        try { return mod.Command(args, caller); }
        catch (Exception ex)
        {
            Log.Write($"modules: {mod.Info.Id} command failed: {ex}");
            return new(false, $"The {mod.Info.Name} module hit an error: {ex.Message}");
        }
    }

    /// <summary>Whether a loaded module with that id answers hb commands asynchronously (kit 1.4).</summary>
    public static bool CommandIsAsync(IReadOnlyList<string> args) =>
        args.Count > 0 && ModuleLoader.Find(args[0].ToLowerInvariant()) is IModuleCommandAsync;

    /// <summary>The same as <see cref="Command"/>, for a module that waits before it replies (awaited on the UI thread, never blocking it).</summary>
    public async Task<ModuleReply?> CommandAsync(IReadOnlyList<string> args, string caller)
    {
        if (args.Count == 0 || ModuleLoader.Find(args[0].ToLowerInvariant()) is not { } mod) return null;
        if (!IsAdded(mod.Info.Id)) return new(false, $"The {mod.Info.Name} module isn't added (the Modules page).");
        if (mod is not IModuleCommandAsync ma) return Command(args, caller);
        try { return await ma.CommandAsync(args, caller); }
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
