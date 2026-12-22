using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Tools.Parts;
using Petal.Core.Jobs;
using Petal.Core.Tools;
using Petal.Engines.Imaging;
using Petal.App.Localization;

namespace Petal.App.Tools.Windows;

/// <summary>Shared plumbing for windows that edit one image.</summary>
public abstract class SingleImageWindow : ToolWindow
{
    protected SingleImageWindow(ToolInfo tool, string file, JobRunner jobs, ScreenPoint at, double width = 440) : base(tool.Name, width)
    {
        Tool = tool;
        File = file;
        Jobs = jobs;
        At = at;
        FooterNote = Path.GetFileName(OutputNaming.ForTool(file, tool));
    }

    protected ToolInfo Tool { get; }
    protected string File { get; }
    protected JobRunner Jobs { get; }
    protected ScreenPoint At { get; }

    /// <summary>Set as the picture goes to be saved: closing then loses nothing.</summary>
    protected bool Saved { get; set; }

    /// <summary>Closes the window and saves the rendered image beside the original on a HUD card.</summary>
    protected void SaveRendered(Func<BitmapSource> render, string? extension = null)
    {
        BitmapSource image;
        try
        {
            image = render();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, L.T(Tool.Name), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Saved = true;
        Close();
        var (file, tool) = (File, Tool);
        // A picture of a kind it can't write in its own format is saved as a PNG, never PNG inside another extension.
        extension ??= ImageLoader.Writes(Path.GetExtension(file)) ? null : "png";
        var quality = Petal.App.Settings.SettingsStore.Current.Conversion.ImageQuality;
        _ = Jobs.RunAsync(L.F("Saving {0}", L.Code == "en" ? Tool.Name.ToLowerInvariant() : L.T(Tool.Name)), Tool.Name, [new WorkItem(File, Path.GetFileName(File), (progress, ct) =>
        {
            // Named when it runs, so two saves of one picture don't get the same name.
            var output = OutputNaming.ForTool(file, tool, extensionOverride: extension);
            progress.Report(0.3);
            ImageLoader.Save(image, output, quality);
            progress.Report(1);
            return Task.FromResult<IReadOnlyList<string>>([output]);
        })], At);
    }
}

// ---------------------------------------------------------------------------------------------
// Annotate Photo
// ---------------------------------------------------------------------------------------------

public sealed class AnnotateWindow : SingleImageWindow
{
    private readonly Canvas _overlay = new();
    private readonly AnnotateEditor _editor;
    private readonly List<(AnnotationTool Tool, Border Tile)> _tiles = [];
    private readonly Button _undo;
    private readonly Button _delete;

    private static readonly (AnnotationTool Tool, string Icon, string Tip)[] Tools =
    [
        (AnnotationTool.Arrow, "arrowUpRight", "Arrow"),
        (AnnotationTool.Highlighter, "highlighter", "Highlighter"),
        (AnnotationTool.Text, "type", "Text"),
        (AnnotationTool.Rectangle, "square", "Rectangle"),
        (AnnotationTool.Ellipse, "circle", "Ellipse"),
        (AnnotationTool.Pen, "pencil", "Draw"),
        (AnnotationTool.Number, "hash", "Numbered step"),
        (AnnotationTool.Magnifier, "zoomIn", "Magnifier"),
        (AnnotationTool.Image, "imagePlus", "Insert image"),
    ];

    public AnnotateWindow(ToolInfo tool, string file, JobRunner jobs, ScreenPoint at) : base(tool, file, jobs, at, 520)
    {
        _editor = new AnnotateEditor(_overlay);
        var stage = new Grid();
        stage.Children.Add(_editor);
        stage.Children.Add(_overlay);
        Body.Children.Add(PreviewPanel(stage, 360));

        var strip = new UniformGrid9();
        foreach (var (t, icon, tip) in Tools)
        {
            var tile = new Border
            {
                Height = 38,
                CornerRadius = new CornerRadius(9),
                Child = ThemedIcon(icon, 18),
            };
            ((FrameworkElement)tile.Child).HorizontalAlignment = HorizontalAlignment.Center;
            ((FrameworkElement)tile.Child).VerticalAlignment = VerticalAlignment.Center;
            var selectedTool = t;
            var button = Tile.Of(tile, tip, () => SelectTool(selectedTool));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Margin = new Thickness(2);
            _tiles.Add((t, tile));
            strip.Add(button);
        }
        strip.Margin = new Thickness(-2, 12, -2, 0);
        Body.Children.Add(strip);

        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var color = new ColorWell(_editor.Color);
        color.Changed += c => _editor.ApplyColor(c);
        DockPanel.SetDock(color, Dock.Left);
        row.Children.Add(color);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _undo = IconButton("undo", "Undo (Ctrl+Z)");
        _undo.Click += (_, _) => _editor.Undo();
        _delete = IconButton("trash", "Delete selected (Del)");
        _delete.Click += (_, _) => _editor.DeleteSelected();
        right.Children.Add(_undo);
        right.Children.Add(_delete);
        row.Children.Add(right);
        Body.Children.Add(row);

        Body.Children.Add(Text("Drag from the tail toward the arrowhead. Drag an annotation to move it; double-click text to edit.", "Petal.Caption").WithMarginT(10));

        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += (_, _) => _editor.Clear();
        PrimaryButton.Content = L.T("Save Annotated Copy");
        PrimaryButton.Click += (_, _) => SaveRendered(_editor.RenderFull, "png");
        _editor.Changed += Sync;
        SelectTool(AnnotationTool.Arrow);
        Sync();
        Loaded += async (_, _) =>
        {
            try
            {
                _editor.Photo = await ImageLoader.LoadAsync(file);
                Sync();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Loading photo to annotate");
                FooterNote = "Couldn't open this image.";
            }
        };
    }

    /// <summary>Esc while typing a text finishes the text; the window stays.</summary>
    protected override bool OnEscape() => _editor.FinishText();

    internal override bool HasUnsavedWork => !Saved && !_editor.IsEmpty;

    private void SelectTool(AnnotationTool tool)
    {
        if (tool == AnnotationTool.Image)
        {
            var dialog = new OpenFileDialog { Filter = L.T("Images") + "|*.png;*.jpg;*.jpeg;*.webp;*.heic;*.bmp;*.gif;*.tif;*.tiff;*.avif;*.svg" };
            if (dialog.ShowDialog(this) != true)
                return;
            try
            {
                _editor.PendingPicture = ImageLoader.Load(dialog.FileName, 2400);
            }
            catch (Exception ex)
            {
                Log.Info($"Picture to insert failed: {ex.Message}");
                FooterNote = "Couldn't open this image.";
                return;
            }
        }
        _editor.Tool = tool;
        foreach (var (t, tile) in _tiles)
        {
            bool on = t == tool;
            if (on) tile.SetResourceReference(Border.BackgroundProperty, "Petal.Accent");
            else tile.SetResourceReference(Border.BackgroundProperty, "Petal.Control");
            if (tile.Child is System.Windows.Shapes.Path icon)
                icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, on ? "Petal.OnAccent" : "Petal.Text");
        }
        _editor.Focus();
    }

    private void Sync()
    {
        _undo.IsEnabled = _editor.CanUndo;
        _delete.IsEnabled = _editor.HasSelection;
        PrimaryButton.IsEnabled = _editor.Photo is not null && !_editor.IsEmpty;
    }

    private sealed class UniformGrid9 : Grid
    {
        public UniformGrid9()
        {
            for (int i = 0; i < 9; i++) ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        public void Add(UIElement e)
        {
            SetColumn(e, Children.Count);
            Children.Add(e);
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Add Background
// ---------------------------------------------------------------------------------------------

public sealed class AddBackgroundWindow : SingleImageWindow
{
    private readonly Image _preview = new() { FlowDirection = FlowDirection.LeftToRight, Stretch = Stretch.Uniform };
    private readonly LabeledSlider _padding;
    private readonly LabeledSlider _corners;
    private readonly LabeledSlider _shadow;
    private readonly LabeledSlider _blur;
    private readonly Segmented<BackgroundRatio> _ratio;
    private readonly Segmented<WindowFrame> _frame;
    private readonly CheckBox _private = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _privateNote;
    private readonly List<(BackgroundFill Fill, Border Swatch)> _swatches = [];
    private readonly Grid _blurRow;
    private BitmapSource? _photo;
    private BitmapSource? _small;
    private BitmapSource? _plainPhoto;
    private BitmapSource? _plainSmall;
    private BitmapSource? _coveredPhoto;
    private BitmapSource? _coveredSmall;
    private string? _covered;
    private BackgroundFill _fill = BackgroundFill.Gradients[0];

    /// <summary>
    /// A screenshot just taken: the file is the picture in Petal's temporary folder, deleted when the window closes; the
    /// result goes to the screenshots folder and onto the clipboard.
    /// </summary>
    public bool Screenshot
    {
        get => _screenshot;
        init
        {
            _screenshot = value;
            if (value)
            {
                PrimaryButton.Content = L.T("Save Screenshot");
                FooterNote = Path.GetFileName(Wheels.Screenshots.Folder);
            }
        }
    }

    private readonly bool _screenshot;

    public AddBackgroundWindow(ToolInfo tool, string file, JobRunner jobs, ScreenPoint at) : base(tool, file, jobs, at, 460)
    {
        var previewHost = new Border { CornerRadius = new CornerRadius(12), Height = 280, Padding = new Thickness(10), Child = _preview };
        previewHost.SetResourceReference(Border.BackgroundProperty, "Petal.Control");
        Body.Children.Add(Growing(previewHost));

        Body.Children.Add(SectionTitle("Background").WithMarginT(14));
        var swatches = new StackPanel();
        swatches.Children.Add(SwatchRow(BackgroundFill.Gradients, addImage: true));
        swatches.Children.Add(SwatchRow(BackgroundFill.Solids.Select(BackgroundFill.Solid).ToList(), addColor: true));
        Body.Children.Add(new ScrollViewer { Content = swatches, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 0, 6) });

        _padding = Slider(0, 600, 120, v => $"{v:0} px", 2);
        _corners = Slider(0, 200, 24, v => $"{v:0} px", 1);
        _shadow = Slider(0, 120, 30, v => $"{v:0} px", 1);
        _blur = Slider(0, 80, 24, v => $"{v:0} px", 1);
        Body.Children.Add(Row("Padding", _padding, 90, 10));
        Body.Children.Add(Row("Corners", _corners, 90));
        Body.Children.Add(Row("Shadow", _shadow, 90));
        _blurRow = Row("Blur", _blur, 90);
        _blurRow.Visibility = Visibility.Collapsed;
        Body.Children.Add(_blurRow);
        _ratio = Segments([(BackgroundRatio.Auto, "Auto"), (BackgroundRatio.Square, "1:1"), (BackgroundRatio.Widescreen, "16:9"), (BackgroundRatio.Portrait, "4:5"), (BackgroundRatio.Story, "9:16")], BackgroundRatio.Auto);
        Body.Children.Add(Row("Ratio", _ratio, 90, 10));
        _frame = Segments([(WindowFrame.None, "None"), (WindowFrame.Light, "Light"), (WindowFrame.Dark, "Dark")], WindowFrame.None);
        Body.Children.Add(Row("Window", _frame, 90, 10));
        _private.Content = L.T("Blur private details");
        _private.ToolTip = L.T("E-mail addresses, phone numbers, card numbers, IBANs, IP addresses and passwords");
        Body.Children.Add(_private);
        _privateNote = Text("", "Petal.Caption");
        _privateNote.Margin = new Thickness(24, 2, 0, 0);
        _privateNote.Visibility = Visibility.Collapsed;
        Body.Children.Add(_privateNote);

        foreach (var s in new[] { _padding, _corners, _shadow, _blur }) s.Changed += _ => Refresh();
        _ratio.Changed += _ => Refresh();
        _frame.Changed += _ => Refresh();
        _private.Click += async (_, _) => await CoverPrivateAsync(_private.IsChecked == true);

        Closed += (_, _) =>
        {
            if (_covered is not null)
                try { System.IO.File.Delete(_covered); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (Screenshot && !Saved)
                Wheels.Screenshots.ForgetTemporary(File);
        };

        ResetButton.Visibility = Visibility.Visible;
        ResetButton.Click += (_, _) =>
        {
            Defaults(remembered: false);
            _ratio.Value = BackgroundRatio.Auto;
            _frame.Value = WindowFrame.None;
            Select(BackgroundFill.Gradients[0]);
        };
        PrimaryButton.Content = L.T("Save with Background");
        // Until the photo is open.
        PrimaryButton.IsEnabled = false;
        PrimaryButton.Click += (_, _) =>
        {
            if (_photo is null) return;
            var options = Options(1);
            Remember();
            if (Screenshot)
                SaveScreenshot(BackgroundComposer.Render(_photo, options));
            else
                SaveRendered(() => BackgroundComposer.Render(_photo, options));
        };

        Loaded += async (_, _) =>
        {
            try
            {
                _photo = _plainPhoto = await ImageLoader.LoadAsync(file);
                // A smaller copy keeps the live preview fast; settings scale with it.
                _small = _plainSmall = await ImageLoader.LoadAsync(file, 720);
                double longest = Math.Max(_photo.PixelWidth, _photo.PixelHeight);
                _padding.Inner.Maximum = Math.Round(longest * 0.5);
                _corners.Inner.Maximum = Math.Round(longest * 0.15);
                _shadow.Inner.Maximum = Math.Round(longest * 0.1);
                Defaults(remembered: true);
                PrimaryButton.IsEnabled = true;
                Refresh();
                if (_private.IsChecked == true)
                    await CoverPrivateAsync(true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Loading photo for background");
                FooterNote = "Couldn't open this image.";
            }
        };
        var last = Petal.App.Settings.SettingsStore.Current.Beautify;
        if (last.Used)
        {
            _ratio.Value = last.Ratio;
            _frame.Value = last.Frame;
            _private.IsChecked = last.BlurPrivate;
            _fill = BackgroundFill.Named(last.Fill) ?? _fill;
        }
        Select(_fill);
    }

    /// <summary>
    /// The starting values, in proportion to the photo once it is open: the last ones saved with, or the usual ones
    /// (which Reset goes back to).
    /// </summary>
    private void Defaults(bool remembered = false)
    {
        var last = Petal.App.Settings.SettingsStore.Current.Beautify;
        if (_photo is { } photo)
        {
            double longest = Math.Max(photo.PixelWidth, photo.PixelHeight);
            bool use = remembered && last.Used;
            _padding.Value = Math.Round(longest * (use ? last.Padding : 0.08));
            _corners.Value = Math.Round(longest * (use ? last.Corners : 0.02));
            _shadow.Value = Math.Round(longest * (use ? last.Shadow : 0.025));
        }
        else
        {
            _padding.Value = 120;
            _corners.Value = 24;
            _shadow.Value = 30;
        }
        _blur.Value = 24;
    }

    private BackgroundOptions Options(double scale) =>
        new(_fill, _padding.Value * scale, _corners.Value * scale, _shadow.Value * scale, _ratio.Value, _blur.Value * scale, _frame.Value);

    /// <summary>What was saved with, for the next picture: sizes as shares of the picture, so they suit any size.</summary>
    private void Remember()
    {
        if (_photo is null)
            return;
        double longest = Math.Max(_photo.PixelWidth, _photo.PixelHeight);
        var settings = Petal.App.Settings.SettingsStore.Current;
        settings.Beautify = new Petal.App.Settings.BeautifySettings
        {
            Used = true,
            // A picture of the user's own as the background isn't kept: the next one starts from the first gradient.
            Fill = _fill.IsImage ? BackgroundFill.Gradients[0].Name : _fill.Name,
            Padding = _padding.Value / longest,
            Corners = _corners.Value / longest,
            Shadow = _shadow.Value / longest,
            Ratio = _ratio.Value,
            Frame = _frame.Value,
            BlurPrivate = _private.IsChecked == true,
        };
        Petal.App.Settings.SettingsStore.Save();
    }

    /// <summary>
    /// Private details (e-mail addresses, phone numbers, card numbers, IBANs, IP addresses, passwords) found by reading the
    /// picture and blurred past recovery in a copy that the window uses from then on; the original is never changed.
    /// </summary>
    private async Task CoverPrivateAsync(bool cover)
    {
        if (_plainPhoto is null || _plainSmall is null)
            return;
        if (!cover)
        {
            (_photo, _small) = (_plainPhoto, _plainSmall);
            _privateNote.Visibility = Visibility.Collapsed;
            Refresh();
            return;
        }
        if (_coveredPhoto is not null && _coveredSmall is not null)
        {
            (_photo, _small) = (_coveredPhoto, _coveredSmall);
            _privateNote.Visibility = Visibility.Visible;
            Refresh();
            return;
        }
        _private.IsEnabled = false;
        PrimaryButton.IsEnabled = false;
        _privateNote.Text = L.T("Looking for private details…");
        _privateNote.Visibility = Visibility.Visible;
        try
        {
            var found = await ImageRedactor.DetectPrivateAsync(File);
            if (found.Count == 0)
            {
                _privateNote.Text = L.T("No private details found.");
                return;
            }
            var folder = Path.Combine(Path.GetTempPath(), "Petal", "Private");
            Directory.CreateDirectory(folder);
            _covered = Path.Combine(folder, $"covered-{Guid.NewGuid():N}.png");
            var regions = found.Select(f => new RedactionRegion(f.Bounds, RedactionStyle.Blur)).ToList();
            await ImageRedactor.RedactAsync(File, _covered, regions, null, CancellationToken.None);
            _coveredPhoto = await ImageLoader.LoadAsync(_covered);
            _coveredSmall = await ImageLoader.LoadAsync(_covered, 720);
            _privateNote.Text = L.P(found.Count, "Covered {0} private detail.", "Covered {0} private details.");
            if (_private.IsChecked == true)
                (_photo, _small) = (_coveredPhoto, _coveredSmall);
            Refresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "Covering private details for a background");
            _privateNote.Text = L.T("Couldn't look for private details in this picture.");
            _private.IsChecked = false;
        }
        finally
        {
            _private.IsEnabled = true;
            PrimaryButton.IsEnabled = _photo is not null;
        }
    }

    /// <summary>A screenshot made up: into the screenshots folder and onto the clipboard, with the card that says where.</summary>
    private void SaveScreenshot(BitmapSource image)
    {
        Saved = true;
        Close();
        try
        {
            var path = Wheels.Screenshots.Save(image);
            Wheels.Screenshots.KeepFile(path, "Screenshot saved and copied");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Saving a made-up screenshot");
            bool copied = Wheels.Screenshots.Copy(image);
            Hud.HudCard.ShowAt(Hud.HudCard.CornerPoint(), "", "").Fail(L.T("Couldn't save"),
                copied ? L.F("It is on the clipboard, but not in the screenshots folder: {0}", Petal.App.Jobs.JobRunner.Friendly(ex)) : Petal.App.Jobs.JobRunner.Friendly(ex));
        }
        finally
        {
            Wheels.Screenshots.ForgetTemporary(File);
        }
    }

    private void Refresh()
    {
        if (_photo is null || _small is null) return;
        double scale = (double)_small.PixelWidth / _photo.PixelWidth;
        _preview.Source = BackgroundComposer.Render(_small, Options(scale));
        _blurRow.Visibility = _fill.IsImage ? Visibility.Visible : Visibility.Collapsed;
    }

    private UIElement SwatchRow(IReadOnlyList<BackgroundFill> fills, bool addImage = false, bool addColor = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var fill in fills)
            row.Children.Add(Swatch(fill));
        if (addImage)
        {
            var add = IconButton("imagePlus", "Use an image as the background", 16, filled: true);
            add.Width = add.Height = 34;
            add.Click += (_, _) =>
            {
                var dialog = new OpenFileDialog { Filter = L.T("Images") + "|*.png;*.jpg;*.jpeg;*.webp;*.heic;*.bmp;*.tif;*.tiff;*.avif" };
                if (dialog.ShowDialog(this) == true)
                {
                    try
                    {
                        var fill = BackgroundFill.FromImage(ImageLoader.Load(dialog.FileName, 2400));
                        row.Children.Insert(row.Children.Count - 1, Swatch(fill));
                        Select(fill);
                    }
                    catch (Exception ex)
                    {
                        Log.Info($"Background image failed: {ex.Message}");
                        FooterNote = "Couldn't open this image.";
                    }
                }
            };
            row.Children.Add(add);
        }
        if (addColor)
        {
            var well = new ColorWell(Color.FromRgb(0x41, 0x6A, 0xC0)) { Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            well.Changed += c => Select(BackgroundFill.Solid(c));
            row.Children.Add(well);
        }
        return row;
    }

    private Button Swatch(BackgroundFill fill)
    {
        var swatch = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 6, 0),
            BorderThickness = new Thickness(2),
            Background = fill.Create(new Rect(0, 0, 34, 34)),
        };
        _swatches.Add((fill, swatch));
        return Tile.Of(swatch, fill.Name, () => Select(fill));
    }

    private void Select(BackgroundFill fill)
    {
        _fill = fill;
        foreach (var (f, s) in _swatches)
        {
            if (f == fill) s.SetResourceReference(Border.BorderBrushProperty, "Petal.Accent");
            else s.SetResourceReference(Border.BorderBrushProperty, "Petal.ControlBorder");
        }
        Refresh();
    }
}

// ---------------------------------------------------------------------------------------------
// Create Collage
// ---------------------------------------------------------------------------------------------

public sealed class CollageWindow : ToolWindow
{
    private readonly ToolInfo _tool;
    private readonly JobRunner _jobs;
    private readonly ScreenPoint _at;
    private readonly Image _preview = new() { FlowDirection = FlowDirection.LeftToRight, Stretch = Stretch.Uniform };
    private readonly Segmented<CollageLayout> _layout;
    private readonly ComboBox _canvas;
    private readonly ComboBox _width;
    private readonly ComboBox _fit;
    private readonly LabeledSlider _columns;
    private readonly LabeledSlider _spacing;
    private readonly LabeledSlider _corners;
    private readonly ColorWell _background;
    private readonly OrderList _order;
    private readonly Dictionary<string, BitmapSource> _thumbs = [];
    private readonly Grid _columnsRow;

    public CollageWindow(ToolInfo tool, IReadOnlyList<string> files, JobRunner jobs, ScreenPoint at) : base(tool.Name, 440)
    {
        _tool = tool;
        _jobs = jobs;
        _at = at;
        var previewHost = new Border { CornerRadius = new CornerRadius(12), Height = 260, Padding = new Thickness(12), Child = _preview };
        previewHost.SetResourceReference(Border.BackgroundProperty, "Petal.Control");
        Body.Children.Add(Growing(previewHost));

        _layout = Segments([(CollageLayout.Grid, "Grid"), (CollageLayout.Row, "Row"), (CollageLayout.Column, "Column"), (CollageLayout.Featured, "Featured")], CollageLayout.Grid);
        Body.Children.Add(Row("Style", _layout, 100, 14));
        _columns = Slider(1, Math.Max(2, Math.Min(6, files.Count)), Math.Min(2, files.Count), v => $"{v:0}", 1);
        _columnsRow = Row("Columns", _columns, 100, 8);
        Body.Children.Add(_columnsRow);
        _canvas = Choice([(1.0, "Square · 1:1"), (4.0 / 5, "Portrait · 4:5"), (9.0 / 16, "Story · 9:16"), (16.0 / 9, "Landscape · 16:9"), (3.0 / 2, "Photo · 3:2")], 1.0);
        Body.Children.Add(Row("Canvas", _canvas, 100, 8));
        _width = Choice([(1080, "1,080 px"), (2048, "2,048 px"), (3000, "3,000 px"), (4096, "4,096 px")], 2048);
        Body.Children.Add(Row("Width", _width, 100, 8));
        _fit = Choice([(true, "Fill cells (crop edges)"), (false, "Fit whole images")], true);
        Body.Children.Add(Row("Image fit", _fit, 100, 8));

        var more = new Expander { Header = L.T("Spacing & background"), Margin = new Thickness(0, 10, 0, 0) };
        var morePanel = new StackPanel();
        _spacing = Slider(0, 120, 24, v => $"{v:0} px", 1);
        _corners = Slider(0, 120, 16, v => $"{v:0} px", 1);
        _background = new ColorWell(Colors.White);
        morePanel.Children.Add(Row("Spacing", _spacing, 100, 2));
        morePanel.Children.Add(Row("Corners", _corners, 100));
        morePanel.Children.Add(Row("Background", _background, 100, 8));
        more.Content = morePanel;
        Body.Children.Add(more);

        var orderExpander = new Expander { Header = L.T("Image order") };
        _order = new OrderList(files);
        orderExpander.Content = new ScrollViewer { Content = _order, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Body.Children.Add(orderExpander);

        foreach (var s in new[] { _columns, _spacing, _corners }) s.Changed += _ => Refresh();
        _layout.Changed += _ => Refresh();
        foreach (var c in new[] { _canvas, _width, _fit }) c.SelectionChanged += (_, _) => Refresh();
        _background.Changed += _ => Refresh();
        _order.Changed += Refresh;

        FooterNote = L.P(files.Count, "{0} image", "{0} images");
        PrimaryButton.Content = L.T("Create Collage");
        PrimaryButton.Click += (_, _) => Save();
        // Until the pictures are read: the collage is made of those that can be.
        PrimaryButton.IsEnabled = false;
        Loaded += async (_, _) =>
        {
            foreach (var f in files)
            {
                try { _thumbs[f] = await ImageLoader.LoadAsync(f, 700); }
                catch (Exception ex) { Log.Error(ex, $"Loading {f} for collage"); }
            }
            PrimaryButton.IsEnabled = _thumbs.Count > 0;
            if (_thumbs.Count < files.Count)
                FooterNote = L.P(files.Count - _thumbs.Count, "{0} image couldn't be opened and is left out", "{0} images couldn't be opened and are left out");
            Refresh();
        };
    }

    private CollageOptions Options(double scale = 1) => new(
        _layout.Value,
        (int)_columns.Value,
        ValueOf<double>(_canvas),
        (int)(ValueOf<int>(_width) * scale),
        ValueOf<bool>(_fit),
        _spacing.Value * scale,
        _corners.Value * scale,
        _background.Color);

    private void Refresh()
    {
        _columnsRow.Visibility = _layout.Value == CollageLayout.Grid ? Visibility.Visible : Visibility.Collapsed;
        var images = _order.Items.Where(_thumbs.ContainsKey).Select(f => _thumbs[f]).ToList();
        if (images.Count == 0) return;
        double scale = 640.0 / ValueOf<int>(_width);
        _preview.Source = CollageComposer.Render(images, Options(scale));
    }

    private void Save()
    {
        // The pictures the preview shows: one that couldn't be read is left out here too.
        var order = _order.Items.Where(_thumbs.ContainsKey).ToList();
        if (order.Count == 0)
            return;
        var options = Options();
        var cells = CollageComposer.Cells(order.Count, options, CollageComposer.CanvasSize(options));
        var tool = _tool;
        Close();
        _ = _jobs.RunAsync("Creating collage", "Collage created", [new WorkItem(order[0], L.P(order.Count, "{0} image", "{0} images"), async (progress, ct) =>
        {
            var output = OutputNaming.ForTool(order[0], tool);
            var full = new List<BitmapSource>();
            for (int i = 0; i < order.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                // Load each image at about the size its cell needs (three times the cell's longer side leaves room for a
                // long picture filling a cell), not at the whole canvas's.
                int side = (int)Math.Ceiling(Math.Max(cells[i].Width, cells[i].Height) * 3);
                full.Add(await ImageLoader.LoadAsync(order[i], Math.Clamp(side, 64, options.Width)));
                progress.Report(0.8 * (i + 1) / order.Count);
            }
            var result = await Application.Current.Dispatcher.InvokeAsync(() => CollageComposer.Render(full, options));
            ImageLoader.Save(result, output);
            progress.Report(1);
            return (IReadOnlyList<string>)[output];
        })], _at);
    }
}

internal static class LayoutExtensions
{
    public static T WithMarginT<T>(this T element, double top) where T : FrameworkElement
    {
        element.Margin = new Thickness(element.Margin.Left, top, element.Margin.Right, element.Margin.Bottom);
        return element;
    }
}
