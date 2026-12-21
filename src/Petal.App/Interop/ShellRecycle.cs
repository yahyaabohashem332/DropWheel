using System.Runtime.InteropServices;

namespace Petal.App.Interop;

/// <summary>
/// Windows' own file operation, asked to recycle and never to delete for good. Before each item Windows says whether it
/// is going to the bin; where it isn't, the operation is stopped before anything is touched.
/// </summary>
internal static class ShellRecycle
{
    private const uint FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400, FOF_WANTNUKEWARNING = 0x4000,
        FOFX_RECYCLEONDELETE = 0x80000, FOFX_EARLYFAILURE = 0x100000;
    private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
    private const int E_ABORT = unchecked((int)0x80004004);

    /// <returns>Whether it is in the bin now; whether there was no bin for it; and Windows' code when it failed.</returns>
    public static (bool Recycled, bool NoBin, int Result) Delete(string path)
    {
        (bool, bool, int) outcome = default;
        // The operation works only in a single-threaded apartment, and must not hold up the interface's own.
        var thread = new Thread(() =>
        {
            try
            {
                outcome = Run(path);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or System.IO.IOException)
            {
                outcome = (false, false, ex.HResult);
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return outcome;
    }

    private static (bool, bool, int) Run(string path)
    {
        var id = typeof(IShellItem).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var item);
        var operation = (IFileOperation)new FileOperation();
        var sink = new Sink();
        try
        {
            operation.SetOperationFlags(FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI | FOF_WANTNUKEWARNING | FOFX_RECYCLEONDELETE | FOFX_EARLYFAILURE);
            operation.DeleteItem(item, sink);
            int result = operation.PerformOperations();
            return (sink.Recycled, sink.NoBin, sink.Failure != 0 ? sink.Failure : result);
        }
        finally
        {
            Marshal.ReleaseComObject(operation);
            Marshal.ReleaseComObject(item);
        }
    }

    private sealed class Sink : IFileOperationProgressSink
    {
        public bool Recycled { get; private set; }

        public bool NoBin { get; private set; }

        public int Failure { get; private set; }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            if ((flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) != 0)
                return 0;
            NoBin = true;
            return E_ABORT;
        }

        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created)
        {
            // The item Windows made of it in the bin. Without one it wasn't recycled.
            if (result >= 0 && created is not null)
                Recycled = true;
            else
                Failure = result;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string? name) => 0;
        public int PostRenameItem(uint flags, IShellItem item, string? name, int result, IShellItem? created) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? name) => 0;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? created) => 0;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? name) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? created) => 0;
        public int PreNewItem(uint flags, IShellItem folder, string? name) => 0;
        public int PostNewItem(uint flags, IShellItem folder, string? name, string? template, uint attributes, int result, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItem item);

    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperation;

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid id, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint kind, out IntPtr name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void MoveItems(IntPtr items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void CopyItems(IntPtr items, IShellItem folder);
        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(IntPtr items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        [PreserveSig]
        int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created);
        [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
