using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using NAudio.CoreAudioApi;
using Microsoft.Win32;
using NAudio.Wave;
using Petal.App.Input;
using Petal.App.Localization;
using Petal.App.Visuals;
using Petal.Core.Util;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Screen;

/// <summary>
/// Records an area of the screen (or a whole monitor) to an MP4 with the PC's sound and the microphone
/// if wanted, then opens the conversion wheel on it (to a GIF, smaller, trimmed...). The frame around the
/// area and the bar under it stay out of the video.
/// </summary>
internal static class ScreenRecorder
{
    private static RecordingSession? _session;

    public static bool IsBusy => _session is not null;

    public static bool IsRecording => _session?.Recording == true;

    public static string Folder => Settings.SavedPlaces.Folder(Settings.SavedKind.Recordings);

    public static void Toggle(Action<string, ScreenPoint>? openFiles)
    {
        if (_session is not null)
        {
            // While it saves, a second press must not throw the recording away.
            if (_session.Recording)
                _session.Stop();
            else if (!_session.Saving)
                _session.Cancel();
            return;
        }
        if (ToolLocator.Ffmpeg is null)
        {
            Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Fail(L.T("Can't record"), L.T("FFmpeg was not found. Install FFmpeg or place ffmpeg.exe in DropWheel's tools folder."));
            return;
        }
        Wheels.Screenshots.ChooseArea("Drag over the area to record · Enter records the whole screen · Esc cancels", true, (_, area) =>
        {
            // One recording at a time, whatever else was chosen meanwhile.
            if (_session is not null)
                return;
            var monitor = ScreenNative.Describe(MonitorFromPoint(new POINT { X = area.Left + area.Width / 2, Y = area.Top + area.Height / 2 }, 2));
            var session = new RecordingSession(Fit(area, monitor.Bounds), openFiles);
            _session = session;
            session.Ended += () =>
            {
                if (ReferenceEquals(_session, session))
                    _session = null;
            };
        });
    }

    /// <summary>The smallest side Windows' H.264 encoder takes (32 pixels it refuses).</summary>
    internal const int Smallest = 48;

    /// <summary>
    /// An area as the video needs it: even sides of at least <see cref="Smallest"/> pixels. An area made larger for
    /// that moves back onto its monitor when it would run off it.
    /// </summary>
    internal static RECT Fit(RECT area, RECT monitor)
    {
        int width = Math.Max(Smallest, area.Width & ~1);
        int height = Math.Max(Smallest, area.Height & ~1);
        int left = width > area.Width && area.Left + width > monitor.Right ? Math.Max(monitor.Left, monitor.Right - width) : area.Left;
        int top = height > area.Height && area.Top + height > monitor.Bottom ? Math.Max(monitor.Top, monitor.Bottom - height) : area.Top;
        return new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
    }

    /// <summary>
    /// Whether the graphics card's encoder is worth trying at this size. Cards refuse more than 4096 pixels a side and
    /// thin pictures (64 pixels and under were refused on the one measured); the limits differ from card to card, so
    /// a size that passes is still tried before the recording starts.
    /// </summary>
    internal static bool CardMayTake(int width, int height) => width is > 64 and <= 4096 && height is > 64 and <= 4096;

    /// <summary>Whether the graphics card's encoder takes frames of this size: three black ones, encoded as the recording would be.</summary>
    internal static async Task<bool> CardTakesAsync(int width, int height)
    {
        if (!CardMayTake(width, height) || ToolLocator.Ffmpeg is not { } ffmpeg || !await Petal.Engines.Media.MediaEncoders.HardwareH264Async())
            return false;
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in (string[])["-hide_banner", "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", $"color=c=black:s={width}x{height}:r=30", "-frames:v", "3",
                     .. Petal.Engines.Media.MediaEncoders.H264(20, hardware: true, fast: true), "-f", "null", "-"])
            start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return false;
            _ = process.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The start of a recording's folder in the temporary folder, while it is under way.</summary>
    internal const string WorkName = "Petal recording ";

    /// <summary>Held open in a recording's folder while it is under way; Windows deletes it when DropWheel ends, however it ends.</summary>
    internal const string InUse = "in-use.lock";

    /// <summary>Put in a recording's folder once it is saved or thrown away: nothing in it is wanted any more.</summary>
    internal const string Finished = "finished.mark";

    /// <summary>The folders a recording may go to, the chosen one first: when one can't be written to, the next.</summary>
    internal static IEnumerable<string> Folders() => new[]
    {
        Folder,
        Settings.SavedPlaces.Usual(Settings.SavedKind.Recordings),
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Screen Recordings"),
    }.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Writes a recording named <paramref name="name"/> into the first of <paramref name="folders"/> where it works:
    /// <paramref name="write"/> is given a free path there and says where it wrote (null when it couldn't).
    /// </summary>
    internal static async Task<string?> IntoFolderAsync(string name, Func<string, Task<string?>> write, IEnumerable<string>? folders = null)
    {
        foreach (var folder in folders ?? Folders())
        {
            try
            {
                Directory.CreateDirectory(folder);
                var output = Petal.Core.Jobs.OutputNaming.Unique(folder, name, "mp4");
                if (await write(output) is { } written)
                    return written;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                Log.Info($"A recording couldn't go to {folder}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>The video with its sound, or without when the sound can't be added; null when neither works.</summary>
    internal static async Task<string?> MuxAsync(string video, List<string> sounds, string output, Action? soundLost = null)
    {
        if (await Mux(video, sounds, output))
            return output;
        if (sounds.Count == 0 || !await Mux(video, [], output))
            return null;
        soundLost?.Invoke();
        return output;
    }

    /// <summary>Copies a finished video to where it is kept; false (and nothing half written left there) when it can't.</summary>
    internal static async Task<bool> CopyAsync(string from, string to)
    {
        try
        {
            await Task.Run(() => File.Copy(from, to, overwrite: false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info($"Copying a recording: {ex.Message}");
            try { File.Delete(to); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    /// <summary>
    /// The video with its sound (both mixed when there are two) into an MP4 that plays everywhere. A sound that stopped
    /// early is made up with silence, so the video is never cut to it.
    /// </summary>
    internal static async Task<bool> Mux(string video, List<string> sounds, string output)
    {
        if (ToolLocator.Ffmpeg is not { } ffmpeg)
            return false;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-i", video };
        // A WAV left by a recording that never ended has no length in its header: it is read to its end.
        foreach (var s in sounds)
            args.AddRange(["-ignore_length", "1", "-i", s]);
        // Mixed at their own levels (amix would halve each), with a limiter against the odd peak the two make together.
        if (sounds.Count == 2)
            args.AddRange(["-filter_complex", "[1:a][2:a]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,alimiter=limit=0.97:level=false,apad[a]", "-map", "0:v", "-map", "[a]"]);
        else if (sounds.Count == 1)
            args.AddRange(["-filter_complex", "[1:a]apad[a]", "-map", "0:v", "-map", "[a]"]);
        args.AddRange(["-c:v", "copy"]);
        if (sounds.Count > 0)
            args.AddRange([.. Petal.Engines.Media.MediaEncoders.Aac(160), "-shortest"]);
        args.AddRange(["-movflags", "+faststart", "-y", output]);
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return false;
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var said = await errors;
            if (process.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
                return true;
            Log.Info($"Making a recording's video: {said.Trim()}");
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
        try { File.Delete(output); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>
    /// Recordings DropWheel couldn't save before it closed (Windows shut down, DropWheel was ended, or saving failed): saved
    /// now into the recordings folder, each with a card. Folders of recordings that were saved or thrown away go.
    /// </summary>
    public static void Recover() => _ = Task.Run(async () =>
    {
        try
        {
            foreach (var path in await RecoverAsync(System.IO.Path.GetTempPath()))
                Application.Current?.Dispatcher.BeginInvoke(() => Hud.HudCard.ShowSaved("Recording saved", path, L.T("This recording was saved after DropWheel closed during it.")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Saving recordings left from before");
        }
    });

    internal static async Task<List<string>> RecoverAsync(string temp, IEnumerable<string>? folders = null)
    {
        var saved = new List<string>();
        if (ToolLocator.Ffmpeg is null || !Directory.Exists(temp))
            return saved;
        foreach (var work in Directory.EnumerateDirectories(temp, WorkName + "*").ToList())
        {
            // Under way in a DropWheel still running: not left behind.
            try
            {
                File.Delete(System.IO.Path.Combine(work, InUse));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var video = System.IO.Path.Combine(work, "video.mkv");
            if (!File.Exists(System.IO.Path.Combine(work, Finished)) && File.Exists(video) && new FileInfo(video).Length > 0)
            {
                var sounds = new[] { "system.wav", "mic.wav" }.Select(n => System.IO.Path.Combine(work, n)).Where(p => File.Exists(p) && new FileInfo(p).Length > 1024).ToList();
                var stamp = File.GetLastWriteTime(video).ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture);
                var output = await IntoFolderAsync($"Recording {stamp}", o => MuxAsync(video, sounds, o), folders);
                if (output is null)
                    continue;
                var camera = System.IO.Path.Combine(work, "camera.mkv");
                if (File.Exists(camera) && new FileInfo(camera).Length > 0)
                    await IntoFolderAsync($"Recording {stamp} camera", o => MuxAsync(camera, [], o), folders);
                saved.Add(output);
            }
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"A recording's folder stays for now: {ex.Message}");
            }
        }
        return saved;
    }
}

/// <summary>One recording: the frame, the bar, the frames sent to FFmpeg and the sound written beside them.</summary>
internal sealed class RecordingSession
{
    private readonly RECT _area;
    private readonly Action<string, ScreenPoint>? _openFiles;
    private readonly MonitorWindow _frame;
    private readonly RecordBar _bar;
    private readonly string _work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), ScreenRecorder.WorkName + Guid.NewGuid().ToString("N")[..8]);
    private Process? _ffmpeg;
    private Thread? _grabber;
    private volatile bool _stopping, _cancelled;
    private readonly List<AudioTrack> _tracks = [];
    private readonly Dictionary<AudioTrack, string> _trackProblems = [];
    // Named among the things DropWheel asks about before it closes, from the first frame to the saved file.
    private IDisposable? _running;
    // Held open while the recording is under way (see ScreenRecorder.InUse).
    private FileStream? _inUse;
    private Task? _saving;
    // FFmpeg's last word, for the log when the video breaks off.
    private volatile string? _ffmpegSaid;
    private volatile bool _broke, _suspended;
    private TimeSpan? _suspendedAt;
    private readonly Stopwatch _clock = new();
    private bool _showedClicks;
    private int _fps = 30;

    /// <summary>Whether the graphics card's encoder takes frames of this area's size, found out before the recording starts.</summary>
    private readonly Task<bool> _hardwareProbe = Task.FromResult(false);

    /// <summary>The recording goes to the graphics card's encoder when it is asked for and works, else to Windows' quickest.</summary>
    private bool _hardware => Settings.SettingsStore.Current.Conversion.HardwareVideoEncoding && _hardwareProbe.IsCompletedSuccessfully && _hardwareProbe.Result;
    private string? _warning;
    // For polishing: the pointer in every frame, and the clicks, in the recording's pixels.
    private bool _polish;
    private readonly List<Petal.Core.Imaging.CursorSample> _cursor = [];
    private readonly List<Petal.Core.Imaging.ClickSample> _clicks = [];
    private Action<int, ScreenPoint>? _onClick;
    // The webcam: its picture, its bubble on the screen, its own video and where the bubble was.
    private CameraFeed? _feed;
    private CameraBubble? _bubble;
    private CameraTrack? _cameraTrack;
    private bool _cameraStarting, _cameraWanted;
    private readonly List<BubbleSample> _places = [];
    // A cinematic recording: what happened besides the pictures, and the studio project it becomes.
    private Studio.StudioCapture? _studio;
    private string? _studioFolder;
    private readonly double _scale;
    private bool _closed;

    public event Action? Ended;

    public bool Recording { get; private set; }

    public bool Saving => _stopping && !Recording;

    public TimeSpan Elapsed => _clock.Elapsed;

    public RecordingSession(RECT area, Action<string, ScreenPoint>? openFiles)
    {
        _area = area;
        _openFiles = openFiles;
        // A card that refuses this size would end the recording at its first frame; Windows' own encoder takes any.
        if (Settings.SettingsStore.Current.Conversion.HardwareVideoEncoding)
            _hardwareProbe = ScreenRecorder.CardTakesAsync(area.Width, area.Height);
        var monitor = ScreenNative.Describe(MonitorFromPoint(new POINT { X = area.Left + area.Width / 2, Y = area.Top + area.Height / 2 }, 2));
        _scale = monitor.Scale;
        _frame = new MonitorWindow(monitor.Bounds, clickThrough: true, noActivate: true, hideFromCapture: true) { Title = L.T("Screen Recording") };
        var canvas = new Canvas();
        _frame.Content = canvas;
        _frame.Loaded += (_, _) =>
        {
            var topLeft = _frame.ToLocal(new ScreenPoint(area.Left, area.Top));
            var bottomRight = _frame.ToLocal(new ScreenPoint(area.Right, area.Bottom));
            var rect = new Rect(topLeft, bottomRight);
            // Dim around the area, and a line just outside it.
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, _frame.ActualWidth, _frame.ActualHeight)), new RectangleGeometry(rect)),
                Fill = new SolidColorBrush(Color.FromArgb(0x50, 0, 0, 0)),
            });
            var line = new Rectangle { Width = rect.Width + 4, Height = rect.Height + 4, Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), StrokeThickness = 2, StrokeDashArray = [5, 3] };
            Canvas.SetLeft(line, rect.X - 2);
            Canvas.SetTop(line, rect.Y - 2);
            canvas.Children.Add(line);
        };
        _frame.Show();
        _bar = new RecordBar(this);
        _bar.Show();
        _bar.PlaceNear(area, monitor);
        // Whatever else opens and closes, the way to stop is there until it is used.
        KeepOnTop.CloseOnlyWhen(_bar, () => _closed);
        KeepOnTop.Start(_bar, () => _bubble is null ? [_frame] : [_frame, _bubble], () => _bar.PlaceNear(area, monitor));
        if (Settings.SettingsStore.Current.RecordCamera)
            _ = SetCameraAsync(true);
    }

    public bool CameraOn => _feed is not null || _cameraStarting && _cameraWanted;

    /// <summary>Shows or hides the camera's bubble before recording; false when the camera can't be used.</summary>
    public async Task<bool> SetCameraAsync(bool on)
    {
        _cameraWanted = on;
        if (!on)
        {
            StopCamera();
            return false;
        }
        if (_feed is not null || _cameraStarting)
            return true;
        // (A start still under way picks up the wish to have the camera again.)
        _cameraStarting = true;
        CameraFeed? feed;
        string? problem;
        try
        {
            (feed, problem) = await CameraFeed.StartAsync();
        }
        catch (Exception ex)
        {
            // Whatever the camera's driver throws, the recording goes on without it.
            Log.Error(ex, "Starting the camera");
            (feed, problem) = (null, L.T("The camera may be in use by another app."));
        }
        finally
        {
            _cameraStarting = false;
        }
        if (feed is null)
        {
            _bar.ShowCamera(false);
            Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Fail(L.T("The camera couldn't be started"), problem ?? "");
            return false;
        }
        // The recording began (or ended), or the camera was switched off again, while it was starting.
        if (_stopping || Recording || !_cameraWanted)
        {
            feed.Dispose();
            return false;
        }
        _feed = feed;
        _bubble = new CameraBubble(feed, _area);
        _bubble.Moved += () =>
        {
            if (Recording && _bubble is not null)
                lock (_places)
                    _places.Add(_bubble.Sample(_clock.Elapsed.TotalSeconds));
        };
        _bubble.Show();
        return true;
    }

    private void StopCamera()
    {
        _bubble?.Close();
        _bubble = null;
        _feed?.Dispose();
        _feed = null;
    }

    // ---------- the steps ----------

    /// <summary>3, 2, 1 in the middle of the area, then recording.</summary>
    public async void Begin()
    {
        _bar.Counting();
        var canvas = (Canvas)_frame.Content;
        var middle = _frame.ToLocal(new ScreenPoint(_area.Left + _area.Width / 2, _area.Top + _area.Height / 2));
        foreach (var n in new[] { "3", "2", "1" })
        {
            var number = new TextBlock { Text = n, FontFamily = UiFonts.Display, FontWeight = FontWeights.Bold, FontSize = 96, Foreground = Brushes.White, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 0, Opacity = 0.8 } };
            number.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(number, middle.X - number.DesiredSize.Width / 2);
            Canvas.SetTop(number, middle.Y - number.DesiredSize.Height / 2);
            canvas.Children.Add(number);
            number.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(800)));
            await Task.Delay(850);
            canvas.Children.Remove(number);
            if (_stopping)
                return;
        }
        // A camera still waking up gets a few more seconds, rather than a recording without it.
        for (int i = 0; i < 50 && _cameraStarting && !_stopping; i++)
            await Task.Delay(100);
        if (_stopping)
            return;
        Start();
    }

    private void Start()
    {
        try
        {
            Directory.CreateDirectory(_work);
            _inUse = new FileStream(System.IO.Path.Combine(_work, ScreenRecorder.InUse), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(ex.Message);
            return;
        }
        var settings = Settings.SettingsStore.Current;
        _fps = (long)_area.Width * _area.Height > 1920L * 1080 ? 24 : 30;
        var start = new ProcessStartInfo(ToolLocator.Ffmpeg!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in (string[])
        [
            "-hide_banner", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{_area.Width}x{_area.Height}", "-framerate", _fps.ToString(),
            "-i", "-", .. Petal.Engines.Media.MediaEncoders.H264(20, _hardware, fast: true), "-y", System.IO.Path.Combine(_work, "video.mkv"),
        ])
            start.ArgumentList.Add(arg);
        try
        {
            _ffmpeg = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Fail(ex.Message);
            return;
        }
        if (_ffmpeg is null)
        {
            Fail(L.T("FFmpeg didn't start."));
            return;
        }
        _ffmpeg.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                _ffmpegSaid = e.Data;
        };
        _ffmpeg.BeginErrorReadLine();
        if (settings.RecordSystemSound)
            AddTrack(() => new WasapiLoopbackCapture(), "system.wav", L.T("The PC's sound couldn't be recorded."));
        if (settings.RecordMicrophone)
            AddTrack(() => new WasapiCapture(), "mic.wav", L.T("The microphone couldn't be recorded."));
        if (settings.RecordShowsClicks && !InputVisualizer.IsOn && !settings.RecordPolish)
        {
            InputVisualizer.Toggle();
            _showedClicks = true;
        }
        _polish = settings.RecordPolish;
        if (_polish && GlobalInputHook.Current is { } hook)
        {
            _onClick = (button, at) =>
            {
                if (at.X < _area.Left || at.X >= _area.Right || at.Y < _area.Top || at.Y >= _area.Bottom)
                    return;
                lock (_clicks)
                    _clicks.Add(new Petal.Core.Imaging.ClickSample(_clock.Elapsed.TotalSeconds, at.X - _area.Left, at.Y - _area.Top, button));
            };
            hook.ButtonPressed += _onClick;
        }
        if (_feed is not null && _bubble is not null)
        {
            _cameraTrack = new CameraTrack(_feed, _clock, _fps, System.IO.Path.Combine(_work, "camera.mkv"));
            if (_cameraTrack.Start())
            {
                _places.Add(_bubble.Sample(0));
            }
            else
            {
                _cameraTrack = null;
                _warning ??= L.T("The camera couldn't be added; the recording is saved without it.");
            }
        }
        if (_polish)
        {
            try
            {
                _studioFolder = Petal.Core.Recording.StudioLibrary.NewFolder();
                _studio = new Studio.StudioCapture(_area, _clock, _studioFolder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"No studio folder, so the recording is polished as before: {ex.Message}");
            }
        }
        Recording = true;
        _running = Util.RunningWork.Begin(L.T("Screen Recording"), StopAsync, Rescue);
        SystemEvents.PowerModeChanged += OnPower;
        _clock.Start();
        _studio?.Start();
        foreach (var track in _tracks)
            if (!track.Start())
                _warning = _trackProblems[track];
        _grabber = new Thread(Grab) { IsBackground = true, Name = "Petal screen recording", Priority = ThreadPriority.AboveNormal };
        _grabber.Start();
        _bar.Recording();
    }

    private void AddTrack(Func<IWaveIn> make, string name, string problem)
    {
        try
        {
            var track = new AudioTrack(make(), System.IO.Path.Combine(_work, name), make, name == "mic.wav" ? DataFlow.Capture : DataFlow.Render);
            _tracks.Add(track);
            _trackProblems[track] = problem;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Log.Info($"No {name}: {ex.Message}");
            _warning = problem;
        }
    }

    /// <summary>
    /// The PC going to sleep ends the recording where it is: the clock would count the hours asleep, and the video
    /// would wait behind a still picture that long.
    /// </summary>
    private void OnPower(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Suspend || !Recording || _suspended)
            return;
        _suspendedAt = _clock.Elapsed;
        _suspended = true;
        _warning = L.F("The recording ended at {0}, when the PC went to sleep.", Format(_suspendedAt.Value));
        Application.Current?.Dispatcher.BeginInvoke(Stop);
    }

    private static string Format(TimeSpan time) => time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Windows is ending the session and gives a second or two: the sound files are closed and FFmpeg's input ended, so
    /// that what was recorded plays and is saved the next time DropWheel starts.
    /// </summary>
    private void Rescue()
    {
        _stopping = true;
        StopTracks(_suspendedAt ?? _clock.Elapsed);
        try { _ffmpeg?.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        _grabber?.Join(1000);
        try { _ffmpeg?.WaitForExit(1000); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Stops every sound track, whatever one of them throws, so none stays listening.</summary>
    private void StopTracks(TimeSpan length)
    {
        foreach (var track in _tracks)
        {
            try
            {
                track.Stop(length);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Stopping {track.Path}");
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;

    /// <summary>
    /// Frames at a steady rate; when the PC falls behind, the last frame is sent again so the video keeps time with the
    /// sound. They go to FFmpeg through a pipe of their own, which holds them while FFmpeg starts its encoder.
    /// </summary>
    private void Grab()
    {
        // Neither the PC nor its screen goes to sleep while it is being recorded; this thread holds the wish until it ends.
        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
        try
        {
            GrabFrames();
        }
        finally
        {
            SetThreadExecutionState(ES_CONTINUOUS);
        }
    }

    private void GrabFrames()
    {
        // Polished recordings draw a smoother pointer of their own later, so the real one stays out.
        using var grabber = new FrameGrabber(_area, drawCursor: !_polish);
        // FFmpeg going away ends the frames; Stop reports it.
        using var pipe = new FramePipe(_ffmpeg!.StandardInput.BaseStream, _area.Width * _area.Height * 4, _fps, "Petal screen frames to FFmpeg");
        FramePipe.Fill grab = into =>
        {
            grabber.Grab(into);
            return true;
        };
        FramePace.Run(_clock, _fps, () => _stopping || _suspended || pipe.Broken,
            take: _ =>
            {
                pipe.Send(grab);
                _cursor.Add(grabber.Cursor);
                return true;
            },
            again: () =>
            {
                pipe.Again();
                _cursor.Add(grabber.Cursor);
            });
        // FFmpeg went away in the middle (its encoder failed, the disk filled): the recording ends now, and says so.
        if (pipe.Broken && !_stopping && !_cancelled)
        {
            _broke = true;
            Application.Current?.Dispatcher.BeginInvoke(Stop);
        }
        // Saved, every frame goes into FFmpeg first; thrown away, the rest are let go.
        if (!_cancelled && !pipe.Finish(TimeSpan.FromSeconds(30)))
            _broke = true;
    }

    public void Stop() => _ = StopAsync();

    /// <summary>Ends the recording and saves it; the same task for every call once saving has begun.</summary>
    public Task StopAsync()
    {
        if (_saving is not null)
            return _saving;
        if (!Recording || _stopping && !_suspended)
            return Task.CompletedTask;
        _saving = SaveAsync();
        return _saving;
    }

    private async Task SaveAsync()
    {
        _stopping = true;
        Recording = false;
        try
        {
            _bar.Saving();
            var elapsed = _suspendedAt ?? _clock.Elapsed;
            _clock.Stop();
            await SaveAsync(elapsed);
        }
        catch (Exception ex)
        {
            // Whatever went wrong, the session ends, and what was recorded stays where it is to be saved later.
            Log.Error(ex, "Saving a recording");
            Close();
            Keep(L.T("Something went wrong. The activity log has the details."));
        }
        finally
        {
            SystemEvents.PowerModeChanged -= OnPower;
            _running?.Dispose();
            _running = null;
        }
    }

    private async Task SaveAsync(TimeSpan elapsed)
    {
        StopTracks(elapsed);
        try { _studio?.Stop(); } catch (Exception ex) { Log.Error(ex, "Stopping the studio's capture"); }
        // Frames still waiting for FFmpeg (a recording stopped while its encoder was starting) go in first.
        await Task.Run(() => _grabber?.Join(TimeSpan.FromSeconds(35)));
        try { _ffmpeg?.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        if (_ffmpeg is not null)
        {
            await _ffmpeg.WaitForExitAsync();
            if (_ffmpeg.ExitCode != 0)
                _broke = true;
        }
        if (_broke)
        {
            Log.Info($"A recording's video broke off: {_ffmpegSaid}");
            _warning = L.F("The video stopped at {0}: it couldn't be written any further.", Format(TimeSpan.FromSeconds(_cursor.Count / (double)_fps)));
        }
        if (_cameraTrack is not null)
            await _cameraTrack.StopAsync();
        if (_showedClicks && InputVisualizer.IsOn)
            InputVisualizer.Toggle();
        StopListening();
        var video = System.IO.Path.Combine(_work, "video.mkv");
        if (!File.Exists(video) || new FileInfo(video).Length == 0)
        {
            Fail(L.T("The video couldn't be made."));
            return;
        }
        foreach (var track in _tracks.Where(t => t.Failed))
            _warning ??= _trackProblems[track];
        if (_tracks.Any(t => t.Switched))
            _warning ??= L.T(AudioTrack.SwitchedNote);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture);
        var name = $"Recording {stamp}";
        var sounds = _tracks.Where(t => t.HasSound).Select(t => t.Path).ToList();
        CameraOverlay? webcam = null;
        if (_cameraTrack is { HasPictures: true } && File.Exists(_cameraTrack.Path) && new FileInfo(_cameraTrack.Path).Length > 0)
        {
            lock (_places)
                webcam = new CameraOverlay(_cameraTrack.Path, CameraFeed.Side, [.. _places]);
        }
        else if (_cameraTrack is not null)
        {
            _warning ??= L.T("The camera sent no picture, so the recording has none.");
        }
        // Cinematic: the recording becomes a studio project and opens in the studio.
        if (_polish && _studio is not null)
        {
            Close();
            if (await StudioAsync(video, sounds, webcam))
            {
                Cleanup();
                return;
            }
            // The studio couldn't be made ready: the recording is kept as it was.
            _polish = false;
            _warning ??= L.T("The studio couldn't open this recording; it is saved as it was.");
        }
        // Polished or with the camera: the plain recording goes beside the work files first, and the finished one is drawn from it.
        bool render = _polish || webcam is not null;
        bool soundLost = false;
        string? output;
        if (!render)
        {
            output = await ScreenRecorder.IntoFolderAsync(name, o => ScreenRecorder.MuxAsync(video, sounds, o, () => soundLost = true));
            Close();
        }
        else
        {
            var plain = await ScreenRecorder.MuxAsync(video, sounds, System.IO.Path.Combine(_work, "plain.mp4"), () => soundLost = true);
            Close();
            output = plain is null ? null : await RenderAsync(plain, name, webcam);
        }
        if (soundLost)
        {
            // Its sound is kept beside it, as recorded.
            _warning = L.T("The sound couldn't be added to the video; it is saved beside it.");
            if (output is not null)
                foreach (var sound in sounds)
                    await ScreenRecorder.CopyAsync(sound, System.IO.Path.ChangeExtension(output, null) + " " + System.IO.Path.GetFileName(sound));
        }
        if (output is null)
        {
            Keep(L.T("The video couldn't be made."));
            return;
        }
        Cleanup();
        var middle = new ScreenPoint(_area.Left + _area.Width / 2, _area.Top + _area.Height / 2);
        // Where the video is, with buttons to show it in its folder or play it.
        Hud.HudCard.ShowSaved("Recording saved", output, _warning);
        _openFiles?.Invoke(output, middle);
    }

    /// <summary>The plain recording polished or with the camera's bubble, kept as it was when that can't be done; where it went.</summary>
    private async Task<string?> RenderAsync(string plain, string name, CameraOverlay? webcam)
    {
        var polishing = _polish
            ? Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), L.T("Polishing the recording…"), L.T("Zooming in on the clicks and smoothing the pointer"))
            : Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), L.T("Adding the camera…"), L.T("Putting the camera's bubble into the recording"));
        try
        {
            polishing.SetProgress(0);
            List<Petal.Core.Imaging.ClickSample> clicks;
            lock (_clicks)
                clicks = [.. _clicks];
            var progress = new Progress<double>(p => polishing.SetProgress(p));
            var options = _polish ? PolishOptions.FromSettings() : PolishOptions.Plain;
            // Drawn beside the work files and moved when whole, so nothing half made is left where recordings are kept.
            var drawn = System.IO.Path.Combine(_work, "finished.mp4");
            bool polished = await RecordingPolish.RenderAsync(plain, drawn, _area.Width, _area.Height, _fps, _cursor, clicks, options, progress, CancellationToken.None, webcam);
            if (!polished)
                _warning ??= _polish ? L.T("The recording couldn't be polished; it is saved as it was.") : L.T("The camera couldn't be added; the recording is saved without it.");
            var from = polished ? drawn : plain;
            return await ScreenRecorder.IntoFolderAsync(name, async o => await ScreenRecorder.CopyAsync(from, o) ? o : null);
        }
        finally
        {
            polishing.Close();
        }
    }

    /// <summary>
    /// Saving failed: what was recorded stays in its folder, which the card opens, and is offered again the next time
    /// DropWheel starts.
    /// </summary>
    private void Keep(string why)
    {
        Cleanup(keep: true);
        var folder = _work;
        Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Fail(L.T("Recording not saved"),
            why + " " + L.T("What was recorded is kept; click to see it."),
            () => { try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false }); } catch (System.ComponentModel.Win32Exception) { } });
    }

    /// <summary>
    /// The recording as a studio project: the screen with its sound mixed (to play while editing), each sound apart
    /// (to be cleaned and mixed again when saving), the camera, and what happened while recording; then the studio.
    /// </summary>
    private async Task<bool> StudioAsync(string video, List<string> sounds, CameraOverlay? webcam)
    {
        var folder = _studioFolder!;
        var card = Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), L.T("Getting the studio ready…"), L.T("Planning the zooms on your clicks and typing"));
        try
        {
            var screen = System.IO.Path.Combine(folder, "screen.mp4");
            if (await ScreenRecorder.MuxAsync(video, sounds, screen) is null)
                return false;
            var project = new Petal.Core.Recording.StudioProject
            {
                Folder = folder,
                Video = "screen.mp4",
                Width = _area.Width,
                Height = _area.Height,
                Fps = _fps,
                Duration = _cursor.Count / (double)_fps,
                PixelScale = _scale,
                HasPointer = true,
                Pointer = _studio!.Pointer,
                Keys = _studio.Keys,
                Typing = _studio.Typing,
                Shapes = _studio.Shapes,
            };
            lock (_clicks)
                project.Clicks = [.. _clicks];
            foreach (var track in _tracks.Where(t => t.HasSound))
            {
                bool voice = System.IO.Path.GetFileName(track.Path) == "mic.wav";
                var name = voice ? "microphone.flac" : "system.flac";
                if (await Ffmpeg("-i", track.Path, "-c:a", "flac", "-y", System.IO.Path.Combine(folder, name)))
                {
                    if (voice)
                        project.Microphone = name;
                    else
                        project.SystemSound = name;
                }
            }
            if (webcam is not null && await Ffmpeg("-i", webcam.Video, "-c", "copy", "-y", System.IO.Path.Combine(folder, "camera.mp4")))
            {
                project.Camera = "camera.mp4";
                project.CameraSide = webcam.Side;
                project.CameraPlaces = webcam.Places.Select(p => new Petal.Core.Recording.CameraPlace(p.Time, p.X, p.Y, p.Diameter)).ToList();
            }
            project.Edit = project.Automatic(Studio.StudioSettings.Look, Studio.StudioSettings.Output, Studio.StudioSettings.Zoom);
            project.Save();
            Petal.Core.Recording.StudioLibrary.Prune(folder);
            Studio.StudioWindow.Open(project, _openFiles);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Making the studio project");
            return false;
        }
        finally
        {
            card.Dismiss();
        }
    }

    private static async Task<bool> Ffmpeg(params string[] args)
    {
        var start = new ProcessStartInfo(ToolLocator.Ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error" }.Concat(args))
            start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return false;
            await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public void Cancel()
    {
        _cancelled = true;
        _stopping = true;
        Recording = false;
        SystemEvents.PowerModeChanged -= OnPower;
        _running?.Dispose();
        _running = null;
        StopTracks(_clock.Elapsed);
        _grabber?.Join(2000);
        _cameraTrack?.Kill();
        try { _studio?.Stop(); } catch (Exception ex) { Log.Error(ex, "Stopping the studio's capture"); }
        try
        {
            _ffmpeg?.StandardInput.Close();
            if (_ffmpeg is { HasExited: false })
                _ffmpeg.Kill();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        if (_showedClicks && InputVisualizer.IsOn)
            InputVisualizer.Toggle();
        StopListening();
        Close();
        Cleanup();
    }

    private void StopListening()
    {
        if (_onClick is not null && GlobalInputHook.Current is { } hook)
            hook.ButtonPressed -= _onClick;
        _onClick = null;
    }

    private void Fail(string why)
    {
        Cancel();
        Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Fail(L.T("Can't record"), why);
    }

    private void Close()
    {
        if (_closed)
            return;
        _closed = true;
        StopCamera();
        _frame.Close();
        _bar.Close();
        Ended?.Invoke();
        Ended = null;
    }

    /// <summary>Lets go of the files; deletes them unless <paramref name="keep"/>, when they wait to be saved later.</summary>
    private void Cleanup(bool keep = false)
    {
        foreach (var track in _tracks)
        {
            try
            {
                track.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
            {
                Log.Info($"Closing {track.Path}: {ex.Message}");
            }
        }
        _ffmpeg?.Dispose();
        _cameraTrack?.Dispose();
        _inUse?.Dispose();
        _inUse = null;
        if (keep)
            return;
        // Not to be saved again, should the folder outlast the attempts below.
        try
        {
            if (Directory.Exists(_work))
                File.WriteAllBytes(System.IO.Path.Combine(_work, ScreenRecorder.Finished), []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        // FFmpeg may still hold the files for a moment.
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    if (Directory.Exists(_work))
                        Directory.Delete(_work, true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(500);
                }
            }
        });
    }
}

/// <summary>Copies an area of the screen with the pointer drawn on it, reusing its bitmap frame after frame.</summary>
internal sealed unsafe class FrameGrabber : IDisposable
{
    private readonly RECT _area;
    private readonly IntPtr _screen, _memory, _dib, _old, _bits;
    private readonly int _size;

    private readonly bool _drawCursor;

    /// <summary>Where the pointer was in the frame grabbed last, in the area's pixels.</summary>
    public Petal.Core.Imaging.CursorSample Cursor { get; private set; }

    public FrameGrabber(RECT area, bool drawCursor = true)
    {
        _area = area;
        _drawCursor = drawCursor;
        _screen = GetDC(IntPtr.Zero);
        _memory = CreateCompatibleDC(_screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = area.Width,
            biHeight = -area.Height,
            biPlanes = 1,
            biBitCount = 32,
        };
        _dib = CreateDIBSection(_screen, ref header, 0, out _bits, IntPtr.Zero, 0);
        _old = SelectObject(_memory, _dib);
        _size = area.Width * area.Height * 4;
    }

    /// <summary>The area now into <paramref name="into"/>: BGRA, four bytes a pixel, the top row first.</summary>
    public void Grab(Span<byte> into)
    {
        BitBlt(_memory, 0, 0, _area.Width, _area.Height, _screen, _area.Left, _area.Top, SRCCOPY | CAPTUREBLT);
        var info = new ScreenNative.CURSORINFO { cbSize = Marshal.SizeOf<ScreenNative.CURSORINFO>() };
        bool showing = ScreenNative.GetCursorInfo(ref info) && (info.flags & ScreenNative.CURSOR_SHOWING) != 0;
        Cursor = new Petal.Core.Imaging.CursorSample(info.ptScreenPos.X - _area.Left, info.ptScreenPos.Y - _area.Top,
            showing && info.ptScreenPos.X >= _area.Left && info.ptScreenPos.X < _area.Right && info.ptScreenPos.Y >= _area.Top && info.ptScreenPos.Y < _area.Bottom);
        if (_drawCursor && showing && ScreenNative.GetIconInfo(info.hCursor, out var icon))
        {
            ScreenNative.DrawIconEx(_memory, info.ptScreenPos.X - _area.Left - icon.xHotspot, info.ptScreenPos.Y - _area.Top - icon.yHotspot, info.hCursor, 0, 0, 0, IntPtr.Zero, ScreenNative.DI_NORMAL);
            if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);
            if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
        }
        new ReadOnlySpan<byte>((void*)_bits, _size).CopyTo(into);
    }

    public void Dispose()
    {
        SelectObject(_memory, _old);
        if (_dib != IntPtr.Zero)
            DeleteObject(_dib);
        DeleteDC(_memory);
        ReleaseDC(IntPtr.Zero, _screen);
    }
}

/// <summary>
/// Sound written to a WAV as it comes. Windows sends nothing while the PC is silent, so the gaps are filled
/// with silence to keep the sound in time with the video.
/// </summary>
internal sealed class AudioTrack : IDisposable
{
    private IWaveIn _input;
    private readonly Func<IWaveIn>? _reopen;
    private readonly DefaultDeviceWatch? _watch;
    private SoundConverter? _convert;
    private int _switching;
    private readonly object _lock = new();
    private readonly Stopwatch _clock = new();
    private WaveFileWriter? _writer;
    private long _bytes;
    private bool _heard;
    private volatile bool _stopped;

    /// <param name="reopen">
    /// Opens the default device again: when the one recording goes away (a headset unplugged) or Windows makes another the
    /// default (headphones connected), the sound goes on from it, made like the file's, after a moment's silence.
    /// </param>
    /// <param name="follow">Which default to follow: the PC's sound (Render) or the microphone (Capture).</param>
    public AudioTrack(IWaveIn input, string path, Func<IWaveIn>? reopen = null, DataFlow? follow = null)
        : this(input, path, new WaveFileWriterOptions { EnableRf64 = true }, reopen, follow)
    {
    }

    /// <param name="options">How the WAV is written; past 4 GB (three hours of a PC's sound) it must become RF64.</param>
    internal AudioTrack(IWaveIn input, string path, WaveFileWriterOptions options, Func<IWaveIn>? reopen = null, DataFlow? follow = null)
    {
        _input = input;
        _reopen = reopen;
        Path = path;
        _writer = new WaveFileWriter(path, input.WaveFormat, options);
        input.DataAvailable += OnData;
        input.RecordingStopped += OnStopped;
        if (reopen is not null && follow is { } flow)
        {
            try
            {
                _watch = new DefaultDeviceWatch(flow, () => SwitchLater(lost: false));
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                Log.Info($"Not following the default device for {path}: {ex.Message}");
            }
        }
    }

    /// <summary>How long after a device goes away it is looked for again, and between tries (shorter in tests).</summary>
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The sound went on from another device (its own went away, or Windows changed the default).</summary>
    public bool Switched { get; private set; }

    /// <summary>What the finished card says when <see cref="Switched"/>: a moment of silence where the device changed.</summary>
    public const string SwitchedNote = "The sound changed to another device on the way, with a moment of silence there.";

    public string Path { get; }

    /// <summary>Something was written (an empty file would break the mix).</summary>
    public bool HasSound => _heard && File.Exists(Path);

    /// <summary>Some of the sound is missing: it couldn't be started, the device went away, or the file couldn't be written.</summary>
    public bool Failed { get; private set; }

    /// <summary>Starts listening; false when the device refuses (Windows' privacy settings, another app holding it).</summary>
    public bool Start()
    {
        _clock.Start();
        try
        {
            _input.StartRecording();
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Log.Info($"No sound for {Path}: {ex.Message}");
            Failed = true;
            lock (_lock)
                Close();
            return false;
        }
    }

    /// <summary>
    /// The device stopped by itself (a headset unplugged): what came before is kept, and the sound goes on from the default
    /// device when there is one to open; otherwise the rest is silence.
    /// </summary>
    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopped || !ReferenceEquals(sender, _input))
            return;
        Log.Info($"The sound for {Path} stopped: {e.Exception?.Message}");
        if (_reopen is null)
            Failed = true;
        else
            SwitchLater(lost: true);
    }

    /// <summary>Opens the default device and goes on from it, trying for a few seconds (Windows takes a moment to choose one).</summary>
    /// <param name="lost">Its device went away; otherwise Windows made another the default.</param>
    private void SwitchLater(bool lost)
    {
        if (_reopen is null || _stopped || Interlocked.Exchange(ref _switching, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < 10 && !_stopped; attempt++)
                {
                    await Task.Delay(RetryAfter);
                    if (TrySwitch(lost))
                        return;
                }
                if (!_stopped)
                {
                    Failed = true;
                    Log.Info($"No device to go on with for {Path}");
                }
            }
            finally
            {
                Volatile.Write(ref _switching, 0);
            }
        });
    }

    private bool TrySwitch(bool lost)
    {
        IWaveIn? input = null;
        IWaveIn old;
        try
        {
            input = _reopen!();
            lock (_lock)
            {
                if (_stopped || _writer is null)
                {
                    input.Dispose();
                    return true;
                }
                old = _input;
                old.DataAvailable -= OnData;
                old.RecordingStopped -= OnStopped;
                _convert = SoundConverter.Same(input.WaveFormat, _writer.WaveFormat) ? null : new SoundConverter(input.WaveFormat, _writer.WaveFormat);
                _input = input;
                input.DataAvailable += OnData;
                input.RecordingStopped += OnStopped;
                // Started under the lock: stopping the recording meanwhile then stops this one.
                input.StartRecording();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            Log.Info($"The sound for {Path} couldn't go on from the default device yet: {ex.Message}");
            return false;
        }
        Switched = true;
        Log.Info($"The sound for {Path} goes on from the default device ({(lost ? "its own went away" : "Windows changed the default")}), now {input.WaveFormat}");
        try
        {
            old.StopRecording();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
        }
        old.Dispose();
        return true;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        lock (_lock)
        {
            if (_writer is null || !ReferenceEquals(sender, _input))
                return;
            try
            {
                var format = _writer.WaveFormat;
                var data = e.Buffer;
                int count = e.BytesRecorded;
                if (_convert is not null)
                {
                    data = _convert.Convert(e.Buffer, e.BytesRecorded);
                    count = data.Length;
                }
                PadTo(_clock.Elapsed - TimeSpan.FromSeconds((double)count / format.AverageBytesPerSecond));
                _writer.Write(data, 0, count);
                _bytes += count;
                _heard = true;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // The disk is full or the file too large: what was written stays, and nothing more is.
                Log.Info($"Writing {Path}: {ex.Message}");
                Failed = true;
                Close();
            }
        }
    }

    /// <summary>Finishes the file as far as it goes; a file that can't be finished is read to its end all the same.</summary>
    private void Close()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Info($"Closing {Path}: {ex.Message}");
            Failed = true;
        }
        _writer = null;
    }

    /// <summary>Silence up to a moment, when the sound so far falls short of it by more than a little.</summary>
    private void PadTo(TimeSpan moment)
    {
        var format = _writer!.WaveFormat;
        long want = (long)(moment.TotalSeconds * format.AverageBytesPerSecond);
        want -= want % format.BlockAlign;
        long missing = want - _bytes;
        if (missing < format.AverageBytesPerSecond / 20)
            return;
        var zeros = new byte[Math.Min(missing, format.AverageBytesPerSecond)];
        while (missing > 0)
        {
            int n = (int)Math.Min(missing, zeros.Length);
            _writer.Write(zeros, 0, n);
            _bytes += n;
            missing -= n;
        }
        _heard = true;
    }

    /// <summary>Stops listening and makes the sound as long as the video. Never throws: what was written is kept.</summary>
    public void Stop(TimeSpan length)
    {
        _stopped = true;
        _watch?.Dispose();
        IWaveIn input;
        lock (_lock)
            input = _input;
        try { input.StopRecording(); } catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        lock (_lock)
        {
            if (_writer is null)
                return;
            try
            {
                PadTo(length);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                Log.Info($"Writing {Path}: {ex.Message}");
                Failed = true;
            }
            Close();
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _watch?.Dispose();
        lock (_lock)
            Close();
        _input.Dispose();
    }
}

/// <summary>Tells when Windows makes another device the default for the PC's sound or the microphone.</summary>
internal sealed class DefaultDeviceWatch : IDisposable
{
    private readonly MMDeviceEnumerator _devices = new();
    private readonly MMDeviceNotificationClient _client;
    private readonly DataFlow _flow;
    private readonly Action _changed;
    private bool _disposed;

    public DefaultDeviceWatch(DataFlow flow, Action changed)
    {
        _flow = flow;
        _changed = changed;
        // Told on Windows' own thread, not the interface's: the recording may have no window.
        _client = _devices.CreateNotificationClient(false);
        _client.DefaultDeviceChanged += OnDefaultChanged;
    }

    // The role the recording opens: the microphone as the console's, the PC's sound as multimedia's (as NAudio does).
    private void OnDefaultChanged(object? sender, DefaultDeviceChangedEventArgs e)
    {
        if (!_disposed && e.Flow == _flow && e.Role == (_flow == DataFlow.Capture ? Role.Console : Role.Multimedia) && !string.IsNullOrEmpty(e.DeviceId))
            _changed();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _client.DefaultDeviceChanged -= OnDefaultChanged;
        try
        {
            _client.Dispose();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
        }
        _devices.Dispose();
    }
}

/// <summary>The bar under the area: before, the sound switches and Record; while recording, the time, Stop and Cancel.</summary>
internal sealed class RecordBar : Window
{
    private readonly RecordingSession _session;
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
    private readonly System.Windows.Threading.DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private TextBlock? _time;
    private StripButton? _camera;

    public RecordBar(RecordingSession session)
    {
        _session = session;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = L.T("Screen Recording");
        L.Apply(this, mirror: false);
        Content = ScreenUi.Strip(_row, 22);
        ScreenUi.DragFromBackground(this, _row);
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            // Pressing it doesn't take the keyboard from what is being recorded, and it isn't a window to Alt+Tab away from.
            long ex = (long)GetWindowLongPtr(handle, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            SetWindowLongPtr(handle, GWL_EXSTYLE, new IntPtr(ex));
            ScreenNative.SetWindowDisplayAffinity(handle, ScreenNative.WDA_EXCLUDEFROMCAPTURE);
        };
        _tick.Tick += (_, _) =>
        {
            if (_time is not null)
                _time.Text = _session.Elapsed.ToString(_session.Elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");
        };
        Closed += (_, _) => _tick.Stop();
        Ready();
    }

    /// <summary>Under the area, or above it when there is no room, or inside it at the bottom.</summary>
    public void PlaceNear(RECT area, ScreenNative.Monitor monitor)
    {
        UpdateLayout();
        double s = monitor.Scale;
        double w = ActualWidth * s, h = ActualHeight * s;
        double x = Math.Clamp(area.Left + (area.Width - w) / 2, monitor.Work.Left + 8, monitor.Work.Right - w - 8);
        double y = area.Bottom + 12 + h < monitor.Work.Bottom ? area.Bottom + 12
            : area.Top - 12 - h > monitor.Work.Top ? area.Top - 12 - h
            : area.Bottom - h - 16;
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowPos(handle, HWND_TOPMOST, (int)x, (int)y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private void Ready()
    {
        var settings = Settings.SettingsStore.Current;
        _row.Children.Clear();
        var record = new Border
        {
            CornerRadius = new CornerRadius(17),
            Height = 34,
            Padding = new Thickness(14, 0, 16, 0),
            Margin = new Thickness(1, 1, 6, 1),
            Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35)),
            Cursor = Cursors.Hand,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Ellipse { Width = 11, Height = 11, Fill = Brushes.White, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = L.T("Record"), Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        record.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _session.Begin();
        };
        _row.Children.Add(record);
        StripButton? system = null, mic = null, clicks = null;
        system = new StripButton("volume", "Record the PC's sound", () =>
        {
            settings.RecordSystemSound = !settings.RecordSystemSound;
            system!.IsOn = settings.RecordSystemSound;
            Settings.SettingsStore.Save();
        }) { IsOn = settings.RecordSystemSound };
        mic = new StripButton("mic", "Record the microphone", () =>
        {
            settings.RecordMicrophone = !settings.RecordMicrophone;
            mic!.IsOn = settings.RecordMicrophone;
            Settings.SettingsStore.Save();
        }) { IsOn = settings.RecordMicrophone };
        clicks = new StripButton("clickShow", "Show clicks and shortcuts in the video", () =>
        {
            settings.RecordShowsClicks = !settings.RecordShowsClicks;
            clicks!.IsOn = settings.RecordShowsClicks;
            Settings.SettingsStore.Save();
        }) { IsOn = settings.RecordShowsClicks };
        StripButton? camera = null;
        _camera = camera = new StripButton("video", "Show me from the camera, in a bubble", async () =>
        {
            bool on = !_session.CameraOn;
            camera!.IsOn = on;
            bool working;
            try
            {
                working = await _session.SetCameraAsync(on);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "The camera's switch");
                working = false;
            }
            camera.IsOn = working;
            // Turned on and working, or turned off: remembered. A camera that failed leaves the setting as it was.
            if (working || !on)
            {
                settings.RecordCamera = working;
                Settings.SettingsStore.Save();
            }
        }) { IsOn = settings.RecordCamera };
        StripButton? polish = null;
        polish = new StripButton("sparkles", "Cinematic: zooms where you click and type, a smooth pointer and a background, then the studio to change them", () =>
        {
            settings.RecordPolish = !settings.RecordPolish;
            polish!.IsOn = settings.RecordPolish;
            Settings.SettingsStore.Save();
        }) { IsOn = settings.RecordPolish };
        _row.Children.Add(system);
        _row.Children.Add(mic);
        _row.Children.Add(clicks);
        _row.Children.Add(camera);
        _row.Children.Add(polish);
        _row.Children.Add(ScreenUi.Divider());
        _row.Children.Add(new StripButton("x", "Cancel", _session.Cancel));
    }

    /// <summary>Lights the camera's switch or puts it out (when the camera couldn't start).</summary>
    public void ShowCamera(bool on)
    {
        if (_camera is not null)
            _camera.IsOn = on;
    }

    public void Counting()
    {
        _row.Children.Clear();
        _row.Children.Add(new TextBlock { Text = L.T("Starting…"), Foreground = Brushes.White, FontSize = 13, Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        _row.Children.Add(new StripButton("x", "Cancel", _session.Cancel));
    }

    public void Recording()
    {
        _row.Children.Clear();
        var dot = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        _time = new TextBlock { Text = "00:00", Foreground = Brushes.White, FontSize = 14, FontWeight = FontWeights.SemiBold, FontFamily = UiFonts.Display, MinWidth = 46, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _row.Children.Add(dot);
        _row.Children.Add(_time);
        var stop = new StripButton("square", "Stop and save", _session.Stop) { Accent = Color.FromRgb(0xE5, 0x39, 0x35) };
        _row.Children.Add(stop);
        _row.Children.Add(new StripButton("x", "Cancel", _session.Cancel));
        _tick.Start();
    }

    public void Saving()
    {
        _tick.Stop();
        _row.Children.Clear();
        _row.Children.Add(new TextBlock { Text = L.T("Saving the recording…"), Foreground = Brushes.White, FontSize = 13, Margin = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center });
    }
}
