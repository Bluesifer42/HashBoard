using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// The Media page's live numbers, from what Windows already counts: this PC's network traffic (home network and
/// Tailscale apart; all programs, not Jellyfin alone) and the CPU and memory of Jellyfin and its converter (ffmpeg).
/// Each reading is the change since the last one. Nothing is changed and nothing is sent anywhere.
/// </summary>
public sealed class MediaMeters
{
    public sealed record Net(string Name, double UpPerSecond, double DownPerSecond);
    public sealed record Load(string Name, double CpuPercent, long MemoryBytes, int Count);

    DateTime? _netAt;
    readonly Dictionary<string, (long Sent, long Received)> _net = new();
    readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> _cpu = new();

    /// <summary>Upload and download per second since the last reading: home network, Tailscale. Empty on the first reading.</summary>
    public List<Net> Network()
    {
        var now = DateTime.UtcNow;
        var totals = new Dictionary<string, (long Sent, long Received)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                string group;
                if (d.Contains("tailscale")) group = "Tailscale";
                else if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                         || new[] { "virtualbox", "vmware", "hyper-v", "vethernet", "wsl", "docker", "bluetooth" }.Any(d.Contains)) continue;
                else if (!ni.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any))) continue;
                else group = "Home network";
                var s = ni.GetIPStatistics();
                totals[group] = totals.TryGetValue(group, out var t) ? (t.Sent + s.BytesSent, t.Received + s.BytesReceived) : (s.BytesSent, s.BytesReceived);
            }
        }
        catch (NetworkInformationException) { return new(); }
        var list = new List<Net>();
        if (_netAt is DateTime before && (now - before).TotalSeconds > 0.2)
        {
            double secs = (now - before).TotalSeconds;
            foreach (var (group, t) in totals.OrderBy(kv => kv.Key == "Tailscale"))
                if (_net.TryGetValue(group, out var was))
                    list.Add(new Net(group, Math.Max(0, t.Sent - was.Sent) / secs, Math.Max(0, t.Received - was.Received) / secs));
        }
        _net.Clear();
        foreach (var kv in totals) _net[kv.Key] = kv.Value;
        _netAt = now;
        return list;
    }

    /// <summary>Jellyfin's own CPU and memory, and its converter's while one runs (ffmpeg from Jellyfin's folder only).</summary>
    public List<Load> Processes()
    {
        var now = DateTime.UtcNow;
        var seen = new HashSet<int>();
        var list = new List<Load>();
        foreach (var (label, name, mustBeJellyfins) in new[] { ("Jellyfin", "jellyfin", false), ("Converting (ffmpeg)", "ffmpeg", true) })
        {
            double cpu = 0; long mem = 0; int count = 0;
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (mustBeJellyfins && !(p.MainModule?.FileName ?? "").Contains("jellyfin", StringComparison.OrdinalIgnoreCase)) continue;
                    var used = p.TotalProcessorTime;
                    if (_cpu.TryGetValue(p.Id, out var was) && (now - was.At).TotalSeconds > 0.2)
                        cpu += (used - was.Cpu).TotalSeconds / (now - was.At).TotalSeconds / Environment.ProcessorCount * 100;
                    _cpu[p.Id] = (used, now);
                    seen.Add(p.Id);
                    mem += p.WorkingSet64;
                    count++;
                }
                catch (Exception) { /* it ended, or isn't ours to look at */ }
                finally { p.Dispose(); }
            }
            if (count > 0) list.Add(new Load(label, Math.Clamp(cpu, 0, 100), mem, count));
        }
        foreach (var gone in _cpu.Keys.Where(k => !seen.Contains(k)).ToList()) _cpu.Remove(gone);
        return list;
    }

    /// <summary>A folder's size and number of files (skips what it can't read). Can take a while for a big library: run it off the UI thread.</summary>
    public static (long Bytes, int Files, bool Exists) FolderSize(string folder, CancellationToken stop)
    {
        if (!Directory.Exists(folder)) return (0, 0, false);
        long bytes = 0; int files = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                if (stop.IsCancellationRequested) break;
                bytes += f.Length;
                files++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (bytes, files, true);
    }

    /// <summary>Free and total space on the drive a folder is on, or null.</summary>
    public static (long Free, long Total)? Drive(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return null;
            var d = new DriveInfo(root);
            return d.IsReady ? (d.AvailableFreeSpace, d.TotalSize) : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}
