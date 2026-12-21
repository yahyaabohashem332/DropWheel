using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using Petal.App.Screen;

namespace Petal.Tests;

/// <summary>Drawing's undo, the keys shown on screen, and what Circle Anything searches for.</summary>
public sealed class ScreenToolRepairTests
{
    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static Stroke Line(double x) => new(new StylusPointCollection([new StylusPoint(x, 10), new StylusPoint(x + 50, 60)]));

    [Fact]
    public void Undo_goes_back_past_clearing_the_drawing_and_keeps_working()
    {
        OnSta(() =>
        {
            var draw = DrawOverlay.ForSnapshot();
            draw.Strokes.Add(Line(10));
            draw.Clear();
            Assert.Empty(draw.Strokes);
            draw.Undo();
            Assert.Single(draw.Strokes);
            // The step before the clearing: the line drawn goes again.
            draw.Undo();
            Assert.Empty(draw.Strokes);
            // And undo still follows what is drawn next.
            draw.Strokes.Add(Line(200));
            Assert.Single(draw.Strokes);
            draw.Undo();
            Assert.Empty(draw.Strokes);
            draw.Redo();
            Assert.Single(draw.Strokes);
            draw.Close();
        });
    }

    [Fact]
    public void AltGr_types_a_character_and_is_no_shortcut()
    {
        // Windows reports AltGr as Left Ctrl with Right Alt.
        var altGr = InputVisualizer.Modifiers(vk => vk is 0xA2 or 0xA5);
        Assert.False(altGr.Ctrl);
        Assert.False(altGr.Alt);
        var shortcut = InputVisualizer.Modifiers(vk => vk is 0xA2 or 0xA4);
        Assert.True(shortcut.Ctrl);
        Assert.True(shortcut.Alt);
        var win = InputVisualizer.Modifiers(vk => vk is 0x5B);
        Assert.True(win.Win);
        Assert.False(win.Ctrl);
        // Nothing held is nothing shown, whatever was pressed before.
        Assert.Equal((false, false, false, false), InputVisualizer.Modifiers(_ => false));
    }

    [Fact]
    public void A_search_uses_the_whole_text_and_cuts_only_between_words()
    {
        var sentence = string.Join(' ', Enumerable.Repeat("photosynthesis", 30));
        var query = CircleWindow.Query("  A first\nline\t and " + sentence);
        Assert.StartsWith("A first line and photosynthesis", query);
        Assert.True(query.Length is > 60 and <= 300, query.Length.ToString());
        Assert.EndsWith("photosynthesis", query);
        Assert.Equal("short text", CircleWindow.Query("short\r\n text"));
    }
}
