using Petal.Engines.Documents.Pdf;
using Petal.Engines.Documents.Translate;

namespace Petal.Engines.Documents.Tests;

/// <summary>Translating a PDF in place, with a stand-in translator: no model, no network.</summary>
public sealed class PdfTranslationTests
{
    private const string Catalog = "<</Type/Catalog/Pages 2 0 R>>";

    private static Task<IReadOnlyList<string>> Longer(IReadOnlyList<string> texts, IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(texts.Select(t => $"{t} traduit et bien plus long {t} encore").ToList());

    private static Task<IReadOnlyList<string>> Short(IReadOnlyList<string> texts, IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(texts.Select(_ => "Hallo").ToList());

    [Fact]
    public async Task Small_print_whose_translation_is_too_long_is_still_translated()
    {
        var dir = Fixtures.Instance.NewOutputDir("translate-small-print");
        var path = new RawPdf().Object(1, Catalog).Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>")
            .Object(3, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>")
            .Stream(4, "", "BT /F1 6 Tf 50 300 Td (Terms apply to every order placed) Tj ET").Object(5, RawPdf.Helvetica).Save(dir, "in.pdf");
        var output = Path.Combine(dir, "out.pdf");
        await PdfTranslation.RunAsync(path, output, "en", "fr", Longer, null, CancellationToken.None);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(output);
        Assert.Contains("traduit", pdf.GetPage(1).Text);
    }

    [Fact]
    public async Task A_searchable_scan_has_its_words_covered_under_the_translation()
    {
        // A scan's words are in its picture (red here), with the same words as invisible text over them.
        var dir = Fixtures.Instance.NewOutputDir("translate-scan");
        var red = string.Concat(Enumerable.Repeat(new string([(char)255, (char)0, (char)0]), 400));
        var path = new RawPdf().Object(1, Catalog).Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>")
            .Object(3, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>/XObject<</Im 6 0 R>>>>>>")
            .Stream(4, "", "q 140 0 0 12 55 299 cm /Im Do Q BT 3 Tr /F1 20 Tf 50 300 Td (Hello public words) Tj ET").Object(5, RawPdf.Helvetica)
            .Stream(6, "/Type/XObject/Subtype/Image/Width 20/Height 20/ColorSpace/DeviceRGB/BitsPerComponent 8", red).Save(dir, "in.pdf");
        static int Red(string file)
        {
            var page = PdfInfo.RenderPage(file, 0, 400);
            int count = 0;
            for (int y = 400 - 311; y < 400 - 299; y++)
                for (int x = 55; x < 195; x++)
                {
                    int at = y * page.Stride + x * 4;
                    // Blue, green, red.
                    if (page.Pixels[at + 2] > 200 && page.Pixels[at + 1] < 80 && page.Pixels[at] < 80)
                        count++;
                }
            return count;
        }
        Assert.True(Red(path) > 1000, "the test's scan doesn't show");
        var output = Path.Combine(dir, "out.pdf");
        await PdfTranslation.RunAsync(path, output, "en", "de", Short, null, CancellationToken.None);
        Assert.True(Red(output) < 50, $"{Red(output)} pixels of the scan's words still show");
    }
}
