using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Petal.App.Wheels;

/// <summary>
/// USB hard disks and SSDs: Windows calls them fixed, like the disks inside the PC, so ejecting media doesn't remove them.
/// They are found by the bus their disk is on, and removed as "Safely Remove Hardware" does: Windows is asked to take the
/// USB device away, and refuses (naming no file) while anything on it is open. The disk Windows runs from is never one.
/// </summary>
public static partial class UsbDisks
{
    /// <summary>STORAGE_BUS_TYPE: BusTypeUsb.</summary>
    internal const int UsbBus = 7;

    /// <summary>A drive letter, the disk it is on and that disk's bus.</summary>
    internal readonly record struct Volume(string Drive, int Disk, int Bus);

    /// <summary>The USB disks, each with its drive letters ("F:", "G:"), in the order of their first letter.</summary>
    public static List<List<string>> Find()
    {
        var volumes = new List<Volume>();
        // Asked of the device, not its files: a slow or failing disk doesn't hold up the wheel.
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed)
                continue;
            var name = drive.Name.TrimEnd('\\');
            if (Describe(name) is { } volume)
                volumes.Add(volume);
        }
        var windows = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
        return Group(volumes, windows is null ? null : Describe(windows)?.Disk);
    }

    /// <summary>The USB disks among the volumes, never the one Windows is on (it may be a USB disk itself).</summary>
    internal static List<List<string>> Group(IEnumerable<Volume> volumes, int? windowsDisk) => volumes
        .Where(v => v.Bus == UsbBus && v.Disk != windowsDisk)
        .GroupBy(v => v.Disk)
        .Select(g => g.Select(v => v.Drive).Order(StringComparer.OrdinalIgnoreCase).ToList())
        .OrderBy(g => g[0], StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>The disk a drive is on and that disk's bus; null for a volume over several disks, or one that can't be asked.</summary>
    internal static Volume? Describe(string drive)
    {
        // No access asked: only the device's description is read.
        using var handle = CreateFile(@"\\.\" + drive, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid || DeviceNumber(handle) is not { } disk)
            return null;
        var query = Marshal.AllocHGlobal(12);
        var output = Marshal.AllocHGlobal(1024);
        try
        {
            // STORAGE_PROPERTY_QUERY: StorageDeviceProperty, PropertyStandardQuery.
            for (var i = 0; i < 12; i++)
                Marshal.WriteByte(query, i, 0);
            if (!DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, query, 12, output, 1024, out var read, IntPtr.Zero) || read < 32)
                return null;
            // STORAGE_DEVICE_DESCRIPTOR.BusType
            return new Volume(drive, disk, Marshal.ReadInt32(output, 28));
        }
        finally
        {
            Marshal.FreeHGlobal(query);
            Marshal.FreeHGlobal(output);
        }
    }

    /// <summary>STORAGE_DEVICE_NUMBER.DeviceNumber of a disk (FILE_DEVICE_DISK) or one of its volumes.</summary>
    private static int? DeviceNumber(SafeFileHandle handle)
    {
        var output = Marshal.AllocHGlobal(12);
        try
        {
            if (!DeviceIoControl(handle, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, output, 12, out var read, IntPtr.Zero) || read < 12)
                return null;
            return Marshal.ReadInt32(output) == FILE_DEVICE_DISK ? Marshal.ReadInt32(output, 4) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    /// <summary>
    /// Asks Windows to remove the USB device that holds the disk of these drives. False while something on it is open,
    /// or when Windows won't: the disk stays as it was.
    /// </summary>
    public static bool Eject(IReadOnlyList<string> drives)
    {
        if (drives.Count == 0)
            return false;
        using (var volume = CreateFile(@"\\.\" + drives[0], 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
        {
            if (volume.IsInvalid || DeviceNumber(volume) is not { } disk || DiskDevice(disk) is not { } device)
                return false;
            if (Parent(device) is not { } parent)
                return false;
            // Our own handle is closed before Windows asks who holds the disk.
            volume.Close();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var veto = new char[260];
                if (CM_Request_Device_EjectW(parent, out var vetoType, veto, veto.Length, 0) == 0 && vetoType == 0)
                    return true;
                Thread.Sleep(500);
            }
        }
        return false;
    }

    /// <summary>The device a disk is part of (the USB storage device for a USB disk).</summary>
    internal static uint? Parent(uint device) => CM_Get_Parent(out var parent, device, 0) == 0 ? parent : null;

    /// <summary>The device instance of the disk with this number, found among the disks Windows has.</summary>
    internal static uint? DiskDevice(int number)
    {
        var diskInterface = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b"); // GUID_DEVINTERFACE_DISK
        var set = SetupDiGetClassDevsW(ref diskInterface, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return null;
        var detail = Marshal.AllocHGlobal(2048);
        try
        {
            var item = new DeviceInterfaceData { Size = Marshal.SizeOf<DeviceInterfaceData>() };
            for (uint index = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref diskInterface, index, ref item); index++)
            {
                var info = new DeviceInfoData { Size = Marshal.SizeOf<DeviceInfoData>() };
                // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 in a 64-bit process, 6 in a 32-bit one.
                Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref item, detail, 2048, out _, ref info))
                    continue;
                var path = Marshal.PtrToStringUni(detail + 4);
                if (path is null)
                    continue;
                using var handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (!handle.IsInvalid && DeviceNumber(handle) == number)
                    return info.DevInst;
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400, IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
    private const int FILE_DEVICE_DISK = 7;
    private const uint DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterfaceData
    {
        public int Size;
        public Guid Class;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoData
    {
        public int Size;
        public Guid Class;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, int inSize, IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

    [LibraryImport("setupapi.dll")]
    private static partial IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [LibraryImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid classGuid, uint index, ref DeviceInterfaceData data);

    [LibraryImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref DeviceInterfaceData data, IntPtr detail, int size, out int required, ref DeviceInfoData info);

    [LibraryImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Parent(out uint parent, uint device, uint flags);

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Request_Device_EjectW(uint device, out int vetoType, [Out] char[] vetoName, int nameLength, uint flags);
}
