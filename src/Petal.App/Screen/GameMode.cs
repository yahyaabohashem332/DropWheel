using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Petal.App.Settings;
using static Petal.App.Interop.NativeMethods;

namespace Petal.App.Screen;

/// <summary>
/// Game mode: while a game is played, DropWheel's own work gives way to it. The search index stops reading files (a
/// game played with a controller leaves the keyboard and mouse still, which looked like a PC nobody uses), DropWheel and
/// the programs it started (FFmpeg, the AI models' servers) run below the game, and the cards that come by themselves
/// (an update, Today's Review) wait. Whatever the user asks for still runs. It turns on with its petal, and by itself
/// while something fills the screen (a game, a film), unless the user turned it off for that window.
/// </summary>
public static class GameMode
{
    private static DispatcherTimer? _watch;
    private static bool _manual, _auto, _applied;
    private static IntPtr _dismissedFor;
    private static DateTime _since;
    private static ProcessPriorityClass? _ownBefore;
    private static readonly Dictionary<int, DateTime> Lowered = [];

    /// <summary>The pure decision, kept apart so it can be tried without a screen.</summary>
    internal readonly record struct State(bool Manual, bool Auto, IntPtr DismissedFor)
    {
        public bool On => Manual || Auto;

        /// <summary>The petal pressed: on when it was off; off when it was on, and not again by itself for this window.</summary>
        public State Toggled(IntPtr front) => On ? new(false, false, Auto ? front : IntPtr.Zero) : new(true, Auto, IntPtr.Zero);

        /// <summary>What filling the screen does now: a window the user turned it off for doesn't turn it on again (after a look at the desktop either), until another fills the screen.</summary>
        public State Watched(IntPtr front, bool fills)
        {
            var dismissed = fills && front != DismissedFor ? IntPtr.Zero : DismissedFor;
            return new(Manual, fills && front != dismissed, dismissed);
        }
    }

    public static bool IsOn => _manual || _auto;

    /// <summary>Turned on by itself, because something fills the screen.</summary>
    public static bool IsAutomatic => _auto && !_manual;

    public static event Action? Changed;

    /// <summary>Starts watching for a game that fills the screen (every two seconds, with nothing more than a look at the window in front).</summary>
    public static void Start()
    {
        if (_watch is not null)
            return;
        _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _watch.Tick += (_, _) => Watch();
        _watch.Start();
    }

    public static void Stop()
    {
        _watch?.Stop();
        _watch = null;
        _manual = _auto = false;
        Apply();
    }

    public static void Toggle()
    {
        var state = new State(_manual, _auto, _dismissedFor).Toggled(GetForegroundWindow());
        (_manual, _auto, _dismissedFor) = (state.Manual, state.Auto, state.DismissedFor);
        Apply();
    }

    private static void Watch()
    {
        var front = GetForegroundWindow();
        bool fills = SettingsStore.Current.GameModeAuto && FillsScreen(front);
        var state = new State(_manual, _auto, _dismissedFor).Watched(front, fills);
        (_manual, _auto, _dismissedFor) = (state.Manual, state.Auto, state.DismissedFor);
        Apply();
        // A recording started or ended meanwhile: DropWheel's own place follows.
        if (_applied)
            PlaceSelf();
    }

    private static void Apply()
    {
        bool on = IsOn;
        if (on == _applied)
            return;
        _applied = on;
        if (on)
        {
            _since = DateTime.Now;
            PlaceSelf();
            LowerChildren();
            Log.Info($"Game mode on{(IsAutomatic ? " (something fills the screen)" : "")}");
        }
        else
        {
            Restore();
            Log.Info("Game mode off");
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// DropWheel itself below the game, so the programs it starts are too (Windows gives a new program the place of
    /// the one that starts it, when that is below normal). Not while it records the screen: its frames keep time.
    /// </summary>
    private static void PlaceSelf()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var want = ScreenRecorder.IsRecording ? ProcessPriorityClass.Normal : ProcessPriorityClass.BelowNormal;
            _ownBefore ??= self.PriorityClass;
            if (_ownBefore == ProcessPriorityClass.Normal && self.PriorityClass != want)
                self.PriorityClass = want;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Error(ex, "Placing DropWheel below the game");
        }
    }

    /// <summary>The programs DropWheel had already started, at their usual place, go below the game too.</summary>
    private static void LowerChildren()
    {
        foreach (int id in ChildrenOf(Environment.ProcessId))
        {
            try
            {
                using var child = Process.GetProcessById(id);
                if (child.PriorityClass != ProcessPriorityClass.Normal)
                    continue;
                child.PriorityClass = ProcessPriorityClass.BelowNormal;
                Lowered[id] = child.StartTime;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    /// <summary>
    /// Everything back at its place: DropWheel, the programs it lowered, and those it started meanwhile (they had
    /// taken its lower place), except Instant Replay's, which always runs below everything.
    /// </summary>
    private static void Restore()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            if (_ownBefore is { } before && self.PriorityClass != before)
                self.PriorityClass = before;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Error(ex, "Putting DropWheel back at its place");
        }
        _ownBefore = null;
        int? replay = InstantReplay.ProcessId;
        foreach (int id in ChildrenOf(Environment.ProcessId))
        {
            if (id == replay)
                continue;
            try
            {
                using var child = Process.GetProcessById(id);
                bool ours = Lowered.TryGetValue(id, out var started) && started == child.StartTime || child.StartTime >= _since;
                if (ours && child.PriorityClass == ProcessPriorityClass.BelowNormal)
                    child.PriorityClass = ProcessPriorityClass.Normal;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        Lowered.Clear();
    }

    /// <summary>The window in front fills its monitor (a game, a film): Windows says so, or its size says so.</summary>
    internal static bool FillsScreen(IntPtr front)
    {
        if (front == IntPtr.Zero || IsShell(ClassNameOf(front)))
            return false;
        GetWindowThreadProcessId(front, out uint pid);
        if (pid == Environment.ProcessId)
            return false;
        if (SHQueryUserNotificationState(out int state) == 0 && state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN)
            return true;
        if (!GetWindowRect(front, out var window))
            return false;
        var monitor = MonitorFromWindow(front, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfo(monitor, ref info) && Covers(window, info.rcMonitor);
    }

    /// <summary>The window covers the whole monitor (a borderless game may reach past its edges).</summary>
    internal static bool Covers(RECT window, RECT monitor) =>
        window.Left <= monitor.Left && window.Top <= monitor.Top && window.Right >= monitor.Right && window.Bottom >= monitor.Bottom;

    /// <summary>The desktop and the taskbar fill the screen too, and are no game.</summary>
    internal static bool IsShell(string windowClass) => windowClass is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "";

    /// <summary>The programs a process started, still running.</summary>
    internal static List<int> ChildrenOf(int parent)
    {
        var children = new List<int>();
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            return children;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                if (entry.th32ParentProcessID == parent && entry.th32ProcessID != parent)
                    children.Add((int)entry.th32ProcessID);
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return children;
    }

    private const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const uint TH32CS_SNAPPROCESS = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
    private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
}
