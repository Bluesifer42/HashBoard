using System.IO;
using System.Linq;
using System.Security.Cryptography;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// Moves HashBoard's data folder: copy everything HashBoard keeps, check the copies of the files that matter, then
/// write the new location. Nothing is deleted, and the location is written last, so a failure part-way changes nothing.
/// The next start of HashBoard uses the new folder.
/// </summary>
public static class DataLocation
{
    /// <summary>Left where they are: service logs are recreated, and a pending restore is not data yet.</summary>
    static readonly string[] LeftBehind = { "logs", ".restore-pending" };

    public static void MoveTo(string newDir)
    {
        var from = AppPaths.DataDir;
        var to = Path.GetFullPath(newDir.Trim());
        if (string.Equals(from.TrimEnd('\\'), to.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new BackupException("HashBoard's data is already in that folder.");
        if (IsInside(to, from) || IsInside(from, to))
            throw new BackupException("Choose a folder that is not inside the current data folder, or the other way round.");
        if (File.Exists(Path.Combine(to, "settings.json")) || File.Exists(Path.Combine(to, "services.json")))
            throw new BackupException("That folder already holds HashBoard data. Choose an empty folder, or move the old data out of the way first.");

        Directory.CreateDirectory(to);
        CopyTree(from, to, top: true);
        VerifyKept(from, to);

        Directory.CreateDirectory(AppPaths.DefaultDir);
        File.WriteAllText(AppPaths.LocationFile, to);
        Log.Write($"data folder moved: now {to}. The old copy at {from} is kept and not deleted.");
    }

    static bool IsInside(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    static void CopyTree(string from, string to, bool top)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            if (top && file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        }
        foreach (var dir in Directory.GetDirectories(from))
        {
            var name = Path.GetFileName(dir);
            if (top && LeftBehind.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            CopyTree(dir, Path.Combine(to, name), top: false);
        }
    }

    /// <summary>Checks, byte for byte, the files a backup holds (the settings, services, schedules, keys, notes and night scripts).</summary>
    static void VerifyKept(string from, string to)
    {
        foreach (var name in BackupArchive.TopFiles)
            if (File.Exists(Path.Combine(from, name))) CheckSame(Path.Combine(from, name), Path.Combine(to, name));
        foreach (var folder in BackupArchive.Folders)
        {
            var source = Path.Combine(from, folder);
            if (!Directory.Exists(source)) continue;
            foreach (var file in Directory.GetFiles(source))
                CheckSame(file, Path.Combine(to, folder, Path.GetFileName(file)));
        }
    }

    static void CheckSame(string source, string copy)
    {
        if (!File.Exists(copy) || !SHA256.HashData(File.ReadAllBytes(source)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(copy))))
            throw new BackupException($"The copy of {Path.GetFileName(source)} didn't match. Nothing was changed. Try again.");
    }
}
