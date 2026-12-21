using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Pdf;
using M = Petal.Engines.Documents.Model;

namespace Petal.Engines.Documents.Tests;

/// <summary>Arabic documents written as PDF: tables start at the right, and an emoji in an Arabic line gets a font that has it.</summary>
public sealed class PdfRightToLeftWritingTests
{
    private static M.TableCell Cell(string text)
    {
        var cell = new M.TableCell();
        var p = new M.Paragraph();
        p.Inlines.Add(new TextRun(text));
        cell.Blocks.Add(p);
        return cell;
    }

    private static string Write(string name, Block block)
    {
        var doc = new DocModel();
        doc.Blocks.Add(block);
        var path = Path.Combine(Fixtures.Instance.NewOutputDir(name), "out.pdf");
        PdfDocWriter.Write(doc, path);
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_arabic_tables_first_column_is_on_the_right(bool rightToLeft)
    {
        var table = new M.Table { RightToLeft = rightToLeft };
        foreach (var (first, second) in new[] { ("Alpha", "Beta"), ("Gamma", "Delta") })
        {
            var row = new M.TableRow();
            row.Cells.Add(Cell(first));
            row.Cells.Add(Cell(second));
            table.Rows.Add(row);
        }
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(Write("rtl-table-" + rightToLeft, table));
        var words = pdf.GetPage(1).GetWords().ToDictionary(w => w.Text, w => w.BoundingBox.Left);
        Assert.Equal(rightToLeft, words["Alpha"] > words["Beta"]);
        Assert.Equal(rightToLeft, words["Gamma"] > words["Delta"]);
    }

    [Fact]
    public void An_emoji_in_an_arabic_line_is_drawn_with_the_emoji_font()
    {
        var p = new M.Paragraph();
        p.Inlines.Add(new TextRun("مرحبا بكم 😀 في الدرس الأول"));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(Write("rtl-emoji", p));
        var fonts = pdf.GetPage(1).Letters.Select(l => l.FontName ?? "").Distinct().ToList();
        Assert.Contains(fonts, f => f.Contains("Emoji", StringComparison.OrdinalIgnoreCase));
    }
}
