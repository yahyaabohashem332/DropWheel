using System.Windows.Threading;
using Petal.App.Input;
using Petal.App.Settings;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Overlay;

/// <summary>
/// Turns raw input into wheel commands. A drag is "press, then move past the system drag
/// threshold". Tapping exactly one mapped modifier during that drag opens its wheel; tapping
/// another switches wheels in place. Releasing the key does nothing: the wheel stays until the drop.
/// Pressing the key just before the drag starts also counts.
/// A drag that starts in a design app (<see cref="DesignApps"/>) leaves the keys to the app while it stays in its
/// window: the wheel opens once the pointer is out of the window with a wheel's key down, or a key is tapped out there.
/// </summary>
public sealed class GestureController : IDisposable
{
    private readonly GlobalInputHook _hook = new();
    private readonly WheelWindow _wheel;
    private readonly Dispatcher _ui;
    private readonly int _thresholdX = Math.Max(4, GetSystemMetrics(SM_CXDRAG));
    private readonly int _thresholdY = Math.Max(4, GetSystemMetrics(SM_CYDRAG));

    // Hook-thread state.
    private bool _pressed;
    private bool _dragging;
    private bool _wheelRequested;
    private ScreenPoint _pressPoint;
    private ScreenPoint _cursor;
    private WheelMode? _pending;
    // The window of the design app the drag started in, while the pointer is still inside it.
    private RECT? _guard;
    private readonly HeldModifiers _held;
    // The side button press kept from the app below, whose release is kept too.
    private int _keptButton;

    public GestureController(WheelWindow wheel, Dispatcher ui) : this(wheel, ui, null)
    {
    }

    /// <summary>For tests: the keyboard as they say it is, and nothing put on screen.</summary>
    internal GestureController(WheelWindow wheel, Dispatcher ui, Func<ModifierKey, bool>? isDown)
    {
        _wheel = wheel;
        _ui = ui;
        _held = new HeldModifiers(isDown);
        _hook.LeftButtonDown += OnDown;
        _hook.LeftButtonUp += OnUp;
        _hook.MouseMoved += OnMove;
        _hook.ModifierDown += OnModifierDown;
        _hook.ModifierUp += OnModifierUp;
        _hook.EscapePressed += OnEscape;
        _hook.SideButtonDown = OnSideButton;
        _hook.SideButtonUp = OnSideButtonUp;
        _hook.WheelTurned = OnWheelTurned;
        _hook.AddKeyFilter(OnKey);
    }

    private const int VK_SPACE = 0x20;
    private const int VK_BACK = 0x08;
    private bool _spaceDown;

    /// <summary>
    /// While a dragged file's wheel is open, Space makes the petal under the pointer a step and Backspace
    /// takes the last one back; both are kept from the app below, which is busy with the drag anyway.
    /// </summary>
    private bool OnKey(int vk, bool down)
    {
        if (vk is not (VK_SPACE or VK_BACK) || !_dragging || !_wheelRequested || !_wheel.ShowsFiles)
        {
            if (vk == VK_SPACE && !down)
                _spaceDown = false;
            return false;
        }
        if (vk == VK_SPACE)
        {
            if (down && !_spaceDown)
                _ui.BeginInvoke(DispatcherPriority.Send, _wheel.AddStep);
            _spaceDown = down;
        }
        else if (down)
        {
            _ui.BeginInvoke(DispatcherPriority.Send, _wheel.RemoveStep);
        }
        return true;
    }

    /// <summary>The side button chosen in Settings went down, at this point.</summary>
    public Action<ScreenPoint>? MouseTriggerPressed { get; set; }

    private static bool Trigger(int button) =>
        !Settings.Paused && !Shell.Packaged.Locked && Settings.MouseButton switch
        {
            Wheels.MouseTrigger.Back => button == 1,
            Wheels.MouseTrigger.Forward => button == 2,
            _ => false,
        };

    private bool OnSideButton(int button, ScreenPoint at)
    {
        if (!Trigger(button) || _pressed)
            return false;
        _keptButton = button;
        _ui.BeginInvoke(DispatcherPriority.Send, () => MouseTriggerPressed?.Invoke(at));
        return true;
    }

    /// <summary>A release is kept from the app below only when its press was, so no app is left with the button held.</summary>
    private bool OnSideButtonUp(int button)
    {
        if (_keptButton != button)
            return false;
        _keptButton = 0;
        return true;
    }

    /// <summary>While a dragged file's wheel is open, the mouse wheel goes to the next wheel instead of scrolling the window below.</summary>
    private bool OnWheelTurned(int delta)
    {
        // Once the wheel has given up (not a file being dragged), the turn scrolls the app below as usual.
        if (!_dragging || !_wheelRequested || !Settings.ScrollSwitchesWheels || !_wheel.ShowsFiles)
            return false;
        _ui.BeginInvoke(DispatcherPriority.Send, () => _wheel.Step(delta < 0 ? 1 : -1));
        return true;
    }

    public void Start() => _hook.Start();

    public bool IsDragging => Volatile.Read(ref _dragging);

    private static AppSettings Settings => SettingsStore.Current;

    /// <summary>The design app's window under a press, if any (tests give their own).</summary>
    internal Func<ScreenPoint, RECT?> DesignWindowAt { get; set; } = DesignApps.WindowAt;

    /// <summary>The wheel was asked to open, or to change to this mode (for tests).</summary>
    internal event Action<WheelMode>? OpenRequested;

    private WheelMode? ModeFor(ModifierKey key)
    {
        var s = Settings;
        if (key == s.ConvertKey) return WheelMode.Conversions;
        if (key == s.ToolsKey) return WheelMode.Tools;
        if (key == s.ActionsKey) return WheelMode.Actions;
        return null;
    }

    internal void OnDown(ScreenPoint p)
    {
        _pressed = true;
        _dragging = false;
        _wheelRequested = false;
        _pressPoint = p;
        _cursor = p;
        _guard = Settings.Paused ? null : DesignWindowAt(p);
        // A key already held when the press starts counts as a request, as if tapped now; in a design app it is the app's.
        _pending = _guard is null && _held.Only() is { } only ? ModeFor(only) : null;
        _ui.BeginInvoke(DispatcherPriority.Send, () => _wheel.BeginSession(p));
    }

    internal void OnMove(ScreenPoint p)
    {
        _cursor = p;
        if (!_pressed)
            return;
        if (!_dragging && (Math.Abs(p.X - _pressPoint.X) > _thresholdX || Math.Abs(p.Y - _pressPoint.Y) > _thresholdY))
        {
            _dragging = true;
            if (_pending is { } mode)
                RequestOpen(mode);
        }
        // Out of the design app's window: from here the keys are DropWheel's, and one held down now opens the wheel.
        if (_dragging && _guard is { } window && !DesignApps.Inside(window, p))
        {
            _guard = null;
            if (!_wheelRequested && !Settings.Paused && !Shell.Packaged.Locked && _held.Only() is { } key && ModeFor(key) is { } held)
                RequestOpen(held);
        }
    }

    internal void OnUp(ScreenPoint p)
    {
        _pressed = false;
        _dragging = false;
        _pending = null;
        _guard = null;
        if (_wheelRequested)
            _ui.BeginInvoke(DispatcherPriority.Send, () => _wheel.PointerReleased());
        _wheelRequested = false;
    }

    internal void OnModifierDown(ModifierKey key)
    {
        if (!_held.Press(key))
            return; // auto-repeat
        if (_held.Count != 1 || Settings.Paused || Shell.Packaged.Locked || ModeFor(key) is not { } mode)
            return;
        // Pressed, or held down, in a design app's window: the app's key (Shift for a straight line, Alt to copy).
        if (!_pressed || _guard is not null)
            return;
        if (_dragging)
            RequestOpen(mode);
        else
            _pending = mode;
    }

    internal void OnModifierUp(ModifierKey key) => _held.Release(key);

    private void RequestOpen(WheelMode mode)
    {
        // Paused (or the trial over): a key held before the drag mustn't open it either.
        if (Settings.Paused)
            return;
        _wheelRequested = true;
        OpenRequested?.Invoke(mode);
        var at = _cursor;
        _ui.BeginInvoke(DispatcherPriority.Send, () =>
        {
            if (_wheel.IsOpen)
                _wheel.SwitchMode(mode);
            else
                _wheel.Open(at, mode);
        });
    }

    private void OnEscape()
    {
        _pending = null;
        if (_wheelRequested)
            _ui.BeginInvoke(DispatcherPriority.Send, _wheel.Cancel);
        else
            _ui.BeginInvoke(DispatcherPriority.Send, _wheel.EscapeElsewhere);
        _wheelRequested = false;
    }

    public void Dispose() => _hook.Dispose();
}

/// <summary>
/// The Shift, Ctrl, Alt and Windows keys held down, from the hook's events. A key let go on the lock screen, a
/// UAC prompt or Ctrl+Alt+Del never reaches the hook, so the keyboard is asked whether the others are really
/// still down before they are counted.
/// </summary>
internal sealed class HeldModifiers(Func<ModifierKey, bool>? isDown = null)
{
    private readonly HashSet<ModifierKey> _held = [];
    private readonly Func<ModifierKey, bool> _isDown = isDown ?? KeyText.Down;

    public int Count => _held.Count;

    /// <summary>The key went down; false when it was already held (auto-repeat).</summary>
    public bool Press(ModifierKey key)
    {
        // The key being pressed isn't down yet for the keyboard while the hook is told about it.
        _held.RemoveWhere(k => k != key && !_isDown(k));
        return _held.Add(key);
    }

    public void Release(ModifierKey key) => _held.Remove(key);

    /// <summary>The one key held now, or null for none or several.</summary>
    public ModifierKey? Only()
    {
        _held.RemoveWhere(k => !_isDown(k));
        return _held.Count == 1 ? _held.First() : null;
    }
}
