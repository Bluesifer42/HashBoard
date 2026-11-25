using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>Every setup guide: HashBoard's own (media) and the added modules' (Archivist, discs...).</summary>
public sealed class SetupHub
{
    readonly AppHost _host;
    readonly List<SetupGuide> _own = new();

    public SetupHub(AppHost host) => _host = host;

    public void Register(SetupGuide guide) => _own.Add(guide);

    public IReadOnlyList<SetupGuide> All => _own.Concat(_host.Modules.Guides()).ToList();

    public SetupGuide? Find(string id) => All.FirstOrDefault(g => g.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Runs a guide's admin changes with admin rights: Windows asks first (UAC), and nothing happens if the owner says no.
/// The script is passed inline (-EncodedCommand), never as a file another program could swap. Each change is tried on
/// its own and reported as "OK   what" or "FAIL what: why".
/// </summary>
public static class AdminRunner
{
    static string PowerShellExe => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public static string Script(string title, IReadOnlyList<AdminChange> changes, string resultPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# HashBoard {title}: runs once with admin rights, after the Windows prompt.");
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("$log = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("function Step([string]$What, [scriptblock]$Do) { try { & $Do; $log.Add('OK   ' + $What) } catch { $log.Add('FAIL ' + $What + ': ' + $_.Exception.Message) } }");
        if (changes.Any(c => c.Script.Contains("$inbound", StringComparison.Ordinal)))
            sb.AppendLine("$inbound = @(Get-NetFirewallRule -Direction Inbound -ErrorAction SilentlyContinue)");
        foreach (var c in changes) sb.AppendLine($"Step {MediaSetup.Quote(c.What)} {{ {c.Script} }}");
        sb.AppendLine($"[IO.File]::WriteAllLines({MediaSetup.Quote(resultPath)}, $log)");
        return sb.ToString();
    }

    public static async Task<AdminResult> RunAsync(string title, IReadOnlyList<AdminChange> changes)
    {
        if (changes.Count == 0) return new(false, Array.Empty<string>(), "Nothing needs admin rights.");
        var result = Path.Combine(Path.GetTempPath(), $"hashboard-setup-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        var psi = new ProcessStartInfo(PowerShellExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + MediaSetup.Encode(Script(title, changes, result)))
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return new(false, Array.Empty<string>(), "Windows didn't start it.");
            await p.WaitForExitAsync();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return new(false, Array.Empty<string>(), "You said no to the Windows prompt, so nothing was changed."); }
        catch (Win32Exception ex) { return new(false, Array.Empty<string>(), "Windows couldn't run it: " + ex.Message); }
        var lines = new List<string>();
        try { if (File.Exists(result)) { lines = File.ReadAllLines(result).ToList(); File.Delete(result); } } catch (IOException) { }
        Log.Write($"{title}: admin steps ran: " + (lines.Count == 0 ? "no report" : string.Join(" | ", lines)));
        int failed = lines.Count(l => l.StartsWith("FAIL"));
        return new(true, lines, lines.Count == 0 ? "Windows ran it, but it didn't report back. The checks show what changed."
            : failed == 0 ? $"Done: all {lines.Count} step{(lines.Count == 1 ? "" : "s")} worked." : $"{lines.Count - failed} worked, {failed} didn't (see below).");
    }
}
