using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Petal.App.Input;
using Petal.App.Interop;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.App.Visuals;
using Petal.Core.Text;
using Petal.Engines.Documents;
using Petal.Engines.Documents.Ocr;
using Petal.Recipes.Translation;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Screen;

/// <summary>
/// Live Translation: part of the screen (a game's dialogue box, its subtitles, a menu) read again whenever its text
/// changes, and the translation laid over the words it translates, in place, as Circle Anything does for a still. The
/// layer lets every click through to the game and is left out of what is read (and of screenshots and recordings), so
/// the game is always read as it is. Text that is still being written out letter by letter is waited for, and a line
/// seen before is translated once. All on this PC, with the text reading built into Windows and the translation model.
/// Games in a window or borderless full screen; a game that takes the screen for itself hides every other window.
/// </summary>
internal static class LiveTranslation
{
    private static Session? _session;
    private static Shell.GlobalHotkey? _hotkey;

    public static bool IsOn => _session is not null;

    public static bool ShortcutHeld => _hotkey?.Current is not null;

    /// <summary>Registers the shortcut from the settings; false when another program owns it.</summary>
    public static bool RegisterShortcut()
    {
        _hotkey ??= new Shell.GlobalHotkey();
        _hotkey.Pressed -= Toggle;
        _hotkey.Pressed += Toggle;
        var text = SettingsStore.Current.LiveTranslateShortcut;
        return _hotkey.Register(string.IsNullOrWhiteSpace(text) ? null : Shortcut.Parse(text));
    }

    public static void DisposeShortcut() => _hotkey?.Dispose();

    /// <summary>On: an area is dragged out and read from then on. Off: the layer goes.</summary>
    public static void Toggle()
    {
        if (_session is { } running)
        {
            running.Stop();
            return;
        }
        Wheels.Screenshots.ChooseArea("Drag over the text to translate as it changes (a game's dialogue, subtitles) · Enter for the whole screen · Esc cancels", true,
            (_, area) => Start(area));
    }

    public static void Stop() => _session?.Stop();

    /// <summary>Raised each time a translation is laid over the area: the lines read, and their translations. For the tests.</summary>
    internal static event Action<IReadOnlyList<string>, IReadOnlyList<string>>? Laid;

    /// <summary>Raised with what the strip says each time it changes. For the tests.</summary>
    internal static event Action<string>? Said;

    internal static void Start(RECT area)
    {
        if (area.Width < 24 || area.Height < 12)
            return;
        _session?.Stop();
        _session = new Session(area);
        _session.Stopped += () => _session = null;
        _session.Run();
    }

    // ---------- what the loop decides, kept apart to be tested ----------

    /// <summary>A small grey copy of a picture, to tell whether anything in it changed: 48 across, as many down as its shape gives.</summary>
    internal static byte[] Signature(byte[] bgra, int width, int height)
    {
        int cols = 48, rows = Math.Max(1, (int)Math.Round(48.0 * height / Math.Max(1, width)));
        var grid = new byte[cols * rows];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                int x0 = c * width / cols, x1 = Math.Max(x0 + 1, (c + 1) * width / cols);
                int y0 = r * height / rows, y1 = Math.Max(y0 + 1, (r + 1) * height / rows);
                long sum = 0;
                int n = 0;
                // Every other pixel each way is plenty for an average.
                for (int y = y0; y < y1 && y < height; y += 2)
                    for (int x = x0; x < x1 && x < width; x += 2)
                    {
                        int i = (y * width + x) * 4;
                        sum += (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
                        n++;
                    }
                grid[r * cols + c] = (byte)(n == 0 ? 0 : sum / n);
            }
        return grid;
    }

    /// <summary>Whether two signatures differ: in a cell of a hundred and fifty or more, by more than a little (a word appearing does it; a flicker doesn't).</summary>
    internal static bool Changed(byte[]? before, byte[] now)
    {
        if (before is null || before.Length != now.Length)
            return true;
        int moved = 0;
        for (int i = 0; i < now.Length; i++)
            if (Math.Abs(now[i] - before[i]) > 10)
                moved++;
        return moved * 150 >= now.Length;
    }

    /// <summary>
    /// A line as it is compared with the ones read before: lower case, letters and digits only. The same subtitle read
    /// twice comes out a little differently ("Hello," then "Hello."); it is still the same line.
    /// </summary>
    internal static string Key(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>Whether a block of text is worth translating: words, not a score, a timer or a stray letter.</summary>
    internal static bool Worth(string text) => text.Count(char.IsLetter) >= 2;

    /// <summary>
    /// What is read, kept from one look to the next: a reading is shown only once the same lines were read twice in a
    /// row (text written out letter by letter is waited for), and a line translated before is not translated again.
    /// </summary>
    internal sealed class Memory
    {
        private readonly Dictionary<string, string> _translated = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();
        private string? _pending;

        /// <summary>The lines last shown, by their keys.</summary>
        public string Shown { get; private set; } = "";

        /// <summary>Whether a reading is the same as the one before it (and not yet shown): then it is ready to show.</summary>
        public bool Settled(IReadOnlyList<string> lines)
        {
            var key = string.Join("\n", lines.Select(Key));
            if (key == Shown)
            {
                _pending = null;
                return false;
            }
            if (key != _pending)
            {
                _pending = key;
                return false;
            }
            return true;
        }

        public void MarkShown(IReadOnlyList<string> lines)
        {
            Shown = string.Join("\n", lines.Select(Key));
            _pending = null;
        }

        public bool TryGet(string line, out string translation) => _translated.TryGetValue(Key(line), out translation!);

        /// <summary>Kept for when the line comes back; the oldest of more than five hundred are let go.</summary>
        public void Keep(string line, string translation)
        {
            var key = Key(line);
            if (_translated.TryAdd(key, translation))
            {
                _order.Enqueue(key);
                while (_order.Count > 500)
                    _translated.Remove(_order.Dequeue());
            }
        }
    }

    /// <summary>The strip by the area: a green dot, what it is doing, the language, the original for a moment, stop.</summary>
    private static Border Strip(TextBlock state, StripButton language, StripButton peek, StripButton stop)
    {
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)), Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, state, language, peek, stop } };
        return ScreenUi.Strip(row, 20);
    }

    /// <summary>
    /// A game's dialogue box read by Windows and the translation laid over it, with the strip above, for checking by eye.
    /// The words are read as they would be from the screen; only the translation is given.
    /// </summary>
    internal static Window ForSnapshot(IReadOnlyList<string> translations)
    {
        const int w = 960, h = 300;
        var scene = SampleScene(w, h);
        var pixels = new byte[w * h * 4];
        scene.CopyPixels(pixels, w * 4, 0);
        var words = Task.Run(() => DocumentEngine.ReadWordsAsync(pixels, w, h, CancellationToken.None, everyLanguage: true)).GetAwaiter().GetResult();
        var blocks = CircleText.Blocks(CircleText.Lines(words)).Where(b => Worth(b.Text)).ToList();
        var layer = new Canvas { Width = w, Height = h };
        CircleTranslation.Render(layer, blocks, translations, pixels, w, h);
        var state = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0), Text = L.F("Into {0}", Tools.Parts.LanguageChoice.NameOf(L.IsArabic ? "ar" : "es")) };
        var strip = Strip(state, new StripButton("languages", "Translate into", () => { }), new StripButton("eye", "Show the original", () => { }), new StripButton("x", "Stop translating", () => { }));
        strip.HorizontalAlignment = HorizontalAlignment.Right;
        strip.Margin = new Thickness(0, 0, 0, -6);
        var picture = new Grid { Width = w, Height = h, FlowDirection = FlowDirection.LeftToRight, Children = { new System.Windows.Controls.Image { Source = scene, Width = w, Height = h }, layer } };
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18)),
            Content = new StackPanel { Margin = new Thickness(16), Children = { strip, picture } },
        };
        L.Apply(window);
        return window;
    }

    /// <summary>A game's scene: a night sky over hills, a health bar, and a dialogue box with the speaker's name.</summary>
    internal static System.Windows.Media.Imaging.BitmapSource SampleScene(int w, int h)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x1B, 0x26, 0x4A), Color.FromRgb(0x4A, 0x3A, 0x5E), 90), null, new Rect(0, 0, w, h));
            var hills = new StreamGeometry();
            using (var g = hills.Open())
            {
                g.BeginFigure(new Point(0, 170), true, true);
                g.BezierTo(new Point(200, 110), new Point(380, 190), new Point(560, 140), true, false);
                g.BezierTo(new Point(720, 100), new Point(860, 160), new Point(w, 130), true, false);
                g.LineTo(new Point(w, h), true, false);
                g.LineTo(new Point(0, h), true, false);
            }
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x1F, 0x3A, 0x2E)), null, hills);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xF4, 0xEC, 0xC8)), null, new Point(820, 50), 22, 22);
            var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            FormattedText Words(string text, double size, Color colour, double width = 0)
            {
                var t = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, new SolidColorBrush(colour), 1);
                if (width > 0)
                    t.MaxTextWidth = width;
                return t;
            }
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xC0, 0, 0, 0)), null, new Rect(18, 16, 190, 30), 6, 6);
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xD9, 0x3B, 0x3B)), null, new Rect(26, 24, 120, 14));
            dc.DrawText(Words("120", 13, Colors.White), new Point(156, 22));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xE6, 0x12, 0x10, 0x1A)), new Pen(new SolidColorBrush(Color.FromRgb(0xC8, 0xA4, 0x5C)), 2), new Rect(40, 170, w - 80, 112), 10, 10);
            dc.DrawText(Words("Old Mara", 17, Color.FromRgb(0xF2, 0xC9, 0x6B)), new Point(62, 182));
            dc.DrawText(Words("The bridge to the north fell in the storm. You must find another way across the river before nightfall.", 20, Color.FromRgb(0xF2, 0xF2, 0xF2), w - 140), new Point(62, 212));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // ---------- a running translation ----------

    private sealed class Session
    {
        private readonly RECT _area;
        private readonly MonitorWindow _layer;
        private readonly Canvas _canvas = new();
        private readonly Window _bar;
        private readonly TextBlock _state = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0), MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly StripButton _language;
        private readonly StripButton _peek;
        private readonly CancellationTokenSource _stop = new();
        private readonly Memory _memory = new();
        private string _into;
        private bool _hidden;
        private bool _offered;

        public event Action? Stopped;

        public Session(RECT area)
        {
            _area = area;
            var settings = SettingsStore.Current;
            _into = settings.TranslateInto is { Length: > 0 } chosen ? chosen : Tools.Parts.LanguageChoice.Interface;
            _layer = new MonitorWindow(area, clickThrough: true, noActivate: true, hideFromCapture: true) { Content = _canvas };
            _layer.SourceInitialized += (_, _) =>
            {
                // The translation is laid out in the screen's pixels, as it was read.
                double scale = VisualTreeHelper.GetDpi(_layer).DpiScaleX;
                _canvas.LayoutTransform = new ScaleTransform(1 / scale, 1 / scale);
            };

            // The strip by the area: what it is doing, the language, the original for a moment, stop.
            _language = new StripButton("languages", "Translate into", ChooseLanguage);
            _peek = new StripButton("eye", "Show the original", () => Show(!_hidden));
            var stop = new StripButton("x", "Stop translating", Stop);
            var strip = Strip(_state, _language, _peek, stop);
            _bar = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = new Border { Padding = new Thickness(14), Child = strip },
            };
            L.Apply(_bar);
            ScreenUi.DragFromBackground(_bar, strip);
            _bar.SourceInitialized += (_, _) =>
            {
                var handle = new WindowInteropHelper(_bar).Handle;
                SetWindowLongPtr(handle, GWL_EXSTYLE, new IntPtr((long)GetWindowLongPtr(handle, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
                ScreenNative.SetWindowDisplayAffinity(handle, ScreenNative.WDA_EXCLUDEFROMCAPTURE);
            };
            _bar.Loaded += (_, _) => ScreenUi.PlaceInPixels(_bar, (w, h) =>
            {
                // Above the area's right end, or under it when there is no room above.
                int x = Math.Max(_area.Left, _area.Right - w + 14);
                int y = _area.Top - h + 6 >= 0 ? _area.Top - h + 6 : _area.Bottom - 6;
                return (x, y);
            });
            Say(L.T("Reading…"));
            ShowLanguage();
        }

        public void Run()
        {
            _layer.Show();
            _bar.Show();
            KeepOnTop.Start(_bar, () => [_layer]);
            _ = LoopAsync(_stop.Token);
        }

        public void Stop()
        {
            if (_stop.IsCancellationRequested)
                return;
            _stop.Cancel();
            _layer.Close();
            _bar.Close();
            Stopped?.Invoke();
        }

        private void Say(string text)
        {
            _state.Text = text;
            Said?.Invoke(text);
        }

        private void ShowLanguage() => _language.ToolTip = L.F("Into {0}", Tools.Parts.LanguageChoice.NameOf(_into));

        private void Show(bool hidden)
        {
            _hidden = hidden;
            _peek.IsOn = hidden;
            _canvas.Visibility = hidden ? Visibility.Hidden : Visibility.Visible;
        }

        private void ChooseLanguage()
        {
            var menu = new ContextMenu();
            foreach (var language in Translator.Languages)
            {
                var code = language.Code;
                var item = new MenuItem { Header = Tools.Parts.LanguageChoice.NameOf(code), IsCheckable = true, IsChecked = code == _into };
                item.Click += (_, _) =>
                {
                    _into = code;
                    SettingsStore.Current.TranslateInto = Tools.Parts.LanguageChoice.Remembered(code);
                    SettingsStore.Save();
                    ShowLanguage();
                    // Read again into the new language.
                    _memory.MarkShown([]);
                    _again = true;
                };
                menu.Items.Add(item);
            }
            menu.PlacementTarget = _language;
            menu.IsOpen = true;
        }

        // Set when the language changes: the area is read again though nothing on it changed.
        private volatile bool _again;

        private async Task LoopAsync(CancellationToken ct)
        {
            byte[]? before = null;
            int w = _area.Width, h = _area.Height;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(350, ct);
                    var pixels = await Task.Run(() => Overlay.GlassCapture.CaptureScreen(_area.Left, _area.Top, w, h), ct);
                    if (pixels is null)
                        continue;
                    var signature = Signature(pixels, w, h);
                    bool changed = Changed(before, signature);
                    before = signature;
                    // A change is read now and once more after, to see it settled (text written out letter by letter).
                    if (changed)
                        _pendingReads = 2;
                    if (!changed && !_again && _pendingReads == 0)
                        continue;
                    if (_pendingReads > 0)
                        _pendingReads--;
                    _again = false;
                    await ReadAsync(pixels, w, h, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Live Translation");
                    Said?.Invoke(ex.GetType().Name + ": " + ex.Message);
                    await Task.Delay(1000, CancellationToken.None);
                }
            }
        }

        // How many more readings are wanted, though the picture may not change: the first two, to see it settled.
        private int _pendingReads = 2;

        private async Task ReadAsync(byte[] pixels, int w, int h, CancellationToken ct)
        {
            if (!DocumentEngine.IsOcrAvailable)
            {
                Say(L.T("Windows can't read text on this PC."));
                return;
            }
            var words = await Task.Run(() => DocumentEngine.ReadWordsAsync(pixels, w, h, ct, everyLanguage: true), ct);
            var blocks = CircleText.Blocks(CircleText.Lines(words)).Where(b => Worth(b.Text)).ToList();
            var lines = blocks.Select(b => b.Text.Replace("\r", " ").Replace("\n", " ")).ToList();
            if (!_memory.Settled(lines))
            {
                if (blocks.Count == 0 && _memory.Shown.Length > 0)
                {
                    // The text went: so does its translation.
                    _memory.MarkShown([]);
                    _canvas.Children.Clear();
                    Say(L.T("Waiting for text…"));
                }
                // Read again even if nothing moves, to see this reading settle.
                _pendingReads = Math.Max(_pendingReads, 1);
                return;
            }
            _memory.MarkShown(lines);
            if (blocks.Count == 0)
            {
                _canvas.Children.Clear();
                Say(L.T("Waiting for text…"));
                return;
            }
            var all = string.Join("\n", lines);
            string from = Words.Translation.From(all);
            var route = Route(from, _into);
            if (route == Way.Missing)
            {
                Say(L.T("A translation model is needed."));
                if (!_offered)
                {
                    _offered = true;
                    var wanted = SmallTranslation.Knows(from, _into) ? SmallTranslation.ModelsFor(from, _into) : Words.Translation.Missing(all, _into);
                    Words.ModelDownloadWindow.Show("Translation Model", "Live Translation translates on this PC with a translation model, downloaded once.", wanted,
                        ready: () => { _memory.MarkShown([]); _again = true; });
                }
                _memory.MarkShown([]);
                return;
            }
            // Only lines not seen before are translated: a line a paragraph.
            var fresh = lines.Where(l => !_memory.TryGet(l, out _)).Distinct().ToList();
            if (fresh.Count > 0)
            {
                Say(route == Way.Small ? L.T("Translating on this PC…") : Words.Translation.Working());
                var result = await TranslateAsync(fresh, from, route, ct);
                for (int i = 0; i < fresh.Count; i++)
                    _memory.Keep(fresh[i], result[i]);
            }
            var translated = lines.Select(l => _memory.TryGet(l, out var done) ? done : l).ToList();
            ct.ThrowIfCancellationRequested();
            CircleTranslation.Render(_canvas, blocks, translated, pixels, w, h);
            Laid?.Invoke(lines, translated);
            Say(L.F("Into {0}", Tools.Parts.LanguageChoice.NameOf(_into)));
        }

        /// <summary>
        /// The lines in the language chosen, each on its own line. A line already in that language stays as it is.
        /// </summary>
        private async Task<List<string>> TranslateAsync(List<string> fresh, string from, Way route, CancellationToken ct)
        {
            var into = _into;
            if (route == Way.Small)
                return await Task.Run(() => fresh.Select(line =>
                {
                    string own = Words.Translation.From(line);
                    string source = own == into ? into : SmallTranslation.Knows(own, into) && SmallTranslation.ReadyFor(own, into) ? own : from;
                    return source == into ? line : Words.Translation.BySentence(line, sentences => sentences.Select(x => SmallTranslation.Sentence(x, source, into, ct)).ToList()).Trim();
                }).ToList(), ct);
            var result = (await Words.Translation.RunAsync(string.Join("\n", fresh), ct, into)).Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();
            if (result.Count == fresh.Count)
                return result;
            // An AI model joined or split lines: each on its own, then.
            result = [];
            foreach (var line in fresh)
                result.Add((await Words.Translation.RunAsync(line, ct, into)).Trim());
            return result;
        }
    }

    /// <summary>What translates the text read.</summary>
    internal enum Way
    {
        /// <summary>Nothing here can: a model is offered.</summary>
        Missing,

        /// <summary>The text is in the language chosen already, or the cloud model on the person's key, or the large model on this PC.</summary>
        Usual,

        /// <summary>The small models made for the two languages: a line in a fraction of a second, on the processor, beside a game.</summary>
        Small,
    }

    /// <summary>
    /// The way text in one language goes into another. A game's lines are short and come one after another, so the small
    /// models made for the pair come first on this PC; a key's cloud model before them, as everywhere.
    /// </summary>
    internal static Way Route(string from, string into)
    {
        if (from == into || Petal.Recipes.Cloud.CloudAi.CanTranslate)
            return Way.Usual;
        if (SmallTranslation.ReadyFor(from, into))
            return Way.Small;
        return Petal.Recipes.Cloud.CloudAi.CanWrite || Translator.ModelsFor(from, into).All(Petal.Core.Models.ModelStore.IsAvailable) ? Way.Usual : Way.Missing;
    }
}
