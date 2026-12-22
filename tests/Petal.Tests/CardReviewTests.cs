using Petal.App.Tools.Windows;
using Petal.Recipes.Study;

namespace Petal.Tests;

/// <summary>Today's Review: study cards kept in DropWheel and brought back by spaced repetition.</summary>
public sealed class CardReviewTests : IDisposable
{
    private static readonly DateOnly Day0 = new(2026, 12, 1);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "PetalCardReview", Guid.NewGuid().ToString("N")[..10]);

    public CardReviewTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private static ReviewCard New() => new() { Id = "c1", Deck = "d", Front = "Q", Back = "A", Due = Day0 };

    [Fact]
    public void Easy_answers_space_a_card_out_three_days_then_a_week_then_by_its_ease()
    {
        var card = CardScheduler.Grade(New(), ReviewGrade.Easy, Day0);
        Assert.Equal((3, Day0.AddDays(3), 2.6, 1), (card.Interval, card.Due, Math.Round(card.Ease, 2), card.Reps));
        var day = card.Due;
        card = CardScheduler.Grade(card, ReviewGrade.Easy, day);
        Assert.Equal((7, day.AddDays(7)), (card.Interval, card.Due));
        day = card.Due;
        card = CardScheduler.Grade(card, ReviewGrade.Easy, day);
        // 7 × 2.7 = 18.9.
        Assert.Equal((19, day.AddDays(19), 2.8), (card.Interval, card.Due, Math.Round(card.Ease, 2)));
        Assert.False(card.IsNew);
    }

    [Fact]
    public void Hard_answers_come_back_sooner_and_lower_the_ease()
    {
        var card = CardScheduler.Grade(New(), ReviewGrade.Hard, Day0);
        Assert.Equal((1, Day0.AddDays(1), 2.35), (card.Interval, card.Due, Math.Round(card.Ease, 2)));
        card = CardScheduler.Grade(card with { Interval = 10 }, ReviewGrade.Hard, Day0);
        Assert.Equal(12, card.Interval);
        // At least a day longer, even when 1.2 times would round back.
        card = CardScheduler.Grade(card with { Interval = 2 }, ReviewGrade.Hard, Day0);
        Assert.Equal(3, card.Interval);
    }

    [Fact]
    public void A_card_not_known_starts_again_today_and_is_counted()
    {
        var learned = New() with { Reps = 4, Interval = 30, Ease = 2.5 };
        var card = CardScheduler.Grade(learned, ReviewGrade.Again, Day0);
        Assert.Equal((0, 0, 1, Day0, 2.3), (card.Reps, card.Interval, card.Lapses, card.Due, Math.Round(card.Ease, 2)));
        // Not new again: it has been answered.
        Assert.False(card.IsNew);
        card = CardScheduler.Grade(card, ReviewGrade.Easy, Day0);
        Assert.Equal(3, card.Interval);
    }

    [Fact]
    public void The_ease_and_the_interval_stay_within_bounds()
    {
        var card = New() with { Ease = 1.35 };
        for (int i = 0; i < 5; i++)
            card = CardScheduler.Grade(card, ReviewGrade.Again, Day0);
        Assert.Equal(CardScheduler.LeastEase, card.Ease);
        card = New() with { Reps = 9, Interval = 300, Ease = 2.95 };
        card = CardScheduler.Grade(card, ReviewGrade.Easy, Day0);
        Assert.Equal(CardScheduler.MostEase, card.Ease);
        Assert.Equal(CardScheduler.LongestInterval, card.Interval);
    }

    private string StudyFile(string language = "en")
    {
        var path = Path.Combine(_folder, $"study-{language}.html");
        StudyFileWriter.Write(path, StudyFileTests.Sample(language), StudyFileWindow.Words(language));
        return path;
    }

    [Fact]
    public void A_real_study_file_gives_its_cards_back()
    {
        var file = StudyCards.Read(StudyFile());
        Assert.NotNull(file);
        Assert.Equal("Cells & <Energy>", file!.Title);
        Assert.Equal("en", file.Language);
        var (id, front, back, where) = Assert.Single(file.Cards);
        Assert.Matches("^c[0-9a-f]{10}$", id);
        Assert.Equal(("What holds a cell?", "Its membrane", "Page 4"), (front, back, where));
        // The same file in Arabic is another deck.
        Assert.NotEqual(file.DeckId, StudyCards.Read(StudyFile("ar"))!.DeckId);
    }

    [Fact]
    public void A_page_that_isnt_a_study_file_gives_nothing()
    {
        var page = Path.Combine(_folder, "page.html");
        File.WriteAllText(page, "<html><head><title>Hi</title></head><body><script type=\"application/json\" id=\"data\">{\"a\":1}</script></body></html>");
        Assert.Null(StudyCards.Read(page));
        File.WriteAllText(page, "<html><body>plain</body></html>");
        var store = new CardStore(Path.Combine(_folder, "cards.json"));
        Assert.Null(store.AddFile(page, Day0));
        Assert.Empty(store.Decks);
    }

    [Fact]
    public void Cards_are_kept_answered_and_found_again_after_a_restart()
    {
        var path = Path.Combine(_folder, "cards.json");
        var store = new CardStore(path);
        int changes = 0;
        store.Changed += () => changes++;
        Assert.Equal(1, store.AddFile(StudyFile(), Day0));
        var due = Assert.Single(store.Due(Day0));
        Assert.True(due.IsNew);
        store.Answer(due, ReviewGrade.Easy, Day0);
        Assert.Empty(store.Due(Day0));
        Assert.Equal((Day0.AddDays(3), 1), store.Next(Day0));
        Assert.Equal(2, changes);

        // DropWheel started again: the same cards, where they stood.
        var again = new CardStore(path);
        var kept = Assert.Single(again.Cards);
        Assert.Equal((3, Day0.AddDays(3)), (kept.Interval, kept.Due));
        Assert.Single(again.Due(Day0.AddDays(3)));
        Assert.Equal("Cells & <Energy>", Assert.Single(again.Decks).Title);

        // The file made again: nothing new, and the progress stays.
        Assert.Equal(0, again.AddFile(StudyFile(), Day0.AddDays(1)));
        Assert.Equal(3, Assert.Single(again.Cards).Interval);
        Assert.Equal(Day0, Assert.Single(again.Decks).Added);

        again.Remove(again.Decks[0].Id);
        Assert.Empty(new CardStore(path).Cards);
        Assert.Empty(new CardStore(path).Decks);
    }

    [Fact]
    public void Cards_seen_before_come_first_and_new_ones_are_limited_each_day()
    {
        var cards = Enumerable.Range(1, 25).Select(i => ($"c{i}", $"Q{i}", $"A{i}", "")).ToList();
        var store = new CardStore(Path.Combine(_folder, "cards.json"));
        store.Add(new StudyCards("deck", "Deck", "en", cards), "deck.html", Day0);
        var first = store.Due(Day0);
        Assert.Equal(20, first.Count);
        Assert.Equal("c1", first[0].Id);
        // Two answered: one comes back on day 3, the other on day 1; on day 3 they lead, the day-1 one (longest due) first.
        store.Answer(first[0], ReviewGrade.Easy, Day0);
        store.Answer(first[1], ReviewGrade.Hard, Day0);
        var later = store.Due(Day0.AddDays(3));
        Assert.Equal(["c2", "c1"], later.Take(2).Select(c => c.Id));
        Assert.Equal(22, later.Count);
        Assert.Equal(25, store.Due(Day0.AddDays(3), newCards: 100).Count);
    }

    [Fact]
    public void A_damaged_store_is_kept_aside_not_written_over()
    {
        var path = Path.Combine(_folder, "cards.json");
        File.WriteAllText(path, "{ not json");
        var store = new CardStore(path);
        Assert.Empty(store.Cards);
        Assert.Equal("{ not json", File.ReadAllText(path + ".damaged"));
    }

    [Theory]
    [InlineData(true, null, false, 9, true)]
    [InlineData(true, null, false, 8, false)]
    [InlineData(false, null, false, 12, false)]
    [InlineData(true, null, true, 12, false)]
    [InlineData(true, "2026-12-01", false, 12, false)]
    [InlineData(true, "2026-11-30", false, 12, true)]
    public void The_reminder_comes_once_a_day_from_nine_when_asked_for(bool on, string? last, bool paused, int hour, bool expected)
    {
        DateOnly? lastDay = last is null ? null : DateOnly.Parse(last, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, CardReviewWindow.ShouldRemind(on, lastDay, paused, new DateTime(2026, 12, 1, hour, 0, 0)));
    }
}
