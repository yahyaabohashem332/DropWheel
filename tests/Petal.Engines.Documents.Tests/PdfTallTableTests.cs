using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Pdf;
using M = Petal.Engines.Documents.Model;

namespace Petal.Engines.Documents.Tests;

/// <summary>A table's row can't break across pages: what a long cell holds must still all reach the PDF.</summary>
public sealed class PdfTallTableTests
{
    private static M.TableCell Cell(params string[] paragraphs)
    {
        var cell = new M.TableCell();
        foreach (var text in paragraphs)
        {
            var p = new M.Paragraph();
            p.Inlines.Add(new TextRun(text));
            cell.Blocks.Add(p);
        }
        return cell;
    }

    private static string Written(string name, M.Table table)
    {
        var doc = new DocModel();
        doc.Blocks.Add(table);
        var path = Path.Combine(Fixtures.Instance.NewOutputDir(name), "out.pdf");
        PdfDocWriter.Write(doc, path);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        // Only what lies on its page: what runs off the foot of a page is still in the file, but nobody sees it.
        return string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords().Where(w => w.BoundingBox.Bottom >= 0 && w.BoundingBox.Top <= p.Height)).Select(w => w.Text));
    }

    private static string[] Many => Enumerable.Range(1, 300).Select(i => $"Paragraph number {i} of the letter.").ToArray();

    [Fact]
    public void A_page_wrapped_in_a_one_cell_table_comes_out_whole()
    {
        var row = new M.TableRow();
        row.Cells.Add(Cell(Many));
        var table = new M.Table();
        table.Rows.Add(row);
        var text = Written("tall-one-cell", table);
        Assert.Contains("Paragraph number 300 of the letter.", text);
    }

    [Fact]
    public void A_long_cell_beside_others_comes_out_whole()
    {
        var table = new M.Table();
        foreach (var cells in new[] { new[] { Cell("Name"), Cell("Notes") }, new[] { Cell("First"), Cell(Many) }, new[] { Cell("Second"), Cell("Short") } })
        {
            var row = new M.TableRow();
            row.Cells.AddRange(cells);
            table.Rows.Add(row);
        }
        var text = Written("tall-two-cells", table);
        Assert.Contains("Paragraph number 300 of the letter.", text);
        Assert.Contains("Second", text);
    }
}
