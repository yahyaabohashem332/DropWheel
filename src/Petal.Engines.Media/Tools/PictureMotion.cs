using System.Diagnostics;
using System.Globalization;
using Petal.Engines.Media.Foundation;
using Petal.Engines.Media.Internal;

namespace Petal.Engines.Media;

/// <summary>
/// How much a video's picture changes, <see cref="Rate"/> times a second: the mean change of every point of a small grey
/// copy from one frame to the next (0 still, 1 every point from black to white). A game's action, a chase, a fight, an
/// explosion, shows as change; a menu, a loading screen or a player standing still as none. A cut to another scene
/// changes everything at once, which is not action: it counts no more than <see cref="Cut"/>.
/// </summary>
public sealed class PictureMotion
{
    /// <summary>Frames looked at per second.</summary>
    public const double Rate = 4;

    /// <summary>A change this large is a cut or a flash, counted only this much.</summary>
    public const float Cut = 0.3f;

    /// <summary>The width frames are read at: enough to see what moves, little to read.</summary>
    internal const int ReadWidth = 96;

    private readonly float[] _change;

    public PictureMotion(float[] change) => _change = change;

    public int Count => _change.Length;

    public double Length => _change.Length / Rate;

    public IReadOnlyList<float> Values => _change;

    /// <summary>The change at a moment (seconds).</summary>
    public double At(double t) => _change.Length == 0 ? 0 : _change[Math.Clamp((int)(t * Rate), 0, _change.Length - 1)];

    /// <summary>The mean change over a stretch.</summary>
    public double Mean(double from, double to)
    {
        int a = Math.Clamp((int)(from * Rate), 0, _change.Length), b = Math.Clamp((int)Math.Ceiling(to * Rate), a, _change.Length);
        if (b <= a)
            return At(from);
        double sum = 0;
        for (int i = a; i < b; i++)
            sum += _change[i];
        return sum / (b - a);
    }

    /// <summary>The change between two grey frames of the same size, as <see cref="PictureMotion"/> counts it.</summary>
    internal static float Change(ReadOnlySpan<byte> now, ReadOnlySpan<byte> before)
    {
        long sum = 0;
        for (int i = 0; i < now.Length; i++)
            sum += Math.Abs(now[i] - before[i]);
        return Math.Min(Cut, (float)(sum / (255.0 * Math.Max(1, now.Length))));
    }

    /// <summary>Watches the whole video.</summary>
    public static async Task<PictureMotion> MeasureAsync(string video, MediaInfo info, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!info.HasVideo || info.Width <= 0 || info.Height <= 0)
            return new PictureMotion([]);
        int w = ReadWidth, h = Math.Max(2, (int)Math.Round(ReadWidth * info.Height / (double)info.Width / 2) * 2);
        var start = new ProcessStartInfo(Ffmpeg.Exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-i", video, "-an", "-sn", "-dn",
                     "-vf", $"fps={Rate.ToString(CultureInfo.InvariantCulture)},scale={w}:{h}:flags=area,format=gray", "-f", "rawvideo", "-" })
            start.ArgumentList.Add(a);
        await using var run = await FfmpegRun.StartAsync(start, cancellationToken).ConfigureAwait(false);
        var process = run.Process;
        _ = process.StandardError.ReadToEndAsync(cancellationToken);
        var stream = process.StandardOutput.BaseStream;
        var frame = new byte[w * h];
        var before = new byte[w * h];
        bool first = true;
        var change = new List<float>((int)(Math.Max(1, info.DurationSeconds) * Rate) + 8);
        double expected = Math.Max(1, info.DurationSeconds * Rate);
        try
        {
            while (await ReadAsync(stream, frame, cancellationToken).ConfigureAwait(false))
            {
                change.Add(first ? 0 : Change(frame, before));
                first = false;
                (frame, before) = (before, frame);
                if (change.Count % 16 == 0)
                    progress?.Report(Math.Min(0.99, change.Count / expected));
            }
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(); } catch (InvalidOperationException) { }
        }
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await run.FinishAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // The first frame has none before it: as the one after.
        if (change.Count > 1)
            change[0] = change[1];
        progress?.Report(1);
        return new PictureMotion([.. change]);
    }

    private static async Task<bool> ReadAsync(Stream stream, byte[] frame, CancellationToken ct)
    {
        int read = 0;
        while (read < frame.Length)
        {
            int n = await stream.ReadAsync(frame.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
                return false;
            read += n;
        }
        return true;
    }
}
