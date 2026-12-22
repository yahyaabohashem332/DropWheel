using System.IO.Packaging;
using System.Security.Cryptography;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.Core.Actions;
using Petal.Core.Jobs;
using Petal.Recipes;
using Xunit.Abstractions;

namespace Petal.Tests;

/// <summary>
/// Rename's {content}: names from what files hold, in the language asked for, safe for Windows, numbered where two agree,
/// and put back by History byte for byte.
/// </summary>
[Collection("History")]
public sealed class RenameByContentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-renamecontent-").FullName;
    private readonly string _previousHistory = History.FilePath;
    private readonly ITestOutputHelper _output;

    public RenameByContentTests(ITestOutputHelper output)
    {
        _output = output;
        History.FilePath = Path.Combine(_dir, "history.json");
        History.Enabled = () => true;
        History.Reload();
    }

    public void Dispose()
    {
        SmartNamer.TestWriter = null;
        SmartNamer.TestHearing = null;
        History.FilePath = _previousHistory;
        History.Reload();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("CON", "CON 1")]
    [InlineData("nul.txt", "nul.txt 1")]
    [InlineData("  \"Report: Q3 / North?\"  ", "Report Q3 North")]
    [InlineData("**Meeting notes**", "Meeting notes")]
    [InlineData("## Budget\r\n2026", "Budget 2026")]
    [InlineData("\u200Fفاتورة\u200E الكهرباء", "فاتورة الكهرباء")]
    [InlineData("...", null)]
    [InlineData("", null)]
    public void Names_are_made_safe_for_Windows(string given, string? expected) =>
        Assert.Equal(expected, SmartNamer.Tidy(given));

    [Fact]
    public void A_long_name_is_cut_at_a_word()
    {
        var name = SmartNamer.Tidy("The annual report of the northern regional office for the financial year ending in June")!;
        Assert.True(name.Length <= 60, name);
        Assert.Equal("The annual report of the northern regional office for the", name);
        // One word longer than the limit is cut where it must be.
        Assert.Equal(60, SmartNamer.Tidy(new string('a', 90))!.Length);
    }

    [Theory]
    [InlineData("Microsoft Word - Document1.docx", null)]
    [InlineData("PowerPoint Presentation", null)]
    [InlineData("Untitled", null)]
    [InlineData("Document 3", null)]
    [InlineData("report.pdf", null)]
    [InlineData("12345", null)]
    [InlineData("مستند 2", null)]
    [InlineData("Track 07", null)]
    [InlineData("Quarterly budget review", "Quarterly budget review")]
    [InlineData("خطة العمل للربع الثالث", "خطة العمل للربع الثالث")]
    public void A_title_a_program_wrote_by_itself_is_no_name(string title, string? expected) =>
        Assert.Equal(expected, SmartNamer.Titled(title));

    [Fact]
    public void An_invoice_is_named_by_its_number_sender_and_date_in_the_language_asked_for()
    {
        const string invoice = "ACME Trading LLC\nTax Invoice No. 55\nDate: 2026/05/03\nTotal 120.00";
        Assert.Equal("Invoice 55 ACME Trading LLC 2026-05-03", SmartNamer.Invoice(invoice, "en"));
        Assert.Equal("Facture 55 ACME Trading LLC 2026-05-03", SmartNamer.Invoice(invoice, "fr"));
        Assert.Equal("فاتورة 55 ACME Trading LLC 2026-05-03", SmartNamer.Invoice(invoice, "ar"));
        Assert.Equal("Invoice INV-2041 Haddad Trading 2026-05-03", SmartNamer.Invoice("Haddad Trading\nINVOICE #INV-2041\n2026-05-03\nTotal due 80.00 USD", "en"));
        // A date after the word is no number.
        Assert.Equal("Invoice Nile Supplies 2026-05-03", SmartNamer.Invoice("Nile Supplies\nInvoice 2026-05-03\nTotal 12.00 USD", "en"));
        Assert.Equal("فاتورة مؤسسة النخيل 03-05-2026", SmartNamer.Invoice("فاتورة ضريبية\nمؤسسة النخيل\nالتاريخ 03.05.2026", "ar"));
    }

    [Fact]
    public async Task A_document_is_named_in_the_language_asked_for_or_its_own()
    {
        string? told = null;
        SmartNamer.TestWriter = (instruction, text) =>
        {
            told = instruction;
            return instruction.Contains("Arabic", StringComparison.Ordinal) ? "«خطة التسويق للربع الثالث»" : "\"Marketing plan for Q3.\"";
        };
        const string text = "Marketing plan\nThis plan sets out how we will reach new customers in the third quarter.";
        Assert.Equal("Marketing plan for Q3", await SmartNamer.DocumentNameAsync(text, (string?)null, useModel: true));
        Assert.Contains("in the same language as the document itself", told);
        Assert.Equal("خطة التسويق للربع الثالث", await SmartNamer.DocumentNameAsync(text, "ar", useModel: true));
        Assert.Contains("in Arabic", told);
        // Without the model, the first line, put into the language asked for when it isn't written in its letters.
        SmartNamer.TestWriter = null;
        if (!AskPetal.ModelReady)
            Assert.Equal("Marketing plan", await SmartNamer.DocumentNameAsync(text, "ar", useModel: true));
        Assert.Equal("Marketing plan", await SmartNamer.DocumentNameAsync(text, "fr", useModel: false));
    }

    [Fact]
    public async Task A_photo_is_named_by_what_the_picture_model_sees_in_the_language_asked_for()
    {
        var photo = Path.Combine(_dir, "IMG_2041.jpg");
        File.Copy(Path.Combine(Data, "landscape.jpg"), photo);
        SmartNamer.TestWriter = (instruction, text) => instruction switch
        {
            "picture" => "A mountain lake at sunset. The sky is orange and the water is still.",
            _ when instruction.Contains("Turkish", StringComparison.Ordinal) => "Gün batımında dağ gölü",
            _ when instruction.Contains("Arabic", StringComparison.Ordinal) => "بحيرة جبلية عند الغروب",
            _ => text,
        };
        var converters = new ConverterRegistry();
        Assert.Equal("A mountain lake at sunset", await SmartNamer.NameAsync(photo, converters, "en", "en", useModel: true));
        Assert.Equal("بحيرة جبلية عند الغروب", await SmartNamer.NameAsync(photo, converters, "ar", "en", useModel: true));
        // "Each file's own language" names a photo in the interface's.
        Assert.Equal("Gün batımında dağ gölü", await SmartNamer.NameAsync(photo, converters, null, "tr", useModel: true));
    }

    [Fact]
    public async Task An_office_file_is_named_by_the_title_someone_gave_it()
    {
        var given = Titled("budget.docx", "Quarterly budget review");
        var stand = Titled("stand.docx", "Microsoft Word - Document1.docx");
        var arabic = Titled("plan.docx", "خطة العمل");
        var converters = new ConverterRegistry();
        Assert.Equal("Quarterly budget review", await SmartNamer.NameAsync(given, converters, null, "en", useModel: false));
        Assert.Equal("خطة العمل", await SmartNamer.NameAsync(arabic, converters, "ar", "en", useModel: false));
        // A program's stand-in is passed over; with nothing else to read, the name stays.
        Assert.NotEqual("Microsoft Word - Document1.docx", await SmartNamer.NameAsync(stand, converters, null, "en", useModel: false));
    }

    [Fact]
    public async Task A_song_is_named_by_its_artist_and_title()
    {
        var ffmpeg = Petal.Core.Util.ToolLocator.Ffmpeg;
        Assert.NotNull(ffmpeg);
        var song = Path.Combine(_dir, "track01.mp3");
        var run = await Petal.Core.Util.ProcessRunner.RunAsync(ffmpeg!,
            ["-v", "error", "-i", Path.Combine(Data, "mixtape.mp3"), "-c", "copy", "-metadata", "title=Summer Evenings", "-metadata", "artist=Nour", song]);
        Assert.True(File.Exists(song), run.StandardError);
        Assert.Equal("Nour - Summer Evenings", await SmartNamer.NameAsync(song, new ConverterRegistry(), null, "en", useModel: false));
    }

    [Fact]
    public void Names_that_agree_are_numbered_and_none_goes_over_another_file()
    {
        var a = Touch("IMG_1.jpg");
        var b = Touch("IMG_2.jpg");
        var c = Touch("IMG_3.jpg");
        var keeps = Touch("Beach 2.jpg");
        Touch("Lake.jpg");
        var d = Touch("IMG_4.jpg");
        var names = new Dictionary<string, string?> { [a] = "Beach", [b] = "Beach", [c] = "Beach", [d] = "Lake" };
        var rule = new RenameRule { Pattern = "{content}", NumberClashes = true };
        var plan = BatchRename.Plan([a, b, c, d, keeps], rule, content: p => names.GetValueOrDefault(p));
        Assert.All(plan, i => Assert.Equal(RenameProblem.None, i.Problem));
        Assert.Equal(["Beach.jpg", "Beach 3.jpg", "Beach 4.jpg", "Lake 2.jpg"], plan.Take(4).Select(i => i.NewName));
        // Beach 2.jpg (no name found: it keeps its own) holds its name.
        Assert.False(plan[4].Changes);
        // Without numbering, the old way, the clash is shown and nothing is renamed.
        var plain = BatchRename.Plan([a, b], rule with { NumberClashes = false }, content: p => names.GetValueOrDefault(p));
        Assert.All(plain, i => Assert.Equal(RenameProblem.Duplicate, i.Problem));
    }

    [Fact]
    public async Task Renaming_by_content_in_the_window_and_History_puts_every_file_back() => await Task.Run(() =>
        PdfEditorWindowTests.RunOnInterface(async () =>
        {
            var folder = Path.Combine(_dir, "Inbox");
            Directory.CreateDirectory(folder);
            string[] files = ["scan001.pdf", "scan002.pdf", "IMG_1.jpg", "notes.txt"];
            var paths = files.Select(f => Path.Combine(folder, f)).ToList();
            for (int i = 0; i < paths.Count; i++)
                File.WriteAllText(paths[i], "file " + i);
            var before = Snapshot(folder);
            var found = new Dictionary<string, string?>
            {
                [paths[0]] = "Invoice 55 ACME 2026-05-03",
                [paths[1]] = "Invoice 55 ACME 2026-05-03",
                [paths[2]] = "CON",
                [paths[3]] = null,
            };
            var window = new Petal.App.Tools.Windows.RenameWindow(paths, new ScreenPoint(-20000, -20000))
            {
                ShowActivated = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            window.Show();
            window.Show("{content}", found.ToDictionary(p => p.Key, p => p.Value is null ? null : SmartNamer.Tidy(p.Value)));
            Assert.Equal(["Invoice 55 ACME 2026-05-03.pdf", "Invoice 55 ACME 2026-05-03 2.pdf", "CON 1.jpg", "notes.txt"],
                window.Planned.Select(i => i.NewName));
            window.Press();
            await Task.Yield();
            Assert.True(File.Exists(Path.Combine(folder, "Invoice 55 ACME 2026-05-03 2.pdf")));
            Assert.True(File.Exists(Path.Combine(folder, "CON 1.jpg")));

            var entry = Assert.Single(History.Entries);
            Assert.Equal(3, History.Undo(entry.Id).Done);
            Assert.Equal(before, Snapshot(folder));
        }));

    /// <summary>
    /// With the real models, to be read: PETAL_RENAMECONTENT=1 names testdata's files in English, Arabic and each file's own
    /// language, and prints what each would be called. PETAL_RENAMECONTENT_MODELS names a models folder,
    /// PETAL_RENAMECONTENT_HEARING a Whisper model, PETAL_RENAMECONTENT_FOLDER other files to name.
    /// </summary>
    [Fact]
    public async Task The_real_models_name_files_by_what_they_hold()
    {
        if (Environment.GetEnvironmentVariable("PETAL_RENAMECONTENT") != "1")
            return;
        var saved = Petal.Core.Models.ModelStore.Folder;
        if (Environment.GetEnvironmentVariable("PETAL_RENAMECONTENT_MODELS") is { Length: > 0 } models)
            Petal.Core.Models.ModelStore.Folder = models;
        SmartNamer.TestHearing = Environment.GetEnvironmentVariable("PETAL_RENAMECONTENT_HEARING") is { Length: > 0 } hearing ? hearing : null;
        try
        {
            await Name();
        }
        finally
        {
            Petal.Core.Models.ModelStore.Folder = saved;
        }
    }

    private async Task Name()
    {
        var converters = Petal.App.EngineSetup.CreateConverters();
        var files = Environment.GetEnvironmentVariable("PETAL_RENAMECONTENT_FOLDER") is { Length: > 0 } folder
            ? Directory.GetFiles(folder)
            : new[] { "landscape.jpg", "figures.png", "album.pdf", "landscape.pdf", "weekend.mp4", "mixtape.mp3", "leaflet.idml" }.Select(f => Path.Combine(Data, f)).ToArray();
        foreach (var language in new string?[] { "en", "ar", null })
            foreach (var file in files)
            {
                var started = DateTime.Now;
                var name = await SmartNamer.NameAsync(file, converters, language, "en", useModel: true);
                _output.WriteLine($"{language ?? "own"}\t{Path.GetFileName(file)}\t{name ?? "(stays)"}\t{(DateTime.Now - started).TotalSeconds:0.0}s");
            }
    }

    private static string Data
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "testdata")))
                dir = dir.Parent;
            return Path.Combine(dir!.FullName, "testdata");
        }
    }

    private string Touch(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, name);
        return path;
    }

    private string Titled(string name, string title)
    {
        var path = Path.Combine(_dir, name);
        using (var package = Package.Open(path, FileMode.Create))
            package.PackageProperties.Title = title;
        return path;
    }

    private static Dictionary<string, string> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
}
