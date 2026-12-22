using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Petal.Core.Util;
using Petal.Engines.Media;
using Petal.Engines.Media.Replay;
using Xunit;
using Xunit.Abstractions;

namespace Petal.Tests;

/// <summary>Instant Replay on the real screen: the pictures' times match the clock the sound is placed by.</summary>
[Collection("Language")]
public class InstantReplayTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("90", 90)]
    [InlineData(" 1:30 ", 90)]
    [InlineData("10:00", 600)]
    [InlineData("5", 5)]
    [InlineData("٩٠", 90)]
    [InlineData("۲:۰۰", 120)]
    [InlineData("0:45", 45)]
    public void Any_length_can_be_typed(string text, int seconds) =>
        Assert.Equal(seconds, Petal.App.Screen.InstantReplay.ParseLength(text));

    [Theory]
    [InlineData("")]
    [InlineData("4")]
    [InlineData("601")]
    [InlineData("10:01")]
    [InlineData("1:3")]
    [InlineData("1:30:00")]
    [InlineData("abc")]
    [InlineData("-30")]
    public void A_length_out_of_reach_is_refused(string text) =>
        Assert.Null(Petal.App.Screen.InstantReplay.ParseLength(text));

    [Fact]
    public void Lengths_read_as_a_clock_and_in_words()
    {
        Assert.Equal("0:05", Petal.App.Screen.InstantReplay.Clock(5));
        Assert.Equal("1:30", Petal.App.Screen.InstantReplay.Clock(90));
        Assert.Equal("10:00", Petal.App.Screen.InstantReplay.Clock(600));
        try
        {
            Petal.App.Localization.L.Configure(Petal.App.Localization.UiLanguage.English);
            Assert.Equal("45 seconds", Petal.App.Screen.InstantReplay.Length(45));
            Assert.Equal("2 minutes", Petal.App.Screen.InstantReplay.Length(120));
            Assert.Equal("1 min 30 s", Petal.App.Screen.InstantReplay.Length(90));
            Petal.App.Localization.L.Configure(Petal.App.Localization.UiLanguage.Arabic);
            Assert.Equal("45 ثانية", Petal.App.Screen.InstantReplay.Length(45));
            Assert.Equal("دقيقتان", Petal.App.Screen.InstantReplay.Length(120));
            Assert.Equal("5 ثوانٍ", Petal.App.Screen.InstantReplay.Length(5));
        }
        finally
        {
            Petal.App.Localization.L.Configure(Petal.App.Localization.UiLanguage.English);
        }
    }

    [Fact]
    public void A_saved_replay_is_known_by_its_name()
    {
        var name = Petal.App.Screen.InstantReplay.SavedName(new DateTime(2026, 12, 23, 14, 5, 9));
        Assert.Equal("Replay 2026-12-23 14.05.09", name);
        Assert.True(Petal.App.Screen.InstantReplay.IsSaved($@"C:\Videos\Screen Recordings\{name}.mp4"));
        Assert.False(Petal.App.Screen.InstantReplay.IsSaved(@"C:\Videos\Replay.mp4"));
        Assert.False(Petal.App.Screen.InstantReplay.IsSaved(@"C:\Videos\Talk 2026-12-23.mp4"));
    }

    [Fact]
    public void A_long_length_fits_in_the_memory_allowed()
    {
        long allowed = Petal.App.Screen.InstantReplay.MemoryAllowed;
        foreach (var (w, h, fps, sounds) in new[] { (1280, 720, 30, 0), (1920, 1080, 60, 2), (2560, 1440, 60, 2), (3840, 2160, 60, 2) })
        {
            int fit = Petal.App.Screen.InstantReplay.SecondsThatFit(w, h, fps, sounds);
            Assert.InRange(fit, Petal.App.Screen.InstantReplay.Shortest, Petal.App.Screen.InstantReplay.Longest);
            Assert.Equal(0, fit % 5);
            if (fit < Petal.App.Screen.InstantReplay.Longest)
                Assert.True(Petal.App.Screen.InstantReplay.MegabytesFor(w, h, fps, fit, sounds) * 1e6 <= allowed * 1.01, $"{w}x{h}");
            output.WriteLine($"{w}x{h} at {fps}, {sounds} sounds: {fit} s fit in {allowed >> 20} MB; 10 min would take {Petal.App.Screen.InstantReplay.MegabytesFor(w, h, fps, 600, sounds)} MB");
        }
    }

    /// <summary>
    /// A small black window at the screen's corner turns white at a known moment, and a tone is put in the sound at
    /// that moment. In the saved clip the first white picture comes within two of the screen's refreshes of the tone
    /// (the window is drawn, then composed, at the next refresh). Gated by PETAL_REPLAY=1: it shows a window for a few
    /// seconds and needs the graphics card's encoder.
    /// </summary>
    [Fact]
    public async Task The_picture_and_the_sound_are_saved_in_step()
    {
        if (Environment.GetEnvironmentVariable("PETAL_REPLAY") != "1" || ToolLocator.Ffmpeg is not { } ffmpeg)
            return;
        Assert.True(await MediaEncoders.HardwareH264Async(), "the graphics card's encoder");
        var screen = Petal.App.Screen.ScreenNative.Monitors()[0];
        using var capture = new ReplayCapture(ffmpeg, new ReplayOptions(screen.Handle, 720, 60, true), screen.Bounds.Width, screen.Bounds.Height, 20);
        Assert.True(capture.Start(), capture.Said);
        var sound = new ReplaySoundRing(new SoundLayout(48000, 2, 32, true), 20);
        double flash = double.NaN, drawn = double.NaN;
        var shown = new ManualResetEventSlim();
        var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                Left = 0,
                Top = 0,
                Width = 300,
                Height = 300,
                Background = Brushes.Black,
                ShowActivated = false,
            };
            window.Show();
            shown.Set();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                // Between these two moments the window is changed and handed to Windows to draw.
                flash = capture.Now;
                window.Background = Brushes.White;
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                drawn = capture.Now;
                var close = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                close.Tick += (_, _) =>
                {
                    close.Stop();
                    window.Close();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                };
                close.Start();
            };
            timer.Start();
            System.Windows.Threading.Dispatcher.Run();
            done.Set();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(shown.Wait(10000));
        // Sound in pieces as a device gives them, as much as played since the last: silence, then a tone from the flash.
        long written = (long)Math.Round(capture.Now * 48000);
        while (!done.IsSet)
        {
            await Task.Delay(10);
            double now = capture.Now;
            long upTo = (long)Math.Round(now * 48000);
            int frames = (int)(upTo - written);
            if (frames <= 0)
                continue;
            var data = new float[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                double t = (written + i) / 48000.0;
                float v = !double.IsNaN(flash) && t >= flash ? (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * t)) : 0;
                data[i * 2] = data[i * 2 + 1] = v;
            }
            written = upTo;
            var bytes = new byte[data.Length * 4];
            Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
            sound.Write(bytes, now);
        }
        await Task.Delay(500);
        double until = capture.Now;
        var dir = Path.Combine(Path.GetTempPath(), "Petal", "replay-test", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var clip = await ReplayClip.SaveAsync(ffmpeg, capture.Video, [sound], until, 3, Path.Combine(dir, "clip.mp4"));
        capture.Stop();
        Assert.NotNull(clip);
        double flashInClip = flash - clip.Start, drawnInClip = drawn - clip.Start;
        output.WriteLine($"Clip {clip.Seconds:0.000} s from {clip.Start:0.000}; window changed between {flashInClip:0.000} and {drawnInClip:0.000} in the clip; {capture.Video.Frames} pictures kept");

        // The tone's start in the clip's sound.
        var pcm = await MediaPreview.DecodePcmAsync(clip.Path, new PcmDecodeOptions { SampleRate = 48000, Channels = 1 });
        int onset = Array.FindIndex(pcm.Samples, v => Math.Abs(v) > 0.1);
        Assert.True(onset > 0, "the tone is in the clip");
        double tone = onset / 48000.0;
        // The sound is where it was put, to the AAC encoder's few samples.
        Assert.InRange(tone - flashInClip, -0.005, 0.005);

        // The first picture where the corner is white, by the pictures' own times (a still screen gives few).
        var probe = await ProcessRunner.RunAsync(ToolLocator.Ffprobe!, ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", clip.Path]);
        var times = probe.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => double.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        output.WriteLine($"{times.Count} pictures in the clip");
        double? white = null;
        foreach (var t in times.Where(t => t >= flashInClip - 0.2 && t < drawnInClip + 0.5))
        {
            // A hair past the picture's time: that picture, not the one before.
            var png = await MediaPreview.ExtractFrameAsync(clip.Path, TimeSpan.FromSeconds(t + 0.001));
            var frame = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var corner = new FormatConvertedBitmap(new CroppedBitmap(frame, new Int32Rect(10, 10, 20, 20)), PixelFormats.Gray8, null, 0);
            var pixels = new byte[400];
            corner.CopyPixels(pixels, 20, 0);
            if (pixels.Average(p => p) > 200)
            {
                white = t;
                break;
            }
        }
        Assert.NotNull(white);
        output.WriteLine($"Tone at {tone:0.000} s, first white picture at {white:0.000} s: {(white.Value - flashInClip) * 1000:0} ms after the change began, {(white.Value - drawnInClip) * 1000:0} ms after it was handed over");
        // The picture is timed when Windows composed it: after the change, and within two refreshes of its drawing.
        Assert.InRange(white.Value, flashInClip, drawnInClip + 0.040);
    }
}
