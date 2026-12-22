using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ImageMagick;
using Petal.Core.Text;
using Petal.Recipes;
using SkiaSharp;
using Xunit;

namespace Petal.Tests;

/// <summary>
/// Check Before Sending: files holding every kind of thing that shouldn't go further, looked through, cleaned, and the clean
/// copies read back by other means (their own bytes, the ZIP's parts, PdfPig) to be sure nothing is left and nothing else went.
/// </summary>
public sealed class SharingCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-sharing-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string P(string name) => Path.Combine(_dir, name);

    // ---------- Word ----------

    /// <summary>
    /// A letter by Layla at Secret Ltd, with a template on her PC, a comment, an insertion, a deletion, a paragraph mark
    /// deleted, a row inserted, hidden text, a formatting change, and an e-mail address and a card number in its words.
    /// </summary>
    private string MakeLetter()
    {
        var path = P("letter.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            Run R(string text) => new(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            var body = new Body(
                new Paragraph(
                    R("Dear Sam, "),
                    new CommentRangeStart { Id = "0" },
                    R("the price is final."),
                    new CommentRangeEnd { Id = "0" },
                    new Run(new CommentReference { Id = "0" })),
                new Paragraph(
                    R("We agreed on "),
                    new DeletedRun(new Run(new DeletedText("ninety"))) { Id = "1", Author = "Layla" },
                    new InsertedRun(R("eighty")) { Id = "2", Author = "Layla" },
                    R(" pounds.")),
                new Paragraph(
                    new ParagraphProperties(new ParagraphMarkRunProperties(new Deleted { Id = "3", Author = "Layla" })),
                    R("Joined ")),
                new Paragraph(R("together.")),
                new Paragraph(
                    R("Visible "),
                    new Run(new RunProperties(new Vanish()), new Text("our real margin is 40%")),
                    new Run(new RunProperties(new Bold(), new RunPropertiesChange(new PreviousRunProperties()) { Id = "4", Author = "Layla" }), new Text("bold now"))),
                new Table(
                    new TableProperties(new TableWidth { Width = "0", Type = TableWidthUnitValues.Auto }),
                    new TableGrid(new GridColumn { Width = "4000" }),
                    new TableRow(new TableCell(new Paragraph(R("kept row")))),
                    new TableRow(new TableRowProperties(new Inserted { Id = "5", Author = "Layla" }), new TableCell(new Paragraph(R("inserted row")))),
                    new TableRow(new TableRowProperties(new Deleted { Id = "6", Author = "Layla" }), new TableCell(new Paragraph(R("deleted row"))))),
                new Paragraph(R("Write to layla.private@example.com or pay with 4111 1111 1111 1111.")));
            main.Document = new Document(body);
            var comments = main.AddNewPart<WordprocessingCommentsPart>();
            comments.Comments = new Comments(new Comment(new Paragraph(R("Too cheap? Ask Omar"))) { Id = "0", Author = "Layla Haddad", Initials = "LH" });
            var settings = main.AddNewPart<DocumentSettingsPart>();
            var template = settings.AddExternalRelationship("http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate",
                new Uri("file:///C:/Users/Layla/AppData/Roaming/Microsoft/Templates/Prices.dotm"));
            settings.Settings = new Settings(new AttachedTemplate { Id = template.Id }, new TrackRevisions());
            doc.PackageProperties.Creator = "Layla Haddad";
            doc.PackageProperties.LastModifiedBy = "Layla Haddad";
            var app = doc.AddExtendedFilePropertiesPart();
            app.Properties = new DocumentFormat.OpenXml.ExtendedProperties.Properties(new DocumentFormat.OpenXml.ExtendedProperties.Company("Secret Ltd"));
        }
        return path;
    }

    [Fact]
    public async Task A_letter_shows_its_author_comments_changes_hidden_text_and_private_details()
    {
        var report = await SharingCheck.InspectAsync(MakeLetter());
        Assert.Null(report.Problem);
        Assert.True(report.Cleanable);
        Assert.False(report.Coverable);
        Assert.Contains(report.Findings, f => f is { Kind: SharingKind.Person, Value: "Layla Haddad" });
        Assert.Contains(report.Findings, f => f is { Kind: SharingKind.Person, Value: "Secret Ltd" });
        Assert.Contains(report.Findings, f => f.Kind == SharingKind.Other && f.Value.Contains("Prices.dotm"));
        Assert.Equal(1, Assert.Single(report.Findings, f => f.Kind == SharingKind.Comments).Count);
        // Deleted text, inserted text, the paragraph mark, the formatting change and the two rows.
        Assert.Equal(6, Assert.Single(report.Findings, f => f.Kind == SharingKind.Changes).Count);
        Assert.Equal(1, Assert.Single(report.Findings, f => f.Kind == SharingKind.Hidden).Count);
        var email = Assert.Single(report.Findings, f => f.Private == PrivateKind.Email);
        Assert.Equal("la•••@example.com", email.Value);
        Assert.Single(report.Findings, f => f.Private == PrivateKind.Card);
    }

    [Fact]
    public async Task A_clean_letter_reads_as_if_every_change_was_accepted_and_keeps_nothing_of_who_wrote_it()
    {
        var input = MakeLetter();
        var before = File.ReadAllBytes(input);
        var output = P("letter Clean.docx");
        var cleaned = await SharingCheck.CleanAsync(input, output, new SharingOptions());
        Assert.Empty(cleaned.Left);
        Assert.Equal(before, File.ReadAllBytes(input));

        // Read back as plain XML out of the ZIP, not through the code that cleaned it.
        using var zip = ZipFile.OpenRead(output);
        string Part(string name) => zip.GetEntry(name) is { } e ? new StreamReader(e.Open()).ReadToEnd() : "";
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.DoesNotContain(names, n => n.Contains("comments", StringComparison.OrdinalIgnoreCase) || n.Contains("people", StringComparison.OrdinalIgnoreCase));
        var document = Part("word/document.xml");
        foreach (var gone in new[] { "w:ins ", "w:ins>", "w:del ", "w:del>", "w:delText", "w:vanish", "w:rPrChange", "commentReference", "commentRangeStart", "ninety", "our real margin", "deleted row", "Ask Omar" })
            Assert.DoesNotContain(gone, document);
        foreach (var kept in new[] { "eighty", "Dear Sam", "kept row", "inserted row", "bold now", "Visible", "layla.private@example.com" })
            Assert.Contains(kept, document);
        Assert.Matches("Joined </w:t>.*together", document.Replace("\r", "").Replace("\n", ""));
        var settings = Part("word/settings.xml");
        Assert.DoesNotContain("trackRevisions", settings);
        Assert.DoesNotContain("attachedTemplate", settings);
        Assert.DoesNotContain("Layla", Part("word/_rels/settings.xml.rels"));
        Assert.DoesNotContain("Layla", Part("docProps/core.xml"));
        Assert.DoesNotContain("Secret Ltd", Part("docProps/app.xml"));
        AssertValid(output);

        // Looked through again, only the private details the user chose not to cover are still there.
        var again = await SharingCheck.InspectAsync(output);
        Assert.All(again.Findings, f => Assert.Equal(SharingKind.Private, f.Kind));
    }

    [Fact]
    public async Task Only_what_was_chosen_comes_out()
    {
        var input = MakeLetter();
        var details = P("details.docx");
        await SharingCheck.CleanAsync(input, details, new SharingOptions(Details: true, Content: false));
        var report = await SharingCheck.InspectAsync(details);
        Assert.DoesNotContain(report.Findings, f => f.IsDetail);
        Assert.Contains(report.Findings, f => f.Kind == SharingKind.Comments);
        Assert.Contains(report.Findings, f => f.Kind == SharingKind.Changes);

        var content = P("content.docx");
        await SharingCheck.CleanAsync(input, content, new SharingOptions(Details: false, Content: true));
        report = await SharingCheck.InspectAsync(content);
        Assert.DoesNotContain(report.Findings, f => f.IsContent);
        Assert.Contains(report.Findings, f => f is { Kind: SharingKind.Person, Value: "Layla Haddad" });
    }

    // ---------- Excel and PowerPoint ----------

    [Fact]
    public async Task A_sheets_notes_and_a_decks_comments_and_their_authors_go()
    {
        var sheet = P("prices.xlsx");
        using (var book = SpreadsheetDocument.Create(sheet, SpreadsheetDocumentType.Workbook))
        {
            var workbook = book.AddWorkbookPart();
            workbook.Workbook = new DocumentFormat.OpenXml.Spreadsheet.Workbook(new DocumentFormat.OpenXml.Spreadsheet.Sheets(
                new DocumentFormat.OpenXml.Spreadsheet.Sheet { Name = "Prices", SheetId = 1, Id = "rId9" }));
            var part = workbook.AddNewPart<WorksheetPart>("rId9");
            part.Worksheet = new DocumentFormat.OpenXml.Spreadsheet.Worksheet(new DocumentFormat.OpenXml.Spreadsheet.SheetData(
                new DocumentFormat.OpenXml.Spreadsheet.Row(new DocumentFormat.OpenXml.Spreadsheet.Cell(
                    new DocumentFormat.OpenXml.Spreadsheet.InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text("Call +44 20 7946 0958")))
                { CellReference = "A1", DataType = DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString }) { RowIndex = 1 }));
            var notes = part.AddNewPart<WorksheetCommentsPart>();
            notes.Comments = new DocumentFormat.OpenXml.Spreadsheet.Comments(
                new DocumentFormat.OpenXml.Spreadsheet.Authors(new DocumentFormat.OpenXml.Spreadsheet.Author("Layla Haddad")),
                new DocumentFormat.OpenXml.Spreadsheet.CommentList(new DocumentFormat.OpenXml.Spreadsheet.Comment(
                    new DocumentFormat.OpenXml.Spreadsheet.CommentText(new DocumentFormat.OpenXml.Spreadsheet.Run(new DocumentFormat.OpenXml.Spreadsheet.Text("raise it"))))
                { Reference = "A1", AuthorId = 0 }));
        }
        var report = await SharingCheck.InspectAsync(sheet);
        Assert.Equal(1, Assert.Single(report.Findings, f => f.Kind == SharingKind.Comments).Count);
        Assert.Single(report.Findings, f => f.Private == PrivateKind.Phone);
        var cleanSheet = P("prices Clean.xlsx");
        Assert.Empty((await SharingCheck.CleanAsync(sheet, cleanSheet, new SharingOptions())).Left);
        using (var zip = ZipFile.OpenRead(cleanSheet))
        {
            Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("comments", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(zip.Entries, e => new StreamReader(e.Open()).ReadToEnd().Contains("Layla"));
        }
        AssertValid(cleanSheet);

        var deck = P("pitch.pptx");
        using (var slides = PresentationDocument.Create(deck, PresentationDocumentType.Presentation))
        {
            var presentation = slides.AddPresentationPart();
            presentation.Presentation = new DocumentFormat.OpenXml.Presentation.Presentation(new DocumentFormat.OpenXml.Presentation.SlideIdList());
            var first = presentation.AddNewPart<SlidePart>();
            first.Slide = new DocumentFormat.OpenXml.Presentation.Slide(new DocumentFormat.OpenXml.Presentation.CommonSlideData(new DocumentFormat.OpenXml.Presentation.ShapeTree()));
            presentation.Presentation.SlideIdList!.Append(new DocumentFormat.OpenXml.Presentation.SlideId { Id = 256U, RelationshipId = presentation.GetIdOfPart(first) });
            var authors = presentation.AddNewPart<CommentAuthorsPart>();
            authors.CommentAuthorList = new DocumentFormat.OpenXml.Presentation.CommentAuthorList(
                new DocumentFormat.OpenXml.Presentation.CommentAuthor { Id = 0, Name = "Layla Haddad", Initials = "LH", LastIndex = 1, ColorIndex = 0 });
            var slide = presentation.SlideParts.First();
            var comments = slide.AddNewPart<SlideCommentsPart>();
            comments.CommentList = new DocumentFormat.OpenXml.Presentation.CommentList(new DocumentFormat.OpenXml.Presentation.Comment(
                new DocumentFormat.OpenXml.Presentation.Position { X = 10, Y = 10 }, new DocumentFormat.OpenXml.Presentation.Text("fix the chart"))
            { AuthorId = 0, Index = 1, DateTime = new DateTime(2026, 12, 1) });
        }
        report = await SharingCheck.InspectAsync(deck);
        Assert.Equal(1, Assert.Single(report.Findings, f => f.Kind == SharingKind.Comments).Count);
        var cleanDeck = P("pitch Clean.pptx");
        Assert.Empty((await SharingCheck.CleanAsync(deck, cleanDeck, new SharingOptions())).Left);
        using (var zip = ZipFile.OpenRead(cleanDeck))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("comment", StringComparison.OrdinalIgnoreCase)
                                                    || new StreamReader(e.Open()).ReadToEnd().Contains("Layla"));
    }

    // ---------- PDF ----------

    [Fact]
    public async Task A_pdfs_author_and_private_words_are_taken_out_of_the_file_itself()
    {
        var input = P("invoice.pdf");
        Petal.Engines.Documents.Pdf.PdfFonts.EnsureInitialized();
        using (var document = new PdfSharp.Pdf.PdfDocument())
        {
            document.Info.Author = "Layla Haddad";
            document.Info.Title = "Invoice for Omar";
            var page = document.AddPage();
            using (var gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(page))
            {
                var font = new PdfSharp.Drawing.XFont("Arial", 14);
                gfx.DrawString("Invoice 2026-114", font, PdfSharp.Drawing.XBrushes.Black, 60, 80);
                gfx.DrawString("Questions: billing.layla@example.com", font, PdfSharp.Drawing.XBrushes.Black, 60, 120);
            }
            document.Save(input);
        }
        var report = await SharingCheck.InspectAsync(input);
        Assert.True(report.Coverable);
        Assert.Contains(report.Findings, f => f is { Kind: SharingKind.Person, Value: "Layla Haddad" });
        Assert.Contains(report.Findings, f => f.Kind == SharingKind.Other && f.Value.Contains("Invoice for Omar"));
        Assert.Single(report.Findings, f => f.Private == PrivateKind.Email);

        var output = P("invoice Clean.pdf");
        var cleaned = await SharingCheck.CleanAsync(input, output, new SharingOptions(Cover: true));
        Assert.Equal(1, cleaned.Covered);
        Assert.Empty(cleaned.Left);
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(output))
        {
            var words = string.Join(" ", pdf.GetPages().Select(p => p.Text));
            Assert.Contains("Invoice 2026-114", words);
            Assert.DoesNotContain("example.com", words);
            Assert.True(string.IsNullOrEmpty(pdf.Information.Author));
            Assert.True(string.IsNullOrEmpty(pdf.Information.Title));
        }
        Assert.DoesNotContain("Layla", Encoding.Latin1.GetString(File.ReadAllBytes(output)));

        // Without covering, the words stay and only the details go.
        var plain = P("invoice details.pdf");
        var kept = await SharingCheck.CleanAsync(input, plain, new SharingOptions(Cover: false));
        Assert.Empty(kept.Left);
        Assert.Contains((await SharingCheck.InspectAsync(plain)).Findings, f => f.Private == PrivateKind.Email);
    }

    // ---------- pictures ----------

    [Fact]
    public async Task A_photos_place_and_camera_go_and_the_picture_stays_as_it_was()
    {
        var input = P("beach.jpg");
        using (var image = new MagickImage(MagickColors.SkyBlue, 640, 480))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "Apple");
            exif.SetValue(ExifTag.Model, "iPhone 15 Pro");
            exif.SetValue(ExifTag.Artist, "Layla Haddad");
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            exif.SetValue(ExifTag.GPSLatitude, [new Rational(41, 1), new Rational(1, 1), new Rational(0, 1)]);
            exif.SetValue(ExifTag.GPSLongitudeRef, "E");
            exif.SetValue(ExifTag.GPSLongitude, [new Rational(28, 1), new Rational(58, 1), new Rational(0, 1)]);
            image.SetProfile(exif);
            image.Quality = 92;
            image.Write(input);
        }
        var report = await SharingCheck.InspectAsync(input);
        Assert.Contains(report.Findings, f => f.Kind == SharingKind.Location && f.Value.StartsWith("41.01", StringComparison.Ordinal));
        Assert.Contains(report.Findings, f => f.Kind == SharingKind.Device && f.Value.Contains("iPhone 15 Pro"));
        Assert.Contains(report.Findings, f => f is { Kind: SharingKind.Person, Value: "Layla Haddad" });

        var output = P("beach Clean.jpg");
        Assert.Empty((await SharingCheck.CleanAsync(input, output, new SharingOptions())).Left);
        var bytes = Encoding.Latin1.GetString(File.ReadAllBytes(output));
        Assert.DoesNotContain("iPhone", bytes);
        Assert.DoesNotContain("Layla", bytes);
        using var clean = new MagickImage(output);
        Assert.Null(clean.GetExifProfile()?.GetValue(ExifTag.GPSLatitude));
        Assert.Equal((640u, 480u), (clean.Width, clean.Height));
    }

    [Fact]
    public async Task A_screenshot_with_an_email_address_has_it_covered_when_asked()
    {
        if (!Petal.Engines.Documents.DocumentEngine.IsOcrAvailable)
            return;
        var input = P("screen.png");
        using (var bitmap = new SKBitmap(1400, 500))
        using (var canvas = new SKCanvas(bitmap))
        using (var font = new SKFont(SKTypeface.FromFamilyName("Arial"), 48))
        using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true })
        {
            canvas.Clear(SKColors.White);
            canvas.DrawText("Order shipped today", 60, 120, font, paint);
            canvas.DrawText("Contact: layla.haddad@example.com", 60, 300, font, paint);
            using var image = SKImage.FromBitmap(bitmap);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(input, png.ToArray());
        }
        var report = await SharingCheck.InspectAsync(input);
        Assert.Single(report.Findings, f => f.Private == PrivateKind.Email);

        var output = P("screen Clean.png");
        var cleaned = await SharingCheck.CleanAsync(input, output, new SharingOptions(Cover: true));
        Assert.Equal(1, cleaned.Covered);
        Assert.Empty(cleaned.Left);
        var read = await Petal.Engines.Imaging.ImageRedactor.ReadTextAsync(output);
        Assert.Contains("Order", read);
        Assert.DoesNotContain("example", read);
    }

    // ---------- text ----------

    [Fact]
    public async Task A_text_file_is_looked_through_but_not_changed()
    {
        var input = P("notes.csv");
        File.WriteAllText(input, "name,card\nLayla,4111 1111 1111 1111\nOmar,5500 0000 0000 0004\n");
        var report = await SharingCheck.InspectAsync(input);
        Assert.False(report.Cleanable);
        Assert.Equal(2, Assert.Single(report.Findings, f => f.Private == PrivateKind.Card).Count);
        Assert.True(SharingCheck.CanCheck(input));
        Assert.False(SharingCheck.CanCheck(P("archive.7z")));
    }

    private static void AssertValid(string path)
    {
        using OpenXmlPackage package = path.EndsWith(".docx", StringComparison.Ordinal) ? WordprocessingDocument.Open(path, false) : SpreadsheetDocument.Open(path, false);
        var errors = new DocumentFormat.OpenXml.Validation.OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(e => e.Description + " @ " + e.Path?.XPath).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Take(10)));
    }

    [Theory]
    [InlineData("layla.private@example.com", PrivateKind.Email, "la•••@example.com")]
    [InlineData("4111 1111 1111 1111", PrivateKind.Card, "41••••••11")]
    [InlineData("hunter2", PrivateKind.Secret, "••••••")]
    [InlineData("0555", PrivateKind.Phone, "••••")]
    public void A_detail_shown_is_partly_hidden(string text, PrivateKind kind, string shown) =>
        Assert.Equal(shown, SharingCheck.Masked(text, kind));
}

/// <summary>The window on real files: what it finds, and the clean copies it makes put together in one ZIP.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class CheckBeforeSendingWindowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-check-window-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Photo(string name)
    {
        var path = Path.Combine(_dir, name);
        using var image = new MagickImage(MagickColors.Orange, 320, 240);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Model, "Pixel 9");
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(39, 1), new Rational(55, 1), new Rational(0, 1)]);
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif.SetValue(ExifTag.GPSLongitude, [new Rational(32, 1), new Rational(51, 1), new Rational(0, 1)]);
        image.SetProfile(exif);
        image.Write(path);
        return path;
    }

    [Fact]
    public void Two_photos_and_a_list_are_looked_through_and_the_photos_come_back_clean_in_one_zip() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var first = Photo("first.jpg");
        var second = Photo("second.jpg");
        var list = Path.Combine(_dir, "list.csv");
        File.WriteAllText(list, "Omar,4111 1111 1111 1111\n");
        var before = File.ReadAllBytes(first);

        var window = new Petal.App.Tools.Windows.CheckBeforeSendingWindow(Petal.Core.Tools.ToolRegistry.Get(Petal.Core.Tools.ToolId.CheckBeforeSending),
            [first, second, list, Path.Combine(_dir, "song.7z")], new Petal.App.Jobs.JobRunner(null!), new Petal.App.Input.ScreenPoint(-20000, -20000))
        {
            ShowActivated = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
        };
        window.Show();
        await window.Looked.WaitAsync(TimeSpan.FromSeconds(60));
        var shown = string.Join("\n", Texts(window));
        Assert.Contains("first.jpg", shown);
        Assert.Contains("list.csv", shown);
        // A file it can't look through isn't listed at all.
        Assert.DoesNotContain("song.7z", shown);
        Assert.Contains("Camera or device: Pixel 9", shown);
        Assert.Contains("1 card number", shown);
        Assert.Equal(System.Windows.Visibility.Visible, window.ZipBox.Visibility);
        // No picture here holds words to cover.
        Assert.Equal(System.Windows.Visibility.Collapsed, window.CoverBox.Visibility);

        window.ZipBox.IsChecked = true;
        window.MakeCopies();
        await window.Making!.WaitAsync(TimeSpan.FromSeconds(60));

        var archive = Assert.Single(Directory.GetFiles(_dir, "*.zip"));
        Assert.Equal("Clean copies.zip", Path.GetFileName(archive));
        // Only the ZIP is new: the copies made for it are gone, and the originals are as they were.
        Assert.Equal(["Clean copies.zip", "first.jpg", "list.csv", "second.jpg"], Directory.GetFiles(_dir).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal(before, File.ReadAllBytes(first));
        using var zip = ZipFile.OpenRead(archive);
        Assert.Equal(["first Clean.jpg", "second Clean.jpg"], zip.Entries.Select(e => e.FullName).Order().ToArray());
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var image = new MagickImage(stream);
            Assert.Null(image.GetExifProfile()?.GetValue(ExifTag.GPSLatitude));
            Assert.Null(image.GetExifProfile()?.GetValue(ExifTag.Model));
        }
    });

    private static IEnumerable<string> Texts(System.Windows.DependencyObject root)
    {
        if (root is System.Windows.Controls.TextBlock text)
            yield return text.Text;
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>())
            foreach (var t in Texts(child))
                yield return t;
    }
}
