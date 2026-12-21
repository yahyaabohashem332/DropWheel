using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.Wave;
using Petal.Engines.Media;
using Petal.App.Localization;

namespace Petal.App.Tools.Parts;

/// <summary>Shows the video frame at a time. Scrubbing quickly only ever shows the latest request.</summary>
public sealed class FrameView : Grid
{
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly string _path;
    private readonly int _maxWidth;
    private int _generation;
    private bool _busy;
    private double? _pending;

    public FrameView(string path, int maxWidth = 960)
    {
        FlowDirection = FlowDirection.LeftToRight;
        _path = path;
        _maxWidth = maxWidth;
        Children.Add(_image);
    }

    public Image Image => _image;

    public event Action<BitmapSource>? FrameShown;

    public void Show(double seconds)
    {
        _pending = seconds;
        if (!_busy)
            _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        _busy = true;
        while (_pending is { } t)
        {
            _pending = null;
            int generation = ++_generation;
            try
            {
                var bytes = await MediaPreview.ExtractFrameAsync(_path, TimeSpan.FromSeconds(t), _maxWidth);
                if (generation != _generation || bytes.Length == 0) continue;
                var bitmap = Decode(bytes);
                _image.Source = bitmap;
                FrameShown?.Invoke(bitmap);
            }
            catch (Exception ex)
            {
                Log.Info($"Frame at {t:0.00}s failed: {ex.Message}");
            }
        }
        _busy = false;
    }

    public static BitmapSource Decode(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }
}

/// <summary>
/// Plays a recording through the default output, a range at a time, reporting position, with an optional live transform
/// (used to preview bleeps and channel mixes before saving). The sound is decoded a piece at a time just ahead of what
/// is heard, so a recording of hours starts at once and is never held in memory whole.
/// </summary>
public sealed class PcmPlayer : IDisposable
{
    private const int Rate = 44100;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly CancellationTokenSource _life = new();
    private string? _path;
    private string? _filter;
    private int _channels = 2;
    private double _duration;
    private WaveOut? _output;
    private Feed? _feed;

    public event Action<double>? PositionChanged;
    public event Action? Stopped;

    /// <summary>The recording couldn't be played: what to tell the user (in English, to be translated where it is shown).</summary>
    public event Action<string>? Failed;

    public PcmPlayer()
    {
        _tick.Tick += (_, _) =>
        {
            if (_feed is not null)
                PositionChanged?.Invoke(_feed.Seconds);
        };
    }

    public bool IsLoaded => _path is not null;
    public bool IsPlaying => _output?.PlaybackState == PlaybackState.Playing;
    public double Duration => _duration;
    public int Channels => _path is null ? 0 : _channels;
    public int SampleRate => Rate;

    /// <summary>Called for each block of interleaved samples with the block's start time in seconds.</summary>
    public Action<float[], int, int, double>? Transform { get; set; }

    /// <summary>The recording to play, as long as the window found it to be, optionally through an FFmpeg audio filter.</summary>
    public void Open(string path, double seconds, int channels = 2, string? filter = null)
    {
        Stop();
        _path = path;
        _duration = Math.Max(0, seconds);
        _channels = Math.Max(1, channels);
        _filter = filter;
    }

    public void Play(double from, double to)
    {
        if (_path is null || _life.IsCancellationRequested) return;
        Stop();
        from = Math.Clamp(from, 0, _duration);
        to = Math.Clamp(to, from, _duration);
        var feed = new Feed(this, WaveFormat.CreateIeeeFloatWaveFormat(Rate, _channels), from, CancellationTokenSource.CreateLinkedTokenSource(_life.Token));
        _feed = feed;
        _output = new WaveOut { BufferMilliseconds = 60, NumberOfBuffers = 2 };
        _output.Init(feed);
        _output.Play();
        _tick.Start();
        _ = FillAsync(feed, _path, _channels, _filter, from, to, Dispatcher.CurrentDispatcher);
    }

    /// <summary>Decodes the range a piece at a time, staying a little ahead of what is being heard.</summary>
    private async Task FillAsync(Feed feed, string path, int channels, string? filter, double from, double to, Dispatcher dispatcher)
    {
        var ct = feed.Cancel.Token;
        try
        {
            // A short first piece, so the sound starts at once; then longer ones.
            double at = from, piece = 2;
            while (at < to - 0.001)
            {
                double length = Math.Min(piece, to - at);
                var pcm = await MediaPreview.DecodePcmAsync(path, new PcmDecodeOptions(Rate, channels, TimeSpan.FromSeconds(at), TimeSpan.FromSeconds(length), filter), ct).ConfigureAwait(false);
                while (feed.Buffer.BufferedDuration.TotalSeconds > 15)
                    await Task.Delay(100, ct).ConfigureAwait(false);
                var bytes = MemoryMarshal.AsBytes(pcm.Samples.AsSpan()).ToArray();
                feed.Buffer.AddSamples(bytes, 0, bytes.Length);
                if (pcm.Samples.Length == 0)
                    break;
                at += length;
                piece = 10;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Info($"Preview playback failed: {ex.Message}");
            _ = dispatcher.BeginInvoke(() =>
            {
                if (_feed != feed) return;
                Stop();
                Failed?.Invoke("This recording can't be played here.");
            });
        }
        finally
        {
            feed.Done = true;
        }
    }

    public void Stop()
    {
        _tick.Stop();
        if (_feed is { } feed)
        {
            _feed = null;
            feed.Cancel.Cancel();
        }
        if (_output is not null)
        {
            _output.Stop();
            _output.Dispose();
            _output = null;
            Stopped?.Invoke();
        }
    }

    /// <summary>Stops, and anything still being decoded for it stops too: the window is gone.</summary>
    public void Dispose()
    {
        _life.Cancel();
        Stop();
    }

    /// <summary>What WaveOut plays: the decoded pieces as they come, and silence while the next is still on its way.</summary>
    private sealed class Feed : ISampleProvider
    {
        private readonly PcmPlayer _owner;
        private readonly ISampleProvider _samples;
        private readonly double _from;
        private long _read;
        private bool _finished;

        public Feed(PcmPlayer owner, WaveFormat format, double from, CancellationTokenSource cancel)
        {
            _owner = owner;
            _from = from;
            Cancel = cancel;
            Buffer = new BufferedWaveProvider(format, TimeSpan.FromSeconds(30)) { ReadFully = false };
            _samples = Buffer.ToSampleProvider();
            WaveFormat = format;
        }

        public BufferedWaveProvider Buffer { get; }
        public CancellationTokenSource Cancel { get; }

        /// <summary>Nothing more will come: set after the last piece is in.</summary>
        public volatile bool Done;

        public WaveFormat WaveFormat { get; }

        public double Seconds => _from + Interlocked.Read(ref _read) / (double)WaveFormat.Channels / WaveFormat.SampleRate;

        public int Read(Span<float> buffer)
        {
            // Read before the samples: once it is set, every piece is in the buffer.
            bool done = Done;
            int got = _samples.Read(buffer);
            got -= got % WaveFormat.Channels;
            if (got == 0 && done)
            {
                if (!_finished)
                {
                    _finished = true;
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (_owner._feed == this) _owner.Stop();
                    });
                }
                return 0;
            }
            if (got > 0 && _owner.Transform is { } transform)
            {
                var block = buffer[..got].ToArray();
                transform(block, 0, got, Seconds);
                block.CopyTo(buffer);
            }
            Interlocked.Add(ref _read, got);
            if (done)
                return got;
            buffer[got..].Clear();
            return buffer.Length;
        }
    }
}

/// <summary>Step back · play · step forward, and "0:01.60 / 0:04.00" on the right.</summary>
public sealed class TransportBar : DockPanel
{
    private readonly TextBlock _time = new();
    private readonly Button _play;
    private double _duration;

    public event Action? StepBack;
    public event Action? StepForward;
    public event Action? PlayPause;

    public TransportBar(bool showPlay = true, bool showSteps = true)
    {
        FlowDirection = FlowDirection.LeftToRight;
        Margin = new Thickness(0, 8, 0, 0);
        _time.Style = (Style)Application.Current.FindResource("Petal.Mono");
        _time.SetResourceReference(TextBlock.ForegroundProperty, "Petal.TextSecondary");
        _time.VerticalAlignment = VerticalAlignment.Center;
        SetDock(_time, Dock.Right);
        Children.Add(_time);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        _play = Button("play", "Play (Space)", () => PlayPause?.Invoke());
        if (showSteps) buttons.Children.Add(Button("stepBack", "Previous frame (←)", () => StepBack?.Invoke()));
        if (showPlay) buttons.Children.Add(_play);
        if (showSteps) buttons.Children.Add(Button("stepForward", "Next frame (→)", () => StepForward?.Invoke()));
        Children.Add(buttons);
    }

    private static Button Button(string icon, string tip, Action click)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.FindResource("Petal.IconButton"),
            ToolTip = L.T(tip),
            Content = ToolWindow.ThemedIcon(icon, 16),
        };
        System.Windows.Automation.AutomationProperties.SetName(b, L.T(tip));
        b.Click += (_, _) => click();
        return b;
    }

    public double Duration
    {
        set
        {
            _duration = value;
            Position = 0;
        }
    }

    public double Position
    {
        set => _time.Text = $"{TimeText.Format(value)} / {TimeText.Format(_duration)}";
    }

    public bool Playing
    {
        set => _play.Content = ToolWindow.ThemedIcon(value ? "pause" : "play", 16);
    }
}

/// <summary>Waveform peaks scaled 0–1 for drawing, from the media engine's waveform data.</summary>
public static class Peaks
{
    public static async Task<float[]> LoadAsync(string path, int buckets = 400, WaveformChannel channel = WaveformChannel.Mix)
    {
        var data = await MediaPreview.GetWaveformAsync(path, buckets, new WaveformOptions(Channel: channel));
        var peaks = new float[data.Max.Length];
        float max = 0.0001f;
        for (int i = 0; i < peaks.Length; i++)
        {
            peaks[i] = Math.Max(Math.Abs(data.Max[i]), Math.Abs(data.Min[i]));
            max = Math.Max(max, peaks[i]);
        }
        // Normalise so quiet recordings still draw a readable shape.
        for (int i = 0; i < peaks.Length; i++) peaks[i] /= max;
        return peaks;
    }
}
