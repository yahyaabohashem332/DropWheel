using Petal.App.Settings;
using Petal.App.Wheels;
using Petal.Core.Text;

namespace Petal.Tests;

/// <summary>
/// Arabic broken by the program it was copied from, put right: stored as drawn from the left, in shaped forms, or with its
/// letters set apart; and text that isn't broken left exactly as it is.
/// </summary>
public sealed class ArabicRepairTests
{
    /// <summary>A line as a program that keeps text as drawn stores it: every character from the left.</summary>
    private static string Drawn(string text) => new(text.Reverse().ToArray());

    [Theory]
    [InlineData("ذهبت إلى المدرسة في الصباح")]
    [InlineData("المكتبة العامة مفتوحة يوم الجمعة")]
    [InlineData("ذهبتُ إلى المدرسةِ في الصباحِ الباكرِ")]
    [InlineData("مُحَمَّدٌ رَسُولُ اللَّهِ وَالمَدْرَسَةُ كَبِيرَةٌ")]
    [InlineData("ذهب محمّد إلى المدرسة")]
    public void Arabic_stored_from_the_left_reads_right_again(string text) =>
        Assert.Equal(text, ArabicRepair.Fix(Drawn(text)));

    [Fact]
    public void Marks_stored_after_their_letters_go_with_them()
    {
        // Drawn from the left, but each letter kept with its marks after it.
        const string text = "ذهبتُ إلى المدرسةِ في الصباحِ";
        var clusters = new List<string>();
        foreach (var c in text)
        {
            if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark)
                clusters[^1] += c;
            else
                clusters.Add(c.ToString());
        }
        clusters.Reverse();
        Assert.Equal(text, ArabicRepair.Fix(string.Concat(clusters)));
    }

    [Theory]
    // Latin words and numbers are drawn from the left in an Arabic line, so they keep their order.
    [InlineData("ةسردملا يف Microsoft Excel مدختسا", "استخدم Microsoft Excel في المدرسة")]
    [InlineData("ةسردملا يف 15/11/2026 موي انعمتجا", "اجتمعنا يوم 15/11/2026 في المدرسة")]
    [InlineData("ةسردملا يف مايأ 10-5 نم", "من 5-10 أيام في المدرسة")]
    [InlineData("ةلاسرلا ىلإ sales@example.com ىلع لسرأ", "أرسل على sales@example.com إلى الرسالة")]
    public void Latin_and_numbers_in_a_reversed_line_keep_their_order(string drawn, string text) =>
        Assert.Equal(text, ArabicRepair.Fix(drawn));

    [Fact]
    public void Brackets_come_out_the_right_way_round()
    {
        const string text = "قال المدير (أي الرئيس) إن المدرسة جيدة";
        Assert.Equal(text, ArabicRepair.Fix(Drawn(text)));
        // Stored by the shape drawn, so the brackets are mirrored as well.
        var mirrored = Drawn(text).Replace('(', '\u0001').Replace(')', '(').Replace('\u0001', ')');
        Assert.Equal(text, ArabicRepair.Fix(mirrored));
    }

    [Fact]
    public void Shaped_letters_become_letters_in_either_order()
    {
        // السلام عليكم in presentation forms, in reading order and as drawn.
        const string shaped = "\uFE8D\uFEDF\uFEB4\uFEE0\uFE8E\uFEE1 \uFECB\uFEE0\uFEF4\uFEDC\uFEE2";
        Assert.Equal("السلام عليكم", ArabicRepair.Fix(shaped));
        Assert.Equal("السلام عليكم", ArabicRepair.Fix(Drawn(shaped)));
        Assert.Equal("السلام", ArabicRepair.Fix("\uFE8D\uFEDF\uFEB4\uFEFC\uFEE1"));
        // Lam-alef is one shape.
        Assert.Equal("لا", ArabicRepair.Fix("\uFEFB"));
        // A mark's own form is the mark, without the space or tatweel its compatibility gives it.
        Assert.Equal("مَ", ArabicRepair.Fix("\uFEE3\uFE77").Replace("\u0640", ""));
    }

    [Fact]
    public void Letters_set_apart_are_joined_into_words()
    {
        Assert.Equal("السلام عليكم", ArabicRepair.Fix("ا ل س ل ا م  ع ل ي ك م"));
        // Shaped letters set apart: the shapes tell where the words end.
        Assert.Equal("السلام عليكم", ArabicRepair.Fix("\uFE8D \uFEDF \uFEB4 \uFEE0 \uFE8E \uFEE1 \uFECB \uFEE0 \uFEF4 \uFEDC \uFEE2"));
    }

    [Fact]
    public void A_text_drawn_from_the_left_turns_lines_that_say_little_too()
    {
        var text = "ذهبت إلى المدرسة في الصباح\nاستخدم Microsoft Excel الآن\nوكانت المكتبة مغلقة";
        var drawn = string.Join("\n", text.Split('\n').Select(l => l.Contains("Excel") ? "نآلا Microsoft Excel مدختسا" : Drawn(l)));
        Assert.Equal(text, ArabicRepair.Fix(drawn));
    }

    [Theory]
    [InlineData("هذا نص عربي سليم تماما وليس فيه شيء مقلوب.")]
    [InlineData("لا إله إلا الله، والسلام عليكم ورحمة الله وبركاته.")]
    [InlineData("قال مثلا إلا أن كلا الفريقين فعلا")]
    [InlineData("صعد بالا ثم بالا ثم بالا")]
    [InlineData("او ماه بالا رفت و بالا آمد")]
    [InlineData("یہ اردو کا ایک جملہ ہے")]
    [InlineData("A plain English line")]
    [InlineData("مالس")]
    [InlineData("")]
    public void Text_that_isnt_broken_stays_exactly_as_it_is(string text) =>
        Assert.Equal(text, ArabicRepair.Fix(text));

    [Fact]
    public void Line_breaks_are_kept()
    {
        var text = "ذهبت إلى المدرسة\r\nوكانت المكتبة مغلقة\n\nفي الصباح";
        var drawn = string.Join("", System.Text.RegularExpressions.Regex.Split(text, "(\r\n|\n)").Select(p => p.Contains('\n') ? p : Drawn(p)));
        Assert.Equal(text, ArabicRepair.Fix(drawn));
    }

    [Fact]
    public void A_text_wheel_with_a_tidy_group_gets_the_petal_once()
    {
        WheelEntry A(string action) => new() { Kind = EntryKind.Action, Action = action };
        var tidy = new WheelEntry { Kind = EntryKind.Group, Label = "TIDY", Name = "Tidy", Icon = "tidyText", Children = [A("text.tidy"), A("text.diacritics"), A("text.digits")] };
        var text = new UserWheel { Kind = WheelKind.Custom, Name = "Text", Template = "text", Items = [A("text.translate"), tidy] };
        var settings = new AppSettings { WheelsVersion = 3, Wheels = [WheelTemplates.Quick(), text] };
        Assert.True(WheelTemplates.Upgrade(settings));
        Assert.Equal(["text.tidy", "text.diacritics", "text.digits", "text.fixarabic"], tidy.Children!.Select(c => c.Action));
        Assert.False(WheelTemplates.Upgrade(settings));
        Assert.Single(tidy.Children!, c => c.Action == "text.fixarabic");
    }
}
