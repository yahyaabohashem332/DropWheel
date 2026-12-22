using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Petal.App.Localization;
using Petal.App.Settings;
using static Petal.App.Interop.NativeMethods;
using CaptureItem = global::Windows.Graphics.Capture.GraphicsCaptureItem;
using CapturePool = global::Windows.Graphics.Capture.Direct3D11CaptureFramePool;
using CaptureSession = global::Windows.Graphics.Capture.GraphicsCaptureSession;
using D3DDevice = global::Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice;
using PixelFormat = global::Windows.Graphics.DirectX.DirectXPixelFormat;

namespace Petal.App.Screen;

/// <summary>
/// The frame counter: how many pictures the game in front puts on the screen a second, and its 1% low, in a small
/// panel in a corner of its screen. Nothing is put into the game: Windows tells, through the window capture screen
/// recorders use, each time the game's window shows a new picture, and the pictures themselves are let go at once.
/// It follows whichever window is in front. The panel lets clicks through and stays out of screenshots and recordings.
/// </summary>
public static class FpsMeter
{
    private static Meter? _meter;
    private static Window? _panel;
    private static TextBlock? _rate, _low;
    private static DispatcherTimer? _tick;
    private static IntPtr _target, _panelMonitor;

    public static bool IsOn => _tick is not null;

    /// <summary>For tests: the meter's last reading.</summary>
    internal static int? Shown { get; private set; }

    public static void Toggle()
    {
        if (IsOn)
            Stop();
        else
            Start();
    }

    public static void Start()
    {
        if (IsOn)
            return;
        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => Update();
        _tick.Start();
        Update();
    }

    public static void Stop()
    {
        _tick?.Stop();
        _tick = null;
        _meter?.Dispose();
        _meter = null;
        _target = IntPtr.Zero;
        _panel?.Close();
        _panel = null;
        _panelMonitor = IntPtr.Zero;
        Shown = null;
    }

    /// <summary>For tests: measures this window, whatever is in front.</summary>
    internal static void Follow(IntPtr window) => _follow = window;

    private static IntPtr _follow;

    private static void Update()
    {
        var front = _follow != IntPtr.Zero ? _follow : GetForegroundWindow();
        if (Worth(front) && front != _target)
            Measure(front);
        if (_target != IntPtr.Zero && !IsWindow(_target))
        {
            _meter?.Dispose();
            _meter = null;
            _target = IntPtr.Zero;
        }
        Show();
    }

    /// <summary>A window worth measuring: not the desktop or taskbar, and not one of DropWheel's (the wheel opened over the game).</summary>
    private static bool Worth(IntPtr window)
    {
        if (window == IntPtr.Zero || GameMode.IsShell(ClassNameOf(window)))
            return false;
        GetWindowThreadProcessId(window, out uint pid);
        return pid != Environment.ProcessId || window == _follow;
    }

    private static void Measure(IntPtr window)
    {
        _meter?.Dispose();
        _meter = null;
        _target = window;
        try
        {
            _meter = new Meter(window);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            // Some windows can't be captured (an elevated program, a protected video): nothing to count there.
            Log.Info($"The frame counter can't watch this window: {ex.Message}");
        }
    }

    private static void Show()
    {
        var now = Meter.Now();
        int? rate = _meter?.Rate.PerSecond(now);
        double? low = _meter?.Rate.OnePercentLow(now);
        Shown = rate;
        Place();
        if (_rate is not null && _low is not null)
            Write(_rate, _low, rate, low);
    }

    private static void Write(TextBlock rateText, TextBlock lowText, int? rate, double? low)
    {
        rateText.Text = rate?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "–";
        rateText.Foreground = rate is { } r ? Shade(FrameRate.Grade(r)) : Brushes.White;
        lowText.Text = low is { } l ? L.F("1% low {0}", Math.Round(l).ToString(System.Globalization.CultureInfo.InvariantCulture)) : L.T("Frames a second");
    }

    /// <summary>The panel: the rate large in its colour, "FPS", and the 1% low under it.</summary>
    private static Border Card(out TextBlock rate, out TextBlock low)
    {
        rate = new TextBlock { FontSize = 26, FontWeight = FontWeights.Bold, Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI"), VerticalAlignment = VerticalAlignment.Bottom };
        var unit = new TextBlock { Text = "FPS", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), Margin = new Thickness(5, 0, 0, 5), VerticalAlignment = VerticalAlignment.Bottom };
        low = new TextBlock { FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)) };
        // The number reads left to right in every language, at the start of the line (the right, in Arabic).
        var top = new StackPanel { Orientation = Orientation.Horizontal, FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Left };
        top.Children.Add(rate);
        top.Children.Add(unit);
        var body = new StackPanel { Margin = new Thickness(12, 4, 12, 6) };
        body.Children.Add(top);
        body.Children.Add(low);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x0E, 0x10, 0x16)),
            CornerRadius = new CornerRadius(10),
            Child = body,
        };
    }

    /// <summary>The panel over a game's scene, in the corner chosen: one reading for each colour.</summary>
    internal static Window ForSnapshot()
    {
        const int w = 960, h = 300;
        var grid = new Grid { Width = w, Height = h, FlowDirection = FlowDirection.LeftToRight };
        grid.Children.Add(new Image { Source = LiveTranslation.SampleScene(w, h), Width = w, Height = h });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14) };
        foreach (var (rate, low) in new (int?, double?)[] { (144, 97.6), (42, 28.2), (24, null), (null, null) })
        {
            var card = Card(out var rateText, out var lowText);
            Write(rateText, lowText, rate, low);
            card.Width = 124;
            card.Height = 58;
            card.Margin = new Thickness(10, 0, 0, 0);
            card.FlowDirection = L.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            row.Children.Add(card);
        }
        grid.Children.Add(row);
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x18)),
            Content = new Border { Padding = new Thickness(16), Child = grid },
        };
        L.Apply(window);
        return window;
    }

    private static Brush Shade(string grade) => grade switch
    {
        "smooth" => new SolidColorBrush(Color.FromRgb(0x5D, 0xE0, 0x8A)),
        "playable" => new SolidColorBrush(Color.FromRgb(0xF5, 0xC5, 0x42)),
        _ => new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)),
    };

    /// <summary>The panel in its corner of the screen the measured window is on (or the pointer's, before any).</summary>
    private static void Place()
    {
        IntPtr monitor;
        RECT bounds;
        double scale;
        if (_target != IntPtr.Zero)
        {
            monitor = MonitorFromWindow(_target, 2);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(monitor, ref info);
            bounds = info.rcMonitor;
            scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : 1;
        }
        else
        {
            GetCursorPos(out var pointer);
            (bounds, _, scale) = MonitorAt(pointer);
            monitor = MonitorFromPoint(pointer, 2);
        }
        if (_panel is not null && monitor == _panelMonitor)
            return;
        _panel?.Close();
        _panelMonitor = monitor;
        int width = (int)Math.Round(124 * scale), height = (int)Math.Round(58 * scale), margin = (int)Math.Round(14 * scale);
        var corner = Corner(SettingsStore.Current.FpsCorner, bounds, width, height, margin);
        var card = Card(out var rateText, out var lowText);
        (_rate, _low) = (rateText, lowText);
        var window = new MonitorWindow(corner, clickThrough: true, noActivate: true, hideFromCapture: true) { Content = card };
        // The layout is in device pixels: WPF's own scale is taken back so the card is the same size on every screen.
        window.SourceInitialized += (_, _) => card.LayoutTransform = new ScaleTransform(scale / window.Scale, scale / window.Scale);
        window.Show();
        _panel = window;
    }

    /// <summary>Where the panel goes on a monitor, by the corner chosen in Settings.</summary>
    internal static RECT Corner(string corner, RECT monitor, int width, int height, int margin)
    {
        bool left = corner is "TopLeft" or "BottomLeft", bottom = corner is "BottomLeft" or "BottomRight";
        int x = left ? monitor.Left + margin : monitor.Right - margin - width;
        int y = bottom ? monitor.Bottom - margin - height : monitor.Top + margin;
        return new RECT { Left = x, Top = y, Right = x + width, Bottom = y + height };
    }

    /// <summary>One window watched through Windows' capture: each new picture's moment is kept, the picture let go.</summary>
    private sealed class Meter : IDisposable
    {
        private readonly CapturePool _pool;
        private readonly CaptureSession _session;
        private readonly D3DDevice _device;

        public FrameRate Rate { get; } = new();

        public Meter(IntPtr window)
        {
            var item = Capture.ItemFor(window);
            _device = Capture.Device();
            _pool = CapturePool.CreateFreeThreaded(_device, PixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
            _pool.FrameArrived += (pool, _) =>
            {
                using var frame = pool.TryGetNextFrame();
                if (frame is not null)
                    Rate.Add(frame.SystemRelativeTime);
            };
            _session = _pool.CreateCaptureSession(item);
            _session.IsCursorCaptureEnabled = false;
            Capture.NoBorder(_session);
            _session.StartCapture();
        }

        /// <summary>The clock the frames' moments are on.</summary>
        public static TimeSpan Now() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

        public void Dispose()
        {
            _session.Dispose();
            _pool.Dispose();
            _device.Dispose();
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
}

/// <summary>Windows' window capture, reached through its native interfaces where the projection has none.</summary>
internal static unsafe class Capture
{
    private static readonly Guid InteropIid = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid ItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid DxgiDeviceIid = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid Session3Iid = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");

    public static CaptureItem ItemFor(IntPtr window)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out var hstring));
        IntPtr factory;
        try
        {
            var iid = InteropIid;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstring, ref iid, out factory));
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
        IntPtr raw;
        try
        {
            var create = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)factory)[3];
            var itemIid = ItemIid;
            Marshal.ThrowExceptionForHR(create(factory, window, &itemIid, &raw));
        }
        finally
        {
            Marshal.Release(factory);
        }
        try
        {
            return CaptureItem.FromAbi(raw);
        }
        finally
        {
            Marshal.Release(raw);
        }
    }

    public static D3DDevice Device()
    {
        const int Hardware = 1, Warp = 5;
        const uint BgraSupport = 0x20, SdkVersion = 7;
        int hr = D3D11CreateDevice(IntPtr.Zero, Hardware, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, out var device, out _, out var context);
        if (hr < 0)
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, Warp, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, out device, out _, out context));
        Marshal.Release(context);
        try
        {
            var iid = DxgiDeviceIid;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out var dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable));
                try
                {
                    return WinRT.MarshalInterface<D3DDevice>.FromAbi(inspectable);
                }
                finally
                {
                    Marshal.Release(inspectable);
                }
            }
            finally
            {
                Marshal.Release(dxgi);
            }
        }
        finally
        {
            Marshal.Release(device);
        }
    }

    /// <summary>No yellow frame drawn round the game (Windows 11): where Windows has no such choice, the frame stays.</summary>
    public static void NoBorder(CaptureSession session)
    {
        var native = ((WinRT.IWinRTObject)session).NativeObject.ThisPtr;
        var iid = Session3Iid;
        if (Marshal.QueryInterface(native, in iid, out var session3) < 0)
            return;
        try
        {
            var put = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)(*(IntPtr**)session3)[7];
            int hr = put(session3, 0);
            if (hr < 0)
                Log.Info($"The capture frame stays round the window ({hr:X8})");
        }
        finally
        {
            Marshal.Release(session3);
        }
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels, uint levels, uint sdkVersion, out IntPtr device, out int level, out IntPtr context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);
}
