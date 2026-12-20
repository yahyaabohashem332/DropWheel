using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Petal.App.Input;
using Petal.App.Tools;
using static Petal.App.Interop.NativeMethods;

namespace Petal.Tests;

/// <summary>
/// A tool window is as tall as what it holds, never taller than the screen: past that its body scrolls between the title
/// and the footer. It can be made any size. Shown here far from every real screen, on a small one made up for the test.
/// </summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class ToolWindowSizeTests
{
    private const int Far = -20000;
    private const int EnterSizeMove = 0x0231, ExitSizeMove = 0x0232;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hwnd, int message, IntPtr w, IntPtr l);

    /// <summary>A window with a box that grows, as the request of a study file makes its window grow.</summary>
    private sealed class Sample : ToolWindow
    {
        public Sample(double height = 200, double width = 420) : base("Compress", width)
        {
            Growing.Height = height;
            Body.Children.Add(Growing);
            PrimaryButton.Content = "Done";
        }

        public Border Growing { get; } = new();

        public Button Primary => PrimaryButton;

        public StackPanel Parts => Body;

        public ScreenPoint Middle => new(Far + 683, Far + 364);

        public IntPtr Handle => new WindowInteropHelper(this).Handle;

        public RECT Place
        {
            get
            {
                Assert.True(GetWindowRect(Handle, out var r));
                return r;
            }
        }

        public bool FooterInSight
        {
            get
            {
                var foot = PrimaryButton.TransformToAncestor(this).TransformBounds(new Rect(PrimaryButton.RenderSize));
                return foot.Top > 0 && foot.Bottom < ActualHeight;
            }
        }
    }

    private static void Run(Func<Sample> make, Func<Sample, Task> test) => PdfEditorWindowTests.RunOnInterface(async () =>
    {
        ToolWindow.TestWorkArea = new RECT { Left = Far, Top = Far, Right = Far + 1366, Bottom = Far + 728 };
        Sample? window = null;
        try
        {
            window = make();
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.PutNear(window.Middle);
            await Settle(window);
            await test(window);
        }
        finally
        {
            ToolWindow.TestWorkArea = null;
            window?.Close();
        }
    });

    private static async Task Settle(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void OnTheScreen(Sample window)
    {
        var r = window.Place;
        Assert.InRange(r.Left, Far, Far + 1366);
        Assert.InRange(r.Top, Far, Far + 728);
        Assert.InRange(r.Right, Far, Far + 1366);
        Assert.InRange(r.Bottom, Far, Far + 728);
        Assert.True(window.FooterInSight, "The footer is out of sight.");
    }

    [Fact]
    public void It_is_as_tall_as_its_content_while_the_screen_has_room() => Run(() => new Sample(), async window =>
    {
        double before = window.ActualHeight;
        Assert.True(window.Scroller.ScrollableHeight < 1);
        window.Growing.Height += 60;
        await Settle(window);
        Assert.Equal(before + 60, window.ActualHeight, 1.5);
        OnTheScreen(window);
    });

    [Fact]
    public void Growing_at_the_bottom_of_the_screen_it_moves_up() => Run(() => new Sample(), async window =>
    {
        SetWindowPos(window.Handle, IntPtr.Zero, Far + 100, Far + 728 - window.Place.Height, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        await Settle(window);
        int top = window.Place.Top;
        window.Growing.Height += 80;
        await Settle(window);
        Assert.True(window.Place.Top < top);
        OnTheScreen(window);
    });

    [Fact]
    public void Content_taller_than_the_screen_is_scrolled_to() => Run(() => new Sample(), async window =>
    {
        window.Growing.Height = 1500;
        await Settle(window);
        OnTheScreen(window);
        Assert.True(window.Scroller.ScrollableHeight > 800);
        Assert.Equal(Visibility.Visible, window.Scroller.ComputedVerticalScrollBarVisibility);
        window.Scroller.ScrollToBottom();
        await Settle(window);
        Assert.Equal(window.Scroller.ScrollableHeight, window.Scroller.VerticalOffset, 1.0);
        // And short again, it is a small window again.
        window.Growing.Height = 200;
        await Settle(window);
        Assert.True(window.Scroller.ScrollableHeight < 1);
        Assert.True(window.ActualHeight < 400);
    });

    [Fact]
    public void One_larger_than_the_screen_opens_within_it() => Run(() => new Sample(2000, 3000), window =>
    {
        OnTheScreen(window);
        Assert.True(window.Scroller.ScrollableWidth > 0);
        return Task.CompletedTask;
    });

    /// <summary>As Windows tells a window that the user drags its edge.</summary>
    private static async Task Drag(Sample window, int wider, int taller)
    {
        var r = window.Place;
        SendMessageW(window.Handle, EnterSizeMove, 0, 0);
        window.SizeToContent = SizeToContent.Manual; // (what WPF does on Windows' own "size" command)
        SetWindowPos(window.Handle, IntPtr.Zero, 0, 0, r.Width + wider, r.Height + taller, 0x0002 | SWP_NOZORDER | SWP_NOACTIVATE);
        SendMessageW(window.Handle, ExitSizeMove, 0, 0);
        await Settle(window);
    }

    [Fact]
    public void The_user_can_make_it_larger_and_smaller() => Run(() => new Sample(), async window =>
    {
        Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
        Assert.Equal(6, System.Windows.Shell.WindowChrome.GetWindowChrome(window).ResizeBorderThickness.Bottom);
        var r = window.Place;
        await Drag(window, 200, 150);
        Assert.Equal(r.Width + 200, window.Place.Width);
        Assert.Equal(r.Height + 150, window.Place.Height);
        // Its height is the user's now: what comes is scrolled to.
        window.Growing.Height = 900;
        await Settle(window);
        Assert.Equal(r.Height + 150, window.Place.Height);
        Assert.True(window.Scroller.ScrollableHeight > 100);
        await Drag(window, -2000, -2000);
        Assert.True(window.ActualWidth <= 361 && window.ActualHeight <= 171, $"{window.ActualWidth}×{window.ActualHeight}");
        Assert.True(window.FooterInSight);
        // Narrower than its content can be: that keeps its width, and scrolls.
        Assert.True(window.Scroller.ScrollableWidth > 0);
    });

    [Fact]
    public void Made_only_wider_its_height_still_follows() => Run(() => new Sample(), async window =>
    {
        await Drag(window, 160, 0);
        double before = window.ActualHeight, width = window.ActualWidth;
        window.Growing.Height += 70;
        await Settle(window);
        Assert.Equal(before + 70, window.ActualHeight, 1.5);
        Assert.Equal(width, window.ActualWidth, 1.0);
    });

    [Fact]
    public void Lists_and_pictures_take_the_room_and_give_it_back() => Run(() =>
    {
        var window = new Sample(60);
        window.Parts.Children.Add(new ScrollViewer { MaxHeight = 150, Content = new Border { Height = 700 } });
        return window;
    }, async window =>
    {
        var list = window.Parts.Children.OfType<ScrollViewer>().Single();
        Assert.Equal(150, list.ActualHeight, 1.0);
        await Drag(window, 0, 200);
        Assert.True(list.ActualHeight > 290, $"{list.ActualHeight}");
        Assert.True(window.Scroller.ScrollableHeight < 1);
        await Drag(window, 0, -200);
        Assert.InRange(list.ActualHeight, 139, 151);
        window.SizeToContent = SizeToContent.Height;
        await Settle(window);
        Assert.Equal(150, list.MaxHeight);
    });

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [Fact]
    public void Maximized_it_fills_the_screen_and_restored_it_follows_its_content_again() => Run(() => new Sample(), async window =>
    {
        // A window is maximized on a real screen: it is hidden there (cloaked), so nothing flashes.
        int on = 1;
        Assert.Equal(0, DwmSetWindowAttribute(window.Handle, 13, ref on, sizeof(int)));
        double before = window.ActualHeight;
        window.WindowState = WindowState.Maximized;
        await Settle(window);
        var r = window.Place;
        var (_, work, _) = MonitorAt(new POINT(r.Left + r.Width / 2, r.Top + r.Height / 2));
        Assert.True(r.Width >= work.Width && r.Height >= work.Height, $"{r.Width}×{r.Height} of {work.Width}×{work.Height}");
        Assert.True(window.FooterInSight);
        window.WindowState = WindowState.Normal;
        await Settle(window);
        Assert.Equal(before, window.ActualHeight, 1.0);
        window.Growing.Height += 40;
        await Settle(window);
        Assert.Equal(before + 40, window.ActualHeight, 1.5);
    });

    [Fact]
    public void Held_against_the_screens_edge_it_keeps_the_height_Windows_gave_it() => Run(() => new Sample(), async window =>
    {
        double before = window.ActualHeight;
        try
        {
            // What Windows does for half of the screen; that it is "arranged" is said here in its place.
            ToolWindow.TestArranged = true;
            SetWindowPos(window.Handle, IntPtr.Zero, Far, Far, 683, 728, SWP_NOZORDER | SWP_NOACTIVATE);
            await Settle(window);
            Assert.Equal(683, window.Place.Width);
            Assert.Equal(728, window.Place.Height);
            Assert.True(window.FooterInSight);
            window.Growing.Height = 1200;
            await Settle(window);
            Assert.Equal(728, window.Place.Height);
            Assert.True(window.Scroller.ScrollableHeight > 100);
            window.Growing.Height = 200;
            ToolWindow.TestArranged = false;
            SetWindowPos(window.Handle, IntPtr.Zero, Far + 50, Far + 50, 525, 411, SWP_NOZORDER | SWP_NOACTIVATE);
            await Settle(window);
            Assert.Equal(before, window.ActualHeight, 1.5);
        }
        finally
        {
            ToolWindow.TestArranged = null;
        }
    });

    [Fact]
    public void The_wheel_goes_on_to_the_window_when_a_list_has_come_to_its_end() => Run(() =>
    {
        var window = new Sample(900);
        window.Parts.Children.Insert(0, new ScrollViewer { MaxHeight = 120, Content = new Border { Height = 200, Background = Brushes.White } });
        window.Parts.Children.Insert(1, new ComboBox { ItemsSource = new[] { "a", "b", "c" }, SelectedIndex = 0 });
        return window;
    }, async window =>
    {
        var list = window.Parts.Children.OfType<ScrollViewer>().Single();
        void Turn(UIElement over, int delta)
        {
            var e = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            over.RaiseEvent(e);
            if (!e.Handled)
                over.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });
        }
        var inside = (UIElement)list.Content;
        Turn(inside, -120);
        await Settle(window);
        Assert.True(list.VerticalOffset > 0);
        Assert.Equal(0, window.Scroller.VerticalOffset);
        list.ScrollToBottom();
        await Settle(window);
        Turn(inside, -120);
        await Settle(window);
        Assert.Equal(60, window.Scroller.VerticalOffset, 1.0);
        // Over a closed list of choices the window scrolls, and the choice stays.
        var choices = window.Parts.Children.OfType<ComboBox>().Single();
        Turn(choices, -120);
        await Settle(window);
        Assert.Equal(120, window.Scroller.VerticalOffset, 1.0);
        Assert.Equal(0, choices.SelectedIndex);
    });

    /// <summary>
    /// Every tool window, in a process of its own with settings of its own: opened on a small laptop's screen, made
    /// large, made as small as it goes. Nothing may be out of reach.
    /// </summary>
    [Fact]
    public void Every_window_fits_a_small_screen_and_can_be_sized()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "testdata")))
            dir = dir.Parent;
        var output = Path.Combine(Path.GetTempPath(), "petal-sizes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Petal.exe")) { UseShellExecute = false };
            foreach (var a in (string[])["--check-sizes", output, Path.Combine(dir!.FullName, "testdata"), "--lang", "ar"])
                start.ArgumentList.Add(a);
            start.Environment["PETAL_SETTINGS_DIR"] = Path.Combine(output, "settings");
            using var process = Process.Start(start)!;
            if (!process.WaitForExit(TimeSpan.FromMinutes(6)))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("It didn't finish.");
            }
            var report = File.ReadAllLines(Path.Combine(output, "sizes.txt"));
            Assert.True(report.Length > 100, string.Join("\n", report));
            Assert.DoesNotContain(report, l => l.Contains("BAD"));
        }
        finally
        {
            try { Directory.Delete(output, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
