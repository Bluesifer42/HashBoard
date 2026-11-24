using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HashBoard.Core;

// Setting up Jellyfin for the house: HashBoard runs it, the Windows Firewall lets in the home network and the tailnet
// (Tailscale) and nothing else, and phones and TVs get the addresses. This file is the logic only (reading what Windows
// says, deciding what to change, writing the admin script); the app runs the checks and the one elevated script.

/// <summary>One inbound Windows Firewall rule, as netsh prints it.</summary>
public sealed record FirewallRule(string Name, bool Enabled, string Direction, string Profiles, string RemoteIp,
    string Protocol, string LocalPort, string Action, string Program, string Grouping = "");

/// <summary>A rule HashBoard wants in place.</summary>
public sealed record RuleSpec(string Name, string Protocol, int Port, bool Tailnet, string Why);

/// <summary>A network connection and whether Windows treats it as private (home) or public.</summary>
public sealed record NetProfile(string Name, string Alias, int Index, string Category)
{
    public bool IsPublic => Category.Equals("Public", StringComparison.OrdinalIgnoreCase) || Category == "0";
}

public sealed record TailscaleState(bool Installed, bool Running, string DnsName, string Ip, string Problem);

/// <summary>What Jellyfin says about itself at /System/Info/Public (no sign-in needed).</summary>
public sealed record JellyfinInfo(string ServerName, string Version, bool WizardDone);

/// <summary>One thing the elevated script does: a line for the owner, and the PowerShell that does it.</summary>
public sealed record AdminStep(string What, string Script);

/// <summary>Everything the checks found. Filled by the app (or made up by the screen check).</summary>
public sealed class MediaReport
{
    public string? JellyfinExe { get; set; }
    public int Port { get; set; } = 8096;
    public string? ServiceName { get; set; }
    public bool ServiceAutoStart { get; set; }
    public bool ServiceRunning { get; set; }
    public JellyfinInfo? Answer { get; set; }
    /// <summary>Other things that start Jellyfin and would fight HashBoard for its port: "task:NAME" / "service:NAME".</summary>
    public List<string> OldStartups { get; set; } = new();
    public bool HashBoardAtSignIn { get; set; }
    public List<NetProfile> Networks { get; set; } = new();
    public List<FirewallRule> Rules { get; set; } = new();
    public bool FirewallRead { get; set; } = true;
    public TailscaleState Tailscale { get; set; } = new(false, false, "", "", "");
    public List<string> LanAddresses { get; set; } = new();
    public DateTime CheckedAt { get; set; } = DateTime.Now;
}

public static class MediaSetup
{
    public const string RulePrefix = "HashBoard: Jellyfin";
    public const string Group = "HashBoard media";
    public const string TailnetV4 = "100.64.0.0/10";
    public const string TailnetV6 = "fd7a:115c:a1e0::/48";
    public const int DiscoveryPort = 7359, DlnaPort = 1900;

    /// <summary>The rules for Jellyfin: the home network (private networks only) and the tailnet (any network).</summary>
    public static List<RuleSpec> WantedRules(int port) => new()
    {
        new($"{RulePrefix} (home network)", "TCP", port, false, "phones, tablets and TVs at home"),
        new($"{RulePrefix} discovery (home network)", "UDP", DiscoveryPort, false, "the Jellyfin apps find the server by themselves"),
        new($"{RulePrefix} DLNA (home network)", "UDP", DlnaPort, false, "smart TVs without the Jellyfin app (DLNA)"),
        new($"{RulePrefix} (tailnet)", "TCP", port, true, "your own devices anywhere, over Tailscale"),
    };

    /// <summary>Is that rule there as wanted: enabled, inbound, allow, that port, only those addresses and networks?</summary>
    public static bool Present(RuleSpec s, IEnumerable<FirewallRule> rules) => rules.Any(r =>
        r.Name == s.Name && r.Enabled && IsIn(r) && IsAllow(r)
        && r.Protocol.Equals(s.Protocol, StringComparison.OrdinalIgnoreCase) && r.LocalPort == s.Port.ToString()
        && (s.Tailnet
            ? r.RemoteIp.Contains("100.64.0.0/", StringComparison.Ordinal) && !Has(r.RemoteIp, "LocalSubnet") && !Has(r.RemoteIp, "Any")
            : Has(r.RemoteIp, "LocalSubnet") && r.RemoteIp.Split(',').Length == 1 && r.Profiles.Equals("Private", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Older Jellyfin rules HashBoard replaces with its own: port rules with Jellyfin in the name, made by hand or by an
    /// earlier script. Never HashBoard's own, and never Windows' per-program rules (made when Jellyfin was first allowed).
    /// </summary>
    public static List<FirewallRule> OldRules(IEnumerable<FirewallRule> rules) => rules
        .Where(r => !r.Name.StartsWith(RulePrefix, StringComparison.Ordinal) && IsIn(r) && IsAllow(r) && IsAny(r.Program)
                    && r.Name.Contains("jellyfin", StringComparison.OrdinalIgnoreCase))
        .ToList();

    /// <summary>Rules that let devices on a public network (a café, a hotel) reach Jellyfin.</summary>
    public static List<string> Exposures(IEnumerable<FirewallRule> rules, int port)
    {
        var list = new List<string>();
        foreach (var r in rules.Where(r => r.Enabled && IsIn(r) && IsAllow(r) && Has(r.Profiles, "Public")))
        {
            bool jellyfin = r.Program.Contains("jellyfin", StringComparison.OrdinalIgnoreCase)
                || Ports(r.LocalPort).Contains(port) || (r.Name.Contains("jellyfin", StringComparison.OrdinalIgnoreCase) && !IsAny(r.LocalPort));
            if (!jellyfin) continue;
            bool tailnetOnly = r.RemoteIp.Split(',').All(a => a.Trim().StartsWith("100.64.0.0/") || a.Trim().StartsWith("fd7a:115c:a1e0", StringComparison.OrdinalIgnoreCase));
            if (tailnetOnly) continue;
            list.Add($"\"{r.Name}\" lets {(IsAny(r.RemoteIp) ? "anyone who can reach this PC" : "other devices on the same network")} in on public networks too (cafés, hotels)");
        }
        return list.Distinct().ToList();
    }

    static bool IsIn(FirewallRule r) => r.Direction.Equals("In", StringComparison.OrdinalIgnoreCase);
    static bool IsAllow(FirewallRule r) => r.Action.Equals("Allow", StringComparison.OrdinalIgnoreCase);
    static bool IsAny(string v) => v.Trim().Length == 0 || v.Trim().Equals("Any", StringComparison.OrdinalIgnoreCase);
    static bool Has(string list, string item) => list.Split(',').Any(x => x.Trim().Equals(item, StringComparison.OrdinalIgnoreCase));
    static List<int> Ports(string v) => v.Split(',').Select(p => int.TryParse(p.Trim(), out var n) ? n : -1).Where(n => n > 0).ToList();

    /// <summary>
    /// Reads "netsh advfirewall firewall show rule name=all dir=in verbose" (English Windows). netsh can be read without
    /// admin rights, unlike Get-NetFirewallRule.
    /// </summary>
    public static List<FirewallRule> ParseNetsh(string text)
    {
        var list = new List<FirewallRule>();
        Dictionary<string, string>? cur = null;
        void Flush()
        {
            if (cur == null || !cur.TryGetValue("Rule Name", out var name)) return;
            string V(string k) => cur.TryGetValue(k, out var v) ? v : "";
            list.Add(new FirewallRule(name, V("Enabled").Equals("Yes", StringComparison.OrdinalIgnoreCase), V("Direction"), V("Profiles"),
                V("RemoteIP"), V("Protocol"), V("LocalPort"), V("Action"), V("Program").Length > 0 ? V("Program") : "Any", V("Grouping")));
        }
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            int colon = raw.IndexOf(':');
            if (colon <= 0) continue;
            string key = raw[..colon].Trim(), value = raw[(colon + 1)..].Trim();
            if (key == "Rule Name") { Flush(); cur = new() { ["Rule Name"] = value }; }
            else if (cur != null && key.Length < 30) cur[key] = value;
        }
        Flush();
        return list;
    }

    /// <summary>The rules that matter for Jellyfin: its ports, its program, or Jellyfin in the name.</summary>
    public static List<FirewallRule> Relevant(IEnumerable<FirewallRule> rules, int port) => rules.Where(r =>
        r.Name.Contains("jellyfin", StringComparison.OrdinalIgnoreCase) || r.Program.Contains("jellyfin", StringComparison.OrdinalIgnoreCase)
        || Ports(r.LocalPort).Any(p => p == port || p == DiscoveryPort || p == DlnaPort)).ToList();

    /// <summary>The program in a service's command line (quoted or not).</summary>
    public static string? ExeFromCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0) return null;
        if (command[0] == '"') { int end = command.IndexOf('"', 1); return end > 1 ? command[1..end] : null; }
        var m = Regex.Match(command, @"^(.+?\.exe)(\s|$)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : command.Split(' ')[0];
    }

    /// <summary>A --name value from a command line ("--datadir D:/x" or --datadir "D:\a b").</summary>
    public static string? Option(string command, string name)
    {
        var m = Regex.Match(command, $@"--{Regex.Escape(name)}(?:=|\s+)(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
    }

    /// <summary>Jellyfin's HTTP port from its config\network.xml, or 8096.</summary>
    public static int PortFromNetworkXml(string? xml)
    {
        var m = xml == null ? null : Regex.Match(xml, @"<InternalHttpPort>\s*(\d{2,5})\s*</InternalHttpPort>");
        return m is { Success: true } && int.TryParse(m.Groups[1].Value, out var p) && p is > 0 and < 65536 ? p : 8096;
    }

    public static JellyfinInfo? ParsePublicInfo(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            bool wizard = !r.TryGetProperty("StartupWizardCompleted", out var w) || w.ValueKind != JsonValueKind.False;
            return new JellyfinInfo(S("ServerName"), S("Version"), wizard);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>"tailscale status --json": running and signed in, this PC's name and address on the tailnet.</summary>
    public static TailscaleState ParseTailscale(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string state = r.TryGetProperty("BackendState", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
            string dns = "", ip = "";
            if (r.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object)
            {
                if (self.TryGetProperty("DNSName", out var d) && d.ValueKind == JsonValueKind.String) dns = (d.GetString() ?? "").TrimEnd('.');
                if (self.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array)
                    ip = ips.EnumerateArray().Select(x => x.GetString() ?? "").FirstOrDefault(x => x.Contains('.')) ?? "";
            }
            bool running = state == "Running";
            string problem = running ? "" : state switch
            {
                "NeedsLogin" => "it isn't signed in",
                "Stopped" => "it is switched off",
                "Starting" => "it is still starting",
                "" => "it didn't say how it is",
                _ => $"it says \"{state}\"",
            };
            return new TailscaleState(true, running, dns, ip, problem);
        }
        catch (JsonException) { return new TailscaleState(true, false, "", "", "its answer couldn't be read"); }
    }

    /// <summary>Get-NetConnectionProfile as JSON (one object or a list).</summary>
    public static List<NetProfile> ParseProfiles(string json)
    {
        var list = new List<NetProfile>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new List<JsonElement> { doc.RootElement };
            foreach (var e in items.Where(e => e.ValueKind == JsonValueKind.Object))
            {
                string S(string k) => e.TryGetProperty(k, out var v) ? v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString() ?? "",
                    JsonValueKind.Number => v.GetRawText(),
                    _ => "",
                } : "";
                // NetworkCategory comes as a name (Private/Public/DomainAuthenticated) or as a number (0 public, 1 private, 2 domain)
                string cat = S("NetworkCategory") switch { "0" => "Public", "1" => "Private", "2" => "DomainAuthenticated", var c => c };
                list.Add(new NetProfile(S("Name"), S("InterfaceAlias"), int.TryParse(S("InterfaceIndex"), out var i) ? i : 0, cat));
            }
        }
        catch (JsonException) { }
        return list;
    }

    /// <summary>A PowerShell single-quoted string.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>What the one elevated script would do, given the checks. Tailscale's own adapter is never made private by HashBoard.</summary>
    public static List<AdminStep> AdminSteps(MediaReport r, bool tidyOld, IEnumerable<int> makePrivate)
    {
        var steps = new List<AdminStep>();
        if (tidyOld)
            foreach (var name in OldRules(r.Rules).Select(x => x.Name).Distinct())
                steps.Add(new($"Remove the older firewall rule \"{name}\"",
                    $"$inbound | Where-Object {{ $_.DisplayName -eq {Quote(name)} }} | Remove-NetFirewallRule"));
        foreach (var spec in WantedRules(r.Port).Where(s => !Present(s, r.Rules)))
        {
            string remote = spec.Tailnet ? $"@({Quote(TailnetV4)}, {Quote(TailnetV6)})" : "'LocalSubnet'";
            string profile = spec.Tailnet ? "Any" : "Private";
            steps.Add(new($"Add the firewall rule \"{spec.Name}\" ({spec.Protocol} {spec.Port}, {spec.Why})",
                $"$inbound | Where-Object {{ $_.DisplayName -eq {Quote(spec.Name)} }} | Remove-NetFirewallRule; "
                + $"New-NetFirewallRule -DisplayName {Quote(spec.Name)} -Group {Quote(Group)} -Description {Quote("Made by HashBoard's media setup: " + spec.Why + ".")} "
                + $"-Direction Inbound -Action Allow -Protocol {spec.Protocol} -LocalPort {spec.Port} -RemoteAddress {remote} -Profile {profile} | Out-Null"));
        }
        foreach (var old in r.OldStartups)
        {
            var (kind, name) = (old.Split(':', 2)[0], old.Split(':', 2).ElementAtOrDefault(1) ?? "");
            if (name.Length == 0) continue;
            if (kind == "task")
                steps.Add(new($"Remove the old start-up task \"{name}\" (HashBoard starts Jellyfin now)",
                    $"Unregister-ScheduledTask -TaskName {Quote(name)} -Confirm:$false"));
            else if (kind == "service")
                steps.Add(new($"Remove the old Windows service \"{name}\" (HashBoard starts Jellyfin now)",
                    $"Stop-Service -Name {Quote(name)} -Force -ErrorAction SilentlyContinue; & sc.exe delete {Quote(name)} | Out-Null; if ($LASTEXITCODE -ne 0) {{ throw \"sc.exe delete said $LASTEXITCODE\" }}"));
        }
        foreach (var idx in makePrivate.Distinct())
        {
            var net = r.Networks.FirstOrDefault(n => n.Index == idx);
            if (net == null || !net.IsPublic || net.Alias.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)) continue;
            steps.Add(new($"Make \"{net.Name}\" ({net.Alias}) a private (home) network",
                $"Set-NetConnectionProfile -InterfaceIndex {net.Index} -NetworkCategory Private"));
        }
        return steps;
    }

    /// <summary>
    /// The script run once with admin rights (Windows asks first). Each step is tried on its own and reported as
    /// "OK   what" or "FAIL what: why" in the result file, which HashBoard reads afterwards.
    /// </summary>
    public static string AdminScript(IReadOnlyList<AdminStep> steps, string resultPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# HashBoard media setup: runs once with admin rights, after the Windows prompt.");
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("$log = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("function Step([string]$What, [scriptblock]$Do) { try { & $Do; $log.Add('OK   ' + $What) } catch { $log.Add('FAIL ' + $What + ': ' + $_.Exception.Message) } }");
        sb.AppendLine("$inbound = @(Get-NetFirewallRule -Direction Inbound -ErrorAction SilentlyContinue)");
        foreach (var s in steps) sb.AppendLine($"Step {Quote(s.What)} {{ {s.Script} }}");
        sb.AppendLine($"[IO.File]::WriteAllLines({Quote(resultPath)}, $log)");
        return sb.ToString();
    }

    /// <summary>powershell.exe -EncodedCommand takes the script as base64 of UTF-16: no script file to tamper with.</summary>
    public static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    /// <summary>The checks in words, in order, with what can be done about each (the window and hb media status both use this).</summary>
    public static List<MediaRow> Rows(MediaReport r)
    {
        var rows = new List<MediaRow>();
        string port = r.Port.ToString();

        if (r.JellyfinExe != null) rows.Add(new(SetupState.Ok, "Jellyfin is installed", r.JellyfinExe));
        else rows.Add(new(SetupState.Bad, "Jellyfin isn't installed",
            "Get the Windows download (the portable .zip) from jellyfin.org, then install it from the file here. HashBoard unpacks it and runs it.",
            MediaAction.GetJellyfin, MediaAction.InstallZip));

        if (r.ServiceName == null)
            rows.Add(r.JellyfinExe != null
                ? new(SetupState.Bad, "HashBoard doesn't run Jellyfin yet", "Set it up as a HashBoard service: it starts with HashBoard and shows on the Services page.", MediaAction.SetUpService)
                : new(SetupState.Info, "HashBoard will run Jellyfin", "Once it is installed, as a service that starts with HashBoard."));
        else if (!r.ServiceAutoStart)
            rows.Add(new(SetupState.Warn, $"HashBoard runs Jellyfin (\"{r.ServiceName}\") only when started by hand", "Let it start with HashBoard, so it is there after a restart.", MediaAction.AutoStartService));
        else if (!r.ServiceRunning)
            rows.Add(new(SetupState.Warn, $"HashBoard runs Jellyfin (\"{r.ServiceName}\"), but it is stopped", "Start it.", MediaAction.StartService));
        else rows.Add(new(SetupState.Ok, $"HashBoard runs Jellyfin (\"{r.ServiceName}\") and starts it with HashBoard", "Stop, start or restart it on the Services page."));

        if (r.Answer is { } a)
            rows.Add(a.WizardDone
                ? new(SetupState.Ok, $"Jellyfin answers on port {port}", $"\"{a.ServerName}\", version {a.Version}.")
                : new(SetupState.Warn, "Jellyfin's first-run setup isn't finished", "Open it to make your own admin user and add your libraries (Movies, TV, ...). HashBoard never sees that password.", MediaAction.OpenJellyfin));
        else rows.Add(new(SetupState.Bad, $"Jellyfin doesn't answer on port {port}",
            r.ServiceRunning ? "It may still be starting: check again in a minute. Its log is on the Services page." : "It isn't running."));

        rows.Add(r.OldStartups.Count == 0
            ? new(SetupState.Ok, "Nothing else starts Jellyfin", "No old start-up task or Windows service to fight HashBoard for its port.")
            : new(SetupState.Warn, "Something else also starts Jellyfin: " + string.Join(", ", r.OldStartups.Select(o => o.Replace("task:", "the task ").Replace("service:", "the service "))),
                "It would fight HashBoard for the port. Removing it is in the Windows-prompt list."));

        rows.Add(r.HashBoardAtSignIn
            ? new(SetupState.Ok, "HashBoard starts when you sign in", "So Jellyfin is back after a restart, as soon as you have signed in.")
            : new(SetupState.Warn, "HashBoard doesn't start when you sign in", "After a restart Jellyfin would stay off until you open HashBoard.", MediaAction.TurnOnSignIn));

        var lan = r.Networks.Where(n => !n.Alias.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)).ToList();
        var pub = lan.Where(n => n.IsPublic).ToList();
        if (pub.Count > 0)
            rows.Add(new(SetupState.Warn, string.Join(", ", pub.Select(n => $"\"{n.Name}\" ({n.Alias})")) + (pub.Count == 1 ? " is a public network" : " are public networks"),
                "Windows keeps devices on public networks out, so the TVs can't reach Jellyfin. If it is your home network, tick it in the Windows-prompt list to make it private."));
        else if (lan.Count > 0)
            rows.Add(new(SetupState.Ok, "Your network is a private (home) network", string.Join(", ", lan.Select(n => $"{n.Name} ({n.Alias})"))));

        var wanted = WantedRules(r.Port);
        if (!r.FirewallRead)
            rows.Add(new(SetupState.Warn, "HashBoard couldn't read the firewall rules", "netsh didn't answer as expected (it reads English Windows). The rules can still be added."));
        var home = wanted.Where(s => !s.Tailnet).ToList();
        var missingHome = home.Where(s => !Present(s, r.Rules)).ToList();
        rows.Add(missingHome.Count == 0
            ? new(SetupState.Ok, "The firewall lets in your home network", $"Jellyfin (TCP {port}), app discovery (UDP {DiscoveryPort}) and DLNA (UDP {DlnaPort}), from your own network, on private networks only.")
            : new(SetupState.Bad, "The firewall isn't set up for your home network yet", "Missing: " + string.Join("; ", missingHome.Select(s => $"{s.Protocol} {s.Port} ({s.Why})")) + ". It is in the Windows-prompt list."));
        var tail = wanted.First(s => s.Tailnet);
        rows.Add(Present(tail, r.Rules)
            ? new(SetupState.Ok, "The firewall lets in your own devices over Tailscale", $"TCP {port}, from your tailnet only (100.64.0.0/10), on any network.")
            : new(SetupState.Bad, "The firewall doesn't let in your devices over Tailscale yet", "It is in the Windows-prompt list."));

        var oldNames = OldRules(r.Rules).Select(o => o.Name).Distinct().ToList();
        var exposed = Exposures(r.Rules, r.Port);
        if (oldNames.Count > 0 || exposed.Count > 0)
        {
            var said = new List<string>(exposed);
            if (oldNames.Count > 0)
                said.Add(oldNames.Count == 1 ? "HashBoard's rules replace it: removing it is in the Windows-prompt list"
                    : "HashBoard's rules replace " + string.Join(", ", oldNames.Select(n => $"\"{n}\"")) + ": removing them is in the Windows-prompt list");
            rows.Add(new(exposed.Count > 0 ? SetupState.Warn : SetupState.Info,
                oldNames.Count == 1 ? $"An older Jellyfin firewall rule to tidy away: \"{oldNames[0]}\""
                    : oldNames.Count > 1 ? $"{oldNames.Count} older Jellyfin firewall rules to tidy away" : "A firewall rule opens Jellyfin wider than needed",
                string.Join(". ", said) + "."));
        }

        var ts = r.Tailscale;
        if (!ts.Installed) rows.Add(new(SetupState.Bad, "Tailscale isn't installed", "It is how your own phones and tablets reach Jellyfin away from home, without opening anything to the internet.", MediaAction.GetTailscale));
        else if (!ts.Running) rows.Add(new(SetupState.Warn, $"Tailscale is installed, but {ts.Problem}", "Open it and sign in.", MediaAction.OpenTailscale));
        else rows.Add(new(SetupState.Ok, "Tailscale is on", $"This PC is {ts.DnsName} ({ts.Ip}) on your tailnet."));
        return rows;
    }

    /// <summary>The addresses phones and TVs use: at home, and anywhere over Tailscale.</summary>
    public static (List<string> Home, List<string> Anywhere) Addresses(MediaReport r)
    {
        var home = r.LanAddresses.Select(ip => $"http://{ip}:{r.Port}").ToList();
        var anywhere = new List<string>();
        if (r.Tailscale.Running)
        {
            if (r.Tailscale.DnsName.Length > 0) anywhere.Add($"http://{r.Tailscale.DnsName}:{r.Port}");
            if (r.Tailscale.Ip.Length > 0) anywhere.Add($"http://{r.Tailscale.Ip}:{r.Port}");
        }
        return (home, anywhere);
    }
}

public enum SetupState { Ok, Warn, Bad, Info }

public enum MediaAction { GetJellyfin, InstallZip, SetUpService, AutoStartService, StartService, OpenJellyfin, TurnOnSignIn, GetTailscale, OpenTailscale }

public sealed record MediaRow(SetupState State, string Title, string Detail, params MediaAction[] Actions);
