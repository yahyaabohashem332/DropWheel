using System.Windows;
using System.Windows.Interop;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Interop;

/// <summary>Keeps a small floating window of the app in sight while what it holds grows.</summary>
internal static class OnScreen
{
    /// <summary>
    /// Whenever the window's content makes it larger, it moves as far as it must to stay on the screen it is on. One
    /// the user put partly past an edge stays where it is.
    /// </summary>
    public static void WhileGrowing(Window window, Func<bool>? unless = null) => window.SizeChanged += (_, e) =>
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (!window.IsLoaded || e.PreviousSize.Height <= 0 || unless?.Invoke() == true || !GetWindowRect(hwnd, out var r))
            return;
        var (_, work, scale) = MonitorAt(new POINT(r.Left + r.Width / 2, r.Top + r.Height / 2));
        int width = (int)Math.Ceiling(e.NewSize.Width * scale), height = (int)Math.Ceiling(e.NewSize.Height * scale);
        int y = e.HeightChanged && r.Top >= work.Top && r.Top + e.PreviousSize.Height * scale <= work.Bottom + 1 ? Inside(r.Top, height, work.Top, work.Bottom) : r.Top;
        int x = e.WidthChanged && r.Left >= work.Left && r.Left + e.PreviousSize.Width * scale <= work.Right + 1 ? Inside(r.Left, width, work.Left, work.Right) : r.Left;
        if (x != r.Left || y != r.Top)
            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    };

    /// <summary>
    /// Puts a window at this place and size in screen pixels. Twice: when it comes to a monitor with another scale,
    /// WPF answers Windows' change of scale by giving the window another size, and the second time puts that right.
    /// </summary>
    public static void Place(IntPtr hwnd, int x, int y, int width, int height, IntPtr after = default, uint flags = SWP_NOZORDER | SWP_NOACTIVATE)
    {
        SetWindowPos(hwnd, after, x, y, width, height, flags);
        if (!GetWindowRect(hwnd, out var r) || r.Left != x || r.Top != y || r.Width != width || r.Height != height)
            SetWindowPos(hwnd, after, x, y, width, height, flags);
    }

    /// <summary>Where a stretch of this length begins so that it lies between the two ends; at the first when it is too long.</summary>
    public static int Inside(int start, int length, int from, int to) => Math.Max(from, Math.Min(start, to - length));
}
