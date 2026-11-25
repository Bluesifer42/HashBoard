using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// The module store, run from inside HashBoard: sources the owner trusts (each pinned to its signing key), the modules
/// they offer, installing, updating, rolling back and removing. A module's files are locked while HashBoard runs, so
/// every change lands at the next start (app\modules\&lt;id&gt;.pending or .remove), and HashBoard offers a restart
/// that brings it back exactly as it was. Agents can look, never install or remove.
/// </summary>
public sealed class ModuleStore
{
    readonly AppHost _host;
    readonly Dictionary<string, SourceIndex> _indexes = new();
    readonly HashSet<string> _pending = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(6) };
    static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = true }) { Timeout = TimeSpan.FromSeconds(30) };

    public ModuleStore(AppHost host)
    {
        _host = host;
        _timer.Tick += (_, _) => { if (Due(DateTime.Now)) _ = CheckAsync(announce: true); };
    }

    StoreSettings Cfg => _host.Settings.Store;
    public IReadOnlyList<StoreSource> Sources => Cfg.Sources;
    public event Action? Changed;

    /// <summary>Where installed modules live (the screen check uses a folder of its own).</summary>
    public string ModulesRoot { get; set; } = ModuleLoader.Folder;
    public static string StoreDir => AppPaths.File("module-store");
    static string PreviousDir(string id) => Path.Combine(StoreDir, "previous", id);
    static string CachePath(string sourceId) => Path.Combine(StoreDir, "cache", sourceId + ".json");

    /// <summary>Screen check: reads a source's files from here instead of the web or disk.</summary>
    public Func<string, string, Task<byte[]>>? FakeFetch { get; set; }
    /// <summary>Screen check: the restart button only records that it was pressed.</summary>
    public bool RestartPressed { get; private set; }

    public void Start()
    {
        AddOfficialIfNeeded();
        foreach (var s in Cfg.Sources) LoadCache(s);
        // Modules installed from the store are added once their files are in place (after the restart).
        if (Cfg.AddAtStart.Count > 0)
        {
            foreach (var id in Cfg.AddAtStart.ToList())
                if (ModuleLoader.Find(id) != null && !_host.Modules.IsAdded(id))
                {
                    var why = _host.Modules.Add(id);
                    _host.Notifier.Add("modules", $"Installed: {ModuleService.Find(id)?.Name ?? id}", why ?? "It's in the sidebar now.", toast: false);
                }
            Cfg.AddAtStart.Clear();
            _host.SaveSettings();
        }
        _timer.Start();
        if (Due(DateTime.Now)) _ = CheckAsync(announce: true);
    }

    bool Due(DateTime now) => Cfg.Sources.Count > 0 && (Cfg.LastCheck is not { } t || now - t > TimeSpan.FromHours(20));

    // ------------------------------------------------------------------ the official source

    /// <summary>app\official-source.json: the source HashBoard ships with (name, address, key). Without a key it isn't added.</summary>
    public static StoreSource? Official()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "official-source.json");
        if (!File.Exists(path)) return null;
        try
        {
            var s = System.Text.Json.JsonSerializer.Deserialize<StoreSource>(File.ReadAllText(path), ModuleSourceRules.Json);
            return s is { Key.Length: > 0, Location.Length: > 0 } ? s : null;
        }
        catch (Exception) { return null; }
    }

    void AddOfficialIfNeeded()
    {
        if (Cfg.OfficialAdded || App.ScreenCheck) return;
        if (Official() is not { } o) return;
        if (Cfg.Sources.All(s => s.Key != o.Key || s.Location != o.Location))
            Cfg.Sources.Insert(0, new StoreSource { Name = o.Name.Length > 0 ? o.Name : "HashBoard modules", Location = o.Location, Key = o.Key, Official = true });
        Cfg.OfficialAdded = true;
        _host.SaveSettings();
    }

    // ------------------------------------------------------------------ reading sources

    static bool IsWeb(string location) => location.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || location.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    async Task<byte[]> Fetch(string location, string relative, long max)
    {
        if (FakeFetch != null) return await FakeFetch(location, relative);
        if (IsWeb(location))
        {
            if (location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !TaskFeed.IsLocal(location))
                throw new IOException("Web sources must use https://.");
            var url = location.TrimEnd('/') + "/" + relative;
            using var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!res.IsSuccessStatusCode) throw new IOException($"{url} answered {(int)res.StatusCode}.");
            if (res.Content.Headers.ContentLength > max) throw new IOException($"{relative} is bigger than it should be.");
            await using var s = await res.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = await s.ReadAsync(buf)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > max) throw new IOException($"{relative} is bigger than it should be.");
            }
            return ms.ToArray();
        }
        var root = Path.GetFullPath(location);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{relative} points outside the source's folder.");
        if (new FileInfo(path).Length > max) throw new IOException($"{relative} is bigger than it should be.");
        return await File.ReadAllBytesAsync(path);
    }

    /// <summary>Reads a source's index and checks its signature: against the pinned key, or (adding it) against the key it names.</summary>
    public async Task<(SourceIndex? Index, string? Error)> ReadAsync(string location, string? pinnedKey)
    {
        try
        {
            var bytes = await Fetch(location, ModuleSourceRules.IndexName, 4 * 1024 * 1024);
            var sig = Encoding.UTF8.GetString(await Fetch(location, ModuleSourceRules.SignatureName, 64 * 1024));
            var idx = ModuleSourceRules.Parse(bytes);
            if (pinnedKey != null && idx.Key != pinnedKey)
                return (null, "It now names a different key from the one you trusted, so it wasn't believed. If its owner really changed it, remove the source and add it again.");
            if (!ModuleSourceRules.Verify(bytes, sig, pinnedKey ?? idx.Key))
                return (null, "Its list isn't signed by its key, so it wasn't believed.");
            return (idx, null);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            return (null, ex is TaskCanceledException ? "It didn't answer in time." : ex.Message);
        }
    }

    /// <summary>Reads every source again. Announces new updates once each when asked to.</summary>
    public async Task<string> CheckAsync(bool announce)
    {
        int ok = 0;
        var errors = new List<string>();
        foreach (var s in Cfg.Sources.ToList())
        {
            var (idx, err) = await ReadAsync(s.Location, s.Key);
            s.LastRead = DateTime.Now;
            s.LastError = err ?? "";
            if (idx != null)
            {
                ok++;
                _indexes[s.Id] = idx;
                SaveCache(s, idx);
            }
            else errors.Add($"{s.Name}: {err}");
        }
        Cfg.LastCheck = DateTime.Now;
        var updates = Updates();
        if (announce)
        {
            var fresh = updates.Where(u => !Cfg.Announced.Contains($"{u.Module.Id}@{u.Module.Version}")).ToList();
            if (fresh.Count > 0)
            {
                Cfg.Announced.AddRange(fresh.Select(u => $"{u.Module.Id}@{u.Module.Version}"));
                _host.Notifier.Add("modules", fresh.Count == 1 ? $"Module update: {fresh[0].Module.Name} {fresh[0].Module.Version}" : $"{fresh.Count} module updates",
                    "On the Modules page, under Updates.", toast: false);
            }
        }
        _host.SaveSettings();
        Changed?.Invoke();
        return $"Read {ok} of {Cfg.Sources.Count} source{(Cfg.Sources.Count == 1 ? "" : "s")}; {updates.Count} update{(updates.Count == 1 ? "" : "s")}."
            + (errors.Count > 0 ? "\n" + string.Join("\n", errors) : "");
    }

    void SaveCache(StoreSource s, SourceIndex idx)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(CachePath(s.Id))!); File.WriteAllBytes(CachePath(s.Id), ModuleSourceRules.Serialize(idx)); }
        catch (IOException) { }
    }

    /// <summary>The last list read from a source (its signature was checked when it was read), so the store shows something offline.</summary>
    void LoadCache(StoreSource s)
    {
        try
        {
            if (!File.Exists(CachePath(s.Id))) return;
            var idx = ModuleSourceRules.Parse(File.ReadAllBytes(CachePath(s.Id)));
            if (idx.Key == s.Key) _indexes[s.Id] = idx;
        }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ what's offered

    public sealed record Offer(SourceModule Module, StoreSource Source);

    /// <summary>Every module the sources offer: the newest version of each, from whichever source has it.</summary>
    public List<Offer> Offers()
    {
        var all = new List<Offer>();
        foreach (var s in Cfg.Sources)
            if (_indexes.TryGetValue(s.Id, out var idx))
                all.AddRange(idx.Modules.Where(m => ModuleLoader.ValidId(m.Id)).Select(m => new Offer(m, s)));
        return all.GroupBy(o => o.Module.Id)
            .Select(g => g.OrderByDescending(o => o.Module.Version, Comparer<string>.Create(ModuleSourceRules.CompareVersions)).First())
            .OrderBy(o => o.Module.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Offer? FindOffer(string id) => Offers().FirstOrDefault(o => o.Module.Id == id);

    /// <summary>The version installed here ("" when installed without a module.json), or null when it isn't installed.</summary>
    public static string? InstalledVersion(string id) => ModuleLoader.Find(id) == null ? null : ModuleLoader.ManifestOf(id)?.Version ?? "";

    public List<Offer> Updates() => Offers().Where(o => InstalledVersion(o.Module.Id) is { Length: > 0 } v && ModuleSourceRules.CompareVersions(o.Module.Version, v) > 0).ToList();

    /// <summary>Modules installed, updated or removed since HashBoard started: they change at the next start.</summary>
    public IReadOnlyCollection<string> Pending => _pending;

    // ------------------------------------------------------------------ install, update, roll back, remove

    /// <summary>Downloads a module, checks it against the signed list, and puts it in place for the next start. Null, or why not.</summary>
    public async Task<string?> InstallAsync(Offer o)
    {
        var m = o.Module;
        if (!ModuleLoader.ValidId(m.Id)) return $"\"{m.Id}\" isn't a usable module id.";
        if (!KitVersion.Supports(m.Kit)) return $"{m.Name} {m.Version} needs module kit {m.Kit}; this HashBoard has kit {KitVersion.Text}. Update HashBoard first.";
        if (m.Size <= 0 || m.Size > ModuleSourceRules.MaxPackage) return "The source gives no sensible size for it.";
        byte[] bytes;
        try { bytes = await Fetch(o.Source.Location, m.File, m.Size); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException) { return "It couldn't be downloaded: " + ex.Message; }
        if (bytes.LongLength != m.Size || ModuleSourceRules.Sha256(bytes) != m.Sha256.ToLowerInvariant())
            return "What was downloaded isn't what the source's signed list describes, so it wasn't installed.";

        var temp = Path.Combine(StoreDir, "incoming", m.Id + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
            {
                if (ModuleSourceRules.CheckPackage(zip, m.Id, m.Version) is string bad) return bad;
                Directory.CreateDirectory(temp);
                zip.ExtractToDirectory(temp);
            }
            Directory.CreateDirectory(ModulesRoot);
            var current = Path.Combine(ModulesRoot, m.Id);
            var pending = current + ".pending";
            // Keep the copy that's there now, for Roll back.
            if (Directory.Exists(current) && File.Exists(Path.Combine(current, ModuleManifest.FileName)))
            {
                if (Directory.Exists(PreviousDir(m.Id))) Directory.Delete(PreviousDir(m.Id), true);
                CopyFolder(current, PreviousDir(m.Id));
            }
            if (Directory.Exists(pending)) Directory.Delete(pending, true);
            Directory.Move(temp, pending);
            var marker = current + ".remove";
            if (File.Exists(marker)) File.Delete(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return "It couldn't be put in place: " + ex.Message; }
        finally { try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { } }

        bool fresh = InstalledVersion(m.Id) == null;
        if (fresh && !Cfg.AddAtStart.Contains(m.Id)) Cfg.AddAtStart.Add(m.Id);
        _host.Settings.ModulesRemoved.Remove(m.Id);
        _host.SaveSettings();
        _pending.Add(m.Id);
        Log.Write($"module store: {m.Id} {m.Version} from {o.Source.Name} is ready for the next start");
        Changed?.Invoke();
        return null;
    }

    public bool CanRollBack(string id) => File.Exists(Path.Combine(PreviousDir(id), ModuleManifest.FileName));
    public static string? PreviousVersion(string id) => File.Exists(Path.Combine(PreviousDir(id), ModuleManifest.FileName)) ? ModuleLoader.ReadManifest(PreviousDir(id))?.Version : null;

    /// <summary>Puts the version kept from before the last update back, at the next start. Null, or why not.</summary>
    public string? RollBack(string id)
    {
        if (!CanRollBack(id)) return "There's no earlier version kept for it.";
        try
        {
            var current = Path.Combine(ModulesRoot, id);
            var pending = current + ".pending";
            if (Directory.Exists(pending)) Directory.Delete(pending, true);
            CopyFolder(PreviousDir(id), pending);
            // What is running now becomes the kept copy, so Roll back can be undone the same way.
            if (Directory.Exists(current) && File.Exists(Path.Combine(current, ModuleManifest.FileName)))
            {
                var swap = PreviousDir(id) + ".swap";
                if (Directory.Exists(swap)) Directory.Delete(swap, true);
                CopyFolder(current, swap);
                Directory.Delete(PreviousDir(id), true);
                Directory.Move(swap, PreviousDir(id));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "It couldn't be put back: " + ex.Message; }
        _pending.Add(id);
        Log.Write($"module store: {id} rolled back for the next start");
        Changed?.Invoke();
        return null;
    }

    /// <summary>
    /// Removes a module: its services stop and are put away (as removing it from the sidebar does), and its files go at
    /// the next start. Its data folder stays unless <paramref name="deleteData"/> (then it goes to the Recycle Bin).
    /// </summary>
    public async Task<string?> UninstallAsync(string id, bool deleteData)
    {
        if (ModuleLoader.Find(id) == null) return "It isn't installed.";
        if (_host.Modules.IsAdded(id) && await _host.Modules.Remove(id) is string err) return err;
        try
        {
            Directory.CreateDirectory(ModulesRoot);
            File.WriteAllText(Path.Combine(ModulesRoot, id + ".remove"), $"Removed {DateTime.Now:s}");
            var pending = Path.Combine(ModulesRoot, id + ".pending");
            if (Directory.Exists(pending)) Directory.Delete(pending, true);
            if (deleteData)
            {
                var data = AppPaths.File(Path.Combine("modules", id));
                if (Directory.Exists(data))
                {
                    if (App.ScreenCheck) Directory.Delete(data, true);
                    else Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(data, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Its files couldn't be marked for removal: " + ex.Message; }
        Cfg.AddAtStart.Remove(id);
        _host.SaveSettings();
        _pending.Add(id);
        Log.Write($"module store: {id} removed (files go at the next start{(deleteData ? ", its data to the Recycle Bin" : "")})");
        Changed?.Invoke();
        return null;
    }

    /// <summary>Restarts HashBoard so the changes land. Services keep running and the jiggler carries on.</summary>
    public void RestartNow()
    {
        if (App.ScreenCheck) { RestartPressed = true; return; }
        _host.RestartRestore();
    }

    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
    }

    // ------------------------------------------------------------------ sources

    /// <summary>Looks at a source before it is added: its list, its key's fingerprint, or why it can't be used.</summary>
    public async Task<(SourceIndex? Index, string Fingerprint, string? Error)> PreviewAsync(string location)
    {
        location = location.Trim().Trim('"');
        if (location.Length == 0) return (null, "", "Paste a source's address (https://...) or pick a folder.");
        if (!IsWeb(location) && !Directory.Exists(location)) return (null, "", "There's no folder there.");
        if (Cfg.Sources.Any(s => s.Location.Equals(location, StringComparison.OrdinalIgnoreCase))) return (null, "", "That source is already in the list.");
        var (idx, err) = await ReadAsync(location, null);
        return idx == null ? (null, "", err) : (idx, ModuleSourceRules.Fingerprint(idx.Key), null);
    }

    /// <summary>Adds a source the owner looked at, pinning the key its list was signed with.</summary>
    public StoreSource AddSource(string location, SourceIndex idx)
    {
        var s = new StoreSource { Name = idx.Name.Length > 0 ? idx.Name : location, Location = location.Trim().Trim('"'), Key = idx.Key, LastRead = DateTime.Now };
        Cfg.Sources.Add(s);
        _indexes[s.Id] = idx;
        SaveCache(s, idx);
        _host.SaveSettings();
        Log.Write($"module store: source \"{s.Name}\" added ({ModuleSourceRules.Fingerprint(s.Key)})");
        Changed?.Invoke();
        return s;
    }

    public void RemoveSource(StoreSource s)
    {
        Cfg.Sources.Remove(s);
        _indexes.Remove(s.Id);
        try { if (File.Exists(CachePath(s.Id))) File.Delete(CachePath(s.Id)); } catch (IOException) { }
        _host.SaveSettings();
        Log.Write($"module store: source \"{s.Name}\" removed");
        Changed?.Invoke();
    }

    public SourceIndex? IndexOf(StoreSource s) => _indexes.GetValueOrDefault(s.Id);

    // ------------------------------------------------------------------ publishing the owner's own modules

    public static string KeyPath => Path.Combine(StoreDir, "signing-key.dat");
    public const string KeyName = "HashBoard module signing key";

    /// <summary>The owner's signing key for his module sources (kept encrypted for this Windows account); made the first time.</summary>
    public ECDsa SigningKey(out bool made)
    {
        made = false;
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(KeyPath))
        {
            key.ImportPkcs8PrivateKey(Native.Dpapi.Unprotect(File.ReadAllBytes(KeyPath)), out _);
            return key;
        }
        Directory.CreateDirectory(StoreDir);
        File.WriteAllBytes(KeyPath, Native.Dpapi.Protect(key.ExportPkcs8PrivateKey()));
        made = true;
        Log.Write($"module store: a signing key was made ({ModuleSourceRules.Fingerprint(ModuleSourceRules.PublicKey(key))})");
        var keys = _host.Scheduler.Keys;
        if (keys.All(k => k.Name != KeyName))
        {
            keys.Add(new KeyRecord
            {
                Name = KeyName, Provider = "HashBoard (this PC)", UsedIn = "Signing the module sources (official and private)", LastRotated = DateTime.Today,
                RotateEveryDays = 730, WarnDays = 30,
                Notes = "Kept encrypted for this Windows account in HashBoard's data folder (module-store). Replacing it means every PC that trusts the source must add it again.",
            });
            _host.Scheduler.SaveKeys();
        }
        return key;
    }

    /// <summary>hb module publish: packs a module build into a source folder and signs the list.</summary>
    public string Publish(string buildFolder, string sourceFolder, string sourceName)
    {
        using var key = SigningKey(out bool made);
        var entry = ModuleSourceRules.Publish(sourceFolder, buildFolder, key, sourceName, "HashBoard", DateTime.Now);
        return $"Published {entry.Name} {entry.Version} ({KitUi.Size(entry.Size)}) to {sourceFolder}, signed with key {ModuleSourceRules.Fingerprint(ModuleSourceRules.PublicKey(key))}."
            + (made ? "\nA new signing key was made for this PC (its dates are on the Keys page)." : "");
    }
}
