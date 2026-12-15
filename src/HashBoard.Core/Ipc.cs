using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HashBoard.Core;

// How the little "hb" command talks to the running app: one JSON line each way over a
// named pipe that only the same Windows user can open.

public sealed class IpcRequest
{
    public string[] Args { get; set; } = Array.Empty<string>();
    public string? SessionId { get; set; }
    public string? Cwd { get; set; }
    public int CallerPid { get; set; }
    /// <summary>What the caller piped in (hb ... --stdin): text too long or too private for the command line.</summary>
    public string? Input { get; set; }
}

public sealed class IpcResponse
{
    public int Code { get; set; }
    public string Text { get; set; } = "";
}

public static class IpcClient
{
    public static IpcResponse Send(IpcRequest request, int connectTimeoutMs)
    {
        using var pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        pipe.Connect(connectTimeoutMs);
        var utf8 = new UTF8Encoding(false);
        using var writer = new StreamWriter(pipe, utf8, 4096, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, utf8, false, 4096, leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(request));
        var line = reader.ReadLine();
        return line == null
            ? new IpcResponse { Code = 1, Text = "HashBoard closed the connection without answering." }
            : JsonSerializer.Deserialize<IpcResponse>(line) ?? new IpcResponse { Code = 1, Text = "Unreadable answer." };
    }
}

/// <summary>Tiny command-line reader: words, plus --name value and --flag switches.</summary>
public sealed class CliArgs
{
    public List<string> Words { get; } = new();
    readonly Dictionary<string, string?> _opts = new(StringComparer.OrdinalIgnoreCase);

    public static CliArgs Parse(IEnumerable<string> args, params string[] switches)
    {
        var flags = new HashSet<string>(switches, StringComparer.OrdinalIgnoreCase);
        var a = new CliArgs();
        var list = args.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.StartsWith("--") && t.Length > 2)
            {
                var name = t[2..];
                if (!flags.Contains(name) && i + 1 < list.Count && !list[i + 1].StartsWith("--")) a._opts[name] = list[++i];
                else a._opts[name] = null;
            }
            else a.Words.Add(t);
        }
        return a;
    }

    public bool Has(string name) => _opts.ContainsKey(name);
    public string? Get(string name) => _opts.TryGetValue(name, out var v) ? v : null;
    public string Word(int i) => i < Words.Count ? Words[i].ToLowerInvariant() : "";
}
