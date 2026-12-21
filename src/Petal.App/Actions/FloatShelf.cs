using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Petal.App.Input;
using Petal.App.Shell;
using Petal.App.Visuals;
using static Petal.App.Interop.NativeMethods;
using Petal.App.Localization;

namespace Petal.App.Actions;

/// <summary>
/// A floating, always-on-top shelf that holds files while you work. Drag items out of it into
/// any app; drop more onto it; pin it to a screen edge to tuck it away.
/// </summary>
public sealed class FloatShelf : Window
{
    private readonly ObservableCollection<string> _items = [];
    private readonly WrapPanel _grid = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _title = new();
    private readonly Border _card = new();
    private bool _tucked;
    private double _restLeft;
    private Point _dragStart;
    private string? _dragCandidate;

    private static FloatShelf? _shared;

    /// <summary>The one shelf, made when it is first wanted and forgotten when it is closed.</summary>
    public static FloatShelf Shared
    {
        get
        {
            if (_shared is null)
            {
                _shared = new FloatShelf();
                _shared.Closed += (_, _) => _shared = null;
            }
            return _shared;
        }
    }

    public FloatShelf()
    {
        WindowStyle = WindowStyle.None;
        L.Apply(this);
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        AllowDrop = true;
        Title = L.T("Float");
        Content = Build();
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                Add(files);
            e.Handled = true;
        };
        // Many files added at once are drawn once, when the last is in.
        _items.CollectionChanged += (_, _) =>
        {
            if (_refreshQueued)
                return;
            _refreshQueued = true;
            Dispatcher.BeginInvoke(() =>
            {
                _refreshQueued = false;
                Refresh();
            });
        };
        // More files make it taller.
        Interop.OnScreen.WhileGrowing(this, unless: () => _tucked);
        // A shelf that is closed has nothing to draw again: it stops listening.
        Action rebuild = () => Dispatcher.BeginInvoke(() => Content = Build());
        Theme.Changed += rebuild;
        Closed += (_, _) => Theme.Changed -= rebuild;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW));
    }

    public void AddAndShow(IReadOnlyList<string> paths, ScreenPoint at)
    {
        Add(paths);
        if (!IsVisible)
        {
            var (_, work, scale) = MonitorAt(new POINT(at.X, at.Y));
            Show();
            UpdateLayout();
            Left = Math.Max(work.Left / scale, Math.Min(at.X / scale - ActualWidth / 2, work.Right / scale - ActualWidth));
            Top = Math.Max(work.Top / scale, Math.Min(at.Y / scale - ActualHeight - 30, work.Bottom / scale - ActualHeight));
            // Again in the screen's own pixels: Left and Top are read by the scale of the screen the shelf was made on.
            Interop.OnScreen.Place(new WindowInteropHelper(this).Handle, (int)(Left * scale), (int)(Top * scale), 0, 0, flags: SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
            var s = new ScaleTransform(0.5, 0.5);
            _card.RenderTransformOrigin = new Point(0.5, 1);
            _card.RenderTransform = s;
            s.BeginAnimation(ScaleTransform.ScaleXProperty, Motion.To(1, 420, Motion.Pop, from: 0.5));
            s.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.To(1, 420, Motion.Pop, from: 0.5));
        }
        if (_tucked)
            Untuck();
    }

    /// <summary>For design snapshots: a shelf holding these files.</summary>
    internal static FloatShelf ForSnapshot(IEnumerable<string> paths)
    {
        var shelf = new FloatShelf();
        shelf.Add(paths);
        return shelf;
    }

    private void Add(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (!_items.Contains(p, StringComparer.OrdinalIgnoreCase))
                _items.Add(p);
    }

    private UIElement Build()
    {
        var p = Theme.Current;
        _card.CornerRadius = new CornerRadius(18);
        _card.Background = Palette.Brush(p.IsDark ? Color.FromArgb(0xF0, 0x26, 0x26, 0x2C) : Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        _card.BorderBrush = Palette.Brush(p.GlassEdge);
        _card.BorderThickness = new Thickness(1);
        _card.Padding = new Thickness(12, 10, 12, 12);
        _card.Margin = new Thickness(20);
        _card.Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = p.IsDark ? 0.5 : 0.2 };

        // Built again for a new theme: the title and the grid leave the old layout first, and the tiles take the new colours.
        if (_title.Parent is Panel oldHeader)
            oldHeader.Children.Remove(_title);
        if (_grid.Parent is ScrollViewer oldScroller)
            oldScroller.Content = null;
        _tiles.Clear();
        var layout = new DockPanel { LastChildFill = true };
        var header = new DockPanel { Margin = new Thickness(2, 0, 0, 8) };
        DockPanel.SetDock(header, Dock.Top);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.Children.Add(HeaderButton("pin", "Tuck into the screen edge", Tuck));
        buttons.Children.Add(HeaderButton("trash", "Clear the shelf", () => _items.Clear()));
        buttons.Children.Add(HeaderButton("x", "Close", Close));
        header.Children.Add(buttons);

        _title.FontFamily = UiFonts.Text;
        _title.FontSize = 12.5;
        _title.FontWeight = FontWeights.SemiBold;
        _title.Foreground = Palette.Brush(p.Text);
        _title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_title);
        Screen.ScreenUi.DragFromBackground(this, header);
        header.Background = Brushes.Transparent;
        header.Cursor = Cursors.SizeAll;

        layout.Children.Add(header);
        _grid.MaxWidth = 92 * 4;
        layout.Children.Add(new ScrollViewer
        {
            Content = _grid,
            MaxHeight = 92 * 3 + 8,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        _card.Child = layout;
        Refresh();
        return _card;
    }

    /// <summary>A real button, so the keyboard and a screen reader reach it, by its name.</summary>
    private Button HeaderButton(string icon, string tip, Action click)
    {
        var p = Theme.Current;
        var b = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = L.T(tip),
            Cursor = Cursors.Hand,
            Style = (Style)Application.Current.FindResource("Petal.SubtleButton"),
            Content = Icons.Create(icon, 13, Palette.Brush(p.TextSecondary), 2.2),
        };
        System.Windows.Automation.AutomationProperties.SetName(b, L.T(tip));
        b.Click += (_, _) => click();
        return b;
    }

    private bool _refreshQueued;

    /// <summary>The tiles made so far, by path: a file added makes one tile, and asks Windows for one thumbnail.</summary>
    private readonly Dictionary<string, FrameworkElement> _tiles = new(StringComparer.OrdinalIgnoreCase);

    private void Refresh()
    {
        var p = Theme.Current;
        _title.Text = _items.Count == 0 ? L.T("Drop files here") : L.P(_items.Count, "{0} item", "{0} items");
        foreach (var gone in _tiles.Keys.Where(k => !_items.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
            _tiles.Remove(gone);
        _grid.Children.Clear();
        foreach (var path in _items)
        {
            if (!_tiles.TryGetValue(path, out var tile))
                _tiles[path] = tile = Tile(path, p);
            _grid.Children.Add(tile);
        }
    }

    private FrameworkElement Tile(string path, Palette p)
    {
        var stack = new StackPanel { Width = 84, Margin = new Thickness(4) };
        var image = new Image { FlowDirection = FlowDirection.LeftToRight, Width = 48, Height = 48, Source = ShellIcons.Thumbnail(path, 96), Margin = new Thickness(0, 4, 0, 4) };
        stack.Children.Add(image);
        stack.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(path),
            FontFamily = UiFonts.Text,
            FontSize = 11,
            Foreground = Palette.Brush(p.Text),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 30,
            TextWrapping = TextWrapping.Wrap,
        });
        var tile = new Border
        {
            Child = stack,
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            ToolTip = path,
            Cursor = Cursors.Hand,
        };
        tile.MouseEnter += (_, _) => tile.Background = Palette.Brush(p.Control);
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;
        tile.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this);
            _dragCandidate = path;
            if (e.ClickCount == 2)
            {
                // A file floats in its own window, at a size to see it; a folder opens in File Explorer.
                if (File.Exists(path))
                    _ = Float.FloatWindow.ShowAsync(path, Pointer());
                else
                    ExplorerSelection.Reveal([path]);
                _dragCandidate = null;
            }
        };
        tile.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate != path)
                return;
            var delta = e.GetPosition(this) - _dragStart;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _dragCandidate = null;
            var data = new DataObject(DataFormats.FileDrop, new[] { path });
            var result = DragDrop.DoDragDrop(tile, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            if (result == DragDropEffects.Move || !File.Exists(path) && !Directory.Exists(path))
                _items.Remove(path);
        };
        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu { PlacementTarget = tile, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
            if (File.Exists(path))
                menu.Items.Add(MenuLine("Float It", () => _ = Float.FloatWindow.ShowAsync(path, Pointer())));
            menu.Items.Add(MenuLine("Show in File Explorer", () => ExplorerSelection.Reveal([path])));
            menu.Items.Add(MenuLine("Remove from the Shelf", () => _items.Remove(path)));
            menu.IsOpen = true;
        };
        return tile;
    }

    private static MenuItem MenuLine(string text, Action click)
    {
        var item = new MenuItem { Header = L.T(text) };
        item.Click += (_, _) => click();
        return item;
    }

    private static ScreenPoint Pointer()
    {
        GetCursorPos(out var point);
        return new ScreenPoint(point.X, point.Y);
    }

    private void Tuck()
    {
        if (_tucked)
        {
            Untuck();
            return;
        }
        // The edge of the screen the shelf is on, not always the main one's.
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX is > 0 and var d ? d : 1;
        var (_, area, _) = MonitorAt(new POINT((int)((Left + ActualWidth / 2) * scale), (int)((Top + ActualHeight / 2) * scale)));
        var work = new Rect(area.Left / scale, area.Top / scale, (area.Right - area.Left) / scale, (area.Bottom - area.Top) / scale);
        _restLeft = Left;
        _tucked = true;
        bool right = Left + ActualWidth / 2 > work.Left + work.Width / 2;
        var target = right ? work.Right - 44 : work.Left - ActualWidth + 44;
        SlideTo(target, 260, Motion.Standard);
        MouseEnter += PeekIn;
    }

    /// <summary>Slides the left edge, then lets go of it, so that a later drag or tuck starts from where the shelf is.</summary>
    private void SlideTo(double left, double ms, System.Windows.Media.Animation.IEasingFunction ease)
    {
        var slide = Motion.To(left, ms, ease);
        slide.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_slide, slide))
                return;
            _slide = null;
            BeginAnimation(LeftProperty, null);
            Left = left;
        };
        _slide = slide;
        BeginAnimation(LeftProperty, slide);
    }

    private System.Windows.Media.Animation.DoubleAnimation? _slide;

    private void PeekIn(object sender, MouseEventArgs e) => Untuck();

    private void Untuck()
    {
        if (!_tucked)
            return;
        _tucked = false;
        MouseEnter -= PeekIn;
        SlideTo(_restLeft, 300, Motion.Pop);
    }
}
