using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using ImageMagick;
using Petal.Cli;

namespace Petal.Tests;

/// <summary>"petal mcp": DropWheel's tools for AI assistants over the Model Context Protocol (2025-11-25 and 2026-07-28).</summary>
public class McpServerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-mcp-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>A server on in-process pipes, and what it says, one message at a time.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.Out);
        private readonly AnonymousPipeServerStream _fromServer = new(PipeDirection.In);
        private readonly AnonymousPipeClientStream _serverIn, _serverOut;
        private readonly Channel<string> _said = Channel.CreateUnbounded<string>();
        private readonly Task _serving, _listening;
        private int _id;

        public Session(McpRun run)
        {
            _serverIn = new AnonymousPipeClientStream(PipeDirection.In, _toServer.ClientSafePipeHandle);
            _serverOut = new AnonymousPipeClientStream(PipeDirection.Out, _fromServer.ClientSafePipeHandle);
            var server = new McpServer(new StreamReader(_serverIn), _serverOut, TextWriter.Null, run);
            _serving = Task.Run(() => server.ServeAsync(CancellationToken.None));
            _listening = Task.Run(async () =>
            {
                using var reader = new StreamReader(_fromServer);
                while (await reader.ReadLineAsync() is { } line)
                    await _said.Writer.WriteAsync(line);
                _said.Writer.Complete();
            });
        }

        public List<string> Lines { get; } = [];

        public void Write(string line)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
            _toServer.Write(bytes);
            _toServer.Flush();
        }

        public void Send(JsonObject message) => Write(message.ToJsonString());

        /// <summary>The next message, or null if none comes within <paramref name="wait"/>.</summary>
        public async Task<JsonObject?> NextAsync(TimeSpan? wait = null)
        {
            using var cts = new CancellationTokenSource(wait ?? TimeSpan.FromSeconds(30));
            try
            {
                var line = await _said.Reader.ReadAsync(cts.Token);
                Lines.Add(line);
                return JsonNode.Parse(line)!.AsObject();
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        /// <summary>A request, and its answer; the notifications that come before it are kept in <paramref name="notes"/>.</summary>
        public async Task<JsonObject> AskAsync(string method, JsonObject? parameters = null, List<JsonObject>? notes = null, JsonNode? id = null)
        {
            id ??= ++_id;
            var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["method"] = method };
            if (parameters is not null)
                request["params"] = parameters;
            Send(request);
            while (true)
            {
                var message = await NextAsync() ?? throw new TimeoutException($"No answer to {method}.");
                if (message["id"] is null && message["method"] is not null)
                {
                    notes?.Add(message);
                    continue;
                }
                Assert.True(JsonNode.DeepEquals(id, message["id"]), $"Answer to another request: {message}");
                return message;
            }
        }

        public Task<JsonObject> CallAsync(string tool, JsonObject arguments, List<JsonObject>? notes = null, JsonNode? token = null)
        {
            var parameters = new JsonObject { ["name"] = tool, ["arguments"] = arguments };
            if (token is not null)
                parameters["_meta"] = new JsonObject { ["progressToken"] = token };
            return AskAsync("tools/call", parameters, notes);
        }

        /// <summary>Closes the input, as an assistant does when it is done: the server stops.</summary>
        public async Task CloseAsync()
        {
            _toServer.Dispose();
            await _serving.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            try { await CloseAsync(); } catch (ObjectDisposedException) { }
            _serverIn.Dispose();
            _serverOut.Dispose();
            await _listening.WaitAsync(TimeSpan.FromSeconds(10));
            _fromServer.Dispose();
        }
    }

    private static Task<Cli.Cli.Report> Real(IReadOnlyList<string> args, Action<string, double>? progress, CancellationToken ct) =>
        Cli.Cli.ReportAsync(args, progress, ct);

    private static Cli.Cli.Report Done(IReadOnlyList<string> args) => new() { Command = args[0], Lines = [string.Join(" | ", args)] };

    private static JsonObject Meta(string version) => new() { ["_meta"] = new JsonObject { ["io.modelcontextprotocol/protocolVersion"] = version } };

    private string Picture(string name)
    {
        var path = Path.Combine(_dir, name);
        using var image = new MagickImage(new MagickColor(200, 80, 30), 300, 200);
        image.Write(path);
        return path;
    }

    [Fact]
    public async Task Begins_with_initialize_in_the_revision_the_assistant_asks_for_or_its_own()
    {
        await using var session = new Session((a, _, _) => Task.FromResult(Done(a)));
        var hello = await session.AskAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
        });
        var result = hello["result"]!;
        Assert.Equal("2025-06-18", (string?)result["protocolVersion"]);
        Assert.False((bool)result["capabilities"]!["tools"]!["listChanged"]!);
        Assert.Equal("dropwheel", (string?)result["serverInfo"]!["name"]);
        Assert.Equal("DropWheel", (string?)result["serverInfo"]!["title"]);
        Assert.Contains("full paths", (string?)result["instructions"]);
        Assert.Null(result["resultType"]);

        // A notification gets no answer: the next thing said is the answer to ping.
        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        var ping = await session.AskAsync("ping");
        Assert.Equal("{}", ping["result"]!.ToJsonString());

        // A revision it doesn't know is answered with its newest, and the assistant decides.
        var newer = await session.AskAsync("initialize", new JsonObject { ["protocolVersion"] = "2099-01-01" });
        Assert.Equal("2025-11-25", (string?)newer["result"]!["protocolVersion"]);
    }

    [Fact]
    public async Task Answers_the_revision_without_sessions()
    {
        await using var session = new Session((a, _, _) => Task.FromResult(Done(a)));
        var discover = (await session.AskAsync("server/discover", Meta("2026-07-28")))["result"]!;
        Assert.Equal("complete", (string?)discover["resultType"]);
        Assert.Equal(new[] { "2026-07-28", "2025-11-25", "2025-06-18" }, discover["supportedVersions"]!.AsArray().Select(v => (string)v!).ToArray());
        Assert.NotNull(discover["capabilities"]!["tools"]);
        Assert.Equal("dropwheel", (string?)discover["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]);
        Assert.True((int)discover["ttlMs"]! > 0);
        Assert.Equal("public", (string?)discover["cacheScope"]);

        var list = (await session.AskAsync("tools/list", Meta("2026-07-28")))["result"]!;
        Assert.Equal("complete", (string?)list["resultType"]);
        Assert.Equal("public", (string?)list["cacheScope"]);
        Assert.Equal(McpTools.All.Count, list["tools"]!.AsArray().Count);

        var call = await session.AskAsync("tools/call", new JsonObject
        {
            ["name"] = "list_voices",
            ["arguments"] = new JsonObject(),
            ["_meta"] = Meta("2026-07-28")["_meta"]!.DeepClone(),
        });
        Assert.Equal("complete", (string?)call["result"]!["resultType"]);

        var unknown = await session.AskAsync("tools/list", Meta("2031-01-01"));
        Assert.Equal(-32022, (int)unknown["error"]!["code"]!);
        Assert.Equal("2031-01-01", (string?)unknown["error"]!["data"]!["requested"]);
        Assert.Contains("2026-07-28", unknown["error"]!["data"]!["supported"]!.AsArray().Select(v => (string)v!));
    }

    [Fact]
    public async Task Says_what_is_wrong_with_a_message_in_the_protocol_s_own_words()
    {
        await using var session = new Session((a, _, _) => Task.FromResult(Done(a)));

        session.Write("this is not JSON");
        var parse = await session.NextAsync();
        Assert.Equal(-32700, (int)parse!["error"]!["code"]!);
        Assert.Null(parse["id"]);

        Assert.Equal(-32601, (int)(await session.AskAsync("resources/list"))["error"]!["code"]!);
        Assert.Equal(-32602, (int)(await session.AskAsync("tools/call", new JsonObject { ["name"] = "format_disk" }))["error"]!["code"]!);
        Assert.Equal(-32602, (int)(await session.AskAsync("tools/call", new JsonObject()))["error"]!["code"]!);

        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 99 });
        Assert.Equal(-32600, (int)(await session.NextAsync())!["error"]!["code"]!);

        // A reply to nothing, and a notification it doesn't know, are let be.
        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 5, ["result"] = new JsonObject() });
        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/roots/list_changed" });
        Assert.NotNull((await session.AskAsync("ping"))["result"]);

        // Every message went out as one line of JSON.
        Assert.All(session.Lines, line => Assert.DoesNotContain('\n', line));
    }

    [Fact]
    public void Every_tool_is_described_as_the_protocol_asks()
    {
        Assert.Equal(McpTools.All.Count, McpTools.All.Select(t => t.Name).Distinct().Count());
        foreach (var tool in McpTools.List().Select(t => t!.AsObject()))
        {
            var name = (string)tool["name"]!;
            Assert.Matches(new Regex("^[a-z0-9_]{1,128}$"), name);
            Assert.False(string.IsNullOrWhiteSpace((string?)tool["title"]), name);
            Assert.True(((string)tool["description"]!).Length > 40, name);
            var input = tool["inputSchema"]!;
            Assert.Equal("object", (string?)input["type"]);
            Assert.False((bool)input["additionalProperties"]!);
            var properties = input["properties"]!.AsObject();
            foreach (var required in input["required"]?.AsArray() ?? [])
                Assert.True(properties.ContainsKey((string)required!), $"{name}: {required}");
            foreach (var (property, schema) in properties)
                Assert.False(string.IsNullOrWhiteSpace((string?)schema!["description"]), $"{name}.{property}");
            Assert.Equal("object", (string?)tool["outputSchema"]!["type"]);
            Assert.False((bool)tool["annotations"]!["destructiveHint"]!);
            Assert.False((bool)tool["annotations"]!["openWorldHint"]!);
        }
    }

    /// <summary>Every tool with every argument it takes, on a file that isn't there.</summary>
    private Dictionary<string, JsonObject> EveryArgument()
    {
        string missing = Path.Combine(_dir, "missing", "nothing.png");
        string psd = Path.Combine(_dir, "missing", "nothing.psd");
        string srt = Path.Combine(_dir, "missing", "nothing.srt");
        string doc = Path.Combine(_dir, "missing", "nothing.pdf");
        string outFolder = Path.Combine(_dir, "out");
        JsonArray Files(string path) => new(path);
        return new()
        {
            ["convert_files"] = new() { ["files"] = Files(missing), ["to"] = "webp", ["max_size"] = 800, ["quality"] = 80, ["dpi"] = 150, ["remove_metadata"] = true, ["include_subfolders"] = true, ["out_folder"] = outFolder },
            ["resize_images"] = new() { ["files"] = Files(missing), ["width"] = 640, ["to"] = "jpg", ["enlarge"] = true, ["ai_enlarge"] = false, ["out_folder"] = outFolder },
            ["compress_files"] = new() { ["files"] = Files(missing), ["strong"] = true, ["for_app"] = "whatsapp", ["out_folder"] = outFolder },
            ["zip_files"] = new() { ["files"] = Files(missing), ["output"] = Path.Combine(_dir, "a.zip"), ["password"] = "-starts-with-a-dash" },
            ["make_qr_code"] = new() { ["text"] = "--to looks like an option", ["output"] = Path.Combine(_dir, "code.svg") },
            ["read_text_in_picture"] = new() { ["file"] = missing },
            ["read_codes_in_picture"] = new() { ["file"] = missing },
            ["make_searchable"] = new() { ["files"] = Files(doc), ["out_folder"] = outFolder },
            ["read_document_aloud"] = new() { ["file"] = doc, ["voice"] = "Linda", ["speed"] = 1.25, ["out_folder"] = outFolder },
            ["list_voices"] = new(),
            ["remove_noise"] = new() { ["files"] = Files(missing), ["strength"] = "gentle", ["out_folder"] = outFolder },
            ["separate_vocals"] = new() { ["files"] = Files(missing), ["four_parts"] = true, ["out_folder"] = outFolder },
            ["translate_subtitles"] = new() { ["files"] = Files(srt), ["to"] = "ar", ["from"] = "en", ["out_folder"] = outFolder },
            ["file_info"] = new() { ["file"] = missing },
            ["list_formats"] = new() { ["file_or_format"] = "heic" },
            ["search_files"] = new() { ["query"] = "-receipts from march" },
            ["list_favourites"] = new(),
            ["list_recipes"] = new(),
            ["run_recipe"] = new() { ["recipe"] = "-no such recipe", ["files"] = Files(missing), ["out_folder"] = outFolder },
            ["picture_colours"] = new() { ["file"] = missing, ["count"] = 5, ["save_as"] = "css", ["out_folder"] = outFolder },
            ["photoshop_layers"] = new() { ["files"] = Files(psd), ["full_size"] = true, ["include_hidden"] = true, ["out_folder"] = outFolder },
            ["collect_project"] = new() { ["file"] = Path.Combine(_dir, "missing", "nothing.prproj"), ["leave_fonts"] = true, ["out_folder"] = outFolder },
        };
    }

    [Fact]
    public async Task Every_argument_of_every_tool_is_one_its_command_takes()
    {
        var every = EveryArgument();
        Assert.Equal(McpTools.All.Select(t => t.Name).Order(), every.Keys.Order());
        foreach (var tool in McpTools.All)
        {
            var arguments = every[tool.Name];
            // Each argument the tool lists is tried, so none is left out of this test.
            Assert.All(tool.Parameters, p => Assert.True(arguments.ContainsKey(p.Name) || p.Name is "favourite" or "max_size" or "height" or "percent", $"{tool.Name}.{p.Name}"));
            var line = tool.CommandLine(arguments);
            var report = await Cli.Cli.ReportAsync(line, null, CancellationToken.None);
            // The command took every option; what's left is that the file isn't there, or a model or setting it needs.
            // (An unknown recipe is a mistake in the request, said with the name as it was given.)
            bool fine = report.ExitCode != Cli.Cli.Usage
                        || tool.Name == "run_recipe" && report.Messages.Single() == "No recipe called \"-no such recipe\". See \"petal recipes\".";
            Assert.True(fine, $"{tool.Name}: {string.Join(" ", line)} → {report.ExitCode} {string.Join(" ", report.Messages)}");
        }
    }

    [Fact]
    public void A_value_that_looks_like_an_option_stays_a_value()
    {
        var made = McpTools.Find("make_qr_code")!.CommandLine(new JsonObject { ["text"] = "-x", ["output"] = @"C:\codes\x.png" });
        Assert.Equal(["qr", @"--output=C:\codes\x.png", "--", "-x"], made);

        var parsed = Arguments.Parse(["zip", "--", "--password", "-o"]);
        Assert.Equal(["zip", "--password", "-o"], parsed.Values);
        Assert.False(parsed.Has("password"));
    }

    [Fact]
    public async Task Arguments_the_tool_can_t_take_are_told_to_the_model_without_running_anything()
    {
        int runs = 0;
        await using var session = new Session((a, _, _) => { runs++; return Task.FromResult(Done(a)); });
        string picture = Path.Combine(_dir, "a.png");

        async Task<string> Refused(string tool, JsonObject arguments)
        {
            var result = (await session.CallAsync(tool, arguments))["result"]!;
            Assert.True((bool)result["isError"]!);
            var structured = result["structuredContent"]!;
            Assert.Equal(Cli.Cli.Usage, (int)structured["exitCode"]!);
            Assert.False((bool)structured["ok"]!);
            Assert.Equal(structured.ToJsonString(), JsonNode.Parse((string)result["content"]![0]!["text"]!)!.ToJsonString());
            return (string)structured["messages"]![0]!;
        }

        Assert.Contains("isn't a full path", await Refused("convert_files", new JsonObject { ["files"] = new JsonArray("a.png"), ["to"] = "webp" }));
        Assert.Contains("no argument \"format\"", await Refused("convert_files", new JsonObject { ["files"] = new JsonArray(picture), ["format"] = "webp" }));
        Assert.Contains("\"to\"", await Refused("convert_files", new JsonObject { ["files"] = new JsonArray(picture) }));
        Assert.Contains("needs \"files\"", await Refused("compress_files", new JsonObject()));
        Assert.Contains("list of full paths", await Refused("compress_files", new JsonObject { ["files"] = picture }));
        Assert.Contains("whatsapp", await Refused("compress_files", new JsonObject { ["files"] = new JsonArray(picture), ["for_app"] = "telegram" }));
        Assert.Contains("whole number", await Refused("resize_images", new JsonObject { ["files"] = new JsonArray(picture), ["width"] = 10.5 }));
        Assert.Contains("from 1 to 65000", await Refused("resize_images", new JsonObject { ["files"] = new JsonArray(picture), ["width"] = 0 }));
        Assert.Contains("exactly one", await Refused("resize_images", new JsonObject { ["files"] = new JsonArray(picture), ["width"] = 10, ["height"] = 10 }));
        Assert.Contains("must be a number", await Refused("read_document_aloud", new JsonObject { ["file"] = picture, ["speed"] = "fast" }));
        Assert.Contains("true or false", await Refused("separate_vocals", new JsonObject { ["files"] = new JsonArray(picture), ["four_parts"] = "yes" }));
        Assert.Equal(0, runs);

        // A choice is matched without minding capitals.
        var fine = (await session.CallAsync("translate_subtitles", new JsonObject { ["files"] = new JsonArray(picture), ["to"] = "AR" }))["result"]!;
        Assert.Contains("--to=ar", (string)fine["structuredContent"]!["lines"]![0]!);
    }

    [Fact]
    public async Task Runs_the_real_command_and_links_the_files_it_made()
    {
        var picture = Picture("sunset.png");
        var outFolder = Path.Combine(_dir, "made");
        await using var session = new Session(Real);
        var result = (await session.CallAsync("convert_files", new JsonObject
        {
            ["files"] = new JsonArray(picture),
            ["to"] = "webp",
            ["max_size"] = 150,
            ["out_folder"] = outFolder,
        }))["result"]!;

        Assert.False((bool)result["isError"]!);
        var made = Path.Combine(outFolder, "sunset.webp");
        var structured = result["structuredContent"]!;
        Assert.Equal(0, (int)structured["exitCode"]!);
        Assert.Equal(picture, (string?)structured["results"]![0]!["input"]);
        Assert.Equal(made, (string?)structured["results"]![0]!["outputs"]![0]);
        var link = result["content"]!.AsArray().Single(c => (string?)c!["type"] == "resource_link")!;
        Assert.Equal(new Uri(made).AbsoluteUri, (string?)link["uri"]);
        Assert.Equal("sunset.webp", (string?)link["name"]);
        using (var image = new MagickImage(made))
            Assert.Equal(150u, image.Width);

        // Asked again, it makes a new file beside the first rather than writing over it.
        var again = (await session.CallAsync("convert_files", new JsonObject { ["files"] = new JsonArray(picture), ["to"] = "webp", ["max_size"] = 150, ["out_folder"] = outFolder }))["result"]!;
        Assert.NotEqual(made, (string?)again["structuredContent"]!["results"]![0]!["outputs"]![0]);
        Assert.Equal(2, Directory.GetFiles(outFolder).Length);

        // A file that isn't there: an error the model can read, with nothing made.
        var missing = (await session.CallAsync("file_info", new JsonObject { ["file"] = Path.Combine(_dir, "gone.png") }))["result"]!;
        Assert.True((bool)missing["isError"]!);
        Assert.Contains("gone.png", (string)missing["structuredContent"]!["messages"]![0]!);

        // A tool that only reads gives its lines.
        var info = (await session.CallAsync("file_info", new JsonObject { ["file"] = picture }))["result"]!;
        Assert.False((bool)info["isError"]!);
        Assert.Contains(info["structuredContent"]!["lines"]!.AsArray(), l => ((string)l!).Contains("300 × 200"));
    }

    [Fact]
    public async Task Tells_the_steps_of_a_long_job_and_none_after_its_answer()
    {
        var finished = new TaskCompletionSource();
        await using var session = new Session(async (a, progress, ct) =>
        {
            for (int file = 0; file < 2; file++)
                for (int step = 0; step <= 10; step++)
                {
                    progress!($"file{file}.mp4", step / 10.0);
                    await Task.Delay(30, ct);
                }
            // Many steps at once are told a few at a time.
            for (int i = 0; i < 1000; i++)
                progress!("file1.mp4", 1);
            // A step told after the job's own end (a late Progress callback) isn't sent after the answer.
            _ = Task.Run(async () => { await finished.Task; progress!("late.mp4", 0.5); });
            return Done(a);
        });

        var notes = new List<JsonObject>();
        var answer = await session.CallAsync("convert_files", new JsonObject { ["files"] = new JsonArray(@"C:\a.mp4"), ["to"] = "webm" }, notes, token: 42);
        Assert.NotNull(answer["result"]);
        finished.SetResult();

        Assert.InRange(notes.Count, 4, 22);
        Assert.All(notes, n =>
        {
            Assert.Equal("notifications/progress", (string?)n["method"]);
            Assert.Equal(42, (int)n["params"]!["progressToken"]!);
        });
        var counts = notes.Select(n => (int)n["params"]!["progress"]!).ToList();
        Assert.Equal(counts.Order().Distinct().ToList(), counts);
        Assert.Contains(notes, n => (string?)n["params"]!["message"] == "file1.mp4 100%");
        Assert.Null(await session.NextAsync(TimeSpan.FromMilliseconds(500)));

        // Without a token, no steps are told.
        var quiet = new List<JsonObject>();
        await session.CallAsync("list_voices", new JsonObject(), quiet);
        Assert.Empty(quiet);
    }

    [Fact]
    public async Task A_cancelled_call_stops_and_is_answered_no_more_while_the_rest_go_on()
    {
        var started = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        await using var session = new Session(async (a, _, ct) =>
        {
            if (a[0] != "convert")
                return Done(a);
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                stopped.SetResult();
            }
            return Done(a);
        });

        session.Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "long",
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "convert_files", ["arguments"] = new JsonObject { ["files"] = new JsonArray(@"C:\a.mov"), ["to"] = "mp4" } },
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Answered while the long one runs.
        Assert.NotNull((await session.AskAsync("ping"))["result"]);

        session.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = "long", ["reason"] = "the user stopped it" } });
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(await session.NextAsync(TimeSpan.FromMilliseconds(500)));
        Assert.NotNull((await session.CallAsync("list_voices", new JsonObject()))["result"]);

        // The same id twice while the first runs is refused.
        var again = new TaskCompletionSource();
        await using var second = new Session(async (a, _, ct) => { again.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Done(a); });
        var call = new JsonObject { ["name"] = "list_voices", ["arguments"] = new JsonObject() };
        second.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = call.DeepClone() });
        await again.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(-32600, (int)(await second.AskAsync("tools/call", call, id: 1))["error"]!["code"]!);

        // Closing the input ends the server, and the call still running with it.
        await second.CloseAsync();
    }

    [Fact]
    public void Settings_copies_the_lines_that_start_this_server()
    {
        // The desktop install's Petal.com, or a build's petal-cli.exe when it is the only one there.
        Assert.Equal(Path.Combine(_dir, "Petal.com"), App.Shell.AssistantSetup.Command(false, _dir, @"C:\Users\me\AppData\Local"));
        File.WriteAllText(Path.Combine(_dir, "petal-cli.exe"), "");
        Assert.Equal(Path.Combine(_dir, "petal-cli.exe"), App.Shell.AssistantSetup.Command(false, _dir, @"C:\Users\me\AppData\Local"));
        File.WriteAllText(Path.Combine(_dir, "Petal.com"), "");
        Assert.Equal(Path.Combine(_dir, "Petal.com"), App.Shell.AssistantSetup.Command(false, _dir, @"C:\Users\me\AppData\Local"));
        // The Store's package: the alias Windows keeps for it.
        Assert.Equal(@"C:\Users\me\AppData\Local\Microsoft\WindowsApps\petal.exe", App.Shell.AssistantSetup.Command(true, _dir, @"C:\Users\me\AppData\Local"));

        const string command = @"C:\Users\Zeynep Ağa\AppData\Local\Programs\DropWheel\Petal.com";
        var server = JsonNode.Parse(App.Shell.AssistantSetup.Json(command))!["mcpServers"]!["dropwheel"]!;
        Assert.Equal(command, (string?)server["command"]);
        Assert.Equal(["mcp"], server["args"]!.AsArray().Select(a => (string)a!).ToList());
        Assert.Equal($"claude mcp add --scope user dropwheel -- \"{command}\" mcp", App.Shell.AssistantSetup.ClaudeCode(command));
        // VS Code names its servers under "servers", each with its type.
        var code = JsonNode.Parse(App.Shell.AssistantSetup.VsCode(command))!["servers"]!["dropwheel"]!;
        Assert.Equal(("stdio", command), ((string?)code["type"], (string?)code["command"]));
        Assert.Equal(["mcp"], code["args"]!.AsArray().Select(a => (string)a!).ToList());
    }

    [Fact]
    public async Task The_trial_s_end_is_said_in_each_answer()
    {
        await using var session = new Session((a, _, _) => Task.FromResult(McpTools.TrialOver(a[0])));
        var result = (await session.CallAsync("list_voices", new JsonObject()))["result"]!;
        Assert.True((bool)result["isError"]!);
        Assert.Equal(Cli.Cli.TrialOver, (int)result["structuredContent"]!["exitCode"]!);
        Assert.Contains("Microsoft Store", (string)result["structuredContent"]!["messages"]![0]!);
    }
}
