using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HashBoard.Core;

// The door in front of every service page shared on the tailnet: only devices paired with HashBoard get through.
// Tailscale sends the page's HTTPS port to a door on 127.0.0.1, the door asks DeviceGate.Decide, and only then passes
// the request on to the service. A device is known by its own tailnet address, which HashBoard learns when the device
// uses the dashboard with its key: so pairing once is enough for every page, in every browser and installed app on it.

/// <summary>A request's or reply's first line and headers, as they came. Repeated headers are kept.</summary>
public sealed class RawHead
{
    public string First { get; init; } = "";
    public List<(string Name, string Value)> Fields { get; } = new();

    public string? Last(string name) => Fields.LastOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Name: not null } f ? f.Value : null;
    public void Drop(params string[] names) => Fields.RemoveAll(f => names.Contains(f.Name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Everything before the blank line. Null if it isn't HTTP.</summary>
    public static RawHead? Parse(string head)
    {
        var lines = head.Split("\r\n");
        if (!lines[0].Contains("HTTP/1.", StringComparison.Ordinal)) return null;
        var h = new RawHead { First = lines[0] };
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) break;
            int colon = line.IndexOf(':');
            if (colon <= 0 || char.IsWhiteSpace(line[0])) return null;
            h.Fields.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return h;
    }

    public byte[] ToBytes()
    {
        var sb = new StringBuilder(First).Append("\r\n");
        foreach (var (n, v) in Fields) sb.Append(n).Append(": ").Append(v).Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.Append("\r\n").ToString());
    }

    public string Method => First.Split(' ')[0];
    public int Status => First.Split(' ') is { Length: > 1 } p && int.TryParse(p[1], out var s) ? s : 0;
    public bool IsUpgrade => Last("Upgrade") is { Length: > 0 };
}

public enum GateAnswer { Allow, NotPaired, OtherSite }

public static class DeviceGate
{
    /// <summary>Where the door for a service on this port listens (127.0.0.1 only).</summary>
    public static int DoorPort(int servicePort) => servicePort <= 45000 ? servicePort + 20000 : servicePort - 20000;

    /// <summary>
    /// The device's tailnet address as Tailscale reports it. Tailscale replaces whatever the device itself claimed; if
    /// there is ever a list, the last one is the one Tailscale added.
    /// </summary>
    public static string? DeviceAddress(string? forwardedFor)
    {
        var last = (forwardedFor ?? "").Split(',')[^1].Trim();
        return IPAddress.TryParse(last, out var ip) && ServiceRules.IsTailscaleAddress(ip) ? Clean(ip) : null;
    }

    static string Clean(IPAddress ip) => (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

    /// <summary>This PC's own tailnet addresses: its own browser may open its own pages.</summary>
    public static HashSet<string> OwnAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address).Where(ServiceRules.IsTailscaleAddress).Select(Clean).ToHashSet();
        }
        catch (NetworkInformationException) { return new(); }
    }

    public static GateAnswer Decide(RawHead req, Func<string, bool> paired)
    {
        if (DeviceAddress(req.Last("X-Forwarded-For")) is not string address || !paired(address)) return GateAnswer.NotPaired;
        // The device is trusted, but not every web page open on it: another site can't change things here through it.
        bool changes = req.Method is not ("GET" or "HEAD" or "OPTIONS") || req.IsUpgrade;
        if (changes && req.Last("Origin") is string origin)
        {
            var host = req.Last("Host") ?? "";
            if (!origin.Equals("https://" + host, StringComparison.OrdinalIgnoreCase)) return GateAnswer.OtherSite;
        }
        return GateAnswer.Allow;
    }

    /// <summary>Where "tailscale serve status --json" says HTTPS on this port goes, or null.</summary>
    public static string? ServeTarget(string json, int port)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Web", out var web)) return null;
            foreach (var site in web.EnumerateObject())
                if (site.Name.EndsWith($":{port}", StringComparison.Ordinal) && site.Value.TryGetProperty("Handlers", out var h)
                    && h.TryGetProperty("/", out var root) && root.TryGetProperty("Proxy", out var proxy)) return proxy.GetString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return null;
    }

    /// <summary>What a device that isn't paired sees instead of the service: where to pair, and nothing about the service.</summary>
    public static string LockedPage(string? host, int dashboardPort)
    {
        var name = (host ?? "").Split(':')[0];
        bool ok = name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
        string link = ok ? $"<a href=\"https://{name}:{dashboardPort}/\">Open HashBoard</a>" : "";
        return "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Pair with HashBoard</title>"
            + "<style>body{margin:0;min-height:100vh;display:grid;place-items:center;background:#0E1116;color:#E6EDF3;font:17px/1.5 system-ui,sans-serif}"
            + "main{max-width:26rem;padding:2rem}h1{font-size:1.4rem;margin:0 0 .6rem}a{display:inline-block;margin-top:1rem;padding:.7rem 1.2rem;border-radius:.6rem;background:#2F81F7;color:#fff;text-decoration:none}</style>"
            + "<main><h1>This device isn't paired</h1><p>This page opens on devices paired with HashBoard.</p>"
            + "<p>Already paired? Open HashBoard on this device once, then come back. If not, open Settings &gt; Phone on the PC and scan the code.</p>" + link + "</main></html>";
    }
}

/// <summary>
/// One door: listens on 127.0.0.1, answers one request per connection. Connections are never reused, because Tailscale
/// would send another device's request down the same one.
/// </summary>
public sealed class DeviceDoor : IDisposable
{
    const int MaxHead = 64 * 1024;
    readonly Func<RawHead, GateAnswer> _decide;
    readonly Func<string?, string> _locked;
    readonly TcpListener _listener;
    readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public int ServicePort { get; }

    /// <summary>Opens the door (throws SocketException if the port is taken). Port 0 picks a free one.</summary>
    public DeviceDoor(int port, int servicePort, Func<RawHead, GateAnswer> decide, Func<string?, string> lockedPage)
    {
        (ServicePort, _decide, _locked) = (servicePort, decide, lockedPage);
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Accept();
    }

    async Task Accept()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (SocketException) when (!_cts.IsCancellationRequested) { continue; }
            catch { return; }
            _ = Task.Run(() => Serve(c));
        }
    }

    async Task Serve(TcpClient device)
    {
        using var _ = device;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        try
        {
            var front = new Wire(device.GetStream());
            using var early = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            early.CancelAfter(TimeSpan.FromSeconds(15));
            var req = await front.ReadHead(early.Token);
            if (req == null) { await Say(front, 400, "Bad Request", "text/plain", "Not served.", stop.Token); return; }
            var answer = _decide(req);
            if (answer == GateAnswer.NotPaired) { await Say(front, 403, "Forbidden", "text/html", _locked(req.Last("Host")), stop.Token); return; }
            if (answer == GateAnswer.OtherSite) { await Say(front, 403, "Forbidden", "text/plain", "Another website can't do that here.", stop.Token); return; }

            using var service = new TcpClient();
            try { await service.ConnectAsync(IPAddress.Loopback, ServicePort, early.Token); }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            { await Say(front, 502, "Bad Gateway", "text/plain", "This service isn't running. Start it in HashBoard.", stop.Token); return; }
            var back = new Wire(service.GetStream());

            if (!req.IsUpgrade) OneAnswer(req);
            await back.Stream.WriteAsync(req.ToBytes(), stop.Token);
            // What the device sends goes on to the service while the service answers. When the device goes away, so does this.
            var sending = Task.Run(async () =>
            {
                try { await front.CopyRest(back.Stream, stop.Token); } catch (Exception ex) when (Gone(ex)) { }
                try { stop.Cancel(); } catch (ObjectDisposedException) { }
            });

            RawHead? reply;
            do
            {
                reply = await back.ReadHead(stop.Token);
                if (reply == null) { await Say(front, 502, "Bad Gateway", "text/plain", "The service gave no proper answer.", stop.Token); return; }
                if (reply.Status is < 100 or >= 200) OneAnswer(reply);
                await front.Stream.WriteAsync(reply.ToBytes(), stop.Token);
            }
            while (reply.Status is >= 100 and < 200 and not 101);       // "100 Continue": the real answer is still to come
            await back.CopyRest(front.Stream, stop.Token);
        }
        catch (Exception ex) when (Gone(ex)) { }
        finally { stop.Cancel(); }
    }

    static bool Gone(Exception ex) => ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException;

    static void OneAnswer(RawHead h)
    {
        h.Drop("Connection", "Keep-Alive", "Proxy-Connection");
        h.Fields.Add(("Connection", "close"));
    }

    static async Task Say(Wire to, int status, string reason, string type, string text, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(text);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n"
            + "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await to.Stream.WriteAsync(Encoding.ASCII.GetBytes(head).Concat(body).ToArray(), ct);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
    }

    /// <summary>A connection that is read a head at a time, keeping what came after it.</summary>
    sealed class Wire(NetworkStream stream)
    {
        readonly byte[] _buf = new byte[MaxHead];
        int _have;
        public NetworkStream Stream => stream;

        public async Task<RawHead?> ReadHead(CancellationToken ct)
        {
            int end;
            while ((end = _buf.AsSpan(0, _have).IndexOf("\r\n\r\n"u8)) < 0)
            {
                if (_have == _buf.Length) return null;
                int n = await stream.ReadAsync(_buf.AsMemory(_have), ct);
                if (n == 0) return null;
                _have += n;
            }
            var head = RawHead.Parse(Encoding.Latin1.GetString(_buf, 0, end));
            _have -= end + 4;
            Buffer.BlockCopy(_buf, end + 4, _buf, 0, _have);
            return head;
        }

        public async Task CopyRest(Stream to, CancellationToken ct)
        {
            if (_have > 0) { await to.WriteAsync(_buf.AsMemory(0, _have), ct); _have = 0; }
            await stream.CopyToAsync(to, ct);
        }
    }
}
