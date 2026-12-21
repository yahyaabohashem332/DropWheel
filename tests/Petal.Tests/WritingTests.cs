using Petal.Recipes;

namespace Petal.Tests;

/// <summary>What the writing model is asked for when a text is longer than it can read or write at once.</summary>
[Collection("Models")]
public sealed class WritingTests : IDisposable
{
    public void Dispose() => AskPetal.TestWriter.Value = null;

    private static string Long(int paragraphs) =>
        string.Join("\r\n\r\n", Enumerable.Range(1, paragraphs).Select(i => $"Paragraph {i} says something about the number {i}. " + string.Concat(Enumerable.Repeat("It goes on for a while. ", 12)).Trim()));

    [Fact]
    public async Task Every_paragraph_of_a_long_text_is_rewritten_and_the_line_breaks_stay()
    {
        var text = Long(60);
        var asked = new List<string>();
        AskPetal.TestWriter.Value = (_, part, _) =>
        {
            asked.Add(part);
            return (part.Replace("something", "nothing"), false);
        };
        var shown = "";
        var answer = await AskPetal.RewriteAsync("Fix it.", text, so => shown = so);
        Assert.Equal(text.Replace("something", "nothing"), answer);
        Assert.True(asked.Count > 5);
        Assert.All(asked, part => Assert.True(part.Length <= 2000));
    }

    [Fact]
    public async Task A_part_whose_answer_is_cut_is_asked_for_in_halves()
    {
        var text = Long(8);
        AskPetal.TestWriter.Value = (_, part, _) => part.Length > 700 ? (part[..700], true) : (part, false);
        Assert.Equal(text, await AskPetal.RewriteAsync("Fix it.", text));
    }

    [Fact]
    public async Task An_answer_that_never_fits_is_said_and_not_passed_off_as_whole()
    {
        AskPetal.TestWriter.Value = (_, part, _) => (part[..(part.Length / 2)], true);
        var error = await Assert.ThrowsAsync<TextTooLongException>(() => AskPetal.RewriteAsync("Fix it.", "A short text that is still too much for it."));
        Assert.Contains("cut short", error.Message);
        Assert.NotEmpty(error.Written);
    }

    [Fact]
    public async Task A_long_text_is_summed_up_from_all_of_its_parts()
    {
        var text = Long(80);
        var read = "";
        string last = "";
        AskPetal.TestWriter.Value = (_, part, _) =>
        {
            read += part + "\n";
            last = part;
            return ("Notes: " + string.Join(", ", System.Text.RegularExpressions.Regex.Matches(part, @"Paragraph \d+").Select(m => m.Value).Distinct()), false);
        };
        await AskPetal.SummarizeAsync(text, points: true, arabic: false);
        for (int i = 1; i <= 80; i++)
            Assert.Matches($@"Paragraph {i}\b", read);
        Assert.Matches(@"Paragraph 1\b", last);
        Assert.Matches(@"Paragraph 80\b", last);
        Assert.True(last.Length <= AskPetal.MaxWritingText);
    }

    [Fact]
    public async Task Notes_as_long_as_the_text_still_come_to_an_end()
    {
        AskPetal.TestWriter.Value = (_, part, _) => (part, false);
        var notes = await AskPetal.CondenseAsync(Long(80), (i, n) => $"{i} of {n}", null, default);
        Assert.InRange(notes.Length, 1, AskPetal.MaxWritingText);
        Assert.Contains("Paragraph 1 ", notes);
    }

    [Fact]
    public void Parts_of_a_text_are_the_text_again()
    {
        foreach (var text in new[] { Long(20), new string('x', 5000), string.Concat(Enumerable.Repeat("😀", 2500)), "كلمة. " + string.Concat(Enumerable.Repeat("جملة طويلة بعض الشيء؟ ", 300)) })
        {
            var parts = AskPetal.Parts(text, 999);
            Assert.Equal(text, string.Concat(parts));
            Assert.All(parts, p => Assert.False(p.Length > 999 || char.IsLowSurrogate(p[0])));
        }
    }

    [Fact]
    public void A_question_about_a_long_text_from_the_screen_is_never_the_part_left_out()
    {
        var asked = AskPetal.ScreenQuestion(new string('a', 20_000), [("Old?", new string('b', 5000)), ("Newer?", "Yes.")], "What does it say?");
        Assert.True(asked.Length <= AskPetal.MaxWritingText, asked.Length.ToString());
        Assert.EndsWith("Question: What does it say?", asked);
        Assert.Contains("Newer?", asked);
    }

    [Fact]
    public void Broken_letters_are_replaced_and_whole_ones_kept()
    {
        var half = ((char)0xD83D).ToString();
        Assert.Equal("a" + (char)0xFFFD + "b", AskPetal.Sound("a" + half + "b"));
        Assert.Equal("a" + (char)0xFFFD, AskPetal.Sound("a" + (char)0xFFFE));
        Assert.Equal("سلام 😀", AskPetal.Sound("سلام 😀"));
    }
}
