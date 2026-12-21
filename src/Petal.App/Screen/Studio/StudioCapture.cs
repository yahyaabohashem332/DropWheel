using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Petal.App.Input;
using Petal.App.Wheels;
using Petal.Core.Recording;
using SkiaSharp;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Screen.Studio;

/// <summary>
/// What a cinematic recording keeps beside its pictures: the pointer 120 times a second with its shape (Windows'
/// own shapes by name, any other taken from the screen once), each key typed with where the text cursor was, and
/// the shortcuts pressed. Typed letters are never kept — only that a key went down — so passwords stay private.
/// </summary>
internal sealed class StudioCapture
{
    private readonly RECT _area;
    private readonly Stopwatch _clock;
    private readonly string _folder;
    private readonly ConcurrentQueue<(double Time, int Key, int Held)> _keys = new();
    private readonly HashSet<int> _held = [];
    private readonly Dictionary<IntPtr, int> _shapeOf = [];
    private Thread? _thread;
    private volatile bool _stopping;
    private Action<int, bool>? _onKey;

    public List<PointerSample> Pointer { get; } = [];

    public List<KeySample> Keys { get; } = [];

    public List<TypingSample> Typing { get; } = [];

    public List<PointerShape> Shapes { get; } = [];

    public StudioCapture(RECT area, Stopwatch clock, string folder)
    {
        _area = area;
        _clock = clock;
        _folder = folder;
    }

    public void Start()
    {
        if (GlobalInputHook.Current is { } hook)
        {
            // The hook's own thread must be let go at once: the key is only noted here, with which modifiers
            // Windows says are down at that moment.
            _onKey = (vk, down) => Noted(_clock.Elapsed.TotalSeconds, down ? vk : -vk, down ? HeldNow(vk, KeyText.Down) : 0);
            hook.KeyChanged += _onKey;
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "Petal studio pointer", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _stopping = true;
        if (_onKey is not null && GlobalInputHook.Current is { } hook)
            hook.KeyChanged -= _onKey;
        _onKey = null;
        _thread?.Join(2000);
        Drain();
    }

    private void Run()
    {
        // Windows' clock ticks every 15.6 ms unless asked for finer while this runs. Asking isn't always heeded (after a
        // studio export in the same process, sleeping 1 ms took a whole tick and the pointer came 64 times a second), so
        // the wait is a high-resolution timer's, which keeps its own time.
        TimeBeginPeriod(1);
        var wait = new PreciseWait();
        try
        {
            double next = 0;
            while (!_stopping)
            {
                double now = _clock.Elapsed.TotalSeconds;
                if (now < next)
                {
                    wait.Until(_clock, next * 1000);
                    continue;
                }
                // A steady 120 a second, catching up on a late sample rather than starting the count again from it;
                // after a long stall it starts afresh instead of sampling in a burst.
                next = now - next > 0.05 ? now + 1 / 120.0 : next + 1 / 120.0;
                Sample(now);
                Drain();
            }
        }
        finally
        {
            wait.Dispose();
            TimeEndPeriod(1);
        }
    }

    private void Sample(double time)
    {
        var info = new ScreenNative.CURSORINFO { cbSize = Marshal.SizeOf<ScreenNative.CURSORINFO>() };
        if (!ScreenNative.GetCursorInfo(ref info))
            return;
        bool showing = (info.flags & ScreenNative.CURSOR_SHOWING) != 0;
        int x = info.ptScreenPos.X, y = info.ptScreenPos.Y;
        bool inside = showing && x >= _area.Left && x < _area.Right && y >= _area.Top && y < _area.Bottom;
        var kind = PointerKinds.Of(info.hCursor);
        int shape = kind == PointerKind.Other ? ShapeOf(info.hCursor) : -1;
        if (kind == PointerKind.Other && shape < 0)
            kind = PointerKind.Arrow;
        lock (Pointer)
            Pointer.Add(new PointerSample(Math.Round(time, 4), x - _area.Left, y - _area.Top, inside, kind, shape));
    }

    /// <summary>The number of a shape not Windows' own, taken from the screen the first time it is seen (-1 when it can't be).</summary>
    private int ShapeOf(IntPtr cursor)
    {
        if (cursor == IntPtr.Zero)
            return -1;
        if (_shapeOf.TryGetValue(cursor, out int known))
            return known;
        int index = -1;
        try
        {
            if (PointerArt.CaptureNative(cursor) is { } taken)
            {
                index = Shapes.Count;
                var file = $"pointer{index}.png";
                using (var data = taken.Image.Encode(SKEncodedImageFormat.Png, 100))
                using (var stream = File.Create(Path.Combine(_folder, file)))
                    data.SaveTo(stream);
                Shapes.Add(new PointerShape(file, taken.HotX, taken.HotY, taken.Image.Width, taken.Image.Height));
                taken.Image.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            index = -1;
        }
        _shapeOf[cursor] = index;
        return index;
    }

    private static bool IsModifier(int vk) => vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    private const int CtrlHeld = 1, AltHeld = 2, ShiftHeld = 4, WinHeld = 8, KeyHeld = 16;

    /// <summary>A key going down (vk) or up (-vk), with <see cref="HeldNow"/> for a key going down.</summary>
    internal void Noted(double time, int key, int held) => _keys.Enqueue((time, key, held));

    /// <summary>
    /// The modifiers really down when a key goes down, asked of Windows rather than counted from the hook's events:
    /// a release that went to the secure desktop (Win+L, Ctrl+Alt+Del, a UAC prompt) would otherwise leave Win or Ctrl
    /// held for the rest of the recording, and every letter typed after would be kept as a shortcut. AltGr (Left Ctrl
    /// with Right Alt) types a character, so it is neither Ctrl nor Alt. <see cref="KeyHeld"/>: the key itself was
    /// down already, an auto-repeat.
    /// </summary>
    internal static int HeldNow(int vk, Func<int, bool> down)
    {
        var (ctrl, alt, shift, win) = InputVisualizer.Modifiers(down);
        return (ctrl ? CtrlHeld : 0) | (alt ? AltHeld : 0) | (shift ? ShiftHeld : 0) | (win ? WinHeld : 0) | (down(vk) ? KeyHeld : 0);
    }

    /// <summary>The keys noted since last time: shortcuts by name, typing by when and where.</summary>
    private void Drain()
    {
        while (_keys.TryDequeue(out var k))
        {
            int vk = Math.Abs(k.Key);
            if (k.Key < 0)
            {
                _held.Remove(vk);
                continue;
            }
            // A repeat only while the key is really down: a release Windows didn't report doesn't swallow the next press.
            bool repeat = !_held.Add(vk) && (k.Held & KeyHeld) != 0;
            if (IsModifier(vk) || repeat)
                continue;
            bool ctrl = (k.Held & CtrlHeld) != 0, alt = (k.Held & AltHeld) != 0;
            bool shift = (k.Held & ShiftHeld) != 0, win = (k.Held & WinHeld) != 0;
            var key = KeyInterop.KeyFromVirtualKey(vk);
            bool special = key is >= Key.F1 and <= Key.F24 or Key.Escape or Key.PrintScreen;
            if (ctrl || alt || win || special)
            {
                var parts = new List<string>();
                if (ctrl) parts.Add("Ctrl");
                if (alt) parts.Add("Alt");
                if (shift) parts.Add("Shift");
                if (win) parts.Add("Win");
                parts.Add(KeySender.NameOf(key));
                lock (Keys)
                    Keys.Add(new KeySample(Math.Round(k.Time, 3), string.Join(" + ", parts)));
                continue;
            }
            var (placed, cx, cy) = Caret();
            lock (Typing)
                Typing.Add(new TypingSample(Math.Round(k.Time, 3), cx, cy, placed));
        }
    }

    /// <summary>Where the text cursor is in the recording, when the app in front uses Windows' own and it is inside the area.</summary>
    private (bool Placed, double X, double Y) Caret()
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero)
            return (false, 0, 0);
        uint thread = GetWindowThreadProcessId(front, out _);
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(thread, ref info) || info.hwndCaret == IntPtr.Zero)
            return (false, 0, 0);
        var point = new POINT { X = info.rcCaret.Left, Y = (info.rcCaret.Top + info.rcCaret.Bottom) / 2 };
        if (!ClientToScreen(info.hwndCaret, ref point))
            return (false, 0, 0);
        if (point.X < _area.Left || point.X >= _area.Right || point.Y < _area.Top || point.Y >= _area.Bottom)
            return (false, 0, 0);
        return (true, point.X - _area.Left, point.Y - _area.Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref POINT point);
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint period);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint period);
}

/// <summary>Windows' own pointer shapes, known by the handles Windows hands every app for them.</summary>
internal static class PointerKinds
{
    private static readonly Dictionary<IntPtr, PointerKind> Known = Load();

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

    private static Dictionary<IntPtr, PointerKind> Load()
    {
        var map = new Dictionary<IntPtr, PointerKind>();
        foreach (var (id, kind) in new[]
        {
            (32512, PointerKind.Arrow), (32513, PointerKind.Text), (32514, PointerKind.Wait), (32515, PointerKind.Cross),
            (32642, PointerKind.SizeNWSE), (32643, PointerKind.SizeNESW), (32644, PointerKind.SizeWE), (32645, PointerKind.SizeNS),
            (32646, PointerKind.Move), (32648, PointerKind.No), (32649, PointerKind.Hand), (32650, PointerKind.Busy),
        })
        {
            var handle = LoadCursor(IntPtr.Zero, id);
            if (handle != IntPtr.Zero)
                map.TryAdd(handle, kind);
        }
        return map;
    }

    public static PointerKind Of(IntPtr cursor) => Known.TryGetValue(cursor, out var kind) ? kind : PointerKind.Other;
}
