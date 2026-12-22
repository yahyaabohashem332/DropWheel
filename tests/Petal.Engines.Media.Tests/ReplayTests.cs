using System.Diagnostics;
using System.Globalization;
using Petal.Engines.Media.Replay;
using Xunit;

namespace Petal.Engines.Media.Tests;

/// <summary>Instant Replay's memory of the last moments: the pictures by key frame, the sound by the clock, and the clip.</summary>
public class ReplayTests
{
    private const int VideoPid = 0x100, MapPid = 0x1000;

    /// <summary>A transport stream's packet with this PID and payload (padded with an adaptation field).</summary>
    private static byte[] Packet(int pid, bool start, byte[] payload, bool randomAccess = false, int counter = 0)
    {
        var p = new byte[188];
        p[0] = 0x47;
        p[1] = (byte)((start ? 0x40 : 0) | (pid >> 8));
        p[2] = (byte)pid;
        int room = 184 - payload.Length;
        if (room > 0 || randomAccess)
        {
            if (room < 2)
                throw new ArgumentException("payload too long");
            p[3] = (byte)(0x30 | (counter & 0xF));
            p[4] = (byte)(room - 1);
            if (room > 1)
                p[5] = (byte)(randomAccess ? 0x40 : 0);
            for (int i = 6; i < 4 + room; i++)
                p[i] = 0xFF;
        }
        else
        {
            p[3] = (byte)(0x10 | (counter & 0xF));
        }
        payload.CopyTo(p, 4 + room);
        return p;
    }

    private static byte[] Pat() => Packet(0, true, [0, 0x00, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, (byte)(0xE0 | MapPid >> 8), MapPid & 0xFF, 0, 0, 0, 0]);

    private static byte[] Pmt() => Packet(MapPid, true,
        [0, 0x02, 0xB0, 18, 0, 1, 0xC1, 0, 0, (byte)(0xE0 | VideoPid >> 8), VideoPid & 0xFF, 0xF0, 0, 0x1B, (byte)(0xE0 | VideoPid >> 8), VideoPid & 0xFF, 0xF0, 0, 0, 0, 0, 0]);

    private static byte[] Pes(long pts)
    {
        var b = new byte[20];
        b[2] = 1;
        b[3] = 0xE0;
        b[6] = 0x80;
        b[7] = 0x80;
        b[8] = 5;
        b[9] = (byte)(0x21 | ((pts >> 29) & 0x0E));
        b[10] = (byte)(pts >> 22);
        b[11] = (byte)(((pts >> 14) & 0xFE) | 1);
        b[12] = (byte)(pts >> 7);
        b[13] = (byte)(((pts << 1) & 0xFE) | 1);
        return b;
    }

    /// <summary>A stream of pictures at these times, a key frame every <paramref name="gop"/>; each picture two packets.</summary>
    private static byte[] Stream(IEnumerable<double> times, int gop, bool tables = true)
    {
        using var s = new MemoryStream();
        if (tables)
        {
            s.Write(Pat());
            s.Write(Pmt());
        }
        int n = 0;
        foreach (var t in times)
        {
            long pts = (long)Math.Round(t * 90000) & ((1L << 33) - 1);
            s.Write(Packet(VideoPid, true, Pes(pts), randomAccess: n % gop == 0, counter: n * 2));
            s.Write(Packet(VideoPid, false, new byte[184], counter: n * 2 + 1));
            n++;
        }
        return s.ToArray();
    }

    private static IEnumerable<double> Times(double from, double to, double fps)
    {
        for (int i = 0; from + i / fps < to; i++)
            yield return from + i / fps;
    }

    [Fact]
    public void Keeps_the_last_seconds_from_a_key_frame()
    {
        var ring = new ReplayVideoRing(5);
        var data = Stream(Times(0, 20, 60), gop: 60);
        // In odd pieces, as a pipe gives them.
        var random = new Random(7);
        for (int at = 0; at < data.Length;)
        {
            int take = Math.Min(random.Next(1, 5000), data.Length - at);
            ring.Write(data.AsSpan(at, take));
            at += take;
        }
        Assert.Equal(20 - 1 / 60.0, ring.Newest, 6);
        // Groups go as each one finishes: when 18–19 did (its last picture 18.98), 13 was the key frame at or before
        // 5 s back. 19– is still being written.
        Assert.InRange(ring.Oldest, 12.999, 13.001);
        Assert.Equal((20 - 13) * 60, ring.Frames);
        Assert.Equal(ring.Frames * 2 * 188L, ring.Bytes);
    }

    [Fact]
    public void A_long_length_takes_no_more_memory_than_allowed()
    {
        // Ten minutes asked for, three seconds' worth of memory allowed (a picture is two packets here).
        long second = 60 * 2 * 188L;
        var ring = new ReplayVideoRing(600) { MaxBytes = 3 * second };
        ring.Write(Stream(Times(0, 20, 60), gop: 60));
        Assert.InRange(ring.Bytes, 2 * second, 4 * second);
        Assert.InRange(ring.Oldest, 15.999, 17.001);
        // Allowed more again, it keeps on growing.
        ring.MaxBytes = long.MaxValue;
        ring.Write(Stream(Times(20, 30, 60), gop: 60, tables: false));
        Assert.True(ring.Oldest <= 17.001);
        Assert.InRange(ring.Bytes, 12 * second, 14 * second);
    }

    [Fact]
    public void A_snapshot_starts_on_the_key_frame_at_or_before_the_moment()
    {
        var ring = new ReplayVideoRing(30);
        ring.Write(Stream(Times(100, 110, 30), gop: 30));
        using var output = new MemoryStream();
        var span = ring.Snapshot(103.5, 106.2, output);
        Assert.NotNull(span);
        Assert.Equal(103, span.Value.Start, 6);
        // Through the end of the group that holds 106.2.
        Assert.Equal(107 - 1 / 30.0, span.Value.Last, 6);
        // The tables first, then 4 groups of 30 pictures, 2 packets each.
        Assert.Equal((2 + 4 * 30 * 2) * 188, output.Length);
        var bytes = output.ToArray();
        Assert.Equal(0, (bytes[1] & 0x1F) << 8 | bytes[2]);
        Assert.Equal(MapPid, (bytes[189] & 0x1F) << 8 | bytes[190]);
        Assert.Equal(0x40, bytes[2 * 188 + 5] & 0x40);
    }

    [Fact]
    public void Nothing_is_kept_before_the_first_key_frame_or_the_tables()
    {
        var ring = new ReplayVideoRing(30);
        ring.Write(Stream(Times(0, 1, 30), gop: 30, tables: false));
        Assert.True(double.IsNaN(ring.Newest));
        Assert.Null(ring.Snapshot(0, 1, new MemoryStream()));
        ring.Write(Stream(Times(1, 3, 30), gop: 30));
        Assert.Equal(1, ring.Oldest, 6);
        // A stream that begins between key frames starts at the next one.
        ring.Clear();
        var later = Stream(Times(5, 8, 30), gop: 30);
        ring.Write(later.AsSpan(2 * 188 + 10 * 2 * 188));
        Assert.True(double.IsNaN(ring.Oldest), "No tables yet");
    }

    [Fact]
    public void Times_go_on_past_the_33_bit_wrap()
    {
        var ring = new ReplayVideoRing(10);
        double wrap = (1L << 33) / 90000.0;
        ring.Write(Stream(Times(wrap - 3, wrap + 3, 30), gop: 30));
        Assert.Equal(wrap + 3 - 1 / 30.0, ring.Newest, 3);
        Assert.Equal(wrap - 3, ring.Oldest, 3);
    }

    [Fact]
    public void Garbage_before_a_packet_is_skipped()
    {
        var ring = new ReplayVideoRing(10);
        ring.Write([1, 2, 3, 4, 5]);
        ring.Write(Stream(Times(0, 2, 30), gop: 30));
        Assert.Equal(2 - 1 / 30.0, ring.Newest, 6);
    }

    private static readonly SoundLayout Stereo16 = new(48000, 2, 16, false);

    private static byte[] Tone(int frames, short value)
    {
        var data = new byte[frames * 4];
        for (int i = 0; i < frames * 2; i++)
            BitConverter.TryWriteBytes(data.AsSpan(i * 2), value);
        return data;
    }

    private static short[] Samples(byte[] wav, out int rate, out int channels)
    {
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(1, BitConverter.ToInt16(wav, 20));
        channels = BitConverter.ToInt16(wav, 22);
        rate = BitConverter.ToInt32(wav, 24);
        int size = BitConverter.ToInt32(wav, 40);
        Assert.Equal(wav.Length - 44, size);
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        var samples = new short[size / 2];
        Buffer.BlockCopy(wav, 44, samples, 0, size);
        return samples;
    }

    [Fact]
    public void Sound_is_placed_by_the_clock_with_silence_between()
    {
        var ring = new ReplaySoundRing(Stereo16, 30);
        // 0.5 s heard at 1.0–1.5, then after a pause 0.5 s at 3.0–3.5, each in pieces of 10 ms.
        for (int i = 1; i <= 50; i++)
            ring.Write(Tone(480, 1000), 1.0 + i * 0.01);
        for (int i = 1; i <= 50; i++)
            ring.Write(Tone(480, 2000), 3.0 + i * 0.01);
        using var wav = new MemoryStream();
        ring.WriteWav(0.5, 4.0, wav);
        var s = Samples(wav.ToArray(), out int rate, out int channels);
        Assert.Equal((48000, 2), (rate, channels));
        Assert.Equal((int)(3.5 * 48000) * 2, s.Length);
        short At(double t) => s[(int)(t * 48000) * 2];
        Assert.Equal(0, At(0.49 - 0.0));
        Assert.Equal(1000, At(0.51));
        Assert.Equal(1000, At(0.99));
        Assert.Equal(0, At(1.01));
        Assert.Equal(0, At(2.49));
        Assert.Equal(2000, At(2.51));
        Assert.Equal(2000, At(2.99));
        Assert.Equal(0, At(3.2));
        // The edges to the sample.
        int firstLoud = Array.FindIndex(s, v => v != 0) / 2;
        Assert.Equal(24000, firstLoud);
    }

    [Fact]
    public void Late_callbacks_do_not_shift_sound_that_follows_on()
    {
        var ring = new ReplaySoundRing(Stereo16, 30);
        var random = new Random(3);
        // Pieces of 10 ms that arrive up to 8 ms late, at random: laid end to end, not where each arrived.
        for (int i = 1; i <= 300; i++)
            ring.Write(Tone(480, (short)i), 10 + i * 0.01 + random.NextDouble() * 0.008);
        using var wav = new MemoryStream();
        ring.WriteWav(10, 13, wav);
        var s = Samples(wav.ToArray(), out _, out _);
        // No sample is lost or doubled: each piece's value runs for 480 frames, and they come in order.
        var runs = new List<(short Value, int Length)>();
        for (int f = 0; f < s.Length / 2; f++)
        {
            short v = s[f * 2];
            if (runs.Count > 0 && runs[^1].Value == v)
                runs[^1] = (v, runs[^1].Length + 1);
            else
                runs.Add((v, 1));
        }
        var middle = runs.Where(r => r.Value is > 5 and < 290).ToList();
        Assert.All(middle, r => Assert.Equal(480, r.Length));
        Assert.Equal(Enumerable.Range(6, 284).Select(v => (short)v), middle.Select(r => r.Value));
    }

    [Fact]
    public void Old_sound_goes()
    {
        var ring = new ReplaySoundRing(Stereo16, 10);
        for (int i = 1; i <= 6000; i++)
            ring.Write(Tone(480, 1), i * 0.01);
        Assert.InRange(ring.Held, 14.9, 15.2);
    }

    [Fact]
    public void Sizes_and_bitrates()
    {
        Assert.Equal((1920, 1080), ReplayOptions.SizeFor(2560, 1440, 1080));
        Assert.Equal((2560, 1440), ReplayOptions.SizeFor(2560, 1440, 0));
        Assert.Equal((1920, 1080), ReplayOptions.SizeFor(1920, 1080, 1440));
        Assert.Equal((1280, 720), ReplayOptions.SizeFor(1920, 1080, 720));
        Assert.Equal((1728, 1080), ReplayOptions.SizeFor(2560, 1600, 1080));
        Assert.Equal((1366 & ~1, 768), ReplayOptions.SizeFor(1366, 768, 0));
        Assert.InRange(ReplayOptions.KbpsFor(1920, 1080, 60), 15000, 17000);
        Assert.Equal(4000, ReplayOptions.KbpsFor(640, 360, 30));
        Assert.Equal(40000, ReplayOptions.KbpsFor(3840, 2160, 60));
    }

    [Fact]
    public void The_capture_command_times_pictures_by_the_wall_clock()
    {
        var args = ReplayCapture.Arguments(new ReplayOptions(0x10001, 1080, 60, true), 1920, 1080, 16000, 1797963040234016);
        var graph = args[args.IndexOf("-i") + 1];
        Assert.StartsWith("gfxcapture=hmonitor=65537:max_framerate=60:capture_cursor=1:display_border=0:width=1920:height=1080:resize_mode=scale_aspect,", graph);
        Assert.EndsWith("settb=1/90000,setpts=(RTCTIME-1797963040234016)/(TB*1000000)", graph);
        Assert.Contains("-copyts", args);
        Assert.Equal("passthrough", args[args.IndexOf("-fps_mode") + 1]);
        Assert.Equal("1", args[args.IndexOf("-hw_encoding") + 1]);
        Assert.Equal("16000k", args[args.IndexOf("-b:v") + 1]);
        Assert.Equal("60", args[args.IndexOf("-g") + 1]);
        Assert.Equal("-", args[^1]);
        var software = ReplayCapture.Arguments(new ReplayOptions(0, 720, 30, false), 1280, 720, 4000, 5);
        Assert.Contains("monitor_idx=0", software[software.IndexOf("-i") + 1]);
        Assert.EndsWith(",hwdownload,format=bgra", software[software.IndexOf("-i") + 1]);
        Assert.Equal("nv12", software[software.IndexOf("-pix_fmt") + 1]);
        var desktop = ReplayCapture.Arguments(new ReplayOptions(0, 0, 60, true, Desktop: true), 2560, 1440, 30000, 5);
        Assert.StartsWith("ddagrab=output_idx=0:framerate=60:draw_mouse=1,", desktop[desktop.IndexOf("-i") + 1]);
    }

    /// <summary>
    /// A real stream from FFmpeg (Windows' software H.264 encoder, a key frame a second) into the ring, then a clip with
    /// sound: the MP4 starts on a key frame, holds what was asked for, and its sound begins with its picture.
    /// </summary>
    [Fact]
    public async Task A_clip_from_a_real_stream_has_its_picture_and_sound_together()
    {
        var dir = Fixtures.NewDir();
        var ts = Path.Combine(dir, "stream.ts");
        // Pictures timed from 50 s (as a capture's would be, long after its start), 30 a second for 8 s.
        var made = await Petal.Engines.Media.Internal.FfmpegProcess.RunAsync(Fixtures.Ffmpeg,
        [
            "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30,settb=1/90000,setpts=PTS+50/TB",
            "-frames:v", "240", "-copyts", "-fps_mode", "passthrough", "-enc_time_base", "1/90000",
            "-c:v", "h264_mf", "-hw_encoding", "0", "-profile:v", "100", "-rate_control", "u_vbr", "-b:v", "2000k", "-g", "30", "-pix_fmt", "nv12",
            "-muxdelay", "0", "-muxpreload", "0", "-f", "mpegts", "-y", ts,
        ], null, default);
        Assert.True(made.Succeeded, made.StandardError);
        var ring = new ReplayVideoRing(4);
        ring.Write(await File.ReadAllBytesAsync(ts));
        Assert.InRange(ring.Newest, 57.9, 58.0);
        // At least 4 s: the groups go as each finishes (the last finished ends at 56.97, so 52 is kept).
        Assert.InRange(ring.Oldest, 51.9, 53.1);

        // A tone that starts exactly at 55 s on the same clock.
        var sound = new ReplaySoundRing(new SoundLayout(48000, 2, 16, false), 10);
        for (int i = 1; i <= 300; i++)
        {
            double at = 50 + i * 0.02;
            sound.Write(Tone(960, at > 55.0001 ? (short)8000 : (short)0), at);
        }

        var clip = Path.Combine(dir, "clip.mp4");
        var saved = await ReplayClip.SaveAsync(Fixtures.Ffmpeg, ring, [sound], until: 57.5, seconds: 3, clip);
        Assert.NotNull(saved);
        // From the key frame at or before 54.5 (54), to 57.5.
        Assert.Equal(54, saved.Start, 2);
        Assert.Equal(3.5, saved.Seconds, 2);
        var info = await MediaAssert.ValidAsync(clip, 3.5, 0.1);
        Assert.Equal("h264", info.VideoCodec);
        Assert.NotNull(info.AudioCodec);

        // The picture's first packet is a key frame, and the sound starts 1 s in (55 − 54).
        var packets = await Petal.Engines.Media.Internal.FfmpegProcess.RunAsync(Path.Combine(Path.GetDirectoryName(Fixtures.Ffmpeg)!, "ffprobe.exe"),
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", clip], null, default);
        var first = packets.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0];
        Assert.Contains("K", first.Split(',')[1]);
        var raw = Path.Combine(dir, "sound.raw");
        var pcm = await Petal.Engines.Media.Internal.FfmpegProcess.RunAsync(Fixtures.Ffmpeg,
            ["-hide_banner", "-loglevel", "error", "-i", clip, "-map", "0:a", "-ac", "1", "-ar", "48000", "-f", "s16le", "-y", raw], null, default);
        Assert.True(pcm.Succeeded, pcm.StandardError);
        var bytes = await File.ReadAllBytesAsync(raw);
        var samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
        Assert.InRange(samples.Length / 48000.0, 3.45, 3.55);
        int onset = Array.FindIndex(samples, v => Math.Abs((int)v) > 2000);
        // Within 25 ms of a second in (the AAC encoder's start-up delay is taken off by the MP4's edit list).
        Assert.InRange(onset / 48000.0, 0.975, 1.025);
    }
}
