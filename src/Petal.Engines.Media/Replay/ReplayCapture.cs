using System.Diagnostics;
using System.Globalization;
using Petal.Core.Util;

namespace Petal.Engines.Media.Replay;

/// <summary>How the screen is captured for Instant Replay.</summary>
/// <param name="Monitor">The screen's HMONITOR; 0 for the main one.</param>
/// <param name="Height">The picture's height (its width follows the screen's shape); 0 keeps the screen's own size.</param>
/// <param name="Fps">Pictures a second, at most (fewer while nothing on the screen moves).</param>
/// <param name="Hardware">The graphics card encodes; otherwise Windows' software encoder, from pictures in memory.</param>
/// <param name="Desktop">Captured by Desktop Duplication instead of Windows Graphics Capture: the main screen at its own size.</param>
public sealed record ReplayOptions(long Monitor, int Height, int Fps, bool Hardware, bool Cursor = true, bool Desktop = false)
{
    /// <summary>
    /// The bitrate for a picture of this size: about 0.13 bits a pixel at 60 a second, which keeps a game's motion
    /// clean with Windows' encoder, within 4 to 40 Mbit/s.
    /// </summary>
    public static int KbpsFor(int width, int height, int fps) =>
        (int)Math.Clamp((long)width * height * Math.Max(fps, 30) * 0.13 / 1000, 4000, 40000);

    /// <summary>The size kept for a screen of this size: its own, or this height at its shape, in even numbers.</summary>
    public static (int Width, int Height) SizeFor(int screenWidth, int screenHeight, int height)
    {
        if (height <= 0 || height >= screenHeight)
            return (screenWidth & ~1, screenHeight & ~1);
        int width = (int)Math.Round((double)screenWidth * height / screenHeight);
        return (width & ~1, height & ~1);
    }
}

/// <summary>
/// Instant Replay's capture: FFmpeg takes the screen (Windows Graphics Capture, or Desktop Duplication), the graphics
/// card encodes H.264, and an MPEG transport stream comes back through a pipe into a <see cref="ReplayVideoRing"/>
/// in memory. Nothing is written to disk until a clip is saved. Each picture's time is the wall clock since
/// <see cref="Started"/> (FFmpeg's <c>RTCTIME</c> and .NET's <see cref="DateTime.UtcNow"/> read the same precise
/// clock), so the sound, captured in DropWheel, lines up with it.
/// </summary>
public sealed class ReplayCapture : IDisposable
{
    private Process? _process;
    private Task? _reading;
    private volatile string _said = "";
    private volatile bool _stopping;

    public ReplayCapture(string ffmpeg, ReplayOptions options, int screenWidth, int screenHeight, double keepSeconds)
    {
        Ffmpeg = ffmpeg;
        Options = options;
        (Width, Height) = options.Desktop ? (screenWidth & ~1, screenHeight & ~1) : ReplayOptions.SizeFor(screenWidth, screenHeight, options.Height);
        Kbps = ReplayOptions.KbpsFor(Width, Height, options.Fps);
        Video = new ReplayVideoRing(keepSeconds);
    }

    public string Ffmpeg { get; }
    public ReplayOptions Options { get; }
    public int Width { get; }
    public int Height { get; }
    public int Kbps { get; }
    public ReplayVideoRing Video { get; }

    /// <summary>The wall clock when capture began, in microseconds since 1970.</summary>
    public long Started { get; private set; }

    /// <summary>Seconds since <see cref="Started"/> on the clock the pictures are timed by.</summary>
    public double Now => (UnixMicroseconds() - Started) / 1e6;

    public static long UnixMicroseconds() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    /// <summary>What FFmpeg said last, for when it stops by itself.</summary>
    public string Said => _said;

    /// <summary>FFmpeg ended without being asked: the screen went away, or the capture or the encoder failed.</summary>
    public event Action<ReplayCapture>? Ended;

    public bool Running => _process is { HasExited: false };

    /// <summary>The FFmpeg that keeps the moments, while it runs.</summary>
    public int? ProcessId => Running ? _process!.Id : null;

    /// <summary>The bytes a second the stream takes, for the memory it needs.</summary>
    public long BytesPerSecond => Kbps * 1000L / 8;

    internal static List<string> Arguments(ReplayOptions o, int width, int height, int kbps, long started)
    {
        var inv = CultureInfo.InvariantCulture;
        string source = o.Desktop
            ? $"ddagrab=output_idx=0:framerate={o.Fps}:draw_mouse={(o.Cursor ? 1 : 0)}"
            : string.Join(':', new[]
            {
                "gfxcapture=" + (o.Monitor != 0 ? $"hmonitor={o.Monitor.ToString(inv)}" : "monitor_idx=0"),
                $"max_framerate={o.Fps}",
                $"capture_cursor={(o.Cursor ? 1 : 0)}",
                "display_border=0",
                $"width={width}",
                $"height={height}",
                "resize_mode=scale_aspect",
            });
        // Each picture's time is the wall clock since the start, to the microsecond, in 90 kHz like the stream's own.
        string graph = $"{source},settb=1/90000,setpts=(RTCTIME-{started.ToString(inv)})/(TB*1000000)";
        if (!o.Hardware)
            graph += ",hwdownload,format=bgra";
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-copyts",
            "-f", "lavfi", "-i", graph,
            "-fps_mode", "passthrough", "-enc_time_base", "1/90000",
            "-c:v", "h264_mf", "-hw_encoding", o.Hardware ? "1" : "0", "-profile:v", "100",
            "-rate_control", "u_vbr", "-b:v", $"{kbps.ToString(inv)}k",
            // A key frame each second, so a clip starts at most a second before the moment asked for.
            "-g", o.Fps.ToString(inv),
            // Each picture back from the encoder as soon as it is made: Windows' encoders otherwise hold one until the
            // next comes, and on a still screen that may be minutes, with the moment the shortcut was pressed in it.
            "-flags", "+low_delay",
        };
        if (!o.Hardware)
            args.AddRange(["-compression_level", "0", "-pix_fmt", "nv12"]);
        args.AddRange(["-an", "-muxdelay", "0", "-muxpreload", "0", "-f", "mpegts", "-"]);
        return args;
    }

    /// <summary>Starts FFmpeg; false (with <see cref="Said"/>) when it can't start.</summary>
    public bool Start()
    {
        Started = UnixMicroseconds();
        var start = new ProcessStartInfo(Ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in Arguments(Options, Width, Height, Kbps, Started))
            start.ArgumentList.Add(arg);
        try
        {
            _process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _said = ex.Message;
            return false;
        }
        if (_process is null)
            return false;
        try
        {
            // Below the game: the encoding is the graphics card's; FFmpeg only passes pictures on.
            _process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        _process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                _said = e.Data;
        };
        _process.BeginErrorReadLine();
        var process = _process;
        _reading = Task.Run(() => Read(process));
        return true;
    }

    private void Read(Process process)
    {
        var buffer = new byte[ReplayVideoRing.PacketSize * 512];
        var stream = process.StandardOutput.BaseStream;
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                Video.Write(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        try
        {
            process.WaitForExit(2000);
        }
        catch (InvalidOperationException)
        {
        }
        if (!_stopping)
            Ended?.Invoke(this);
    }

    /// <summary>Stops FFmpeg; what was kept stays in <see cref="Video"/>.</summary>
    public void Stop()
    {
        _stopping = true;
        if (_process is { } process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
                process.WaitForExit(3000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        _reading?.Wait(3000);
    }

    public void Dispose()
    {
        Stop();
        _process?.Dispose();
        _process = null;
    }
}
