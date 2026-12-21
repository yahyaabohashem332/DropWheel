using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT;
using Petal.App.Localization;

namespace Petal.App.Shell;

/// <summary>Opens the Windows share sheet (Nearby Sharing, Mail, Teams…) for files.</summary>
public static class ShareSheet
{
    [ComImport]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(IntPtr appWindow);
    }

    private static readonly Guid DataTransferManagerIid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");

    private static Window? _host;

    public static void Show(IReadOnlyList<string> paths)
    {
        try
        {
            // The share sheet anchors to a window; use an invisible one near the cursor.
            _host?.Close();
            Interop.NativeMethods.GetCursorPos(out var pt);
            var host = new Window
            {
                Width = 1,
                Height = 1,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                AllowsTransparency = true,
                Opacity = 0,
                Left = pt.X,
                Top = pt.Y,
                Title = L.T("Share"),
            };
            var hwnd = new WindowInteropHelper(host).EnsureHandle();
            // Out of Alt+Tab: ShowInTaskbar alone keeps it there.
            long style = (long)Interop.NativeMethods.GetWindowLongPtr(hwnd, Interop.NativeMethods.GWL_EXSTYLE) | Interop.NativeMethods.WS_EX_TOOLWINDOW;
            Interop.NativeMethods.SetWindowLongPtr(hwnd, Interop.NativeMethods.GWL_EXSTYLE, new IntPtr(style));
            host.Show();
            _host = host;
            void Done()
            {
                host.Dispatcher.BeginInvoke(() =>
                {
                    host.Close();
                    if (_host == host)
                        _host = null;
                });
            }

            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            var iid = DataTransferManagerIid;
            var manager = MarshalInterface<DataTransferManager>.FromAbi(interop.GetForWindow(hwnd, ref iid));
            manager.DataRequested += async (sender, args) =>
            {
                var deferral = args.Request.GetDeferral();
                // Gone with the sheet: shared, or closed without sharing (Windows 11 tells that; Windows 10 leaves the
                // window until the next share, as before).
                args.Request.Data.ShareCompleted += (_, _) => Done();
                try
                {
                    args.Request.Data.ShareCanceled += (_, _) => Done();
                }
                catch (Exception ex) when (ex is InvalidCastException or COMException or TypeLoadException or MissingMethodException)
                {
                }
                try
                {
                    var items = new List<IStorageItem>();
                    foreach (var p in paths)
                    {
                        if (Directory.Exists(p))
                            items.Add(await StorageFolder.GetFolderFromPathAsync(p));
                        else if (File.Exists(p))
                            items.Add(await StorageFile.GetFileFromPathAsync(p));
                    }
                    if (items.Count == 0)
                    {
                        args.Request.FailWithDisplayText(L.T("It can't be shared: it was moved or deleted, or DropWheel can't open it."));
                        return;
                    }
                    args.Request.Data.Properties.Title = paths.Count == 1 ? Path.GetFileName(paths[0]) : L.P(paths.Count, "{0} item", "{0} items");
                    args.Request.Data.SetStorageItems(items);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
                {
                    // Deleted meanwhile, or not open to DropWheel: the sheet says so instead of offering nothing.
                    Log.Error(ex, "Handing files to the share sheet");
                    args.Request.FailWithDisplayText(L.T("It can't be shared: it was moved or deleted, or DropWheel can't open it."));
                }
                finally
                {
                    deferral.Complete();
                }
            };
            interop.ShowShareUIForWindow(hwnd);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Opening the share sheet");
        }
    }
}
