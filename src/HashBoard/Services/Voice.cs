using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using HashBoard.Core;
using HashBoard.Native;

namespace HashBoard.Services;

/// <summary>The Notes page, when it is open: voice text goes into its editor so nothing typed there is lost.</summary>
public interface IVoiceTarget
{
    /// <summary>The note F9 should add to, or null to start a new one (none open, or the open one was copied out).</summary>
    string? VoiceNoteId { get; }
    /// <summary>Adds the text to the open note if it is this one. False if that note isn't open.</summary>
    bool TryAppend(string noteId, string text, bool newRecording, bool lowConfidence);
    /// <summary>A recording started a new note: open it.</summary>
    void ShowNew(UserNote note);
    /// <summary>A note F9 started got nothing in it and was dropped: close it if it is open.</summary>
    void Dropped(string noteId);
}

/// <summary>
/// Voice notes. The hotkey (F9) starts and stops recording from any app. The recording is cut into parts at pauses;
/// each part goes to the owner's transcription service as soon as it is cut, and its text is added to the note.
/// Audio is held in memory only, never written to disk, and dropped once its text is in the note. A part that can't
/// be sent stays in memory so it can be retried; closing HashBoard drops it.
/// </summary>
public sealed class VoiceService : IDisposable
{
    const int HotkeyId = 0xB009, WmHotkey = 0x0312;
    const uint ModNoRepeat = 0x4000;

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    sealed class Part
    {
        public required VoiceChunk Chunk { get; init; }
        public required string NoteId { get; init; }
        public required int Recording { get; init; }
        public int Tries { get; set; }
    }

    readonly AppHost _host;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    readonly object _lock = new();
    readonly List<Part> _waiting = new();           // parts not yet transcribed, oldest first (memory only)
    readonly List<int> _ends = new();               // recordings whose last part is queued (sentinels, in order)
    readonly SemaphoreSlim _kick = new(0);
    readonly CancellationTokenSource _closing = new();
    HwndSource? _window;
    bool _registered, _pretended;

    WaveIn? _mic;
    VoiceChunker? _chunker;
    DateTime _recStarted;
    int _recording;                                 // number of the current (or last) recording
    string? _recNote;                               // the note the current recording goes into
    readonly Dictionary<int, (string NoteId, bool Created)> _recNotes = new();
    readonly HashSet<int> _gotText = new();
    (string Note, int Rec) _lastAppend;
    bool _held;                                     // a part failed: sending waits for Retry or Discard

    public VoiceService(AppHost host) => _host = host;

    VoiceSettings Cfg => _host.Settings.Voice;
    string KeyPath => AppPaths.File("voice-key.dat");

    public IVoiceTarget? Target { get; set; }
    public event Action? Changed;

    /// <summary>Test runs (screen check) use this instead of the real service.</summary>
    public Func<byte[], CancellationToken, Task<TranscribeResult>>? FakeService { get; set; }
    /// <summary>Test runs never take the real hotkey away from the PC: they only pretend it is registered.</summary>
    public static bool PretendHotkey { get; set; }

    // ------------------------------------------------------------------ state for the screens

    public bool Recording => _mic != null || _feeding;
    public TimeSpan Elapsed => Recording ? DateTime.Now - _recStarted : TimeSpan.Zero;
    public double Level => _chunker?.Level ?? 0;
    public bool Speaking => _chunker?.Speaking ?? false;
    public string? HotkeyError { get; private set; }
    public bool HotkeyActive => _registered || _pretended;
    public string HotkeyText => Hotkey.TryParse(Cfg.Hotkey, out var k) ? k.Text : Cfg.Hotkey;
    public string? Problem { get; private set; }
    public string? LastInfo { get; private set; }
    public string? MicName { get; private set; }
    public int WaitingParts { get { lock (_lock) return _waiting.Count; } }
    public bool Held { get { lock (_lock) return _held; } }
    public bool HasKey => File.Exists(KeyPath);
    public string? RecordingNoteId => Recording ? _recNote : null;
    /// <summary>The name of the note being recorded into, for the little recording sign.</summary>
    public string RecordingInto { get; private set; } = "";

    /// <summary>Why F9 can't record right now, or null when it can.</summary>
    public string? NotReady =>
        !HasKey ? "Paste the transcription key on the Notes page first."
        : TranscribeClient.CheckUrl(Cfg.ServiceUrl) is string bad ? bad
        : Cfg.KeyRejected ? "The service turned the saved key down. Paste a new key on the Notes page."
        : null;

    public string StatusLine()
    {
        if (Recording) return $"Recording ({Elapsed:m\\:ss}) into \"{NoteName(_recNote)}\". Press {HotkeyText} to stop.";
        if (Held) return Problem ?? "A part is waiting to be sent.";
        int n = WaitingParts;
        if (n > 0) return $"Turning {n} part{(n == 1 ? "" : "s")} into text...";
        if (!Cfg.Enabled) return $"Off. Switch it on to record voice notes with {HotkeyText} from any app.";
        if (HotkeyError != null) return HotkeyError;
        if (NotReady is string why) return why;
        return $"Press {HotkeyText} in any app to start and stop. Text goes into the open note, or a new note for your focus project.";
    }

    // ------------------------------------------------------------------ start / stop

    public void Start()
    {
        var p = new HwndSourceParameters("HashBoard hotkeys") { ParentWindow = new IntPtr(-3), WindowStyle = 0 };   // message-only window
        _window = new HwndSource(p);
        _window.AddHook(WndProc);
        ApplyHotkey();
        _ = Task.Run(SendLoop);
    }

    /// <summary>Registers (or releases) the hotkey to match the settings.</summary>
    public void ApplyHotkey()
    {
        if (_window == null) return;
        if (_registered) { UnregisterHotKey(_window.Handle, HotkeyId); _registered = false; }
        _pretended = false;
        HotkeyError = null;
        if (Cfg.Enabled)
        {
            if (!Hotkey.TryParse(Cfg.Hotkey, out var key))
                HotkeyError = $"\"{Cfg.Hotkey}\" can't be used as a hotkey. Try F9, or Ctrl+Shift with a letter.";
            else if (PretendHotkey) _pretended = true;
            else if (!RegisterHotKey(_window.Handle, HotkeyId, key.Modifiers | ModNoRepeat, key.VirtualKey))
                HotkeyError = $"{key.Text} is already taken by another app, so it can't start recording. Close that app or pick another key.";
            else _registered = true;
            if (HotkeyError != null) Log.Write("voice: " + HotkeyError);
        }
        Changed?.Invoke();
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId) { handled = true; Toggle(); }
        return IntPtr.Zero;
    }

    public void Toggle()
    {
        if (Recording) StopRecording();
        else StartRecording(null);
    }

    /// <summary>Starts recording into a note (the given one, else the open one, else a new one). False if it can't.</summary>
    public bool StartRecording(string? noteId)
    {
        if (Recording) return true;
        if (NotReady is string why) { Tell("Voice notes can't record yet", why); return false; }
        if (WaitingParts > 40) { Tell("Voice notes are waiting", "Many parts are still waiting to be sent. Retry or discard them on the Notes page first."); return false; }

        var (note, created) = PickNote(noteId);
        _recording++;
        _recNote = note.Id;
        RecordingInto = NoteName(note.Id);
        _recNotes[_recording] = (note.Id, created);
        _chunker = new VoiceChunker();
        var chunker = _chunker;
        int rec = _recording;
        try
        {
            _mic = new WaveIn(Cfg.Microphone, frame =>
            {
                if (chunker.Add(frame) is VoiceChunk c) Queue(new Part { Chunk = c, NoteId = note.Id, Recording = rec });
            });
            MicName = _mic.DeviceName;
            _mic.Start();
        }
        catch (Exception ex)
        {
            _mic?.Dispose();
            _mic = null;
            _chunker = null;
            EndRecording(rec);
            Problem = ex.Message;
            Tell("Couldn't start recording", ex.Message);
            return false;
        }
        _recStarted = DateTime.Now;
        Problem = Held ? Problem : null;
        LastInfo = null;
        Log.Write($"voice: recording {rec} started ({MicName})");
        Pill.Show(this);
        Changed?.Invoke();
        return true;
    }

    public void StopRecording()
    {
        if (_mic == null) return;
        var mic = _mic;
        _mic = null;
        try { mic.Stop(); } catch (Exception ex) { Log.Write("voice: stopping the microphone: " + ex.Message); }
        mic.Dispose();
        FinishRecording();
        Log.Write($"voice: recording {_recording} stopped after {(DateTime.Now - _recStarted).TotalSeconds:0}s, {mic.Frames} frames");
    }

    void FinishRecording()
    {
        var chunker = _chunker;
        _chunker = null;
        if (chunker?.Finish() is VoiceChunk last) Queue(new Part { Chunk = last, NoteId = _recNote!, Recording = _recording });
        lock (_lock) _ends.Add(_recording);
        _kick.Release();
        Changed?.Invoke();
    }

    (UserNote note, bool created) PickNote(string? noteId)
    {
        noteId ??= Target?.VoiceNoteId;
        // A note that isn't saved yet is the one open in the editor: the editor keeps it, and saves it once text arrives.
        if (noteId != null) return (_host.Notes.Load(noteId) ?? new UserNote { Id = noteId }, false);
        var note = new UserNote
        {
            Title = "Voice note " + DateTime.Now.ToString("ddd d MMM HH:mm"),
            Source = "voice",
            ProjectId = _host.Projects.Focus?.Id,
        };
        try { _host.Notes.Save(note); } catch (Exception ex) { Log.Write("voice: couldn't save the new note: " + ex.Message); }
        Target?.ShowNew(note);
        return (note, true);
    }

    void Queue(Part p)
    {
        lock (_lock) _waiting.Add(p);
        _kick.Release();
    }

    // ------------------------------------------------------------------ sending

    async Task SendLoop()
    {
        var ct = _closing.Token;
        while (!ct.IsCancellationRequested)
        {
            try { await _kick.WaitAsync(ct); } catch (OperationCanceledException) { return; }
            while (!ct.IsCancellationRequested)
            {
                Part? part;
                int? ended = null;
                lock (_lock)
                {
                    if (_held) break;
                    part = _waiting.FirstOrDefault();
                    // A recording is over once none of its parts are left: then it can be tidied up.
                    if (_ends.Count > 0 && !_waiting.Any(w => w.Recording <= _ends[0])) { ended = _ends[0]; _ends.RemoveAt(0); }
                }
                if (ended is int done) { await OnUi(() => EndRecording(done)); continue; }
                if (part == null) break;
                await SendOne(part, ct);
            }
        }
    }

    async Task SendOne(Part part, CancellationToken ct)
    {
        try
        {
            var wav = Wav.Build(part.Chunk.Pcm);
            var result = FakeService != null ? await FakeService(wav, ct) : await Real(wav, ct);
            lock (_lock) _waiting.Remove(part);
            await OnUi(() => Append(part, result.Text, result.LowConfidence));
        }
        catch (TranscribeException ex)
        {
            part.Tries++;
            Log.Write($"voice: part {part.Chunk.Index + 1} of recording {part.Recording} failed ({ex.Status}): {ex.Message}");
            if (ex.KeyRejected)
            {
                await OnUi(() => { Cfg.KeyRejected = true; _host.SaveSettings(); });
                Hold(ex.Message, notify: true);
            }
            else if (ex.Retryable && part.Tries < 3)
            {
                try { await Task.Delay(part.Tries == 1 ? 3000 : 15000, ct); } catch (OperationCanceledException) { }
            }
            else if (ex.Retryable) Hold($"A part couldn't be sent: {ex.Message}", notify: true);
            else
            {
                // The service will never take this part (it said why), so it is marked in the note and the rest carry on.
                lock (_lock) _waiting.Remove(part);
                await OnUi(() => Append(part, $"[a part couldn't be turned into text: {ex.Message}]", false, raw: true));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write("voice: sending failed: " + ex);
            Hold("A part couldn't be sent: " + ex.Message, notify: true);
        }
    }

    async Task<TranscribeResult> Real(byte[] wav, CancellationToken ct)
    {
        var key = ReadKey() ?? throw new TranscribeException("The saved key couldn't be opened. Paste it again on the Notes page.", 401, false);
        var hints = await OnUi(() => VoiceText.Hints(Cfg.Vocabulary, _host.Projects.Items.Select(p => p.Name)));
        return await new TranscribeClient(_http, Cfg.ServiceUrl).TranscribeAsync(wav, key, hints, ct);
    }

    void Hold(string problem, bool notify)
    {
        lock (_lock) _held = true;
        _ = OnUi(() =>
        {
            Problem = problem;
            if (notify) _host.Notifier.Add("voice", "A voice note part is waiting", problem + " It is kept in memory until you retry or discard it on the Notes page.", toast: true);
            Changed?.Invoke();
        });
    }

    /// <summary>Tries the waiting parts again.</summary>
    public void Retry()
    {
        lock (_lock) { _held = false; foreach (var w in _waiting) w.Tries = 0; }
        Problem = null;
        _kick.Release();
        Changed?.Invoke();
    }

    /// <summary>Drops the part that failed (its audio is gone for good) and carries on with the rest.</summary>
    public void DiscardFailed()
    {
        Part? dropped;
        lock (_lock)
        {
            dropped = _waiting.FirstOrDefault();
            if (dropped != null) _waiting.RemoveAt(0);
            _held = false;
        }
        if (dropped != null) Append(dropped, "[a part was discarded]", false, raw: true);
        Problem = null;
        _kick.Release();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ into the note

    void Append(Part part, string text, bool lowConfidence, bool raw = false)
    {
        if (text.Trim().Length == 0) { Changed?.Invoke(); return; }
        bool newRec = _lastAppend != (part.NoteId, part.Recording);
        if (raw) lowConfidence = false;
        if (Target?.TryAppend(part.NoteId, text, newRec, lowConfidence) != true)
        {
            var note = _host.Notes.Load(part.NoteId) ?? new UserNote
            {
                Id = part.NoteId, Source = "voice", ProjectId = _host.Projects.Focus?.Id,
                Title = "Voice note " + DateTime.Now.ToString("ddd d MMM HH:mm"),
            };
            note.Body += VoiceText.Addition(note.Body, text, newRec, lowConfidence);
            try { _host.Notes.Save(note); }
            catch (Exception ex)
            {
                Log.Write("voice: couldn't save the note: " + ex.Message);
                Problem = "The text couldn't be saved into the note: " + ex.Message;
            }
        }
        _lastAppend = (part.NoteId, part.Recording);
        _gotText.Add(part.Recording);
        Changed?.Invoke();
    }

    /// <summary>Every part of a recording is done. A note it started that got nothing is dropped again.</summary>
    void EndRecording(int rec)
    {
        if (!_recNotes.Remove(rec, out var info)) return;
        bool got = _gotText.Remove(rec);
        if (!got)
        {
            LastInfo = "Nothing was heard in that recording.";
            if (info.Created && _host.Notes.Load(info.NoteId) is UserNote n && n.Body.Trim().Length == 0)
            {
                try { _host.Notes.Trash(n.Id); } catch (Exception ex) { Log.Write("voice: " + ex.Message); }
                Target?.Dropped(n.Id);
            }
        }
        else LastInfo = $"Added to \"{NoteName(info.NoteId)}\".";
        Changed?.Invoke();
    }

    string NoteName(string? id)
    {
        if (id == null) return "a note";
        var n = _host.Notes.Load(id);
        if (n == null) return "the open note";
        var t = n.Title.Trim().Length > 0 ? n.Title.Trim() : n.Body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "a note";
        return t.Length > 40 ? t[..40] + "..." : t;
    }

    static Task OnUi(Action a) => Application.Current.Dispatcher.InvokeAsync(a).Task;
    static Task<T> OnUi<T>(Func<T> f) => Application.Current.Dispatcher.InvokeAsync(f).Task;

    void Tell(string title, string body) => _host.Notifier.Add("voice", title, body, toast: true);

    // ------------------------------------------------------------------ the key

    /// <summary>Keeps the key encrypted for this Windows account on this PC. Only its last 4 characters are remembered in the clear.</summary>
    public void SaveKey(string key)
    {
        key = key.Trim();
        var tmp = KeyPath + ".tmp";
        File.WriteAllBytes(tmp, Dpapi.Protect(Encoding.UTF8.GetBytes(key)));
        File.Move(tmp, KeyPath, true);
        Cfg.KeyHint = key.Length >= 4 ? key[^4..] : "";
        Cfg.KeySaved = DateTime.Now;
        Cfg.KeyRejected = false;
        _host.SaveSettings();
        TrackKey();
        Log.Write("voice: a transcription key was saved");
        if (Held) Retry();
        Changed?.Invoke();
    }

    public void ForgetKey()
    {
        try { if (File.Exists(KeyPath)) File.Delete(KeyPath); } catch (IOException ex) { Log.Write("voice: " + ex.Message); }
        Cfg.KeyHint = "";
        Cfg.KeySaved = null;
        Cfg.KeyRejected = false;
        _host.SaveSettings();
        Log.Write("voice: the transcription key was forgotten");
        Changed?.Invoke();
    }

    string? ReadKey()
    {
        try { return File.Exists(KeyPath) ? Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(KeyPath))) : null; }
        catch (Exception ex) { Log.Write("voice: the saved key couldn't be opened: " + ex.Message); return null; }
    }

    /// <summary>Asks the service whether the key works. No audio is sent, so it costs nothing.</summary>
    public async Task<string> CheckKey()
    {
        if (TranscribeClient.CheckUrl(Cfg.ServiceUrl) is string bad) return bad;
        var key = ReadKey();
        if (key == null) return "No key is saved yet.";
        try
        {
            var text = await new TranscribeClient(_http, Cfg.ServiceUrl).CheckKeyAsync(key, _closing.Token);
            if (Cfg.KeyRejected) { Cfg.KeyRejected = false; _host.SaveSettings(); }
            return text;
        }
        catch (TranscribeException ex)
        {
            if (ex.KeyRejected) { Cfg.KeyRejected = true; _host.SaveSettings(); Changed?.Invoke(); }
            return ex.Message;
        }
    }

    /// <summary>A reminder on the Keys screen (dates only) to replace the key now and then.</summary>
    void TrackKey()
    {
        const string name = "Voice notes (transcription)";
        var keys = _host.Scheduler.Keys;
        var k = keys.FirstOrDefault(x => x.Name == name);
        if (k == null)
        {
            keys.Add(new KeyRecord
            {
                Name = name, Provider = "Transcription service", UsedIn = "HashBoard voice notes",
                RotateEveryDays = 365, WarnDays = 14,
                Notes = "HashBoard keeps this key encrypted on this PC. When you replace it at the service, paste the new one on the Notes page.",
            });
        }
        else KeyMath.MarkRotated(k, DateTime.Today);
        _host.Scheduler.SaveKeys();
    }

    // ------------------------------------------------------------------ checks

    bool _feeding;

    /// <summary>Screen check only: plays samples through the same path as the microphone (no microphone, no network).</summary>
    public async Task FeedForTest(short[] samples, string? noteId)
    {
        if (Recording) return;
        var (note, created) = PickNote(noteId);
        _recording++;
        _recNote = note.Id;
        RecordingInto = NoteName(note.Id);
        _recNotes[_recording] = (note.Id, created);
        _chunker = new VoiceChunker();
        _feeding = true;
        _recStarted = DateTime.Now;
        Changed?.Invoke();
        for (int i = 0; i + VoiceChunker.FrameSamples <= samples.Length; i += VoiceChunker.FrameSamples)
            if (_chunker.Add(samples.AsSpan(i, VoiceChunker.FrameSamples)) is VoiceChunk c)
                Queue(new Part { Chunk = c, NoteId = note.Id, Recording = _recording });
        _feeding = false;
        FinishRecording();
        for (int i = 0; i < 100 && (WaitingParts > 0 || _recNotes.Count > 0); i++) await Task.Delay(50);
    }

    public void Dispose()
    {
        _closing.Cancel();
        if (_mic != null) { try { _mic.Dispose(); } catch { } _mic = null; }
        lock (_lock) _waiting.Clear();      // audio never outlives HashBoard
        if (_window != null)
        {
            if (_registered) UnregisterHotKey(_window.Handle, HotkeyId);
            _window.Dispose();
        }
        Pill.Close();
        _http.Dispose();
    }
}
