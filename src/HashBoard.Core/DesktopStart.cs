using System.Text;

namespace HashBoard.Core;

/// <summary>
/// Starting HashBoard through the Windows desktop (Explorer) instead of as a child of whatever asked.
///
/// Why: a program started from inside a packaged app (an agent's shell in the Claude desktop app is one) has what it
/// saves under AppData silently kept in that app's private copy (...\Packages\&lt;app&gt;\LocalCache\Roaming), under the
/// very same path. HashBoard started that way kept all its data there, so the first time Windows itself started it
/// (after a reboot) it found the real folder empty. A program started by the desktop is the user's own: it saves to
/// the real folders, and it is in nobody's job, so nothing that asked for it can take it down later.
/// </summary>
public static class DesktopStart
{
    static readonly Guid ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    const int SWC_DESKTOP = 8, SWFO_NEEDDISPATCH = 1, SW_SHOWNORMAL = 1;

    /// <summary>
    /// True when a file this process writes under AppData lands in a packaged app's private copy instead of the real
    /// folder. It asks Windows the only dependable way: write an empty file, see where it went, and remove it.
    /// </summary>
    public static bool Redirected()
    {
        try
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (roaming.Length == 0 || !Directory.Exists(packages)) return false;
            string name = ".hashboard-probe-" + Guid.NewGuid().ToString("N");
            string probe = Path.Combine(roaming, name);
            File.WriteAllBytes(probe, Array.Empty<byte>());
            try
            {
                foreach (var package in Directory.EnumerateDirectories(packages))
                    if (File.Exists(Path.Combine(package, "LocalCache", "Roaming", name))) return true;
                return false;
            }
            finally { try { File.Delete(probe); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Asks the desktop to start a program (as if it were double-clicked there). False when there is no desktop to ask
    /// (Explorer isn't running) or it refused; nothing was started then.
    /// </summary>
    public static bool Start(string exe, IEnumerable<string> args, string? directory = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var type = Type.GetTypeFromCLSID(ShellWindows);
            if (type == null) return false;
            dynamic? windows = Activator.CreateInstance(type);
            if (windows == null) return false;
            object where = 0, root = Type.Missing;
            int hwnd = 0;
            dynamic? desktop = windows.FindWindowSW(ref where, ref root, SWC_DESKTOP, out hwnd, SWFO_NEEDDISPATCH);
            if (desktop == null) return false;
            desktop.Document.Application.ShellExecute(exe, Join(args), directory ?? Path.GetDirectoryName(exe) ?? "", "open", SW_SHOWNORMAL);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException or UnauthorizedAccessException
                                       or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or MissingMethodException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The arguments as one command-line string, quoted the way Windows programs read them back.</summary>
    public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

    public static string Quote(string a)
    {
        if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in a)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') sb.Append('\\', slashes * 2 + 1).Append('"');
            else sb.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }
}
