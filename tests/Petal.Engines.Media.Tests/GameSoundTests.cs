using Petal.Core.Util;

namespace Petal.Engines.Media.Tests;

/// <summary>Game Sound: an Ogg Vorbis cut to the sound, at an even loudness, and a loop with no click where it joins.</summary>
public class GameSoundTests
{
    [Fact]
    public async Task Cuts_the_silence_and_reaches_the_loudness()
    {
        var input = await Fixtures.GetAsync("game.wav");
        var output = Path.Combine(Fixtures.NewDir(), "game Game.ogg");
        var result = await AudioTools.MakeGameSoundAsync(input, output, new GameSoundOptions());
        var info = await MediaAssert.ValidAsync(output, 1.5, 0.08);
        Assert.Equal("vorbis", info.AudioCodec);
        Assert.Equal(2, info.AudioChannels);
        Assert.Equal(48000, info.SampleRate);
        Assert.InRange(result.Seconds, 1.42, 1.58);
        // A 0.03 sine is about −36 LUFS: raised by some 20 dB, to −16 within a unit.
        Assert.InRange(result.GainDb, 15, 25);
        var loudness = await AudioTools.MeasureLoudnessAsync(output);
        Assert.InRange(loudness.IntegratedLufs, -17, -15);
        Assert.True(loudness.TruePeakDbtp <= -0.8, $"peak {loudness.TruePeakDbtp}");
        Assert.Null(result.LoopLength);
        Assert.False(Tag(info, "LOOPLENGTH") is not null);
        MediaAssert.NoTempFiles(Path.GetDirectoryName(output)!);
    }

    [Fact]
    public async Task Leaves_the_sound_as_it_was_when_asked_and_can_make_it_mono()
    {
        var input = await Fixtures.GetAsync("game.wav");
        var output = Path.Combine(Fixtures.NewDir(), "kept.ogg");
        var result = await AudioTools.MakeGameSoundAsync(input, output, new GameSoundOptions(TrimSilence: false, EvenLoudness: false, Mono: true));
        var info = await MediaAssert.ValidAsync(output, 2.7, 0.08);
        Assert.Equal(1, info.AudioChannels);
        Assert.Equal(0, result.GainDb);
        Assert.InRange(result.Seconds, 2.65, 2.75);
    }

    [Fact]
    public async Task A_loop_joins_its_end_to_its_start_without_a_click()
    {
        var input = await Fixtures.GetAsync("loop.wav");
        var output = Path.Combine(Fixtures.NewDir(), "loop.ogg");
        var result = await AudioTools.MakeGameSoundAsync(input, output, new GameSoundOptions(EvenLoudness: false, Loop: true, LoopSeconds: 0.25));
        Assert.NotNull(result.LoopLength);
        // The overlap comes off the length: about 1.5 − 0.25 s.
        Assert.InRange(result.Seconds, 1.17, 1.33);
        var info = await MediaProbe.ProbeAsync(output);
        Assert.Equal("0", Tag(info, "LOOPSTART"));
        Assert.Equal(result.LoopLength.ToString(), Tag(info, "LOOPLENGTH"));

        // What a game plays: the file, as many samples as it says, over and over.
        var pcm = await MediaPreview.DecodePcmAsync(output, new PcmDecodeOptions(48000, 1));
        Assert.InRange(pcm.FrameCount, result.LoopLength!.Value - 2, result.LoopLength.Value + 2);
        var s = pcm.Samples;
        int n = s.Length;
        double step = 0;
        for (int i = n / 4; i < 3 * n / 4; i++)
            step = Math.Max(step, Math.Abs(s[i + 1] - s[i]));
        double join = Math.Abs(s[0] - s[n - 1]);
        Assert.True(join <= step * 1.3, $"join {join:0.0000}, largest step inside {step:0.0000}");

        // The same sound looped as it was jumps where it joins.
        var plain = Path.Combine(Fixtures.NewDir(), "plain.ogg");
        await AudioTools.MakeGameSoundAsync(input, plain, new GameSoundOptions(TrimSilence: false, EvenLoudness: false));
        var raw = (await MediaPreview.DecodePcmAsync(plain, new PcmDecodeOptions(48000, 1))).Samples;
        double rawStep = 0;
        for (int i = raw.Length / 4; i < 3 * raw.Length / 4; i++)
            rawStep = Math.Max(rawStep, Math.Abs(raw[i + 1] - raw[i]));
        Assert.True(Math.Abs(raw[0] - raw[^1]) > rawStep * 2, "the test's sound should click when looped plainly");
    }

    [Fact]
    public async Task Silence_alone_is_refused()
    {
        var input = Path.Combine(Fixtures.NewDir(), "silence.wav");
        await ProcessRunner.RunAsync(Fixtures.Ffmpeg, ["-hide_banner", "-y", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=1", "-c:a", "pcm_s16le", input]);
        var error = await Assert.ThrowsAsync<MediaException>(() => AudioTools.MakeGameSoundAsync(input, Path.Combine(Fixtures.NewDir(), "x.ogg"), new GameSoundOptions()));
        Assert.Contains("silent", error.Message);
    }

    [Theory]
    [InlineData(-36, -30, -16, 20)]
    [InlineData(-20, -2, -16, 1)]     // held so the peak stays at −1 dB
    [InlineData(-10, -1, -16, -6)]    // made quieter
    [InlineData(double.NegativeInfinity, double.NegativeInfinity, -16, 0)]
    public void The_gain_reaches_the_target_without_clipping(double integrated, double peak, double target, double gain) =>
        Assert.Equal(gain, AudioTools.Gain(integrated, peak, target), 3);

    [Fact]
    public void The_overlap_is_at_most_a_quarter_and_a_blip_isnt_looped()
    {
        Assert.Equal(0.5, AudioTools.LoopPlan(10, 0.5));
        Assert.Equal(0.25, AudioTools.LoopPlan(1, 3));
        Assert.Null(AudioTools.LoopPlan(0.1, 0.5));
    }

    private static string? Tag(MediaInfo info, string key)
    {
        foreach (var tags in info.Streams.Select(s => s.Tags).Prepend(info.Tags))
            foreach (var (k, v) in tags)
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    return v;
        return null;
    }
}
