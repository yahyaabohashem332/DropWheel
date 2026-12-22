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
            Started = true;
        }

        public void StopRecording()
        {
        }

        public void Send(int bytes) => DataAvailable?.Invoke(this, new WaveInEventArgs(new byte[bytes], bytes));

        /// <summary>A length of sound at one level, in this device's own samples.</summary>
        public void SendLevel(TimeSpan length, float level)
        {
            int frames = (int)(length.TotalSeconds * WaveFormat.SampleRate);
            var bytes = new byte[frames * WaveFormat.BlockAlign];
            for (int i = 0; i < frames * WaveFormat.Channels; i++)
            {
                if (WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 4, 4), level);
                else
                    BitConverter.TryWriteBytes(bytes.AsSpan(i * 2, 2), (short)(level * 32767));
            }
            DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));
        }

        public bool Started;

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
    public void A_device_that_goes_away_is_followed_by_the_default_one_in_the_files_own_format()
    {
        var first = new FakeInput();
        // The headset's microphone gone, the laptop's: another rate, one channel, whole-number samples.
        var second = new FakeInput { WaveFormat = new WaveFormat(44100, 16, 1) };
        var path = Path.Combine(_dir, "mic.wav");
        using (var track = new AudioTrack(first, path, () => second) { RetryAfter = TimeSpan.FromMilliseconds(5) })
        {
            Assert.True(track.Start());
            first.SendLevel(TimeSpan.FromSeconds(0.5), 0.25f);
            first.Lose();
            Assert.False(track.Failed);
            for (int i = 0; i < 200 && !track.Switched; i++)
                Thread.Sleep(10);
            Assert.True(track.Switched);
            Assert.True(second.Started);
            // What the old device still says is no longer written.
            first.SendLevel(TimeSpan.FromSeconds(0.5), 0.9f);
            second.SendLevel(TimeSpan.FromSeconds(0.5), 0.5f);
            track.Stop(TimeSpan.FromSeconds(1.5));
            Assert.False(track.Failed);
        }
        using var reader = new WaveFileReader(path);
        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, reader.WaveFormat.Encoding);
        var samples = reader.ToSampleProvider();
        var all = new float[(int)(reader.TotalTime.TotalSeconds * 48000 * 2) + 100];
        int n = samples.Read(all.AsSpan());
        Assert.InRange(n / 2, 1.49 * 48000, 1.51 * 48000);
        // The first device's half second, then the second's (as loud, on both channels), then silence to the end.
        Assert.Equal(0.25f, all[2 * 12000], 3);
        Assert.Equal(0.5f, all[2 * 36000], 2);
        Assert.Equal(0.5f, all[2 * 36000 + 1], 2);
        Assert.Equal(0f, all[2 * 70000]);
        Assert.DoesNotContain(all.Take(n), s => s > 0.6f);
    }

    [Fact]
    public void A_device_that_can_not_be_followed_is_reported()
    {
        var input = new FakeInput();
        int tries = 0;
        using var track = new AudioTrack(input, Path.Combine(_dir, "mic.wav"), () =>
        {
            Interlocked.Increment(ref tries);
            throw new COMException("No microphone");
        }) { RetryAfter = TimeSpan.FromMilliseconds(1) };
        track.Start();
        input.Send(3840);
        input.Lose();
        for (int i = 0; i < 300 && !track.Failed; i++)
            Thread.Sleep(10);
        Assert.True(track.Failed);
        Assert.False(track.Switched);
        Assert.Equal(10, tries);
        track.Stop(TimeSpan.FromSeconds(0.5));
        Assert.True(track.HasSound);
    }

    [Fact]
    public void Sound_from_another_device_keeps_its_pitch_and_joins_without_a_click()
    {
        // A 1 kHz tone at 44.1 kHz in stereo floats, made into 48 kHz mono whole numbers, in uneven chunks.
        var from = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        var to = new WaveFormat(48000, 16, 1);
        var convert = new SoundConverter(from, to);
        var output = new List<short>();
        int at = 0;
        foreach (int frames in Enumerable.Repeat(new[] { 441, 1000, 37, 2900 }, 12).SelectMany(x => x))
        {
            var bytes = new byte[frames * 8];
            for (int i = 0; i < frames; i++, at++)
            {
                float v = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * at / 44100.0));
                BitConverter.TryWriteBytes(bytes.AsSpan(i * 8, 4), v);
                BitConverter.TryWriteBytes(bytes.AsSpan(i * 8 + 4, 4), v);
            }
            var made = convert.Convert(bytes, bytes.Length);
            for (int i = 0; i < made.Length; i += 2)
                output.Add(BitConverter.ToInt16(made, i));
        }
        double seconds = at / 44100.0;
        Assert.InRange(output.Count, seconds * 48000 - 2, seconds * 48000 + 2);
        int crossings = 0;
        for (int i = 1; i < output.Count; i++)
            if (output[i - 1] < 0 != output[i] < 0)
                crossings++;
        Assert.InRange(crossings, 2 * 1000 * seconds - 3, 2 * 1000 * seconds + 3);
        // A 1 kHz tone at 0.5 moves at most about 0.066 of full scale a sample at 48 kHz: no jump at any join.
        int largest = 0;
        for (int i = 1; i < output.Count; i++)
            largest = Math.Max(largest, Math.Abs(output[i] - output[i - 1]));
        Assert.InRange(largest, 1500, 2300);
        Assert.True(SoundConverter.Same(from, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)));
        Assert.False(SoundConverter.Same(from, to));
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
