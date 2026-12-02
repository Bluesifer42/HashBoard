using System.Runtime.InteropServices;
using HashBoard.Core;

namespace HashBoard.Native;

/// <summary>
/// Low-level mouse/keyboard hooks that flag REAL (non-injected) input, ported from Wiggler Jiggler.
///
/// The hooks live on their own thread that does nothing but pump messages. Windows calls a
/// low-level hook on the thread that installed it, and silently REMOVES the hook if that thread
/// is slow to answer - so it must never share a thread with the UI. Every wiggle doubles as a
/// health probe: if the hook has not seen our own injected move within 2 seconds, it is re-armed.
/// </summary>
internal sealed class InputHooks : IInputWatch
{
    const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    const uint LLMHF_INJECTED = 0x01, LLKHF_INJECTED = 0x10;
    const uint WM_QUIT = 0x0012, WM_APP_REINSTALL = 0x8001;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    readonly object _gate = new();
    // Held in fields so the garbage collector cannot take the delegates while Windows still points at them.
    readonly HookProc _mouseProc, _keyProc;
    IntPtr _mouseHook, _keyHook;
    Thread? _thread;
    volatile uint _threadId;
    volatile bool _real;
    int _rearms;
    long _lastEventTicks, _probeTicks;

    public InputHooks()
    {
        _mouseProc = MouseCallback;
        _keyProc = KeyCallback;
    }

    public bool RealInputDetected => _real;
    public int Rearms => _rearms;
    public void Reset() => _real = false;

    IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLMHF_INJECTED) == 0) _real = true;
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    IntPtr KeyCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLKHF_INJECTED) == 0) _real = true;
        }
        return CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    void SetHooks()
    {
        var mod = GetModuleHandle("user32");
        if (_mouseHook == IntPtr.Zero) _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, mod, 0);
        if (_keyHook == IntPtr.Zero) _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, mod, 0);
    }

    void ClearHooks()
    {
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_keyHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
    }

    void HookThreadMain(ManualResetEventSlim ready)
    {
        // Force this thread's message queue into existence before anyone posts to it.
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        _threadId = GetCurrentThreadId();
        SetHooks();
        ready.Set();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_APP_REINSTALL) { ClearHooks(); SetHooks(); }
        }
        ClearHooks();
    }

    bool Installed => _thread is { IsAlive: true };

    public void Start()
    {
        lock (_gate)
        {
            if (Installed) return;
            var ready = new ManualResetEventSlim(false);
            var t = new Thread(() => HookThreadMain(ready)) { IsBackground = true, Name = "HashBoard input hooks" };
            _thread = t;
            t.Start();
            ready.Wait(5000);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_thread == null) return;
            if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(1500);
            _thread = null;
            _threadId = 0;
            Interlocked.Exchange(ref _probeTicks, 0);
        }
    }

    /// <summary>Called right before every injected wiggle. Keeps the FIRST unanswered probe time.</summary>
    public void MarkProbe()
    {
        if (!Installed) return;
        Interlocked.CompareExchange(ref _probeTicks, DateTime.UtcNow.Ticks, 0);
    }

    /// <summary>If the hook has seen nothing since a probe went out over 2s ago, Windows dropped it: re-arm.</summary>
    public bool CheckHealth()
    {
        long p = Interlocked.Read(ref _probeTicks);
        if (p == 0) return false;
        if (Interlocked.Read(ref _lastEventTicks) >= p)
        {
            Interlocked.CompareExchange(ref _probeTicks, 0, p);
            return false;
        }
        if (DateTime.UtcNow.Ticks - p < TimeSpan.FromSeconds(2).Ticks) return false;
        Interlocked.Exchange(ref _probeTicks, 0);
        if (!Installed || _threadId == 0) return false;
        Interlocked.Increment(ref _rearms);
        PostThreadMessage(_threadId, WM_APP_REINSTALL, IntPtr.Zero, IntPtr.Zero);
        return true;
    }
}

/// <summary>Nudges the mouse. Windows marks these as injected, so the hooks above ignore them.</summary>
internal sealed class MouseMover : IMouse
{
    [DllImport("user32.dll")] static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, IntPtr dwExtraInfo);
    const uint MOUSEEVENTF_MOVE = 0x0001;

    readonly InputHooks _hooks;
    public MouseMover(InputHooks hooks) => _hooks = hooks;

    public string? Blocker { get; private set; }

    public void Move(int dx, int dy)
    {
        // Windows drops the move without a word while an administrator window is in front. Then the hooks never see
        // it either, which is not the hook's fault: no health probe, so it isn't "re-armed" for nothing.
        Blocker = ForegroundBlocker.Check();
        if (Blocker == null) _hooks.MarkProbe();
        mouse_event(MOUSEEVENTF_MOVE, dx, dy, 0, IntPtr.Zero);
    }
}

/// <summary>
/// Is the window in front one Windows protects from this program's mouse moves? Windows' rule (UIPI): an ordinary
/// program can't send input to a window of a program running as administrator - Task Manager, Resource Monitor,
/// installers - or to a Windows security screen. Only the foreground window matters, because injected moves go there.
/// </summary>
internal static class ForegroundBlocker
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int length, out int returned);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
    const int TokenElevation = 20;

    static readonly bool SelfElevated = Environment.IsPrivilegedProcess;
    static uint _lastPid;
    static string? _lastName;

    /// <summary>The name of the administrator program in front, or null when nudges get through.</summary>
    public static string? Check()
    {
        if (SelfElevated) return null;      // running as administrator itself: nothing is out of reach
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return null; // between windows for a moment, or a secure screen: nothing to name
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0) return null;
        IntPtr p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (p == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(p, TOKEN_QUERY, out var token)) return null;
            int elevated;
            try { if (!GetTokenInformation(token, TokenElevation, out elevated, sizeof(int), out _)) return null; }
            finally { CloseHandle(token); }
            if (elevated == 0) return null;
            if (pid != _lastPid) { _lastName = Name(p); _lastPid = pid; }
            return _lastName;
        }
        finally { CloseHandle(p); }
    }

    /// <summary>"Task Manager", "Resource and Performance Monitor", ... (the program's own description), else its file name.</summary>
    static string Name(IntPtr process)
    {
        var sb = new System.Text.StringBuilder(1024);
        int size = sb.Capacity;
        if (!QueryFullProcessImageName(process, 0, sb, ref size)) return "an administrator window";
        string path = sb.ToString();
        try
        {
            string? d = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
        }
        catch (Exception) { /* fall back to the file name */ }
        return System.IO.Path.GetFileNameWithoutExtension(path);
    }
}
