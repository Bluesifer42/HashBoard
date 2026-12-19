using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace HashBoard.Core;

/// <summary>Where VPN connections leave from: the VPN adapter's own IPv4 address, and the DNS servers it was given.</summary>
public sealed record VpnRoute(IPAddress Local, IReadOnlyList<IPAddress> Dns, string Adapter);

/// <summary>One program using the VPN route, as the VPN page lists it.</summary>
public sealed record VpnUser(string Name, int Open, long Connections, long BytesUp, long BytesDown, DateTime LastUsed);

/// <summary>
/// The VPN route: a SOCKS5 proxy on this PC (127.0.0.1 only) that sends each connection out through the VPN and nowhere
/// else. A program that needs the VPN (Jackett, a grab, a module) points its proxy setting at it; nothing else on the PC
/// is affected, and HashBoard's own traffic doesn't go through the VPN.
///   * Each outgoing connection is tied to the VPN adapter's own address, so it can only leave through the tunnel.
///   * Names are looked up by the VPN's DNS server, through the tunnel, so the home connection never sees where it goes.
///   * When the VPN is off it is asked for (automatic mode switches it on) and the connection waits; if the VPN can't
///     come up the connection is refused, never sent the other way.
///   * Only the internet: addresses on this PC, the home network or the tailnet are refused.
/// SOCKS5 CONNECT to IPv4 addresses or names (no IPv6: the tunnel is IPv4). No sign-in, or a user name and anything as
/// the password: the name says who is using it (otherwise the program is looked up from its connection).
/// </summary>
public sealed class VpnGate : IDisposable
{
    public const int DefaultPort = 9119;
    const int MaxOpen = 256;
    static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(15);
    static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(30);

    readonly Func<string, CancellationToken, Task<(VpnRoute? Route, string Why)>> _need;
    readonly Action<string> _log;
    readonly ConcurrentDictionary<string, UserCount> _users = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource _stop = new();
    TcpListener? _listener;
    int _open;

    public int Port { get; }
    /// <summary>True once it is listening (another program holding the port keeps it trying every 30 s).</summary>
    public bool Listening { get; private set; }
    public string LastRefusal { get; private set; } = "";
    public DateTime LastRefusalAt { get; private set; }
    public long Refused => Interlocked.Read(ref _refused);
    long _refused;
    readonly Func<TimeSpan?> _upFor;

    /// <summary>A VPN that has only just come up may not carry name lookups or connections for a few seconds: while it
    /// has been up for less than this, a failed lookup or connection is tried again (every second) instead of refused.
    /// Seen 2026-12-19: Jackett's lookups refused in the very second the VPN came back.</summary>
    public TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>The name lookup through the VPN; tests replace it.</summary>
    public Func<string, VpnRoute, CancellationToken, Task<IPAddress?>> Lookup { get; set; } = VpnDns.LookupAsync;

    /// <param name="need">Asked for each connection with who wants it: the route when the VPN is (or comes) up, else
    /// why not. It is where automatic mode switches the VPN on and keeps it on while it is used.</param>
    /// <param name="upFor">How long the VPN has been up (null while it isn't): for Settle.</param>
    public VpnGate(Func<string, CancellationToken, Task<(VpnRoute? Route, string Why)>> need, Action<string> log, int port = DefaultPort,
                   Func<TimeSpan?>? upFor = null)
    {
        _need = need; _log = log; Port = port; _upFor = upFor ?? (() => null);
    }

    /// <summary>Has the VPN only just come up (so a failure may just be it settling)?</summary>
    bool Settling() => _upFor() is TimeSpan t && t < Settle;

    public void Start() => _ = Task.Run(ListenLoop);

    async Task ListenLoop()
    {
        bool said = false;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Server.ExclusiveAddressUse = true;
                _listener.Start(64);
                Listening = true;
                _log($"VPN route listening on 127.0.0.1:{Port}");
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => Serve(client));
                }
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                Listening = false;
                if (!said) { _log($"VPN route: port {Port} is in use by another program; trying again every 30 s"); said = true; }
            }
            catch (Exception ex)
            {
                Listening = false;
                _log($"VPN route stopped listening ({ex.GetType().Name}: {ex.Message}); starting again in 30 s");
            }
            try { _listener?.Stop(); } catch { }
            try { await Task.Delay(TimeSpan.FromSeconds(30), _stop.Token); } catch (OperationCanceledException) { break; }
        }
        Listening = false;
    }

    public IReadOnlyList<VpnUser> Users() =>
        _users.Select(kv => new VpnUser(kv.Key, kv.Value.Open, kv.Value.Total, kv.Value.Up, kv.Value.Down, kv.Value.Last))
              .OrderByDescending(u => u.LastUsed).ToList();

    public int OpenConnections => Volatile.Read(ref _open);

    void Refuse(string who, string why)
    {
        Interlocked.Increment(ref _refused);
        LastRefusal = $"{who}: {why}"; LastRefusalAt = DateTime.Now;
        _log($"VPN route refused {who}: {why}");
    }

    async Task Serve(TcpClient client)
    {
        using var _c = client;
        if (Interlocked.Increment(ref _open) > MaxOpen) { Interlocked.Decrement(ref _open); return; }
        string who = "a program";
        UserCount? count = null;
        try
        {
            client.NoDelay = true;
            var s = client.GetStream();
            using var hs = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            hs.CancelAfter(HandshakeLimit);

            // greeting: no sign-in, or a user name (any password) that says who is using it
            var head = await ReadExact(s, 2, hs.Token);
            if (head[0] != 5) return;
            var methods = await ReadExact(s, head[1], hs.Token);
            string? named = null;
            if (methods.Contains((byte)2))
            {
                await s.WriteAsync(new byte[] { 5, 2 }, hs.Token);
                var v = await ReadExact(s, 2, hs.Token);
                var user = await ReadExact(s, v[1], hs.Token);
                var plen = await ReadExact(s, 1, hs.Token);
                await ReadExact(s, plen[0], hs.Token);
                named = Encoding.UTF8.GetString(user).Trim();
                await s.WriteAsync(new byte[] { 1, 0 }, hs.Token);
            }
            else if (methods.Contains((byte)0)) await s.WriteAsync(new byte[] { 5, 0 }, hs.Token);
            else { await s.WriteAsync(new byte[] { 5, 0xFF }, hs.Token); return; }
            who = UserName(named, client);
            count = _users.GetOrAdd(who, _ => new UserCount());

            // the request: CONNECT to an IPv4 address or a name
            var req = await ReadExact(s, 4, hs.Token);
            if (req[0] != 5) return;
            if (req[1] != 1) { await Reply(s, 7); Refuse(who, "asked for something other than a connection"); return; }
            string? host = null; IPAddress? ip = null;
            switch (req[3])
            {
                case 1: ip = new IPAddress(await ReadExact(s, 4, hs.Token)); break;
                case 3:
                    var len = await ReadExact(s, 1, hs.Token);
                    host = Encoding.ASCII.GetString(await ReadExact(s, len[0], hs.Token)).Trim().TrimEnd('.');
                    if (IPAddress.TryParse(host, out var lit)) { ip = lit; host = null; }
                    break;
                case 4: await ReadExact(s, 16, hs.Token); await Reply(s, 8); Refuse(who, "asked for an IPv6 address (the VPN carries IPv4 only)"); return;
                default: await Reply(s, 8); return;
            }
            int port = BinaryPrimitives.ReadUInt16BigEndian(await ReadExact(s, 2, hs.Token));
            if (ip != null && (ip.AddressFamily != AddressFamily.InterNetwork || !VpnAddress.IsInternet(ip)))
            {
                await Reply(s, 2); Refuse(who, "that address is not on the internet (this PC, the home network or the tailnet)"); return;
            }
            if (host != null && VpnAddress.IsLocalName(host))
            {
                await Reply(s, 2); Refuse(who, $"{host} is not on the internet"); return;
            }

            // the VPN (automatic mode switches it on; this waits for it). Just come up, it gets a few seconds to settle.
            Socket up;
            int tries = 0;
            while (true)
            {
                tries++;
                var (route, why) = await _need(who, _stop.Token);
                if (route == null) { await Reply(s, 3); Refuse(who, why); return; }

                var target = ip;
                if (target == null)
                {
                    var found = await Lookup(host!, route, _stop.Token);
                    if (found == null)
                    {
                        if (Settling()) { await Task.Delay(1000, _stop.Token); continue; }
                        await Reply(s, 4);
                        Refuse(who, $"couldn't find {host} (looked up through the VPN{(tries > 1 ? $", tried {tries} times as it came up" : "")})");
                        return;
                    }
                    if (!VpnAddress.IsInternet(found)) { await Reply(s, 2); Refuse(who, $"{host} points into a private network"); return; }
                    target = found;
                }

                up = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    up.Bind(new IPEndPoint(route.Local, 0));          // out through the tunnel and nowhere else
                    using var cc = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    cc.CancelAfter(ConnectLimit);
                    await up.ConnectAsync(new IPEndPoint(target, port), cc.Token);
                    break;
                }
                catch (Exception ex)
                {
                    up.Dispose();
                    if (_stop.IsCancellationRequested) return;
                    bool refused = ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused };
                    if (!refused && Settling()) { await Task.Delay(1000, _stop.Token); continue; }
                    await Reply(s, refused ? (byte)5 : (byte)4);
                    _log($"VPN route: {who} couldn't reach {host ?? target.ToString()}:{port} ({ex.GetType().Name}"
                         + (tries > 1 ? $", tried {tries} times as the VPN came up" : "") + ")");
                    return;
                }
            }
            await Reply(s, 0);
            Interlocked.Increment(ref count.Open); Interlocked.Increment(ref count.Total); count.Last = DateTime.Now;
            using var upStream = new NetworkStream(up, ownsSocket: true);
            using var done = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var a = Pump(s, upStream, n => Interlocked.Add(ref count.Up, n), done.Token);
            var b = Pump(upStream, s, n => Interlocked.Add(ref count.Down, n), done.Token);
            await Task.WhenAny(a, b);
            done.Cancel();
            try { await Task.WhenAll(a, b); } catch { }
            Interlocked.Decrement(ref count.Open); count.Last = DateTime.Now;
        }
        catch (Exception) { /* a client that hung up or never finished the handshake */ }
        finally { Interlocked.Decrement(ref _open); }
    }

    static async Task Pump(Stream from, Stream to, Action<int> counted, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buf, ct)) > 0)
            {
                await to.WriteAsync(buf.AsMemory(0, n), ct);
                counted(n);
            }
        }
        catch (Exception) { }
        try { (to as NetworkStream)?.Socket.Shutdown(SocketShutdown.Send); } catch { }
    }

    static async Task Reply(Stream s, byte code)
    {
        try { await s.WriteAsync(new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }); } catch { }
    }

    static async Task<byte[]> ReadExact(Stream s, int n, CancellationToken ct)
    {
        var buf = new byte[n];
        await s.ReadExactlyAsync(buf, ct);
        return buf;
    }

    static string UserName(string? named, TcpClient client)
    {
        if (!string.IsNullOrWhiteSpace(named))
            return new string(named.Where(c => !char.IsControl(c)).Take(40).ToArray());
        try
        {
            if (client.Client.RemoteEndPoint is IPEndPoint ep && TcpOwners.ProcessOf(ep.Port, DefaultPortOf(client)) is string p)
                return p;
        }
        catch { }
        return "a program";
    }

    static int DefaultPortOf(TcpClient c) => (c.Client.LocalEndPoint as IPEndPoint)?.Port ?? DefaultPort;

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener?.Stop(); } catch { }
    }

    sealed class UserCount { public int Open; public long Total, Up, Down; public DateTime Last = DateTime.Now; }
}

/// <summary>Which addresses count as "the internet" for the VPN route.</summary>
public static class VpnAddress
{
    public static bool IsInternet(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224                 // this network, private, loopback, multicast
                 || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)                          // shared space (the tailnet lives here)
                 || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                 || (b[0] == 192 && b[1] == 168) || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                 || (b[0] == 198 && (b[1] == 18 || b[1] == 19)));
    }

    public static bool IsLocalName(string host)
    {
        host = host.ToLowerInvariant();
        return host.Length == 0 || !host.Contains('.') || host == "localhost"
               || host.EndsWith(".localhost") || host.EndsWith(".local") || host.EndsWith(".lan") || host.EndsWith(".home")
               || host.EndsWith(".internal") || host.EndsWith(".ts.net") || host.EndsWith(".home.arpa");
    }
}

/// <summary>Looks names up through the VPN: a DNS question sent from the VPN adapter's address to the VPN's own DNS
/// server (then 1.1.1.1, still through the tunnel), UDP with TCP when the answer is too big. A answers only.</summary>
public static class VpnDns
{
    static readonly ConcurrentDictionary<string, (IPAddress Ip, DateTime Until)> Cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly IPAddress Fallback = IPAddress.Parse("1.1.1.1");

    public static async Task<IPAddress?> LookupAsync(string host, VpnRoute route, CancellationToken ct)
    {
        if (Cache.TryGetValue(host, out var hit) && hit.Until > DateTime.UtcNow) return hit.Ip;
        foreach (var server in route.Dns.Append(Fallback).Distinct())
        {
            try
            {
                var (ip, ttl) = await AskAsync(host, server, route.Local, ct);
                if (ip != null)
                {
                    Cache[host] = (ip, DateTime.UtcNow.AddSeconds(Math.Clamp(ttl, 30, 600)));
                    return ip;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { }
        }
        return null;
    }

    public static void Forget() => Cache.Clear();

    static async Task<(IPAddress?, int)> AskAsync(string host, IPAddress server, IPAddress local, CancellationToken ct)
    {
        var (id, q) = Question(host);
        using var lim = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lim.CancelAfter(TimeSpan.FromSeconds(4));
        byte[] answer;
        using (var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            udp.Bind(new IPEndPoint(local, 0));
            await udp.SendToAsync(q, new IPEndPoint(server, 53), lim.Token);
            var buf = new byte[4096];
            int n = await udp.ReceiveAsync(buf, lim.Token);
            answer = buf[..n];
        }
        if (answer.Length >= 4 && (answer[2] & 0x02) != 0)          // truncated: ask again over TCP
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            tcp.Bind(new IPEndPoint(local, 0));
            await tcp.ConnectAsync(new IPEndPoint(server, 53), lim.Token);
            using var ns = new NetworkStream(tcp, true);
            var framed = new byte[q.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)q.Length); q.CopyTo(framed, 2);
            await ns.WriteAsync(framed, lim.Token);
            var lenBuf = new byte[2]; await ns.ReadExactlyAsync(lenBuf, lim.Token);
            answer = new byte[BinaryPrimitives.ReadUInt16BigEndian(lenBuf)];
            await ns.ReadExactlyAsync(answer, lim.Token);
        }
        return Parse(answer, id);
    }

    public static (ushort Id, byte[] Query) Question(string host)
    {
        var id = (ushort)Random.Shared.Next(0, 65536);
        var ms = new MemoryStream();
        var h = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, id); h[2] = 0x01; h[5] = 1;     // recursion desired, one question
        ms.Write(h);
        foreach (var label in host.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var b = Encoding.ASCII.GetBytes(label);
            if (b.Length is 0 or > 63) throw new ArgumentException("bad name");
            ms.WriteByte((byte)b.Length); ms.Write(b);
        }
        ms.Write(new byte[] { 0, 0, 1, 0, 1 });                                   // end of name, type A, class IN
        return (id, ms.ToArray());
    }

    /// <summary>The first A record of an answer to our question (and its time to live), or null.</summary>
    public static (IPAddress?, int) Parse(byte[] m, ushort id)
    {
        if (m.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(m) != id || (m[3] & 0x0F) != 0) return (null, 0);
        int qd = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(4)), an = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(6));
        int p = 12;
        for (int i = 0; i < qd; i++) { p = SkipName(m, p) + 4; }
        for (int i = 0; i < an && p + 10 <= m.Length; i++)
        {
            p = SkipName(m, p);
            if (p + 10 > m.Length) break;
            int type = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(p)), ttl = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(p + 4)));
            int len = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(p + 8));
            p += 10;
            if (p + len > m.Length) break;
            if (type == 1 && len == 4) return (new IPAddress(m.AsSpan(p, 4)), ttl);
            p += len;
        }
        return (null, 0);
    }

    static int SkipName(byte[] m, int p)
    {
        while (p < m.Length)
        {
            byte b = m[p];
            if (b == 0) return p + 1;
            if ((b & 0xC0) == 0xC0) return p + 2;
            p += b + 1;
        }
        return m.Length;
    }
}

/// <summary>Which program owns a TCP connection to this PC (so the VPN page can say who is using the route).</summary>
public static class TcpOwners
{
    [DllImport("iphlpapi.dll", SetLastError = true)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

    const int AF_INET = 2, TCP_TABLE_OWNER_PID_CONNECTIONS = 4;

    /// <summary>The program at the other end of a connection made to us from clientPort (on 127.0.0.1) to ourPort.</summary>
    public static string? ProcessOf(int clientPort, int ourPort)
    {
        var c = Connections().FirstOrDefault(x => x.LocalPort == clientPort && x.RemotePort == ourPort);
        if (c == null) return null;
        try { using var p = Process.GetProcessById(c.Pid); return Friendly(p.ProcessName); } catch { return null; }
    }

    /// <summary>Every IPv4 TCP connection on this PC (not listeners), with its owner's process id.</summary>
    public static List<TcpConn> Connections()
    {
        var list = new List<TcpConn>();
        if (!OperatingSystem.IsWindows()) return list;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
            size += 4096;                        // room for connections opened in between
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0) != 0) continue;
                int rows = Marshal.ReadInt32(buf);
                for (int i = 0; i < rows; i++)
                {
                    var row = buf + 4 + i * 24;      // state, local addr, local port, remote addr, remote port, pid
                    static int Port(IntPtr p) => (ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt32(p));
                    list.Add(new TcpConn(new IPAddress((uint)Marshal.ReadInt32(row + 4)), Port(row + 8),
                                         new IPAddress((uint)Marshal.ReadInt32(row + 12)), Port(row + 16),
                                         Marshal.ReadInt32(row), Marshal.ReadInt32(row + 20)));
                }
                return list;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return list;
    }

    static string Friendly(string exe) => exe.ToLowerInvariant() switch
    {
        "jackett" or "jackettconsole" or "jackettservice" => "Jackett",
        "yt-dlp" => "yt-dlp",
        "archivist-python" => "Archivist",
        _ => exe,
    };
}
