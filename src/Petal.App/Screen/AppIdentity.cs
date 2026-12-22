using System.Diagnostics;
using System.Runtime.InteropServices;
using Petal.App.Wheels;

namespace Petal.App.Screen;

/// <summary>
/// Which app a window belongs to as Windows names it (its AppUserModelID: "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
/// for apps whose program can't be started by its path: Store apps, shown by Windows' frame for them, and packaged apps
/// whose program sits in WindowsApps, where only Windows may start it.
/// </summary>
internal static class AppIdentity
{
    /// <summary>The window's app id: the one set on the window, else its packaged process's, else the app shown in Windows' frame. Null for none.</summary>
    public static string? Of(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return null;
        if (OnWindow(window) is { } set)
            return set;
        GetWindowThreadProcessId(window, out var pid);
        if (OfProcess(pid) is { } packaged)
            return packaged;
        // Windows' frame for Store apps: the app itself is a child window of another process.
        string? hosted = null;
        EnumChildWindows(window, (child, _) =>
        {
            GetWindowThreadProcessId(child, out var childPid);
            if (childPid != pid && OfProcess(childPid) is { } id)
            {
                hosted = id;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return hosted;
    }

    /// <summary>A program that only Windows may start by its path: Store apps' frame, or a program in WindowsApps.</summary>
    public static bool StartedByWindowsOnly(string? exe) =>
        exe is not null && (exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            || string.Equals(System.IO.Path.GetFileName(exe), "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase));

    /// <summary>An id as Windows writes them: letters, digits and . _ - ! { } and spaces, nothing that could reach outside shell:AppsFolder.</summary>
    public static bool Plausible(string? id) =>
        id is { Length: > 0 and < 512 } && !id.Contains("..") && id.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '!' or '{' or '}' or ' ');

    /// <summary>Starts the app as the Start menu would.</summary>
    public static bool Launch(string id)
    {
        if (!Plausible(id))
            return false;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(@"shell:AppsFolder\" + id) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Error(ex, $"Opening {id} for a workspace");
            return false;
        }
    }

    private static string? OnWindow(IntPtr window)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref iid, out var store) != 0 || store is null)
            return null;
        try
        {
            var key = AppIdKey;
            if (store.GetValue(ref key, out var value) != 0)
                return null;
            try
            {
                return value.Type == VT_LPWSTR && value.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(value.Pointer) is { Length: > 0 } s ? s : null : null;
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>Sets a window's app id (tests: a window as a packaged app's would be).</summary>
    internal static void Set(IntPtr window, string id)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out var store));
        try
        {
            var key = AppIdKey;
            var value = new PropVariant { Type = VT_LPWSTR, Pointer = Marshal.StringToCoTaskMemUni(id) };
            try
            {
                Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
                store.Commit();
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    private static string? OfProcess(int pid)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero)
            return null;
        try
        {
            int length = 0;
            if (GetApplicationUserModelId(process, ref length, null) != ERROR_INSUFFICIENT_BUFFER || length <= 0)
                return null;
            var buffer = new char[length];
            return GetApplicationUserModelId(process, ref length, buffer) == 0 ? new string(buffer, 0, Math.Max(0, length - 1)) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static PropertyKey AppIdKey => new() { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };

    private const ushort VT_LPWSTR = 31;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref int length, [Out] char[]? id);
}
