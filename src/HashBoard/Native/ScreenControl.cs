using System.IO;
using System.Runtime.InteropServices;

namespace HashBoard.Native;

/// <summary>
/// The phone's "see the screen and tap" view: a picture of one screen, and a left or right click at a spot on it.
/// The click is injected like the jiggler's nudges, so the jiggler's real-input watch ignores it. Windows' own
/// secure screens (the lock screen, Windows Hello, admin prompts) can't be seen or clicked by any normal program.
/// </summary>
internal static class ScreenControl
{
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
               MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010,
               MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;
    const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")] static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, IntPtr dwExtraInfo);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    /// <summary>A visible top-level window whose title contains this text (the first one Windows lists, i.e. the frontmost).</summary>
    public static (IntPtr Handle, string Title)? FindWindow(string titlePart)
    {
        (IntPtr, string)? hit = null;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            int n = GetWindowTextLength(h);
            if (n == 0) return true;
            var sb = new System.Text.StringBuilder(n + 1);
            GetWindowText(h, sb, sb.Capacity);
            var t = sb.ToString();
            if (t.Contains(titlePart, StringComparison.OrdinalIgnoreCase)) { hit = (h, t); return false; }
            return true;
        }, IntPtr.Zero);
        return hit;
    }

    /// <summary>Brings the window to the front (restoring it if minimised). Windows only lets a background program do
    /// this right after a key press, so it taps Alt first (an injected key: the jiggler's real-input watch ignores it).</summary>
    public static void BringToFront(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, 9);   // SW_RESTORE
        if (GetForegroundWindow() == h) return;
        keybd_event(0x12, 0, 0, IntPtr.Zero); keybd_event(0x12, 0, 2, IntPtr.Zero);
        SetForegroundWindow(h);
        Thread.Sleep(250);
    }

    /// <summary>The window's area on the desktop, clipped to the screen it is mostly on, as a ScreenInfo to capture and click.</summary>
    public static ScreenInfo? WindowArea(IntPtr h)
    {
        if (DwmGetWindowAttribute(h, 9, out var r, Marshal.SizeOf<RECT>()) != 0) return null;   // DWMWA_EXTENDED_FRAME_BOUNDS
        var mon = System.Windows.Forms.Screen.FromHandle(h).Bounds;
        int l = Math.Max(r.L, mon.Left), t = Math.Max(r.T, mon.Top), rr = Math.Min(r.R, mon.Right), b = Math.Min(r.B, mon.Bottom);
        if (rr - l < 20 || b - t < 20) return null;
        return new ScreenInfo(-1, "window", l, t, rr - l, b - t, false);
    }

    // ---- typing (the owner's own text from the phone; never logged or kept)
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion u; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    const uint INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    static INPUT Key(ushort vk, ushort scan, uint flags) => new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };

    /// <summary>Key events sent to empty the box first (Ctrl+A, Delete).</summary>
    public const int ClearEvents = 6;

    /// <summary>Types the text into whatever has the keyboard (as Unicode characters), then Enter if asked. With
    /// <paramref name="clear"/> it first empties the box the cursor is in (Ctrl+A selects what's in it, Delete removes it).
    /// Returns how many key events Windows took (0 = blocked, e.g. an administrator window is in front).</summary>
    public static int Type(string text, bool enter, bool clear = false)
    {
        int sent = 0;
        if (clear)
        {
            var wipe = new[] { Key(0x11, 0, 0), Key(0x41, 0, 0), Key(0x41, 0, KEYEVENTF_KEYUP), Key(0x11, 0, KEYEVENTF_KEYUP),
                               Key(0x2E, 0, 0), Key(0x2E, 0, KEYEVENTF_KEYUP) };
            sent += (int)SendInput((uint)wipe.Length, wipe, Marshal.SizeOf<INPUT>());
            Thread.Sleep(80);
        }
        var list = new List<INPUT>(text.Length * 2 + 2);
        foreach (char c in text)
        {
            list.Add(Key(0, c, KEYEVENTF_UNICODE));
            list.Add(Key(0, c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }
        if (enter) { list.Add(Key(0x0D, 0, 0)); list.Add(Key(0x0D, 0, KEYEVENTF_KEYUP)); }
        var arr = list.ToArray();
        // a few characters at a time, so a slow page keeps up
        for (int i = 0; i < arr.Length; i += 8)
        {
            var chunk = arr.Skip(i).Take(8).ToArray();
            sent += (int)SendInput((uint)chunk.Length, chunk, Marshal.SizeOf<INPUT>());
            Thread.Sleep(15);
        }
        Array.Clear(arr); list.Clear();
        return sent;
    }

    public sealed record ScreenInfo(int Index, string Name, int X, int Y, int W, int H, bool Primary);

    /// <summary>The screens, in physical pixels (HashBoard is per-monitor DPI aware), primary first.</summary>
    public static List<ScreenInfo> Screens()
    {
        var all = System.Windows.Forms.Screen.AllScreens
            .OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.X).ToList();
        return all.Select((s, i) => new ScreenInfo(i, s.Primary ? "Main screen" : $"Screen {i + 1}",
            s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height, s.Primary)).ToList();
    }

    /// <summary>A JPEG of one screen, at most maxWidth pixels wide. Throws if Windows won't give a picture (locked PC).</summary>
    public static byte[] Capture(ScreenInfo s, int maxWidth = 1600, long quality = 70)
    {
        using var full = new System.Drawing.Bitmap(s.W, s.H, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(full))
            g.CopyFromScreen(s.X, s.Y, 0, 0, new System.Drawing.Size(s.W, s.H), System.Drawing.CopyPixelOperation.SourceCopy);
        var shot = full;
        System.Drawing.Bitmap? small = null;
        if (s.W > maxWidth)
        {
            int h = (int)Math.Round(s.H * (double)maxWidth / s.W);
            small = new System.Drawing.Bitmap(maxWidth, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g2 = System.Drawing.Graphics.FromImage(small);
            g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g2.DrawImage(full, 0, 0, maxWidth, h);
            shot = small;
        }
        try
        {
            var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
            using var ps = new System.Drawing.Imaging.EncoderParameters(1);
            ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            using var ms = new MemoryStream();
            shot.Save(ms, codec, ps);
            return ms.ToArray();
        }
        finally { small?.Dispose(); }
    }

    /// <summary>Where a tap at (fx, fy), as fractions of the picture, lands on the desktop.</summary>
    public static (int X, int Y) Point(ScreenInfo s, double fx, double fy) =>
        (s.X + (int)Math.Round(Math.Clamp(fx, 0, 1) * (s.W - 1)), s.Y + (int)Math.Round(Math.Clamp(fy, 0, 1) * (s.H - 1)));

    /// <summary>Moves the pointer there and clicks the left button once (the right one with <paramref name="right"/>).</summary>
    public static void Click(int x, int y, bool right = false)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int nx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1)), ny = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        const uint at = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        mouse_event(at | MOUSEEVENTF_MOVE, nx, ny, 0, IntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(at | (right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN), nx, ny, 0, IntPtr.Zero);
        Thread.Sleep(40);
        mouse_event(at | (right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP), nx, ny, 0, IntPtr.Zero);
    }
}
