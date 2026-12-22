using System.Security.Cryptography;
using System.Text;

namespace HashBoard.Core;

// The phone dashboard: a small web page HashBoard serves on this PC only (127.0.0.1). The owner's phone reaches it
// over their private Tailscale network (tailscale serve, HTTPS, tailnet only - never Funnel). A phone is allowed in
// only after pairing with a one-time code shown as a QR code on the PC.

public sealed class PhoneSettings
{
    public bool Enabled { get; set; }
    /// <summary>The port on this PC (127.0.0.1 only) and on the tailnet (HTTPS).</summary>
    public int Port { get; set; } = 8790;
    /// <summary>Paired phones may see the PC's screen and click on it (Settings > Phone).</summary>
    public bool ScreenControl { get; set; } = true;
}

public sealed class PairedPhone
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Phone";
    /// <summary>SHA-256 of the phone's key. The key itself is only ever on the phone.</summary>
    public string KeyHash { get; set; } = "";
    public DateTime Paired { get; set; } = DateTime.Now;
    public DateTime? LastSeen { get; set; }
    /// <summary>The device's own tailnet addresses, learnt when it uses its key. They open the service pages (DeviceGate).</summary>
    public List<string> Addresses { get; set; } = new();
}

/// <summary>Paired phones (phones.json). Not part of the backup: on a new PC, phones are paired again.</summary>
public sealed class PhoneBook
{
    public List<PairedPhone> Phones { get; set; } = new();

    public HashSet<string> Addresses() => Phones.SelectMany(p => p.Addresses).ToHashSet();

    /// <summary>
    /// Notes the address a device used its key from. An address belongs to one paired device only, the latest to use it,
    /// so removing a device takes its access away even if it was paired twice. True if anything changed.
    /// </summary>
    public bool Learn(PairedPhone phone, string? address)
    {
        if (address == null || phone.Addresses.Contains(address)) return false;
        foreach (var p in Phones) p.Addresses.Remove(address);
        phone.Addresses.Add(address);
        if (phone.Addresses.Count > 4) phone.Addresses.RemoveAt(0);
        return true;
    }
}

/// <summary>
/// Pairing codes: each is used once and runs out (10 minutes from the screen; longer when the owner asks for codes to
/// be sent to them). A few can wait at once, so two devices can pair each other. 10 wrong tries in a row throw every
/// waiting code away. A paired phone gets a long random key; HashBoard keeps only its hash.
/// </summary>
public sealed class PhonePairing
{
    public static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxLife = TimeSpan.FromHours(4);
    public const int MaxTries = 10, CodeLength = 10, MaxCodes = 5;
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";     // no 0/O or 1/I

    sealed record Pending(string Code, DateTime Expires);
    readonly List<Pending> _codes = new();
    int _tries;

    void Prune(DateTime now) => _codes.RemoveAll(c => now >= c.Expires);

    public DateTime? CodeExpires => _codes.Count == 0 ? null : _codes.Max(c => c.Expires);
    public int Waiting(DateTime now) { Prune(now); return _codes.Count; }

    public string NewCode(DateTime now, TimeSpan? life = null)
    {
        Prune(now);
        if (_codes.Count == 0) _tries = 0;
        if (_codes.Count >= MaxCodes) _codes.RemoveAt(0);
        var span = life is TimeSpan l && l > TimeSpan.Zero ? (l > MaxLife ? MaxLife : l) : CodeLife;
        var bytes = RandomNumberGenerator.GetBytes(CodeLength);
        var code = new string(bytes.Select(b => Alphabet[b % Alphabet.Length]).ToArray());
        _codes.Add(new Pending(code, now + span));
        return code;
    }

    public bool CodeActive(DateTime now) { Prune(now); return _codes.Count > 0; }
    public void Cancel() => _codes.Clear();

    /// <summary>
    /// Swaps a pairing code for a phone key. Returns the key (to give to the phone, once) and adds the phone to the
    /// book; or null with the reason.
    /// </summary>
    public string? TryPair(string? code, string? name, DateTime now, PhoneBook book, out string? error)
    {
        error = null;
        Prune(now);
        if (_codes.Count == 0) { error = "No pairing code is waiting. Press \"Pair a phone\" on the PC to get a new one."; return null; }
        if (++_tries > MaxTries) { _codes.Clear(); error = "Too many wrong codes. Press \"Pair a phone\" on the PC to get a new one."; return null; }
        var given = Encoding.ASCII.GetBytes((code ?? "").Trim().ToUpperInvariant());
        Pending? hit = null;
        foreach (var c in _codes)       // every waiting code is compared, in fixed time
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(c.Code))) hit = c;
        if (hit == null) { error = "That code is not the one on the PC's screen."; return null; }
        _codes.Remove(hit);
        _tries = 0;
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var clean = new string((name ?? "").Trim().Where(c => !char.IsControl(c)).Take(40).ToArray());
        book.Phones.Add(new PairedPhone { Name = clean.Length == 0 ? "Phone" : clean, KeyHash = Hash(key), Paired = now, LastSeen = now });
        return key;
    }

    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>The paired phone this key belongs to, or null. "Bearer &lt;key&gt;" or the bare key.</summary>
    public static PairedPhone? Check(PhoneBook book, string? authorization)
    {
        var a = (authorization ?? "").Trim();
        if (a.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) a = a[7..].Trim();
        if (a.Length < 20) return null;
        var hash = Encoding.ASCII.GetBytes(Hash(a));
        return book.Phones.FirstOrDefault(p => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(p.KeyHash), hash));
    }
}

/// <summary>A request as read off the wire. Only what the phone page sends is supported: GET and POST with a JSON body.</summary>
public sealed class HttpRequestHead
{
    public const int MaxHead = 16 * 1024, MaxBody = 64 * 1024;
    public string Method { get; init; } = "";
    public string Path { get; init; } = "";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int ContentLength { get; init; }

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    /// <summary>
    /// Reads the request line and headers (everything before the blank line). Returns null with a status code for a
    /// request it won't serve: too big, chunked, or not GET/POST.
    /// </summary>
    public static HttpRequestHead? Parse(string head, out int status)
    {
        status = 400;
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;
        if (first[0] is not ("GET" or "POST" or "HEAD")) { status = 405; return null; }
        var path = first[1];
        int q = path.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) path = path[..q];
        try { path = Uri.UnescapeDataString(path); } catch (UriFormatException) { return null; }
        if (!path.StartsWith('/') || path.Contains("..") || path.Contains('\\')) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) break;
            int colon = line.IndexOf(':');
            if (colon <= 0) return null;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Length > 0) { status = 411; return null; }
        int length = 0;
        if (headers.TryGetValue("Content-Length", out var cl) && (!int.TryParse(cl, out length) || length < 0)) return null;
        if (length > MaxBody) { status = 413; return null; }
        var req = new HttpRequestHead { Method = first[0], Path = path, ContentLength = length };
        foreach (var kv in headers) req.Headers[kv.Key] = kv.Value;
        status = 200;
        return req;
    }
}
