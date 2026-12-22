using Petal.Engines.Files.Design;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ImageMagick;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Core.Tools;
using Petal.Engines.Documents;
using Petal.Engines.Documents.Pdf;
using Petal.Engines.Files.Archives;
using Petal.Engines.Files.Subtitles;
using Petal.Engines.Imaging;
using Petal.Engines.Media;
using F = Petal.Core.Formats.Formats;

namespace Petal.Cli;

/// <summary>The commands. Results are printed one path per line, so they can be piped.</summary>
internal sealed class Cli(TextWriter output, TextWriter error, bool showProgress)
{
    /// <summary>The exit codes, as "petal help" lists them.</summary>
    internal const int Ok = 0, Failed = 1, Usage = 2, NothingToDo = 3, NotRunning = 4, TrialOver = 5, Cancelled = 130;

    /// <summary>With --json: what the command did, written as one JSON object when it ends.</summary>
    private Report? _report;

    /// <summary>With --json while watching: each file's outcome is written here as a line of JSON as it happens.</summary>
    private TextWriter? _events;

    private ConverterRegistry? _converters;

    /// <summary>The quality defaults from Settings, read once per command.</summary>
    private ConversionSettings? _defaults;

    private static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    private ConverterRegistry Converters => _converters ??= CreateConverters();

    /// <summary>The same engines, in the same order, as the app.</summary>
    private static ConverterRegistry CreateConverters()
    {
        try { MagickNET.SetLogEvents(LogEventTypes.None); OpenCL.IsEnabled = false; } catch { /* older ImageMagick builds */ }
        var converters = new ConverterRegistry();
        converters.Register(new ImageConverter());
        converters.Register(new PaletteConverter());
        converters.Register(new MediaConverter());
        converters.Register(new ArchiveConverter());
        converters.Register(new Petal.Engines.Files.Models.ModelConverter());
        converters.Register(new Petal.Engines.Files.Drawings.DrawingConverter());
        converters.Register(new SubtitleConverter());
        converters.Register(new Petal.Engines.Files.Fonts.FontConverter());
        converters.Register(new Petal.Engines.Documents.IWork.IWorkConverter());
        DocumentEngine.Register(converters);
        return converters;
    }

    public Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct) =>
        args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase))
            ? RunJsonAsync(args.Where(a => !a.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToList(), ct)
            : RunCommandAsync(args, ct);

    /// <summary>
    /// --json: the command runs as usual, and what it did is written as one JSON object (the files made, the
    /// ones that failed or were skipped, what it printed, its exit code). "petal watch" also writes a line of
    /// JSON for each file as it is done.
    /// </summary>
    private async Task<int> RunJsonAsync(List<string> args, CancellationToken ct)
    {
        var lines = new StringWriter();
        var messages = new StringWriter();
        var report = new Report { Command = args.Count > 0 ? args[0].ToLowerInvariant() : "help" };
        var inner = new Cli(lines, messages, showProgress: false) { _report = report, _events = output };
        report.ExitCode = await inner.RunCommandAsync(args, ct);
        report.Lines = Split(lines.ToString());
        report.Messages = Split(messages.ToString());
        output.WriteLine(JsonSerializer.Serialize(report, JsonOut));
        return report.ExitCode;

        static List<string> Split(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>
    /// A command run for another program ("petal mcp"): what it did, as --json gives it, with each step of a long job
    /// told to <paramref name="progress"/>. Nothing is written to the console.
    /// </summary>
    internal static async Task<Report> ReportAsync(IReadOnlyList<string> args, Action<string, double>? progress, CancellationToken ct)
    {
        var lines = new StringWriter();
        var messages = new StringWriter();
        var report = new Report { Command = args.Count > 0 ? args[0].ToLowerInvariant() : "help" };
        var inner = new Cli(lines, messages, showProgress: false) { _report = report, Progressed = progress };
        report.ExitCode = await inner.RunCommandAsync(args, ct);
        report.Lines = Split(lines.ToString());
        report.Messages = Split(messages.ToString());
        return report;

        static List<string> Split(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>Told each step of a long job, whether or not it is shown in the console.</summary>
    internal Action<string, double>? Progressed { get; init; }

    internal static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal sealed class Report
    {
        public string Command { get; set; } = "";
        public int ExitCode { get; set; }
        public bool Ok => ExitCode == Cli.Ok;
        public List<Made> Results { get; } = [];
        public List<Problem> Failures { get; } = [];
        public List<Problem> Skipped { get; } = [];
        public List<string> Lines { get; set; } = [];
        public List<string> Messages { get; set; } = [];
    }

    internal sealed record Made(string Input, IReadOnlyList<string> Outputs);

    internal sealed record Problem(string Input, string Reason);

    private async Task<int> RunCommandAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0 || args[0] is "help" or "--help" or "-h" or "/?")
        {
            output.Write(Help);
            return Ok;
        }
        var rest = args.Skip(1).ToList();
        // The AI commands look for the models where the user keeps them (Settings › AI › Change Folder…).
        if (Petal.Core.Models.ModelStore.Folder == Petal.Core.Models.ModelStore.DefaultFolder)
            Petal.Core.Models.ModelStore.Folder = Petal.Core.Models.ModelStore.FolderFor(UserModelsFolder());
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "convert" => await ConvertAsync(Arguments.Parse(rest, PresetFlags), ct),
                "watch" => await WatchAsync(Arguments.Parse(rest, [.. PresetFlags, "existing"]), ct),
                "favourites" or "favorites" => ListFavourites(),
                "resize" => await ResizeAsync(Arguments.Parse(rest, "enlarge", "ai"), ct),
                "compress" => await CompressAsync(Arguments.Parse(rest, "strong"), ct),
                "zip" => await ZipAsync(Arguments.Parse(rest), ct),
                "qr" => await QrAsync(Arguments.Parse(rest)),
                "text" => await TextAsync(Arguments.Parse(rest), ct),
                "searchable" => await SearchableAsync(Arguments.Parse(rest), ct),
                "speak" => await SpeakAsync(Arguments.Parse(rest), ct),
                "denoise" => await DenoiseAsync(Arguments.Parse(rest), ct),
                "separate" => await SeparateAsync(Arguments.Parse(rest, "four"), ct),
                "translate" => await TranslateAsync(Arguments.Parse(rest), ct),
                "ask" => await AskAsync(Arguments.Parse(rest, "run"), ct),
                "search" => Search(Arguments.Parse(rest)),
                "voices" => Voices(),
                "codes" => await CodesAsync(Arguments.Parse(rest), ct),
                "info" => await InfoAsync(Arguments.Parse(rest), ct),
                "layers" => await LayersAsync(Arguments.Parse(rest, "full", "hidden"), ct),
                "slim" => await SlimAsync(Arguments.Parse(rest), ct),
                "preview" => await PreviewAsync(Arguments.Parse(rest), ct),
                "collect" => await CollectAsync(Arguments.Parse(rest, "no-fonts"), ct),
                "colours" or "colors" => ColoursCommand(Arguments.Parse(rest)),
                "palette" => PaletteCommand(Arguments.Parse(rest)),
                "formats" => Formats(Arguments.Parse(rest)),
                "recipes" => ListRecipes(),
                "run" => await RunRecipeAsync(Arguments.Parse(rest), ct),
                "do" => await AskPetalAsync(new() { ["cmd"] = "do", ["action"] = One(rest, "petal do <petal>") }, ct),
                "open-wheel" => await AskPetalAsync(new() { ["cmd"] = "wheel", ["name"] = One(rest, "petal open-wheel <name>") }, ct),
                "commands" => await AskPetalAsync(new() { ["cmd"] = "commands", ["text"] = string.Join(' ', rest) }, ct),
                "with" => await WithAsync(rest, ct),
                "float" => await WithAsync(["action:Float", .. rest], ct),
                "actions" => await ActionsAsync(ct),
                "status" => await StatusAsync(ct),
                "version" or "--version" or "-v" => Print($"DropWheel {Version}"),
                _ => throw new UsageException($"Unknown command \"{args[0]}\". Try \"petal help\"."),
            };
        }
        catch (UsageException ex)
        {
            ClearProgress();
            error.WriteLine(ex.Message);
            return Usage;
        }
        catch (NothingToDoException ex)
        {
            ClearProgress();
            error.WriteLine(ex.Message);
            return NothingToDo;
        }
        catch (OperationCanceledException)
        {
            ClearProgress();
            error.WriteLine("Cancelled.");
            return Cancelled;
        }
        catch (Exception ex)
        {
            // A folder that isn't there, a file another program holds, a read-only place: said in a line, with
            // the documented exit code and, with --json, the JSON object all the same.
            ClearProgress();
            error.WriteLine(ex.Message);
            return Failed;
        }
    }

    private int Print(string line)
    {
        output.WriteLine(line);
        return Ok;
    }

    public const string Help = """
        DropWheel — convert and tidy up files from the command line.

        Usage:
          petal convert <files or folders> (--to <format> | --favourite <name>)
                       [--max <px>] [--quality <n>] [--dpi <n>] [--no-metadata]
                       [--subfolders] [--out <folder>]
          petal watch <folder> (--to <format> | --favourite <name>) [the same options]
                       [--existing]   Converts each new file as it arrives, until Ctrl+C
          petal favourites          The favourites made in DropWheel's Settings
          petal resize <images> (--max <px> | --width <px> | --height <px> | --percent <n>)
                       [--to <format>] [--enlarge] [--ai] [--out <folder>]
          petal compress <files> [--strong | --for whatsapp|email|discord|upload|instagram] [--out <folder>]
          petal zip <files or folders> [-o <archive.zip>] [--password <text>]
          petal qr <text> [-o <code.png | code.svg>]
          petal text <image>        Print the text in a picture
          petal speak <document> [--voice <name>] [--speed <0.5-2>] [--out <folder>]
                                    Reads a document aloud into an MP3
          petal voices              The voices installed, and the natural ones DropWheel can use
          petal denoise <files> [--strength gentle|strong|full] [--out <folder>]
                                    Takes noise out of speech in recordings and videos
          petal separate <files> [--four] [--out <folder>]
                                    Splits songs into vocals and music (or four parts)
          petal translate <subtitles> --to <language> [--from <language>] [--out <folder>]
                                    Subtitles (SRT, VTT) into en, ar, tr, fa, ur, id, fr or es
          (These three use AI models DropWheel downloads once, from its windows.)
          petal searchable <pdfs or pictures> [--out <folder>]
                                    Scans get a text layer so they can be searched and copied
                                    (pictures of pages become one PDF)
          petal codes <image>       Print the QR codes and barcodes in a picture
          petal info <file>         Format, size, dimensions or duration; layers, pages, fonts and links of Adobe files
          petal layers <psd> [--full] [--hidden] [--out <folder>]
                                    Every layer of a Photoshop file as a PNG named after it
          petal slim <psd>          A copy without Photoshop's hidden document history
          petal preview <eps|indd|xd>  The preview picture stored in the file, as a PNG
          petal collect <project> [--no-fonts] [--out <folder>]
                                    A Premiere, After Effects, InDesign or IDML project with every file it uses
          petal colours <picture> [--count <3-12>] [--as ase|aco|css|json|gpl|png] [--out <folder>]
                                    The main colours of a picture, as swatches
          petal palette <ase|aco> [--as css|json|gpl|png|ase|aco] [--out <folder>]
                                    The colours of a swatch file, listed or saved for code and other apps
          petal formats [<file>]    What each format (or this file) converts to
          petal ask "<request>" <files> [--run] [--out <folder>]
                                    Says what DropWheel would do for a request in plain words
                                    (English or Arabic); --run does it
          petal search <words>      Files found by Search by Meaning (turn it on in DropWheel's Settings)
          petal recipes             The recipes made in DropWheel's Settings
          petal run <recipe> <files> [--out <folder>]   Runs a recipe on the files
          petal version
          petal mcp                 DropWheel's tools for AI assistants (Claude and others), over the
                                    Model Context Protocol on standard input and output. The assistant
                                    runs it; DropWheel's Settings › Work & Sharing gives the lines to add.

        The running DropWheel (turn on "Let other programs run petals" in Settings):
          petal actions             The petals that "petal do" can run, and the wheels
          petal do <petal>          Runs a petal of the wheels without files, e.g. screen.full
          petal open-wheel <name>   Opens a wheel under the pointer, e.g. Work
          petal commands [<text>]   Opens the command palette, with the text typed in it
          petal with <petal> <files>  A petal of the file wheels on files: a format (webp),
                                    tool:Compress, action:Zip, or a favourite's or recipe's name
          petal float <file>        Floats a file above the other windows, shown by DropWheel
          petal status              Whether DropWheel is running, and its version

        Notes:
          Wildcards work everywhere: petal convert *.heic --to jpg
          A folder gives every file in it (--subfolders: and in its subfolders) that can
          become that format; the others are skipped. With --out, results keep their subfolder.
          --favourite uses a favourite from DropWheel's Settings by its name: its format, size,
          quality, resolution, metadata, folder and file names. Options given as well change it.
          --dpi is the resolution PDF pages, slides and documents are drawn at as pictures.
          --no-metadata leaves the camera, place and dates out of pictures, videos and audio.
          "petal watch" also converts files that were already there with --existing; files it
          makes itself, and files still being written, are left alone.
          --json (any command): one JSON object when the command ends, with "results"
          (input and outputs), "failures", "skipped", the lines it printed and "exitCode".
          While watching, a line of JSON is also written for each file as it is done.
          --max keeps pictures and videos within that many pixels on the longest side.
          --quality is 1-100 for pictures, the bitrate in kbps for audio, and the CRF for
          video (17 best ... 28 small). Without it, the quality set in DropWheel is used.
          Results are saved beside the originals unless --out names a folder; nothing is
          ever overwritten. Each saved path is printed on its own line.

        Exit codes:
          0    Done.
          1    One or more files failed; the others are done.
          2    The command was typed wrong: an unknown command or option, a missing value.
          3    Nothing to work on: no file matches, or none can become that format.
          4    DropWheel isn't running, or doesn't let other programs in.
          5    DropWheel's trial is over.
          130  Stopped with Ctrl+C. "petal watch" stops this way and ends with 0 (1 after a failure).

        """;

    // ---------- the running Petal ----------

    private static string One(List<string> rest, string usage) =>
        rest.Count == 1 ? rest[0] : throw new UsageException("Usage: " + usage);

    /// <summary>Asks the running Petal; a failure is printed and is an error.</summary>
    private async Task<int> AskPetalAsync(System.Text.Json.Nodes.JsonObject request, CancellationToken ct)
    {
        var answer = await Petal.Core.Util.PetalApi.SendAsync(request, null, ct);
        if (answer is null)
        {
            error.WriteLine("DropWheel isn't running, or \"Let other programs run petals\" is off in its Settings.");
            return NotRunning;
        }
        if (answer["ok"]?.GetValue<bool>() != true)
        {
            error.WriteLine(answer["error"]?.GetValue<string>() ?? "DropWheel said no.");
            return Failed;
        }
        return Ok;
    }

    private async Task<int> WithAsync(List<string> rest, CancellationToken ct)
    {
        if (rest.Count < 2)
            throw new UsageException("Usage: petal with <petal> <files>");
        var files = Arguments.Parse(rest.Skip(1).ToList()).Files();
        var list = new System.Text.Json.Nodes.JsonArray(files.Select(f => (System.Text.Json.Nodes.JsonNode)Path.GetFullPath(f)).ToArray());
        return await AskPetalAsync(new() { ["cmd"] = "files", ["petal"] = rest[0], ["files"] = list }, ct);
    }

    private async Task<int> ActionsAsync(CancellationToken ct)
    {
        var answer = await Petal.Core.Util.PetalApi.SendAsync(new() { ["cmd"] = "actions" }, null, ct);
        if (answer is null)
            return await AskPetalAsync(new() { ["cmd"] = "status" }, ct);
        if (answer["actions"] is not System.Text.Json.Nodes.JsonArray actions)
            return await AskPetalAsync(new() { ["cmd"] = "actions" }, ct);
        foreach (var group in actions.GroupBy(a => a?["section"]?.GetValue<string>() ?? ""))
        {
            output.WriteLine(group.Key);
            foreach (var a in group)
                output.WriteLine($"  {a?["id"]?.GetValue<string>(),-22} {a?["name"]?.GetValue<string>()}");
        }
        if (answer["wheels"] is System.Text.Json.Nodes.JsonArray wheels)
        {
            output.WriteLine("Wheels");
            foreach (var w in wheels)
                output.WriteLine($"  {w?["name"]?.GetValue<string>()}{(w?["on"]?.GetValue<bool>() == false ? " (off)" : "")}");
        }
        return Ok;
    }

    private async Task<int> StatusAsync(CancellationToken ct)
    {
        var answer = await Petal.Core.Util.PetalApi.SendAsync(new() { ["cmd"] = "status" }, TimeSpan.FromSeconds(3), ct);
        if (answer is null)
        {
            output.WriteLine("DropWheel isn't running (or doesn't let other programs in).");
            return NotRunning;
        }
        output.WriteLine($"DropWheel {answer["version"]?.GetValue<string>()} is running{(answer["paused"]?.GetValue<bool>() == true ? ", paused" : "")}.");
        return Ok;
    }

    // ---------- convert ----------

    private static readonly string[] PresetFlags = ["no-metadata", "subfolders"];

    private static readonly string[] PresetOptions = ["to", "max", "quality", "dpi", "no-metadata", "favourite", "favorite", "subfolders", "out"];

    private async Task<int> ConvertAsync(Arguments a, CancellationToken ct)
    {
        a.Only(PresetOptions);
        var favourite = PresetFrom(a);
        var inputs = a.FilesAndFolders(a.Has("subfolders"));
        var outDir = a.OutputFolder() ?? favourite.FolderIfThere;
        int failures = 0, done = 0, skipped = 0;
        foreach (var input in inputs)
        {
            switch (await ConvertOneAsync(input, favourite, outDir, null, ct))
            {
                case Outcome.Done: done++; break;
                case Outcome.Failed: failures++; break;
                default: skipped++; break;
            }
        }
        if (skipped > 0)
            Note(skipped == 1 ? $"Skipped 1 file that can't become {favourite.Target!.Label}." : $"Skipped {skipped} files that can't become {favourite.Target!.Label}.");
        if (done == 0 && failures == 0)
            throw new NothingToDoException($"Nothing there can become {favourite.Target!.Label}.");
        return failures == 0 ? Ok : Failed;
    }

    private enum Outcome { Done, Failed, Skipped }

    /// <summary>
    /// One file through the favourite (or the options that make one). A file found in a folder that can't
    /// become the format is skipped, not a failure. <paramref name="made"/> collects what is made, for
    /// "petal watch" to leave alone.
    /// </summary>
    private async Task<Outcome> ConvertOneAsync(Input input, Favourite favourite, string? outDir, ISet<string>? made, CancellationToken ct)
    {
        var file = input.File;
        var target = favourite.Target!;
        var from = F.FromPath(file);
        string? problem = from is null ? "DropWheel doesn't know this kind of file."
            : favourite.ConverterFor(from, Converters) is null
                ? from == target
                    ? $"It's already {target.Label}. Add --max or --quality to make a smaller copy."
                    : $"{from.Label} can't be converted to {target.Label}{(ConversionMatrix.CanConvert(from, target) ? " on this PC (a helper program is missing)" : "")}."
                : null;
        if (problem is not null)
        {
            if (input.Root is null)
            {
                Fail(file, problem);
                return Outcome.Failed;
            }
            Skip(file, problem);
            return Outcome.Skipped;
        }
        var converter = favourite.ConverterFor(from!, Converters)!;
        var dir = outDir;
        if (dir is not null && input.Root is not null)
        {
            // A folder's subfolders are kept under --out.
            var sub = Path.GetRelativePath(input.Root, Path.GetDirectoryName(file)!);
            if (sub != ".")
                dir = Path.Combine(dir, sub);
            Directory.CreateDirectory(dir);
        }
        var path = OutputFor(file, from!, favourite, dir);
        made?.Add(path);
        var settings = favourite.Apply(_defaults ??= UserDefaults());
        var failed = await StepAsync(file, async progress =>
        {
            var result = await converter.ConvertAsync(new ConversionJob(file, from!, target, path, settings), progress, ct);
            foreach (var output in result.OutputPaths)
                made?.Add(output);
            return result.OutputPaths;
        }, ct);
        return failed == 0 ? Outcome.Done : Outcome.Failed;
    }

    /// <summary>Where one file's result goes: under the favourite's name pattern, or as DropWheel names results.</summary>
    internal static string OutputFor(string file, FileFormat from, Favourite favourite, string? dir)
    {
        var target = favourite.Target!;
        if (PresetNaming.Stem(favourite.NamePattern, file, FavouriteLabel(favourite), DateTime.Now) is { } stem)
            return OutputNaming.Unique(dir ?? Path.GetDirectoryName(file)!, stem, target.WriteExtension);
        return from == target
            ? OutputNaming.WithSuffix(file, SameFormatSuffix(favourite), target.WriteExtension, dir)
            : OutputNaming.ForConversion(file, target, dir);
    }

    /// <summary>
    /// The favourite to convert with: --favourite from Settings, or one made of --to; --max, --quality, --dpi
    /// and --no-metadata change either.
    /// </summary>
    private static Favourite PresetFrom(Arguments a)
    {
        Favourite favourite;
        if (a.Get("favourite", "favorite") is { } name)
        {
            favourite = FindFavourite(name, UserFavourites()).Copy();
            if (a.Get("to") is { } to)
                favourite.Format = FormatNamed(to).Id;
        }
        else
        {
            favourite = new Favourite { Format = FormatNamed(a.Get("to") ?? throw new UsageException("Say which format with --to, for example --to jpg, or name a favourite with --favourite.")).Id };
        }
        if (a.Int("max", 16, 20000) is { } max)
            favourite.LongestSide = max;
        if (a.Int("quality", 1, 512) is { } quality)
            favourite.Quality = quality;
        if (a.Int("dpi", 36, 1200) is { } dpi)
            favourite.Dpi = dpi;
        if (a.Has("no-metadata"))
            favourite.RemoveMetadata = true;
        if (favourite.Target is not { CanWrite: true })
            throw new UsageException($"\"{favourite.Format}\" isn't a format DropWheel can write. See \"petal formats\".");
        return favourite;
    }

    /// <summary>A favourite's name: the user's own, or its format and size ("WEBP 1600").</summary>
    internal static string FavouriteLabel(Favourite f) =>
        !string.IsNullOrWhiteSpace(f.Name) ? f.Name.Trim()
            : (f.Target?.Label ?? f.Format.ToUpperInvariant()) + (f.SizeApplies && f.LongestSide > 0 ? $" {f.LongestSide}" : "");

    /// <summary>Favourites are looked up by name (or a unique start of it), ignoring case.</summary>
    internal static Favourite FindFavourite(string name, IReadOnlyList<Favourite> favourites)
    {
        var matches = favourites.Where(f => FavouriteLabel(f).Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = favourites.Where(f => FavouriteLabel(f).StartsWith(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
            return matches[0];
        throw new UsageException(matches.Count == 0
            ? $"No favourite called \"{name}\". See \"petal favourites\"."
            : $"\"{name}\" matches several favourites; type more of the name.");
    }

    private int ListFavourites()
    {
        var favourites = UserFavourites();
        if (favourites.Count == 0)
        {
            output.WriteLine("No favourites yet. Make one in DropWheel's Settings › Favourites.");
            return Ok;
        }
        foreach (var f in favourites)
        {
            var parts = new List<string> { f.Target?.Label ?? f.Format.ToUpperInvariant() };
            if (f.SizeApplies && f.LongestSide > 0) parts.Add($"{f.LongestSide} px");
            if (f.QualityApplies && f.Quality > 0) parts.Add($"quality {f.Quality}");
            if (f.DpiApplies && f.Dpi > 0) parts.Add($"pages at {f.Dpi} dpi");
            if (f.MetadataApplies && f.RemoveMetadata) parts.Add("without metadata");
            if (!string.IsNullOrWhiteSpace(f.NamePattern)) parts.Add($"named \"{f.NamePattern}\"");
            if (!string.IsNullOrWhiteSpace(f.Folder)) parts.Add($"into {f.Folder}");
            output.WriteLine($"{FavouriteLabel(f)}: {string.Join(" · ", parts)}");
        }
        return Ok;
    }

    // ---------- watch ----------

    /// <summary>
    /// Converts each file that arrives in the folder, once it is whole, until Ctrl+C. Files it makes itself,
    /// files still being written and downloads in progress are left alone.
    /// </summary>
    private async Task<int> WatchAsync(Arguments a, CancellationToken ct)
    {
        a.Only([.. PresetOptions, "existing"]);
        if (a.Values.Count != 1)
            throw new UsageException("Usage: petal watch <folder> --to <format>");
        var folder = Path.GetFullPath(a.Values[0]);
        if (!Directory.Exists(folder))
            throw new NothingToDoException($"{a.Values[0]} isn't a folder.");
        var favourite = PresetFrom(a);
        bool subfolders = a.Has("subfolders");
        var outDir = a.OutputFolder() ?? favourite.FolderIfThere;
        var made = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = Channel.CreateUnbounded<string>();
        using var watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = subfolders,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, e) => queue.Writer.TryWrite(e.FullPath);
        watcher.Renamed += (_, e) => queue.Writer.TryWrite(e.FullPath);
        watcher.Changed += (_, e) => queue.Writer.TryWrite(e.FullPath);
        watcher.EnableRaisingEvents = true;
        if (a.Has("existing"))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = subfolders, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System, IgnoreInaccessible = true };
            foreach (var file in Directory.EnumerateFiles(folder, "*", options).Order(StringComparer.OrdinalIgnoreCase))
                queue.Writer.TryWrite(file);
        }
        Note($"Watching {folder}: new files become {FavouriteLabel(favourite)}. Ctrl+C stops.");
        var done = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var waited = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int failures = 0;
        try
        {
            await foreach (var file in queue.Reader.ReadAllAsync(ct))
            {
                if (Ignored(file, made) || !File.Exists(file))
                    continue;
                // A file still being written, empty, or held open by a program is looked at again later, at the
                // back of the queue, so the files after it aren't kept waiting.
                if (!await SettledAsync(file, ct, tries: 4))
                {
                    int times = waited.GetValueOrDefault(file) + 1;
                    waited[file] = times;
                    if (times < 200 && File.Exists(file))
                        _ = Task.Delay(3000, ct).ContinueWith(_ => queue.Writer.TryWrite(file), TaskContinuationOptions.OnlyOnRanToCompletion);
                    else if (File.Exists(file))
                        Skip(file, "It stayed empty or in use by another program.");
                    continue;
                }
                waited.Remove(file);
                var written = File.GetLastWriteTimeUtc(file);
                if (done.TryGetValue(file, out var last) && last == written)
                    continue;
                done[file] = written;
                if (await ConvertOneAsync(new Input(file, folder), favourite, outDir, made, ct) == Outcome.Failed)
                    failures++;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        Note("Stopped watching.");
        return failures == 0 ? Ok : Failed;
    }

    private static readonly string[] Unfinished = [".tmp", ".temp", ".crdownload", ".part", ".partial", ".download", ".opdownload", ".!ut", ".petal-tmp"];

    /// <summary>What a watch leaves alone: what it made itself (and what is inside a folder it made), and files still arriving.</summary>
    internal static bool Ignored(string file, ICollection<string> made)
    {
        if (made.Contains(file) || made.Any(m => file.StartsWith(m.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            return true;
        var name = Path.GetFileName(file);
        return name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith('.')
            || Unfinished.Any(u => name.EndsWith(u, StringComparison.OrdinalIgnoreCase) || name.Contains(u + ".", StringComparison.OrdinalIgnoreCase))
            || Directory.Exists(file);
    }

    /// <summary>
    /// Waits until a file has stopped growing and nothing is writing it, as a copy or a download finishes.
    /// False when it goes away meanwhile.
    /// </summary>
    internal static async Task<bool> SettledAsync(string file, CancellationToken ct, int pauseMs = 600, int tries = 2000)
    {
        long size = -1;
        for (int i = 0; i < tries; i++)
        {
            try
            {
                var now = new FileInfo(file).Length;
                if (now == size && now > 0)
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
                    return true;
                }
                size = now;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                // Still being written: try again.
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            await Task.Delay(pauseMs, ct);
        }
        return false;
    }

    private static string SameFormatSuffix(Favourite f) => f.LongestSide > 0 ? $"{f.LongestSide}px" : $"q{f.Quality}";

    private static FileFormat FormatNamed(string name)
    {
        var id = name.Trim().TrimStart('.').ToLowerInvariant();
        var format = F.FromId(id) ?? F.FromPath("x." + id);
        if (format is not { CanWrite: true })
            throw new UsageException($"\"{name}\" isn't a format DropWheel can write. See \"petal formats\".");
        return format;
    }

    // ---------- resize ----------

    private async Task<int> ResizeAsync(Arguments a, CancellationToken ct)
    {
        a.Only("max", "width", "height", "percent", "to", "enlarge", "ai", "out");
        var modes = new[] { "max", "width", "height", "percent" }.Where(a.Has).ToList();
        if (modes.Count != 1)
            throw new UsageException("Give exactly one of --max, --width, --height or --percent.");
        var transform = modes[0] switch
        {
            "max" => new ImageTransform { Mode = ResizeMode.Fit, Width = a.Int("max", 1, 65000)!.Value, Height = a.Int("max", 1, 65000)!.Value },
            "width" => new ImageTransform { Mode = ResizeMode.Width, Width = a.Int("width", 1, 65000)!.Value },
            "height" => new ImageTransform { Mode = ResizeMode.Height, Height = a.Int("height", 1, 65000)!.Value },
            _ => new ImageTransform { Mode = ResizeMode.Percent, Percent = a.Int("percent", 1, 1000)!.Value },
        };
        transform = transform with { Enlarge = a.Has("enlarge") || a.Has("ai"), AiEnlarge = a.Has("ai") };
        if (transform.AiEnlarge && !AiUpscaler.IsReady)
            throw new UsageException("The AI enlargement model isn't installed; leave out --ai.");
        FileFormat? to = a.Get("to") is { } name ? FormatNamed(name) : null;
        if (to is not null && to.Family != FormatFamily.Image)
            throw new UsageException("Resized pictures can be saved as picture formats only.");
        var tool = ToolRegistry.Get(ToolId.ResizeImage);
        var outDir = a.OutputFolder();
        int failures = 0;
        foreach (var file in a.Files())
        {
            if (F.FromPath(file) is not { Family: FormatFamily.Image or FormatFamily.Vector })
            {
                failures += Fail(file, "Only pictures can be resized.");
                continue;
            }
            var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir, extensionOverride: to?.WriteExtension ?? PictureExtension(file));
            failures += await StepAsync(file, async progress =>
            {
                await ImageTransformer.TransformAsync(file, path, transform, progress, ct);
                return [path];
            }, ct);
        }
        return failures == 0 ? Ok : Failed;
    }

    // ---------- compress ----------

    private async Task<int> CompressAsync(Arguments a, CancellationToken ct)
    {
        a.Only("strong", "out", "for");
        bool strong = a.Has("strong");
        ShareTarget? app = a.Get("for") is { } forName
            ? ShareTargets.Find(forName) ?? throw new UsageException($"Unknown app \"{forName}\". Choose one of: {string.Join(", ", ShareTargets.All.Select(t => t.Id))}.")
            : null;
        var tool = ToolRegistry.Get(ToolId.Compress);
        var outDir = a.OutputFolder();
        var files = a.Files();
        long allBytes = files.Sum(f => new FileInfo(f).Length);
        int failures = 0;
        foreach (var file in files)
        {
            var format = F.FromPath(file);
            long? targetBytes = app?.TargetFor(new FileInfo(file).Length, allBytes);
            Func<IProgress<double>, Task<(string Path, long Before, long After)>>? work = format?.Family switch
            {
                FormatFamily.Image or FormatFamily.Vector => async progress =>
                {
                    var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir, extensionOverride: PictureExtension(file));
                    var r = await ImageCompressor.CompressAsync(file, path, new ImageCompressOptions
                    {
                        Preset = strong ? CompressionPreset.Strong : CompressionPreset.Balanced,
                        TargetBytes = targetBytes,
                        Resize = app is not null ? ImageResize.LongEdge(app.ImageLongEdge) : ImageResize.Original,
                    }, progress, ct);
                    return (r.OutputPath, r.OriginalBytes, r.OutputBytes);
                },
                FormatFamily.Audio or FormatFamily.Video => async progress =>
                {
                    var ext = MediaCompressor.CompressedExtension(file);
                    var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir, extensionOverride: ext == OutputNaming.ExtensionOf(file) ? null : ext);
                    var r = await MediaCompressor.CompressAsync(file, path, new CompressOptions(strong ? CompressPreset.Strong : CompressPreset.Balanced, targetBytes,
                        MaxResolution: app is not null && format.Family == FormatFamily.Video ? app.VideoShortSide : null) { Settings = UserDefaults() }, progress, ct);
                    return (r.OutputPath, r.OriginalBytes, r.OutputBytes);
                },
                FormatFamily.Pdf => async progress =>
                {
                    var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir);
                    var r = await PdfCompressor.CompressAsync(file, path, new PdfCompressOptions { Preset = strong ? PdfCompressionPreset.Strong : PdfCompressionPreset.Balanced, TargetBytes = targetBytes }, progress, ct);
                    return (r.Written ? path : file, r.OriginalBytes, r.Written ? r.OutputBytes : r.OriginalBytes);
                },
                _ => null,
            };
            if (work is null)
            {
                failures += Fail(file, "Only pictures, audio, video and PDFs can be compressed.");
                continue;
            }
            failures += await StepAsync(file, async progress =>
            {
                var (path, before, after) = await work(progress);
                if (path == file || after >= before)
                {
                    Note($"{Path.GetFileName(file)} is already as small as it gets.");
                    return path == file ? [] : [path];
                }
                Note($"{Path.GetFileName(file)}: {Size(before)} → {Size(after)} ({Math.Round(100 * (1 - (double)after / before)).ToString(CultureInfo.InvariantCulture)}% smaller)");
                return [path];
            }, ct);
        }
        return failures == 0 ? Ok : Failed;
    }

    // ---------- zip, qr ----------

    private async Task<int> ZipAsync(Arguments a, CancellationToken ct)
    {
        a.Only("o", "output", "password");
        var paths = a.Files(allowFolders: true);
        var target = a.Get("o", "output") is { } named
            ? Path.GetFullPath(named.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? named : named + ".zip")
            : ZipCreator.DefaultOutput(paths);
        if (File.Exists(target))
            throw new UsageException($"{target} already exists.");
        var password = a.Get("password");
        return await StepAsync(paths[0], async progress => [await ZipCreator.CreateAsync(paths, target, new ZipOptions { Password = password }, progress, ct)], ct) == 0 ? Ok : Failed;
    }

    private async Task<int> QrAsync(Arguments a)
    {
        a.Only("o", "output");
        if (a.Values.Count == 0)
            throw new UsageException("Give the text or link to put in the code, in quotes.");
        var text = string.Join(' ', a.Values);
        bool[,] modules;
        try
        {
            modules = QrGenerator.Encode(text);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            error.WriteLine("That is too long for a QR code.");
            return Failed;
        }
        if (a.Get("o", "output") is not { } file)
        {
            output.Write(Terminal(modules));
            return Ok;
        }
        var path = Path.GetFullPath(file);
        // Nothing is ever written over, as the help says.
        if (File.Exists(path))
            throw new UsageException($"{path} already exists.");
        if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            await File.WriteAllTextAsync(path, QrGenerator.ToSvg(modules, "#000000", "#FFFFFF"));
        else if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            await File.WriteAllBytesAsync(path, QrGenerator.ToPng(modules, 16, MagickColors.Black, MagickColors.White));
        else
            throw new UsageException("Save the code as .png or .svg.");
        Saved(text, [path]);
        return Ok;
    }

    /// <summary>The code drawn with half blocks, two rows per line, light modules lit (for dark terminals).</summary>
    internal static string Terminal(bool[,] modules)
    {
        int n = modules.GetLength(0), quiet = 2;
        bool Dark(int x, int y) => x >= 0 && y >= 0 && x < n && y < n && modules[x, y];
        var sb = new System.Text.StringBuilder();
        for (int y = -quiet; y < n + quiet; y += 2)
        {
            for (int x = -quiet; x < n + quiet; x++)
            {
                bool top = !Dark(x, y), bottom = !Dark(x, y + 1) && y + 1 < n + quiet;
                sb.Append(top && bottom ? '█' : top ? '▀' : bottom ? '▄' : ' ');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // ---------- text, codes, info, formats ----------

    private async Task<int> TextAsync(Arguments a, CancellationToken ct)
    {
        a.Only();
        var file = Single(a);
        if (F.FromPath(file) is not { Family: FormatFamily.Image })
            throw new UsageException("Name a picture; for PDFs use: petal convert file.pdf --to txt");
        if (!DocumentEngine.IsOcrAvailable)
        {
            error.WriteLine("Windows text recognition isn't available. Add a language with OCR in Windows Settings › Time & language.");
            return Failed;
        }
        var text = await ImageRedactor.ReadTextAsync(file, ct);
        if (string.IsNullOrWhiteSpace(text))
        {
            error.WriteLine("No text found.");
            return Failed;
        }
        output.WriteLine(text.TrimEnd());
        return Ok;
    }

    private async Task<int> AskAsync(Arguments a, CancellationToken ct)
    {
        a.Only("run", "out");
        if (a.Values.Count < 2)
            throw new UsageException("Say what to do, then name the files: petal ask \"make them webp\" *.jpg");
        var request = a.Values[0];
        a.Values.RemoveAt(0);
        var files = a.Files();
        var formats = files.Select(F.FromPath).OfType<FileFormat>().ToList();
        var answer = await Petal.Recipes.AskPetal.AskAsync(request, formats, ct);
        if (answer.Recipe is not { } recipe)
        {
            error.WriteLine(Petal.Recipes.AskPetal.ModelReady
                ? "DropWheel didn't find something it can do in that request."
                : "DropWheel didn't understand that. Try simpler words, or download the AI model in DropWheel's Ask DropWheel window.");
            return Failed;
        }
        int n = 1;
        foreach (var step in recipe.Steps)
            output.WriteLine($"{n++}. {Describe(step)}");
        if (!recipe.AppliesTo(formats, Converters))
        {
            error.WriteLine("These steps don't fit the files named.");
            return Failed;
        }
        if (!a.Has("run"))
            return Ok;
        var runner = new Petal.Recipes.RecipeRunner(Converters, UserDefaults());
        var saved = await runner.RunAsync(recipe, files, a.OutputFolder(), new Progress<double>(f => ShowProgress(recipe.Name, f)), ct);
        ClearProgress();
        Saved(request, saved);
        return Ok;
    }

    private static string Describe(Petal.Recipes.RecipeStep step) => step.Kind switch
    {
        Petal.Recipes.RecipeStepKind.Convert => $"Convert to {F.FromId(step.Format ?? "")?.Label ?? step.Format}",
        Petal.Recipes.RecipeStepKind.Resize => $"Resize to {step.LongestSide} px",
        Petal.Recipes.RecipeStepKind.Rotate => $"Rotate {step.Turns}°",
        Petal.Recipes.RecipeStepKind.Compress => step.App is { } app ? $"Compress for {app}" : step.Strong ? "Compress (strong)" : "Compress",
        Petal.Recipes.RecipeStepKind.RemoveBackground => step.Background is { } colour ? $"Remove the background, on {colour}" : "Remove the background",
        Petal.Recipes.RecipeStepKind.Watermark => $"Watermark \"{step.Text}\"",
        Petal.Recipes.RecipeStepKind.Clean => "Clean for sharing",
        Petal.Recipes.RecipeStepKind.Rename => $"Rename to \"{step.Pattern}\"",
        Petal.Recipes.RecipeStepKind.Zip => "Put them in a ZIP",
        Petal.Recipes.RecipeStepKind.CombinePdf => "Combine into one PDF",
        Petal.Recipes.RecipeStepKind.Searchable => "Make searchable (OCR)",
        _ => step.Kind.ToString(),
    };

    private int Search(Arguments a)
    {
        a.Only();
        if (a.Values.Count == 0)
            throw new UsageException("Say what to look for: petal search \"beach sunset\"");
        if (!File.Exists(Petal.Recipes.Search.SearchIndex.DefaultPath))
        {
            error.WriteLine("There's no search index yet. Turn on Search by Meaning in DropWheel's Settings, and let it read your files.");
            return Failed;
        }
        var query = string.Join(' ', a.Values);
        var meaning = Petal.Engines.Imaging.Meaning.IsReady ? Petal.Engines.Imaging.Meaning.EmbedText(query) : null;
        using var index = new Petal.Recipes.Search.SearchIndex();
        var results = index.Search(query, meaning);
        foreach (var hit in results.ByMeaning.Concat(results.ByWords).DistinctBy(h => h.Path, StringComparer.OrdinalIgnoreCase))
            output.WriteLine(hit.Path);
        if (results.ByMeaning.Count + results.ByWords.Count == 0)
        {
            error.WriteLine("Nothing found.");
            return Failed;
        }
        return Ok;
    }

    private string? MissingModel(IReadOnlyList<Petal.Core.Models.ModelInfo> models, string tool)
    {
        if (models.All(Petal.Core.Models.ModelStore.IsAvailable))
            return null;
        error.WriteLine($"{tool} needs its AI model. Open {tool} in DropWheel once to download it.");
        return tool;
    }

    private async Task<int> DenoiseAsync(Arguments a, CancellationToken ct)
    {
        a.Only("strength", "out");
        var files = a.Files();
        if (MissingModel(VoiceCleaner.Models, "Remove Noise") is not null)
            return Failed;
        double db = a.Get("strength")?.ToLowerInvariant() switch
        {
            null or "full" => 100,
            "strong" => 24,
            "gentle" => 12,
            var other => throw new UsageException($"--strength is gentle, strong or full, not \"{other}\"."),
        };
        var outDir = a.OutputFolder();
        var tool = ToolRegistry.Get(ToolId.RemoveNoise);
        int failed = 0;
        foreach (var file in files)
        {
            var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir);
            try
            {
                await VoiceCleaner.CleanAsync(file, path, new CleanVoiceOptions(db) { Settings = UserDefaults() }, new Progress<double>(f => ShowProgress(Path.GetFileName(file), f)), ct);
                ClearProgress();
                Saved(file, [path]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(file, ex.Message);
                failed++;
            }
        }
        return failed == 0 ? Ok : Failed;
    }

    private async Task<int> SeparateAsync(Arguments a, CancellationToken ct)
    {
        a.Only("four", "out");
        var files = a.Files();
        if (MissingModel(StemSplitter.Models, "Separate Vocals") is not null)
            return Failed;
        var options = new SplitStemsOptions(a.Has("four") ? StemSet.FourStems : StemSet.VocalsAndMusic) { Settings = UserDefaults() };
        var outDir = a.OutputFolder();
        var tool = ToolRegistry.Get(ToolId.SeparateVocals);
        int failed = 0;
        foreach (var file in files)
        {
            var folder = OutputNaming.ForTool(file, tool, outputDirectory: outDir);
            var extension = F.FromPath(file)?.Family == FormatFamily.Audio ? OutputNaming.WritableExtensionOf(file) : "m4a";
            try
            {
                var stems = await StemSplitter.SplitAsync(file, folder, extension, options, new Progress<double>(f => ShowProgress(Path.GetFileName(file), f)), ct);
                ClearProgress();
                Saved(file, stems);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(file, ex.Message);
                failed++;
            }
        }
        return failed == 0 ? Ok : Failed;
    }

    private async Task<int> TranslateAsync(Arguments a, CancellationToken ct)
    {
        a.Only("out", "to", "from");
        var files = a.Files();
        if (files.Any(f => F.FromPath(f)?.Family != FormatFamily.Subtitle))
            throw new UsageException("Name subtitle files (SRT, VTT, ASS, SSA, TTML, SAMI, SUB or LRC).");
        var into = a.Get("to") ?? "";
        if (Petal.Recipes.Translation.Translator.Languages.All(l => l.Code != into))
            throw new UsageException("--to takes a language code: " + string.Join(", ", Petal.Recipes.Translation.Translator.Languages.Select(l => l.Code)) + ".");
        var outDir = a.OutputFolder();
        foreach (var file in files)
        {
            var text = Petal.Engines.Files.Subtitles.SubtitleFile.Decode(await File.ReadAllBytesAsync(file, ct));
            var format = F.FromPath(file)!;
            var from = a.Get("from") ?? Petal.Core.Text.LanguageGuess.Of(text.Length > 4000 ? text[..4000] : text) ?? "en";
            if (MissingModel(Petal.Recipes.Translation.Translator.ModelsFor(from, into), "Translate Subtitles") is not null)
                return Failed;
            var translated = await Petal.Recipes.Translation.Translator.TranslateSubtitlesAsync(text, format, from, into, new Progress<double>(f => ShowProgress(Path.GetFileName(file), f)), ct);
            ClearProgress();
            var path = OutputNaming.Unique(outDir ?? Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file) + "." + into, OutputNaming.ExtensionOf(file));
            await File.WriteAllTextAsync(path, translated, new System.Text.UTF8Encoding(true), ct);
            Saved(file, [path]);
        }
        return Ok;
    }

    private int Voices()
    {
        foreach (var voice in Speech.AllVoices())
        {
            var state = voice.Kind == VoiceKind.Natural
                ? voice.IsReady ? "natural" : "natural, download it in DropWheel's Read Aloud first"
                : "Windows";
            output.WriteLine($"{voice.Name} ({voice.Language}, {state})");
        }
        return Ok;
    }

    private async Task<int> SpeakAsync(Arguments a, CancellationToken ct)
    {
        a.Only("voice", "speed", "out");
        var file = Single(a);
        var format = F.FromPath(file);
        if (format is null || !Petal.Recipes.DocumentText.CanRead(format, Converters))
            throw new UsageException("Name a document: PDF, Word, text, Markdown, web page or e-book.");
        double speed = 1;
        if (a.Get("speed") is { } text && (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out speed) || speed is < 0.5 or > 2))
            throw new UsageException("--speed must be a number from 0.5 to 2, for example 1.25.");
        var content = await Petal.Recipes.DocumentText.ReadAsync(file, Converters, UserDefaults(), null, ct);
        if (string.IsNullOrWhiteSpace(content))
        {
            error.WriteLine($"{Path.GetFileName(file)}: there's no text to read.");
            return Failed;
        }
        var voices = Speech.AllVoices();
        SpeechVoice? voice;
        if (a.Get("voice") is { } name)
        {
            voice = voices.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || v.Name.Replace("Microsoft ", "").Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new UsageException($"No voice called \"{name}\". See \"petal voices\".");
        }
        else
        {
            var language = Speech.GuessLanguage(content);
            voice = Speech.Choose(language, voices.Where(v => v.IsReady).ToList());
            if (voice is null)
            {
                error.WriteLine($"No voice for this document's language ({language}) is ready. Add one in Windows Settings › Time & language › Speech, or download a natural voice in DropWheel's Read Aloud.");
                return Failed;
            }
        }
        if (!voice.IsReady)
        {
            error.WriteLine($"{voice.Name} isn't downloaded yet. Open Read Aloud in DropWheel once to get it.");
            return Failed;
        }
        var path = OutputNaming.ForTool(file, ToolRegistry.Get(ToolId.ReadAloud), outputDirectory: a.OutputFolder());
        await Speech.SpeakToFileAsync(content, voice, speed, path, Path.GetFileNameWithoutExtension(file), new Progress<double>(f => ShowProgress(voice.Name, f)), ct);
        ClearProgress();
        Saved(file, [path]);
        return Ok;
    }

    private async Task<int> SearchableAsync(Arguments a, CancellationToken ct)
    {
        a.Only("out");
        var files = a.Files();
        var pdfs = files.Where(f => F.FromPath(f) == F.Pdf).ToList();
        var pictures = files.Where(f => F.FromPath(f) is { Family: FormatFamily.Image, CanRead: true }).ToList();
        if (pdfs.Count + pictures.Count != files.Count)
            throw new UsageException("Name PDFs, or pictures of pages.");
        if (!SearchablePdf.IsAvailable)
        {
            error.WriteLine("Windows text recognition isn't available. Add a language with OCR in Windows Settings › Time & language.");
            return Failed;
        }
        var outDir = a.OutputFolder();
        var tool = ToolRegistry.Get(ToolId.MakeSearchable);
        int failed = 0;

        async Task MakeAsync(string input, string source, string label, string path)
        {
            try
            {
                var result = await SearchablePdf.MakeAsync(input, path, null, new Progress<double>(f => ShowProgress(label, f)), ct);
                ClearProgress();
                if (!result.Written)
                {
                    error.WriteLine($"{label}: every page already has text.");
                    Skip(source, "Every page already has text.");
                    return;
                }
                Saved(source, [path]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(source, ex.Message);
                failed++;
            }
        }

        foreach (var pdf in pdfs)
            await MakeAsync(pdf, pdf, Path.GetFileName(pdf), OutputNaming.ForTool(pdf, tool, outputDirectory: outDir));
        if (pictures.Count > 0)
        {
            var pages = Path.Combine(Path.GetTempPath(), "Petal", $"pages-{Guid.NewGuid():N}.pdf");
            Directory.CreateDirectory(Path.GetDirectoryName(pages)!);
            try
            {
                await PdfCreator.CreateAsync(pictures, pages, new PdfCreateOptions(), null, ct);
                await MakeAsync(pages, pictures[0], Path.GetFileName(pictures[0]), OutputNaming.ForTool(pictures[0], tool, outputDirectory: outDir));
            }
            finally
            {
                try { File.Delete(pages); } catch (IOException) { }
            }
        }
        return failed == 0 ? Ok : Failed;
    }

    private async Task<int> CodesAsync(Arguments a, CancellationToken ct)
    {
        a.Only();
        var file = Single(a);
        var codes = await BarcodeScanner.ScanAsync(file, ct);
        if (codes.Count == 0)
        {
            error.WriteLine("No QR code or barcode found.");
            return Failed;
        }
        foreach (var code in codes)
            output.WriteLine(code.Text);
        return Ok;
    }

    private async Task<int> InfoAsync(Arguments a, CancellationToken ct)
    {
        a.Only();
        var file = Single(a);
        var format = F.FromPath(file);
        var length = new FileInfo(file).Length;
        output.WriteLine($"{Path.GetFileName(file)}");
        output.WriteLine($"  Format    {format?.Label ?? "unknown"}");
        output.WriteLine($"  Size      {Size(length)} ({length.ToString("N0", CultureInfo.InvariantCulture)} bytes)");
        try
        {
            switch (format?.Family)
            {
                // Illustrator and EPS drawings have no pixels of their own: their details follow below.
                case FormatFamily.Image or FormatFamily.Vector when format != F.Ai && format != F.Eps:
                    var image = await ImageInspector.ReadAsync(file, ct);
                    output.WriteLine($"  Pixels    {image.DisplayWidth} × {image.DisplayHeight}{(image.FrameCount > 1 ? $", {image.FrameCount} frames" : "")}");
                    output.WriteLine($"  Colour    {image.ColorSpace}, {image.BitDepth}-bit{(image.HasAlpha ? ", transparent" : "")}{(image.ColorProfile is { } p ? $", {p}" : "")}");
                    break;
                case FormatFamily.Audio or FormatFamily.Video:
                    var media = await MediaProbe.ProbeAsync(file, ct);
                    output.WriteLine($"  Duration  {media.Duration:hh\\:mm\\:ss\\.ff}");
                    if (media.Video is { } v)
                        output.WriteLine($"  Video     {v.Codec}, {v.DisplayWidth} × {v.DisplayHeight}{(v.FrameRate > 0 ? $", {v.FrameRate.ToString("0.##", CultureInfo.InvariantCulture)} fps" : "")}");
                    if (media.Audio is { } au)
                        output.WriteLine($"  Audio     {au.Codec}, {au.Channels} ch, {au.SampleRate} Hz{(au.BitRate > 0 ? $", {au.BitRate / 1000} kbps" : "")}");
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine($"  (Couldn't read the contents: {ex.Message})");
        }
        try
        {
            AdobeInfo(file, format);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine($"  (Couldn't read the design details: {ex.Message})");
        }
        if (format is not null)
        {
            var targets = Converters.AvailableTargets([format]);
            output.WriteLine($"  Converts  {(targets.Count == 0 ? "—" : string.Join(", ", targets.Select(t => t.Label)))}");
        }
        return Ok;
    }

    private int Formats(Arguments a)
    {
        a.Only();
        if (a.Values.Count > 0)
        {
            var format = F.FromPath(a.Values[0]) ?? F.FromId(a.Values[0].TrimStart('.'));
            if (format is null)
                throw new UsageException($"DropWheel doesn't know \"{a.Values[0]}\".");
            var targets = Converters.AvailableTargets([format]);
            output.WriteLine(targets.Count == 0 ? $"{format.Label} has no conversions on this PC." : $"{format.Label} → {string.Join(", ", targets.Select(t => t.Label))}");
            return Ok;
        }
        foreach (var group in F.All.Where(f => f.CanRead).GroupBy(f => f.Family))
        {
            output.WriteLine(group.Key.ToString());
            foreach (var format in group)
            {
                var targets = Converters.AvailableTargets([format]);
                output.WriteLine($"  {format.Label,-7} → {(targets.Count == 0 ? "—" : string.Join(", ", targets.Select(t => t.Label)))}");
            }
        }
        return Ok;
    }

    /// <summary>Pictures Petal can't write (Photoshop, RAW, Illustrator, EPS, SVG) are saved as PNG, or JPG for camera photos.</summary>
    private static string? PictureExtension(string file) => F.FromPath(file) is { CanWrite: false } format ? (format == F.Raw ? "jpg" : "png") : null;

    // ---------- Adobe files ----------

    private void AdobeInfo(string file, FileFormat? format)
    {
        if (format == F.Psd || format == F.Psb)
        {
            var psd = PsdFile.Read(file);
            output.WriteLine($"  Document  {psd.Width} × {psd.Height} px, {psd.ColorMode} {psd.Depth}-bit, {Math.Round(psd.DpiX)} ppi{(psd.HasComposite ? "" : ", no flat copy saved")}");
            var kinds = psd.Layers.Where(l => l.Kind is not (PsdLayerKind.Empty or PsdLayerKind.Group)).GroupBy(l => l.Kind).Select(g => $"{g.Count()} {g.Key switch { PsdLayerKind.Text => "text", PsdLayerKind.SmartObject => "smart object", _ => "pixel" }}");
            output.WriteLine($"  Layers    {string.Join(", ", kinds)}; {psd.Layers.Count(l => l.Kind == PsdLayerKind.Group)} groups, {psd.Layers.Count(l => l.FrameIndex >= 0 && l.Hidden)} hidden");
            foreach (var layer in Enumerable.Reverse(psd.Layers).Where(l => l.Kind != PsdLayerKind.Empty))
                output.WriteLine($"            {string.Concat(layer.Group.Select(_ => "  "))}{(layer.Kind == PsdLayerKind.Group ? "▸ " : "")}{layer.Name}{(layer.Hidden ? " (hidden)" : "")}");
            if (psd.Fonts.Count > 0)
                output.WriteLine($"  Fonts     {string.Join(", ", psd.Fonts.Select(f => FontIndex.Find(new DesignFont(f, null, null, f, null)) is null ? f + " (missing)" : f))}");
            if (PhotoshopTools.HistoryEntries(psd) is int history and > 0)
                output.WriteLine($"  History   {history} entries (petal slim removes them)");
            return;
        }
        if (!DesignDocuments.CanRead(file))
            return;
        var d = DesignDocuments.Read(file);
        output.WriteLine($"  Kind      {d.Kind}{(d.Application is { } app ? $" ({app})" : "")}");
        foreach (var (label, value) in d.Facts)
            output.WriteLine($"  {label,-9} {value}");
        if (d.Fonts.Count > 0)
            output.WriteLine($"  Fonts     {string.Join(", ", d.Fonts.Select(f => FontIndex.Find(f) is null ? f.Name + " (missing)" : f.Name))}");
        var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        foreach (var link in d.Links)
            output.WriteLine($"  Link      {link}{(ProjectCollector.Resolve(link, folder) is null ? " (missing)" : "")}");
        if (d.Swatches.Count > 0)
            output.WriteLine($"  Swatches  {d.Swatches.Count}");
    }

    private async Task<int> LayersAsync(Arguments a, CancellationToken ct)
    {
        a.Only("full", "hidden", "out");
        var options = new LayerExportOptions(a.Has("full"), a.Has("hidden"));
        var tool = ToolRegistry.Get(ToolId.ExportLayers);
        var outDir = a.OutputFolder();
        int failures = 0;
        foreach (var file in a.Files())
        {
            if (F.FromPath(file) is not { } f || (f != F.Psd && f != F.Psb))
            {
                failures += Fail(file, "Name Photoshop files (PSD or PSB).");
                continue;
            }
            var folder = OutputNaming.ForTool(file, tool, outputDirectory: outDir);
            failures += await StepAsync(file, async progress => await PhotoshopTools.ExportLayersAsync(file, folder, options, progress, ct), ct);
        }
        return failures == 0 ? Ok : Failed;
    }

    private async Task<int> SlimAsync(Arguments a, CancellationToken ct)
    {
        a.Only("out");
        var tool = ToolRegistry.Get(ToolId.SlimPhotoshop);
        var outDir = a.OutputFolder();
        int failures = 0;
        foreach (var file in a.Files())
        {
            var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir);
            failures += await StepAsync(file, async _ =>
            {
                var (before, after, entries) = await PhotoshopTools.RemoveHistoryAsync(file, path, ct);
                error.WriteLine($"{Path.GetFileName(file)}: {entries} history entries removed, {Size(before)} → {Size(after)}");
                return [path];
            }, ct);
        }
        return failures == 0 ? Ok : Failed;
    }

    private async Task<int> PreviewAsync(Arguments a, CancellationToken ct)
    {
        a.Only("out");
        var tool = ToolRegistry.Get(ToolId.SavePreview);
        var outDir = a.OutputFolder();
        int failures = 0;
        foreach (var file in a.Files())
        {
            var path = OutputNaming.ForTool(file, tool, outputDirectory: outDir);
            failures += await StepAsync(file, _ => Task.Run<IReadOnlyList<string>>(() =>
            {
                MagickImage? image = F.FromPath(file) == F.Eps ? EpsFile.LoadPreview(file) : null;
                if (image is null && DesignDocuments.CanRead(file) && DesignDocuments.Preview(file) is { } bytes)
                    image = new MagickImage(bytes);
                if (image is null)
                    throw new InvalidOperationException("This file has no preview picture.");
                using (image)
                    image.Write(path, MagickFormat.Png);
                return [path];
            }, ct), ct);
        }
        return failures == 0 ? Ok : Failed;
    }

    private async Task<int> CollectAsync(Arguments a, CancellationToken ct)
    {
        a.Only("no-fonts", "out");
        var file = Single(a);
        if (!ProjectCollector.CanCollect(file))
            throw new UsageException("Name a Premiere (.prproj), After Effects (.aep), InDesign (.indd), IDML or Illustrator file.");
        var plan = ProjectCollector.Plan(file);
        foreach (var item in plan.Files.Where(i => i.Found is null))
            error.WriteLine($"Missing: {item.Recorded}");
        foreach (var font in plan.Fonts.Where(f => f.Installed is null))
            error.WriteLine($"Font not on this PC: {font.Font.Name}");
        var folder = OutputNaming.ForTool(file, ToolRegistry.Get(ToolId.CollectFiles), outputDirectory: a.OutputFolder());
        var result = await ProjectCollector.CollectAsync(plan, folder, new CollectOptions(!a.Has("no-fonts")), new Progress<double>(f => ShowProgress(Path.GetFileName(file), f)), ct);
        ClearProgress();
        Saved(file, [result.Folder]);
        error.WriteLine($"{result.Copied} files collected, {result.Missing} missing, {result.Fonts} fonts{(result.Relinked ? "; the copied project points at them" : "")}.");
        return result.Missing == 0 ? Ok : Failed;
    }

    private int ColoursCommand(Arguments a)
    {
        a.Only("count", "as", "out");
        var file = Single(a);
        int count = a.Int("count", 3, 12) ?? 6;
        var swatches = Swatches.Extract(file, count);
        return SwatchOutput(file, swatches, a.Get("as"), a.OutputFolder(), "Colours");
    }

    private int PaletteCommand(Arguments a)
    {
        a.Only("as", "out");
        var file = Single(a);
        return SwatchOutput(file, Swatches.Read(file), a.Get("as"), a.OutputFolder(), null);
    }

    /// <summary>Lists the colours, or saves them in the format asked for.</summary>
    private int SwatchOutput(string file, IReadOnlyList<Swatch> swatches, string? format, string? outDir, string? suffix)
    {
        if (format is null)
        {
            foreach (var s in swatches)
                output.WriteLine($"{s.Hex}  {s.Name}{(s.Group is { } g ? $"  ({g})" : "")}{(s.Spot ? "  spot" : "")}");
            return Ok;
        }
        format = format.ToLowerInvariant();
        if (format is not ("ase" or "aco" or "css" or "json" or "gpl" or "png"))
            throw new UsageException("--as is ase, aco, css, json, gpl or png.");
        var stem = Path.GetFileNameWithoutExtension(file) + (suffix is null ? "" : " " + suffix);
        var path = OutputNaming.Unique(outDir ?? Path.GetDirectoryName(Path.GetFullPath(file))!, stem, format);
        switch (format)
        {
            case "ase": Swatches.WriteAse(swatches, path); break;
            case "aco": Swatches.WriteAco(swatches, path); break;
            case "css": File.WriteAllText(path, Swatches.ToCss(swatches)); break;
            case "json": File.WriteAllText(path, Swatches.ToJson(swatches)); break;
            case "gpl": File.WriteAllText(path, Swatches.ToGpl(swatches, stem)); break;
            default: Swatches.WriteSheet(swatches, path); break;
        }
        Saved(file, [path]);
        return Ok;
    }

    private static string Single(Arguments a)
    {
        var files = a.Files();
        if (files.Count != 1)
            throw new UsageException("Name one file.");
        return files[0];
    }

    // ---------- running and reporting ----------

    /// <summary>Runs one file's work with a progress line; prints the results. Returns 1 when it failed.</summary>
    private async Task<int> StepAsync(string file, Func<IProgress<double>, Task<IReadOnlyList<string>>> work, CancellationToken ct)
    {
        var name = Path.GetFileName(file.TrimEnd('\\'));
        var progress = new Progress<double>(f => ShowProgress(name, f));
        ShowProgress(name, 0);
        try
        {
            var results = await work(progress);
            ClearProgress();
            foreach (var path in results)
                output.WriteLine(path);
            _report?.Results.Add(new(file, results));
            Event(new { @event = "done", input = file, outputs = results });
            return 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ClearProgress();
            ct.ThrowIfCancellationRequested();
            return Fail(file, ex.Message);
        }
    }

    /// <summary>Prints what a command made, and puts it in the --json report's results.</summary>
    private void Saved(string input, IReadOnlyList<string> outputs)
    {
        foreach (var path in outputs)
            output.WriteLine(path);
        _report?.Results.Add(new(input, outputs));
    }

    private int Fail(string file, string message)
    {
        ClearProgress();
        error.WriteLine($"{Path.GetFileName(file)}: {message}");
        _report?.Failures.Add(new(file, message));
        Event(new { @event = "failed", input = file, reason = message });
        return 1;
    }

    /// <summary>A file a folder held that the command can't take: said in the report, not as a failure.</summary>
    private void Skip(string file, string reason)
    {
        _report?.Skipped.Add(new(file, reason));
        Event(new { @event = "skipped", input = file, reason });
    }

    /// <summary>While watching with --json: a line of JSON for each file, as it happens.</summary>
    private void Event(object line)
    {
        if (_events is null || _report?.Command != "watch")
            return;
        _events.WriteLine(JsonSerializer.Serialize(line, JsonOut));
        _events.Flush();
    }

    private void Note(string message)
    {
        ClearProgress();
        error.WriteLine(message);
    }

    private readonly Lock _progressGate = new();
    private int _progressWidth;

    private void ShowProgress(string name, double fraction)
    {
        Progressed?.Invoke(name, fraction);
        if (!showProgress)
            return;
        lock (_progressGate)
        {
            var line = $"{name} {Math.Round(Math.Clamp(fraction, 0, 1) * 100)}%";
            error.Write("\r" + line.PadRight(_progressWidth));
            _progressWidth = line.Length;
        }
    }

    private void ClearProgress()
    {
        if (!showProgress)
            return;
        lock (_progressGate)
        {
            if (_progressWidth == 0)
                return;
            error.Write("\r" + new string(' ', _progressWidth) + "\r");
            _progressWidth = 0;
        }
    }

    /// <summary>Decimal units, as in the app.</summary>
    private static string Size(long bytes) => bytes switch
    {
        < 1000 => $"{bytes} B",
        < 1000 * 1000 => (bytes / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " KB",
        < 1000L * 1000 * 1000 => (bytes / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + " GB",
    };

    /// <summary>The quality defaults chosen in Petal's Settings, so the command line matches the app.</summary>
    internal static ConversionSettings UserDefaults(string? settingsFile = null)
    {
        settingsFile ??= SettingsFile;
        try
        {
            if (File.Exists(settingsFile))
            {
                var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
                var saved = JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(settingsFile), options);
                if (saved?.Conversion is { } conversion)
                    return conversion;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new ConversionSettings();
    }

    /// <summary>The folder chosen for AI models in DropWheel's Settings; null for the usual one.</summary>
    internal static string? UserModelsFolder(string? settingsFile = null)
    {
        settingsFile ??= SettingsFile;
        try
        {
            if (File.Exists(settingsFile))
            {
                var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
                return JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(settingsFile), options)?.ModelsFolder;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private sealed class SavedSettings
    {
        public string? ModelsFolder { get; set; }

        public ConversionSettings? Conversion { get; set; }

        public List<Petal.Recipes.Recipe>? Recipes { get; set; }

        public List<Favourite>? Favourites { get; set; }
    }

    /// <summary>For tests: a settings file of their own.</summary>
    internal static string? SettingsFileForTests { get; set; }

    /// <summary>DropWheel's settings, where the app keeps them (PETAL_SETTINGS_DIR moves them, as for the app).</summary>
    internal static string SettingsFile => SettingsFileForTests ??
        Path.Combine(Environment.GetEnvironmentVariable("PETAL_SETTINGS_DIR") is { Length: > 0 } own ? own
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Petal"), "settings.json");

    /// <summary>The favourites saved in DropWheel's Settings.</summary>
    internal static IReadOnlyList<Favourite> UserFavourites(string? settingsFile = null)
    {
        settingsFile ??= SettingsFile;
        try
        {
            if (File.Exists(settingsFile))
            {
                var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
                return JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(settingsFile), options)?.Favourites?.Where(f => f is not null).ToList() ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return [];
    }

    /// <summary>The recipes saved in Petal's Settings.</summary>
    internal static IReadOnlyList<Petal.Recipes.Recipe> UserRecipes(string? settingsFile = null)
    {
        settingsFile ??= SettingsFile;
        try
        {
            if (File.Exists(settingsFile))
            {
                var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
                return JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(settingsFile), options)?.Recipes ?? [];
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return [];
    }

    private int ListRecipes()
    {
        var recipes = UserRecipes();
        if (recipes.Count == 0)
        {
            output.WriteLine("No recipes yet. Make one in DropWheel's Settings › Recipes.");
            return Ok;
        }
        foreach (var recipe in recipes)
            output.WriteLine($"{recipe.Name}: {string.Join(" → ", recipe.Steps.Select(s => s.Kind))}");
        return Ok;
    }

    /// <summary>Recipes are looked up by name (or a unique start of it), ignoring case.</summary>
    private async Task<int> RunRecipeAsync(Arguments a, CancellationToken ct, IReadOnlyList<Petal.Recipes.Recipe>? recipes = null)
    {
        a.Only("out");
        if (a.Values.Count < 2)
            throw new UsageException("Name a recipe and at least one file: petal run \"Shop\" *.jpg");
        recipes ??= UserRecipes();
        var name = a.Values[0];
        var matches = recipes.Where(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = recipes.Where(r => r.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
            throw new UsageException(matches.Count == 0 ? $"No recipe called \"{name}\". See \"petal recipes\"." : $"\"{name}\" matches several recipes; type more of the name.");
        a.Values.RemoveAt(0);
        var files = a.Files();
        var runner = new Petal.Recipes.RecipeRunner(Converters, UserDefaults());
        var progress = new Progress<double>(f => ShowProgress(matches[0].Name, f));
        try
        {
            var saved = await runner.RunAsync(matches[0], files, a.OutputFolder(), progress, ct);
            ClearProgress();
            Saved(matches[0].Name, saved);
            return Ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not UsageException)
        {
            ClearProgress();
            error.WriteLine($"{matches[0].Name}: {ex.Message}");
            return Failed;
        }
    }

    /// <summary>For tests: runs a recipe given directly rather than from Settings.</summary>
    internal Task<int> RunRecipeAsync(Petal.Recipes.Recipe recipe, IReadOnlyList<string> args, CancellationToken ct) =>
        RunRecipeAsync(Arguments.Parse([recipe.Name, .. args]), ct, [recipe]);
}
