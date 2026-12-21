using Petal.Core.Text;
using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Pdf;

namespace Petal.Engines.Documents.Tests;

/// <summary>
/// Lines that mix right-to-left words with Latin words and numbers read in the order a reader reads them. The words are given
/// as the page shows them, from the left, the way a PDF holds them.
/// </summary>
public sealed class PdfMixedLineTests
{
    /// <summary>A line of words from the left; "|" joins two words with no space between them.</summary>
    private static PdfPageContent Shown(params string[] fromLeft)
    {
        var page = new PdfPageContent { Index = 0, Width = 600, Height = 800 };
        double left = 40;
        foreach (var item in fromLeft)
        {
            var parts = item.Split('|');
            for (int i = 0; i < parts.Length; i++)
            {
                double width = parts[i].Length * 5.5;
                page.Words.Add(new PdfWord(parts[i], left, left + width, 100, 110, 10, false, false, null));
                left += width;
            }
            left += 3;
        }
        return page;
    }

    private static string Read(PdfPageContent page) => PdfLayout.BuildRows(page).Single().Segments.Single().Text;

    [Theory]
    // Arabic with a program's name and a year.
    [InlineData("افتح برنامج Microsoft Word عام 2019 الآن", "الآن", "2019", "عام", "Microsoft", "Word", "برنامج", "افتح")]
    // A phone number the writer kept left to right.
    [InlineData("اتصل على الرقم التالي +90 532 123", "+90", "532", "123", "التالي", "الرقم", "على", "اتصل")]
    // The same number as the bidirectional algorithm lays it out when nobody kept it together.
    [InlineData("اتصل على الرقم التالي +90 532 123", "123", "532", "90+", "التالي", "الرقم", "على", "اتصل")]
    // A range, laid out from the right.
    [InlineData("من 10 - 20 صفحة", "صفحة", "20", "-", "10", "من")]
    // A full stop after a Latin word at the end of an Arabic sentence shows on the left.
    [InlineData("أنا أستخدم برنامج Microsoft Word.", ".Microsoft", "Word", "برنامج", "أستخدم", "أنا")]
    // A percentage.
    [InlineData("زاد بنسبة 25% هذا العام", "العام", "هذا", "%25", "بنسبة", "زاد")]
    // Persian: a mobile number in Persian digits, kept left to right, and laid out from the right.
    [InlineData("شماره من ۰۹۱۲ ۳۴۵ ۶۷۸۹ است", "است", "۰۹۱۲", "۳۴۵", "۶۷۸۹", "من", "شماره")]
    [InlineData("شماره من ۰۹۱۲ ۳۴۵ ۶۷۸۹ است", "است", "۶۷۸۹", "۳۴۵", "۰۹۱۲", "من", "شماره")]
    // Persian with a Latin phrase.
    [InlineData("فایل را در Google Drive ذخیره کنید", "کنید", "ذخیره", "Google", "Drive", "در", "را", "فایل")]
    // Urdu with a number and a Latin name.
    [InlineData("میرا نمبر 0300 1234567 ہے اور ای میل Gmail پر", "پر", "Gmail", "میل", "ای", "اور", "ہے", "0300", "1234567", "نمبر", "میرا")]
    // Plain Arabic and plain English read as they always did.
    [InlineData("هذا نص عربي بسيط", "بسيط", "عربي", "نص", "هذا")]
    [InlineData("A plain English line of words", "A", "plain", "English", "line", "of", "words")]
    // An Arabic phrase inside an English line.
    [InlineData("The word كتاب جديد means new book", "The", "word", "جديد", "كتاب", "means", "new", "book")]
    // A list's number at the start of an Arabic line with a Latin word in it.
    [InlineData("1. استخدم Word", "Word", "استخدم", ".1")]
    public void A_mixed_line_reads_in_order(string expected, params string[] fromLeft) =>
        Assert.Equal(expected, Read(Shown(fromLeft)));


    [Fact]
    public void A_phone_number_in_an_arabic_line_is_found_to_be_private()
    {
        var text = Read(Shown("+90", "532", "123", "45", "67", "التالي", "الرقم"));
        Assert.Equal("الرقم التالي +90 532 123 45 67", text);
        var found = PrivateInfo.Find(text);
        Assert.Contains(found, f => f.Kind == PrivateKind.Phone && text.Substring(f.Start, f.Length).StartsWith("+90 532 123 45 67", StringComparison.Ordinal));
    }

    [Fact]
    public void A_phone_number_laid_out_from_the_right_is_found_to_be_private()
    {
        // As the bidirectional algorithm shows "+90 532 123 45 67" in Arabic text when nothing keeps it together.
        var text = Read(Shown("67", "45", "123", "532", "90+", "التالي", "الرقم"));
        Assert.Equal("الرقم التالي +90 532 123 45 67", text);
        Assert.Contains(PrivateInfo.Find(text), f => f.Kind == PrivateKind.Phone);
    }

    [Fact]
    public void A_numbered_arabic_line_with_a_latin_word_is_a_list_item()
    {
        var page = Shown("Word", "استخدم", ".1");
        var doc = PdfLayout.Analyze([page], new DocMetadata(), new PdfLayoutOptions());
        var list = Assert.IsType<ListBlock>(Assert.Single(doc.Blocks));
        Assert.Equal("استخدم Word", list.Items.Single().Blocks.PlainText().Trim());
    }
}
