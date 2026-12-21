using DocumentFormat.OpenXml.Packaging;
using Petal.Engines.Documents.Pdf;
using SkiaSharp;

namespace Petal.Engines.Documents.Tests;

/// <summary>PDF to PowerPoint with editable text: every word shows once, either as a text box or in the slide's picture.</summary>
public sealed class PdfToPptxTests
{
    private const string Catalog = "<</Type/Catalog/Pages 2 0 R>>";

    private static string Page(int contents) =>
        $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents {contents} 0 R/Resources<</Font<</F1 5 0 R>>/XObject<</Fm 6 0 R/Im 7 0 R>>>>>>";

    [Fact]
    public async Task Sideways_words_form_words_and_a_scans_hidden_words_show_once()
    {
        var dir = Fixtures.Instance.NewOutputDir("pdf-pptx-once");
        var grey = string.Concat(Enumerable.Repeat(new string([(char)200, (char)200, (char)200]), 400));
        var path = new RawPdf().Object(1, Catalog).Object(2, "<</Type/Pages/Kids[3 0 R 9 0 R 11 0 R]/Count 3>>")
            // A line of words, and a label up the side as a chart's axis has.
            .Object(3, Page(4)).Stream(4, "", "BT /F1 20 Tf 50 300 Td (Hello public words) Tj ET q 0 1 -1 0 300 100 cm BT /F1 14 Tf 0 0 Td (Sideways axis label) Tj ET Q")
            .Object(5, RawPdf.Helvetica)
            .Stream(6, "/Type/XObject/Subtype/Form/BBox[0 0 400 400]/Resources<</Font<</F1 5 0 R>>>>", "BT /F1 20 Tf 50 200 Td (Form words here) Tj ET")
            .Stream(7, "/Type/XObject/Subtype/Image/Width 20/Height 20/ColorSpace/DeviceRGB/BitsPerComponent 8", grey)
            // Words drawn through a form.
            .Object(9, Page(10)).Stream(10, "", "/Fm Do")
            // A searchable scan: a picture with the words as invisible text over it.
            .Object(11, Page(12)).Stream(12, "", "q 400 0 0 400 0 0 cm /Im Do Q BT 3 Tr /F1 20 Tf 50 300 Td (Scanned words here) Tj ET")
            .Save(dir, "in.pdf");
        var output = Path.Combine(dir, "out.pptx");
        await PdfToPptx.WriteAsync(path, output, PdfToPptxMode.EditableText, 72, 90, new PdfContentOptions { Ocr = false }, null, CancellationToken.None);

        using var deck = PresentationDocument.Open(output, false);
        var slides = deck.PresentationPart!.SlideParts.ToList();
        string Text(SlidePart slide) => string.Join(" ", slide.Slide!.Descendants<DocumentFormat.OpenXml.Drawing.Text>().Select(t => t.Text));
        Assert.Contains("Hello", Text(slides[0]));
        Assert.DoesNotContain("Form", Text(slides[1]));
        Assert.DoesNotContain("Scanned", Text(slides[2]));
        // The sideways label is still in the first slide's picture: dark pixels where it runs up the page.
        using var picture = SKBitmap.Decode(slides[0].ImageParts.Single().GetStream());
        int dark = 0;
        for (int y = 400 - 300; y < 400 - 100; y++)
            for (int x = 285; x < 300; x++)
                if (picture.GetPixel(x, y).Red < 100)
                    dark++;
        Assert.True(dark > 30, $"{dark} dark pixels where the sideways label was");
    }
}
