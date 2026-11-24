using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HashBoard.Core;

// Voice notes: a hotkey records the microphone, the recording is cut into parts at natural pauses, and each part is
// sent to the owner's own transcription service as it finishes, so text appears while he keeps talking. Audio lives
// in memory only: it is never written to disk, and a part is dropped as soon as its text is in the note.

public sealed class VoiceSettings
{
    /// <summary>The hotkey records voice notes from any app.</summary>
    public bool Enabled { get; set; }
    public string Hotkey { get; set; } = "F9";
    /// <summary>The transcription service (https, or http on this PC only). Blank until the owner sets it.</summary>
    public string ServiceUrl { get; set; } = "";
    /// <summary>Spelling hints for names. Blank = the project names.</summary>
    public string Vocabulary { get; set; } = "";
    /// <summary>The microphone's name as Windows lists it. Blank = the Windows default.</summary>
    public string Microphone { get; set; } = "";
    /// <summary>The key's last 4 characters, shown so the owner can tell which key is saved. Never the key.</summary>
    public string KeyHint { get; set; } = "";
    public DateTime? KeySaved { get; set; }
    /// <summary>Set when the service turned the key down (401), cleared when a key is saved again.</summary>
    public bool KeyRejected { get; set; }
}

/// <summary>A piece of a recording, ready to send. Raw 16 kHz mono 16-bit samples, in memory only.</summary>
public sealed record VoiceChunk(int Index, byte[] Pcm, double Seconds, bool Last);

/// <summary>
/// Cuts a live recording into parts at pauses: once a part is long enough, the next pause ends it; a part that
/// gets too long is cut anyway. Parts with no speech in them are dropped, so silence is never sent (Whisper
/// tends to invent words for silence).
/// </summary>
public sealed class VoiceChunker
{
    public const int SampleRate = 16000;
    public const int FrameSamples = SampleRate / 10;       // 100 ms

    public double MinSeconds { get; init; } = 12;
    public double MaxSeconds { get; init; } = 90;
    public double PauseSeconds { get; init; } = 0.8;
    /// <summary>A part needs at least this much speech to be sent.</summary>
    public double MinSpeechSeconds { get; init; } = 0.3;

    readonly MemoryStream _part = new();
    int _frames, _speechFrames, _silentRun, _index;
    double _floor = -1;

    /// <summary>The loudness of the latest frame, 0 (silent) to 1 (full scale).</summary>
    public double Level { get; private set; }
    /// <summary>Whether the latest frame sounded like speech.</summary>
    public bool Speaking { get; private set; }
    /// <summary>Parts dropped because nothing was said in them.</summary>
    public int Dropped { get; private set; }

    public double PartSeconds => _frames * (double)FrameSamples / SampleRate;

    /// <summary>Adds one 100 ms frame of samples. Returns a finished part, or null.</summary>
    public VoiceChunk? Add(ReadOnlySpan<short> frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += (double)s * s;
        double rms = frame.Length == 0 ? 0 : Math.Sqrt(sum / frame.Length);
        Level = Math.Min(1, rms / 32768.0);

        // The background noise level: follows quiet quickly and loud only slowly (and never very far), so talking -
        // even straight after the hotkey - is never mistaken for background.
        if (_floor < 0) _floor = Math.Min(rms, 300);
        else if (rms < _floor) _floor = _floor * 0.7 + rms * 0.3;
        else _floor = Math.Min(_floor + (rms - _floor) * 0.002, 1500);
        double floor = Math.Max(_floor, 30);
        Speaking = rms > Math.Max(floor * 3, 250);
        bool silent = rms < Math.Max(floor * 2, 150);

        var bytes = new byte[frame.Length * 2];
        for (int i = 0; i < frame.Length; i++) { bytes[2 * i] = (byte)frame[i]; bytes[2 * i + 1] = (byte)(frame[i] >> 8); }
        _part.Write(bytes);
        _frames++;
        if (Speaking) _speechFrames++;
        _silentRun = silent ? _silentRun + 1 : 0;

        double seconds = PartSeconds;
        bool pause = _silentRun * 0.1 >= PauseSeconds - 1e-9;
        if ((seconds >= MinSeconds && pause) || seconds >= MaxSeconds) return Cut(last: false);
        // Nothing said for a long while: let the silence go rather than carrying it along.
        if (_speechFrames == 0 && seconds >= MinSeconds) { Reset(); Dropped++; }
        return null;
    }

    /// <summary>Ends the recording: whatever is left becomes the last part (if anything was said in it).</summary>
    public VoiceChunk? Finish() => _frames == 0 ? null : Cut(last: true);

    VoiceChunk? Cut(bool last)
    {
        bool speech = _speechFrames * 0.1 >= MinSpeechSeconds - 1e-9;
        var chunk = speech ? new VoiceChunk(_index++, _part.ToArray(), PartSeconds, last) : null;
        if (!speech) Dropped++;
        Reset();
        return chunk;
    }

    void Reset()
    {
        _part.SetLength(0);
        _frames = _speechFrames = _silentRun = 0;
    }
}

public static class Wav
{
    /// <summary>A WAV file in memory around raw 16-bit samples.</summary>
    public static byte[] Build(byte[] pcm, int sampleRate = VoiceChunker.SampleRate, short channels = 1)
    {
        const short bits = 16;
        var ms = new MemoryStream(44 + pcm.Length);
        var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write(channels); w.Write(sampleRate);
        w.Write(sampleRate * channels * bits / 8); w.Write((short)(channels * bits / 8)); w.Write(bits);
        w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }
}

/// <summary>How transcribed text is added to a note.</summary>
public static class VoiceText
{
    /// <summary>
    /// The text to add after <paramref name="body"/>: a new paragraph for each recording, a space between the parts of
    /// one recording. Text the service was unsure of is marked rather than slipped in.
    /// </summary>
    public static string Addition(string body, string text, bool newRecording, bool lowConfidence)
    {
        text = text.Trim();
        if (text.Length == 0) return "";
        if (lowConfidence) text = $"[unclear: {text}]";
        if (body.TrimEnd().Length == 0) return (body.Length > 0 && !body.EndsWith('\n') ? " " : "") + text;
        if (newRecording)
        {
            var flat = body.Replace("\r", "");
            return (flat.EndsWith("\n\n") ? "" : flat.EndsWith('\n') ? "\r\n" : "\r\n\r\n") + text;
        }
        return (char.IsWhiteSpace(body[^1]) ? "" : " ") + text;
    }

    /// <summary>Spelling hints: the owner's own list, else the project names, cut to the service's limit.</summary>
    public static string Hints(string own, IEnumerable<string> projectNames, int max = 200)
    {
        var text = own.Trim().Length > 0 ? own.Trim() : string.Join(", ", projectNames.Where(n => n.Trim().Length > 0).Select(n => n.Trim()).Distinct());
        if (text.Length <= max) return text;
        var cut = text[..max];
        int comma = cut.LastIndexOf(',');
        return (comma > 0 ? cut[..comma] : cut).Trim();
    }
}

/// <summary>A key on the keyboard plus modifiers, as RegisterHotKey wants them.</summary>
public readonly record struct Hotkey(uint Modifiers, uint VirtualKey, string Text)
{
    public const uint Alt = 0x1, Ctrl = 0x2, Shift = 0x4, Win = 0x8;

    public static bool TryParse(string? text, out Hotkey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        uint mods = 0, vk = 0;
        var names = new List<string>();
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries))
        {
            var p = raw.ToLowerInvariant();
            switch (p)
            {
                case "ctrl": case "control": mods |= Ctrl; names.Add("Ctrl"); continue;
                case "alt": mods |= Alt; names.Add("Alt"); continue;
                case "shift": mods |= Shift; names.Add("Shift"); continue;
                case "win": case "windows": mods |= Win; names.Add("Win"); continue;
            }
            if (vk != 0) return false;      // two ordinary keys
            if (p.Length >= 2 && p[0] == 'f' && int.TryParse(p[1..], out int f) && f is >= 1 and <= 24) { vk = (uint)(0x70 + f - 1); names.Add("F" + f); }
            else if (p.Length == 1 && p[0] is >= 'a' and <= 'z') { vk = (uint)char.ToUpperInvariant(p[0]); names.Add(p.ToUpperInvariant()); }
            else if (p.Length == 1 && p[0] is >= '0' and <= '9') { vk = p[0]; names.Add(p); }
            else if (p == "space") { vk = 0x20; names.Add("Space"); }
            else if (p == "pause") { vk = 0x13; names.Add("Pause"); }
            else if (p is "scrolllock" or "scroll") { vk = 0x91; names.Add("ScrollLock"); }
            else if (p is "insert" or "ins") { vk = 0x2D; names.Add("Insert"); }
            else return false;
        }
        if (vk == 0) return false;
        // A letter, digit or Space on its own would take that key away from every app.
        bool plain = vk is (>= 0x41 and <= 0x5A) or (>= 0x30 and <= 0x39) or 0x20;
        if (plain && (mods & (Ctrl | Alt | Win)) == 0) return false;
        key = new Hotkey(mods, vk, string.Join("+", names));
        return true;
    }
}

public sealed record TranscribeResult(string Text, bool LowConfidence, double Duration);

public sealed class TranscribeException : Exception
{
    public TranscribeException(string message, int status, bool retry) : base(message) { Status = status; Retryable = retry; }
    /// <summary>The HTTP status, or 0 when the service could not be reached.</summary>
    public int Status { get; }
    /// <summary>Worth trying again later (the network, or the service having a moment).</summary>
    public bool Retryable { get; }
    public bool KeyRejected => Status == 401;
}

/// <summary>
/// The owner's transcribe-with-whisper service: one synchronous call per part. The key goes only in the
/// Authorization header to the address the owner set; it is never logged or shown.
/// </summary>
public sealed class TranscribeClient
{
    readonly HttpClient _http;
    readonly string _base;

    public TranscribeClient(HttpClient http, string baseUrl)
    {
        _http = http;
        _base = baseUrl.Trim().TrimEnd('/');
    }

    /// <summary>Null when the address is usable; otherwise why not. Only https, or http to this PC.</summary>
    public static string? CheckUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Set the transcription service's address.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
            return "That isn't a web address (it should start with https://).";
        if (u.Scheme == "http" && !u.IsLoopback) return "Use https, so the key and your voice are encrypted on the way.";
        if (u.Query.Length > 0 || u.Fragment.Length > 0 || u.UserInfo.Length > 0) return "Give just the service's address, without anything after a ? or #.";
        return null;
    }

    public async Task<TranscribeResult> TranscribeAsync(byte[] wav, string key, string? vocabulary, CancellationToken ct)
    {
        var options = new Dictionary<string, object> { ["timestamps"] = "none", ["language"] = "en", ["vad"] = true };
        if (!string.IsNullOrWhiteSpace(vocabulary)) options["vocabulary"] = vocabulary.Trim();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "voice-note.wav");
        form.Add(new StringContent(JsonSerializer.Serialize(options), Encoding.UTF8), "options");
        using var req = new HttpRequestMessage(HttpMethod.Post, _base + "/v1/transcribe") { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var body = await Send(req, ct);
        return Parse(body);
    }

    /// <summary>Asks the service what this key may do. Costs nothing: no audio is sent.</summary>
    public async Task<string> CheckKeyAsync(string key, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _base + "/v1/capabilities");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var body = await Send(req, ct);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string model = root.TryGetProperty("model", out var m) ? m.GetString() ?? "?" : "?";
            string label = root.TryGetProperty("key", out var k) && k.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
            return $"The key works{(label.Length > 0 ? $" (it is the \"{label}\" key)" : "")}. The service runs {model}.";
        }
        catch (JsonException) { return "The key works."; }
    }

    async Task<string> Send(HttpRequestMessage req, CancellationToken ct)
    {
        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TranscribeException("The service took too long to answer.", 0, true); }
        catch (HttpRequestException ex) { throw new TranscribeException("Couldn't reach the service: " + ex.Message, 0, true); }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode) return text;
            int status = (int)res.StatusCode;
            string detail = Detail(text);
            string message = res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "The service turned the key down. It may have been revoked: paste a new one on the Notes page.",
                HttpStatusCode.RequestEntityTooLarge => "That part was too big for the service.",
                _ => $"The service said {status}" + (detail.Length > 0 ? ": " + detail : "."),
            };
            throw new TranscribeException(message, status, status >= 500 || status == 408 || status == 429);
        }
    }

    static string Detail(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
            {
                var s = d.GetString() ?? "";
                return s.Length > 200 ? s[..200] : s;
            }
        }
        catch (JsonException) { }
        return "";
    }

    public static TranscribeResult Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            bool low = root.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Object
                       && c.TryGetProperty("low_confidence", out var lc) && lc.ValueKind == JsonValueKind.True;
            double dur = root.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? du.GetDouble() : 0;
            return new TranscribeResult(text, low, dur);
        }
        catch (JsonException) { throw new TranscribeException("The service's answer couldn't be read.", 200, false); }
    }
}
