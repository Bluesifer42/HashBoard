using System.Diagnostics;
using System.Runtime.InteropServices;
using HashBoard.Core;

// hb - the command-line way into the running HashBoard app (for agents and scripts).
// It sends the command to the app, prints the answer and returns straight away.
// If HashBoard isn't running it starts it (hidden in the tray) first.

var raw = Environment.GetCommandLineArgs().Skip(1).ToList();

// Internal: HashBoard runs "hb __ctrlc <pid>" to ask a service to close the polite way.
if (raw.Count == 2 && raw[0] == "__ctrlc" && int.TryParse(raw[1], out int ctrlTarget)) return CtrlC.Send(ctrlTarget);

// Internal: "hb __launch <HashBoard's arguments>" starts HashBoard on its own (the publish scripts use it), so whatever
// ran the script can never take HashBoard down with it.
if (raw.Count >= 1 && raw[0] == "__launch")
{
    var (ok, left) = Launch.Start(Path.Combine(AppContext.BaseDirectory, "HashBoard.exe"), raw.Skip(1));
    Console.WriteLine(!ok ? "HashBoard couldn't be started." : left ? "HashBoard started on its own." : "HashBoard started (tied to what started it: it couldn't leave).");
    return ok ? 0 : 1;
}

// --data <folder> picks which HashBoard to talk to (used by tests); everything else is passed through.
string? data = null;
int di = raw.FindIndex(a => a.Equals("--data", StringComparison.OrdinalIgnoreCase));
if (di >= 0 && di + 1 < raw.Count) { data = raw[di + 1]; raw.RemoveRange(di, 2); }
AppPaths.Use(data, create: false);   // nothing is created on disk by this command

var request = new IpcRequest
{
    Args = raw.ToArray(),
    SessionId = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID"),
    Cwd = Environment.CurrentDirectory,
    CallerPid = Environment.ProcessId,
};
string first = raw.Count > 0 ? raw[0].ToLowerInvariant() : "help";

// --stdin: the text to work on comes in on standard input (long, or private enough to keep off the command line).
int si = raw.FindIndex(a => a.Equals("--stdin", StringComparison.OrdinalIgnoreCase));
if (si >= 0)
{
    raw.RemoveAt(si);
    request.Args = raw.ToArray();
    if (Console.IsInputRedirected)
        using (var stdin = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false)))
            request.Input = stdin.ReadToEnd();
}

// The HashBoard agent's way of hearing requests. Both ask HashBoard every second and print each new request as one line;
// they print nothing else, so waiting costs nothing. If HashBoard is closed or restarting they just keep asking.
//   hb agent wait    - run in the background: finishes as soon as there is a request (the agent is woken once,
//                      handles it, and starts waiting again). Nothing happens while nothing is asked.
//   hb agent listen  - never finishes: for a Monitor that wants every request as an event.
if (first == "agent" && raw.Count > 1 && (raw[1].Equals("listen", StringComparison.OrdinalIgnoreCase) || raw[1].Equals("wait", StringComparison.OrdinalIgnoreCase)))
{
    bool once = raw[1].Equals("wait", StringComparison.OrdinalIgnoreCase);
    var poll = new IpcRequest { Args = new[] { "agent", "poll" }, SessionId = request.SessionId, Cwd = request.Cwd, CallerPid = request.CallerPid };
    while (true)
    {
        try
        {
            var r = IpcClient.Send(poll, 600);
            if (r.Code == 0 && r.Text.Length > 0)
            {
                foreach (var line in r.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Console.WriteLine(line);
                if (once) return 0;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { }
        Thread.Sleep(1000);
    }
}

IpcResponse? Try(int timeoutMs)
{
    try { return IpcClient.Send(request, timeoutMs); }
    catch (TimeoutException) { return null; }
    catch (IOException) { return null; }
    catch (UnauthorizedAccessException) { return null; }
}

var response = Try(600);
if (response == null)
{
    if (first == "quit") { Console.WriteLine("HashBoard is not running."); return 0; }

    // One of HashBoard's own services (it sets HASHBOARD_NO_START for them) never starts HashBoard: a HashBoard started
    // from a service lives inside that service's job, and stopping or restarting the service would take HashBoard - and
    // everything it started since - down with it. The service just asks again later.
    if (Environment.GetEnvironmentVariable("HASHBOARD_NO_START") == "1")
    {
        Console.Error.WriteLine("HashBoard is not running (not started from here: this is one of its services).");
        return 2;
    }

    var exe = Path.Combine(AppContext.BaseDirectory, "HashBoard.exe");
    if (!File.Exists(exe)) { Console.Error.WriteLine($"HashBoard is not running and HashBoard.exe was not found next to hb ({exe})."); return 2; }
    var startArgs = new List<string> { "--tray" };
    if (data != null) { startArgs.Add("--data"); startArgs.Add(data); }
    Launch.Start(exe, startArgs);

    var until = DateTime.UtcNow.AddSeconds(25);
    while (response == null && DateTime.UtcNow < until) { Thread.Sleep(300); response = Try(600); }
    if (response == null) { Console.Error.WriteLine("Started HashBoard but it did not answer within 25 seconds."); return 2; }
}

if (response.Code == 0) Console.WriteLine(response.Text); else Console.Error.WriteLine(response.Text);
return response.Code;

/// <summary>
/// Starts HashBoard on its own: through the Windows desktop, so it is the user's own program (its data goes to the
/// real folders, and stopping the shell or script that ran hb can never stop it). Without a desktop to ask it is
/// started directly, out of the caller's job when that job allows it, inside it otherwise.
/// (Started=false only when Windows couldn't start it at all.)
/// </summary>
static class Launch
{
    const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000, CREATE_UNICODE_ENVIRONMENT = 0x400;
    const int ERROR_ACCESS_DENIED = 5;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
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
    static extern bool CreateProcessW(string? app, System.Text.StringBuilder commandLine, IntPtr procAttrs, IntPtr threadAttrs,
        bool inheritHandles, uint flags, IntPtr environment, string? currentDirectory, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION info);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);

    public static (bool Started, bool OnItsOwn) Start(string exe, IEnumerable<string> args)
    {
        var list = args.ToList();
        string? dir = Path.GetDirectoryName(exe);

        // The real HashBoard is started by the Windows desktop, never as a child of whatever ran hb: started from
        // inside a packaged app (an agent's shell in the Claude app), it would save its data in that app's private
        // copy of AppData instead of the real folder (see DesktopStart). A test copy (--data / HASHBOARD_DATA) keeps
        // its own folder and needs this shell's environment, so it is started directly.
        bool testCopy = list.Any(a => a.Equals("--data", StringComparison.OrdinalIgnoreCase))
                        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HASHBOARD_DATA"));
        if (!testCopy && DesktopStart.Start(exe, list, dir)) return (true, true);

        // No desktop to ask (or a test copy): start it directly. A real HashBoard that finds itself inside a packaged
        // app hands itself over to the desktop at start-up, so this path can't split the data either.
        var line = new System.Text.StringBuilder(Quote(exe));
        foreach (var a in list) line.Append(' ').Append(Quote(a));
        foreach (bool leave in new[] { true, false })
        {
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            if (CreateProcessW(exe, new System.Text.StringBuilder(line.ToString()), IntPtr.Zero, IntPtr.Zero, false,
                    leave ? CREATE_BREAKAWAY_FROM_JOB : 0, IntPtr.Zero, dir, ref si, out var pi))
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return (true, leave);
            }
            if (!leave || Marshal.GetLastWin32Error() != ERROR_ACCESS_DENIED) break;   // only "not allowed to leave" is worth a plain try
        }
        return (false, false);
    }

    static string Quote(string a) => DesktopStart.Quote(a);
}

/// <summary>
/// Ctrl+C can only be sent to processes sharing your console. So: leave our own console, join the
/// target's (hidden) one, ignore the signal ourselves, send it, and exit. Doing this in this tiny
/// separate program means the main app is never at risk from the signal.
/// </summary>
static class CtrlC
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroup);

    public static int Send(int pid)
    {
        FreeConsole();
        if (!AttachConsole(pid)) return 3;
        SetConsoleCtrlHandler(IntPtr.Zero, true);
        if (!GenerateConsoleCtrlEvent(0, 0)) return 4;
        Thread.Sleep(400);
        return 0;
    }
}
