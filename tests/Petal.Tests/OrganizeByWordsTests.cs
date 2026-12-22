using System.Security.Cryptography;
using ImageMagick;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.Core.Jobs;
using Petal.Core.Tools;
using Petal.Recipes;
using Xunit.Abstractions;

namespace Petal.Tests;

/// <summary>
/// Sorting a folder as the user describes it: the model's rules are read with suspicion, the plan never sends a file out
/// of the folder or over another, and History puts every file back where it was, byte for byte.
/// </summary>
[Collection("History")]
public sealed class OrganizeByWordsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-sortwords-").FullName;
    private readonly string _folder;
    private readonly string _previousHistory = History.FilePath;
    private readonly ITestOutputHelper _output;

    public OrganizeByWordsTests(ITestOutputHelper output)
    {
        _output = output;
        History.FilePath = Path.Combine(_dir, "history.json");
        History.Enabled = () => true;
        History.Reload();
        _folder = Path.Combine(_dir, "Downloads");
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        OrganizeByWords.TestWriter = null;
        History.FilePath = _previousHistory;
        History.Reload();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Write(string relative, string text, DateTime? changed = null)
    {
        var path = Path.Combine(_folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (changed is { } when)
            File.SetLastWriteTime(path, when);
        return path;
    }

    private string Photo(string relative, DateTime changed)
    {
        var path = Path.Combine(_folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var image = new MagickImage(MagickColors.Teal, 64, 48))
            image.Write(path);
        File.SetLastWriteTime(path, changed);
        return path;
    }

    /// <summary>Every file under the folder: its place, size and hash.</summary>
    private Dictionary<string, (long Size, string Hash)> Snapshot() =>
        Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).ToDictionary(
            p => Path.GetRelativePath(_folder, p),
            p => (new FileInfo(p).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))), StringComparer.OrdinalIgnoreCase);

    // ---- What the model writes ----

    [Fact]
    public void Rules_are_read_from_a_reply_wrapped_in_words_and_a_code_block()
    {
        var rules = OrganizeByWords.ReadRules("""
            Here are the rules:
            ```json
            {"rules": [
              {"folder": "الفواتير", "kinds": ["invoice"], "name": ["فاتورة", "invoice"]},
              {"folder": "Photos/{year}", "kinds": ["Photos"], "after": "2020-01-01",},
              {"folder": "Big", "larger_mb": "50"},
            ]}
            ```
            """);
        Assert.Equal(3, rules.Count);
        Assert.Equal("الفواتير", rules[0].Folder);
        Assert.Equal([FileKind.Invoice], rules[0].Kinds);
        Assert.Equal(["فاتورة", "invoice"], rules[0].NameWords);
        Assert.Equal([FileKind.Picture], rules[1].Kinds);
        Assert.Equal(new DateTime(2020, 1, 1), rules[1].After);
        Assert.Equal(50, rules[2].LargerMb);
        // A list alone is taken too.
        Assert.Equal("Docs", OrganizeByWords.ReadRules("""[{"folder": "Docs", "extensions": ["docx", "*.PDF"]}]""")[0].Folder);
        Assert.Equal([".docx", ".pdf"], OrganizeByWords.ReadRules("""[{"folder": "Docs", "extensions": ["docx", "*.PDF"]}]""")[0].Extensions);
    }

    [Theory]
    [InlineData("")]
    [InlineData("I can't help with that.")]
    [InlineData("{\"rules\": [{\"folder\": \"Invoices\", \"kinds\": [\"invoice\"]")]
    [InlineData("{\"rules\": []}")]
    [InlineData("{\"folders\": [{\"folder\": \"Invoices\"}]}")]
    // Every folder leaves the one being sorted, or can't be made.
    [InlineData("{\"rules\": [{\"folder\": \"../Elsewhere\"}, {\"folder\": \"C:\\\\Windows\"}, {\"folder\": \"/root\"}, {\"folder\": \"a/../../b\"}, {\"folder\": \"~/x\"}, {\"folder\": \"CON\"}, {\"folder\": \"a*b\"}, {\"folder\": \"a/b/c/d/e\"}, {\"folder\": \"{name}\"}, {\"folder\": \"  \"}]}")]
    public void A_reply_with_no_rule_that_can_be_kept_is_refused(string reply) =>
        Assert.Throws<SortRulesException>(() => OrganizeByWords.ReadRules(reply));

    [Fact]
    public void Folders_stay_inside_and_conditions_that_mean_nothing_drop_their_rule()
    {
        var rules = OrganizeByWords.ReadRules("""
            {"rules": [
              {"folder": "..\\..\\Desktop", "kinds": ["pdf"]},
              {"folder": "Cats", "kinds": ["cats", "felines"]},
              {"folder": "Old", "before": "last summer"},
              {"folder": "Rest"}
            ]}
            """);
        // Only the rule with no conditions at all is kept: it takes every file the others didn't.
        var rest = Assert.Single(rules);
        Assert.Equal("Rest", rest.Folder);
        Assert.Equal("Photos/{year}", OrganizeByWords.Folder(" Photos \\ {year} "));
        Assert.Null(OrganizeByWords.Folder("Photos/.."));
        Assert.Null(OrganizeByWords.Folder("D:Photos"));
        Assert.Null(OrganizeByWords.Folder("lpt1.txt"));
        // Thirty rules at most.
        var many = "{\"rules\": [" + string.Join(",", Enumerable.Range(0, 50).Select(i => $"{{\"folder\": \"F{i}\", \"name\": [\"w{i}\"]}}")) + "]}";
        Assert.Equal(OrganizeByWords.MostRules, OrganizeByWords.ReadRules(many).Count);
    }

    [Fact]
    public void The_model_is_shown_counts_years_and_some_names_never_all_of_a_big_folder()
    {
        var files = Enumerable.Range(0, 500).Select(i => Write($"note {i}.txt", "x", new DateTime(2019 + i % 5, 3, 1))).ToList();
        files.Add(Write("Reports/q1.pdf", "x", new DateTime(2024, 1, 1)));
        var shown = OrganizeByWords.Describe(_folder, files);
        Assert.Contains("Files: 501", shown);
        Assert.Contains("text: 500 (.txt 500)", shown);
        Assert.Contains("between 2019 and 2024", shown);
        Assert.True(shown.Split('\n').Count(l => l.StartsWith("note ")) <= 80);
        Assert.DoesNotContain(_dir, shown);
    }

    [Theory]
    [InlineData("فاتورة الكهرباء آذار.pdf", true)]
    [InlineData("إيصال دفع.jpg", true)]
    [InlineData("Invoice_INV-2041.pdf", true)]
    [InlineData("amazon receipt.png", true)]
    [InlineData("Fatura Mart.pdf", true)]
    [InlineData("فاکتور خرید.pdf", true)]
    [InlineData("reçu loyer.pdf", true)]
    [InlineData("Factura luz.pdf", true)]
    [InlineData("kwitansi listrik.pdf", true)]
    [InlineData("billboard design.pdf", false)]
    [InlineData("holiday.jpg", false)]
    public void Invoices_are_known_by_their_name_in_the_eight_languages(string name, bool invoice) =>
        Assert.Equal(invoice, Organizer.HasInvoiceName(name));

    // ---- The plan and moving ----

    [Fact]
    public async Task A_plan_moves_only_what_its_rules_take_into_free_names_inside_the_folder()
    {
        var invoice = Write("invoice 2041.pdf", "a");
        var other = Write("Old/invoice 2041.pdf", "b");
        Write("Invoices/invoice 2041.pdf", "already there");
        var cat = Photo("cat.jpg", new DateTime(2021, 6, 2));
        var dog = Photo("Old/dog.png", new DateTime(2023, 1, 9));
        var list = Write("list.txt", "milk");
        var rules = OrganizeByWords.ReadRules("""
            {"rules": [
              {"folder": "Invoices", "name": ["INVOICE"]},
              {"folder": "Photos/{year}", "kinds": ["picture"]}
            ]}
            """);
        var files = new[] { invoice, other, cat, dog, list, Path.Combine(_folder, "Invoices", "invoice 2041.pdf") };
        var looked = await OrganizeByWords.LookAsync(files, rules, new ConverterRegistry(), new ConversionSettings());
        var plan = OrganizeByWords.Plan(_folder, looked, rules);
        var moves = plan.Moves.ToDictionary(m => Path.GetRelativePath(_folder, m.From), m => Path.GetRelativePath(_folder, m.To));
        Assert.Equal(Path.Combine("Invoices", "invoice 2041 2.pdf"), moves["invoice 2041.pdf"]);
        Assert.Equal(Path.Combine("Invoices", "invoice 2041 3.pdf"), moves[Path.Combine("Old", "invoice 2041.pdf")]);
        Assert.Equal(Path.Combine("Photos", "2021", "cat.jpg"), moves["cat.jpg"]);
        Assert.Equal(Path.Combine("Photos", "2023", "dog.png"), moves[Path.Combine("Old", "dog.png")]);
        Assert.Equal(4, moves.Count);
        // The list, and the invoice already in its folder, stay.
        Assert.Equal(2, plan.Staying);
        // A screenshot asked for apart goes apart, even by a rule written after the pictures'; an invoice by name stays
        // with its rule written first, as the name rule asks about no kind.
        var screenshot = new SortedFile("s.png", ".png", [FileKind.Screenshot, FileKind.Picture], 1, DateTime.Now, "s", null);
        var apart = OrganizeByWords.ReadRules("""[{"folder": "P", "kinds": ["picture"]}, {"folder": "S", "kinds": ["screenshot"]}, {"folder": "N", "name": ["s"]}]""");
        Assert.Equal(1, OrganizeByWords.Choose(screenshot, apart));
        Assert.Equal(0, OrganizeByWords.Choose(screenshot, apart, new HashSet<int> { 1 }));
        var byName = OrganizeByWords.ReadRules("""[{"folder": "N", "name": ["s"]}, {"folder": "S", "kinds": ["screenshot"]}]""");
        Assert.Equal(0, OrganizeByWords.Choose(screenshot, byName));
        // A rule turned off moves nothing of its own: the pictures stay.
        Assert.Equal(2, OrganizeByWords.Plan(_folder, looked, rules, new HashSet<int> { 1 }).Moves.Count);
    }

    [Fact]
    public async Task Organizing_by_words_moves_the_files_and_History_puts_every_one_back_byte_for_byte() => await Task.Run(() =>
        PdfEditorWindowTests.RunOnInterface(async () =>
        {
            Write("فاتورة كهرباء.pdf", "%PDF-1.4 electricity");
            Write("Scans/invoice march.pdf", "%PDF-1.4 march");
            Photo("beach.jpg", new DateTime(2022, 8, 1));
            Photo("Phone/IMG_1.jpg", new DateTime(2024, 2, 3));
            Write("notes.txt", "keep me here");
            var locked = Write("Scans/invoice open.pdf", "%PDF-1.4 open");
            var before = Snapshot();
            string? shown = null, told = null;
            OrganizeByWords.TestWriter = (instruction, text) =>
            {
                told = instruction;
                shown = text;
                return """{"rules": [{"folder": "الفواتير", "name": ["فاتورة", "invoice"]}, {"folder": "صور/{year}", "kinds": ["picture"]}]}""";
            };

            var window = new Petal.App.Tools.Windows.OrganizeFolderWindow(ToolRegistry.Get(ToolId.OrganizeFolder), FolderContents.Read([_folder]),
                new JobRunner(new ConverterRegistry()), new ScreenPoint(-20000, -20000))
            {
                ShowActivated = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            window.Show();
            window.Describe();
            window.RequestBox.Text = "الفواتير في مجلد، والصور حسب السنة، والباقي كما هو";
            // Subfolders too.
            window.IncludeSubfolders = true;
            window.Press();
            await window.Planning!.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Contains("«الفواتير في مجلد، والصور حسب السنة، والباقي كما هو»", told);
            Assert.Contains("Files: 6", shown);

            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                window.Press();
                await window.Organizing!.WaitAsync(TimeSpan.FromSeconds(60));
            }
            var after = Snapshot();
            Assert.Contains(Path.Combine("الفواتير", "فاتورة كهرباء.pdf"), after.Keys);
            Assert.Contains(Path.Combine("الفواتير", "invoice march.pdf"), after.Keys);
            Assert.Contains(Path.Combine("صور", "2022", "beach.jpg"), after.Keys);
            Assert.Contains(Path.Combine("صور", "2024", "IMG_1.jpg"), after.Keys);
            Assert.Contains("notes.txt", after.Keys);
            // Open in another program: it stayed where it was.
            Assert.Contains(Path.Combine("Scans", "invoice open.pdf"), after.Keys);
            Assert.Equal(before.Count, after.Count);

            var entry = Assert.Single(History.Entries);
            var outcome = History.Undo(entry.Id);
            Assert.Equal(4, outcome.Done);
            Assert.Equal(before, Snapshot());
            // The folders it made are gone again; the ones that were there stay.
            Assert.False(Directory.Exists(Path.Combine(_folder, "الفواتير")));
            Assert.False(Directory.Exists(Path.Combine(_folder, "صور")));
            Assert.True(Directory.Exists(Path.Combine(_folder, "Phone")));
        }));

    /// <summary>
    /// With the real model, to be read: PETAL_SORTWORDS=1 sorts a made-up Downloads folder as asked in Arabic and in
    /// English (PETAL_SORTWORDS_REQUEST for another request), and prints the rules and where each file would go.
    /// </summary>
    [Fact]
    public async Task The_real_model_writes_rules_that_sort_a_downloads_folder()
    {
        if (Environment.GetEnvironmentVariable("PETAL_SORTWORDS") != "1")
            return;
        var files = new List<string>
        {
            Write("فاتورة الكهرباء آذار.pdf", "x", new DateTime(2025, 3, 4)),
            Write("Invoice_INV-2041.pdf", "x", new DateTime(2025, 5, 1)),
            Write("receipt amazon.pdf", "x", new DateTime(2024, 11, 20)),
            Write("CV Yasmin 2025.docx", "x", new DateTime(2025, 1, 2)),
            Write("contract draft.docx", "x", new DateTime(2023, 7, 7)),
            Write("budget.xlsx", "x", new DateTime(2024, 2, 2)),
            Write("lecture 3.pptx", "x", new DateTime(2024, 10, 10)),
            Write("setup-7zip.exe", "x", new DateTime(2022, 1, 1)),
            Write("photos backup.zip", "x", new DateTime(2023, 3, 3)),
            Write("notes.txt", "x", new DateTime(2025, 6, 6)),
            Photo("IMG_2031.jpg", new DateTime(2021, 8, 9)),
            Photo("IMG_4410.jpg", new DateTime(2023, 12, 25)),
            Photo("PXL_20240714.jpg", new DateTime(2024, 7, 14)),
            Photo("Screenshot 2025-02-01 101010.png", new DateTime(2025, 2, 1)),
            Write("song.mp3", "x", new DateTime(2020, 5, 5)),
        };
        var requests = Environment.GetEnvironmentVariable("PETAL_SORTWORDS_REQUEST") is { Length: > 0 } asked ? [asked]
            : new[] { "الفواتير والإيصالات في مجلد، والصور حسب السنة، والباقي كما هو", "Put documents and spreadsheets in Work, installers and archives in Setup, and leave everything else." };
        foreach (var request in requests)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var rules = await OrganizeByWords.RulesAsync(_folder, files, request);
            _output.WriteLine($"«{request}» in {watch.Elapsed.TotalSeconds:0.0} s");
            foreach (var rule in rules)
                _output.WriteLine($"  {rule.Folder}: kinds [{string.Join(", ", rule.Kinds)}] ext [{string.Join(", ", rule.Extensions)}] name [{string.Join(", ", rule.NameWords)}] text [{string.Join(", ", rule.TextWords)}] after {rule.After:d} before {rule.Before:d}");
            var looked = await OrganizeByWords.LookAsync(files, rules, new ConverterRegistry(), new ConversionSettings());
            var plan = OrganizeByWords.Plan(_folder, looked, rules);
            foreach (var move in plan.Moves)
                _output.WriteLine($"    {Path.GetFileName(move.From)} -> {Path.GetRelativePath(_folder, move.To)}");
            _output.WriteLine($"  {plan.Staying} stay");
            Assert.NotEmpty(plan.Moves);
        }
    }
}
