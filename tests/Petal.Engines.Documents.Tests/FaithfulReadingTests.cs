using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Petal.Engines.Documents.IO;
using Petal.Engines.Documents.IWork;
using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Sheets;
using Petal.Engines.Documents.Text;
using M = Petal.Engines.Documents.Model;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Petal.Engines.Documents.Tests;

/// <summary>Documents, books and sheets keep what they hold: merged cells, alignment, notes, times, and files that are odd or damaged.</summary>
public sealed class FaithfulReadingTests
{
    private static List<string?> Texts(TableCell?[] row) => row.Select(c => c?.Blocks.PlainText().Trim()).ToList();

    [Fact]
    public void Merged_cells_leave_the_next_cell_under_its_own_column()
    {
        var doc = HtmlReader.Parse("<table><tr><td colspan=2 rowspan=2>A</td><td>B</td></tr><tr><td>C</td></tr><tr><td>D</td><td>E</td><td>F</td></tr></table>");
        var rows = TableLayout.Filled(doc.Blocks.OfType<M.Table>().Single());
        Assert.Equal(["A", null, "B"], Texts(rows[0]));
        Assert.Equal([null, null, "C"], Texts(rows[1]));
        Assert.Equal(["D", "E", "F"], Texts(rows[2]));

        var markdown = MarkdownWriter.ToMarkdown(doc).Split('\n');
        Assert.Contains(markdown, l => l.Replace(" ", "") == "|||C|");
        Assert.Contains(PlainTextIO.Render(doc).Split('\n'), l => l.StartsWith(' ') && l.Trim() == "C");
    }

    [Fact]
    public void Spans_larger_than_the_table_are_kept_to_it()
    {
        var doc = HtmlReader.Parse("<table><tr><td colspan=100 rowspan=2147483647>A</td><td>B</td></tr><tr><td>C</td></tr></table>");
        var table = doc.Blocks.OfType<M.Table>().Single();
        var (rows, columns) = TableLayout.Layout(table);
        Assert.Equal(2, columns);
        Assert.Equal(2, rows.Count);
        var filled = TableLayout.Filled(table);
        Assert.Equal(["A", "B"], Texts(filled[0]));
        Assert.Equal([null, "C"], Texts(filled[1]));
        // Every writer gets through it.
        foreach (var write in new Action<string>[] { p => DocxWriter.Write(doc, p), p => OdtWriter.Write(doc, p), p => RtfWriter.Write(doc, p), p => HtmlWriter.Write(doc, p) })
        {
            var path = Path.Combine(Fixtures.Instance.NewOutputDir("spans"), "out");
            write(path);
            Assert.True(new FileInfo(path).Length > 0);
        }
    }

    [Fact]
    public void A_word_file_keeps_its_alignment_notes_and_every_word()
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("word-edges"), "edges.docx");
        using (var word = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = word.AddMainDocumentPart();
            var footnotes = main.AddNewPart<FootnotesPart>();
            footnotes.Footnotes = new W.Footnotes(
                new W.Footnote(new W.Paragraph(new W.Run(new W.Text("The source of it.")))) { Id = 1 });
            const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            main.Document = new W.Document(new W.Body(
                // Word's left and right are swapped in a right-to-left paragraph: its "left" is where it starts.
                new W.Paragraph(new W.ParagraphProperties(new W.BiDi(), new W.Justification { Val = W.JustificationValues.Left }),
                    new W.Run(new W.Text("مرحبا بالعالم"))),
                new W.Paragraph(new W.ParagraphProperties(new W.BiDi(), new W.Justification { Val = W.JustificationValues.Right }),
                    new W.Run(new W.Text("مع التحية"))),
                // Right in a left-to-right one is its end.
                new W.Paragraph(new W.ParagraphProperties(new W.Justification { Val = W.JustificationValues.Right }),
                    new W.Run(new W.Text("Signed"))),
                new W.Paragraph(new W.Run(new W.Text("A claim")), new W.Run(new W.FootnoteReference { Id = 1 })),
                new W.Paragraph(new OpenXmlUnknownElement("w", "smartTag", ns) { InnerXml = $"<w:r xmlns:w=\"{ns}\"><w:t>Istanbul</w:t></w:r>" }),
                // A whole field in one run: its code isn't shown, its result is.
                new W.Paragraph(new W.Run(new W.FieldChar { FieldCharType = W.FieldCharValues.Begin }, new W.FieldCode(" PAGE "),
                    new W.FieldChar { FieldCharType = W.FieldCharValues.Separate }, new W.Text("7"), new W.FieldChar { FieldCharType = W.FieldCharValues.End })),
                new W.Paragraph(new W.Run(new W.Text("Before")), new W.Run(new W.Break { Type = W.BreakValues.Page }), new W.Run(new W.Text("After")))));
        }

        var doc = DocxReader.Read(path);
        var paragraphs = doc.Blocks.OfType<M.Paragraph>().ToList();
        string Text(M.Paragraph p) => p.Inlines.PlainText().Trim();
        Assert.Equal(Alignment.Start, paragraphs.Single(p => Text(p) == "مرحبا بالعالم").Alignment);
        Assert.Equal(Alignment.End, paragraphs.Single(p => Text(p) == "مع التحية").Alignment);
        Assert.Equal(Alignment.End, paragraphs.Single(p => Text(p) == "Signed").Alignment);
        Assert.Contains(paragraphs, p => Text(p) == "A claim[1]");
        Assert.Contains(paragraphs, p => Text(p) == "[1] The source of it.");
        Assert.Contains(paragraphs, p => Text(p) == "Istanbul");
        Assert.Contains(paragraphs, p => Text(p) == "7");
        Assert.DoesNotContain(paragraphs, p => Text(p).Contains("PAGE", StringComparison.Ordinal));
        var before = doc.Blocks.FindIndex(b => b is M.Paragraph p && Text(p) == "Before");
        Assert.IsType<PageBreak>(doc.Blocks[before + 1]);
        Assert.Equal("After", Text(Assert.IsType<M.Paragraph>(doc.Blocks[before + 2])));
    }

    [Fact]
    public void A_right_to_left_table_stays_right_to_left()
    {
        var doc = HtmlReader.Parse("<div dir=rtl><table><tr><td>الاسم</td><td>العدد</td></tr></table></div>");
        Assert.True(doc.Blocks.OfType<M.Table>().Single().RightToLeft);
        var dir = Fixtures.Instance.NewOutputDir("rtl-table");
        var docx = Path.Combine(dir, "t.docx");
        DocxWriter.Write(doc, docx);
        Assert.True(DocxReader.Read(docx).Blocks.OfType<M.Table>().Single().RightToLeft);
        var odt = Path.Combine(dir, "t.odt");
        OdtWriter.Write(doc, odt);
        Assert.True(OdtReader.Read(odt).Blocks.OfType<M.Table>().Single().RightToLeft);
        Assert.True(RtfReader.Parse(RtfWriter.Render(doc)).Blocks.OfType<M.Table>().Single().RightToLeft);
    }

    [Fact]
    public void Pictures_and_files_on_other_computers_are_not_opened()
    {
        var dir = Fixtures.Instance.NewOutputDir("html-share");
        Assert.Null(HtmlReader.ResolveFile(dir, "file://somehost/share/a.png"));
        Assert.Null(HtmlReader.ResolveFile(dir, @"\\somehost\share\a.png"));
        Assert.Null(HtmlReader.ResolveFile(dir, @"/\somehost\share\a.png"));
        File.WriteAllBytes(Path.Combine(dir, "a.png"), [1, 2, 3]);
        Assert.Equal([1, 2, 3], HtmlReader.ResolveFile(dir, "a.png"));
    }

    [Fact]
    public void Html_keeps_captions_line_breaks_in_code_and_links_that_are_safe()
    {
        var doc = HtmlReader.Parse("<table><caption>Table 1</caption><tr><td>x</td></tr></table><pre>one<br>two</pre><p><a href=\"javascript:alert(1)\">bad</a></p>");
        Assert.Contains(doc.Blocks.OfType<M.Paragraph>(), p => p.Inlines.PlainText().Trim() == "Table 1");
        Assert.Equal("one\ntwo", doc.Blocks.OfType<CodeBlock>().Single().Text.TrimEnd());
        var html = new HtmlWriter().Render(doc.Blocks, "t", doc.Metadata);
        Assert.DoesNotContain("javascript:", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Rtf_leaves_out_hidden_and_deleted_words_and_keeps_merged_cells()
    {
        var doc = RtfReader.Parse(@"{\rtf1\ansi Shown {\v hidden }{\deleted gone }text\par}");
        Assert.Equal("Shown text", doc.Blocks.OfType<M.Paragraph>().Single().Inlines.PlainText().Trim());

        var table = RtfReader.Parse(@"{\rtf1\ansi\trowd\clmgf\cellx1000\clmrg\cellx2000\cellx3000 Wide\cell\cell Next\cell\row"
                                    + @"\trowd\cellx1000\cellx2000\cellx3000 a\cell b\cell c\cell\row\pard After\par}")
            .Blocks.OfType<M.Table>().Single();
        var row = TableLayout.Filled(table)[0];
        Assert.Equal(["Wide", null, "Next"], Texts(row));
    }

    [Fact]
    public void Cancel_stops_a_big_sheet_while_it_is_read()
    {
        var dir = Fixtures.Instance.NewOutputDir("sheet-cancel");
        var model = new WorkbookModel();
        var big = new SheetModel("Big");
        for (var r = 0; r < 6000; r++)
            big.Rows.Add([new SheetCell("row " + r), new SheetCell((double)r)]);
        model.Sheets.Add(big);
        var xlsx = Path.Combine(dir, "big.xlsx");
        var ods = Path.Combine(dir, "big.ods");
        var csv = Path.Combine(dir, "big.csv");
        ExcelSheets.WriteXlsx(model, xlsx);
        OdsSheets.Write(model, ods);
        DelimitedText.Write(model.Sheets[0], csv, ',');

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ExcelSheets.ReadXlsx(xlsx, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => OdsSheets.Read(ods, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => DelimitedText.Read(csv, ',', cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => SpreadsheetConverter.Read(xlsx, Petal.Core.Formats.Formats.Xlsx, cancelled.Token));

        // Not cancelled, every row is there.
        Assert.Equal(6000, ExcelSheets.ReadXlsx(xlsx, CancellationToken.None).Sheets[0].Rows.Count);
        Assert.Equal(6000, DelimitedText.Read(csv, ',', CancellationToken.None).Sheets[0].Rows.Count);
    }

    [Fact]
    public void Markdown_tasks_keep_their_ticks()
    {
        var doc = MarkdownReader.Parse("- [x] done\n- [ ] to do\n");
        var items = doc.Blocks.OfType<ListBlock>().Single().Items.Select(i => i.Blocks.PlainText().Trim()).ToList();
        Assert.Equal(["☑ done", "☐ to do"], items);
    }

    [Fact]
    public void Text_and_pages_are_read_in_their_own_encoding()
    {
        TextFile.EnsureCodePages();
        // UTF-8 with one stray byte is still UTF-8.
        var utf8 = Encoding.UTF8.GetBytes("مرحبا بالعالم، هذا نص طويل بما يكفي").Concat(new byte[] { 0xA0 }).ToArray();
        Assert.StartsWith("مرحبا بالعالم", TextFile.Decode(utf8));
        // A page that says it is Windows-1256.
        var page = Encoding.ASCII.GetBytes("<html><head><meta charset=\"windows-1256\"></head><body><p>")
            .Concat(Encoding.GetEncoding(1256).GetBytes("مرحبا")).Concat(Encoding.ASCII.GetBytes("</p></body></html>")).ToArray();
        Assert.Contains("مرحبا", TextFile.DecodeMarkup(page));
    }

    [Fact]
    public void Deep_nesting_is_refused_rather_than_closing_the_app()
    {
        // On a small stack, so that a few thousand levels are already too many.
        var html = string.Concat(Enumerable.Repeat("<blockquote>", 5_000)) + "deep";
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => HtmlReader.Parse(html)), 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Equal("This file is nested too deeply to be converted.", Assert.IsType<InvalidDataException>(error).Message);
    }

    [Fact]
    public void A_protected_book_is_refused_in_words()
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("drm"), "locked.epub");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Add(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(text);
            }
            Add("mimetype", "application/epub+zip");
            Add("META-INF/container.xml", "<container xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\"><rootfiles><rootfile full-path=\"content.opf\"/></rootfiles></container>");
            Add("content.opf", "<package xmlns=\"http://www.idpf.org/2007/opf\"><manifest><item id=\"c\" href=\"c.xhtml\" media-type=\"application/xhtml+xml\"/></manifest><spine><itemref idref=\"c\"/></spine></package>");
            Add("c.xhtml", "\u0001\u0002 noise");
            Add("META-INF/encryption.xml", "<encryption xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\" xmlns:enc=\"http://www.w3.org/2001/04/xmlenc#\">"
                + "<enc:EncryptedData><enc:EncryptionMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#aes128-cbc\"/><enc:CipherData><enc:CipherReference URI=\"c.xhtml\"/></enc:CipherData></enc:EncryptedData></encryption>");
        }
        var error = Assert.Throws<NotSupportedException>(() => Epub.Read(path));
        Assert.Equal("This book is protected against copying, so it can't be converted.", error.Message);
    }

    [Fact]
    public void A_damaged_apple_file_ends_instead_of_running_for_ever()
    {
        // A length of -6 once cast: it would walk back to the same field again and again.
        byte[] data = [0x06, 0x12, 0xFA, 0xFF, 0xFF, 0xFF, 0x0F];
        var task = Task.Run(() => IWorkFile.Runs(data).ToList());
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)));
        // A chunk that claims to unpack to terabytes is refused before anything is made.
        byte[] huge = [0x00, 0x06, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x1F];
        Assert.ThrowsAny<InvalidDataException>(() => IWorkFile.Unpack(huge));
    }

    [Fact]
    public void Sheet_times_durations_and_text_are_kept()
    {
        var dir = Fixtures.Instance.NewOutputDir("sheet-times");
        var source = Path.Combine(dir, "times.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Hours");
            ws.RightToLeft = true;
            ws.Cell(1, 1).Value = 40 / 24.0;
            ws.Cell(1, 1).Style.NumberFormat.Format = "[h]:mm";
            ws.Cell(1, 2).Value = 8.5 / 24;
            ws.Cell(1, 2).Style.NumberFormat.Format = "h:mm";
            ws.Cell(1, 3).Value = new DateTime(2024, 5, 1);
            ws.Cell(1, 3).Style.DateFormat.Format = "yyyy-mm-dd";
            wb.SaveAs(source);
        }
        var sheet = ExcelSheets.ReadXlsx(source).Sheets[0];
        Assert.Equal(["40:00:00", "08:30:00", "2024-05-01"], sheet.Rows[0].Select(c => c.RawText));
        Assert.True(sheet.RightToLeft);
        Assert.Equal("-01:15:00", new SheetCell(-TimeSpan.FromMinutes(75)).RawText);

        // Text that begins with an apostrophe keeps it, and the direction goes through.
        var model = new WorkbookModel();
        var written = new SheetModel("Sheet1") { RightToLeft = true };
        written.Rows.Add([new SheetCell("'Tis the season"), new SheetCell(TimeSpan.FromHours(40))]);
        model.Sheets.Add(written);
        var copy = Path.Combine(dir, "copy.xlsx");
        ExcelSheets.WriteXlsx(model, copy);
        var back = ExcelSheets.ReadXlsx(copy).Sheets[0];
        Assert.Equal(["'Tis the season", "40:00:00"], back.Rows[0].Select(c => c.RawText));
        Assert.True(back.RightToLeft);
        var ods = Path.Combine(dir, "copy.ods");
        OdsSheets.Write(model, ods);
        Assert.True(OdsSheets.Read(ods).Sheets[0].RightToLeft);
    }

    [Fact]
    public void A_csv_that_names_its_delimiter_is_read_by_it()
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("sep"), "sep.csv");
        File.WriteAllText(path, "sep=;\r\nname;count\r\nPetal;5\r\n");
        var rows = DelimitedText.Read(path, ',').Sheets[0].Rows;
        Assert.Equal(["name", "count"], rows[0].Select(c => c.RawText));
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void Emoji_in_right_to_left_lines_stay_whole()
    {
        var visual = Bidi.Reorder("مرحبا 😀 بكم");
        Assert.Contains("😀", visual, StringComparison.Ordinal);
        Assert.Equal(visual.Length, visual.EnumerateRunes().Sum(r => r.Utf16SequenceLength));
        Assert.DoesNotContain(visual.EnumerateRunes(), r => r == Rune.ReplacementChar);
    }
}
