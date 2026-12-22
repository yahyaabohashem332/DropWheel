using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Petal.App.Overlay;
using Petal.App.Screen;
using Xunit;
using Xunit.Abstractions;
using static Petal.App.Interop.NativeMethods;

namespace Petal.Tests;

/// <summary>Game mode (DropWheel's own work below the game) and the frame counter.</summary>
public class GameModeTests(ITestOutputHelper output)
{
    private static readonly IntPtr Game = new(0x1234), Other = new(0x5678);

    [Fact]
    public void The_petal_turns_it_on_and_off()
    {
        var state = new GameMode.State(false, false, IntPtr.Zero).Toggled(Game);
        Assert.True(state.On);
        state = state.Toggled(Game);
        Assert.False(state.On);
        // Turned off by hand while nothing filled the screen: nothing to remember.
        Assert.Equal(IntPtr.Zero, state.DismissedFor);
    }

    [Fact]
    public void A_game_that_fills_the_screen_turns_it_on_and_its_end_turns_it_off()
    {
        var state = new GameMode.State(false, false, IntPtr.Zero).Watched(Game, fills: true);
        Assert.True(state.On);
        state = state.Watched(Other, fills: false);
        Assert.False(state.On);
    }

    [Fact]
    public void Turned_off_for_a_game_it_stays_off_for_that_game_until_another_comes()
    {
        var state = new GameMode.State(false, false, IntPtr.Zero).Watched(Game, fills: true).Toggled(Game);
        Assert.False(state.On);
        Assert.False(state.Watched(Game, fills: true).On);
        // Away to the desktop and back: still that window, still off.
        Assert.False(state.Watched(Other, fills: false).Watched(Game, fills: true).On);
        // Another game: on again.
        Assert.True(state.Watched(Other, fills: true).On);
    }

    [Fact]
    public void Turned_on_by_hand_it_stays_on_whatever_is_in_front()
    {
        var state = new GameMode.State(false, false, IntPtr.Zero).Toggled(Other).Watched(Other, fills: false);
        Assert.True(state.On);
        Assert.False(state.Watched(Game, fills: true).Toggled(Game).On);
    }

    [Fact]
    public void A_window_fills_the_screen_only_when_it_covers_it_all()
    {
        var monitor = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        Assert.True(GameMode.Covers(monitor, monitor));
        Assert.True(GameMode.Covers(new RECT { Left = -8, Top = -8, Right = 1928, Bottom = 1088 }, monitor));
        Assert.False(GameMode.Covers(new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 }, monitor));
        var second = new RECT { Left = 1920, Top = 0, Right = 4480, Bottom = 1440 };
        Assert.True(GameMode.Covers(second, second));
        Assert.False(GameMode.Covers(monitor, second));
        Assert.True(GameMode.IsShell("Progman"));
        Assert.True(GameMode.IsShell("WorkerW"));
        Assert.False(GameMode.IsShell("UnrealWindow"));
    }

    [Fact]
    public void Game_mode_puts_DropWheel_and_its_programs_below_the_game_and_back()
    {
        using var self = Process.GetCurrentProcess();
        Assert.Equal(ProcessPriorityClass.Normal, self.PriorityClass);
        using var before = Wait();
        Assert.Contains(before.Id, GameMode.ChildrenOf(Environment.ProcessId));
        Process? during = null;
        try
        {
            GameMode.Toggle();
            Assert.True(GameMode.IsOn);
            self.Refresh();
            before.Refresh();
            Assert.Equal(ProcessPriorityClass.BelowNormal, self.PriorityClass);
            Assert.Equal(ProcessPriorityClass.BelowNormal, before.PriorityClass);
            // A program started meanwhile takes DropWheel's lower place.
            during = Wait();
            Assert.Equal(ProcessPriorityClass.BelowNormal, during.PriorityClass);
        }
        finally
        {
            if (GameMode.IsOn)
                GameMode.Toggle();
        }
        try
        {
            Assert.False(GameMode.IsOn);
            self.Refresh();
            before.Refresh();
            during.Refresh();
            Assert.Equal(ProcessPriorityClass.Normal, self.PriorityClass);
            Assert.Equal(ProcessPriorityClass.Normal, before.PriorityClass);
            Assert.Equal(ProcessPriorityClass.Normal, during.PriorityClass);
        }
        finally
        {
            foreach (var p in new[] { before, during })
                try { p.Kill(); } catch (InvalidOperationException) { }
            during.Dispose();
        }
    }

    /// <summary>A program that waits half a minute, started by this one.</summary>
    private static Process Wait() => Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;

    [Fact]
    public void The_frame_rate_is_the_frames_of_the_last_second()
    {
        var rate = new FrameRate();
        Assert.Null(rate.PerSecond(TimeSpan.FromSeconds(5)));
        var at = TimeSpan.FromSeconds(100);
        for (int i = 0; i < 300; i++)
            rate.Add(at += TimeSpan.FromSeconds(1 / 60.0));
        Assert.InRange(rate.PerSecond(at)!.Value, 59, 61);
        // Nothing new for two seconds (a still menu): none.
        Assert.Equal(0, rate.PerSecond(at + TimeSpan.FromSeconds(2)));
        // Smooth all the way, so its slowest frames are as quick as the rest.
        Assert.InRange(rate.OnePercentLow(at)!.Value, 59, 61);
    }

    [Fact]
    public void The_one_percent_low_is_what_a_stutter_feels_like()
    {
        var rate = new FrameRate();
        var at = TimeSpan.FromSeconds(10);
        for (int i = 0; i < 594; i++)
            rate.Add(at += i % 100 == 50 ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(1 / 60.0));
        // Six frames of 50 ms among 594: the slowest hundredth (5) all came at 20 a second.
        Assert.InRange(rate.OnePercentLow(at)!.Value, 19, 21);
        Assert.Null(new FrameRate().OnePercentLow(at));
        Assert.Equal("smooth", FrameRate.Grade(144));
        Assert.Equal("playable", FrameRate.Grade(45));
        Assert.Equal("slow", FrameRate.Grade(24));
    }

    [Fact]
    public void A_new_window_starts_the_count_afresh()
    {
        var rate = new FrameRate();
        for (int i = 1; i <= 60; i++)
            rate.Add(TimeSpan.FromSeconds(50 + i / 60.0));
        rate.Add(TimeSpan.FromSeconds(2));
        Assert.Equal(1, rate.PerSecond(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void The_counter_sits_in_the_corner_chosen()
    {
        var monitor = new RECT { Left = 1920, Top = 0, Right = 4480, Bottom = 1440 };
        var top = FpsMeter.Corner("TopRight", monitor, 186, 87, 21);
        Assert.Equal((4480 - 21 - 186, 21), (top.Left, top.Top));
        var bottom = FpsMeter.Corner("BottomLeft", monitor, 186, 87, 21);
        Assert.Equal((1920 + 21, 1440 - 21 - 87), (bottom.Left, bottom.Top));
        Assert.Equal(186, bottom.Width);
    }

    /// <summary>
    /// The counter over a real window that draws about 30 pictures a second, then stops: Windows' capture tells each
    /// new picture, a window that doesn't change shows none, and no frame is drawn round the window.
    /// </summary>
    [Fact]
    public void The_counter_counts_the_pictures_a_window_shows()
    {
        if (!global::Windows.Graphics.Capture.GraphicsCaptureSession.IsSupported())
            return;
        string? failure = null;
        var log = new List<string>();
        var thread = new Thread(() =>
        {
            try
            {
                Count(log);
            }
            catch (Exception ex)
            {
                failure = ex.ToString();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        foreach (var line in log)
            output.WriteLine(line);
        Assert.Null(failure);
    }

    private static void Count(List<string> log)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var square = new Rectangle { Width = 120, Height = 120, Fill = Brushes.OrangeRed };
        var window = new Window
        {
            Width = 420,
            Height = 300,
            Left = 200,
            Top = 200,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x1A, 0x3A)),
            Content = new Grid { Children = { square } },
        };
        int? drawing = null, still = null;
        int drawn = 0;
        var flips = new List<TimeSpan>();
        var clock = Stopwatch.StartNew();
        int yellowBefore = 0, yellowAfter = 0;
        async Task Script()
        {
            try
            {
                window.Show();
                await Task.Delay(400);
                var handle = new WindowInteropHelper(window).Handle;
                GetWindowRect(handle, out var bounds);
                yellowBefore = Yellow(bounds);
                // About thirty new pictures a second.
                var flip = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                bool odd = false;
                flip.Tick += (_, _) =>
                {
                    square.Fill = (odd = !odd) ? Brushes.OrangeRed : Brushes.Gold;
                    lock (flips)
                        flips.Add(clock.Elapsed);
                };
                flip.Start();
                FpsMeter.Follow(handle);
                FpsMeter.Start();
                await Task.Delay(1200);
                yellowAfter = Yellow(bounds);
                await Task.Delay(1300);
                drawing = FpsMeter.Shown;
                lock (flips)
                    drawn = flips.Count(f => f > clock.Elapsed - TimeSpan.FromSeconds(1));
                log.Add($"while drawing: {drawing} a second counted, {drawn} drawn in that second");
                flip.Stop();
                await Task.Delay(1800);
                still = FpsMeter.Shown;
                log.Add($"once still: {still} a second; yellow pixels round the window {yellowBefore} before, {yellowAfter} while counted");
            }
            finally
            {
                FpsMeter.Stop();
                FpsMeter.Follow(IntPtr.Zero);
                window.Close();
                dispatcher.InvokeShutdown();
            }
        }
        dispatcher.BeginInvoke(() => _ = Script());
        Dispatcher.Run();
        // Each picture drawn is counted (a frame either side, for where the second falls).
        Assert.InRange(drawing ?? -1, drawn - 2, drawn + 2);
        Assert.True(drawn >= 15);
        Assert.InRange(still ?? -1, 0, 3);
        Assert.InRange(yellowAfter - yellowBefore, -40, 40);
    }

    /// <summary>Yellow pixels in a band four pixels wide on each side of the window's edge (where Windows draws its capture frame).</summary>
    private static int Yellow(RECT window)
    {
        int left = window.Left - 4, top = window.Top - 4, width = window.Width + 8, height = window.Height + 8;
        var pixels = GlassCapture.CaptureScreen(left, top, width, height);
        if (pixels is null)
            return 0;
        int count = 0;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                bool band = x < 8 || y < 8 || x >= width - 8 || y >= height - 8;
                int i = (y * width + x) * 4;
                if (band && pixels[i + 2] > 200 && pixels[i + 1] > 150 && pixels[i] < 90)
                    count++;
            }
        return count;
    }
}
