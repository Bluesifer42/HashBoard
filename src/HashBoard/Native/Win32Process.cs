using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace HashBoard.Native;

/// <summary>
/// A Windows job object: the box a service and everything it launches live in.
///
/// Two things make it the right tool here. Stopping the job stops every process in it, however
/// deep - no stray engines left behind. And the job is NAMED and is not tied to HashBoard's
/// lifetime, so services keep running when HashBoard closes or is updated, and the next
/// HashBoard finds them again by name.
/// </summary>
internal sealed class JobObject : IDisposable
{
    const uint JOB_OBJECT_ALL_ACCESS = 0x1F001F;
    const int ERROR_ALREADY_EXISTS = 183;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObjectW(IntPtr attrs, string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenJobObjectW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length, out uint returned);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);

    IntPtr _h;
    JobObject(IntPtr h) => _h = h;

    /// <summary>Creates the job, or opens it if a previous HashBoard left it running.</summary>
    public static JobObject Create(string name, out bool alreadyExisted)
    {
        var h = CreateJobObjectW(IntPtr.Zero, name);
        int err = Marshal.GetLastWin32Error();
        if (h == IntPtr.Zero) throw new Win32Exception(err, "Could not create the job for this service");
        alreadyExisted = err == ERROR_ALREADY_EXISTS;
        return new JobObject(h);
    }

    /// <summary>Null if there is no such job (nothing from it is still running).</summary>
    public static JobObject? Open(string name)
    {
        var h = OpenJobObjectW(JOB_OBJECT_ALL_ACCESS, false, name);
        return h == IntPtr.Zero ? null : new JobObject(h);
    }

    public void Assign(IntPtr process)
    {
        if (!AssignProcessToJobObject(_h, process)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not put the process in its job");
    }

    /// <summary>How many processes are alive in the job right now.</summary>
    public int ActiveProcesses
    {
        get
        {
            if (_h == IntPtr.Zero) return 0;
            var buf = Marshal.AllocHGlobal(48);
            try
            {
                // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION: four 64-bit times, then four 32-bit counts; ActiveProcesses is the third.
                return QueryInformationJobObject(_h, 1, buf, 48, out _) ? Marshal.ReadInt32(buf, 40) : 0;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    public int[] ProcessIds
    {
        get
        {
            if (_h == IntPtr.Zero) return Array.Empty<int>();
            const int max = 512;
            int size = 8 + IntPtr.Size * max;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                // JOBOBJECT_BASIC_PROCESS_ID_LIST: assigned count, listed count, then the ids.
                if (!QueryInformationJobObject(_h, 3, buf, (uint)size, out _)) return Array.Empty<int>();
                int n = Math.Min(max, Marshal.ReadInt32(buf, 4));
                var ids = new int[n];
                for (int i = 0; i < n; i++) ids[i] = (int)Marshal.ReadIntPtr(buf, 8 + IntPtr.Size * i);
                return ids;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    /// <summary>
    /// Windows drops a job's NAME as soon as nobody holds it open, even while its processes run on - and then
    /// the next HashBoard could not find it. So the service is started holding a copy of the handle: while
    /// anything from the service is alive, the name stays and the job can be opened again.
    /// </summary>
    public void SetInheritable(bool on) => SetHandleInformation(_h, 1, on ? 1u : 0u);

    /// <summary>Ends every process in the job at once.</summary>
    public void Terminate() { if (_h != IntPtr.Zero) TerminateJobObject(_h, 1); }

    public void Dispose()
    {
        if (_h != IntPtr.Zero) { CloseHandle(_h); _h = IntPtr.Zero; }
    }
}

/// <summary>Starts a service's command inside its job, with its output going straight into its log file.</summary>
internal static class Launcher
{
    const uint CREATE_SUSPENDED = 0x4, CREATE_UNICODE_ENVIRONMENT = 0x400, CREATE_NO_WINDOW = 0x08000000;
    const int STARTF_USESTDHANDLES = 0x100;
    const uint FILE_APPEND_DATA = 0x4, SYNCHRONIZE = 0x100000, GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_ALL = 0x7, OPEN_EXISTING = 3, OPEN_ALWAYS = 4, FILE_ATTRIBUTE_NORMAL = 0x80;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, STILL_ACTIVE = 259;
    static readonly IntPtr Invalid = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? app, StringBuilder commandLine, IntPtr procAttrs, IntPtr threadAttrs, bool inheritHandles,
        uint flags, IntPtr environment, string? currentDirectory, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, ref SECURITY_ATTRIBUTES sa, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

    /// <summary>
    /// The environment you get when you sign in to Windows - NOT whatever happened to launch HashBoard.
    /// So a service behaves the same whether HashBoard was started at sign-in, from a shortcut, or by an
    /// agent's shell (whose private variables and tokens must never leak into your services).
    /// </summary>
    public static SortedDictionary<string, string> LoginEnvironment()
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IntPtr token = IntPtr.Zero, block = IntPtr.Zero;
        try
        {
            const uint TOKEN_QUERY = 0x8, TOKEN_DUPLICATE = 0x2, TOKEN_IMPERSONATE = 0x4;
            if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_IMPERSONATE, out token)
                && CreateEnvironmentBlock(out block, token, false))
            {
                for (var p = block; ;)
                {
                    string? entry = Marshal.PtrToStringUni(p);
                    if (string.IsNullOrEmpty(entry)) break;
                    int eq = entry.IndexOf('=', 1);          // a leading '=' belongs to names like "=C:"
                    if (eq > 0 && entry[0] != '=') env[entry[..eq]] = entry[(eq + 1)..];
                    p += (entry.Length + 1) * 2;
                }
            }
        }
        catch { env.Clear(); }
        finally
        {
            if (block != IntPtr.Zero) DestroyEnvironmentBlock(block);
            if (token != IntPtr.Zero) JobObject.CloseHandle(token);
        }
        if (env.Count == 0)     // could not build it: fall back to our own
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) env[(string)e.Key] = (string?)e.Value ?? "";
        return env;
    }

    static readonly object Gate = new();

    /// <summary>
    /// Runs <paramref name="command"/> through cmd.exe (so npm, .cmd files, && and so on behave as typed),
    /// created suspended, put in the job, and only then let go - so nothing it launches can escape the job.
    /// Returns the process handle (caller closes it) and its id.
    /// </summary>
    public static (IntPtr Handle, int Pid) StartInJob(JobObject job, string command, string? workingDir, IDictionary<string, string> extraEnv, string logPath)
    {
        // One start at a time: the log handles are inheritable only for the instant they are needed,
        // so no other service started in the same moment can pick them up.
        lock (Gate)
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
            IntPtr log = Invalid, nul = Invalid;
            GCHandle envPin = default;
            try
            {
                // Append-only: every write lands at the end of the file, so HashBoard can trim the file while the service runs.
                log = CreateFileW(logPath, FILE_APPEND_DATA | SYNCHRONIZE, FILE_SHARE_ALL, ref sa, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                if (log == Invalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the log file " + logPath);
                nul = CreateFileW("NUL", GENERIC_READ, FILE_SHARE_ALL, ref sa, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                if (nul == Invalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open NUL");

                var si = new STARTUPINFOW { dwFlags = STARTF_USESTDHANDLES, hStdInput = nul, hStdOutput = log, hStdError = log };
                si.cb = Marshal.SizeOf<STARTUPINFOW>();

                var env = LoginEnvironment();
                // A service that runs hb must never START HashBoard: that HashBoard would live inside this service's job
                // and die with it whenever the service is stopped or restarted (hb honours this).
                env["HASHBOARD_NO_START"] = "1";
                foreach (var kv in extraEnv) env[kv.Key] = kv.Value;
                var block = new StringBuilder();
                foreach (var kv in env) block.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
                block.Append('\0');
                envPin = GCHandle.Alloc(Encoding.Unicode.GetBytes(block.ToString()), GCHandleType.Pinned);

                string comspec = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
                var line = new StringBuilder($"\"{comspec}\" /d /s /c \"{command}\"");
                string? cwd = string.IsNullOrWhiteSpace(workingDir) ? null : workingDir;

                job.SetInheritable(true);
                if (!CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, true,
                        CREATE_SUSPENDED | CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT, envPin.AddrOfPinnedObject(), cwd, ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not start the command");
                try { job.Assign(pi.hProcess); }
                catch
                {
                    TerminateProcess(pi.hProcess, 1);
                    JobObject.CloseHandle(pi.hThread);
                    JobObject.CloseHandle(pi.hProcess);
                    throw;
                }
                ResumeThread(pi.hThread);
                JobObject.CloseHandle(pi.hThread);
                return (pi.hProcess, pi.dwProcessId);
            }
            finally
            {
                job.SetInheritable(false);
                if (envPin.IsAllocated) envPin.Free();
                if (log != Invalid) JobObject.CloseHandle(log);
                if (nul != Invalid) JobObject.CloseHandle(nul);
            }
        }
    }

    /// <summary>The exit code if the process has ended, otherwise null.</summary>
    public static int? ExitCode(IntPtr process)
    {
        if (process == IntPtr.Zero) return null;
        return GetExitCodeProcess(process, out uint code) && code != STILL_ACTIVE ? unchecked((int)code) : null;
    }

    /// <summary>A handle good for reading the exit code later; zero if the process can't be opened.</summary>
    public static IntPtr OpenForExitCode(int pid) => OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, pid);
}
