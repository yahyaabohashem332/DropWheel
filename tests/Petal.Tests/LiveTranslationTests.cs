using Petal.App.Screen;
using Xunit;

namespace Petal.Tests;

public class LiveTranslationTests
{
    private static byte[] Picture(int width, int height, Func<int, int, byte> grey)
    {
        var bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                bgra[i] = bgra[i + 1] = bgra[i + 2] = grey(x, y);
                bgra[i + 3] = 255;
            }
        return bgra;
    }

    [Fact]
    public void A_line_of_text_appearing_is_a_change_and_a_flicker_is_not()
    {
        const int w = 480, h = 120;
        var empty = LiveTranslation.Signature(Picture(w, h, (_, _) => 30), w, h);
        // A dialogue line: a dark box with light letters along a third of it.
        var line = LiveTranslation.Signature(Picture(w, h, (x, y) => (byte)(y is > 40 and < 70 && x < 320 && x % 12 < 7 ? 230 : 30)), w, h);
        // The whole picture a shade lighter, as a game's lighting pulses.
        var flicker = LiveTranslation.Signature(Picture(w, h, (_, _) => 36), w, h);
        // One small spark in a corner.
        var spark = LiveTranslation.Signature(Picture(w, h, (x, y) => (byte)(x > 470 && y < 8 ? 255 : 30)), w, h);

        Assert.True(LiveTranslation.Changed(null, empty));
        Assert.True(LiveTranslation.Changed(empty, line));
        Assert.False(LiveTranslation.Changed(empty, flicker));
        Assert.False(LiveTranslation.Changed(empty, spark));
        Assert.False(LiveTranslation.Changed(line, line));
    }

    [Fact]
    public void The_signature_keeps_the_shape_of_the_area()
    {
        Assert.Equal(48 * 12, LiveTranslation.Signature(new byte[480 * 120 * 4], 480, 120).Length);
        Assert.Equal(48, LiveTranslation.Signature(new byte[2000 * 10 * 4], 2000, 10).Length);
    }

    [Fact]
    public void The_same_line_read_a_little_differently_is_the_same_line()
    {
        Assert.Equal(LiveTranslation.Key("Hello, traveller!"), LiveTranslation.Key("hello. Traveller"));
        Assert.NotEqual(LiveTranslation.Key("Hello, traveller"), LiveTranslation.Key("Goodbye, traveller"));
        Assert.Equal("مرحبا", LiveTranslation.Key("مرحبا!"));
    }

    [Theory]
    [InlineData("Open the gate", true)]
    [InlineData("HP 120/120", true)]
    [InlineData("12:45", false)]
    [InlineData("x", false)]
    [InlineData("3 / 10", false)]
    public void Only_words_are_worth_translating(string text, bool worth) => Assert.Equal(worth, LiveTranslation.Worth(text));

    [Fact]
    public void Text_written_out_letter_by_letter_is_shown_once_it_stops()
    {
        var memory = new LiveTranslation.Memory();
        Assert.False(memory.Settled(["Welc"]));
        Assert.False(memory.Settled(["Welcome to"]));
        Assert.False(memory.Settled(["Welcome to the village"]));
        Assert.True(memory.Settled(["Welcome to the village."]));
        memory.MarkShown(["Welcome to the village."]);
        // The same line again is not shown again.
        Assert.False(memory.Settled(["Welcome to the village"]));
        Assert.False(memory.Settled(["Welcome to the village"]));
        // A new one is, once read twice.
        Assert.False(memory.Settled(["Where is the smith?"]));
        Assert.True(memory.Settled(["Where is the smith?"]));
    }

    [Fact]
    public void A_line_seen_before_is_not_translated_again()
    {
        var memory = new LiveTranslation.Memory();
        Assert.False(memory.TryGet("Press E to talk", out _));
        memory.Keep("Press E to talk", "اضغط E للتحدث");
        Assert.True(memory.TryGet("press E to talk.", out var again));
        Assert.Equal("اضغط E للتحدث", again);
    }

    [Fact]
    public void The_memory_of_translations_lets_the_oldest_go()
    {
        var memory = new LiveTranslation.Memory();
        for (int i = 0; i < 520; i++)
            memory.Keep($"line {i} here", $"t{i}");
        Assert.False(memory.TryGet("line 0 here", out _));
        Assert.True(memory.TryGet("line 519 here", out _));
        Assert.True(memory.TryGet("line 20 here", out _));
    }
}
