using System.Text;
using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Pdf;

namespace Petal.Engines.Documents.Tests;

/// <summary>
/// Arabic read back from PDFs as the programs people use write them: Word (its ToUnicode, and without it), Edge (Chromium's
/// Skia, which gives mirrored brackets, shares glyphs between Arabic and Persian letters, and maps "الله" to nothing) and
/// MuPDF (whose map leaves out the forms shaping chose). The files are in Samples/ArabicPdf; each paragraph must come back
/// exactly, diacritics, numbers and all.
/// </summary>
public sealed class ArabicPdfTextTests
{
    private static readonly string[] Report =
    [
        "تقرير الربع الثالث لعام 2026",
        "ارتفعت مبيعات المتجر الإلكتروني بنسبة 12٪ مقارنة بالربع الثاني، وجاء معظم الزبائن الجدد من النشرة البريدية.",
        "بلغت تكلفة الإعلانات المدفوعة 4,500 دولار (أي أكثر مما أعادته)، لذلك سننقل نصف الميزانية إلى الفيديوهات.",
        "للتواصل: sales@example.com أو الهاتف +90 532 123 45 67 قبل نهاية الشهر.",
        "قال المدير: «النتائج جيدة، لكن علينا أن نحافظ على جودة الخدمة»؛ ثم عرض الخطة على الفريق.",
        "اجتمع الفريق يوم الأحد 15/11/2026 في مكتب إسطنبول، وناقش ثلاثة أمور: الأسعار، والشحن، وخدمة العملاء.",
        "يُستخدم نظام Microsoft Excel لحساب الأرقام، ويُراجع التقرير كل أسبوعين.",
        "وَمَا تَوْفِيقِي إِلَّا بِاللَّهِ، عَلَيْهِ تَوَكَّلْتُ.",
        "لا إله إلا الله، والسلام عليكم ورحمة الله وبركاته.",
        "الأرقام العربية الهندية: ١٢٣٤٥٦٧٨٩٠ والأرقام الغربية: 1234567890.",
    ];

    private static readonly string[] Numbers =
    [
        "اجتمعنا يوم 15/11/2026 في المكتب",
        "الموعد الساعة 10:30 صباحا",
        "يستغرق من 5-10 أيام",
        "النسبة 12.5 بالمئة",
        "التسليم 2026-11-15 نهائي",
        "أخذنا 3/4 من الكمية",
        "الهاتف 0532-123-4567 للطوارئ",
        "السعر 1,250.75 دولار",
        "الفترة 2020–2025 كانت جيدة",
        "انظر القسم 3.2.1 من الدليل",
        "صدر في 15/11/2026م رسميا",
        "كتب في ١٥/١١/٢٠٢٦ بالأرقام الهندية",
        "الرقم 15 / 11 مع مسافات",
        "الكلمة (2026) بين قوسين",
    ];

    private static async Task<List<string>> ReadAsync(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Samples", "ArabicPdf", name);
        var (pages, metadata) = await PdfContent.ExtractAsync(path, new PdfContentOptions { Ocr = false, Pictures = false }, null, default);
        var doc = PdfLayout.Analyze(pages, metadata, new PdfLayoutOptions());
        return doc.PlainText().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
    }

    [Theory]
    [InlineData("word.pdf")]
    [InlineData("word-nounicode.pdf")]
    [InlineData("edge.pdf")]
    [InlineData("edge-nounicode.pdf")]
    [InlineData("mupdf.pdf")]
    public async Task Every_paragraph_of_an_arabic_report_comes_back_exactly(string file)
    {
        var read = await ReadAsync(file);
        Assert.Equal(Report, read);
    }

    [Theory]
    [InlineData("numbers-word.pdf")]
    [InlineData("numbers-edge.pdf")]
    public async Task Dates_ranges_times_and_phone_numbers_in_arabic_read_as_written(string file)
    {
        var read = await ReadAsync(file);
        Assert.Equal(Numbers, read);
    }

    [Theory]
    // The bidirectional algorithm after an Arabic letter: only , . : (and / since Unicode 6.3) join numbers.
    [InlineData("10-5", false, "5-10")]
    [InlineData("4567-123-0532", false, "0532-123-4567")]
    [InlineData("2025–2020", false, "2020–2025")]
    [InlineData("15-11-2026", false, "2026-11-15")]
    [InlineData("15/11/2026", false, "15/11/2026")]
    [InlineData("12.5", false, "12.5")]
    [InlineData("1,250.75", false, "1,250.75")]
    [InlineData("3.2.1", false, "3.2.1")]
    [InlineData("10:30", false, "10:30")]
    // Word lays out a slash as the algorithm did before Unicode 6.3: as a hyphen.
    [InlineData("2026/11/15", true, "15/11/2026")]
    [InlineData("4/3", true, "3/4")]
    // Signs at the edges.
    [InlineData(".5", false, "5.")]
    [InlineData("90+", false, "+90")]
    [InlineData("%25", false, "25%")]
    [InlineData("5-", false, "-5")]
    // A sign shown before the number was written from the left (Word, a scan): it stays.
    [InlineData("+90", false, "+90")]
    public void Numbers_laid_out_in_arabic_text_read_back(string shown, bool slashSeparates, string read)
    {
        Assert.Equal(read, PdfReadingOrder.Numbers(shown, slashSeparates));
    }

    [Theory]
    [InlineData("uni0644.init", "ل")]
    [InlineData("uni0644_uni0627", "لا")]
    [InlineData("uni06440627.fina", "لا")]
    [InlineData("uniFEFB", "لا")]
    [InlineData("u1F600", "😀")]
    [InlineData("lam_alef", null)]
    [InlineData(".notdef", null)]
    [InlineData("_1008", null)]
    [InlineData("glyph03778", null)]
    public void A_glyph_name_tells_its_letters_when_it_follows_the_glyph_list(string name, string? text)
    {
        Assert.Equal(text, PdfGlyphText.FromName(name));
    }

    [Fact]
    public void A_tounicode_map_is_read_in_all_its_forms()
    {
        var cmap = Encoding.Latin1.GetBytes("""
            /CIDInit /ProcSet findresource begin
            12 dict begin begincmap
            1 begincodespacerange <0000> <FFFF> endcodespacerange
            2 beginbfchar
            <0003> <0020>
            <0010> <0644 0627>
            endbfchar
            2 beginbfrange
            <0020> <0022> <0628>
            <0030> <0031> [<062A> <062B>]
            endbfrange
            endcmap
            """);
        var map = PdfGlyphText.ToUnicode(cmap);
        Assert.Equal(" ", map[3]);
        Assert.Equal("لا", map[0x10]);
        Assert.Equal("ب", map[0x20]);
        Assert.Equal("ة", map[0x21]);
        Assert.Equal("ت", map[0x22]);
        Assert.Equal("ت", map[0x30]);
        Assert.Equal("ث", map[0x31]);
    }

    [Fact]
    public void A_map_is_mended_only_where_the_rest_agrees_with_the_font()
    {
        // The font draws glyph n as the n-th Arabic letter; the map agrees but for glyph 5, given as "Ǆ" (MuPDF's lam).
        var glyphs = Enumerable.Range(1, 20).ToDictionary(g => g, g => ((char)(0x0627 + g)).ToString());
        var drawable = glyphs.Values.Select(t => (int)t[0]).ToHashSet();
        var map = glyphs.ToDictionary(p => p.Key, p => p.Value);
        map[5] = "Ǆ";
        var mend = PdfGlyphText.Mend(map, glyphs, g => g, drawable, 21);
        Assert.NotNull(mend);
        Assert.Equal(glyphs[5], mend!["Ǆ"]);

        // A map whose codes aren't the font's glyph numbers at all is left alone.
        var shifted = glyphs.ToDictionary(p => p.Key, p => glyphs[p.Key % 20 + 1]);
        shifted[5] = "Ǆ";
        Assert.Null(PdfGlyphText.Mend(shifted, glyphs, g => g, drawable, 21));
    }

    [Fact]
    public void A_glyph_arabic_shares_with_persian_reads_as_arabic_and_the_line_decides()
    {
        // Arial draws ي's middle form and ی's alike; what the font says first is the Arabic letter.
        var arial = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
        var glyphs = PdfGlyphText.Glyphs(File.ReadAllBytes(arial));
        Assert.NotNull(glyphs);
        var yeh = PdfGlyphText.CharacterMap(File.ReadAllBytes(arial)).First(p => p.Code == 0xFEF4).Glyph;
        Assert.Equal("\u064A", glyphs![yeh]);

        Assert.Equal("فی", PdfArabicLetters.Own("في", PdfArabicLetters.Script.Persian));
        Assert.Equal("کتاب ۱۴۰۵", PdfArabicLetters.Own("كتاب ١٤٠٥", PdfArabicLetters.Script.Persian));
        Assert.Equal("تقرير إلى الهاتف", PdfArabicLetters.Own("تقریر إلی الھاتف", PdfArabicLetters.Script.Arabic));
        // Urdu keeps its ھ.
        Assert.Equal("چھوٹا", PdfArabicLetters.Own("چھوٹا", PdfArabicLetters.Script.Urdu));
        Assert.Equal(PdfArabicLetters.Script.Urdu, PdfArabicLetters.ScriptOf("یہ اردو کا جملہ ہے"));
        Assert.Equal(PdfArabicLetters.Script.Persian, PdfArabicLetters.ScriptOf("این یک گزارش است"));
        Assert.Equal(PdfArabicLetters.Script.Arabic, PdfArabicLetters.ScriptOf("مكتبة المدينة"));
        // ي and ك alone don't tell, as a font with no map gives them for ی and ک too.
        Assert.Equal(PdfArabicLetters.Script.Unknown, PdfArabicLetters.ScriptOf("كودكان براي خواندن"));
    }

    [Theory]
    [InlineData(new[] { "»النتائج", "الخدمة«؛", ")أي", "أعادته(،" }, true)]
    [InlineData(new[] { "«النتائج", "الخدمة»؛", "(أي", "أعادته)،" }, false)]
    [InlineData(new[] { "كلمة", "أخرى" }, false)]
    public void Brackets_drawn_mirrored_are_found_by_the_words_they_open_and_close(string[] words, bool mirrored)
    {
        Assert.Equal(mirrored, PdfArabicLetters.Mirrored(words));
    }

    [Fact]
    public void Marks_drawn_over_a_ligature_go_onto_its_letters()
    {
        // Lam-alef: a mark is the lam's, but tanween fath is the alef's.
        Assert.Equal(C("\u0644\u064E\u0651\u0627"), PdfArabicLetters.Placed("\u0644\u0627", [("\u064E\u0651", 15)], 10, 20));
        Assert.Equal(C("\u0644\u0627\u064B"), PdfArabicLetters.Placed("\u0644\u0627", [("\u064B", 12)], 10, 20));
        // "لله" in three equal shares from the right: shadda and fatha over the second lam, kasra under the ha.
        Assert.Equal(C("\u0644\u0644\u0651\u064E\u0647\u0650"), PdfArabicLetters.Placed("\u0644\u0644\u0647", [("\u0651\u064E", 25), ("\u0650", 12)], 10, 40));
    }

    private static string C(string text) => text.Normalize(NormalizationForm.FormC);

    [Fact]
    public void Arial_installed_says_which_letters_its_ligatures_join()
    {
        var arial = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
        var ligatures = PdfInstalledFonts.Gsub(File.ReadAllBytes(arial));
        Assert.NotEmpty(ligatures);
        // The lam-alef ligature is among them, made of lam and alef forms.
        var glyphs = PdfGlyphText.Glyphs(File.ReadAllBytes(arial))!;
        Assert.Contains(ligatures, l => l.Value.Any(way => way.Length == 2 && glyphs.GetValueOrDefault(way[0]) == "ل" && glyphs.GetValueOrDefault(way[1]) == "ا"));
    }
}
