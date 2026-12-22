using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Petal.Cli;

/// <summary>
/// One of DropWheel's tools as an AI assistant sees it: a name, what it does, the arguments it takes (a JSON
/// Schema), and how they become a command line of "petal", so the tool runs exactly the code the command does.
/// </summary>
internal sealed record McpTool(
    string Name,
    string Title,
    string Description,
    IReadOnlyList<McpParameter> Parameters,
    Func<McpArguments, List<string>> Build,
    bool ReadOnly = false)
{
    /// <summary>The command line for these arguments; <see cref="McpArgumentException"/> says what is wrong with them.</summary>
    public List<string> CommandLine(JsonObject arguments) => Build(new McpArguments(this, arguments));

    public JsonObject ToJson()
    {
        var properties = new JsonObject();
        foreach (var p in Parameters)
            properties[p.Name] = p.Schema();
        var input = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false,
        };
        var required = Parameters.Where(p => p.Required).Select(p => (JsonNode)p.Name).ToArray();
        if (required.Length > 0)
            input["required"] = new JsonArray(required);
        return new JsonObject
        {
            ["name"] = Name,
            ["title"] = Title,
            ["description"] = Description,
            ["inputSchema"] = input,
            ["outputSchema"] = McpTools.ReportSchema(),
            ["annotations"] = new JsonObject
            {
                ["title"] = Title,
                ["readOnlyHint"] = ReadOnly,
                // Nothing is ever written over or deleted: results are always new files.
                ["destructiveHint"] = false,
                ["idempotentHint"] = ReadOnly,
                // Everything is done on this PC.
                ["openWorldHint"] = false,
            },
        };
    }
}

internal enum McpKind
{
    Text,
    Path,
    Paths,
    Integer,
    Number,
    Flag,
}

/// <summary>An argument of a tool. A path must be a full path (C:\… or \\server\…).</summary>
internal sealed record McpParameter(string Name, McpKind Kind, string Description, bool Required = false,
    string[]? Choices = null, double? Min = null, double? Max = null)
{
    public JsonObject Schema()
    {
        var schema = new JsonObject { ["description"] = Description };
        switch (Kind)
        {
            case McpKind.Paths:
                schema["type"] = "array";
                schema["items"] = new JsonObject { ["type"] = "string" };
                schema["minItems"] = 1;
                break;
            case McpKind.Integer:
                schema["type"] = "integer";
                break;
            case McpKind.Number:
                schema["type"] = "number";
                break;
            case McpKind.Flag:
                schema["type"] = "boolean";
                break;
            default:
                schema["type"] = "string";
                break;
        }
        if (Choices is not null)
            schema["enum"] = new JsonArray(Choices.Select(c => (JsonNode)c).ToArray());
        if (Min is { } min)
            schema["minimum"] = min;
        if (Max is { } max)
            schema["maximum"] = max;
        return schema;
    }
}

/// <summary>The arguments of one call, read and checked; anything wrong is said in words the model can act on.</summary>
internal sealed class McpArguments
{
    private readonly McpTool _tool;
    private readonly JsonObject _values;

    public McpArguments(McpTool tool, JsonObject values)
    {
        _tool = tool;
        _values = values;
        foreach (var (name, _) in values)
            if (tool.Parameters.All(p => p.Name != name))
                throw new McpArgumentException($"{tool.Name} has no argument \"{name}\". It takes: {string.Join(", ", tool.Parameters.Select(p => p.Name))}.");
        foreach (var p in tool.Parameters.Where(p => p.Required))
            if (values[p.Name] is null)
                throw new McpArgumentException($"{tool.Name} needs \"{p.Name}\": {p.Description}");
    }

    private McpParameter Parameter(string name) => _tool.Parameters.First(p => p.Name == name);

    public bool Has(string name) => _values[name] is not null;

    public string? Text(string name)
    {
        if (_values[name] is not { } node)
            return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var text))
            throw new McpArgumentException($"\"{name}\" must be text.");
        text = text.Trim();
        if (text.Length == 0)
            throw new McpArgumentException($"\"{name}\" is empty.");
        if (Parameter(name).Choices is { } choices)
        {
            var match = choices.FirstOrDefault(c => c.Equals(text, StringComparison.OrdinalIgnoreCase));
            text = match ?? throw new McpArgumentException($"\"{name}\" is one of {string.Join(", ", choices)}, not \"{text}\".");
        }
        return text;
    }

    public string? Path(string name) => Text(name) is { } path ? Full(name, path) : null;

    public List<string> Paths(string name)
    {
        if (_values[name] is not JsonArray array || array.Count == 0)
            throw new McpArgumentException($"\"{name}\" must be a list of full paths, for example [\"C:\\\\Users\\\\me\\\\photo.heic\"].");
        var paths = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var path) || path.Trim().Length == 0)
                throw new McpArgumentException($"Each item of \"{name}\" must be a path, as text.");
            paths.Add(Full(name, path.Trim()));
        }
        return paths;
    }

    /// <summary>A path the assistant gives must say where it is: a relative one would mean wherever DropWheel was started.</summary>
    private static string Full(string name, string path)
    {
        if (!System.IO.Path.IsPathFullyQualified(path))
            throw new McpArgumentException($"\"{path}\" in \"{name}\" isn't a full path. Give it from the drive, for example C:\\Users\\me\\Pictures\\photo.jpg.");
        return path;
    }

    public double? Number(string name)
    {
        if (_values[name] is not { } node)
            return null;
        // Read from its JSON text: a value made from an int won't give itself as a double.
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number
            || !double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            throw new McpArgumentException($"\"{name}\" must be a number.");
        var p = Parameter(name);
        if (p.Kind == McpKind.Integer && number != Math.Floor(number))
            throw new McpArgumentException($"\"{name}\" must be a whole number.");
        if (number < p.Min || number > p.Max)
            throw new McpArgumentException($"\"{name}\" must be from {p.Min} to {p.Max}.");
        return number;
    }

    public bool Flag(string name)
    {
        if (_values[name] is not { } node)
            return false;
        if (node is not JsonValue v || !v.TryGetValue<bool>(out var flag))
            throw new McpArgumentException($"\"{name}\" must be true or false.");
        return flag;
    }
}

/// <summary>The command line being built: options first, then "--" and the values, which can't be taken for options.</summary>
internal sealed class McpCommand(string command, McpArguments a)
{
    private readonly List<string> _options = [command];
    private readonly List<string> _values = [];

    /// <summary>An option with a value, given as --name=value so a value starting with "-" stays a value.</summary>
    public McpCommand Option(string option, string parameter)
    {
        if (a.Text(parameter) is { } value)
            _options.Add($"--{option}={value}");
        return this;
    }

    public McpCommand PathOption(string option, string parameter)
    {
        if (a.Path(parameter) is { } path)
            _options.Add($"--{option}={path}");
        return this;
    }

    public McpCommand NumberOption(string option, string parameter)
    {
        if (a.Number(parameter) is { } number)
            _options.Add($"--{option}={number.ToString(CultureInfo.InvariantCulture)}");
        return this;
    }

    public McpCommand FlagOption(string option, string parameter)
    {
        if (a.Flag(parameter))
            _options.Add($"--{option}");
        return this;
    }

    /// <summary>The folder the results go in; without it they go beside the originals.</summary>
    public McpCommand Out() => PathOption("out", "out_folder");

    public McpCommand Values(IEnumerable<string> values)
    {
        _values.AddRange(values);
        return this;
    }

    public List<string> Line() => [.. _options, "--", .. _values];
}

internal static class McpTools
{
    private static readonly string[] Languages = ["en", "ar", "tr", "fa", "ur", "id", "fr", "es"];

    private static McpParameter Files(string description) => new("files", McpKind.Paths, description, Required: true);

    private static McpParameter File(string description) => new("file", McpKind.Path, description, Required: true);

    private static readonly McpParameter OutFolder = new("out_folder", McpKind.Path,
        "Full path of a folder to save the results in (made if missing). Without it they are saved beside the originals.");

    private static McpCommand C(string command, McpArguments a) => new(command, a);

    public static readonly IReadOnlyList<McpTool> All =
    [
        new("convert_files", "Convert files",
            "Converts files to another format: pictures (jpg, png, webp, heic, avif, gif, tiff, ico, svg…), video (mp4, webm, mov, mkv, gif…), " +
            "audio (mp3, m4a, wav, flac, ogg, opus…), documents and PDFs (pdf, docx, txt, md, html, epub, xlsx, pptx, page pictures…), subtitles, " +
            "fonts, 3D models and archives. A folder gives every file in it that can become that format. Use list_formats to see what a file can " +
            "become. Results are new files; nothing is written over.",
            [
                Files("Full paths of the files or folders to convert."),
                new("to", McpKind.Text, "The format to make, by its extension: jpg, webp, pdf, docx, mp4, mp3, txt…"),
                new("favourite", McpKind.Text, "Instead of \"to\": the name of a favourite made in DropWheel's Settings (see list_favourites), with its format, size and quality."),
                new("max_size", McpKind.Integer, "Keep pictures and videos within this many pixels on their longest side.", Min: 16, Max: 20000),
                new("quality", McpKind.Integer, "1-100 for pictures, the bitrate in kbps for audio, the CRF for video (17 best … 28 small). Without it, DropWheel's own setting.", Min: 1, Max: 512),
                new("dpi", McpKind.Integer, "The resolution PDF pages, slides and documents are drawn at when they become pictures.", Min: 36, Max: 1200),
                new("remove_metadata", McpKind.Flag, "Leave the camera, place and dates out of pictures, videos and audio."),
                new("include_subfolders", McpKind.Flag, "For folders: also the files in their subfolders."),
                OutFolder,
            ],
            a =>
            {
                if (!a.Has("to") && !a.Has("favourite"))
                    throw new McpArgumentException("Say which format with \"to\" (for example \"webp\"), or name a favourite with \"favourite\".");
                return C("convert", a).Option("to", "to").Option("favourite", "favourite").NumberOption("max", "max_size")
                    .NumberOption("quality", "quality").NumberOption("dpi", "dpi").FlagOption("no-metadata", "remove_metadata")
                    .FlagOption("subfolders", "include_subfolders").Out().Values(a.Paths("files")).Line();
            }),

        new("resize_images", "Resize pictures",
            "Makes pictures smaller or larger. Give exactly one of max_size, width, height or percent. Pictures are only made larger " +
            "with enlarge (or ai_enlarge, which uses DropWheel's AI upscaler when it has been downloaded).",
            [
                Files("Full paths of the pictures."),
                new("max_size", McpKind.Integer, "The longest side, in pixels.", Min: 1, Max: 65000),
                new("width", McpKind.Integer, "The width in pixels; the height follows.", Min: 1, Max: 65000),
                new("height", McpKind.Integer, "The height in pixels; the width follows.", Min: 1, Max: 65000),
                new("percent", McpKind.Integer, "A percentage of the size now.", Min: 1, Max: 1000),
                new("to", McpKind.Text, "Also change the format, by its extension (jpg, png, webp…)."),
                new("enlarge", McpKind.Flag, "Allow pictures to be made larger than they are."),
                new("ai_enlarge", McpKind.Flag, "Make them larger with the AI upscaler."),
                OutFolder,
            ],
            a =>
            {
                int sizes = new[] { "max_size", "width", "height", "percent" }.Count(a.Has);
                if (sizes != 1)
                    throw new McpArgumentException("Give exactly one of max_size, width, height or percent.");
                return C("resize", a).NumberOption("max", "max_size").NumberOption("width", "width").NumberOption("height", "height")
                    .NumberOption("percent", "percent").Option("to", "to").FlagOption("enlarge", "enlarge").FlagOption("ai", "ai_enlarge")
                    .Out().Values(a.Paths("files")).Line();
            }),

        new("compress_files", "Compress files",
            "Makes pictures, videos, audio and PDFs smaller while they look and sound the same. for_app fits them to where they will be sent.",
            [
                Files("Full paths of the files."),
                new("strong", McpKind.Flag, "Smaller files, at some cost in quality."),
                new("for_app", McpKind.Text, "Fit them to an app's limits.", Choices: ["whatsapp", "email", "discord", "upload", "instagram"]),
                OutFolder,
            ],
            a => C("compress", a).FlagOption("strong", "strong").Option("for", "for_app").Out().Values(a.Paths("files")).Line()),

        new("zip_files", "Put files in a ZIP",
            "Puts files and folders into one ZIP archive, with a password if one is given (AES-256).",
            [
                Files("Full paths of the files and folders."),
                new("output", McpKind.Path, "Full path of the .zip to make. Without it, it is named after the first file, beside it."),
                new("password", McpKind.Text, "A password for the archive."),
            ],
            a => C("zip", a).PathOption("output", "output").Option("password", "password").Values(a.Paths("files")).Line()),

        new("make_qr_code", "Make a QR code",
            "Makes a QR code of a text or link, saved as a PNG or SVG picture.",
            [
                new("text", McpKind.Text, "The text or link to put in the code.", Required: true),
                new("output", McpKind.Path, "Full path of the picture to make, ending in .png or .svg.", Required: true),
            ],
            a => C("qr", a).PathOption("output", "output").Values([a.Text("text")!]).Line()),

        new("read_text_in_picture", "Read the text in a picture",
            "Reads the text in a picture (a screenshot, a photo of a page or a sign) with Windows' text recognition, and gives it.",
            [File("Full path of the picture.")],
            a => C("text", a).Values([a.Path("file")!]).Line(), ReadOnly: true),

        new("read_codes_in_picture", "Read QR codes and barcodes",
            "Reads the QR codes and barcodes in a picture, and gives what each holds.",
            [File("Full path of the picture.")],
            a => C("codes", a).Values([a.Path("file")!]).Line(), ReadOnly: true),

        new("make_searchable", "Make scans searchable",
            "Gives scanned PDFs, and pictures of pages, a text layer so their words can be searched and copied. Pictures of pages become one PDF.",
            [Files("Full paths of the PDFs or pictures."), OutFolder],
            a => C("searchable", a).Out().Values(a.Paths("files")).Line()),

        new("read_document_aloud", "Read a document aloud",
            "Reads a document (PDF, Word, text, Markdown, web page or e-book) aloud into an MP3, with a voice of this PC or DropWheel's natural voice.",
            [
                File("Full path of the document."),
                new("voice", McpKind.Text, "The voice's name, from list_voices. Without it, one that speaks the document's language."),
                new("speed", McpKind.Number, "How fast, from 0.5 to 2.", Min: 0.5, Max: 2),
                OutFolder,
            ],
            a => C("speak", a).Option("voice", "voice").NumberOption("speed", "speed").Out().Values([a.Path("file")!]).Line()),

        new("list_voices", "List the voices",
            "The voices read_document_aloud can use: the ones installed in Windows and DropWheel's natural ones.",
            [], a => C("voices", a).Line(), ReadOnly: true),

        new("remove_noise", "Take noise out of speech",
            "Takes background noise out of speech in recordings and videos, with DropWheel's AI model (downloaded once from DropWheel's window).",
            [
                Files("Full paths of the recordings or videos."),
                new("strength", McpKind.Text, "How much noise to take out (full by default).", Choices: ["gentle", "strong", "full"]),
                OutFolder,
            ],
            a => C("denoise", a).Option("strength", "strength").Out().Values(a.Paths("files")).Line()),

        new("separate_vocals", "Separate vocals and music",
            "Splits songs into the voice and the music, or four parts (vocals, drums, bass, the rest), with DropWheel's AI model.",
            [Files("Full paths of the songs or videos."), new("four_parts", McpKind.Flag, "Vocals, drums, bass and the rest, instead of two parts."), OutFolder],
            a => C("separate", a).FlagOption("four", "four_parts").Out().Values(a.Paths("files")).Line()),

        new("translate_subtitles", "Translate subtitles",
            "Translates subtitle files (SRT, VTT) on this PC, keeping their times, with DropWheel's translation models.",
            [
                Files("Full paths of the subtitle files."),
                new("to", McpKind.Text, "The language to translate into.", Required: true, Choices: Languages),
                new("from", McpKind.Text, "Their language; guessed when not given.", Choices: Languages),
                OutFolder,
            ],
            a => C("translate", a).Option("to", "to").Option("from", "from").Out().Values(a.Paths("files")).Line()),

        new("file_info", "Describe a file",
            "A file's format and size, and its pixels, colours, length, pages, layers, fonts or links, as fits the file.",
            [File("Full path of the file.")],
            a => C("info", a).Values([a.Path("file")!]).Line(), ReadOnly: true),

        new("list_formats", "What a file can become",
            "The formats a file, or a format, can be converted to with convert_files. Without an argument, every format DropWheel knows.",
            [new("file_or_format", McpKind.Text, "A full path, or a format's extension such as heic.")],
            a =>
            {
                var c = C("formats", a);
                return (a.Text("file_or_format") is { } what ? c.Values([what]) : c).Line();
            }, ReadOnly: true),

        new("search_files", "Search the PC's files",
            "Finds files on this PC by their words, and pictures and videos by what they show, with DropWheel's Search by Meaning " +
            "(it must be turned on in DropWheel's Settings, and works on the folders it has read).",
            [new("query", McpKind.Text, "What to look for, in words.", Required: true)],
            a => C("search", a).Values([a.Text("query")!]).Line(), ReadOnly: true),

        new("list_favourites", "List the favourites",
            "The favourites made in DropWheel's Settings, which convert_files can use by name.",
            [], a => C("favourites", a).Line(), ReadOnly: true),

        new("list_recipes", "List the recipes",
            "The recipes made in DropWheel's Settings (several steps in a row), which run_recipe runs.",
            [], a => C("recipes", a).Line(), ReadOnly: true),

        new("run_recipe", "Run a recipe",
            "Runs one of the recipes made in DropWheel's Settings on files.",
            [new("recipe", McpKind.Text, "The recipe's name, from list_recipes.", Required: true), Files("Full paths of the files."), OutFolder],
            a => C("run", a).Out().Values([a.Text("recipe")!, .. a.Paths("files")]).Line()),

        new("picture_colours", "The colours of a picture",
            "The main colours of a picture, listed, or saved as swatches for design apps and code.",
            [
                File("Full path of the picture."),
                new("count", McpKind.Integer, "How many colours.", Min: 3, Max: 12),
                new("save_as", McpKind.Text, "Save them as this kind of file instead of listing them.", Choices: ["ase", "aco", "css", "json", "gpl", "png"]),
                OutFolder,
            ],
            a => C("colours", a).NumberOption("count", "count").Option("as", "save_as").Out().Values([a.Path("file")!]).Line()),

        new("photoshop_layers", "Save Photoshop layers",
            "Saves every layer of a Photoshop file as a PNG named after it.",
            [
                Files("Full paths of the PSD files."),
                new("full_size", McpKind.Flag, "Each layer on a canvas the size of the document, in its place, instead of cropped."),
                new("include_hidden", McpKind.Flag, "Hidden layers too."),
                OutFolder,
            ],
            a => C("layers", a).FlagOption("full", "full_size").FlagOption("hidden", "include_hidden").Out().Values(a.Paths("files")).Line()),

        new("collect_project", "Collect a project",
            "Copies a Premiere, After Effects, InDesign or IDML project into a folder with every file it uses (and its fonts), ready to send.",
            [File("Full path of the project."), new("leave_fonts", McpKind.Flag, "Don't copy the fonts."), OutFolder],
            a => C("collect", a).FlagOption("no-fonts", "leave_fonts").Out().Values([a.Path("file")!]).Line()),
    ];

    public static McpTool? Find(string name) => All.FirstOrDefault(t => t.Name == name);

    public static JsonArray List() => new(All.Select(t => (JsonNode)t.ToJson()).ToArray());

    /// <summary>What every tool answers: the --json report of its command.</summary>
    public static JsonObject ReportSchema()
    {
        static JsonObject Strings() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };
        static JsonObject Problems() => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["input"] = new JsonObject { ["type"] = "string" }, ["reason"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("input", "reason"),
            },
        };
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string" },
                ["exitCode"] = new JsonObject { ["type"] = "integer", ["description"] = "0 done; 1 some failed; 2 asked wrongly; 3 nothing to work on; 5 trial over." },
                ["ok"] = new JsonObject { ["type"] = "boolean" },
                ["results"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Each file worked on, and the files made from it.",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["input"] = new JsonObject { ["type"] = "string" }, ["outputs"] = Strings() },
                        ["required"] = new JsonArray("input", "outputs"),
                    },
                },
                ["failures"] = Problems(),
                ["skipped"] = Problems(),
                ["lines"] = Strings(),
                ["messages"] = Strings(),
            },
            ["required"] = new JsonArray("command", "exitCode", "ok", "results", "failures", "skipped", "lines", "messages"),
        };
    }

    private static readonly JsonSerializerOptions Compact = new(Cli.JsonOut) { WriteIndented = false };

    /// <summary>
    /// The answer to a call: the report as structured content and as text, and a link to each file made. It is an
    /// error only when nothing was made and the command didn't end well; files made alongside failures are kept.
    /// </summary>
    public static JsonObject Answer(Cli.Report report)
    {
        var structured = JsonSerializer.SerializeToNode(report, Compact)!.AsObject();
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString(Compact) });
        foreach (var made in report.Results)
            foreach (var path in made.Outputs)
                content.Add(new JsonObject
                {
                    ["type"] = "resource_link",
                    ["uri"] = new Uri(path).AbsoluteUri,
                    ["name"] = System.IO.Path.GetFileName(path),
                });
        return new JsonObject
        {
            ["content"] = content,
            ["structuredContent"] = structured,
            ["isError"] = report.ExitCode != Cli.Ok && report.Results.Count == 0,
        };
    }

    /// <summary>A call that couldn't start: said in words, with a report like any other.</summary>
    public static JsonObject Problem(string tool, string message) =>
        Answer(new Cli.Report { Command = tool, ExitCode = Cli.Usage, Messages = [message] });

    public static Cli.Report TrialOver(string command) => new()
    {
        Command = command,
        ExitCode = Cli.TrialOver,
        Messages = ["DropWheel's trial is over. Buy DropWheel in the Microsoft Store to keep using its tools."],
    };
}
