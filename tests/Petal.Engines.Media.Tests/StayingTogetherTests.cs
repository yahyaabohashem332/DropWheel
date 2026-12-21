using Petal.Engines.Media.Internal;

namespace Petal.Engines.Media.Tests;

/// <summary>
/// Picture and sound still say the same thing at the same time after a cut, in videos where counting pictures or
/// samples would put them apart: a variable frame rate, a sound that starts after the picture, or the other way round.
/// In each sample the picture is white and a tone sounds through every odd second, and neither through the even ones.
/// </summary>
public sealed class StayingTogetherTests
{
    private const string Picture = "color=c=black:s=64x64:r=30:d=12,geq=lum='if(mod(floor(T),2),235,16)':cb=128:cr=128";
    private const string Tone = "aevalsrc='if(mod(floor(t),2),0.5*sin(2*PI*440*t),0)':s=48000:d=12";

    /// <summary>What the odd seconds are made of: "variable" loses two pictures of three from 4 to 8 s, "sparse" all but one a second.</summary>
    private static async Task<string> SampleAsync(string kind, string extension)
    {
        var picture = kind switch
        {
            "variable" => Picture + ",select='not(between(t,4,8)*mod(n,3))'",
            "sparse" => Picture + ",select='not(between(t,3.99,9)*mod(n,30))'",
            "late picture" => Picture + ",select='gte(t,1.4)'",
            _ => Picture,
        };
        var tone = kind == "late sound" ? Tone + ",atrim=start=0.6" : Tone;
        var path = Path.Combine(Fixtures.NewDir(), "odd seconds." + extension);
        string[] codecs = extension == "mp4"
            ? ["-c:v", "h264_mf", "-pix_fmt", "nv12", "-c:a", "aac_mf", "-b:a", "128k", "-sample_fmt", "s16"]
            : ["-c:v", "ffv1", "-c:a", "flac"];
        var made = await Petal.Core.Util.ProcessRunner.RunAsync(Fixtures.Ffmpeg,
            ["-hide_banner", "-loglevel", "error", "-y", "-itsoffset", kind == "late picture" ? "1.4" : "0", "-f", "lavfi", "-i", picture,
                "-itsoffset", kind == "late sound" ? "0.6" : "0", "-f", "lavfi", "-i", tone, "-fps_mode", "vfr", .. codecs, path]);
        Assert.True(made.Succeeded, made.StandardError);
        return path;
    }

    /// <summary>For each fiftieth of a second: whether the picture is white, and whether the tone sounds.</summary>
    private static async Task<(bool[] White, bool[] Sounding)> ReadAsync(string path)
    {
        using var pictures = new MemoryStream();
        await FfmpegProcess.RunReadingStdoutAsync(Ffmpeg.Exe, ["-hide_banner", "-loglevel", "error", "-i", path, "-map", "0:v:0",
            "-vf", "fps=fps=50:start_time=0,scale=1:1,format=gray", "-f", "rawvideo", "-"], (s, ct) => s.CopyToAsync(pictures, ct), default);
        var sound = await MediaPreview.DecodePcmAsync(path, new PcmDecodeOptions(8000, 1));
        var sounding = Enumerable.Range(0, sound.Samples.Length / 160)
            .Select(i => sound.Samples.AsSpan(i * 160, 160).ToArray().Max(Math.Abs) > 0.1f).ToArray();
        return (pictures.ToArray().Select(p => p > 128).ToArray(), sounding);
    }

    private static async Task AssertTogetherAsync(string path, double length)
    {
        var (white, sounding) = await ReadAsync(path);
        Assert.InRange(white.Length / 50.0, length - 0.1, length + 0.1);
        Assert.InRange(sounding.Length / 50.0, length - 0.1, length + 0.1);
        // Apart only for a moment at the changes, never by more than two of the fiftieths.
        for (var i = 2; i < Math.Min(white.Length, sounding.Length) - 2; i++)
            Assert.True(sounding[(i - 2)..(i + 3)].Contains(white[i]), $"At {i / 50.0:0.00} s the picture is {(white[i] ? "white" : "black")} and the sound isn't with it.");
    }

    [Theory]
    [InlineData("steady", "mkv")]
    [InlineData("variable", "mkv")]
    [InlineData("variable", "mp4")]
    [InlineData("sparse", "mkv")]
    [InlineData("late sound", "mkv")]
    [InlineData("late sound", "mp4")]
    [InlineData("late picture", "mkv")]
    public async Task Edit_by_text(string kind, string extension)
    {
        var input = await SampleAsync(kind, extension);
        var output = Path.Combine(Fixtures.NewDir(), "edited." + extension);
        await TextCut.RenderAsync(input, output, [(2.4, 4.6), (5.2, 7.7), (9.1, 11.6)]);
        await AssertTogetherAsync(output, 7.2);
    }

    [Theory]
    [InlineData("variable", "mkv")]
    [InlineData("variable", "mp4")]
    [InlineData("late sound", "mkv")]
    public async Task Remove_pauses(string kind, string extension)
    {
        var input = await SampleAsync(kind, extension);
        var output = Path.Combine(Fixtures.NewDir(), "no pauses." + extension);
        var cut = await PauseRemover.RemoveAsync(input, output, new RemovePausesOptions(-35, 0.5, 0.2));
        Assert.InRange(cut.Pauses, 5, 7);
        await AssertTogetherAsync(output, cut.After.TotalSeconds);
    }

    [Theory]
    [InlineData(30, 30, "30")]
    [InlineData(29.97002997, 29.97002997, "30000/1001")]
    [InlineData(25, 50, "25")]
    [InlineData(24.6, 30, "30")]
    [InlineData(29.8, 90000, "30")]
    [InlineData(48.2, 120, "60")]
    [InlineData(120, 120, "120")]
    [InlineData(4, 60, "60")]
    [InlineData(1000, 1000, "30")]
    [InlineData(0, 0, "30")]
    public void The_steady_rate_keeps_every_picture(double average, double full, string rate) =>
        Assert.Equal(rate, ToolSupport.SteadyRateOf(new MediaStreamInfo { Index = 0, Kind = MediaStreamKind.Video, Codec = "h264", FrameRate = average, FullFrameRate = full }).Text);
}
