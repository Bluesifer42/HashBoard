using System.IO;
using System.Net.Sockets;
using HashBoard.Core;

namespace HashBoard.Services;

/// <summary>
/// The doors in front of the service pages shared on the tailnet (DeviceGate): one per service with "HTTPS on the
/// tailnet". Tailscale sends each page's port to its door, never straight to the service, so only devices paired with
/// HashBoard get in. When HashBoard is closed the doors are too: the pages are then closed to other devices, and the
/// services themselves carry on.
/// </summary>
public sealed class TailnetDoors(AppHost host) : IDisposable
{
    readonly Dictionary<int, DeviceDoor> _doors = new();
    readonly HashSet<int> _failed = new();
    CancellationTokenSource? _cts;

    /// <summary>Only the owner's own copy has doors: a test copy must not touch his Tailscale setup.</summary>
    public void Start()
    {
        if (_cts != null || !AppPaths.IsRealCopy) return;
        _cts = new CancellationTokenSource();
        host.Services.Changed += Sync;
        Sync();
        _ = KeepPointed(_cts.Token);
    }

    int[] Ports() => host.Services.Items.Where(i => i.Def.TailnetHttps).Select(i => ServiceRules.Port(i.Def)).Where(p => p > 0).Distinct().ToArray();

    void Sync()
    {
        if (_cts == null) return;
        var want = Ports();
        foreach (var gone in _doors.Keys.Except(want).ToList()) { _doors[gone].Dispose(); _doors.Remove(gone); }
        foreach (var port in want) Open(port);
    }

    /// <summary>Opens the door for a service on this port, if it isn't open. Returns why not, or null.</summary>
    public string? Open(int port)
    {
        if (_cts == null) return "This copy of HashBoard doesn't share pages on the tailnet.";
        if (_doors.ContainsKey(port)) return null;
        int at = DeviceGate.DoorPort(port);
        try
        {
            _doors[port] = new DeviceDoor(at, port, Decide, h => DeviceGate.LockedPage(h, host.Settings.Phone.Port));
            _failed.Remove(port);
            Log.Write($"door open for port {port} (127.0.0.1:{at}): paired devices only");
            return null;
        }
        catch (SocketException ex)
        {
            if (_failed.Add(port)) Log.Write($"door for port {port} could not open: port {at} is in use ({ex.SocketErrorCode})");
            return $"Port {at} is already in use on this PC, and HashBoard needs it to check who is opening the page.";
        }
    }

    // Asked on the doors' own threads, so it reads snapshots only.
    volatile HashSet<string> _own = new();
    DateTime _ownAt;

    GateAnswer Decide(RawHead req) => DeviceGate.Decide(req, address =>
    {
        if (host.Phone.PairedAddresses.Contains(address)) return true;
        if (DateTime.UtcNow - _ownAt > TimeSpan.FromMinutes(1)) { _own = DeviceGate.OwnAddresses(); _ownAt = DateTime.UtcNow; }
        return _own.Contains(address);
    });

    /// <summary>
    /// Pages shared before HashBoard had doors go straight to their service: they are moved to their door. Checked again
    /// now and then, as Tailscale may not be up yet when HashBoard starts.
    /// </summary>
    async Task KeepPointed(CancellationToken ct)
    {
        try
        {
            for (int round = 0; ; round++)
            {
                var ports = _doors.Keys.ToArray();
                await Task.Run(() =>
                {
                    foreach (var port in ports)
                    {
                        if (Tailscale.Target(port)?.TrimEnd('/') is not string at || (at != $"http://127.0.0.1:{port}" && at != $"http://localhost:{port}")) continue;
                        var (ok, text) = Tailscale.ServeOn(port, DeviceGate.DoorPort(port));
                        Log.Write($"port {port} on the tailnet now goes through its door: " + (ok ? "done" : "failed: " + text));
                    }
                }, ct);
                await Task.Delay(TimeSpan.FromMinutes(round < 5 ? 1 : 30), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (_cts != null) host.Services.Changed -= Sync;
        _cts?.Cancel();
        _cts = null;
        foreach (var d in _doors.Values) d.Dispose();
        _doors.Clear();
    }
}
