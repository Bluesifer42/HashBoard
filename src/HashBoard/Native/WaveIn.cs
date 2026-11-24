using System.Runtime.InteropServices;
using System.Text;
using HashBoard.Services;

namespace HashBoard.Native;

/// <summary>
/// Records the microphone through the plain Windows audio API (winmm): 16 kHz, mono, 16-bit, in 100 ms frames.
/// It opens an ordinary recording stream, not a "communications" one (which is what makes Windows turn other sounds
/// down), so an agent reading aloud in the headset carries on at full volume. Nothing is written to disk.
/// </summary>
internal sealed class WaveIn : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct WaveFormatEx
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WaveInCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
    }

    [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int waveInGetDevCapsW(UIntPtr device, ref WaveInCaps caps, uint size);
    [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr handle, uint device, ref WaveFormatEx format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern int waveInStart(IntPtr handle);
    [DllImport("winmm.dll")] static extern int waveInReset(IntPtr handle);
    [DllImport("winmm.dll")] static extern int waveInClose(IntPtr handle);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern int waveInGetErrorTextW(int error, StringBuilder text, uint size);

    const uint CallbackEvent = 0x00050000, WaveMapper = 0xFFFFFFFF, WhdrDone = 0x1;
    const int Buffers = 8, FrameBytes = 3200;      // 100 ms of 16 kHz 16-bit mono each
    static readonly uint HdrSize = (uint)Marshal.SizeOf<WaveHdr>();

    /// <summary>The microphones Windows lists (names are cut to 31 characters by this old API).</summary>
    public static List<string> Devices()
    {
        var list = new List<string>();
        uint n = waveInGetNumDevs();
        for (uint i = 0; i < n; i++)
        {
            var caps = new WaveInCaps();
            if (waveInGetDevCapsW((UIntPtr)i, ref caps, (uint)Marshal.SizeOf<WaveInCaps>()) == 0) list.Add(caps.szPname);
        }
        return list;
    }

    readonly Action<short[]> _onFrame;
    readonly uint _device;
    readonly AutoResetEvent _ready = new(false);
    readonly IntPtr[] _headers = new IntPtr[Buffers];
    IntPtr _handle;
    Thread? _thread;
    volatile bool _stopping;
    int _next;

    public string DeviceName { get; }
    public long Frames { get; private set; }

    /// <param name="deviceName">A name from <see cref="Devices"/>, or blank for the Windows default.</param>
    /// <param name="onFrame">Called on the recording thread with each 100 ms of samples.</param>
    public WaveIn(string? deviceName, Action<short[]> onFrame)
    {
        _onFrame = onFrame;
        _device = WaveMapper;
        DeviceName = "the Windows default microphone";
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            int i = Devices().FindIndex(d => string.Equals(d, deviceName, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) { _device = (uint)i; DeviceName = deviceName; }
        }
    }

    /// <summary>Opens the microphone and starts recording. Throws with a plain reason if Windows refuses.</summary>
    public void Start()
    {
        var fmt = new WaveFormatEx { wFormatTag = 1, nChannels = 1, nSamplesPerSec = 16000, wBitsPerSample = 16, nBlockAlign = 2, nAvgBytesPerSec = 32000 };
        Check(waveInOpen(out _handle, _device, ref fmt, _ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent), "open the microphone");
        try
        {
            for (int i = 0; i < Buffers; i++)
            {
                var hdr = new WaveHdr { lpData = Marshal.AllocHGlobal(FrameBytes), dwBufferLength = FrameBytes };
                _headers[i] = Marshal.AllocHGlobal((int)HdrSize);
                Marshal.StructureToPtr(hdr, _headers[i], false);
                Check(waveInPrepareHeader(_handle, _headers[i], HdrSize), "prepare the recording");
                Check(waveInAddBuffer(_handle, _headers[i], HdrSize), "prepare the recording");
            }
            Check(waveInStart(_handle), "start recording");
        }
        catch
        {
            Close();
            throw;
        }
        _thread = new Thread(Loop) { IsBackground = true, Name = "HashBoard microphone", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    void Loop()
    {
        try
        {
            while (!_stopping)
            {
                _ready.WaitOne(250);
                Harvest(requeue: true);
            }
        }
        catch (Exception ex) { Log.Write("microphone: " + ex.Message); }
    }

    /// <summary>Hands on every finished buffer, in order, and gives it back to Windows to fill again.</summary>
    void Harvest(bool requeue)
    {
        for (int n = 0; n < Buffers; n++)
        {
            var ptr = _headers[_next];
            var hdr = Marshal.PtrToStructure<WaveHdr>(ptr);
            if ((hdr.dwFlags & WhdrDone) == 0) return;
            int count = (int)hdr.dwBytesRecorded / 2;
            if (count > 0)
            {
                var samples = new short[count];
                Marshal.Copy(hdr.lpData, samples, 0, count);
                Frames++;
                try { _onFrame(samples); } catch (Exception ex) { Log.Write("microphone frame: " + ex.Message); }
            }
            if (requeue && !_stopping)
            {
                hdr.dwFlags &= ~WhdrDone;
                hdr.dwBytesRecorded = 0;
                Marshal.StructureToPtr(hdr, ptr, false);
                waveInAddBuffer(_handle, ptr, HdrSize);
            }
            else
            {
                hdr.dwFlags &= ~WhdrDone;      // handed on; not to be handed on again
                Marshal.StructureToPtr(hdr, ptr, false);
            }
            _next = (_next + 1) % Buffers;
        }
    }

    /// <summary>Stops recording. Whatever was already recorded is still handed on before this returns.</summary>
    public void Stop()
    {
        if (_handle == IntPtr.Zero) return;
        _stopping = true;
        _ready.Set();
        _thread?.Join(2000);
        waveInReset(_handle);           // Windows returns every buffer, marked done
        Harvest(requeue: false);
        Close();
    }

    void Close()
    {
        if (_handle == IntPtr.Zero) return;
        foreach (var ptr in _headers)
        {
            if (ptr == IntPtr.Zero) continue;
            var hdr = Marshal.PtrToStructure<WaveHdr>(ptr);
            waveInUnprepareHeader(_handle, ptr, HdrSize);
            if (hdr.lpData != IntPtr.Zero) Marshal.FreeHGlobal(hdr.lpData);
            Marshal.FreeHGlobal(ptr);
        }
        Array.Clear(_headers);
        waveInClose(_handle);
        _handle = IntPtr.Zero;
    }

    public void Dispose()
    {
        try { Stop(); } catch (Exception ex) { Log.Write("microphone close: " + ex.Message); }
        _ready.Dispose();
    }

    static void Check(int result, string what)
    {
        if (result == 0) return;
        var text = new StringBuilder(256);
        waveInGetErrorTextW(result, text, (uint)text.Capacity);
        string reason = result switch
        {
            2 => "no microphone was found",                       // MMSYSERR_BADDEVICEID
            4 => "the microphone is being used in a way that blocks others", // MMSYSERR_ALLOCATED
            6 => "no microphone driver is working",               // MMSYSERR_NODRIVER
            _ => text.Length > 0 ? text.ToString() : "error " + result,
        };
        throw new InvalidOperationException($"Windows couldn't {what}: {reason}. Check that a microphone is plugged in and that Windows' privacy settings let desktop apps use it.");
    }
}
