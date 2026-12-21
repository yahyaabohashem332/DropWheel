using System.Text;
using Petal.Engines.Documents.Pdf;
using UglyToad.PdfPig;

namespace Petal.Engines.Documents.Tests;

/// <summary>
/// What a box hides must not be in the saved file, however the file was put together: each of these is built so that what is
/// under the box can be reached some other way than through the page, and the saved bytes are searched for it.
/// </summary>
public sealed class PdfRedactionLeakTests
{
    private const string Mark = "SECRETPIXELS", Other = "OTHERPICTURE";
    private const string Catalog = "<</Type/Catalog/Pages 2 0 R>>";
    private static readonly PdfArea OnThePicture = new(80, 280, 40, 40);

    private static async Task<(string Path, PdfEditResult Result)> Redact(string path, bool hidden = true, params PdfRedactItem[] boxes)
    {
        using var session = PdfEditSession.Open(path);
        var output = Path.Combine(Path.GetDirectoryName(path)!, "out.pdf");
        var result = await session.SaveAsync(new PdfEditRequest { Items = boxes.Length > 0 ? boxes : [new PdfRedactItem(0, OnThePicture)], RemoveHiddenDetails = hidden }, output);
        PdfStructureTests.AssertReferencesResolve(output);
        return (output, result);
    }

    private static string Page(int contents, string resources, string more = "") => $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents {contents} 0 R{resources}{more}>>";

    /// <summary>One page with a picture at 50,50 to 150,150 (from the bottom), painted by <paramref name="content"/>.</summary>
    private static RawPdf OnePage(string content, string resources) => new RawPdf()
        .Object(1, Catalog).Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>").Object(3, Page(4, $"/Resources<<{resources}>>"))
        .Stream(4, "", content + " BT /F1 20 Tf 50 300 Td (Hello public words) Tj ET").Object(5, RawPdf.Helvetica).Picture(6, Mark);

    private static void AssertRedrawn((string Path, PdfEditResult Result) saved, int pictures = 1)
    {
        Assert.Equal(pictures, saved.Result.PicturePages);
        Assert.DoesNotContain(Mark, PdfEditTests.Everything(saved.Path));
        var page = PdfInfo.RenderPage(saved.Path, 0, 400);
        int at = (int)(300 * page.Stride + 100 * 4);
        Assert.True(page.Pixels[at] < 10 && page.Pixels[at + 1] < 10 && page.Pixels[at + 2] < 10, "the box isn't black");
        using var pdf = PdfDocument.Open(saved.Path);
        Assert.Contains("Hello", pdf.GetPage(1).Text);
    }

    [Fact]
    public async Task A_picture_whose_resources_the_page_inherits_leaves_the_file()
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-inherited");
        var path = new RawPdf().Object(1, Catalog)
            .Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1/MediaBox[0 0 400 400]/Resources<</Font<</F1 5 0 R>>/XObject<</Im 6 0 R>>>>>>")
            .Object(3, "<</Type/Page/Parent 2 0 R/Contents 4 0 R>>")
            .Stream(4, "", "q 100 0 0 100 50 50 cm /Im Do Q BT /F1 20 Tf 50 300 Td (Hello public words) Tj ET").Object(5, RawPdf.Helvetica).Picture(6, Mark).Save(dir, "in.pdf");
        Assert.Contains(Mark, PdfEditTests.Everything(path));
        foreach (bool hidden in new[] { true, false })
        {
            var saved = await Redact(path, hidden);
            AssertRedrawn(saved);
            File.Delete(saved.Path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_picture_other_pages_only_list_leaves_the_file_and_one_they_show_stays_on_them(bool shared)
    {
        // Three pages with one list of resources: the second never draws the picture, the third draws another one.
        var dir = Fixtures.Instance.NewOutputDir("leak-shared");
        const string list = "<</Font<</F1 5 0 R>>/XObject<</Im 6 0 R/Ot 7 0 R/Fm 12 0 R>>>>";
        var resources = shared ? "/Resources 8 0 R" : "";
        var path = new RawPdf().Object(1, Catalog)
            .Object(2, "<</Type/Pages/Kids[3 0 R 9 0 R 11 0 R]/Count 3" + (shared ? "" : "/Resources " + list) + ">>")
            .Object(3, Page(4, resources)).Stream(4, "", "q 100 0 0 100 50 50 cm /Im Do Q BT /F1 20 Tf 50 300 Td (Hello public words) Tj ET")
            .Object(5, RawPdf.Helvetica).Picture(6, Mark).Picture(7, Other).Object(8, list)
            .Object(9, Page(10, resources)).Stream(10, "", "BT /F1 20 Tf 50 300 Td (Second page) Tj ET")
            .Object(11, Page(13, resources)).Stream(12, "/Type/XObject/Subtype/Form/BBox[0 0 400 400]", "q 100 0 0 100 50 50 cm /Ot Do Q")
            .Stream(13, "", "/Fm Do BT /F1 20 Tf 50 300 Td (Third page) Tj ET").Save(dir, "in.pdf");
        var saved = await Redact(path);
        AssertRedrawn(saved);
        Assert.Contains(Other, PdfEditTests.Everything(saved.Path));
        using var pdf = PdfDocument.Open(saved.Path);
        Assert.Contains("Second page", pdf.GetPage(2).Text);
        Assert.Contains("Third page", pdf.GetPage(3).Text);
        Assert.Single(pdf.GetPage(3).GetImages());
    }

    [Fact]
    public async Task A_picture_another_page_shows_too_stays_there_only()
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-logo");
        const string draws = "q 100 0 0 100 50 50 cm /Im#20A Do Q BT /F1 20 Tf 50 300 Td (Hello public words) Tj ET";
        const string list = "/Resources<</Font<</F1 5 0 R>>/XObject<</Im#20A 6 0 R>>>>";
        var path = new RawPdf().Object(1, Catalog).Object(2, "<</Type/Pages/Kids[3 0 R 7 0 R]/Count 2>>")
            .Object(3, Page(4, list)).Stream(4, "", draws).Object(5, RawPdf.Helvetica).Picture(6, Mark).Object(7, Page(8, list)).Stream(8, "", draws).Save(dir, "in.pdf");
        var saved = await Redact(path);
        Assert.Equal(1, saved.Result.PicturePages);
        using (var pdf = PdfDocument.Open(saved.Path))
            Assert.Equal(20, Assert.Single(pdf.GetPage(2).GetImages()).WidthInSamples);
        // Both pages boxed: nothing shows it any more.
        File.Delete(saved.Path);
        AssertRedrawn(await Redact(path, true, new PdfRedactItem(0, OnThePicture), new PdfRedactItem(1, OnThePicture)), 2);
    }

    /// <summary>Every way of painting a picture or a shape that isn't a picture's own operator.</summary>
    [Theory]
    [InlineData("a pattern", "/Pattern cs /P1 scn 20 20 300 300 re f")]
    [InlineData("a pattern within a saved state", "/Pattern cs /P1 scn q 1 0 0 1 0 0 cm 20 20 300 300 re f* Q")]
    [InlineData("a mask", "0 g q /G1 gs 20 20 300 300 re f Q")]
    [InlineData("a cut-out shape", "0 g 50 50 m 150 60 l 100 150 l h W n 20 20 300 300 re f")]
    [InlineData("a wide line", "0 g 120 w 50 170 m 350 170 l S")]
    [InlineData("a picture whose name is written with an escape", "q 100 0 0 100 50 50 cm /Im#20A Do Q")]
    [InlineData("a picture that can't be found", "q 100 0 0 100 50 50 cm /Lost Do Q")]
    public async Task What_a_box_covers_is_noticed_however_it_is_painted(string how, string content)
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-painted");
        var path = OnePage(content, "/Font<</F1 5 0 R>>/XObject<</Im#20A 6 0 R>>/Pattern<</P1 7 0 R>>/ExtGState<</G1 8 0 R>>")
            .Stream(7, "/Type/Pattern/PatternType 1/PaintType 1/TilingType 1/BBox[0 0 100 100]/XStep 100/YStep 100/Resources<</XObject<</Im 6 0 R>>>>", "q 100 0 0 100 0 0 cm /Im Do Q")
            .Object(8, "<</Type/ExtGState/SMask<</Type/Mask/S/Luminosity/G 9 0 R>>>>")
            .Stream(9, "/Type/XObject/Subtype/Form/BBox[0 0 400 400]/Group<</S/Transparency/CS/DeviceGray>>/Resources<</XObject<</Im 6 0 R>>>>", "q 100 0 0 100 50 50 cm /Im Do Q")
            .Save(dir, "in.pdf");
        Assert.True((await Redact(path)) is var saved && saved.Result.PicturePages == 1, how);
        AssertRedrawn(saved);
    }

    [Theory]
    [InlineData("1 1 0 rg 20 20 300 300 re f")]
    [InlineData("q 0 0 400 400 re W n 1 1 0 rg 20 20 300 300 re f Q")]
    [InlineData("q 0 0 m 400 0 l 400 400 l 0 400 l h W n 1 1 0 rg 20 20 300 300 re f Q")]
    [InlineData("/Pattern cs /P1 scn 300 300 50 50 re f 1 1 0 rg 20 20 300 300 re f")]
    public async Task A_plain_background_still_keeps_its_page_as_it_is(string content)
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-background");
        var path = OnePage(content, "/Font<</F1 5 0 R>>/Pattern<</P1 7 0 R>>")
            .Stream(7, "/Type/Pattern/PatternType 1/PaintType 1/TilingType 1/BBox[0 0 100 100]/XStep 100/YStep 100/Resources<<>>", "1 0 0 rg 0 0 9 9 re f").Save(dir, "in.pdf");
        Assert.Equal(0, (await Redact(path)).Result.PicturePages);
    }

    [Fact]
    public async Task Words_given_to_read_in_place_of_letters_leave_even_when_they_are_named_and_not_written_there()
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-spoken");
        // Three letters: too short to be looked for in the rest of the file.
        var path = OnePage("/Span /MC0 BDC BT /F1 20 Tf 82 92 Td (Kim) Tj ET EMC /Span <</E<4B696D>>> BDC EMC", "/Font<</F1 5 0 R>>/Properties<</MC0 7 0 R>>")
            .Object(7, "<</ActualText(Kim)>>").Save(dir, "in.pdf");
        var saved = await Redact(path);
        var all = PdfEditTests.Everything(saved.Path);
        Assert.DoesNotContain("Kim", all);
        Assert.DoesNotContain("4B696D", all);
    }

    [Fact]
    public async Task A_comment_on_the_area_leaves_with_its_replies_and_a_page_no_longer_in_the_file_does_too()
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-replies");
        var path = new RawPdf().Object(1, "<</Type/Catalog/Pages 2 0 R/Names<</Dests<</Names[(gone)[8 0 R/Fit](first)[3 0 R/Fit]]>>/Templates<</Names[(t) 15 0 R]>>>>>>")
            .Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>")
            .Object(3, Page(4, "/Resources<</Font<</F1 5 0 R>>>>", "/Annots[10 0 R 11 0 R 12 0 R 14 0 R]")).Stream(4, "", "BT /F1 20 Tf 50 300 Td (Hello public words) Tj ET").Object(5, RawPdf.Helvetica).Picture(6, Mark)
            // A page left out of the page tree, which a link still points at.
            .Object(8, "<</Type/Page/MediaBox[0 0 400 400]/Contents 9 0 R/Resources<</XObject<</Im 6 0 R>>/Font<</F1 5 0 R>>>>>>").Stream(9, "", "/Im Do BT /F1 20 Tf (Orphaned page) Tj ET")
            .Object(10, "<</Type/Annot/Subtype/Stamp/Rect[50 50 150 150]/AP<</N 13 0 R>>/Contents(Kim)/P 3 0 R>>")
            .Object(11, "<</Type/Annot/Subtype/Text/Rect[300 300 320 320]/IRT 10 0 R/Contents(Yes, Kim)/P 3 0 R>>")
            .Object(12, "<</Type/Annot/Subtype/Link/Rect[300 200 320 220]/Dest[8 0 R/Fit]/P 3 0 R>>")
            .Stream(13, "/Type/XObject/Subtype/Form/BBox[0 0 100 100]/Resources<</XObject<</Im 6 0 R>>>>", "q 100 0 0 100 0 0 cm /Im Do Q")
            .Object(14, "<</Type/Annot/Subtype/Text/Rect[200 300 220 320]/Contents(Nothing to do with it)/P 3 0 R>>")
            .Object(15, "<</Type/Template/MediaBox[0 0 400 400]/Contents 9 0 R/Resources<</XObject<</Im 6 0 R>>>>>>").Save(dir, "in.pdf");
        foreach (bool hidden in new[] { true, false })
        {
            var (saved, _) = await Redact(path, hidden);
            var all = PdfEditTests.Everything(saved);
            Assert.DoesNotContain(Mark, all);
            Assert.DoesNotContain("Kim", all);
            Assert.DoesNotContain("Orphaned page", all);
            Assert.Contains("Nothing to do with it", all);
            File.Delete(saved);
        }
    }

    [Fact]
    public async Task Hidden_details_take_pinned_files_and_every_script_with_them()
    {
        var dir = Fixtures.Instance.NewOutputDir("leak-hidden");
        var path = new RawPdf().Object(1, "<</Type/Catalog/Pages 2 0 R/AcroForm<</Fields[8 0 R]/DA(/F1 0 Tf 0 g)>>>>").Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>")
            .Object(3, Page(4, "/Resources<</Font<</F1 5 0 R/AF 5 0 R/AA 5 0 R>>>>", "/Annots[7 0 R 8 0 R 9 0 R]/AF[10 0 R]")).Stream(4, "", "BT /F1 20 Tf 50 300 Td (Hello public) Tj /AF 20 Tf ( words) Tj ET").Object(5, RawPdf.Helvetica)
            .Object(7, "<</Type/Annot/Subtype/FileAttachment/Rect[300 300 320 320]/FS 10 0 R>>")
            .Object(8, "<</Type/Annot/Subtype/Widget/FT/Tx/T(name)/V(Bob)/Rect[250 100 350 120]/F 4/AA<</K<</S/JavaScript/JS(scriptone)>>>>>>")
            .Object(9, "<</Type/Annot/Subtype/Link/Rect[300 200 320 220]/A<</S/URI/URI(https://example.com)/Next[<</S/JavaScript/JS(scripttwo)>>]>>>>")
            .Object(10, "<</Type/Filespec/F(a.txt)/EF<</F 11 0 R>>>>").Stream(11, "/Type/EmbeddedFile", "attached words").Save(dir, "in.pdf");
        var (saved, _) = await Redact(path);
        var all = PdfEditTests.Everything(saved);
        foreach (var gone in new[] { "attached words", "scriptone", "scripttwo" })
            Assert.DoesNotContain(gone, all);
        Assert.Contains("example.com", all);
        Assert.Contains("Bob", all);
        using var pdf = PdfDocument.Open(saved);
        Assert.Contains("Hello public words", pdf.GetPage(1).Text);
    }
}
