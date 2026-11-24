using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// Media server setup: reads this PC (Jellyfin, the service that runs it, the firewall, the network, Tailscale), does
/// the parts that need no admin rights itself, and runs the rest as one script behind one Windows prompt.
/// Reading never changes anything; the firewall is read with netsh, which needs no admin rights.
/// </summary>
public static class MediaSetupService
{
    public const string DefaultServiceName = "jellyfin";
    public const string JellyfinDownloads = "https://jellyfin.org/downloads/windows";
    public const string TailscaleDownloads = "https://tailscale.com/download/windows";
    static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    static string TailscaleExe => Path.Combine(ProgramFiles, "Tailscale", "tailscale.exe");
    static string TailscaleApp => Path.Combine(ProgramFiles, "Tailscale", "tailscale-ipn.exe");
    static string PowerShellExe => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>Where a Jellyfin installed from the .zip goes: server\ (the program), data\ and cache\.</summary>
    public static string DefaultBase => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jellyfin");

    /// <summary>The HashBoard service that runs Jellyfin (its command runs jellyfin.exe), if there is one.</summary>
    public static ServiceRuntime? JellyfinService(AppHost host) =>
        host.Services.Items.FirstOrDefault(i => i.Def.Command.Contains("jellyfin.exe", StringComparison.OrdinalIgnoreCase));

    /// <summary>Looks at everything. Read-only.</summary>
    public static async Task<MediaReport> CheckAsync(AppHost host)
    {
        var r = new MediaReport();
        var svc = JellyfinService(host);
        string? cmd = svc?.Def.Command;
        if (svc != null) { r.ServiceName = svc.Def.Name; r.ServiceAutoStart = svc.Def.AutoStart; r.ServiceRunning = ServiceRules.IsUp(svc.State); }
        await Task.Run(() => Probe(r, cmd));
        r.Answer = await AskJellyfin(r.Port);
        r.CheckedAt = DateTime.Now;
        return r;
    }

    static void Probe(MediaReport r, string? cmd)
    {
        string? exe = cmd != null ? MediaSetup.ExeFromCommand(cmd) : null;
        if (exe == null || !File.Exists(exe)) exe = FindJellyfin();
        r.JellyfinExe = exe != null && File.Exists(exe) ? exe : null;
        var data = cmd != null ? MediaSetup.Option(cmd, "datadir") : null;
        if (data != null)
        {
            var xml = Path.Combine(data, "config", "network.xml");
            try { if (File.Exists(xml)) r.Port = MediaSetup.PortFromNetworkXml(File.ReadAllText(xml)); } catch (IOException) { }
        }

        if (Run("schtasks.exe", "/query /tn JellyfinServer", 8000).Code == 0) r.OldStartups.Add("task:JellyfinServer");
        foreach (var name in new[] { "JellyfinServer", "Jellyfin" })
            if (Run("sc.exe", "query " + name, 8000).Code == 0) r.OldStartups.Add("service:" + name);
        r.HashBoardAtSignIn = Autostart.Enabled;

        var prof = Run(PowerShellExe, "-NoProfile -NonInteractive -Command \"Get-NetConnectionProfile | Select-Object Name,InterfaceAlias,InterfaceIndex,NetworkCategory | ConvertTo-Json -Compress\"", 20000);
        r.Networks = MediaSetup.ParseProfiles(prof.Output);

        var fw = Run("netsh.exe", "advfirewall firewall show rule name=all dir=in verbose", 30000);
        r.FirewallRead = fw.Code == 0 && fw.Output.Contains("Rule Name:");
        r.Rules = MediaSetup.Relevant(MediaSetup.ParseNetsh(fw.Output), r.Port);

        if (!File.Exists(TailscaleExe)) r.Tailscale = new TailscaleState(false, false, "", "", "it isn't installed");
        else
        {
            var ts = Run(TailscaleExe, "status --json", 10000);
            r.Tailscale = ts.Output.TrimStart().StartsWith('{') ? MediaSetup.ParseTailscale(ts.Output)
                : new TailscaleState(true, false, "", "", ts.Output.Trim().Split('\n')[0].Trim() is { Length: > 0 } why ? $"it says \"{why}\"" : "it didn't answer");
        }
        r.LanAddresses = LanAddresses();
    }

    static async Task<JellyfinInfo?> AskJellyfin(int port)
    {
        try { return MediaSetup.ParsePublicInfo(await Http.GetStringAsync($"http://127.0.0.1:{port}/System/Info/Public")); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return null; }
    }

    /// <summary>Where Jellyfin usually is: running already, a portable copy in X:\Jellyfin, the official installer's folder, or ours.</summary>
    static string? FindJellyfin()
    {
        foreach (var p in Process.GetProcessesByName("jellyfin"))
        {
            try { if (p.MainModule?.FileName is string f && File.Exists(f)) return f; }
            catch (Exception) { }
            finally { p.Dispose(); }
        }
        var places = new List<string>
        {
            Path.Combine(DefaultBase, "server", "jellyfin", "jellyfin.exe"),
            Path.Combine(DefaultBase, "server", "jellyfin.exe"),
            Path.Combine(ProgramFiles, "Jellyfin", "Server", "jellyfin.exe"),
        };
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            places.Add(Path.Combine(d.RootDirectory.FullName, "Jellyfin", "server", "jellyfin", "jellyfin.exe"));
            places.Add(Path.Combine(d.RootDirectory.FullName, "Jellyfin", "server", "jellyfin.exe"));
            places.Add(Path.Combine(d.RootDirectory.FullName, "Jellyfin", "jellyfin.exe"));
        }
        return places.FirstOrDefault(File.Exists);
    }

    /// <summary>This PC's addresses on the home network (not Tailscale, not virtual machines' adapters).</summary>
    static List<string> LanAddresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                if (new[] { "tailscale", "virtualbox", "vmware", "hyper-v", "vethernet", "wsl", "docker", "bluetooth" }.Any(d.Contains)) continue;
                var props = ni.GetIPProperties();
                if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any))) continue;
                list.AddRange(props.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => u.Address.ToString()));
            }
        }
        catch (NetworkInformationException) { }
        return list.Distinct().ToList();
    }

    static (int Code, string Output) Run(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                },
            };
            p.Start();
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(entireProcessTree: true); } catch { } return (-1, ""); }
            return (p.ExitCode, output.Result + error.Result);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return (-1, ""); }
    }

    // ------------------------------------------------------------------ the fixes that need no admin rights

    /// <summary>Sets up the HashBoard service that runs this jellyfin.exe and starts it. Null, or why not.</summary>
    public static string? SetUpService(AppHost host, string exe, int port)
    {
        if (JellyfinService(host) != null) return null;
        // A portable copy: <base>\server\...\jellyfin.exe keeps its data and cache in <base>\data and <base>\cache.
        var dir = Path.GetDirectoryName(exe)!;
        var serverDir = new DirectoryInfo(dir);
        while (serverDir != null && !serverDir.Name.Equals("server", StringComparison.OrdinalIgnoreCase)) serverDir = serverDir.Parent;
        string baseDir = serverDir?.Parent?.FullName ?? DefaultBase;
        string data = Path.Combine(baseDir, "data"), cache = Path.Combine(baseDir, "cache");
        try { Directory.CreateDirectory(data); Directory.CreateDirectory(cache); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"Couldn't make {data}: {ex.Message}"; }
        string name = host.Services.Find(DefaultServiceName) == null ? DefaultServiceName : "jellyfin (HashBoard)";
        var def = new ServiceDef
        {
            Name = name, Group = "Media",
            Command = $"\"{exe}\" --datadir \"{data}\" --cachedir \"{cache}\"",
            WorkingDir = dir, AutoStart = true, StopTimeoutSeconds = 30,
            HealthUrl = $"http://127.0.0.1:{port}/health", OpenUrl = $"http://localhost:{port}",
            Caution = "Someone may be watching something. Check before stopping.",
        };
        if (host.Services.Save(def) is string err) return err;
        Log.Write($"media setup: service \"{name}\" set up for {exe}");
        return host.Services.Find(name) is { } rt ? host.Services.StartService(rt) : null;
    }

    /// <summary>Lets the Jellyfin service start with HashBoard.</summary>
    public static string? AutoStartService(AppHost host)
    {
        if (JellyfinService(host) is not { } rt) return "HashBoard doesn't run Jellyfin yet.";
        var copy = JsonSerializer.Deserialize<ServiceDef>(JsonSerializer.Serialize(rt.Def))!;
        copy.AutoStart = true;
        return host.Services.Save(copy);
    }

    public static string? StartService(AppHost host) =>
        JellyfinService(host) is { } rt ? host.Services.StartService(rt) : "HashBoard doesn't run Jellyfin yet.";

    /// <summary>Unpacks the official portable .zip into baseDir\server. Returns jellyfin.exe's path, or why not.</summary>
    public static (string? Exe, string? Error) InstallFromZip(string zip, string baseDir)
    {
        try
        {
            using (var a = ZipFile.OpenRead(zip))
                if (!a.Entries.Any(e => e.Name.Equals("jellyfin.exe", StringComparison.OrdinalIgnoreCase)))
                    return (null, "That .zip doesn't hold jellyfin.exe. Get the Windows \"portable\" .zip from jellyfin.org.");
            var server = Path.Combine(baseDir, "server");
            if (Directory.Exists(server) && Directory.EnumerateFileSystemEntries(server).Any())
                return (null, $"There's already something in {server}. Pick another folder, or set up the Jellyfin that is there.");
            Directory.CreateDirectory(server);
            ZipFile.ExtractToDirectory(zip, server);        // refuses entries that would land outside the folder
            var exe = Directory.EnumerateFiles(server, "jellyfin.exe", SearchOption.AllDirectories).FirstOrDefault();
            Log.Write($"media setup: Jellyfin unpacked from {Path.GetFileName(zip)} into {server}");
            return exe != null ? (exe, null) : (null, "It unpacked, but jellyfin.exe wasn't in it.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return (null, "It couldn't be unpacked: " + ex.Message); }
    }

    public static void OpenTailscale()
    {
        if (File.Exists(TailscaleApp)) Process.Start(new ProcessStartInfo(TailscaleApp) { UseShellExecute = true });
        else OpenUrl(TailscaleDownloads);
    }

    public static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    // ------------------------------------------------------------------ the one elevated run

    /// <summary>
    /// Runs the steps with admin rights: Windows asks first (UAC), and nothing happens if the owner says no. The script
    /// is passed inline (-EncodedCommand), never as a file another program could swap. Returns its OK/FAIL lines.
    /// </summary>
    public static async Task<(bool Ran, List<string> Lines, string Message)> RunAdminAsync(IReadOnlyList<AdminStep> steps)
    {
        if (steps.Count == 0) return (false, new(), "Nothing needs admin rights.");
        var result = Path.Combine(Path.GetTempPath(), $"hashboard-media-setup-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        var script = MediaSetup.AdminScript(steps, result);
        var psi = new ProcessStartInfo(PowerShellExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + MediaSetup.Encode(script))
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return (false, new(), "Windows didn't start it.");
            await p.WaitForExitAsync();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return (false, new(), "You said no to the Windows prompt, so nothing was changed."); }
        catch (Win32Exception ex) { return (false, new(), "Windows couldn't run it: " + ex.Message); }
        var lines = new List<string>();
        try { if (File.Exists(result)) { lines = File.ReadAllLines(result).ToList(); File.Delete(result); } } catch (IOException) { }
        Log.Write("media setup: admin steps ran: " + (lines.Count == 0 ? "no report" : string.Join(" | ", lines)));
        int failed = lines.Count(l => l.StartsWith("FAIL"));
        return (true, lines, lines.Count == 0 ? "Windows ran it, but it didn't report back. The checks below show what changed."
            : failed == 0 ? $"Done: all {lines.Count} step{(lines.Count == 1 ? "" : "s")} worked." : $"{lines.Count - failed} worked, {failed} didn't (see below).");
    }

    /// <summary>The checks as text, for hb media status.</summary>
    public static string Describe(MediaReport r)
    {
        var lines = MediaSetup.Rows(r).Select(row => $"{row.State switch { SetupState.Ok => "ok  ", SetupState.Warn => "!!  ", SetupState.Bad => "NO  ", _ => "--  " }}{row.Title}" + (row.Detail.Length > 0 ? $"\n      {row.Detail}" : "")).ToList();
        var steps = MediaSetup.AdminSteps(r, tidyOld: true, Array.Empty<int>());
        lines.Add("");
        lines.Add(steps.Count == 0 ? "Nothing needs admin rights." : $"Needs the owner's OK in one Windows prompt (HashBoard > Services > Media setup):\n" + string.Join("\n", steps.Select(s => "  - " + s.What)));
        var (home, anywhere) = MediaSetup.Addresses(r);
        if (home.Count + anywhere.Count > 0) lines.Add("\nAddresses: " + string.Join(", ", home.Concat(anywhere)));
        return string.Join("\n", lines);
    }
}
