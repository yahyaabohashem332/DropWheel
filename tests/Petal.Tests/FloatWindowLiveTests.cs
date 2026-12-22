using System.IO;
using System.Windows;
using Petal.App.Actions.Float;

namespace Petal.Tests;

/// <summary>A real floating window, shown off the screen: what it shows, clicks passing through it, folding it.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class FloatWindowLiveTests
{
    [Fact]
    public void A_floating_window_shows_its_file_lets_clicks_through_and_back_and_folds() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "petal-float-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "notes.txt");
        File.WriteAllText(file, "first line\nsecond line\n");
        var window = FloatWindow.ForSnapshot(file, 520, 420);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowActivated = false;
        window.Show();
        try
        {
            for (int i = 0; i < 40 && window.View is not TextFloatView; i++)
                await Task.Delay(50);
            Assert.IsType<TextFloatView>(window.View);
            for (int i = 0; i < 40 && !window.View.Facts.Contains('2'); i++)
                await Task.Delay(50);
            Assert.Contains("2", window.View.Facts);

            // Clicks pass through, the window is seen through, and a button stays to stop it.
            Assert.False(window.PassesClicks);
            window.SetThrough(true);
            Assert.True(window.PassesClicks);
            Assert.True(window.Opacity < 0.8);
            Assert.NotNull(window.StopButton);
            Assert.True(window.StopButton!.IsVisible);
            window.SetThrough(false);
            Assert.False(window.PassesClicks);
            Assert.Equal(1, window.Opacity, 3);
            Assert.Null(window.StopButton);

            // Folded to its title bar and open again at the height it had.
            double height = window.Height;
            window.ToggleFold();
            Assert.True(window.Height < 70);
            window.ToggleFold();
            Assert.Equal(height, window.Height, 1);

            // Saved again in its own program: shown again.
            var shown = window.View;
            File.AppendAllText(file, "third line\n");
            for (int i = 0; i < 60 && ReferenceEquals(window.View, shown); i++)
                await Task.Delay(50);
            Assert.NotSame(shown, window.View);
        }
        finally
        {
            window.Close();
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
        }
    });

    [Fact]
    public void A_file_saved_again_while_it_floats_keeps_the_readers_place() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "petal-float-place-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A log read at its end, larger: after it grows, at its end and as large.
            var log = Path.Combine(dir, "build.log");
            File.WriteAllLines(log, Enumerable.Range(1, 400).Select(i => $"line {i}"));
            await InWindow(log, async window =>
            {
                var view = await Shown<TextFloatView>(window, null);
                view.ZoomBy(1.21);
                var text = Text(view);
                text.ScrollToEnd();
                text.UpdateLayout();
                Assert.True(view.Place!.AtEnd);
                File.AppendAllLines(log, Enumerable.Range(401, 50).Select(i => $"line {i}"));
                var again = await Shown<TextFloatView>(window, view);
                await Until(() => Text(again).VerticalOffset > 0);
                Assert.True(again.Place!.AtEnd);
                Assert.Equal(1.21, again.Place.Zoom, 2);

                // Read in the middle: the same line after it grows again.
                Text(again).ScrollToVerticalOffset(1000);
                Text(again).UpdateLayout();
                double offset = Text(again).VerticalOffset;
                Assert.False(again.Place!.AtEnd);
                File.AppendAllLines(log, ["line 451"]);
                var third = await Shown<TextFloatView>(window, again);
                await Until(() => Text(third).VerticalOffset > 0);
                Assert.Equal(offset, Text(third).VerticalOffset, 0);
            });

            // A PDF half way down, zoomed and read at night: the same after it is written again.
            var pdf = Path.Combine(dir, "report.pdf");
            WritePdf(pdf, 6);
            await InWindow(pdf, async window =>
            {
                var view = await Shown<PdfView>(window, null);
                await Until(() => view.Place is { } p && p.Zoom == 1 && view.ZoomText is not null);
                view.ZoomBy(1.5);
                var scroll = Scroll(view);
                await Until(() => scroll.ExtentHeight > 0);
                scroll.ScrollToVerticalOffset(scroll.ExtentHeight / 2);
                scroll.UpdateLayout();
                view.MenuItems().OfType<System.Windows.Controls.MenuItem>().First().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                var before = view.Place!;
                Assert.True(before.Night);
                WritePdf(pdf, 6);
                var again = await Shown<PdfView>(window, view);
                await Until(() => Scroll(again).VerticalOffset > 0);
                var after = again.Place!;
                Assert.Equal(1.5, after.Zoom, 3);
                Assert.True(after.Night);
                Assert.Equal(before.Down, after.Down, 2);
            });
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
        }
    });

    [Fact]
    public void The_header_buttons_are_reached_by_the_keyboard_and_named() => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "petal-float-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "notes.txt");
        File.WriteAllText(file, "a line\n");
        try
        {
            await InWindow(file, async window =>
            {
                await Shown<TextFloatView>(window, null);
                var buttons = Descendants(window).OfType<System.Windows.Controls.Button>().Where(b => b.IsVisible).ToList();
                Assert.True(buttons.Count >= 4);
                foreach (var button in buttons)
                {
                    Assert.True(button.Focusable);
                    Assert.False(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(button)), $"{button.ToolTip} {button.Content} {System.Windows.Media.VisualTreeHelper.GetParent(button)}");
                }
                // A header button takes the keys (Tab reaches it).
                Assert.True(buttons[0].Focus());
                Assert.True(buttons[0].IsKeyboardFocused);
            });
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
        }
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var deeper in Descendants(child))
                yield return deeper;
        }
    }

    private static async Task InWindow(string file, Func<FloatWindow, Task> test)
    {
        var window = FloatWindow.ForSnapshot(file, 520, 420);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.ShowActivated = false;
        window.Show();
        try
        {
            await test(window);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The window's view once it is a <typeparamref name="T"/> other than <paramref name="before"/>.</summary>
    private static async Task<T> Shown<T>(FloatWindow window, FloatView? before) where T : FloatView
    {
        await Until(() => window.View is T && !ReferenceEquals(window.View, before) && window.View.Facts.Length > 0);
        return (T)window.View;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }

    private static System.Windows.Controls.TextBox Text(TextFloatView view) => view.Children.OfType<System.Windows.Controls.TextBox>().Last();

    private static System.Windows.Controls.ScrollViewer Scroll(PdfView view) => view.Children.OfType<System.Windows.Controls.ScrollViewer>().Single();

    private static void WritePdf(string path, int pages)
    {
        Petal.Engines.Documents.Pdf.PdfFonts.EnsureInitialized();
        using var document = new PdfSharp.Pdf.PdfDocument();
        for (int i = 0; i < pages; i++)
        {
            var page = document.AddPage();
            using var gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
            gfx.DrawString($"Page {i + 1}", new PdfSharp.Drawing.XFont("Arial", 20), PdfSharp.Drawing.XBrushes.Black, 60, 80);
        }
        var temporary = path + ".new";
        document.Save(temporary);
        File.Move(temporary, path, true);
    }
}
