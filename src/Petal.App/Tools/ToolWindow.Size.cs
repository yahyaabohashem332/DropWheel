using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Petal.App.Input;
using Petal.App.Interop;
using Petal.App.Localization;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Tools;

/// <summary>
/// How large a tool window is. It is as tall as its content until that would reach past the screen; from there on the
/// content scrolls between the title and the footer, which stay where they are. The user can make it any size: what
/// grows in it (a picture, a list) takes the room, and what no longer fits is scrolled to.
/// </summary>
public abstract partial class ToolWindow
{
    /// <summary>Kept free between a window and the edges of the screen's work area.</summary>
    private const double Edge = 8;

    /// <summary>The narrowest and the shortest the user can make a tool window.</summary>
    private const double NarrowestWidth = 360, ShortestHeight = 170;

    /// <summary>The height a list or a picture keeps when the window is made small; past that the whole body scrolls.</summary>
    private const double LeastGrower = 140;

    private const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232, WM_DISPLAYCHANGE = 0x007E, WM_SETTINGCHANGE = 0x001A,
        WM_SYSCOMMAND = 0x0112, WM_WINDOWPOSCHANGING = 0x0046, WM_WINDOWPOSCHANGED = 0x0047, SC_MAXIMIZE = 0xF030;

    /// <summary>Holds the body, between the title and the footer.</summary>
    private readonly ScrollViewer _scroller = new() { Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private readonly double _designWidth;

    /// <summary>The height is the content's; false once the user chose one, or where the window has its own.</summary>
    private bool _followsContent = true;

    private bool _sizing, _sharing, _shareAsked;
    private int _heightBefore;

    /// <summary>Windows holds the window against the edges of the screen (half of it, a quarter), and the height asked for that.</summary>
    private bool _arranged;
    private int _askedHeight;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr Hwnd, After;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowArranged(IntPtr hwnd);

    private delegate IntPtr Subclass(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, Subclass procedure, IntPtr id, IntPtr data);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>(Kept here for as long as Windows may call it.)</summary>
    private Subclass? _first;

    /// <summary>For tests: whether Windows holds the window against the screen's edges.</summary>
    internal static bool? TestArranged { get; set; }

    /// <summary>For tests: a screen (its work area, in physical pixels) in place of the real one.</summary>
    internal static RECT? TestWorkArea { get; set; }

    /// <summary>For tests: the part of the window that scrolls.</summary>
    internal ScrollViewer Scroller => _scroller;

    /// <summary>For tests: the row with the window's main button.</summary>
    internal FrameworkElement FooterRow => _footer;

    /// <summary>
    /// The narrowest the body is laid out; in a window narrower than that it scrolls sideways rather than being cut.
    /// It is the width the window was made for, unless its content is known to fold into less.
    /// </summary>
    protected double LeastBodyWidth { get; set; }

    // ---------- what grows ----------

    /// <summary>
    /// Set on a box of a fixed height (a picture, a pane of its own) that takes the room when the window is made taller
    /// and gives it up when it is made shorter. Lists and boxes of text with a height of their own do so without it.
    /// </summary>
    internal static readonly DependencyProperty GrowsProperty =
        DependencyProperty.RegisterAttached("Grows", typeof(bool), typeof(ToolWindow), new PropertyMetadata(false));

    /// <summary>Marks a box of a fixed height as one that grows and shrinks with the window.</summary>
    internal static T Growing<T>(T element) where T : FrameworkElement
    {
        element.SetValue(GrowsProperty, true);
        return element;
    }

    /// <summary>Set on an element that has its own use for the mouse wheel.</summary>
    internal static readonly DependencyProperty UsesWheelProperty =
        DependencyProperty.RegisterAttached("UsesWheel", typeof(bool), typeof(ToolWindow), new PropertyMetadata(false));

    /// <summary>One element that gives and takes height, with the height it was made with.</summary>
    private sealed class Grower(FrameworkElement element)
    {
        private readonly bool _fixed = !double.IsNaN(element.Height);
        private readonly double _height = element.Height, _maxHeight = element.MaxHeight;
        private double? _given;

        public FrameworkElement Element => element;

        public bool IsFixed => _fixed;

        /// <summary>How much of its content is out of sight, when it is as tall as it may be.</summary>
        public double Hidden => element switch
        {
            ScrollViewer s => s.ScrollableHeight,
            TextBoxBase t => Math.Max(0, t.ExtentHeight - t.ViewportHeight),
            _ => Find(element) is { } inner ? inner.ScrollableHeight : 0,
        };

        public void Set(double height)
        {
            _given = height = Math.Max(height, element.MinHeight);
            if (_fixed)
                element.Height = height;
            else
                element.MaxHeight = height;
        }

        /// <summary>Back to the height it was made with, unless the window has given it another since.</summary>
        public void Restore()
        {
            if (_given is not { } given || (_fixed ? element.Height : element.MaxHeight) != given)
                return;
            _given = null;
            if (_fixed)
                element.Height = _height;
            else
                element.MaxHeight = _maxHeight;
        }

        private static ScrollViewer? Find(DependencyObject node)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child as ScrollViewer is { } found || (found = Find(child)!) is not null)
                    return found;
            }
            return null;
        }
    }

    private readonly Dictionary<FrameworkElement, Grower> _growers = [];

    private List<Grower> Growers()
    {
        var found = new List<Grower>();
        void Walk(DependencyObject node)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                if (VisualTreeHelper.GetChild(node, i) is not FrameworkElement child || child.Visibility != Visibility.Visible)
                    continue;
                if (_growers.TryGetValue(child, out var known))
                {
                    found.Add(known);
                    continue;
                }
                bool own = child.TemplatedParent is null;
                bool bounded = !double.IsNaN(child.Height) || !double.IsInfinity(child.MaxHeight);
                double least = double.IsNaN(child.Height) ? child.MaxHeight : child.Height;
                if (own && bounded && least >= 110)
                {
                    if ((bool)child.GetValue(GrowsProperty) || child is ScrollViewer or ListBox or TextBox { AcceptsReturn: true } or TextBox { TextWrapping: TextWrapping.Wrap } or RichTextBox)
                        found.Add(_growers[child] = new Grower(child));
                    // What is inside a box of a fixed height stays as it is: there is no more room for it there.
                    continue;
                }
                Walk(child);
            }
        }
        Walk(Body);
        return found;
    }

    /// <summary>
    /// Shares the window's height among what can use it, starting from the heights everything was made with, so the
    /// same size always looks the same.
    /// </summary>
    private void ShareRoom()
    {
        _shareAsked = false;
        if (_sharing || _scroller.Content is null || !IsLoaded || _scroller.ActualHeight <= 0)
            return;
        _sharing = true;
        try
        {
            double offset = _scroller.VerticalOffset;
            foreach (var grower in _growers.Values)
                grower.Restore();
            _growers.Clear();
            bool sized = SizeToContent == SizeToContent.Manual;
            OnRoom(Math.Max(0, _scroller.ViewportHeight - Body.Margin.Top - Body.Margin.Bottom), sized);
            if (!sized)
                return;
            UpdateLayout();
            var growers = Growers();
            if (_scroller.ExtentHeight > _scroller.ViewportHeight + 0.5)
                Shrink(growers);
            else
                Grow(growers);
            UpdateLayout();
            _scroller.ScrollToVerticalOffset(offset);
        }
        finally
        {
            _sharing = false;
        }
    }

    /// <summary>
    /// For a window that lays out its own height: how much there is for the body, and whether the user sized the window
    /// (otherwise it takes the height it was made for).
    /// </summary>
    protected virtual void OnRoom(double height, bool sized) { }

    private void Grow(List<Grower> growers)
    {
        // Two lists side by side each ask for the whole of what is left, so it takes a few rounds.
        for (int round = 0; round < 12; round++)
        {
            // Less the part of a pixel that rounding to the screen's own can add.
            double room = Math.Floor(_scroller.ViewportHeight - _scroller.ExtentHeight - 1);
            var wanting = growers.Where(g => g.IsFixed || g.Hidden > 0.5).ToList();
            if (room < 2 || wanting.Count == 0)
                return;
            double share = Math.Max(1, Math.Floor(room / wanting.Count));
            foreach (var grower in wanting)
                grower.Set(grower.Element.ActualHeight + (grower.IsFixed ? share : Math.Min(share, Math.Ceiling(grower.Hidden))));
            UpdateLayout();
        }
    }

    private void Shrink(List<Grower> growers)
    {
        foreach (var grower in growers.OrderByDescending(g => g.Element.ActualHeight))
        {
            double over = Math.Ceiling(_scroller.ExtentHeight - _scroller.ViewportHeight);
            if (over < 1)
                return;
            double was = grower.Element.ActualHeight, extent = _scroller.ExtentHeight;
            double cut = Math.Min(over, was - Math.Max(LeastGrower, grower.Element.MinHeight));
            if (cut < 1)
                continue;
            grower.Set(was - cut);
            UpdateLayout();
            // Beside something taller it gains nothing by being short: it keeps what didn't help.
            double gained = extent - _scroller.ExtentHeight;
            if (gained >= cut - 1)
                continue;
            if (gained < 1)
                grower.Restore();
            else
                grower.Set(was - Math.Ceiling(gained));
            UpdateLayout();
        }
    }

    /// <summary>Asks for the room to be shared out once the layout under way is done, before it is drawn.</summary>
    private void AskToShare()
    {
        if (_sharing || _shareAsked || SizeToContent != SizeToContent.Manual)
            return;
        _shareAsked = true;
        Dispatcher.BeginInvoke(ShareRoom, DispatcherPriority.Render);
    }

    // ---------- the limits ----------

    private void PrepareSize()
    {
        LeastBodyWidth = _designWidth;
        MinWidth = Math.Min(_designWidth, NarrowestWidth);
        MinHeight = ShortestHeight;
        _scroller.Style = (Style)Application.Current.FindResource("Petal.BodyScroller");
        _scroller.Content = Body;
        _scroller.PreviewMouseWheel += OnBodyWheel;
        _scroller.SizeChanged += (_, _) =>
        {
            FitBodyWidth();
            AskToShare();
        };
        Body.SizeChanged += (_, _) => AskToShare();
        SizeChanged += OnContentSized;
        StateChanged += (_, _) => OnState();
        LocationChanged += (_, _) =>
        {
            if (!_full)
                LimitHeight();
        };
        Loaded += (_, _) =>
        {
            LimitHeight();
            KeepOnScreen();
        };
    }

    /// <summary>Gives the whole of the window between title and footer to a layout that scrolls and grows by itself.</summary>
    protected void FillWindow(UIElement content)
    {
        _followsContent = false;
        SizeToContent = SizeToContent.Manual;
        _scroller.Content = null;
        _bodyHost.Content = content;
    }

    /// <summary>The work area the window is on, in physical pixels, with the screen's scale.</summary>
    private (RECT Work, double Scale) Screen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var r))
            return ScreenAt(new POINT(r.Left + r.Width / 2, r.Top + r.Height / 2));
        return ScreenAt(new POINT((int)SystemParameters.WorkArea.Left + 1, (int)SystemParameters.WorkArea.Top + 1));
    }

    private static (RECT Work, double Scale) ScreenAt(POINT point)
    {
        var (_, work, scale) = MonitorAt(point);
        return (TestWorkArea ?? work, scale);
    }

    /// <summary>As tall as the content, and no taller than the screen; the user's own size has no limit but the screen's.</summary>
    private void LimitHeight() => LimitHeight(Screen());

    private void LimitHeight((RECT Work, double Scale) screen)
    {
        double most = Math.Floor(screen.Work.Height / screen.Scale - 2 * Edge), widest = Math.Floor(screen.Work.Width / screen.Scale - 2 * Edge);
        // On a small screen (or a much enlarged one) even the least size gives way.
        if (MinHeight > most)
            MinHeight = most;
        if (MinWidth > widest)
            MinWidth = widest;
        _surface.MaxHeight = SizeToContent == SizeToContent.Manual ? double.PositiveInfinity : most;
        if (!_sizing && !_full && Width > widest && (SizeToContent != SizeToContent.Manual || !IsLoaded))
            Width = widest;
        // One with a height of its own, before it is first shown.
        if (!_full && !IsLoaded && Height > most)
            Height = most;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // Windows tells WPF the user is sizing the window, and WPF turns this off.
        if (e.Property == SizeToContentProperty && IsInitialized && _scroller?.Content is not null)
        {
            LimitHeight();
            if (SizeToContent == SizeToContent.Manual)
                AskToShare();
            else
                ShareRoom();
        }
    }

    /// <summary>Narrower than the body can be, it keeps its width and scrolls sideways.</summary>
    private void FitBodyWidth()
    {
        double width = _scroller.ActualWidth, least = Math.Min(LeastBodyWidth, _designWidth);
        bool narrow = width < least - 0.5;
        Body.Width = narrow ? least - Body.Margin.Left - Body.Margin.Right : double.NaN;
        _scroller.HorizontalScrollBarVisibility = narrow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    // ---------- staying on the screen ----------

    /// <summary>When the content grows, the window moves up as far as it must for its footer to stay in sight.</summary>
    private void OnContentSized(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || _full || _sizing || WindowState != WindowState.Normal || SizeToContent == SizeToContent.Manual || !e.HeightChanged
            || e.NewSize.Height <= e.PreviousSize.Height || e.PreviousSize.Height <= 0)
            return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(hwnd, out var r))
            return;
        var (work, scale) = Screen();
        // Where the user has put it partly out of sight, it stays.
        if (r.Top + e.PreviousSize.Height * scale > work.Bottom + 1 || r.Top < work.Top || r.Left >= work.Right || r.Right <= work.Left)
            return;
        Place(hwnd, r, r.Left, r.Top, r.Width, (int)Math.Ceiling(e.NewSize.Height * scale), work, scale);
    }

    /// <summary>Brings the window wholly onto the screen it is on; one on no screen is left alone.</summary>
    private void KeepOnScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_full || WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var r))
            return;
        var (work, scale) = Screen();
        if (r.Left >= work.Right || r.Right <= work.Left || r.Top >= work.Bottom || r.Bottom <= work.Top)
            return;
        Place(hwnd, r, r.Left, r.Top, r.Width, r.Height, work, scale);
    }

    private static void Place(IntPtr hwnd, RECT now, int x, int y, int width, int height, RECT work, double scale)
    {
        int edge = (int)Math.Round(Edge * scale);
        // Larger than the screen, it starts at the top and the start of it.
        x = OnScreen.Inside(x, width, work.Left + edge, work.Right - edge);
        y = OnScreen.Inside(y, height, work.Top + edge, work.Bottom - edge);
        if (x != now.Left || y != now.Top)
            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Shows the window centred on a screen point (physical pixels), kept on that monitor.</summary>
    public void ShowNear(ScreenPoint at)
    {
        PutNear(at);
        Activate();
        // Bring to the front even though Explorer had focus during the drag.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>Shows the window there without bringing it to the front.</summary>
    internal void PutNear(ScreenPoint at)
    {
        var screen = ScreenAt(new POINT(at.X, at.Y));
        LimitHeight(screen);
        Opacity = 1;
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        // Twice: on a screen of another scale it takes that screen's size once it is there.
        for (int i = 0; i < 2; i++)
        {
            LimitHeight(screen);
            UpdateLayout();
            if (!GetWindowRect(hwnd, out var r))
                break;
            Place(hwnd, r, at.X - r.Width / 2, at.Y - r.Height / 2, r.Width, r.Height, screen.Work, screen.Scale);
        }
    }

    // ---------- made larger, smaller, maximized ----------

    private void OnState()
    {
        if (_full)
            return;
        if (WindowState == WindowState.Maximized)
        {
            SizeToContent = SizeToContent.Manual;
            // However it came about, WPF may already have put its height back to the content's.
            Dispatcher.BeginInvoke(FillScreen, DispatcherPriority.Render);
        }
        else if (WindowState == WindowState.Normal && _followsContent)
            SizeToContent = SizeToContent.Height;
        FitMaximized();
    }

    /// <summary>A window is maximized from its content's height only once it no longer follows it.</summary>
    private void ToggleMaximized()
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            return;
        }
        SizeToContent = SizeToContent.Manual;
        WindowState = WindowState.Maximized;
    }

    private void FillScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (WindowState != WindowState.Maximized || !GetWindowRect(hwnd, out var r))
            return;
        var (_, work, _) = MonitorAt(new POINT(r.Left + r.Width / 2, r.Top + r.Height / 2));
        if (r.Width < work.Width || r.Height < work.Height)
        {
            int frame = Math.Max(0, work.Left - r.Left);
            SetWindowPos(hwnd, IntPtr.Zero, work.Left - frame, work.Top - frame, work.Width + 2 * frame, work.Height + 2 * frame, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        FitMaximized();
    }

    /// <summary>
    /// Held against an edge of the screen the window is as tall as Windows makes it there; let go, it is as tall as its
    /// content again.
    /// </summary>
    private void FollowArranged(IntPtr hwnd, int height)
    {
        if (!_followsContent || WindowState != WindowState.Normal || _arranged == (TestArranged ?? IsWindowArranged(hwnd)))
            return;
        _arranged = !_arranged;
        if (!_arranged)
        {
            SizeToContent = SizeToContent.Height;
            return;
        }
        SizeToContent = SizeToContent.Manual;
        if (height > 0 && GetWindowRect(hwnd, out var r) && r.Height != height)
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, r.Width, height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>A maximized window reaches past the edges of the screen by its frame: the content stays within them.</summary>
    private void FitMaximized()
    {
        bool maximized = WindowState == WindowState.Maximized;
        double frame = 0;
        if (maximized && GetWindowRect(new WindowInteropHelper(this).Handle, out var r))
        {
            var (_, work, scale) = MonitorAt(new POINT(r.Left + r.Width / 2, r.Top + r.Height / 2));
            frame = Math.Max(0, (work.Left - r.Left) / scale);
        }
        _surface.Margin = new Thickness(frame);
        _maximize.ToolTip = L.T(maximized ? "Restore" : "Maximize");
    }

    private void Listen(IntPtr hwnd)
    {
        HwndSource.FromHwnd(hwnd)?.AddHook(OnMessage);
        if (!_full)
            SetWindowSubclass(hwnd, _first = OnFirst, 1, 0);
    }

    /// <summary>Before WPF, which puts its own height in place of the one Windows asks for.</summary>
    private IntPtr OnFirst(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data)
    {
        if (message == WM_WINDOWPOSCHANGING && !_arranged)
        {
            var asked = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((asked.Flags & SWP_NOSIZE) == 0)
                _askedHeight = asked.Height;
        }
        else if (message == WM_WINDOWPOSCHANGED && !_sizing && _followsContent && IsLoaded && _arranged != (TestArranged ?? IsWindowArranged(hwnd)))
        {
            int height = _askedHeight;
            Dispatcher.BeginInvoke(() => FollowArranged(hwnd, height), DispatcherPriority.Render);
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case WM_ENTERSIZEMOVE:
                _sizing = true;
                _heightBefore = GetWindowRect(hwnd, out var before) ? before.Height : 0;
                break;
            case WM_SYSCOMMAND when !_full && ((int)wParam & 0xFFF0) == SC_MAXIMIZE:
                SizeToContent = SizeToContent.Manual;
                break;
            case WM_EXITSIZEMOVE:
                _sizing = false;
                if (_arranged || (TestArranged ?? IsWindowArranged(hwnd)))
                {
                    FollowArranged(hwnd, _askedHeight);
                    break;
                }
                if (SizeToContent == SizeToContent.Manual && _followsContent && WindowState == WindowState.Normal && GetWindowRect(hwnd, out var after))
                {
                    // Only made wider or narrower: the height goes on following the content.
                    if (Math.Abs(after.Height - _heightBefore) <= 1)
                        SizeToContent = SizeToContent.Height;
                    else
                        _followsContent = false;
                }
                break;
            case WM_DISPLAYCHANGE or WM_SETTINGCHANGE when !_full:
                Dispatcher.BeginInvoke(() =>
                {
                    LimitHeight();
                    KeepOnScreen();
                });
                break;
        }
        return IntPtr.Zero;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_full)
            Dispatcher.BeginInvoke(() => LimitHeight());
    }

    // ---------- the wheel ----------

    /// <summary>
    /// The wheel scrolls what is under the pointer, and the whole body once that has come to its end. A closed list of
    /// choices doesn't take the wheel: scrolling past it would change the choice.
    /// </summary>
    private void OnBodyWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || _scroller.ScrollableHeight <= 0 || Keyboard.Modifiers != ModifierKeys.None)
            return;
        var node = e.OriginalSource as DependencyObject;
        while (node is not null && !ReferenceEquals(node, _scroller))
        {
            if ((bool)node.GetValue(UsesWheelProperty) || node is ComboBox { IsDropDownOpen: true })
                return;
            if (node is ScrollViewer { ScrollableHeight: > 0 } inner && (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight - 0.5))
                return;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        // Not under the body at all: an open list or a menu above it.
        if (node is null)
            return;
        e.Handled = true;
        _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset - e.Delta * 0.5);
    }
}
