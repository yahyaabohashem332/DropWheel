using System.IO;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Petal.App.Input;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.Core.Util;
using Petal.Engines.Media.Replay;

namespace Petal.App.Screen;

/// <summary>
/// Instant Replay: while it is on, the last moments of the screen and its sound are kept in memory (never on disk), and
/// a shortcut saves them as a video, the way a game console does. The graphics card encodes the picture as it comes,
/// so a game hardly notices; the sound is kept as it plays and put with the picture by the clock both are timed by.
/// </summary>
internal static class InstantReplay
{
    /// <summary>The shortest and longest lengths that can be kept, in seconds: anything between is the user's choice.</summary>
    public const int Shortest = 5, Longest = 600;

    /// <summary>What the sound of one device takes a second, as WASAPI gives it (48 kHz, two channels, 32-bit).</summary>
    private const long SoundBytesPerSecond = 48000 * 2 * 4;

    private static ReplayCapture? _capture;
    private static readonly List<SoundSource> _sounds = [];
    private static Shell.GlobalHotkey? _hotkey;
    private static bool _starting, _saving;
    /// <summary>Counts the times it was turned off, so a start that finishes after one is dropped.</summary>
    private static int _turn;
    private static int _restarts;
    private static DateTime _firstRestart;

    /// <summary>On, or off; and when what it keeps changed.</summary>
    public static event Action? Changed;

    public static bool IsOn => _capture is not null;

    /// <summary>The program that keeps the moments, which always runs below everything else.</summary>
    internal static int? ProcessId => _capture?.ProcessId;

    /// <summary>The seconds a clip holds now.</summary>
    public static int Seconds => Math.Clamp(SettingsStore.Current.ReplaySeconds, Shortest, Longest);

    /// <summary>
    /// The most memory what is kept may take: a quarter of the PC's, so a long length at a large picture never leaves
    /// a game short of memory.
    /// </summary>
    public static long MemoryAllowed => Math.Max(256L << 20, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4);

    /// <summary>The seconds that fit in <see cref="MemoryAllowed"/> at this picture and these sounds, in whole fives.</summary>
    public static int SecondsThatFit(int width, int height, int fps, int sounds)
    {
        long perSecond = ReplayOptions.KbpsFor(width, height, fps) * 125L + sounds * SoundBytesPerSecond;
        long seconds = MemoryAllowed / perSecond - 2;
        return (int)Math.Clamp(seconds / 5 * 5, Shortest, Longest);
    }

    /// <summary>The sounds the settings ask for.</summary>
    public static int SoundsWanted => (SettingsStore.Current.ReplaySystemSound ? 1 : 0) + (SettingsStore.Current.ReplayMicrophone ? 1 : 0);

    /// <summary>
    /// Changes the length kept without starting again: what is held stays, a longer length fills as time goes on and
    /// a shorter one lets the oldest go.
    /// </summary>
    public static void SetLength(int seconds)
    {
        SettingsStore.Current.ReplaySeconds = Math.Clamp(seconds, Shortest, Longest);
        if (_capture is { } capture)
            Keep(capture);
        Changed?.Invoke();
    }

    /// <summary>Tells the rings how long to keep, within the memory allowed.</summary>
    private static void Keep(ReplayCapture capture)
    {
        long sound = _sounds.Sum(s => (long)s.Ring.Layout.SampleRate * s.Ring.Layout.FrameBytes);
        long perSecond = capture.Kbps * 125L + sound;
        double keep = Math.Min(Seconds, Math.Max(Shortest, MemoryAllowed / perSecond - 2)) + 2;
        capture.Video.KeepSeconds = keep;
        // A picture busier than its rate asked for still stays within what is allowed.
        capture.Video.MaxBytes = Math.Max(MemoryAllowed - (long)(sound * keep), 64L << 20);
        foreach (var source in _sounds)
            source.Ring.KeepSeconds = keep;
    }

    /// <summary>Whether the shortcut is DropWheel's now.</summary>
    public static bool ShortcutHeld => _hotkey?.Current is not null;

    /// <summary>Registers the saving shortcut from the settings; false when another program owns it.</summary>
    public static bool RegisterShortcut()
    {
        _hotkey ??= new Shell.GlobalHotkey();
        _hotkey.Pressed -= OnShortcut;
        _hotkey.Pressed += OnShortcut;
        var text = SettingsStore.Current.ReplayShortcut;
        return _hotkey.Register(string.IsNullOrWhiteSpace(text) ? null : Shortcut.Parse(text));
    }

    public static void DisposeShortcut() => _hotkey?.Dispose();

    private static void OnShortcut()
    {
        if (IsOn)
            _ = SaveAsync();
        else
            Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Succeed(L.T("Instant Replay is off"),
                L.T("Click to turn it on: from then on, the shortcut saves what just happened."), () => _ = StartAsync(), seconds: 8);
    }

    /// <summary>The memory the pictures take for the length kept, in megabytes, at a picture of this size.</summary>
    public static int MegabytesFor(int width, int height, int fps, int seconds, int sounds) =>
        (int)Math.Ceiling((ReplayOptions.KbpsFor(width, height, fps) * 125L + sounds * SoundBytesPerSecond) * (seconds + 2) / 1e6);

    /// <summary>The screen kept: the one chosen, or the main one when it is gone.</summary>
    public static ScreenNative.Monitor Screen()
    {
        var monitors = ScreenNative.Monitors();
        int chosen = SettingsStore.Current.ReplayScreen;
        return chosen >= 0 && chosen < monitors.Count ? monitors[chosen] : monitors[0];
    }

    /// <summary>Turns it on and remembers that it is on; cards say what went wrong unless <paramref name="quiet"/>.</summary>
    public static async Task StartAsync(bool quiet = false)
    {
        if (IsOn || _starting)
            return;
        if (ToolLocator.Ffmpeg is not { } ffmpeg)
        {
            if (!quiet)
                Fail(L.T("FFmpeg is missing. Reinstall DropWheel to bring it back."));
            return;
        }
        _starting = true;
        int turn = _turn;
        try
        {
            var settings = SettingsStore.Current;
            bool hardware = await Petal.Engines.Media.MediaEncoders.HardwareH264Async();
            var screen = Screen();
            // Without the graphics card's encoder the processor does it: 30 a second at 720p at most.
            int fps = hardware ? (settings.ReplayFps is 30 or 60 ? settings.ReplayFps : 60) : 30;
            int height = hardware ? settings.ReplayHeight : settings.ReplayHeight is > 0 and <= 720 ? settings.ReplayHeight : 720;
            var options = new ReplayOptions(screen.Handle, height, fps, hardware);
            var capture = await Task.Run(() => Open(ffmpeg, options, screen));
            if (turn != _turn)
            {
                // Turned off while it was starting.
                capture?.Dispose();
                return;
            }
            if (capture is null)
            {
                if (!quiet)
                    Fail(L.T("The screen couldn't be captured. Windows 10 (version 1903) or later is needed, with a graphics driver that is up to date."));
                return;
            }
            _capture = capture;
            capture.Ended += OnEnded;
            StartSounds(capture);
            Keep(capture);
            if (!settings.ReplayOn)
            {
                settings.ReplayOn = true;
                SettingsStore.Save();
            }
            Log.Info($"Instant Replay on: {capture.Width}x{capture.Height} at {fps} ({(hardware ? "graphics card" : "processor")}, {(options.Desktop ? "desktop duplication" : "graphics capture")}), {capture.Kbps} kbit/s");
        }
        finally
        {
            _starting = false;
            // On or not: the switches showing it follow.
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Starts the capture and waits for its first pictures: Windows Graphics Capture, then (for the main screen, when that
    /// fails) Desktop Duplication at the screen's own size.
    /// </summary>
    private static ReplayCapture? Open(string ffmpeg, ReplayOptions options, ScreenNative.Monitor screen)
    {
        var keep = Seconds + 2;
        foreach (var way in screen.Bounds.Left == 0 && screen.Bounds.Top == 0 ? new[] { options, options with { Desktop = true } } : [options])
        {
            var capture = new ReplayCapture(ffmpeg, way, screen.Bounds.Width, screen.Bounds.Height, keep);
            if (!capture.Start())
            {
                Log.Info($"Instant Replay couldn't start FFmpeg: {capture.Said}");
                capture.Dispose();
                continue;
            }
            // The first key frame comes within a moment; a capture that can't start ends by itself.
            for (int i = 0; i < 40 && capture.Running && double.IsNaN(capture.Video.Newest); i++)
                Thread.Sleep(100);
            if (capture.Running && !double.IsNaN(capture.Video.Newest))
                return capture;
            Log.Info($"Instant Replay's capture ({(way.Desktop ? "desktop duplication" : "graphics capture")}) didn't start: {capture.Said}");
            capture.Dispose();
        }
        return null;
    }

    private static void StartSounds(ReplayCapture capture)
    {
        var settings = SettingsStore.Current;
        if (settings.ReplaySystemSound)
            AddSound(capture, () => new WasapiLoopbackCapture(), DataFlow.Render);
        if (settings.ReplayMicrophone)
            AddSound(capture, () => new WasapiCapture(), DataFlow.Capture);
    }

    private static void AddSound(ReplayCapture capture, Func<IWaveIn> open, DataFlow flow)
    {
        try
        {
            var source = new SoundSource(capture, open, flow, Seconds + 2);
            _sounds.Add(source);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Log.Error(ex, "Instant Replay couldn't open a sound device");
        }
    }

    /// <summary>Turns it off; nothing kept is saved.</summary>
    public static void Stop(bool remember = true)
    {
        _turn++;
        var capture = _capture;
        _capture = null;
        foreach (var sound in _sounds)
            sound.Dispose();
        _sounds.Clear();
        if (capture is not null)
        {
            capture.Ended -= OnEnded;
            capture.Dispose();
        }
        if (remember && SettingsStore.Current.ReplayOn)
        {
            SettingsStore.Current.ReplayOn = false;
            SettingsStore.Save();
        }
        Changed?.Invoke();
    }

    public static void Toggle()
    {
        if (IsOn)
            Stop();
        else
            _ = StartAsync();
    }

    /// <summary>Starts again with the settings as they are now (a length, a size or a sound was changed).</summary>
    public static async Task ApplyAsync()
    {
        if (!IsOn)
            return;
        Stop(remember: false);
        await StartAsync();
    }

    /// <summary>
    /// FFmpeg ended by itself: the screen's size changed, a screen went away, the PC was locked or the driver reset. It
    /// starts again (what was kept goes, as its clock does), up to five times a minute.
    /// </summary>
    private static void OnEnded(ReplayCapture capture)
    {
        Log.Info($"Instant Replay's capture ended: {capture.Said}");
        Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            if (_capture != capture)
                return;
            Stop(remember: false);
            if (DateTime.UtcNow - _firstRestart > TimeSpan.FromMinutes(1))
            {
                _firstRestart = DateTime.UtcNow;
                _restarts = 0;
            }
            if (++_restarts > 5)
            {
                Fail(L.T("Instant Replay stopped: the screen couldn't be captured. Turn it on again to try once more."));
                return;
            }
            await Task.Delay(2000);
            if (SettingsStore.Current.ReplayOn)
                await StartAsync(quiet: true);
        });
    }

    /// <summary>Saves the last moments as a video in the recordings folder.</summary>
    /// <summary>The name a replay is saved under: "Replay 2026-12-23 14.05.09".</summary>
    internal static string SavedName(DateTime when) => $"Replay {when:yyyy-MM-dd HH.mm.ss}";

    /// <summary>Whether a file is a replay saved here (Make Shorts then takes it for a game).</summary>
    internal static bool IsSaved(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var sample = SavedName(DateTime.MinValue);
        return name.Length >= sample.Length && name.StartsWith(sample[..(sample.IndexOf(' ') + 1)], StringComparison.OrdinalIgnoreCase);
    }

    public static async Task SaveAsync()
    {
        if (_capture is not { } capture || _saving || ToolLocator.Ffmpeg is not { } ffmpeg)
            return;
        _saving = true;
        int seconds = Seconds;
        double until = capture.Now;
        var card = Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), L.F("Saving the last {0}", Length(seconds)), "");
        try
        {
            // What the encoder still holds of the moment the shortcut was pressed.
            await Task.Delay(400);
            var sounds = _sounds.Select(s => s.Ring).ToList();
            ReplayClipResult? clip = null;
            var path = await ScreenRecorder.IntoFolderAsync(SavedName(DateTime.Now), async output =>
            {
                clip = await ReplayClip.SaveAsync(ffmpeg, capture.Video, sounds, until, seconds, output);
                return clip?.Path;
            });
            card.Close();
            if (path is null || clip is null)
            {
                Fail(L.T("Nothing to save yet: Instant Replay has only just started."));
                return;
            }
            Hud.HudCard.ShowSaved("Replay saved", path, L.F("The last {0}", Length((int)Math.Round(clip.Seconds))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalToolException or InvalidOperationException)
        {
            Log.Error(ex, "Saving a replay");
            card.Close();
            Fail(L.T("The replay couldn't be saved."));
        }
        finally
        {
            _saving = false;
        }
    }

    /// <summary>A length as a clock reads it: "0:30", "1:30", "10:00".</summary>
    public static string Clock(int seconds) => $"{seconds / 60}:{seconds % 60:00}";

    /// <summary>
    /// A length typed: seconds ("90"), minutes and seconds ("1:30"), in any digits, within 5 seconds and 10 minutes;
    /// null when it isn't one.
    /// </summary>
    public static int? ParseLength(string text)
    {
        var digits = new string(text.Trim().Select(c => char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c).ToArray());
        var parts = digits.Split(':', '.', '٫');
        if (parts.Length is < 1 or > 2 || parts.Any(p => p.Length is 0 or > 4 || !p.All(char.IsAsciiDigit)))
            return null;
        int seconds = parts.Length == 1 ? int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture)
            : int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) * 60 + int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        if (parts.Length == 2 && parts[1].Length != 2)
            return null;
        return seconds is >= Shortest and <= Longest ? seconds : null;
    }

    /// <summary>"30 seconds", "2 minutes", "1 min 30 s".</summary>
    public static string Length(int seconds) => seconds < 60 ? L.P(seconds, "{0} second", "{0} seconds")
        : seconds % 60 == 0 ? L.P(seconds / 60, "{0} minute", "{0} minutes")
        : L.F("{0} min {1} s", seconds / 60, seconds % 60);

    private static void Fail(string message) =>
        Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Fail(L.T("Instant Replay"), message);

    /// <summary>
    /// A sound device kept in a ring by the capture's clock. When the device goes away (headphones unplugged) or another
    /// becomes the default, it opens the default one again after a moment.
    /// </summary>
    private sealed class SoundSource : IDisposable
    {
        private readonly ReplayCapture _capture;
        private readonly Func<IWaveIn> _open;
        private readonly DefaultDeviceWatch? _watch;
        private IWaveIn? _input;
        private bool _disposed;

        public SoundSource(ReplayCapture capture, Func<IWaveIn> open, DataFlow flow, double keep)
        {
            _capture = capture;
            _open = open;
            _input = open();
            Ring = new ReplaySoundRing(LayoutOf(_input.WaveFormat), keep);
            Begin(_input);
            try
            {
                // Headphones plugged in: the sound goes on from the new default (stopping the old one opens it).
                _watch = new DefaultDeviceWatch(flow, () =>
                {
                    try
                    {
                        _input?.StopRecording();
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                    {
                    }
                });
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                Log.Info($"Instant Replay isn't following the default sound device: {ex.Message}");
            }
        }

        public ReplaySoundRing Ring { get; private set; }

        internal static SoundLayout LayoutOf(WaveFormat format)
        {
            return new SoundLayout(format.SampleRate, format.Channels, format.BitsPerSample, SoundConverter.IsFloat(format));
        }

        private void Begin(IWaveIn input)
        {
            input.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded > 0)
                    Ring.Write(e.Buffer.AsSpan(0, e.BytesRecorded), _capture.Now);
            };
            input.RecordingStopped += (_, e) =>
            {
                if (_disposed)
                    return;
                Log.Info($"Instant Replay's sound stopped: {e.Exception?.Message}");
                _ = Task.Delay(1000).ContinueWith(_ => Reopen());
            };
            input.StartRecording();
        }

        private void Reopen()
        {
            if (_disposed)
                return;
            try
            {
                _input?.Dispose();
                var input = _open();
                var layout = LayoutOf(input.WaveFormat);
                // Another device may speak another layout: what was kept in the old one goes.
                if (layout != Ring.Layout)
                    Ring = new ReplaySoundRing(layout, Ring.KeepSeconds);
                _input = input;
                Begin(input);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
            {
                Log.Info($"Instant Replay's sound couldn't open again: {ex.Message}");
                _ = Task.Delay(3000).ContinueWith(_ => Reopen());
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _watch?.Dispose();
            try
            {
                _input?.StopRecording();
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
            }
            _input?.Dispose();
            _input = null;
        }
    }
}
