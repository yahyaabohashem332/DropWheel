using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Petal.App.Localization;
using Petal.App.Tools;

namespace Petal.App.Util;

/// <summary>
/// What would be lost if DropWheel closed now: conversions under way, recordings that aren't saved yet. Quit and an
/// update's installation ask about it first, and Windows is asked to wait before it signs out or shuts down.
/// </summary>
internal static class RunningWork
{
    /// <param name="Name">What it is, in the interface's language ("Meeting Notes").</param>
    /// <param name="Finish">Ends it and saves it, for something that is recorded; null for a job that ends by itself.</param>
    /// <param name="Rescue">
    /// Called on the interface thread when Windows ends the session all the same: a second or two to close files so
    /// that what was recorded can still be used.
    /// </param>
    internal sealed record Item(string Name, Func<Task>? Finish, Action? Rescue);

    private static readonly List<Item> Items = [];
    private static HwndSource? _shield;

    /// <summary>Raised when something starts or ends, on whichever thread it did.</summary>
    public static event Action? Changed;

    public static IReadOnlyList<Item> Now
    {
        get
        {
            lock (Items)
                return Items.ToList();
        }
    }

    /// <summary>Names something under way until the returned object is disposed. May be called from any thread.</summary>
    public static IDisposable Begin(string name, Func<Task>? finish = null, Action? rescue = null)
    {
        var item = new Item(name, finish, rescue);
        lock (Items)
            Items.Add(item);
        Tell();
        return new Ended(item);
    }

    private sealed class Ended(Item item) : IDisposable
    {
        public void Dispose()
        {
            lock (Items)
            {
                int i = Items.FindIndex(x => ReferenceEquals(x, item));
                if (i < 0)
                    return;
                Items.RemoveAt(i);
            }
            Tell();
        }
    }

    private static void Tell()
    {
        Changed?.Invoke();
        if (_shield is { } shield)
            shield.Dispatcher.BeginInvoke(Reason);
    }

    /// <summary>
    /// Asks before DropWheel closes when something would be lost. Recordings are ended and saved if the user wants.
    /// </summary>
    /// <returns>True when DropWheel may close now.</returns>
    public static async Task<bool> MayCloseAsync()
    {
        var running = Now;
        var recorded = running.Where(r => r.Finish is not null).ToList();
        if (recorded.Count > 0)
        {
            var answer = Ask.Show(null, L.F("Not saved yet: {0}. Save before DropWheel closes?", Names(recorded.Select(r => r.Name))),
                "DropWheel", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);
            if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No))
                return false;
            if (answer == MessageBoxResult.Yes)
            {
                foreach (var item in recorded)
                {
                    try
                    {
                        await item.Finish!();
                    }
                    catch (Exception ex)
                    {
                        // Not saved: DropWheel stays, with whatever its own card says about it.
                        Log.Error(ex, $"Saving {item.Name} before closing");
                        return false;
                    }
                }
            }
        }
        var jobs = Now.Where(r => r.Finish is null).ToList();
        if (jobs.Count > 0 && !Ask.Confirm(null, L.F("Still working: {0}. Close DropWheel and lose this work?", Names(jobs.Select(j => j.Name))), "DropWheel"))
            return false;
        // Windows with something made in them that isn't saved ask for themselves, as their close button does.
        foreach (var window in Application.Current.Windows.OfType<ToolWindow>().Where(w => w.HasUnsavedWork).ToList())
        {
            window.Close();
            if (window.IsVisible)
                return false;
        }
        return true;
    }

    private static string Names(IEnumerable<string> names) => string.Join(L.IsArabic ? "، " : ", ", names.Distinct());

    // ---------- Windows signing out or shutting down ----------

    private const int WM_QUERYENDSESSION = 0x11, WM_ENDSESSION = 0x16;

    /// <summary>
    /// A window nobody sees, which Windows asks before it ends the session. Without one that answers, it would close
    /// DropWheel in the middle of a recording.
    /// </summary>
    public static void WatchSession()
    {
        if (_shield is not null)
            return;
        _shield = new HwndSource(new HwndSourceParameters("DropWheel") { WindowStyle = 0, Width = 0, Height = 0, PositionX = 0, PositionY = 0 });
        _shield.AddHook(Hook);
        Reason();
    }

    private static IntPtr Hook(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        if (message == WM_QUERYENDSESSION && MustWait)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (message == WM_ENDSESSION && w != IntPtr.Zero)
            RescueAll();
        return IntPtr.Zero;
    }

    private static bool MustWait => Now.Count > 0;

    internal static void RescueAll()
    {
        foreach (var item in Now)
        {
            try
            {
                item.Rescue?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Keeping {item.Name} as Windows closes");
            }
        }
    }

    private static void Reason()
    {
        if (_shield is not { IsDisposed: false } shield)
            return;
        var running = Now;
        if (running.Count > 0)
            ShutdownBlockReasonCreate(shield.Handle, L.F("Still working: {0}", Names(running.Select(r => r.Name))));
        else
            ShutdownBlockReasonDestroy(shield.Handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr window);
}
