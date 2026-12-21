using System.IO;
using System.Runtime.InteropServices;

namespace Petal.Core.Util;

/// <summary>
/// Tells links, and files that are only in the cloud, from ordinary files and folders. Windows marks everything OneDrive
/// keeps, also what is wholly on the disk, the way it marks links (a "reparse point"), so that mark alone says nothing:
/// skipping it leaves out the Desktop, Documents and Pictures of most PCs.
/// </summary>
public static class OnThisPc
{
    /// <summary>
    /// Whether this is another name for something elsewhere (a symbolic link, a junction): what it leads to is met in its
    /// own place, or leads back up the tree.
    /// </summary>
    public static bool IsLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0)
            return false;
        // The tag says what kind of mark it is, and one of its bits that it stands for another name.
        var handle = FindFirstFile(path.TrimEnd('\\', '/'), out var found);
        if (handle == new IntPtr(-1))
            return true;
        FindClose(handle);
        return (found.Attributes & (uint)FileAttributes.ReparsePoint) != 0 && StandsForAnother(found.Tag);
    }

    /// <summary>Whether a reparse tag is of a link: OneDrive's (0x9000…1A) aren't.</summary>
    public static bool StandsForAnother(uint tag) => (tag & 0x20000000) != 0;

    /// <summary>Whether reading this file would download it first: it is in the cloud, or on another store, and only its name is here.</summary>
    public static bool IsElsewhere(FileAttributes attributes) => ((uint)attributes & (Offline | RecallOnOpen | RecallOnDataAccess)) != 0;

    /// <summary>Whether even listing this folder would ask the cloud what is in it.</summary>
    public static bool IsFolderElsewhere(FileAttributes attributes) => ((uint)attributes & RecallOnOpen) != 0;

    private const uint Offline = 0x1000, RecallOnOpen = 0x40000, RecallOnDataAccess = 0x400000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct FindData
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFile(string path, out FindData data);

    [DllImport("kernel32.dll")]
    private static extern bool FindClose(IntPtr handle);
}
