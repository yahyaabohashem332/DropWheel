using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Petal.App.Wheels;

/// <summary>
/// The switches a game wants beside it: Windows' do not disturb, and one app's sound (a voice chat's) on and off
/// without touching the rest.
/// </summary>
public static partial class SystemToggles
{
    // ---------- do not disturb ----------

    /// <summary>How long Windows holds notifications for, at most, once asked: a long evening's play.</summary>
    internal static readonly TimeSpan QuietFor = TimeSpan.FromHours(4);

    /// <summary>
    /// Whether this Windows can be asked for a focus session (Windows 11, 2022 and later): Windows holds notifications
    /// (do not disturb) and the taskbar stops flashing until it ends.
    /// </summary>
    public static bool CanQuiet => FocusSessions.Manager() != IntPtr.Zero;

    /// <summary>Whether a focus session is on now, started here or anywhere else; null where Windows has none.</summary>
    public static bool? IsQuiet => FocusSessions.IsActive();

    /// <summary>Starts a focus session for <see cref="QuietFor"/>, or ends the one on. False when Windows refused.</summary>
    public static bool SetQuiet(bool quiet) => quiet ? FocusSessions.Start(DateTimeOffset.Now + QuietFor) : FocusSessions.Stop();

    /// <summary>
    /// Windows.UI.Shell.FocusSessionManager, called through its interfaces as Windows describes them (the projection
    /// DropWheel is built with is older than it). Methods in the order of the interfaces, after IInspectable's six.
    /// </summary>
    private static unsafe class FocusSessions
    {
        private static readonly Guid Statics = new("834DF764-CB9A-5D0A-AA9F-73DF4F249395");
        private static IntPtr _manager;
        private static bool _asked;

        public static IntPtr Manager()
        {
            if (_asked)
                return _manager;
            _asked = true;
            try
            {
                const string name = "Windows.UI.Shell.FocusSessionManager";
                if (WindowsCreateString(name, name.Length, out var hstring) != 0)
                    return IntPtr.Zero;
                try
                {
                    var iid = Statics;
                    if (RoGetActivationFactory(hstring, ref iid, out var statics) != 0 || statics == IntPtr.Zero)
                        return IntPtr.Zero;
                    try
                    {
                        var table = *(IntPtr**)statics;
                        byte supported = 0;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)table[7])(statics, &supported) != 0 || supported == 0)
                            return IntPtr.Zero;
                        IntPtr manager;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)table[6])(statics, &manager) != 0)
                            return IntPtr.Zero;
                        // Kept for as long as DropWheel runs.
                        return _manager = manager;
                    }
                    finally
                    {
                        Marshal.Release(statics);
                    }
                }
                finally
                {
                    WindowsDeleteString(hstring);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException)
            {
                return IntPtr.Zero;
            }
        }

        public static bool? IsActive()
        {
            var manager = Manager();
            if (manager == IntPtr.Zero)
                return null;
            byte active = 0;
            return ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)(*(IntPtr**)manager)[6])(manager, &active) == 0 ? active != 0 : null;
        }

        public static bool Start(DateTimeOffset end)
        {
            var manager = Manager();
            if (manager == IntPtr.Zero)
                return false;
            // Windows.Foundation.DateTime: hundreds of nanoseconds since 1601, as a FILETIME.
            long until = end.ToFileTime();
            IntPtr session;
            if (((delegate* unmanaged[Stdcall]<IntPtr, long, IntPtr*, int>)(*(IntPtr**)manager)[9])(manager, until, &session) != 0)
                return false;
            if (session == IntPtr.Zero)
                return false;
            Marshal.Release(session);
            return true;
        }

        public static bool Stop()
        {
            var manager = Manager();
            return manager != IntPtr.Zero && ((delegate* unmanaged[Stdcall]<IntPtr, int>)(*(IntPtr**)manager)[10])(manager) == 0;
        }

        [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
    }

    // ---------- one app's sound ----------

    /// <summary>The names Discord runs under: the app, its test builds.</summary>
    internal static readonly string[] Discord = ["discord", "discordptb", "discordcanary"];

    /// <summary>
    /// Whether the sound of the apps named is muted in Windows' volume mixer: true when every one of their sounds is,
    /// false when any is not, null when none of them is making or ready to make sound now.
    /// </summary>
    public static bool? IsAppMuted(IReadOnlyCollection<string> apps)
    {
        bool any = false, all = true;
        ForEachApp(apps, volume =>
        {
            any = true;
            all &= volume.Mute;
        });
        return any ? all : null;
    }

    /// <summary>
    /// Mutes or unmutes the apps named, on every speaker and headset, as their own switch in Windows' volume mixer
    /// does: the rest of the PC's sound, and the microphone, are left as they are. False when none of them has sound.
    /// </summary>
    public static bool SetAppMuted(IReadOnlyCollection<string> apps, bool muted)
    {
        bool any = false;
        ForEachApp(apps, volume =>
        {
            volume.Mute = muted;
            any = true;
        });
        return any;
    }

    /// <summary>Each sound of the apps named, on every speaker, while its device is open.</summary>
    private static void ForEachApp(IReadOnlyCollection<string> apps, Action<SimpleAudioVolume> act)
    {
        var names = new Dictionary<uint, string>();
        string NameOf(uint id)
        {
            if (!names.TryGetValue(id, out var name))
            {
                try
                {
                    using var process = Process.GetProcessById((int)id);
                    name = process.ProcessName;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    name = "";
                }
                names[id] = name;
            }
            return name;
        }
        try
        {
            using var devices = new MMDeviceEnumerator();
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired)
                            continue;
                        if (apps.Contains(NameOf(session.GetProcessID), StringComparer.OrdinalIgnoreCase))
                            act(session.SimpleAudioVolume);
                    }
                }
            }
        }
        catch (COMException)
        {
            // No sound devices to ask.
        }
    }
}
