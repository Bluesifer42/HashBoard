using System.Diagnostics;
using System.Runtime.InteropServices;
using HashBoard.Core;

// hb - the command-line way into the running HashBoard app (for agents and scripts).
// It sends the command to the app, prints the answer and returns straight away.
// If HashBoard isn't running it starts it (hidden in the tray) first.

var raw = Environment.GetCommandLineArgs().Skip(1).ToList();

// Internal: HashBoard runs "hb __ctrlc <pid>" to ask a service to close the polite way.
if (raw.Count == 2 && raw[0] == "__ctrlc" && int.TryParse(raw[1], out int ctrlTarget)) return CtrlC.Send(ctrlTarget);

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

    var exe = Path.Combine(AppContext.BaseDirectory, "HashBoard.exe");
    if (!File.Exists(exe)) { Console.Error.WriteLine($"HashBoard is not running and HashBoard.exe was not found next to hb ({exe})."); return 2; }
    var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
    psi.ArgumentList.Add("--tray");
    if (data != null) { psi.ArgumentList.Add("--data"); psi.ArgumentList.Add(data); }
    Process.Start(psi);

    var until = DateTime.UtcNow.AddSeconds(25);
    while (response == null && DateTime.UtcNow < until) { Thread.Sleep(300); response = Try(600); }
    if (response == null) { Console.Error.WriteLine("Started HashBoard but it did not answer within 25 seconds."); return 2; }
}

if (response.Code == 0) Console.WriteLine(response.Text); else Console.Error.WriteLine(response.Text);
return response.Code;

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
