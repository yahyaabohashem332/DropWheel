using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NAudio.Wave;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Localization;
using Petal.App.Tools.Parts;
using Petal.Core.Jobs;
using Petal.Core.Tools;
using Petal.Engines.Imaging;
using Petal.Engines.Media;

namespace Petal.App.Tools.Windows;

/// <summary>
/// A sound made ready for a game: Ogg Vorbis, silence cut from its ends, an even loudness, and for music a seamless
/// loop. "Hear It" plays what will be saved; a loop is played three times over, so the joins can be heard.
/// </summary>
public sealed class GameSoundWindow : AudioToolWindow
{
    private readonly WaveformView _wave = new();
    private readonly CheckBox _trim = new() { Content = L.T("Cut the silence at both ends"), IsChecked = true, Margin = new Thickness(0, 12, 0, 0) };
    private readonly CheckBox _even = new() { Content = L.T("Even loudness"), IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly LabeledSlider _loudness = Slider(-24, -10, -16, v => $"{v:0} LUFS", 1, ticks: true);
    private readonly Segmented<bool> _channels = Segments([(false, L.T("As it is")), (true, L.T("Mono", "audio"))], false);
    private readonly CheckBox _loop = new() { Content = L.T("Seamless loop"), Margin = new Thickness(0, 12, 0, 0) };
    private readonly LabeledSlider _crossfade = Slider(0.05, 3, 0.5, v => L.F("{0} s", v.ToString("0.00", CultureInfo.CurrentCulture)), 0.05);
    private readonly LabeledSlider _quality = Slider(0, 10, 5, v => $"{v:0}", 1, ticks: true);
    private readonly Grid _loudnessRow;
    private readonly Grid _crossfadeRow;
    private readonly TextBlock _heard = Text("", "Petal.Caption");
    private readonly Button _hear;
    private string? _previewFolder;
    private int _making;

    public GameSoundWindow(ToolInfo tool, IReadOnlyList<string> files, JobRunner jobs, ScreenPoint at) : base(tool, files, jobs, at, 420)
    {
        if (files.Count == 1)
            Body.Children.Add(Lane(_wave, 64));
        else
            Body.Children.Add(Text(L.P(files.Count, "{0} sound", "{0} sounds"), "Petal.Section"));
        Body.Children.Add(_trim);
        Body.Children.Add(_even);
        _loudnessRow = Row("Loudness", _loudness, 110, 6);
        Body.Children.Add(_loudnessRow);
        Body.Children.Add(Row("Channels", _channels, 110, 10));
        Body.Children.Add(_loop);
        _crossfadeRow = Row("Crossfade", _crossfade, 110, 6);
        Body.Children.Add(_crossfadeRow);
        Body.Children.Add(Row("Quality", _quality, 110, 10));
        Body.Children.Add(Text("Saved as OGG, which every game engine reads and nobody charges for. A loop's start and length are written in the file (LOOPSTART, LOOPLENGTH).", "Petal.Caption").WithMarginT(10));
        _hear = PlayButton("Hear It", Hear);
        _hear.Margin = new Thickness(0, 12, 0, 0);
        _heard.Margin = new Thickness(0, 6, 0, 0);
        _heard.TextWrapping = TextWrapping.Wrap;
        if (files.Count == 1)
        {
            Body.Children.Add(_hear);
            Body.Children.Add(_heard);
        }
        _even.Click += (_, _) => Sync();
        _loop.Click += (_, _) => Sync();
        foreach (var s in new[] { _loudness, _crossfade, _quality })
            s.Changed += _ => Player.Stop();
        _channels.Changed += _ => Player.Stop();
        _trim.Click += (_, _) => Player.Stop();
        PrimaryButton.Content = L.T("Save for the Game");
        PrimaryButton.Click += (_, _) => Save();
        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += (_, _) =>
        {
            _trim.IsChecked = true;
            _even.IsChecked = true;
            _loudness.Value = -16;
            _channels.Value = false;
            _loop.IsChecked = false;
            _crossfade.Value = 0.5;
            _quality.Value = 5;
            Sync();
        };
        Closed += (_, _) => Forget();
        Sync();
    }

    private GameSoundOptions Options => new(
        _trim.IsChecked == true,
        _even.IsChecked == true,
        _loudness.Value,
        _channels.Value,
        _loop.IsChecked == true,
        _crossfade.Value,
        (int)_quality.Value);

    private void Sync()
    {
        Player.Stop();
        _loudnessRow.Visibility = _even.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _crossfadeRow.Visibility = _loop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override async Task OnMediaReadyAsync(MediaInfo info)
    {
        if (Files.Count == 1)
            _wave.Peaks = await Peaks.LoadAsync(File, 300);
    }

    /// <summary>Makes the sound as it will be saved, then plays it (a loop three times over, back to back).</summary>
    private async void Hear()
    {
        if (Player.IsPlaying) { Player.Stop(); return; }
        int mine = ++_making;
        var options = Options;
        _heard.Text = L.T("Making it…");
        _hear.IsEnabled = false;
        try
        {
            Forget();
            _previewFolder = Path.Combine(Path.GetTempPath(), "Petal", "game-sound-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(_previewFolder);
            var ogg = Path.Combine(_previewFolder, "sound.ogg");
            var result = await AudioTools.MakeGameSoundAsync(File, ogg, options);
            var pcm = await MediaPreview.DecodePcmAsync(ogg, new PcmDecodeOptions(44100, 2));
            int passes = result.LoopLength is null ? 1 : 3;
            var wav = Path.Combine(_previewFolder, "heard.wav");
            await Task.Run(() =>
            {
                using var writer = new WaveFileWriter(wav, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
                for (int i = 0; i < passes; i++)
                    writer.WriteSamples(pcm.Samples, 0, pcm.Samples.Length);
            });
            if (mine != _making || !IsLoaded)
                return;
            double seconds = pcm.FrameCount / 44100.0 * passes;
            var size = new FileInfo(ogg).Length;
            _heard.Text = Said(result, size);
            Player.Open(wav, seconds);
            Player.Play(0, seconds);
            MarkPlaying(_hear);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(ex, "Hearing a game sound");
            if (mine == _making)
                _heard.Text = ex is MediaException ? L.T(ex.Message) : L.T("This recording can't be played here.");
        }
        finally
        {
            if (mine == _making)
                _hear.IsEnabled = true;
        }
    }

    /// <summary>What came out: its length, size, the gain and, for a loop, that it plays three times.</summary>
    internal static string Said(GameSoundResult result, long bytes)
    {
        var parts = new List<string>
        {
            L.F("{0} s", result.Seconds.ToString("0.00", CultureInfo.CurrentCulture)),
            Util.Sizes.Format(bytes),
        };
        if (Math.Abs(result.GainDb) >= 0.05)
            parts.Add(L.F("Gain {0} dB", result.GainDb.ToString("+0.0;−0.0", CultureInfo.CurrentCulture)));
        var line = string.Join(" · ", parts);
        return result.LoopLength is null ? line : line + "\n" + L.T("Played three times over, to hear the joins.");
    }

    private void Forget()
    {
        Player.Stop();
        if (_previewFolder is { } folder)
        {
            _previewFolder = null;
            try { Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Info($"Leaving the game sound preview behind: {ex.Message}"); }
        }
    }

    private void Save()
    {
        var options = Options;
        RunEach("Making game sounds", "Game sound saved", async (file, p, ct) =>
        {
            var output = OutputNaming.ForTool(file, Tool);
            var result = await AudioTools.MakeGameSoundAsync(file, output, options, p, ct);
            return [result.Output];
        });
    }
}

// ---------------------------------------------------------------------------------------------

/// <summary>
/// Pictures (in name order, numbers counted as numbers) or one animated GIF's frames on one PNG sheet with its JSON atlas.
/// The preview is the sheet itself, made as it will be saved.
/// </summary>
public sealed class SpriteSheetWindow : ToolWindow
{
    private readonly ToolInfo _tool;
    private readonly IReadOnlyList<string> _files;
    private readonly JobRunner _jobs;
    private readonly ScreenPoint _at;
    private readonly bool _animated;
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, FlowDirection = FlowDirection.LeftToRight, Margin = new Thickness(8) };
    private readonly Segmented<SpriteLayout> _layout = Segments([(SpriteLayout.Grid, L.T("Grid")), (SpriteLayout.Packed, L.T("Packed"))], SpriteLayout.Grid);
    private readonly LabeledSlider _columns;
    private readonly LabeledSlider _padding = Slider(0, 16, 2, v => L.F("{0} px", ((int)v).ToString(CultureInfo.CurrentCulture)), 1);
    private readonly Segmented<int> _every = Segments([(1, L.T("Every frame")), (2, "½"), (3, "⅓"), (4, "¼")], 1);
    private readonly CheckBox _extrude = new() { Content = L.T("Repeat the edge pixels (no seams between tiles)"), Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox _powerOfTwo = new() { Content = L.T("Sides in powers of two (64, 128, 256…)"), Margin = new Thickness(0, 8, 0, 0) };
    private readonly ComboBox _largest = Choice(new[] { 2048, 4096, 8192 }.Select(n => (n, L.F("{0} px", n.ToString("N0", CultureInfo.CurrentCulture)))), 4096);
    private readonly Grid _columnsRow;
    private readonly Grid _everyRow;
    private readonly TextBlock _status = Text("", "Petal.Caption");
    private readonly CancellationTokenSource _closing = new();
    private string? _previewFolder;
    private int _draw;

    public SpriteSheetWindow(ToolInfo tool, IReadOnlyList<string> files, JobRunner jobs, ScreenPoint at) : base(tool.Name, 460)
    {
        _tool = tool;
        _jobs = jobs;
        _at = at;
        _files = files.Count > 1 ? files.OrderBy(Path.GetFileName, Comparer<string?>.Create((a, b) => Petal.Core.Jobs.NaturalOrder.Compare(a ?? "", b ?? ""))).ToList() : files;
        _animated = files.Count == 1;
        _columns = Slider(0, Math.Max(2, Math.Min(32, files.Count)), 0, v => v < 1 ? L.T("Automatic") : ((int)v).ToString(CultureInfo.CurrentCulture), 1);
        Body.Children.Add(Growing(PreviewPanel(_preview, 260)));
        _status.Margin = new Thickness(0, 8, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(_status);
        Body.Children.Add(Row("Layout", _layout, 120, 12));
        _columnsRow = Row("Columns", _columns, 120, 8);
        Body.Children.Add(_columnsRow);
        _everyRow = Row("Frames", _every, 120, 8);
        Body.Children.Add(_everyRow);
        Body.Children.Add(Row("Padding", _padding, 120, 8));
        Body.Children.Add(Row("Largest sheet", _largest, 120, 8));
        Body.Children.Add(_extrude);
        Body.Children.Add(_powerOfTwo);
        Body.Children.Add(Text("Grid: cells of one size, for animations cut by rows and columns. Packed: each picture cut to what it shows and fitted closely. The atlas (JSON) beside the sheet is read by Phaser, PixiJS, Cocos, Defold and others.", "Petal.Caption").WithMarginT(10));
        _layout.Changed += _ => Draw();
        _every.Changed += _ => Draw();
        foreach (var s in new[] { _columns, _padding })
            s.Changed += _ => Draw();
        _extrude.Click += (_, _) => Draw();
        _powerOfTwo.Click += (_, _) => Draw();
        _largest.SelectionChanged += (_, _) => Draw();
        PrimaryButton.Content = L.T("Make Sprite Sheet");
        PrimaryButton.Click += (_, _) => Save();
        var output = OutputNaming.ForTool(_files[0], tool);
        FooterNote = Path.GetFileName(output) + " + " + Path.GetFileName(Path.ChangeExtension(output, ".json"));
        Closed += (_, _) =>
        {
            _closing.Cancel();
            Forget();
        };
        Loaded += (_, _) => Draw();
    }

    private SpriteSheetOptions Options => new(_layout.Value, (int)_columns.Value, (int)_padding.Value, _extrude.IsChecked == true, _powerOfTwo.IsChecked == true, ValueOf<int>(_largest), _every.Value);

    private async void Draw()
    {
        _columnsRow.Visibility = _layout.Value == SpriteLayout.Grid ? Visibility.Visible : Visibility.Collapsed;
        _extrude.Visibility = _layout.Value == SpriteLayout.Packed ? Visibility.Visible : Visibility.Collapsed;
        _everyRow.Visibility = _animated ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded)
            return;
        int mine = ++_draw;
        var options = Options;
        _status.Text = L.T("Laying out…");
        try
        {
            await Task.Delay(150, _closing.Token);
            if (mine != _draw)
                return;
            Forget();
            _previewFolder = Path.Combine(Path.GetTempPath(), "Petal", "sprites-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(_previewFolder);
            var result = await SpriteSheets.MakeAsync(_files, Path.Combine(_previewFolder, "sheet.png"), options, null, _closing.Token);
            if (mine != _draw)
                return;
            _preview.Source = await ImageLoader.LoadAsync(result.Image, 900);
            if (_animated && result.Frames.Count < 2)
                _status.Text = L.T("This picture has only one frame: choose several pictures, or an animated GIF.");
            else
                _status.Text = L.P(result.Frames.Count, "{0} picture", "{0} pictures") + " · " + L.F("{0} × {1} px", result.Width.ToString(CultureInfo.CurrentCulture), result.Height.ToString(CultureInfo.CurrentCulture))
                    + (result.Animations.Count > 0 ? " · " + L.P(result.Animations.Count, "{0} animation", "{0} animations") : "");
            PrimaryButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SpritesDontFitException ex)
        {
            if (mine != _draw) return;
            _preview.Source = null;
            _status.Text = L.F("They don't fit on a {0} px sheet: choose a larger sheet, packed, or fewer frames.", ex.MaxSize.ToString("N0", CultureInfo.CurrentCulture));
            PrimaryButton.IsEnabled = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (mine != _draw) return;
            Log.Error(ex, "Laying out a sprite sheet");
            _status.Text = L.T("Couldn't open this image.");
            PrimaryButton.IsEnabled = false;
        }
    }

    private void Forget()
    {
        if (_previewFolder is { } folder)
        {
            _previewFolder = null;
            try { Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Info($"Leaving the sprite sheet preview behind: {ex.Message}"); }
        }
    }

    private void Save()
    {
        var options = Options;
        var files = _files;
        var tool = _tool;
        Close();
        _ = _jobs.RunAsync("Making sprite sheet", "Sprite sheet saved", [new WorkItem(files[0], L.P(files.Count, "{0} file", "{0} files"), async (p, ct) =>
        {
            var output = OutputNaming.ForTool(files[0], tool);
            var result = await SpriteSheets.MakeAsync(files, output, options, p, ct);
            return (IReadOnlyList<string>)[result.Image, result.Atlas];
        })], _at);
    }
}

// ---------------------------------------------------------------------------------------------

/// <summary>A picture as a game texture: DDS (BC1/BC3 or plain) or KTX2, with mipmaps, in powers of two if asked.</summary>
public sealed class GameTextureWindow : ToolWindow
{
    private readonly ToolInfo _tool;
    private readonly IReadOnlyList<string> _files;
    private readonly JobRunner _jobs;
    private readonly ScreenPoint _at;
    private readonly Image _picture = new() { Stretch = Stretch.Uniform, FlowDirection = FlowDirection.LeftToRight, Margin = new Thickness(8) };
    private readonly Segmented<TextureContainer> _container = Segments([(TextureContainer.Dds, "DDS"), (TextureContainer.Ktx2, "KTX2")], TextureContainer.Dds);
    private readonly Segmented<bool> _compressed = Segments([(true, L.T("Compressed (BC)")), (false, L.T("Full (RGBA)"))], true);
    private readonly CheckBox _mipmaps = new() { Content = L.T("Mipmaps (smaller copies for far away)"), IsChecked = true, Margin = new Thickness(0, 12, 0, 0) };
    private readonly CheckBox _powerOfTwo = new() { Content = L.T("Resize to powers of two (64, 128, 256…)"), Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox _linear = new() { Content = L.T("Data, not colour (normal, roughness or height maps)"), Margin = new Thickness(0, 8, 0, 0) };
    private readonly Grid _compressedRow;
    private readonly TextBlock _status = Text("", "Petal.Caption");
    private readonly TextBlock _about = Text("", "Petal.Caption");
    private ImageInfo? _info;

    public GameTextureWindow(ToolInfo tool, IReadOnlyList<string> files, JobRunner jobs, ScreenPoint at) : base(tool.Name, 440)
    {
        _tool = tool;
        _files = files;
        _jobs = jobs;
        _at = at;
        if (files.Count == 1)
            Body.Children.Add(Growing(PreviewPanel(_picture, 220)));
        else
            Body.Children.Add(Text(FileLabel(files), "Petal.Section"));
        _status.Margin = new Thickness(0, 8, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(_status);
        Body.Children.Add(Row("Format", _container, 110, 12));
        _compressedRow = Row("Pixels", _compressed, 110, 8);
        Body.Children.Add(_compressedRow);
        Body.Children.Add(_mipmaps);
        Body.Children.Add(_powerOfTwo);
        Body.Children.Add(_linear);
        _about.Margin = new Thickness(0, 10, 0, 0);
        _about.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(_about);
        _container.Changed += _ => Sync();
        _compressed.Changed += _ => Sync();
        _mipmaps.Click += (_, _) => Sync();
        _powerOfTwo.Click += (_, _) => Sync();
        _linear.Click += (_, _) => Sync();
        PrimaryButton.Content = L.T("Save Texture");
        PrimaryButton.Click += (_, _) => Save();
        Loaded += async (_, _) =>
        {
            try
            {
                _info = await ImageInspector.ReadAsync(files[0]);
                if (files.Count == 1)
                    _picture.Source = await ImageLoader.LoadAsync(files[0], 700);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error(ex, $"Opening {files[0]} for a texture");
                _status.Text = L.T("Couldn't open this image.");
                PrimaryButton.IsEnabled = false;
            }
            Sync();
        };
        Sync();
    }

    private GameTextureOptions Options => new(_container.Value, _compressed.Value, _mipmaps.IsChecked == true, _powerOfTwo.IsChecked == true, _linear.IsChecked == true);

    private string OutputFor(string file) => Path.ChangeExtension(OutputNaming.ForTool(file, _tool), _container.Value == TextureContainer.Dds ? ".dds" : ".ktx2");

    private void Sync()
    {
        bool dds = _container.Value == TextureContainer.Dds;
        _compressedRow.Visibility = dds ? Visibility.Visible : Visibility.Collapsed;
        _linear.Visibility = dds ? Visibility.Collapsed : Visibility.Visible;
        _about.Text = L.T(dds
            ? "DDS: Unity, Unreal, Godot and DirectX games and mods. Compressed is BC1, or BC3 with transparency: the graphics card keeps it at a quarter to an eighth of the memory."
            : "KTX2: Vulkan, OpenGL and WebGL (three.js, Babylon.js), Godot. Stored as RGBA8 with its colour space, so nothing is lost.");
        FooterNote = _files.Count == 1 ? Path.GetFileName(OutputFor(_files[0])) : L.P(_files.Count, "{0} file", "{0} files");
        if (_info is not { } info || _files.Count != 1)
            return;
        var o = Options;
        var (w, h) = GameTextures.SizeFor(info.DisplayWidth, info.DisplayHeight, o.PowerOfTwo);
        var size = L.F("{0} × {1} px", w.ToString(CultureInfo.CurrentCulture), h.ToString(CultureInfo.CurrentCulture));
        int levels = o.Mipmaps ? GameTextures.Levels(w, h) : 1;
        _status.Text = size + " · " + L.P(levels, "{0} level", "{0} levels") + " · " + L.F("about {0}", Util.Sizes.Format(GameTextures.EstimateBytes(w, h, o, info.HasAlpha)));
    }

    private void Save()
    {
        var options = Options;
        var outputs = _files.ToDictionary(f => f, OutputFor);
        Close();
        var work = _files.Select(file => new WorkItem(file, Path.GetFileName(file), async (p, ct) =>
        {
            var result = await GameTextures.MakeAsync(file, outputs[file], options, ct);
            p.Report(1);
            return (IReadOnlyList<string>)[result.Output];
        })).ToList();
        _ = _jobs.RunAsync("Making textures", "Texture saved", work, _at);
    }
}
