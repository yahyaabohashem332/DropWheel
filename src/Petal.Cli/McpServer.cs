using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Petal.Cli;

/// <summary>
/// "petal mcp": DropWheel's tools for AI assistants (Claude and others), over the Model Context Protocol on
/// standard input and output. The assistant runs this program and asks for its tools; each call runs the same code
/// as the command of the same purpose and answers with the files it made. Everything stays on this PC.
/// </summary>
/// <remarks>
/// Both revisions of the protocol in use are answered: 2025-11-25, which begins with "initialize", and 2026-07-28,
/// which has no session and names its version in every request's _meta. Messages are one line of JSON each; nothing
/// else is ever written to the output (the log goes to standard error).
/// </remarks>
internal sealed class McpServer
{
    /// <summary>The revision without sessions, named in each request.</summary>
    internal const string Modern = "2026-07-28";

    /// <summary>The revisions that begin with "initialize", newest first.</summary>
    internal static readonly string[] Legacy = ["2025-11-25", "2025-06-18"];

    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";

    private readonly TextReader _input;
    private readonly Stream _output;
    private readonly TextWriter _log;
    private readonly McpRun _run;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _working = new();
    private readonly List<Task> _calls = [];

    /// <param name="run">Runs a command line of "petal" and gives what it did.</param>
    public McpServer(TextReader input, Stream output, TextWriter log, McpRun run)
    {
        _input = input;
        _output = output;
        _log = log;
        _run = run;
    }

    /// <summary>Answers until the input ends (the assistant closed it) or <paramref name="stop"/> is cancelled.</summary>
    public async Task ServeAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await _input.ReadLineAsync(stop);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null)
                break;
            if (line.Trim().Length == 0)
                continue;
            await HandleAsync(line, stop);
        }
        foreach (var cts in _working.Values)
            cts.Cancel();
        Task[] calls;
        lock (_calls)
            calls = [.. _calls];
        try
        {
            await Task.WhenAll(calls);
        }
        catch (Exception)
        {
            // Each call answers for itself; a cancelled one has nothing more to say.
        }
    }

    private async Task HandleAsync(string line, CancellationToken stop)
    {
        JsonObject message;
        try
        {
            message = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("Not an object.");
        }
        catch (JsonException)
        {
            await SendAsync(Error(null, -32700, "Parse error: each message must be one JSON object on one line."));
            return;
        }
        var id = message["id"]?.DeepClone();
        var method = message["method"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null;
        if (method is null)
        {
            // A reply to something this server never asks, or nonsense: a request gets an error, anything else nothing.
            if (id is not null && message["result"] is null && message["error"] is null)
                await SendAsync(Error(id, -32600, "Invalid request: \"method\" is missing."));
            return;
        }
        var parameters = message["params"] as JsonObject ?? [];
        if (id is null)
        {
            Notice(method, parameters);
            return;
        }

        // The revision without sessions names its version in every request.
        bool modern = false;
        if ((parameters["_meta"] as JsonObject)?[VersionKey] is JsonValue v && v.TryGetValue<string>(out var version))
        {
            if (version != Modern)
            {
                await SendAsync(Error(id, -32022, $"Unsupported protocol version {version}.",
                    new JsonObject { ["supported"] = new JsonArray(Modern, Legacy[0], Legacy[1]), ["requested"] = version }));
                return;
            }
            modern = true;
        }

        switch (method)
        {
            case "initialize":
                await SendAsync(Result(id, Initialize(parameters), modern));
                return;
            case "server/discover":
                await SendAsync(Result(id, Discover(), modern: true));
                return;
            case "ping":
                await SendAsync(Result(id, [], modern));
                return;
            case "tools/list":
            {
                var list = new JsonObject { ["tools"] = McpTools.List() };
                if (modern)
                {
                    list["ttlMs"] = 3_600_000;
                    list["cacheScope"] = "public";
                }
                await SendAsync(Result(id, list, modern));
                return;
            }
            case "tools/call":
                Call(id, parameters, modern, stop);
                return;
            default:
                await SendAsync(Error(id, -32601, $"Method not found: {method}."));
                return;
        }
    }

    /// <summary>A notification: only a cancellation needs doing.</summary>
    private void Notice(string method, JsonObject parameters)
    {
        if (method == "notifications/cancelled" && parameters["requestId"] is { } requestId && _working.TryGetValue(Key(requestId), out var cts))
            cts.Cancel();
    }

    private static JsonObject Initialize(JsonObject parameters)
    {
        var asked = parameters["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        // A version it supports is answered in kind; any other gets this server's latest, and the client decides.
        var version = asked is not null && Legacy.Contains(asked) ? asked : Legacy[0];
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = ServerInfo(),
            ["instructions"] = Instructions,
        };
    }

    private static JsonObject Discover() => new()
    {
        ["supportedVersions"] = new JsonArray(Modern, Legacy[0], Legacy[1]),
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["instructions"] = Instructions,
        ["ttlMs"] = 3_600_000,
        ["cacheScope"] = "public",
        ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo() },
    };

    private static JsonObject ServerInfo() => new()
    {
        ["name"] = "dropwheel",
        ["title"] = "DropWheel",
        ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
    };

    internal const string Instructions =
        "DropWheel's tools work on files on this PC: convert between formats, resize, compress, read the text in pictures, make "
        + "scans searchable, read documents aloud, take noise out of recordings, separate vocals, translate subtitles, describe "
        + "files and more. Give full paths. Results are saved beside the originals (or in out_folder) under new names: nothing is "
        + "ever overwritten. Each result lists the files made.";

    /// <summary>A tool call runs on its own, so others (and cancellations) are answered meanwhile.</summary>
    private void Call(JsonNode id, JsonObject parameters, bool modern, CancellationToken stop)
    {
        var key = Key(id);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (!_working.TryAdd(key, cts))
        {
            cts.Dispose();
            _ = SendAsync(Error(id, -32600, "Invalid request: that id is already in use."));
            return;
        }
        var call = Task.Run(async () =>
        {
            try
            {
                var name = parameters["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : null;
                if (name is null || McpTools.Find(name) is not { } tool)
                {
                    await SendAsync(Error(id, -32602, name is null ? "Invalid params: \"name\" is missing." : $"Unknown tool: {name}."));
                    return;
                }
                var arguments = parameters["arguments"] as JsonObject ?? [];
                var token = (parameters["_meta"] as JsonObject)?["progressToken"]?.DeepClone();
                var steps = token is null ? null : new Steps(this, token);
                JsonObject result;
                try
                {
                    var args = tool.CommandLine(arguments);
                    var report = await _run(args, steps is null ? null : steps.Tell, cts.Token);
                    result = McpTools.Answer(report);
                }
                catch (McpArgumentException ex)
                {
                    // The model asked for something the tool can't take: said so, so it can ask again.
                    result = McpTools.Problem(tool.Name, ex.Message);
                }
                // No step is told after the answer.
                if (steps is not null)
                    await steps.EndAsync();
                // Cancelled: nothing more is said about this request.
                if (cts.IsCancellationRequested)
                    return;
                await SendAsync(Result(id, result, modern));
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _log.WriteLine($"DropWheel MCP: {ex}");
                if (!cts.IsCancellationRequested)
                    await SendAsync(Result(id, McpTools.Problem("", $"DropWheel couldn't do it: {ex.Message}"), modern));
            }
            finally
            {
                _working.TryRemove(key, out _);
                cts.Dispose();
            }
        });
        lock (_calls)
        {
            _calls.RemoveAll(t => t.IsCompleted);
            _calls.Add(call);
        }
    }

    /// <summary>
    /// The steps of one call, as notifications/progress: a count that only goes up (a job of several files starts
    /// again at 0 % for each), with the file and its percentage as the message; at most five a second, and none
    /// once the answer is on its way.
    /// </summary>
    private sealed class Steps(McpServer server, JsonNode token)
    {
        private readonly Lock _gate = new();
        private Task _sent = Task.CompletedTask;
        private bool _ended;
        private int _count;
        private string _last = "";
        private long _lastAt;

        public void Tell(string name, double fraction)
        {
            var text = $"{name} {Math.Round(Math.Clamp(fraction, 0, 1) * 100)}%";
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (_ended || text == _last || now - _lastAt < 200 && fraction < 1)
                    return;
                _last = text;
                _lastAt = now;
                var message = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/progress",
                    ["params"] = new JsonObject { ["progressToken"] = token.DeepClone(), ["progress"] = ++_count, ["message"] = text },
                };
                _sent = _sent.ContinueWith(_ => server.SendAsync(message), TaskScheduler.Default).Unwrap();
            }
        }

        public Task EndAsync()
        {
            lock (_gate)
            {
                _ended = true;
                return _sent;
            }
        }
    }

    /// <summary>An id as a key: a number and a string of the same digits are different ids.</summary>
    private static string Key(JsonNode id) => id.ToJsonString();

    private static JsonObject Result(JsonNode id, JsonObject result, bool modern)
    {
        if (modern)
            result["resultType"] = "complete";
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
    }

    private static JsonObject Error(JsonNode? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null)
            error["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }

    private static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>One message, one line: compact JSON never holds a raw line break.</summary>
    private async Task SendAsync(JsonObject message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(Compact) + "\n");
        await _writing.WaitAsync();
        try
        {
            await _output.WriteAsync(bytes);
            await _output.FlushAsync();
        }
        catch (IOException)
        {
            // The assistant has gone: the input ends next, and the server with it.
        }
        finally
        {
            _writing.Release();
        }
    }
}

/// <summary>Runs a command line of "petal", telling each step of a long job to <c>progress</c>, and gives what it did.</summary>
internal delegate Task<Cli.Report> McpRun(IReadOnlyList<string> args, Action<string, double>? progress, CancellationToken ct);

/// <summary>"petal mcp" on this process's own standard input and output.</summary>
internal static class McpHost
{
    private const int StdInput = -10, StdOutput = -11, StdError = -12;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int which, IntPtr handle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int which);

    /// <summary>Kept open for the programs DropWheel starts, which may read their standard input.</summary>
    private static Microsoft.Win32.SafeHandles.SafeFileHandle? _nothing;

    public static async Task<int> RunAsync(bool allowed, CancellationToken stop)
    {
        // The messages are this server's alone. Its streams are opened first; then the process's standard input
        // becomes NUL and its output the error stream, so FFmpeg and the other programs DropWheel starts can't read
        // a message meant for the server or write into its answers, whatever they inherit.
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        _nothing = File.OpenHandle("NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Inheritable);
        SetStdHandle(StdInput, _nothing.DangerousGetHandle());
        SetStdHandle(StdOutput, GetStdHandle(StdError));
        Console.SetOut(Console.Error);
        Console.SetIn(TextReader.Null);

        using var reader = new StreamReader(input, new UTF8Encoding(false));
        // One job at a time: the tools are heavy, and an assistant may ask for several at once.
        var one = new SemaphoreSlim(1, 1);
        var server = new McpServer(reader, output, Console.Error, async (args, progress, ct) =>
        {
            if (!allowed)
                return McpTools.TrialOver(args.Count > 0 ? args[0] : "");
            await one.WaitAsync(ct);
            try
            {
                return await Cli.ReportAsync(args, progress, ct);
            }
            finally
            {
                one.Release();
            }
        });
        await server.ServeAsync(stop);
        return Cli.Ok;
    }
}

/// <summary>Arguments a tool can't take, said to the model so it can ask again.</summary>
internal sealed class McpArgumentException(string message) : Exception(message);
