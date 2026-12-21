using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Pdf;

namespace Petal.Engines.Documents.Tests;

/// <summary>Words laid out by hand, read back as a document: lines that look like a list's start, page numbers, words off the page.</summary>
public sealed class PdfLayoutLinesTests
{
    private static void Line(PdfPageContent page, double x, double y, string text)
    {
        var left = x;
        foreach (var word in text.Split(' '))
        {
            var width = word.Length * 5.5;
            page.Words.Add(new PdfWord(word, left, left + width, y, y + 10, 10, false, false, null));
            left += width + 3;
        }
    }

    private static string Read(params PdfPageContent[] pages) =>
        PdfLayout.Analyze([.. pages], new DocMetadata(), new PdfLayoutOptions()).PlainText();

    [Fact]
    public void An_initial_or_a_word_ending_a_sentence_at_a_line_start_is_not_a_list()
    {
        var page = new PdfPageContent { Index = 0, Width = 600, Height = 800 };
        Line(page, 50, 100, "The report was written by the committee and reviewed later by");
        Line(page, 50, 112, "J. Smith said the findings were sound and should be published soon");
        Line(page, 50, 124, "after the meeting. Pour the flour into the bowl and stir the");
        Line(page, 50, 136, "mix. Then leave it to rest for an hour before baking it slowly.");
        var text = Read(page);
        Assert.Contains("J. Smith said", text);
        Assert.Contains("stir the mix. Then leave", text);
    }

    [Fact]
    public void A_list_by_letters_after_a_paragraph_stays_a_list()
    {
        var page = new PdfPageContent { Index = 0, Width = 600, Height = 800 };
        Line(page, 50, 100, "Bring these things with you:");
        Line(page, 50, 116, "a. A warm coat");
        Line(page, 50, 132, "b. Strong boots");
        Line(page, 50, 148, "c. Something to eat");
        var doc = PdfLayout.Analyze([page], new DocMetadata(), new PdfLayoutOptions());
        var list = Assert.Single(doc.Blocks.OfType<ListBlock>());
        Assert.Equal(3, list.Items.Count);
    }

    [Fact]
    public void Numbers_in_a_table_at_the_top_of_a_page_are_not_page_numbers()
    {
        PdfPageContent Page(int index, string fruit)
        {
            var page = new PdfPageContent { Index = index, Width = 600, Height = 800 };
            for (int r = 0; r < 4; r++)
            {
                Line(page, 50, 40 + r * 14, $"{fruit}{r}");
                Line(page, 250, 40 + r * 14, $"{r + 3}");
                Line(page, 400, 40 + r * 14, $"{r + 1}2.50");
            }
            Line(page, 50, 400, "Some running text in the middle of the page to read.");
            return page;
        }
        var text = Read(Page(0, "Apples"), Page(1, "Pears"));
        Assert.Contains("3", text.Split(['\n', '\t', ' ', '|'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Words_off_the_left_of_the_page_dont_stop_the_conversion()
    {
        var page = new PdfPageContent { Index = 0, Width = 600, Height = 800 };
        for (int i = 0; i < 8; i++)
            Line(page, 50, 100 + i * 12, $"a line of words number {i} here");
        Line(page, -80, 300, "proof slug words");
        var text = Read(page);
        Assert.Contains("a line of words number 7 here", text);
    }
}
