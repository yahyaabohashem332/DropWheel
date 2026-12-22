using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Petal.App.Tools;
using Petal.App.Visuals;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App;

internal static partial class DesignSnapshots
{
    /// <summary>
    /// "Petal.exe --check-sizes &lt;folder&gt; &lt;test data folder&gt; [case] [pictures]" opens every tool window off screen as if
    /// on a small laptop's screen, then makes it large and then as small as it goes. sizes.txt has a line for each window
    /// and, after "BAD", whatever would be out of reach: a window past the screen, a footer out of sight, words cut off.
    /// </summary>
    public static async Task RunSizesAsync(string[] args)
    {
        var output = args[1];
        var data = args[2];
        Directory.CreateDirectory(output);
        _snapshotFolder = output;
        SnapshotData = data;
        Theme.Configure(ThemePreference.Light, false);
        var only = args.Length > 3 && args[3] != "pictures" ? args[3].Split(',') : null;
        bool pictures = args.Contains("pictures");
        var report = new List<string>();
        var opened = new HashSet<Type>();
        foreach (var (name, create) in ToolCases(data))
        {
            if (only is not null && !only.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;
            try
            {
                if (create() is not ToolWindow window)
                    continue;
                // (The main window has a size of its own and scrolls each page; one of its pages stands for them.)
                if (!opened.Add(window.GetType()) && window is Settings.SettingsWindow)
                {
                    window.Close();
                    continue;
                }
                report.AddRange(await CheckSizesAsync(name, window, pictures ? output : null));
                window.Close();
            }
            catch (Exception ex)
            {
                report.Add($"{name}\tBAD {ex}");
            }
        }
        if (only is null)
        {
            var all = typeof(ToolWindow).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(ToolWindow)));
            report.Add("unopened\t" + string.Join(", ", all.Except(opened).Select(t => t.Name).Order()));
        }
        File.WriteAllLines(Path.Combine(output, "sizes.txt"), report);
    }

    private static async Task<List<string>> CheckSizesAsync(string name, ToolWindow window, string? pictures)
    {
        var lines = new List<string>();
        var bad = new List<string>();
        // Far from every real screen: nothing shows, and the user's own window keeps the focus.
        const int far = -20000;
        static RECT Area(int width, int height) => new() { Left = far, Top = far, Right = far + width, Bottom = far + height };
        ToolWindow.TestWorkArea = Area(1366, 728);
        try
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            (window.Left, window.Top) = (far / 1.25, far / 1.25);
            window.Show();
            await Task.Delay(350);
            var hwnd = new WindowInteropHelper(window).Handle;
            double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            bool own = window.Scroller.Content is null;

            async Task Settle()
            {
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
            // (Measured apart, some words come out a little wider than they are drawn: only what the size changes counts.)
            List<string> CutNow() => [.. CutTexts((FrameworkElement)window.Content).Where(t => t.StartsWith(Cut, StringComparison.Ordinal))];
            List<string> cutBefore = [];
            void Look(string when, bool words = true)
            {
                GetWindowRect(hwnd, out var r);
                var work = ToolWindow.TestWorkArea!.Value;
                // (The main window fits itself to the real screen.)
                if (window is not Settings.SettingsWindow && (r.Left < work.Left || r.Top < work.Top || r.Right > work.Right || r.Bottom > work.Bottom))
                    bad.Add($"{when}: past the screen ({r.Left - far},{r.Top - far} {r.Width}×{r.Height} on {work.Width}×{work.Height})");
                if (window.FooterRow.IsVisible)
                {
                    var foot = window.FooterRow.TransformToAncestor(window).TransformBounds(new Rect(window.FooterRow.RenderSize));
                    if (foot.Bottom > window.ActualHeight + 1 || foot.Height < 20)
                        bad.Add($"{when}: the footer is out of sight");
                }
                if (!own && window.Scroller.ExtentHeight > window.Scroller.ViewportHeight + 1 && window.Scroller.ComputedVerticalScrollBarVisibility != Visibility.Visible)
                    bad.Add($"{when}: no way to scroll");
                // (At its least the body may be wider than the window; at its own width or more it never is.)
                if (when != "least" && !own && window.Scroller.ComputedHorizontalScrollBarVisibility == Visibility.Visible)
                    bad.Add($"{when}: scrolls sideways by {window.Scroller.ScrollableWidth:0.#} ({window.Scroller.ActualWidth:0.##} of the window's {window.ActualWidth:0.##})");
                if (words)
                    bad.AddRange(CutNow().Except(cutBefore).Select(t => $"{when}: {t}"));
                if (pictures is not null)
                    Save(Photograph(window), Path.Combine(pictures, $"{name}-{when}.png"));
            }

            await Settle();
            if (window.ResizeMode != ResizeMode.CanResize)
                bad.Add("can't be resized");
            cutBefore = CutNow();
            Look("small screen");
            // (Where the window puts the keyboard in a box further down, it opens with that box in sight.)
            if (!own && window.Scroller.VerticalOffset > 1 && System.Windows.Input.FocusManager.GetFocusedElement(window) is not (System.Windows.Controls.Primitives.TextBoxBase or PasswordBox))
                bad.Add($"opens scrolled down by {window.Scroller.VerticalOffset:0}");
            var line = $"{name}\t{window.ActualWidth:0}×{window.ActualHeight:0}\tcontent {window.Scroller.ExtentHeight:0} in {window.Scroller.ViewportHeight:0}";

            // Made large by the user, on a large screen.
            ToolWindow.TestWorkArea = Area(2560, 1392);
            SetWindowPos(hwnd, IntPtr.Zero, far + 20, far + 20, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            await Settle();
            double natural = window.ActualHeight, width = window.ActualWidth;
            window.SizeToContent = SizeToContent.Manual;
            window.Width = Math.Min(width + 260, 1900);
            window.Height = Math.Min(natural + 220, 1060);
            await Settle();
            Look("large");
            line += $"\tlarge {window.ActualWidth:0}×{window.ActualHeight:0}, {window.Scroller.ViewportHeight - window.Scroller.ExtentHeight:0} unused";

            // As small as it goes.
            window.Width = window.MinWidth;
            window.Height = Math.Max(window.MinHeight, Math.Min(natural, 300));
            await Settle();
            Look("least", words: false);
            if (!own && window.Scroller.ViewportHeight < 40)
                bad.Add("least: no room for the content");
            line += $"\tleast {window.ActualWidth:0}×{window.ActualHeight:0}";
            lines.Add(line);

            // And back: the height follows the content again, as it did at first.
            window.Width = width;
            window.SizeToContent = own ? SizeToContent.Manual : SizeToContent.Height;
            await Settle();
            // (Its own height, not the one before: a waveform or a preview may have come in meanwhile. Windows lets no
            // window grow taller than the real screen, whatever screen the check pretends, so that is a limit too.)
            double tallest = Math.Min(1060, SystemParameters.VirtualScreenHeight);
            if (!own && Math.Abs(window.Scroller.ViewportHeight - window.Scroller.ExtentHeight) > 2 && window.ActualHeight < tallest)
                bad.Add($"back at {window.ActualHeight:0} high, with {window.Scroller.ExtentHeight:0} in {window.Scroller.ViewportHeight:0}");
        }
        finally
        {
            ToolWindow.TestWorkArea = null;
        }
        lines.AddRange(bad.Select(b => $"{name}\tBAD {b}"));
        return lines;
    }

    /// <summary>A window as it is drawn now, with what is scrolled out of sight left out, mirrored back for right to left.</summary>
    private static BitmapSource Photograph(Window window)
    {
        var content = (FrameworkElement)window.Content;
        double width = window.ActualWidth, height = window.ActualHeight;
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(Palette.Brush(Theme.Current.WindowBackground), null, new Rect(0, 0, width, height));
            if (window.FlowDirection == FlowDirection.RightToLeft)
                dc.PushTransform(new ScaleTransform(-1, 1, width / 2, 0));
            dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * 1.5), (int)Math.Ceiling(height * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        bitmap.Freeze();
        return bitmap;
    }
}
