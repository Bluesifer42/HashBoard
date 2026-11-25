using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HashBoard.Core;

// A module source (like a package repository): a folder or web address holding index.json, its signature
// index.json.sig, and the modules' .zip packages. The index names the source's public key; HashBoard pins that key when
// the owner adds the source, and from then on only an index signed with that same key is believed. Each package's
// size and SHA-256 are in the signed index, so a package swapped on the server is refused.

/// <summary>index.json: the source and the latest version of each module it offers.</summary>
public sealed class SourceIndex
{
    public int Format { get; set; } = 1;
    public string Name { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string About { get; set; } = "";
    /// <summary>The source's public key: base64 SubjectPublicKeyInfo of an ECDSA P-256 key.</summary>
    public string Key { get; set; } = "";
    public DateTime Updated { get; set; }
    public List<SourceModule> Modules { get; set; } = new();
}

/// <summary>One module in a source.</summary>
public sealed class SourceModule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>The module kit it needs, "major.minor".</summary>
    public string Kit { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Description { get; set; } = "";
    public string Glyph { get; set; } = "";
    public bool Private { get; set; }
    public List<string> Adds { get; set; } = new();
    public List<string> Changes { get; set; } = new();
    /// <summary>The package, relative to the index ("packages/archivist-1.0.0.zip").</summary>
    public string File { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTime Released { get; set; }
}

/// <summary>The module store's settings.</summary>
public sealed class StoreSettings
{
    public List<StoreSource> Sources { get; set; } = new();
    /// <summary>When every source was last read.</summary>
    public DateTime? LastCheck { get; set; }
    /// <summary>Modules installed from the store that are added (services, page) at the next start, once their files are in place.</summary>
    public List<string> AddAtStart { get; set; } = new();
    /// <summary>Updates already announced ("id@version"), so each is announced once.</summary>
    public List<string> Announced { get; set; } = new();
    /// <summary>The official source was added once; if the owner removed it, it stays removed.</summary>
    public bool OfficialAdded { get; set; }
}

/// <summary>A source the owner chose to trust: where it is, and the key its index must be signed with.</summary>
public sealed class StoreSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    /// <summary>An https:// address (the folder holding index.json) or a folder on this PC.</summary>
    public string Location { get; set; } = "";
    /// <summary>The pinned public key (base64 SubjectPublicKeyInfo).</summary>
    public string Key { get; set; } = "";
    public bool Official { get; set; }
    public DateTime Added { get; set; } = DateTime.Now;
    public DateTime? LastRead { get; set; }
    public string LastError { get; set; } = "";
}

public static class ModuleSourceRules
{
    public const string IndexName = "index.json";
    public const string SignatureName = "index.json.sig";
    public const long MaxPackage = 200L * 1024 * 1024;
    /// <summary>HashBoard's own files: a package must never bring its own copy of these.</summary>
    public static readonly string[] HostFiles = { "HashBoard.dll", "HashBoard.exe", "HashBoard.Core.dll", "HashBoard.Kit.dll", "hb.dll", "hb.exe" };

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static SourceIndex Parse(byte[] bytes)
    {
        var idx = JsonSerializer.Deserialize<SourceIndex>(bytes, Json) ?? throw new FormatException("The index is empty.");
        if (idx.Format != 1) throw new FormatException($"The index is format {idx.Format}; this HashBoard reads format 1.");
        return idx;
    }

    public static byte[] Serialize(SourceIndex idx) => JsonSerializer.SerializeToUtf8Bytes(idx, Json);

    /// <summary>A short, readable fingerprint of a public key: the first 16 bytes of its SHA-256, in groups of 4 hex digits.</summary>
    public static string Fingerprint(string keyBase64)
    {
        byte[] raw;
        try { raw = Convert.FromBase64String(keyBase64.Trim()); } catch (FormatException) { return "(not a key)"; }
        var hex = Convert.ToHexString(SHA256.HashData(raw), 0, 16);
        return string.Join(" ", Enumerable.Range(0, hex.Length / 4).Select(i => hex.Substring(i * 4, 4)));
    }

    public static bool Verify(byte[] indexBytes, string signatureBase64, string keyBase64)
    {
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(keyBase64.Trim()), out _);
            return ec.VerifyData(indexBytes, Convert.FromBase64String(signatureBase64.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    public static string Sign(byte[] indexBytes, ECDsa key) => Convert.ToBase64String(key.SignData(indexBytes, HashAlgorithmName.SHA256));

    public static string PublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    public static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Compares "1.2.10" with "1.2.9" by numbers (missing parts are 0; anything after a "-" is ignored).</summary>
    public static int CompareVersions(string? a, string? b)
    {
        static int[] Parts(string? v) => (v ?? "").Split('-')[0].Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var x = Parts(a); var y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>
    /// Checks a downloaded package: every entry stays inside its folder, nothing of HashBoard's own is in it, its
    /// module.json names the module and version the index promised, and there is a .dll to load. Null when it's fine.
    /// </summary>
    public static string? CheckPackage(ZipArchive zip, string id, string version)
    {
        bool manifestOk = false, dll = false;
        foreach (var e in zip.Entries)
        {
            var name = e.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(p => p == ".."))
                return $"The package has a file that would land outside its folder ({e.FullName}).";
            if (HostFiles.Contains(Path.GetFileName(name), StringComparer.OrdinalIgnoreCase))
                return $"The package brings its own copy of {Path.GetFileName(name)}, which belongs to HashBoard.";
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !name.Contains('/')) dll = true;
            if (name.Equals("module.json", StringComparison.OrdinalIgnoreCase))
            {
                using var s = e.Open();
                using var doc = JsonDocument.Parse(s);
                string Str(string k) => doc.RootElement.EnumerateObject().FirstOrDefault(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";
                if (Str("id") != id) return $"The package's module.json is for \"{Str("id")}\", not \"{id}\".";
                if (Str("version") != version) return $"The package is version {Str("version")}, but the source said {version}.";
                manifestOk = true;
            }
        }
        if (!manifestOk) return "The package has no module.json.";
        if (!dll) return "The package has no .dll to load.";
        return null;
    }

    /// <summary>Packs a module's build folder (its .dll files, module.json, helpers) into a .zip, leaving HashBoard's own files out.</summary>
    public static void Pack(string buildFolder, string zipPath)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(buildFolder, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(buildFolder, file).Replace('\\', '/');
            var name = Path.GetFileName(rel);
            if (HostFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) continue;
            zip.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
        }
    }

    /// <summary>
    /// Puts a module build into a source folder: packs it as packages\&lt;id&gt;-&lt;version&gt;.zip, lists it in the
    /// index (replacing that module's older entry), and signs the index. Returns the module's entry.
    /// </summary>
    public static SourceModule Publish(string sourceFolder, string buildFolder, ECDsa key, string sourceName, string publisher, DateTime now)
    {
        var manifestPath = Path.Combine(buildFolder, "module.json");
        if (!File.Exists(manifestPath)) throw new InvalidOperationException($"There's no module.json in {buildFolder}.");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        var r = doc.RootElement;
        string S(string k) => r.EnumerateObject().FirstOrDefault(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";
        bool B(string k) => r.EnumerateObject().FirstOrDefault(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase)).Value.ValueKind == JsonValueKind.True;
        List<string> L(string k) => r.EnumerateObject().FirstOrDefault(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.Array } a
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList() : new();
        string id = S("id"), version = S("version");
        if (id.Length == 0 || version.Length == 0) throw new InvalidOperationException("module.json needs an id and a version.");

        var indexPath = Path.Combine(sourceFolder, IndexName);
        var idx = File.Exists(indexPath) ? Parse(File.ReadAllBytes(indexPath)) : new SourceIndex { Name = sourceName, Publisher = publisher };
        var pub = PublicKey(key);
        if (idx.Key.Length > 0 && idx.Key != pub) throw new InvalidOperationException("This source is signed with a different key; it can't be published to with this one.");
        idx.Key = pub;
        if (idx.Name.Length == 0) idx.Name = sourceName;
        if (idx.Publisher.Length == 0) idx.Publisher = publisher;

        var rel = $"packages/{id}-{version}.zip";
        var zipPath = Path.Combine(sourceFolder, "packages", $"{id}-{version}.zip");
        Pack(buildFolder, zipPath);
        var bytes = File.ReadAllBytes(zipPath);
        var entry = new SourceModule
        {
            Id = id, Name = S("name"), Version = version, Kit = S("kit"), Publisher = S("publisher").Length > 0 ? S("publisher") : publisher,
            Description = S("description"), Glyph = S("glyph"), Private = B("private"), Adds = L("adds"), Changes = L("changes"),
            File = rel, Size = bytes.LongLength, Sha256 = Sha256(bytes), Released = now,
        };
        idx.Modules.RemoveAll(m => m.Id == id);
        idx.Modules.Add(entry);
        idx.Modules.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        idx.Updated = now;
        WriteSigned(sourceFolder, idx, key);
        return entry;
    }

    public static void WriteSigned(string sourceFolder, SourceIndex idx, ECDsa key)
    {
        Directory.CreateDirectory(sourceFolder);
        var bytes = Serialize(idx);
        File.WriteAllBytes(Path.Combine(sourceFolder, IndexName), bytes);
        File.WriteAllText(Path.Combine(sourceFolder, SignatureName), Sign(bytes, key), new UTF8Encoding(false));
    }
}
