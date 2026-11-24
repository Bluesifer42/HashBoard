using System.IO;
using System.Linq;

namespace HashBoard.Core;

/// <summary>
/// Writes a backup file into one folder: the current copy (replaced in one step, then read back to check it), and a
/// dated copy in the history folder, keeping only the newest few.
/// </summary>
public static class BackupWriter
{
    /// <summary>Returns the path of the current copy. Throws IOException or UnauthorizedAccessException if the folder can't be written.</summary>
    public static string Write(string folder, string fileName, byte[] file, int keep, DateTime when)
    {
        var dir = Path.GetFullPath(folder.Trim());
        Directory.CreateDirectory(dir);
        var current = Path.Combine(dir, fileName);
        var tmp = current + ".tmp";
        File.WriteAllBytes(tmp, file);
        File.Move(tmp, current, overwrite: true);

        var history = Path.Combine(dir, "history");
        Directory.CreateDirectory(history);
        File.WriteAllBytes(Path.Combine(history, BackupHistory.NameFor(when)), file);
        foreach (var old in BackupHistory.ToDelete(Directory.GetFiles(history).Select(p => Path.GetFileName(p) ?? ""), keep))
            File.Delete(Path.Combine(history, old));

        if (!File.ReadAllBytes(current).AsSpan().SequenceEqual(file))
            throw new IOException($"The copy in {dir} didn't read back the same.");
        return current;
    }
}
