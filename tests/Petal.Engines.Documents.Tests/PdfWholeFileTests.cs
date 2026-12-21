using System.Text.RegularExpressions;
using PdfSharp.Pdf.IO;
using Petal.Engines.Documents.Pdf;
using UglyToad.PdfPig;

namespace Petal.Engines.Documents.Tests;

/// <summary>
/// Taking a PDF apart, putting PDFs together and taking off a password: no page comes along that wasn't asked for, and what belongs to
/// the whole file (its form, its layers, its links) is still there and still works.
/// </summary>
public sealed partial class PdfWholeFileTests
{
    [GeneratedRegex(@"/Type\s*/Page\b")]
    private static partial Regex PageObject();

    private static int PagesHeld(string path) => PageObject().Matches(PdfEditTests.Everything(path)).Count;

    /// <summary>
    /// Three pages with a field on each of the first two, two more fields under one name, two buttons of one choice, links by page, by name
    /// and by a named action, a layer switched off, an attachment, and one list of resources for all.
    /// </summary>
    private static string MakeForm(string dir, string name = "form.pdf")
    {
        static string Page(int contents, string annots) => $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents {contents} 0 R/Annots[{annots}]/Resources 20 0 R>>";
        static string Text(string words) => $"BT /F1 20 Tf 50 300 Td ({words}) Tj ET ";
        return new RawPdf()
            .Object(1, "<</Type/Catalog/Pages 2 0 R/AcroForm 21 0 R/OCProperties<</OCGs[13 0 R 22 0 R]/D<</OFF[13 0 R]/Order[13 0 R 22 0 R]>>>>"
                + "/Names<</Dests<</Names[(ch2) [8 0 R/XYZ 10 20 null]]>>/EmbeddedFiles<</Names[(a.txt) 14 0 R]>>>>>>")
            .Object(2, "<</Type/Pages/Kids[3 0 R 8 0 R 16 0 R]/Count 3>>")
            .Object(3, Page(4, "9 0 R 10 0 R 11 0 R 12 0 R 24 0 R 25 0 R"))
            .Stream(4, "", Text("Page one") + "/OC /OC0 BDC BT /F1 20 Tf 50 200 Td (HIDDENLAYER) Tj ET EMC q 40 0 0 40 300 300 cm /Im1 Do Q")
            .Object(5, RawPdf.Helvetica).Picture(6, "FIRSTPICTURE").Stream(7, "", Text("Page two") + "q 40 0 0 40 300 300 cm /Im2 Do Q")
            .Object(8, Page(7, "18 0 R 19 0 R"))
            .Object(9, "<</Type/Annot/Subtype/Widget/FT/Tx/T(name)/V(Bob)/Rect[50 100 200 120]/P 3 0 R/F 4>>")
            .Object(10, "<</Type/Annot/Subtype/Link/Rect[50 60 100 80]/Dest[8 0 R/Fit]/P 3 0 R>>")
            .Object(11, "<</Type/Annot/Subtype/Link/Rect[150 60 200 80]/A<</S/GoTo/D(ch2)>>/P 3 0 R>>")
            .Object(12, "<</Type/Annot/Subtype/Link/Rect[250 60 300 80]/A<</S/URI/URI(https://example.com)>>/P 3 0 R>>")
            .Object(13, "<</Type/OCG/Name(Layer)>>").Object(22, "<</Type/OCG/Name(Shown)>>")
            .Object(14, "<</Type/Filespec/F(a.txt)/EF<</F 15 0 R>>>>").Stream(15, "/Type/EmbeddedFile", "attached words")
            .Object(16, Page(17, "")).Stream(17, "", Text("Page three"))
            .Object(18, "<</Type/Annot/Subtype/Widget/Parent 23 0 R/T(city)/V(Izmir)/Rect[50 100 200 120]/P 8 0 R/F 4>>")
            .Object(19, "<</Type/Annot/Subtype/Link/Rect[50 60 100 80]/Dest[3 0 R/Fit]/P 8 0 R>>")
            .Object(20, "<</Font<</F1 5 0 R>>/Properties<</OC0 13 0 R>>/XObject<</Im1 6 0 R/Im2 27 0 R>>>>")
            .Object(21, "<</Fields[9 0 R 23 0 R 26 0 R]/DR<</Font<</Helv 5 0 R>>>>/DA(/Helv 0 Tf 0 g)>>")
            .Object(23, "<</T(address)/FT/Tx/Kids[18 0 R]>>")
            .Object(24, "<</Type/Annot/Subtype/Widget/Parent 26 0 R/Rect[50 20 60 30]/AS/a/AP<</N<</a 28 0 R/Off 28 0 R>>>>/P 3 0 R/F 4>>")
            .Object(25, "<</Type/Annot/Subtype/Widget/Parent 26 0 R/Rect[80 20 90 30]/AS/Off/AP<</N<</b 28 0 R/Off 28 0 R>>>>/P 3 0 R/F 4>>")
            .Object(26, "<</T(choice)/FT/Btn/Ff 32768/V/a/Kids[24 0 R 25 0 R]>>").Picture(27, "SECONDPICTURE")
            .Stream(28, "/Type/XObject/Subtype/Form/BBox[0 0 10 10]", "0 0 10 10 re S")
            .Save(dir, name);
    }

    private static Dictionary<string, string> Fields(string path)
    {
        using var session = PdfEditSession.Open(path);
        return session.Fields.ToDictionary(f => f.Name, f => f.Value + (f.Widgets.Count > 1 ? $" x{f.Widgets.Count}" : ""));
    }

    private static List<int> LinkedPages(string path, int page)
    {
        using var document = PdfReader.Open(path, PdfDocumentOpenMode.Import);
        var pages = Enumerable.Range(0, document.PageCount).Select(i => (PdfSharp.Pdf.PdfDictionary)document.Pages[i]).ToList();
        return PdfWalk.Annotations(document.Pages[page]).Where(a => a.Elements.ContainsKey("/Dest"))
            .Select(a => pages.IndexOf(PdfWalk.Dictionary(a.Elements.GetArray("/Dest")!.Elements[0])!)).ToList();
    }

    /// <summary>Whether the words on the layer that is switched off are drawn.</summary>
    private static bool LayerShows(string path, int page = 0)
    {
        var picture = PdfInfo.RenderPage(path, page, 400);
        for (int y = 183; y < 202; y++)
            for (int x = 50; x < 200; x++)
                if (picture.Pixels[y * picture.Stride + x * 4] < 128)
                    return true;
        return false;
    }

    [Fact]
    public async Task Each_page_split_off_holds_that_page_and_nothing_of_the_others()
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-split");
        var path = MakeForm(dir);
        Assert.False(LayerShows(path));
        var files = await PdfPageTools.SplitAsync(path, Path.Combine(dir, "pages"));
        Assert.Equal(3, files.Count);
        foreach (var file in files)
        {
            Assert.Equal(1, PagesHeld(file));
            PdfStructureTests.AssertReferencesResolve(file);
        }
        var (one, two, three) = (PdfEditTests.Everything(files[0]), PdfEditTests.Everything(files[1]), PdfEditTests.Everything(files[2]));
        Assert.All(new[] { "Page two", "Izmir", "SECONDPICTURE", "attached words", "Petal" }, gone => Assert.DoesNotContain(gone, one));
        Assert.All(new[] { "Page one", "Bob", "FIRSTPICTURE", "attached words", "HIDDENLAYER" }, gone => Assert.DoesNotContain(gone, two));
        Assert.All(new[] { "Page one", "Page two", "Bob", "PICTURE" }, gone => Assert.DoesNotContain(gone, three));
        Assert.Contains("FIRSTPICTURE", one);
        Assert.Contains("SECONDPICTURE", two);
        Assert.Contains("example.com", one);
        // Links to pages that aren't there are gone, layers stay as they were, and each page's part of the form works.
        Assert.Empty(LinkedPages(files[0], 0));
        Assert.False(LayerShows(files[0]));
        Assert.Equal(new Dictionary<string, string> { ["name"] = "Bob", ["choice"] = "a x2" }, Fields(files[0]));
        Assert.Equal(new Dictionary<string, string> { ["address.city"] = "Izmir" }, Fields(files[1]));
        Assert.Empty(Fields(files[2]));
    }

    [Fact]
    public async Task Organizing_keeps_the_form_the_layers_the_links_and_the_attachment_and_drops_a_deleted_page_for_good()
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-organize");
        var path = MakeForm(dir);
        var turned = Path.Combine(dir, "turned.pdf");
        await PdfPageTools.OrganizeAsync(path, turned, [new(2), new(1), new(0)]);
        PdfStructureTests.AssertReferencesResolve(turned);
        Assert.Equal(3, PagesHeld(turned));
        Assert.Equal([1, 1], LinkedPages(turned, 2));
        Assert.Equal([2], LinkedPages(turned, 1));
        Assert.False(LayerShows(turned, 2));
        Assert.Contains("attached words", PdfEditTests.Everything(turned));
        Assert.Equal(new Dictionary<string, string> { ["address.city"] = "Izmir", ["name"] = "Bob", ["choice"] = "a x2" }, Fields(turned));

        var less = Path.Combine(dir, "less.pdf");
        await PdfPageTools.OrganizeAsync(path, less, [new(0), new(2)]);
        var all = PdfEditTests.Everything(less);
        Assert.Equal(2, PagesHeld(less));
        Assert.All(new[] { "Page two", "Izmir", "SECONDPICTURE" }, gone => Assert.DoesNotContain(gone, all));
        Assert.Contains("Page three", all);
        Assert.Empty(LinkedPages(less, 0));
    }

    [Fact]
    public async Task A_page_kept_twice_has_annotations_of_its_own_and_one_field_in_two_places()
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-twice");
        var path = MakeForm(dir);
        var output = Path.Combine(dir, "twice.pdf");
        await PdfPageTools.OrganizeAsync(path, output, [new(0), new(0), new(1)]);
        Assert.Equal("Bob x2", Fields(output)["name"]);
        Assert.Equal("a x4", Fields(output)["choice"]);
        using var document = PdfReader.Open(output, PdfDocumentOpenMode.Import);
        Assert.Empty(PdfWalk.Annotations(document.Pages[0]).Intersect(PdfWalk.Annotations(document.Pages[1]), ReferenceEqualityComparer.Instance));

        // Two copies of a wide page beside a narrow one: both are scaled, each once.
        var wide = new RawPdf().Object(1, "<</Type/Catalog/Pages 2 0 R>>").Object(2, "<</Type/Pages/Kids[3 0 R 5 0 R]/Count 2>>")
            .Object(3, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 800 400]/Contents 4 0 R/Annots[6 0 R]/Resources<<>>>>").Stream(4, "", "0 0 1 rg 400 200 80 40 re f")
            .Object(5, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents 4 0 R/Resources<<>>>>")
            .Object(6, "<</Type/Annot/Subtype/Link/Rect[400 200 480 240]/A<</S/URI/URI(https://example.com)>>>>").Save(dir, "wide.pdf");
        var even = Path.Combine(dir, "even.pdf");
        await PdfPageTools.OrganizeAsync(wide, even, [new(0), new(0), new(1)], new PdfOrganizeOptions(UniformWidth: true));
        using var scaled = PdfReader.Open(even, PdfDocumentOpenMode.Import);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal((200.0, 100.0, 240.0, 120.0), PdfWalk.Rectangle(Assert.Single(PdfWalk.Annotations(scaled.Pages[i])).Elements["/Rect"]));
            var picture = PdfInfo.RenderPage(even, i, 400);
            Assert.Equal(200, picture.Height);
            Assert.True(picture.Pixels[90 * picture.Stride + 220 * 4 + 2] < 10, "the drawing isn't where its link is");
        }
    }

    [Fact]
    public async Task Merged_files_keep_their_forms_apart_their_links_and_their_hidden_layers()
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-merge");
        var a = MakeForm(dir, "a.pdf");
        var b = MakeForm(dir, "b.pdf");
        var output = Path.Combine(dir, "both.pdf");
        Assert.Equal(6, await PdfPageTools.MergeAsync([a, b], output));
        PdfStructureTests.AssertReferencesResolve(output);
        Assert.Equal(6, PagesHeld(output));
        Assert.False(LayerShows(output, 0));
        Assert.False(LayerShows(output, 3));
        Assert.Equal([1, 1], LinkedPages(output, 0));
        Assert.Equal([4, 4], LinkedPages(output, 3));
        Assert.Equal(["address 2.city", "address.city", "choice", "choice 2", "name", "name 2"], Fields(output).Keys.Order(StringComparer.Ordinal));

        // And the fields can be filled, each on its own.
        using var session = PdfEditSession.Open(output);
        var filled = Path.Combine(dir, "filled.pdf");
        await session.SaveAsync(new PdfEditRequest { Fields = new Dictionary<string, string> { ["name 2"] = "Alice", ["address.city"] = "Rome" } }, filled);
        var values = Fields(filled);
        Assert.Equal(("Bob", "Alice", "Rome", "Izmir"), (values["name"], values["name 2"], values["address.city"], values["address 2.city"]));
    }

    [Fact]
    public async Task A_page_lying_on_its_side_backwards_is_merged_as_wide()
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-turned");
        var path = new RawPdf().Object(1, "<</Type/Catalog/Pages 2 0 R>>").Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>")
            .Object(3, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 600]/Rotate -90/Contents 4 0 R/Resources<<>>>>").Stream(4, "", "0 0 300 600 re f").Save(dir, "in.pdf");
        var output = Path.Combine(dir, "out.pdf");
        await PdfPageTools.MergeAsync([path], output, new PdfMergeOptions(PageSize: PdfMergePageSize.A4));
        using var pdf = PdfDocument.Open(output);
        Assert.True(pdf.GetPage(1).Width > pdf.GetPage(1).Height, "a wide page became a tall one");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Taking_off_the_password_leaves_the_rest_of_the_document_as_it_was(bool asOwner)
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-unlock");
        var path = MakeForm(dir);
        var locked = Path.Combine(dir, "locked.pdf");
        using (var document = PdfReader.Open(path, PdfDocumentOpenMode.Modify))
        {
            document.SecurityHandler.SetEncryptionToV5(true);
            document.SecuritySettings.UserPassword = "open sesame";
            document.SecuritySettings.OwnerPassword = "the boss";
            document.SecuritySettings.PermitModifyDocument = false;
            document.Save(locked);
        }
        var output = Path.Combine(dir, "unlocked.pdf");
        await PdfSecurityTools.UnlockAsync(locked, output, asOwner ? "the boss" : "open sesame");
        Assert.False(PdfSecurityTools.NeedsPassword(output));
        PdfStructureTests.AssertReferencesResolve(output);
        Assert.Equal(Fields(path), Fields(output));
        Assert.False(LayerShows(output));
        Assert.Contains("attached words", PdfEditTests.Everything(output));
        Assert.Equal([1], LinkedPages(output, 0));
        using var saved = PdfReader.Open(output, PdfDocumentOpenMode.Modify);
        Assert.True(saved.Internals.Catalog.Elements.GetDictionary("/Names")!.Elements.ContainsKey("/Dests"));
    }

    [Fact]
    public void A_field_that_is_its_own_parent_doesnt_hang_the_editor()
    {
        var dir = Fixtures.Instance.NewOutputDir("whole-loop");
        var path = new RawPdf().Object(1, "<</Type/Catalog/Pages 2 0 R/AcroForm<</Fields[5 0 R]>>>>").Object(2, "<</Type/Pages/Kids[3 0 R]/Count 1>>")
            .Object(3, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 400 400]/Contents 4 0 R/Annots[5 0 R]/Resources<<>>>>").Stream(4, "", "")
            .Object(5, "<</Type/Annot/Subtype/Widget/FT/Tx/T(name)/Parent 5 0 R/Rect[50 100 200 120]>>").Save(dir, "in.pdf");
        var opened = Task.Run(() =>
        {
            using var session = PdfEditSession.Open(path);
            return session.Fields.Count;
        });
        Assert.True(opened.Wait(TimeSpan.FromSeconds(20)), "still opening");
        Assert.Equal(1, opened.Result);
    }

    [Fact]
    public void Editing_says_when_the_password_typed_is_the_owners()
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("owner-password"), "locked.pdf");
        using (var document = new PdfSharp.Pdf.PdfDocument())
        {
            using (var gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(document.AddPage()))
                gfx.DrawString("Hello", new PdfSharp.Drawing.XFont("Arial", 12), PdfSharp.Drawing.XBrushes.Black, 50, 50);
            document.SecuritySettings.UserPassword = "client";
            document.SecuritySettings.OwnerPassword = "boss";
            document.Save(path);
        }
        using (var byOwner = PdfEditSession.Open(path, "boss"))
            Assert.True(byOwner.OpenedByOwnerPassword);
        using (var byReader = PdfEditSession.Open(path, "client"))
            Assert.False(byReader.OpenedByOwnerPassword);
    }

    [Fact]
    public void A_damaged_file_doesnt_stop_the_password_window_from_asking()
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("damaged-password"), "damaged.pdf");
        File.WriteAllText(path, "%PDF-1.7\nthis is not a PDF at all");
        Assert.False(PdfSecurityTools.NeedsPassword(path));
    }
}
