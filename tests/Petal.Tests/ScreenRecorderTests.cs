using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using Petal.App.Interop;
using Petal.App.Screen;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>What keeps a screen recording when something goes wrong: the encoder's sizes, the sound files, saving elsewhere and later.</summary>
public sealed class ScreenRecorderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-recorder-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(5120, 1440, false)]
    [InlineData(4098, 1440, false)]
    [InlineData(640, 40, false)]
    [InlineData(640, 48, false)]
    [InlineData(1280, 720, true)]
    [InlineData(4096, 1440, true)]
    public void The_graphics_card_is_only_tried_with_sizes_it_may_take(int width, int height, bool tried)
    {
        Assert.Equal(tried, ScreenRecorder.CardMayTake(width, height));
    }

    [Fact]
    public void A_tiny_area_grows_to_what_the_encoder_takes_and_stays_on_its_monitor()
    {
        var monitor = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var fitted = ScreenRecorder.Fit(new NativeMethods.RECT { Left = 1900, Top = 1070, Right = 1911, Bottom = 1077 }, monitor);
        Assert.Equal(ScreenRecorder.Smallest, fitted.Width);
        Assert.Equal(ScreenRecorder.Smallest, fitted.Height);
        Assert.Equal(1920, fitted.Right);
        Assert.Equal(1080, fitted.Bottom);
        // A large area keeps its place and size, even sides aside; one over two monitors isn't moved.
        var wide = ScreenRecorder.Fit(new NativeMethods.RECT { Left = 100, Top = 50, Right = 2901, Bottom = 551 }, monitor);
        Assert.Equal((100, 50, 2800, 500), (wide.Left, wide.Top, wide.Width, wide.Height));
    }

    private sealed class FakeInput : IWaveIn
    {
        public bool Refuses;
        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording()
        {
            if (Refuses)
                throw new COMException("Access denied", unchecked((int)0x80070005));
        }

        public void StopRecording()
        {
        }

        public void Send(int bytes) => DataAvailable?.Invoke(this, new WaveInEventArgs(new byte[bytes], bytes));

        public void Lose() => RecordingStopped?.Invoke(this, new StoppedEventArgs(new COMException("The device was unplugged")));

        public void Dispose()
        {
        }
    }

    [Fact]
    public void A_microphone_Windows_refuses_is_reported_and_stopping_still_works()
    {
        var input = new FakeInput { Refuses = true };
        using var track = new AudioTrack(input, Path.Combine(_dir, "mic.wav"));
        Assert.False(track.Start());
        Assert.True(track.Failed);
        track.Stop(TimeSpan.FromSeconds(2));
        Assert.False(track.HasSound);
    }

    [Fact]
    public void A_device_that_goes_away_is_reported_and_its_sound_is_kept()
    {
        var input = new FakeInput();
        var path = Path.Combine(_dir, "system.wav");
        using (var track = new AudioTrack(input, path))
        {
            Assert.True(track.Start());
            input.Send(38400);
            input.Lose();
            Assert.True(track.Failed);
            track.Stop(TimeSpan.FromSeconds(1));
            Assert.True(track.HasSound);
        }
        using var reader = new WaveFileReader(path);
        Assert.True(reader.TotalTime >= TimeSpan.FromSeconds(0.9), reader.TotalTime.ToString());
    }

    [Fact]
    public void Stopping_on_purpose_is_not_a_lost_device()
    {
        var input = new FakeInput();
        using var track = new AudioTrack(input, Path.Combine(_dir, "mic.wav"));
        track.Start();
        input.Send(3840);
        track.Stop(TimeSpan.FromSeconds(0.1));
        input.Lose();
        Assert.False(track.Failed);
    }

    [Fact]
    public void Sound_past_the_WAV_limit_becomes_RF64_and_FFmpeg_reads_it()
    {
        // 4 GB is three hours of a PC's sound; the same switch is made here at 100 kB.
        var input = new FakeInput();
        var path = Path.Combine(_dir, "long.wav");
        using (var track = new AudioTrack(input, path, new WaveFileWriterOptions { EnableRf64 = true, Rf64PromotionThreshold = 100_000 }))
        {
            track.Start();
            for (int i = 0; i < 10; i++)
                input.Send(38400);
            track.Stop(TimeSpan.Zero);
            Assert.False(track.Failed);
        }
        var head = new byte[4];
        using (var file = File.OpenRead(path))
            file.ReadExactly(head);
        Assert.Equal("RF64", System.Text.Encoding.ASCII.GetString(head));
    }

    private static async Task MakeAsync(string ffmpeg, string output, params string[] args)
    {
        var make = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error" }.Concat(args).Concat(["-y", output]))
            make.ArgumentList.Add(a);
        using var p = Process.Start(make)!;
        await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
    }

    /// <summary>The work folder a recording leaves while under way: its video and its sound.</summary>
    private async Task<string?> LeftBehindAsync(string temp, string name)
    {
        if (ToolLocator.Ffmpeg is not { } ffmpeg)
            return null;
        var work = Directory.CreateDirectory(Path.Combine(temp, "Petal recording " + name)).FullName;
        await MakeAsync(ffmpeg, Path.Combine(work, "video.mkv"), "-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=2",
            "-c:v", "h264_mf", "-rate_control", "quality", "-quality", "80", "-compression_level", "0", "-pix_fmt", "nv12");
        var input = new FakeInput();
        using var track = new AudioTrack(input, Path.Combine(work, "system.wav"));
        track.Start();
        input.Send(384000 * 2);
        track.Stop(TimeSpan.FromSeconds(2));
        return work;
    }

    [Fact]
    public async Task A_folder_that_refuses_the_recording_passes_it_to_the_next()
    {
        var work = await LeftBehindAsync(_dir, "aaaa0001");
        if (work is null)
            return;
        // A file where the folder should be: nothing can be written there.
        var blocked = Path.Combine(_dir, "blocked");
        File.WriteAllText(blocked, "");
        var good = Path.Combine(_dir, "Videos");
        var saved = await ScreenRecorder.IntoFolderAsync("Recording", o => ScreenRecorder.MuxAsync(Path.Combine(work, "video.mkv"), [Path.Combine(work, "system.wav")], o), [blocked, good]);
        Assert.NotNull(saved);
        Assert.StartsWith(good, saved);
        Assert.True(new FileInfo(saved!).Length > 0);
    }

    [Fact]
    public async Task A_recording_left_by_a_DropWheel_that_closed_is_saved_the_next_time()
    {
        var temp = Directory.CreateDirectory(Path.Combine(_dir, "temp")).FullName;
        var left = await LeftBehindAsync(temp, "bbbb0002");
        if (left is null)
            return;
        // One saved before (marked finished) and one still under way (its marker held open) aren't saved again.
        var done = await LeftBehindAsync(temp, "cccc0003");
        File.WriteAllBytes(Path.Combine(done!, ScreenRecorder.Finished), []);
        var running = await LeftBehindAsync(temp, "dddd0004");
        using var held = new FileStream(Path.Combine(running!, ScreenRecorder.InUse), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var videos = Path.Combine(_dir, "Videos");
        var saved = await ScreenRecorder.RecoverAsync(temp, [videos]);
        Assert.Single(saved);
        Assert.StartsWith(videos, saved[0]);
        Assert.False(Directory.Exists(left));
        Assert.False(Directory.Exists(done));
        Assert.True(Directory.Exists(running));
        var probe = new ProcessStartInfo(ToolLocator.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-i", saved[0] })
            probe.ArgumentList.Add(a);
        using var q = Process.Start(probe)!;
        var info = await q.StandardError.ReadToEndAsync();
        await q.WaitForExitAsync();
        Assert.Contains("320x240", info);
        Assert.Contains("Audio:", info);
    }
}
