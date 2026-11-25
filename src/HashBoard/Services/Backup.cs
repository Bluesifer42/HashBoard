using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using HashBoard.Core;
using HashBoard.Native;
using Microsoft.Win32;

namespace HashBoard.Services;

public enum PassphraseStatus { NotSet, Set, Unreadable }

/// <summary>
/// What a save did. The first copy is required. The second copy is best effort: when it fails, SecondaryError says why
/// and it is retried on the next check.
/// </summary>
public sealed record BackupResult(string File, int Count, DateTime At, string? SecondaryFile, string? SecondaryError);

/// <summary>Set after a restore is applied at start-up: where the data from before it was kept (empty if there was none).</summary>
public sealed record AppliedRestore(string Aside);

/// <summary>What happened last time. Kept beside the data, not inside the backup.</summary>
public sealed class BackupState
{
    public DateTime? LastBackup { get; set; }
    public string LastFile { get; set; } = "";
    public string LastFingerprint { get; set; } = "";
    public string LastError { get; set; } = "";
    public string LastSecondaryFile { get; set; } = "";
    public string SecondaryError { get; set; } = "";
    /// <summary>True while the second copy is owed (its last attempt failed), so it is tried again on the next check.</summary>
    public bool SecondaryPending { get; set; }
}

/// <summary>
/// Keeps one encrypted backup of everything HashBoard keeps, up to date in a folder you choose (and optionally a second
/// one), and restores from one. The passphrase is remembered on this PC, protected by your Windows account (DPAPI),
/// so automatic backups can run. The .jwick itself opens with the passphrase alone, so it works on any PC after a reinstall.
/// </summary>
public sealed class BackupService
{
    public const string PendingFolder = ".restore-pending";
    const string PassphraseFile = "backup-passphrase.dat";
    const string StateFile = "backup-state.json";

    readonly AppHost _host;
    readonly object _gate = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(10) };
    bool _autoRunning;
    string? _lastShownError;

    public BackupService(AppHost host)
    {
        _host = host;
        State = JsonFile.Load<BackupState>(AppPaths.File(StateFile));
        _timer.Tick += (_, _) => AutoBackupIfChanged();
    }

    public BackupSettings Config => _host.Settings.Backup;
    public BackupState State { get; private set; }

    public void Start() => _timer.Start();

    public PassphraseStatus Passphrase
    {
        get
        {
            if (!File.Exists(AppPaths.File(PassphraseFile))) return PassphraseStatus.NotSet;
            return LoadPassphrase() is null ? PassphraseStatus.Unreadable : PassphraseStatus.Set;
        }
    }

    /// <summary>Remembers the passphrase on this PC, protected by the current Windows account.</summary>
    public void SetPassphrase(string passphrase)
    {
        JwickFile.RequirePassphrase(passphrase);
        var path = AppPaths.File(PassphraseFile);
        try
        {
            var protectedBytes = Dpapi.Protect(Encoding.UTF8.GetBytes(passphrase));
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllBytes(path + ".tmp", protectedBytes);
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex) when (ex is not BackupException)
        {
            throw new BackupException("Couldn't save the passphrase on this PC: " + ex.Message);
        }
    }

    string? LoadPassphrase()
    {
        try
        {
            var path = AppPaths.File(PassphraseFile);
            return File.Exists(path) ? Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(path))) : null;
        }
        catch (Exception)
        {
            return null;   // e.g. a new Windows account: the copy saved under the old one can't be opened here
        }
    }

    /// <summary>The kept files as they are on disk right now.</summary>
    public static Dictionary<string, byte[]> CollectKept()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in BackupArchive.TopFiles)
        {
            var path = AppPaths.File(name);
            if (File.Exists(path)) files[name] = File.ReadAllBytes(path);
        }
        foreach (var folder in BackupArchive.Folders)
        {
            var dir = AppPaths.File(folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var path in Directory.GetFiles(dir).OrderBy(p => p, StringComparer.Ordinal))
                files[folder + "/" + Path.GetFileName(path)] = File.ReadAllBytes(path);
        }
        return files;
    }

    /// <summary>True when something kept has changed since the last successful backup.</summary>
    public bool HasChanges() => BackupArchive.Fingerprint(CollectKept()) != State.LastFingerprint;

    static bool SameFolder(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Saves the backup now, to the first folder and to the second one if there is one. Safe to run on a background
    /// thread. A failure of the first copy throws a BackupException whose message can be shown as it is; a failure of
    /// the second copy comes back in the result, and the first copy still counts.
    /// </summary>
    public BackupResult Run(bool manual)
    {
        lock (_gate)
        {
            try
            {
                var cfg = Config;
                var primary = (cfg.Folder ?? "").Trim();
                if (primary.Length == 0) throw new BackupException("Choose a folder to save the backup into first.");
                var pass = LoadPassphrase() ?? throw new BackupException(Passphrase == PassphraseStatus.Unreadable
                    ? "The passphrase saved on this PC can't be read (this happens after a Windows reinstall). Set it again: Settings > Backup > the green \"Set a passphrase\" button."
                    : "No passphrase yet: Settings > Backup > the green \"Set a passphrase\" button.");

                var files = CollectKept();
                var file = JwickFile.Seal(BackupArchive.Build(files, AppHost.Version, DateTime.UtcNow), pass);
                BackupArchive.ReadArchive(JwickFile.Open(file, pass));   // read it back: a backup that won't open is no backup

                var name = string.IsNullOrWhiteSpace(cfg.FileName) ? "HashBoard.jwick" : cfg.FileName.Trim();
                var when = DateTime.Now;
                var current = BackupWriter.Write(primary, name, file, cfg.Keep, when);

                string? secondFile = null, secondError = null;
                var second = (cfg.SecondFolder ?? "").Trim();
                if (second.Length > 0 && !SameFolder(second, primary))
                {
                    try { secondFile = BackupWriter.Write(second, name, file, cfg.Keep, when); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        secondError = $"The second copy in {second} wasn't saved: {ex.Message}";
                    }
                }

                State = new BackupState
                {
                    LastBackup = when,
                    LastFile = current,
                    LastFingerprint = BackupArchive.Fingerprint(files),
                    LastError = "",
                    LastSecondaryFile = secondFile ?? "",
                    SecondaryError = secondError ?? "",
                    SecondaryPending = secondError != null,
                };
                JsonFile.Save(AppPaths.File(StateFile), State);
                Log.Write($"backup saved ({(manual ? "by hand" : "automatic")}): {current}, {files.Count} files"
                          + (secondError != null ? "; " + secondError : ""));
                return new BackupResult(current, files.Count, when, secondFile, secondError);
            }
            catch (BackupException ex)
            {
                RecordError(ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                var message = "Couldn't save the backup: " + ex.Message;
                RecordError(message);
                throw new BackupException(message);
            }
        }
    }

    void RecordError(string message)
    {
        State.LastError = message;
        try { JsonFile.Save(AppPaths.File(StateFile), State); } catch { }
        Log.Write("backup failed: " + message);
    }

    void AutoBackupIfChanged()
    {
        var cfg = Config;
        if (!cfg.Automatic || string.IsNullOrWhiteSpace(cfg.Folder) || _autoRunning || Passphrase != PassphraseStatus.Set) return;
        if (!HasChanges() && !State.SecondaryPending) return;
        _autoRunning = true;
        Task.Run(() =>
        {
            string? error = null;
            try { error = Run(manual: false).SecondaryError; }
            catch (Exception ex) { error = ex.Message; }
            Application.Current.Dispatcher.Invoke(() =>
            {
                _autoRunning = false;
                if (error == null) { _lastShownError = null; return; }
                // Say so once per problem, not every ten minutes.
                if (error != _lastShownError)
                {
                    _lastShownError = error;
                    _host.Notifier.Add("backup", "The backup didn't save everywhere", error, toast: true);
                }
            });
        });
    }

    // ------------------------------------------------------------------ restore

    /// <summary>Opens and checks a .jwick. Changes nothing on this PC.</summary>
    public static BackupContents OpenFile(string path, string passphrase)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new BackupException("That file isn't there any more.");
        if (info.Length > 300L << 20) throw new BackupException("That file is too large to be a HashBoard backup.");
        return BackupArchive.ReadArchive(JwickFile.Open(File.ReadAllBytes(path), passphrase));
    }

    /// <summary>Puts a checked backup in a waiting folder. Nothing on the data side changes until HashBoard starts again.</summary>
    public void StageRestore(BackupContents contents, string sourceFile)
    {
        var pending = AppPaths.File(PendingFolder);
        if (Directory.Exists(pending)) Directory.Delete(pending, true);   // left over from an attempt that never finished
        Directory.CreateDirectory(pending);
        foreach (var (name, bytes) in contents.Files)
        {
            // Names were checked when the backup was read (no ".." and no drive letters), so this stays inside the folder.
            var target = Path.Combine(pending, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
        JsonFile.Save(Path.Combine(pending, "restore-from.json"),
            new { Source = sourceFile, Created = contents.Created, HashBoard = contents.HashBoard, Staged = DateTime.Now });
    }

    /// <summary>
    /// Runs at start-up, before anything is loaded. Copies what is there now into a before-restore folder, so nothing
    /// is lost, then puts the staged backup in its place. Returns null when no restore was waiting.
    /// </summary>
    public static AppliedRestore? ApplyPendingRestore()
    {
        var pending = AppPaths.File(PendingFolder);
        if (!Directory.Exists(pending)) return null;

        string aside = "";
        bool anythingNow = BackupArchive.TopFiles.Any(n => File.Exists(AppPaths.File(n)))
                        || BackupArchive.Folders.Any(f => Directory.Exists(AppPaths.File(f)));
        if (anythingNow)
        {
            aside = AppPaths.File("before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(aside);
            foreach (var name in BackupArchive.TopFiles)
                if (File.Exists(AppPaths.File(name))) File.Copy(AppPaths.File(name), Path.Combine(aside, name), true);
            foreach (var folder in BackupArchive.Folders)
                if (Directory.Exists(AppPaths.File(folder))) CopyTree(AppPaths.File(folder), Path.Combine(aside, folder));
        }

        foreach (var name in BackupArchive.TopFiles)
        {
            var source = Path.Combine(pending, name);
            if (File.Exists(source)) File.Copy(source, AppPaths.File(name), true);
        }
        foreach (var folder in BackupArchive.Folders)
        {
            var source = Path.Combine(pending, folder);
            if (!Directory.Exists(source)) continue;
            // Replace only the files at the top of the folder: sub-folders (the notes trash) are not part of a backup and stay put.
            Directory.CreateDirectory(AppPaths.File(folder));
            foreach (var old in Directory.GetFiles(AppPaths.File(folder))) File.Delete(old);
            CopyFolder(source, AppPaths.File(folder));
        }
        Directory.Delete(pending, true);
        return new AppliedRestore(aside);
    }

    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
    }

    /// <summary>Copies a folder with everything in it, so the set-aside copy holds the trash and broken notes too.</summary>
    static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(from)) CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
    }
}

/// <summary>Makes double-clicking a .jwick file open HashBoard's restore screen. Only touches this user's registry.</summary>
public static class JwickAssociation
{
    const string ProgId = "HashBoard.Backup";
    const string Command = @"Software\Classes\" + ProgId + @"\shell\open\command";

    public static bool Registered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Command);
        return key?.GetValue("") is string cmd && !string.IsNullOrEmpty(Environment.ProcessPath)
            && cmd.Contains(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    public static void Register(string exe)
    {
        using (var ext = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.jwick")) ext.SetValue("", ProgId);
        using (var prog = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId)) prog.SetValue("", "HashBoard backup");
        using (var icon = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId + @"\DefaultIcon")) icon.SetValue("", $"\"{exe}\",0");
        using (var cmd = Registry.CurrentUser.CreateSubKey(Command)) cmd.SetValue("", $"\"{exe}\" --restore \"%1\"");
    }
}
