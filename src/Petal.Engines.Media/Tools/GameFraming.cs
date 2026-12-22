using System.Diagnostics;
using System.Globalization;
using Petal.Engines.Media.Foundation;
using Petal.Engines.Media.Internal;
using Windows.Media.FaceAnalysis;

namespace Petal.Engines.Media;

/// <summary>Where the player's own camera is in a gameplay recording: the box of the face in it, as shares of the picture (0 … 1).</summary>
public sealed record CameraBox(double X, double Y, double Width, double Height)
{
    public double CentreX => X + Width / 2;

    public double CentreY => Y + Height / 2;
}

/// <summary>
/// Frames a gameplay recording tall, as streamers' shorts are: the player's camera (a face that stays in one place,
/// small, in a corner or along an edge of the game) above, the game below; or, without a camera, the game alone, the
/// window following where the picture moves (a car, a fight, the action), held still while it stays near the middle.
/// </summary>
internal static class GameFraming
{
    /// <summary>The share of a tall short the camera takes at the top; the game has the rest.</summary>
    internal const double CameraShareTall = 0.36;

    /// <summary>The same for a square one.</summary>
    internal const double CameraShareSquare = 0.4;

    /// <summary>The width frames are read at to follow the action.</summary>
    private const int ReadWidth = 160;

    /// <summary>The player's camera in a stretch of the recording; null when there is no face that stays put.</summary>
    public static async Task<CameraBox?> FindCameraAsync(string video, MediaInfo info, double start, double end, CancellationToken ct)
    {
        if (!FaceDetector.IsSupported || info.Width <= 0 || info.Height <= 0)
            return null;
        // A few seconds from the middle of the stretch are enough: the camera doesn't move.
        double middle = (start + end) / 2, span = Math.Min(end - start, 8);
        var frames = await SpeakerFraming.FacesAsync(video, info, Math.Max(start, middle - span / 2), Math.Min(end, middle + span / 2), ct).ConfigureAwait(false);
        return FindCamera(frames);
    }

    /// <summary>
    /// The player's camera among the faces seen: a face in most frames (seven in ten), all but still (it wanders under a
    /// twentieth of the picture), and small (under a third of its height: a face filling the picture is a talk, not a
    /// game). Its box is the middle of where it was seen.
    /// </summary>
    internal static CameraBox? FindCamera(IReadOnlyList<List<SeenFace>> frames)
    {
        if (frames.Count < 4)
            return null;
        foreach (var track in SpeakerFraming.Tracks(frames).OrderByDescending(t => t.Seen.Count))
        {
            if (track.Seen.Count < frames.Count * 0.7)
                break;
            var seen = track.Seen.Values.ToList();
            static double Median(IEnumerable<double> values)
            {
                var sorted = values.OrderBy(v => v).ToList();
                return sorted[sorted.Count / 2];
            }
            double cx = Median(seen.Select(f => f.CentreX)), cy = Median(seen.Select(f => f.CentreY));
            double w = Median(seen.Select(f => f.Width)), h = Median(seen.Select(f => f.Height));
            double wander = seen.Max(f => Math.Max(Math.Abs(f.CentreX - cx), Math.Abs(f.CentreY - cy)));
            if (wander > 0.05 || h > 1 / 3.0 || h < 0.03)
                continue;
            return new CameraBox(cx - w / 2, cy - h / 2, w, h);
        }
        return null;
    }

    /// <summary>
    /// The part of the picture shown as the camera, in pixels, of the shape <paramref name="aspect"/> (width over
    /// height): the face and the head and shoulders around it (about three times the face's height), the face a little
    /// above the middle, kept inside the picture.
    /// </summary>
    internal static (int X, int Y, int Width, int Height) CameraCrop(CameraBox face, int width, int height, double aspect)
    {
        double h = Math.Min(height, face.Height * height * 2.8);
        double w = h * aspect;
        if (w > width)
        {
            w = width;
            h = w / aspect;
        }
        int cw = ToolSupport.Even(w), ch = ToolSupport.Even(h);
        double cx = face.CentreX * width, cy = face.CentreY * height + ch * 0.1;
        int x = (int)Math.Clamp(Math.Round(cx - cw / 2.0), 0, width - cw);
        int y = (int)Math.Clamp(Math.Round(cy - ch / 2.0), 0, height - ch);
        return (x, y, cw, ch);
    }

    /// <summary>
    /// Where the action is across a stretch, frame by frame (<see cref="SpeakerFraming.Rate"/> a second from its start):
    /// the middle of what changed (a share of the width) and how much did. The camera's part of the picture is left out.
    /// </summary>
    internal static async Task<List<(double Weight, double X)>> ActionAsync(string video, MediaInfo info, double start, double end, CameraBox? camera, CancellationToken ct)
    {
        int w = ReadWidth, h = Math.Max(2, (int)Math.Round(ReadWidth * info.Height / (double)info.Width / 2) * 2);
        // The camera's part, read in the frames' own size, with a margin: a face that nods is not the action.
        (int X0, int Y0, int X1, int Y1)? hidden = null;
        if (camera is not null)
        {
            var (cx, cy, cw, ch) = CameraCrop(camera, w, h, 1.6);
            hidden = (Math.Max(0, cx - 4), Math.Max(0, cy - 4), Math.Min(w, cx + cw + 4), Math.Min(h, cy + ch + 4));
        }
        var startInfo = new ProcessStartInfo(Ffmpeg.Exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", Inv(start), "-t", Inv(Math.Max(0.1, end - start)), "-i", video,
                     "-an", "-sn", "-dn", "-vf", $"fps={Inv(SpeakerFraming.Rate)},scale={w}:{h}:flags=area,format=gray", "-f", "rawvideo", "-" })
            startInfo.ArgumentList.Add(a);
        await using var run = await FfmpegRun.StartAsync(startInfo, ct).ConfigureAwait(false);
        var process = run.Process;
        _ = process.StandardError.ReadToEndAsync(ct);
        var stream = process.StandardOutput.BaseStream;
        var frame = new byte[w * h];
        var before = new byte[w * h];
        bool first = true;
        var found = new List<(double Weight, double X)>();
        var columns = new double[w];
        try
        {
            while (await ReadAsync(stream, frame, ct).ConfigureAwait(false))
            {
                if (!first)
                {
                    Array.Clear(columns);
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                        {
                            if (hidden is { } box && x >= box.X0 && x < box.X1 && y >= box.Y0 && y < box.Y1)
                                continue;
                            columns[x] += Math.Abs(frame[y * w + x] - before[y * w + x]);
                        }
                    found.Add(Middle(columns, h));
                }
                first = false;
                (frame, before) = (before, frame);
            }
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(); } catch (InvalidOperationException) { }
        }
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await run.FinishAsync().ConfigureAwait(false);
        // The first frame has none before it: as the one after.
        if (found.Count > 0)
            found.Insert(0, found[0]);
        return found;
    }

    /// <summary>The middle of the change across the columns (a share of the width), and how much changed (0 … 1).</summary>
    internal static (double Weight, double X) Middle(double[] columns, int height)
    {
        double sum = 0, moment = 0;
        for (int x = 0; x < columns.Length; x++)
        {
            sum += columns[x];
            moment += columns[x] * (x + 0.5);
        }
        return sum <= 0 ? (0, 0.5) : (sum / (255.0 * columns.Length * height), moment / sum / columns.Length);
    }

    /// <summary>
    /// The window's path over the game: towards where the action is (steadied over two seconds, and only part of the way
    /// from the middle, since a game's own view is centred on the player), still while that stays within the middle of
    /// the window, gliding when it leaves. A stretch where little moves keeps the window where it was.
    /// </summary>
    internal static List<CameraKey> Follow(IReadOnlyList<(double Weight, double X)> frames, double windowShare)
    {
        double half = windowShare / 2;
        if (frames.Count == 0 || half >= 0.5)
            return [new CameraKey(0, 0.5, true)];
        var keys = new List<CameraKey>();
        double camera = -1;
        double deadZone = windowShare * 0.2;
        for (int f = 0; f < frames.Count; f++)
        {
            // The weighted middle of the change around this frame (a second either side).
            double sum = 0, at = 0;
            for (int k = Math.Max(0, f - 4); k <= Math.Min(frames.Count - 1, f + 4); k++)
            {
                sum += frames[k].Weight;
                at += frames[k].Weight * frames[k].X;
            }
            if (sum < 0.002 * 9)
            {
                if (camera < 0)
                {
                    camera = 0.5;
                    keys.Add(new CameraKey(0, camera, true));
                }
                continue;
            }
            double middle = at / sum;
            double target = Math.Clamp(0.5 + (middle - 0.5) * 0.8, half, 1 - half);
            double t = f / SpeakerFraming.Rate;
            if (camera < 0)
            {
                camera = target;
                keys.Add(new CameraKey(0, camera, true));
            }
            else if (Math.Abs(target - camera) > deadZone)
            {
                camera = target;
                keys.Add(new CameraKey(t + 0.6, camera, false));
            }
        }
        return keys.Count == 0 ? [new CameraKey(0, 0.5, true)] : keys;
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

    private static string Inv(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
