using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HashBoard.Core;

/// <summary>A backup problem, worded so it can be shown to the owner as it is.</summary>
public sealed class BackupException(string message) : Exception(message);

/// <summary>Where and how often the backup is saved. Lives in settings.json, so it travels inside each backup.</summary>
public sealed class BackupSettings
{
    /// <summary>The folder the .jwick file is saved into. Empty means no backups yet.</summary>
    public string Folder { get; set; } = "";
    public string FileName { get; set; } = "HashBoard.jwick";
    /// <summary>An optional second copy: an external drive, or a folder your cloud app syncs. Empty means none.</summary>
    public string SecondFolder { get; set; } = "";
    /// <summary>Save again when something kept has changed (checked every 10 minutes). Needs a folder and a passphrase.</summary>
    public bool Automatic { get; set; } = true;
    /// <summary>How many dated copies to keep in the history folder beside the backup.</summary>
    public int Keep { get; set; } = 10;
}

/// <summary>What a backup holds, after it has been opened and checked.</summary>
public sealed record BackupContents(DateTime Created, string HashBoard, IReadOnlyDictionary<string, byte[]> Files);

/// <summary>
/// The .jwick file: everything HashBoard keeps, in one file that only the passphrase opens.
/// Layout (integers are big-endian):
///   0..4     "JWICK"
///   5        format version (1)
///   6..9     PBKDF2-HMAC-SHA256 iteration count
///   10..25   random salt
///   26..37   random AES-GCM nonce
///   38..53   AES-GCM tag
///   54..     ciphertext: a zip archive (see BackupArchive)
/// The header is authenticated, so changing any byte of it, or the passphrase, makes the file refuse to open.
/// </summary>
public static class JwickFile
{
    static readonly byte[] Magic = "JWICK"u8.ToArray();
    public const byte FormatVersion = 1;
    public const int Iterations = 600_000;
    public const int MinPassphraseLength = 12;
    const int SaltLength = 16, NonceLength = 12, TagLength = 16, KeyLength = 32;
    const int HeaderLength = 6 + 4 + SaltLength + NonceLength;   // 38 bytes, authenticated as associated data

    public static byte[] Seal(byte[] plain, string passphrase)
    {
        RequirePassphrase(passphrase);
        var header = new byte[HeaderLength];
        Magic.CopyTo(header, 0);
        header[5] = FormatVersion;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(6, 4), Iterations);
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        salt.CopyTo(header, 10);
        nonce.CopyTo(header, 26);

        var key = DeriveKey(passphrase, salt, Iterations);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagLength];
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(nonce, plain, cipher, tag, header);
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        var file = new byte[HeaderLength + TagLength + cipher.Length];
        header.CopyTo(file, 0);
        tag.CopyTo(file, HeaderLength);
        cipher.CopyTo(file, HeaderLength + TagLength);
        return file;
    }

    public static byte[] Open(byte[] file, string passphrase)
    {
        RequirePassphrase(passphrase);
        if (file.Length < HeaderLength + TagLength || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new BackupException("That isn't a HashBoard backup file.");
        if (file[5] > FormatVersion)
            throw new BackupException("This backup was made by a newer HashBoard. Update HashBoard, then try again.");
        if (file[5] != FormatVersion)
            throw new BackupException("This backup is in a format this HashBoard can't read.");
        int iterations = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(6, 4));
        if (iterations < 100_000 || iterations > 10_000_000)
            throw new BackupException("This backup file is damaged.");

        var header = file.AsSpan(0, HeaderLength).ToArray();
        var salt = file.AsSpan(10, SaltLength).ToArray();
        var nonce = file.AsSpan(26, NonceLength).ToArray();
        var tag = file.AsSpan(HeaderLength, TagLength).ToArray();
        var cipher = file.AsSpan(HeaderLength + TagLength).ToArray();
        var plain = new byte[cipher.Length];
        var key = DeriveKey(passphrase, salt, iterations);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, cipher, tag, plain, header);
        }
        catch (CryptographicException)
        {
            throw new BackupException("Wrong passphrase, or the file has been damaged.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return plain;
    }

    public static void RequirePassphrase(string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new BackupException("Type a passphrase first.");
    }

    static byte[] DeriveKey(string passphrase, byte[] salt, int iterations)
    {
        var pw = Encoding.UTF8.GetBytes(passphrase);
        try { return Rfc2898DeriveBytes.Pbkdf2(pw, salt, iterations, HashAlgorithmName.SHA256, KeyLength); }
        finally { CryptographicOperations.ZeroMemory(pw); }
    }
}

/// <summary>
/// What goes inside a .jwick: a zip of the kept files, plus a manifest listing each file's size and SHA-256.
/// Only the names listed here are ever kept, so runtime files (service state, the agent list, logs, the saved
/// passphrase) cannot get in, and nothing read back from a backup can write outside the data folder.
/// </summary>
public static class BackupArchive
{
    public const string ManifestName = "manifest.json";
    /// <summary>Top-level files a backup keeps.</summary>
    public static readonly string[] TopFiles = { "settings.json", "services.json", "schedule.json", "keys.json", "notifications.json", "moves.json" };
    /// <summary>
    /// Folders whose files (one level deep) are kept: the night scripts and your notes. Sub-folders such as the
    /// notes trash are not kept. The secrets vault joins this list when it exists.
    /// </summary>
    public static readonly string[] Folders = { "night-scripts", "notes", "projects", "todos", "modules" };

    const long MaxFileBytes = 50L << 20, MaxTotalBytes = 200L << 20;

    public sealed record ManifestFile(string Name, long Size, string Sha256);
    public sealed record Manifest(string Format, int Version, DateTime Created, string HashBoard, List<ManifestFile> Files);

    /// <summary>True only for names a backup may hold: a listed top-level file, or a plain file inside a listed folder.</summary>
    public static bool IsKept(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\\') || name.Contains(':') || name.StartsWith('/')) return false;
        var parts = name.Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return false;
        return parts.Length switch
        {
            1 => TopFiles.Contains(parts[0], StringComparer.Ordinal),
            2 => Folders.Contains(parts[0], StringComparer.Ordinal),
            _ => false,
        };
    }

    public static byte[] Build(IReadOnlyDictionary<string, byte[]> files, string appVersion, DateTime createdUtc)
    {
        foreach (var name in files.Keys)
            if (!IsKept(name)) throw new ArgumentException($"{name} is not kept in a backup.", nameof(files));

        var manifest = new Manifest(
            "jwick", JwickFile.FormatVersion, createdUtc, appVersion,
            files.OrderBy(f => f.Key, StringComparer.Ordinal)
                 .Select(f => new ManifestFile(f.Key, f.Value.LongLength, Sha256Hex(f.Value))).ToList());

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, ManifestName, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonFile.Options));
            foreach (var (name, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal)) WriteEntry(zip, name, bytes);
        }
        return ms.ToArray();
    }

    /// <summary>Reads and checks a zip made by Build. Anything unexpected, missing or altered is refused.</summary>
    public static BackupContents ReadArchive(byte[] zipBytes)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long total = 0;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                if (ms.Length > MaxFileBytes) throw new BackupException("The backup holds a file too large to be HashBoard's.");
                total += ms.Length;
                if (total > MaxTotalBytes) throw new BackupException("The backup is too large to be HashBoard's.");
                entries[entry.FullName] = ms.ToArray();
            }
        }
        catch (InvalidDataException) { throw new BackupException("This backup file is damaged."); }

        if (!entries.TryGetValue(ManifestName, out var manifestBytes)) throw new BackupException("This backup file is damaged.");
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(manifestBytes, JsonFile.Options); }
        catch (JsonException) { throw new BackupException("This backup file is damaged."); }
        if (manifest is null || manifest.Format != "jwick" || manifest.Files is null) throw new BackupException("This backup file is damaged.");

        var listed = new Dictionary<string, ManifestFile>(StringComparer.Ordinal);
        foreach (var f in manifest.Files)
            if (!IsKept(f.Name) || !listed.TryAdd(f.Name, f)) throw new BackupException("This backup file is damaged.");

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, bytes) in entries)
        {
            if (name == ManifestName) continue;
            if (!listed.TryGetValue(name, out var expected)) throw new BackupException($"The backup holds an unexpected file: {name}.");
            if (bytes.LongLength != expected.Size || Sha256Hex(bytes) != expected.Sha256)
                throw new BackupException("This backup file is damaged.");
            files[name] = bytes;
        }
        if (files.Count != listed.Count) throw new BackupException("This backup file is damaged: something it lists is missing.");
        return new BackupContents(manifest.Created, manifest.HashBoard ?? "", files);
    }

    /// <summary>A stable fingerprint of the kept files: the same files always give the same answer.</summary>
    public static string Fingerprint(IReadOnlyDictionary<string, byte[]> files)
    {
        var sb = new StringBuilder();
        foreach (var name in files.Keys.OrderBy(n => n, StringComparer.Ordinal))
            sb.Append(name).Append(' ').Append(Sha256Hex(files[name])).Append('\n');
        return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        stream.Write(bytes);
    }
}

/// <summary>Names of the dated copies kept in the history folder. Only names this app writes are ever considered.</summary>
public static class BackupHistory
{
    const string Prefix = "HashBoard-", Extension = ".jwick", Stamp = "yyyyMMdd-HHmmss";

    public static string NameFor(DateTime local) =>
        Prefix + local.ToString(Stamp, CultureInfo.InvariantCulture) + Extension;

    /// <summary>The names to delete so that only the newest <paramref name="keep"/> copies remain (at least one is always kept).</summary>
    public static IReadOnlyList<string> ToDelete(IEnumerable<string> names, int keep)
    {
        var mine = new List<(string Name, DateTime When)>();
        foreach (var n in names)
            if (TimeOf(n) is DateTime t) mine.Add((n, t));
        return mine.OrderByDescending(x => x.When).Skip(Math.Max(1, keep)).Select(x => x.Name).ToList();
    }

    static DateTime? TimeOf(string name)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Extension, StringComparison.Ordinal)) return null;
        var stamp = name[Prefix.Length..^Extension.Length];
        return DateTime.TryParseExact(stamp, Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }
}
