using Petal.Engines.Media.Internal;

namespace Petal.Engines.Media;

/// <summary>How a sound is made ready for a game.</summary>
/// <param name="TrimSilence">The quiet before the sound starts and after it ends is cut, so it plays the moment it is called.</param>
/// <param name="EvenLoudness">Raised or lowered to <paramref name="TargetLufs"/>, never past −1 dB true peak, so a game's sounds sit together.</param>
/// <param name="Mono">One channel: half the size, and what a game places in space itself.</param>
/// <param name="Loop">The end flows into the start, for music and ambience played over and over without a click.</param>
/// <param name="LoopSeconds">How long the end and the start overlap (at most a quarter of the sound).</param>
/// <param name="Quality">Ogg Vorbis quality, 0 (small) to 10.</param>
public sealed record GameSoundOptions(
    bool TrimSilence = true,
    bool EvenLoudness = true,
    double TargetLufs = -16,
    bool Mono = false,
    bool Loop = false,
    double LoopSeconds = 0.5,
    int Quality = 5) : MediaToolOptions;

/// <summary>What a game sound came out as.</summary>
/// <param name="LoopLength">The length of the loop in samples, also written in the file as LOOPLENGTH (with LOOPSTART=0).</param>
public sealed record GameSoundResult(string Output, double Seconds, double GainDb, int SampleRate, long? LoopLength);

public static partial class AudioTools
{
    /// <summary>
    /// A sound ready for a game, as Ogg Vorbis (which every engine reads, royalty-free): silence cut from its ends,
    /// an even loudness, one channel if asked, and a seamless loop if asked, its end crossfaded into its start. The
    /// loop points go in as LOOPSTART and LOOPLENGTH, which RPG Maker, GameMaker extensions and others read.
    /// </summary>
    public static async Task<GameSoundResult> MakeGameSoundAsync(string input, string output, GameSoundOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var info = await ToolSupport.ProbeAsync(input, output, cancellationToken).ConfigureAwait(false);
        ToolSupport.RequireAudio(info);
        var safe = new SafeProgress(progress);
        double start = 0, end = info.DurationSeconds;
        if (options.TrimSilence)
        {
            var sound = await SilentEndsAsync(input, info, -50, new MediaTimeRange(0, info.DurationSeconds), cancellationToken).ConfigureAwait(false);
            (start, end) = (sound.Start, sound.End);
        }
        double length = end - start;
        if (length < 0.05)
            throw new MediaException("The sound is silent, so there is nothing to keep.");
        safe.Report(0.15);

        // Measured always: a silent file is refused even when its loudness is left alone.
        List<string> measure = ["-ss", Inv.N(start), "-t", Inv.N(length), "-i", input, "-map", $"0:{info.Audio!.Index}", "-vn", "-sn", "-dn",
            "-af", "loudnorm=print_format=json", "-f", "null", "-"];
        var measured = await Ffmpeg.RunAsync(measure, length, null, cancellationToken, logLevel: "info").ConfigureAwait(false);
        double gain = 0;
        if (ParseLoudnorm(measured.StandardError) is { } report)
        {
            double integrated = report.Value("input_i");
            if (double.IsNegativeInfinity(integrated) || integrated < -69)
                throw new MediaException("The sound is silent, so there is nothing to keep.");
            if (options.EvenLoudness)
                gain = Gain(integrated, report.Value("input_tp"), options.TargetLufs);
        }
        safe.Report(0.35);

        int rate = info.SampleRate is 44100 or 48000 ? info.SampleRate : 48000;
        var filters = new List<string>();
        if (gain != 0)
            filters.Add($"volume={Inv.N(Math.Round(gain, 2))}dB");
        if (options.Mono && info.Audio!.Channels != 1)
            filters.Add("pan=mono|c0=0.5*c0+0.5*c1");
        filters.Add($"aresample={rate}");
        long? loopLength = null;
        double seconds = length;
        if (options.Loop && LoopPlan(length, options.LoopSeconds) is { } overlap)
        {
            filters.Add(LoopFilter(length, overlap));
            seconds = length - overlap;
            loopLength = (long)Math.Round(seconds * rate);
        }
        List<string> args = ["-ss", Inv.N(start), "-t", Inv.N(length), "-i", input, "-map", $"0:{info.Audio!.Index}", "-vn", "-sn", "-dn",
            "-map_metadata", "-1", "-af", string.Join(",", filters), "-c:a", "libvorbis", "-q:a", Inv.N(Math.Clamp(options.Quality, 0, 10))];
        if (loopLength is { } samples)
            args.AddRange(["-metadata", "LOOPSTART=0", "-metadata", $"LOOPLENGTH={samples}"]);
        await Ffmpeg.EncodeAsync(args, output, "ogg", length, safe.Slice(0.35, 0.65), cancellationToken).ConfigureAwait(false);
        safe.Report(1);
        return new GameSoundResult(output, seconds, gain, rate, loopLength);
    }

    /// <summary>The gain to the target loudness, held so the loudest moment stays under −1 dB true peak.</summary>
    internal static double Gain(double integrated, double truePeak, double target)
    {
        if (double.IsNaN(integrated) || double.IsInfinity(integrated) || integrated < -69)
            return 0;
        double gain = target - integrated;
        if (!double.IsNaN(truePeak) && !double.IsInfinity(truePeak) && truePeak + gain > -1)
            gain = -1 - truePeak;
        return gain;
    }

    /// <summary>How long the end and the start overlap: as asked, at most a quarter of the sound; none for a sound too short to loop.</summary>
    internal static double? LoopPlan(double length, double asked)
    {
        double overlap = Math.Min(Math.Clamp(asked, 0.02, 5), length / 4);
        return length < 0.2 ? null : overlap;
    }

    /// <summary>
    /// The middle of the sound, then its end crossfading into its start: played over and over, the end of each pass
    /// runs into the middle of the next exactly where the sound itself did.
    /// </summary>
    internal static string LoopFilter(double length, double overlap)
    {
        string o = Inv.N(overlap), back = Inv.N(length - overlap);
        return $"asplit=3[gs_a][gs_b][gs_c];" +
               $"[gs_a]atrim=0:{o},asetpts=PTS-STARTPTS[gs_head];" +
               $"[gs_b]atrim={o}:{back},asetpts=PTS-STARTPTS[gs_body];" +
               $"[gs_c]atrim={back},asetpts=PTS-STARTPTS[gs_tail];" +
               $"[gs_tail][gs_head]acrossfade=d={o}:c1=qsin:c2=qsin[gs_join];" +
               $"[gs_body][gs_join]concat=n=2:v=0:a=1";
    }
}
