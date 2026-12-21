using Petal.App.Input;
using Petal.App.Overlay;
using Petal.App.Settings;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>The wheel's keys, its memory and the words of a suspicious link's warning.</summary>
[Collection("History")]
public sealed class WheelRepairTests : IDisposable
{
    private readonly AppSettings _saved = SettingsStore.Current;
    private readonly string _memory = WheelMemory.FilePath;
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-wheel-repair-").FullName;

    public void Dispose()
    {
        SettingsStore.Replace(_saved);
        WheelMemory.FilePath = _memory;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_key_let_go_where_the_hook_couldnt_see_it_doesnt_stop_the_wheel()
    {
        var down = new HashSet<ModifierKey>();
        var held = new HeldModifiers(down.Contains);
        // Win+L: Win went down, its release went to the lock screen.
        held.Press(ModifierKey.Windows);
        Assert.Equal(1, held.Count);
        // Back on the desktop, Shift tapped during a drag: one key, so its wheel opens.
        Assert.True(held.Press(ModifierKey.Shift));
        Assert.Equal(1, held.Count);
        // Held before the press: still counted when it really is down.
        down.Add(ModifierKey.Shift);
        Assert.Equal(ModifierKey.Shift, held.Only());
        // Two really held: no wheel.
        down.Add(ModifierKey.Control);
        held.Press(ModifierKey.Control);
        Assert.Equal(2, held.Count);
        Assert.Null(held.Only());
        // Auto-repeat isn't a new press.
        Assert.False(held.Press(ModifierKey.Control));
    }

    [Fact]
    public void A_new_habit_can_take_the_place_of_old_ones()
    {
        SettingsStore.Replace(new AppSettings { RememberLastPetal = true });
        WheelMemory.FilePath = Path.Combine(_dir, "memory.json");
        for (int k = 0; k < 12; k++)
            for (int n = 0; n < 2; n++)
                WheelMemory.CountChoice("jpg", "files:Conversions", "old" + k);
        for (int n = 0; n < 4; n++)
            WheelMemory.CountChoice("jpg", "files:Conversions", "new");
        Assert.Equal("new", WheelMemory.UsualFor("jpg", "files:Conversions"));
    }

    [Fact]
    public void Turned_off_remembering_keeps_no_usual_petal()
    {
        SettingsStore.Replace(new AppSettings { RememberLastPetal = false });
        WheelMemory.FilePath = Path.Combine(_dir, "memory.json");
        for (int n = 0; n < 5; n++)
            WheelMemory.CountChoice("png", "files:Tools", "compress");
        WheelMemory.LastFileMode = WheelMode.Tools;
        SettingsStore.Replace(new AppSettings { RememberLastPetal = true });
        Assert.Null(WheelMemory.UsualFor("png", "files:Tools"));
        Assert.Null(WheelMemory.LastFileMode);
    }

    [Fact]
    public void A_suspicious_links_warning_is_in_the_language_given()
    {
        var words = FakeLinkDetector.Words;
        try
        {
            FakeLinkDetector.Words = (format, parts) => "«" + string.Format(format.Replace("The domain", "Le domaine"), parts) + "»";
            var result = FakeLinkDetector.Analyze("https://bit.ly/abc");
            Assert.NotNull(FakeLinkDetector.MostSerious(result));
            var shortener = result.Warnings.Single(w => w.Type == FakeLinkDetector.WarningType.UrlShortener);
            Assert.StartsWith("«Le domaine 'bit.ly'", shortener.Detail);
            Assert.Equal("«URL shortener detected»", shortener.Message);
        }
        finally
        {
            FakeLinkDetector.Words = words;
        }
        Assert.Null(FakeLinkDetector.MostSerious(FakeLinkDetector.Analyze("https://example.com/")));
    }
}
