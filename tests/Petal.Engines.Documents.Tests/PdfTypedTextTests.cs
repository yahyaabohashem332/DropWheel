using Petal.Engines.Documents.Pdf;

namespace Petal.Engines.Documents.Tests;

/// <summary>Text typed onto a PDF is broken into lines as the editor showed it.</summary>
public sealed class PdfTypedTextTests
{
    [Fact]
    public void A_word_wider_than_its_box_is_broken_to_fit()
    {
        PdfFonts.EnsureInitialized();
        var link = "https://example.com/" + new string('a', 180);
        var lines = PdfFonts.BreakRtl(link, "Arial", 10, false, false, 100);
        Assert.True(lines.Count > 3, $"{lines.Count} lines");
        Assert.All(lines, line => Assert.True(PdfFonts.Measure(line, "Arial", 10, false, false) <= 100, line));
        Assert.Equal(link, string.Concat(lines));
    }

    [Fact]
    public void Spaces_typed_in_a_row_stay()
    {
        PdfFonts.EnsureInitialized();
        Assert.Equal(["Name    Date"], PdfFonts.BreakRtl("Name    Date", "Arial", 10, false, false, 300));
        Assert.Equal(["  indented"], PdfFonts.BreakRtl("  indented", "Arial", 10, false, false, 300));
        // Where a line breaks, its spaces go.
        var lines = PdfFonts.BreakRtl("one two three four five six seven", "Arial", 10, false, false, 60);
        Assert.All(lines, line => Assert.Equal(line.Trim(), line));
        Assert.Equal("one two three four five six seven", string.Join(" ", lines));
    }
}
