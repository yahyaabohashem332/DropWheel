using Petal.Core.Util;
using Petal.Engines.Media.Foundation;
using Petal.Engines.Media.Internal;

namespace Petal.Engines.Media.Tests;

/// <summary>Files that used to come out wrong, or not at all.</summary>
public sealed class RepairTests
{
    private static async Task<string> MakeAsync(string name, params string[] args)
    {
        var path = Path.Combine(Fixtures.NewDir(), name);
        var made = await ProcessRunner.RunAsync(Fixtures.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", .. args, path]);
        Assert.True(made.Succeeded, made.StandardError);
        return path;
    }

    private static async Task<byte[]> RawAsync(params string[] args)
    {
        using var buffer = new MemoryStream();
        await FfmpegProcess.RunReadingStdoutAsync(Ffmpeg.Exe, ["-hide_banner", "-nostdin", "-loglevel", "error", .. args], (s, ct) => s.CopyToAsync(buffer, ct), default);
        return buffer.ToArray();
    }

    /// <summary>The pitch of a mono sound, counted by its crossings of zero.</summary>
    private static double Pitch(float[] samples, int rate)
    {
        int crossings = 0;
        for (int i = 1; i < samples.Length; i++)
            if (samples[i - 1] < 0 != samples[i] < 0)
                crossings++;
        return crossings / 2.0 / (samples.Length / (double)rate);
    }

    [Fact]
    public async Task A_file_whose_name_has_a_percent_sign_is_read_through_Windows()
    {
        var path = Path.Combine(Fixtures.NewDir(), "50% off #1.mp4");
        File.Copy(await Fixtures.GetAsync("hq.mp4"), path);
        using (WindowsMedia.ForceWindows("h264"))
        {
            var frame = await RawAsync("-i", path, "-map", "0:v:0", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", "-");
            Assert.Equal(320 * 240, frame.Length);
        }
    }

    [Fact]
    public async Task Sound_made_mono_is_mono_in_an_M4A()
    {
        var output = Path.Combine(Fixtures.NewDir(), "mono.m4a");
        await AudioTools.ConvertChannelsAsync(await Fixtures.GetAsync("audio.m4a"), output, new AudioChannelsOptions(AudioChannelMode.Mono));
        Assert.Equal(1, (await MediaProbe.ProbeAsync(output)).Audio!.Channels);
    }

    [Fact]
    public async Task The_right_one_of_two_sound_tracks_comes_through_Windows()
    {
        // Two tracks of sound at the highest rate, for long enough that FFprobe's account of their packets is long.
        var path = await MakeAsync("two tones.mp4", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=40", "-f", "lavfi", "-i", "sine=f=1320:r=48000:d=40",
            "-map", "0", "-map", "1", "-ac", "6", "-c:a", "aac_mf", "-b:a", "192k", "-sample_fmt", "s16");
        using (WindowsMedia.ForceWindows("aac"))
        {
            var bytes = await RawAsync("-t", "5", "-i", path, "-map", "0:a:1", "-ac", "1", "-ar", "48000", "-f", "f32le", "-");
            var samples = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
            Assert.InRange(Pitch(samples[4800..], 48000), 1300, 1340);
        }
    }

    [Fact]
    public async Task A_track_s_language_and_name_come_through_Windows()
    {
        var path = await MakeAsync("arabic.mkv", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=2", "-c:a", "flac",
            "-metadata:s:a:0", "language=ara", "-metadata:s:a:0", "title=Arabic commentary");
        var output = Path.Combine(Fixtures.NewDir(), "out.mka");
        using (WindowsMedia.ForceWindows("flac"))
            await Ffmpeg.RunAsync(["-i", path, "-map", "0:a:0", "-c:a", "libopus", output], 0, null, default);
        var track = (await MediaProbe.ProbeAsync(output)).Audio!;
        Assert.Equal("ara", track.Language);
        Assert.Equal("Arabic commentary", track.Tags.GetValueOrDefault("title"));
    }

    [Fact]
    public async Task Sound_that_changes_from_stereo_to_surround_part_way_stays_whole()
    {
        // As a broadcast does: two parts of one transport stream, the second in 5.1 and at another pitch.
        var first = await MakeAsync("1.ts", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3", "-ac", "2", "-c:a", "aac_mf", "-b:a", "128k", "-sample_fmt", "s16");
        var second = await MakeAsync("2.ts", "-f", "lavfi", "-i", "sine=f=880:r=44100:d=3", "-ac", "6", "-c:a", "aac_mf", "-b:a", "192k", "-sample_fmt", "s16", "-output_ts_offset", "3");
        var path = Path.Combine(Fixtures.NewDir(), "both.ts");
        await File.WriteAllBytesAsync(path, [.. await File.ReadAllBytesAsync(first), .. await File.ReadAllBytesAsync(second)]);
        var pcm = await MediaPreview.DecodePcmAsync(path, new PcmDecodeOptions(48000, 1));
        Assert.InRange(pcm.FrameCount / 48000.0, 5.9, 6.1);
        Assert.InRange(Pitch(pcm.Samples[4800..134400], 48000), 430, 450);
        Assert.InRange(Pitch(pcm.Samples[158400..283200], 48000), 870, 890);
    }

    [Theory]
    [InlineData("quad", "out.opus")]
    [InlineData("4.0", "out.opus")]
    [InlineData("3.0(back)", "out.opus")]
    [InlineData("5.1(side)", "out.opus")]
    [InlineData("7.1", "out.opus")]
    public async Task Surround_sound_becomes_Opus(string layout, string name)
    {
        var input = await MakeAsync("surround.wav", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=1", "-af", $"aformat=channel_layouts={layout}", "-c:a", "pcm_s16le");
        var output = Path.Combine(Fixtures.NewDir(), name);
        await new MediaConverter().ConvertAsync(new Petal.Core.Jobs.ConversionJob(input, Petal.Core.Formats.Formats.Wav,
            Petal.Core.Formats.Formats.FromPath(output)!, output, Petal.Core.Jobs.ConversionSettings.Default), null, default);
        Assert.Equal("opus", (await MediaProbe.ProbeAsync(output)).AudioCodec);
    }

    [Fact]
    public async Task A_turned_phone_video_lies_right_in_a_transport_stream()
    {
        var input = await Fixtures.GetAsync("rotated.mp4");
        var source = await MediaProbe.ProbeAsync(input);
        var output = Path.Combine(Fixtures.NewDir(), "turned.ts");
        await VideoTools.TrimAsync(input, output, new TrimVideoOptions(0, 0.8, FastCopy: true));
        var made = await MediaProbe.ProbeAsync(output);
        // Seen as it is held, not as it was filmed.
        Assert.Equal((source.Width, source.Height), (made.Width, made.Height));
    }

    [Fact]
    public async Task A_tiny_video_becomes_an_MP4()
    {
        var input = await MakeAsync("icon.mkv", "-f", "lavfi", "-i", "testsrc2=s=32x24:r=10:d=1", "-c:v", "ffv1");
        var output = Path.Combine(Fixtures.NewDir(), "icon.mp4");
        await new MediaConverter().ConvertAsync(new Petal.Core.Jobs.ConversionJob(input, Petal.Core.Formats.Formats.Mkv, Petal.Core.Formats.Formats.Mp4,
            output, Petal.Core.Jobs.ConversionSettings.Default), null, default);
        var made = await MediaProbe.ProbeAsync(output);
        Assert.Equal("h264", made.VideoCodec);
        Assert.Equal(32.0 / 24, made.Width / (double)made.Height, 2);
    }

    [Fact]
    public async Task Sound_squeezed_below_what_it_can_be_says_so()
    {
        var input = await Fixtures.GetAsync("audio.m4a");
        var output = Path.Combine(Fixtures.NewDir(), "small.m4a");
        var refused = await Assert.ThrowsAsync<SizeTooSmallException>(() => MediaCompressor.CompressAsync(input, output, new CompressOptions(CompressPreset.Balanced, 2000)));
        Assert.True(refused.Sound);
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("video.wmv")]
    [InlineData("video.3gp")]
    [InlineData("video.flv")]
    public async Task A_video_DropWheel_only_reads_gives_an_MP4(string name)
    {
        var input = await Fixtures.GetAsync(name);
        var dir = Fixtures.NewDir();
        var silent = await VideoTools.RemoveAudioAsync(input, Path.Combine(dir, "silent.mp4"));
        Assert.False((await MediaProbe.ProbeAsync(silent)).HasAudio);
        var trimmed = await VideoTools.TrimAsync(input, Path.Combine(dir, "trimmed.mp4"), new TrimVideoOptions(0, 0.5, FastCopy: true));
        Assert.True((await MediaProbe.ProbeAsync(trimmed)).HasVideo);
        var srt = Path.Combine(dir, "words.srt");
        await File.WriteAllTextAsync(srt, "1\r\n00:00:00,000 --> 00:00:00,800\r\nHello\r\n");
        var titled = await Transcriber.AddSubtitlesAsync(input, srt, Path.Combine(dir, "titled.mp4"), burnIn: false);
        var info = await MediaProbe.ProbeAsync(titled);
        Assert.True(info.HasVideo && info.HasAudio);
        Assert.Contains(info.Streams, s => s.Kind == MediaStreamKind.Subtitle);
    }

    [Fact]
    public async Task Many_videos_join_in_groups_and_stay_together()
    {
        // Half seconds, white with a tone and black without, one after the other.
        var white = await MakeAsync("white.mp4", "-f", "lavfi", "-i", "color=c=white:s=64x64:r=30:d=0.5", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=0.5",
            "-c:v", "h264_mf", "-pix_fmt", "nv12", "-c:a", "aac_mf", "-b:a", "128k", "-sample_fmt", "s16");
        var black = await MakeAsync("black.mp4", "-f", "lavfi", "-i", "color=c=black:s=64x64:r=30:d=0.5", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=0.5",
            "-c:v", "h264_mf", "-pix_fmt", "nv12", "-c:a", "aac_mf", "-b:a", "128k", "-sample_fmt", "s16");
        var inputs = Enumerable.Range(0, VideoTools.JoinedAtOnce + 6).Select(i => i % 2 == 0 ? white : black).ToList();
        var output = Path.Combine(Fixtures.NewDir(), "joined.mp4");
        await VideoTools.JoinAsync(inputs, output);
        var info = await MediaProbe.ProbeAsync(output);
        var each = (await MediaProbe.ProbeAsync(white)).DurationSeconds;
        Assert.InRange(info.DurationSeconds, inputs.Count * each - 0.3, inputs.Count * each + 0.3);
        // The last white clip shows and sounds where it should.
        var at = (inputs.Count - 2) * each + 0.25;
        var frame = await RawAsync("-ss", Inv.N(at), "-i", output, "-frames:v", "1", "-vf", "scale=1:1", "-f", "rawvideo", "-pix_fmt", "gray", "-");
        Assert.True(frame[0] > 200);
        var pcm = await MediaPreview.DecodePcmAsync(output, new PcmDecodeOptions(8000, 1, TimeSpan.FromSeconds(at - 0.15), TimeSpan.FromSeconds(0.3)));
        Assert.True(pcm.Samples.Max() > 0.1);
        var quiet = await MediaPreview.DecodePcmAsync(output, new PcmDecodeOptions(8000, 1, TimeSpan.FromSeconds(at + 0.35), TimeSpan.FromSeconds(0.3)));
        Assert.True(quiet.Samples.Max(Math.Abs) < 0.05);
    }

    [Fact]
    public async Task A_split_that_is_cancelled_leaves_no_parts()
    {
        var input = await Fixtures.GetAsync("long.mp4");
        var folder = Path.Combine(Fixtures.NewDir(), "parts");
        using var cancel = new CancellationTokenSource();
        var progress = new Progress<double>(p => { if (p > 0.4) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VideoTools.SplitAsync(input, folder, new SplitVideoOptions(EqualParts: 4), progress, cancel.Token));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task A_damaged_video_is_left_out_of_the_comparison()
    {
        var good = await Fixtures.GetAsync("video.mp4");
        var damaged = Path.Combine(Fixtures.NewDir(), "damaged.mp4");
        var bytes = await File.ReadAllBytesAsync(good);
        await File.WriteAllBytesAsync(damaged, bytes[..(bytes.Length / 3)]);
        Assert.Null(await VideoFingerprint.ComputeAsync(damaged));
        Assert.NotNull(await VideoFingerprint.ComputeAsync(good));
    }

    [Fact]
    public async Task Two_black_videos_aren_t_taken_for_the_same()
    {
        var one = await MakeAsync("dark 1.mkv", "-f", "lavfi", "-i", "color=c=black:s=64x64:r=10:d=6", "-c:v", "ffv1");
        var two = await MakeAsync("dark 2.mkv", "-f", "lavfi", "-i", "color=c=black:s=64x64:r=10:d=6,drawbox=x=0:y=0:w=8:h=8:c=black", "-c:v", "ffv1");
        var a = await VideoFingerprint.ComputeAsync(one);
        var b = await VideoFingerprint.ComputeAsync(two);
        Assert.False(a!.LooksLike(b!));
        var same = await VideoFingerprint.ComputeAsync(await Fixtures.GetAsync("hq.mp4"));
        Assert.True(same!.LooksLike(same));
    }

    [Fact]
    public async Task Thousands_of_short_pauses_are_all_found()
    {
        // 2,000 tenths of a second of sound, with a fifth of a second of quiet after each: FFmpeg's report runs long.
        var input = await MakeAsync("stammer.wav", "-f", "lavfi", "-i", "aevalsrc='if(lt(mod(t,0.3),0.1),0.5*sin(2*PI*440*t),0)':s=16000:d=600", "-c:a", "pcm_s16le");
        var pauses = await PauseRemover.FindAsync(input, new RemovePausesOptions(-35, 0.15, 0));
        Assert.InRange(pauses.Count, 1990, 2001);
    }

    [Fact]
    public void Whisper_gets_at_least_its_second_and_a_fifth()
    {
        Assert.Equal(19200, Transcriber.LongEnough(new float[8000]).Length);
        Assert.Equal(40000, Transcriber.LongEnough(new float[40000]).Length);
    }

    [Fact]
    public void Wide_figures_are_left_as_they_are() =>
        Assert.Equal("２０ people", SpokenText.Of("２０ people", "en"));
}
