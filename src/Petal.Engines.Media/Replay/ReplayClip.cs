using System.Globalization;
using Petal.Engines.Media.Internal;

namespace Petal.Engines.Media.Replay;

/// <summary>What a saved clip holds.</summary>
/// <param name="Start">Where it begins on the capture's clock: the key frame at or before the moment asked for.</param>
/// <param name="Seconds">How long it is.</param>
public sealed record ReplayClipResult(string Path, double Start, double Seconds);

/// <summary>Writes the last moments kept by Instant Replay as an MP4: the pictures copied as they are, the sound made AAC.</summary>
public static class ReplayClip
{
    /// <summary>
    /// The clip from <paramref name="seconds"/> before <paramref name="until"/> to <paramref name="until"/> (both on the
    /// capture's clock), with the sounds mixed. It starts on the key frame at or before that moment, so it may be up to a
    /// second longer; it never starts before what is kept. Null when no picture is kept yet.
    /// </summary>
    public static async Task<ReplayClipResult?> SaveAsync(string ffmpeg, ReplayVideoRing video, IReadOnlyList<ReplaySoundRing> sounds,
        double until, double seconds, string output, CancellationToken cancellationToken = default)
    {
        var work = Path.Combine(Path.GetTempPath(), "Petal", "replay", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(work);
        try
        {
            var picture = Path.Combine(work, "video.ts");
            (double Start, double Last)? kept;
            await using (var stream = File.Create(picture))
                kept = video.Snapshot(until - seconds, until, stream);
            if (kept is not { } span)
                return null;
            double length = Math.Max(0.1, until - span.Start);
            var wavs = new List<string>();
            foreach (var sound in sounds)
            {
                var wav = Path.Combine(work, $"sound{wavs.Count}.wav");
                await using (var stream = File.Create(wav))
                    sound.WriteWav(span.Start, until, stream);
                wavs.Add(wav);
            }
            var args = Arguments(picture, wavs, length, output);
            var result = await FfmpegProcess.RunAsync(ffmpeg, args, null, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0 || !File.Exists(output))
                throw new Petal.Core.Util.ExternalToolException("FFmpeg", result);
            return new ReplayClipResult(output, span.Start, length);
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static List<string> Arguments(string picture, IReadOnlyList<string> wavs, double length, string output)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-i", picture };
        foreach (var wav in wavs)
            args.AddRange(["-i", wav]);
        args.AddRange(["-map", "0:v:0", "-c:v", "copy"]);
        if (wavs.Count == 1)
        {
            args.AddRange(["-map", "1:a:0"]);
        }
        else if (wavs.Count > 1)
        {
            // Each sound as it was: the game and the voice at their own levels, not halved.
            var inputs = string.Concat(Enumerable.Range(1, wavs.Count).Select(i => $"[{i}:a:0]"));
            args.AddRange(["-filter_complex", $"{inputs}amix=inputs={wavs.Count}:duration=longest:normalize=0[a]", "-map", "[a]"]);
        }
        if (wavs.Count > 0)
            args.AddRange(MediaEncoders.Aac(192));
        args.AddRange(["-t", length.ToString("0.###", CultureInfo.InvariantCulture), "-movflags", "+faststart", "-y", output]);
        return args;
    }
}
