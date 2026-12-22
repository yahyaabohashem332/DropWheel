using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Petal.Engines.Documents.Office;

internal enum OfficeApp
{
    Word,
    Excel,
    PowerPoint,
}

/// <summary>
/// Drives Word, Excel and PowerPoint through late-bound COM for exact-layout PDF export.
/// Each job runs on its own STA thread, invisibly, with alerts and macros off. The Office
/// process Petal started is quit, and killed if it hangs past the timeout or the job is
/// cancelled; an instance the user already had open (PowerPoint shares one) is never quit, and
/// one the user has opened a document of their own in meanwhile is shown to them instead.
/// </summary>
internal static partial class OfficeAutomation
{
    private static readonly Dictionary<OfficeApp, SemaphoreSlim> Gates = new()
    {
        [OfficeApp.Word] = new(1, 1),
        [OfficeApp.Excel] = new(1, 1),
        [OfficeApp.PowerPoint] = new(1, 1),
    };

    private static readonly Dictionary<OfficeApp, bool> InstalledCache = [];

    private static string ProgId(OfficeApp app) => app switch
    {
        OfficeApp.Word => "Word.Application",
        OfficeApp.Excel => "Excel.Application",
        _ => "PowerPoint.Application",
    };

    private static string ProcessName(OfficeApp app) => app switch
    {
        OfficeApp.Word => "WINWORD",
        OfficeApp.Excel => "EXCEL",
        _ => "POWERPNT",
    };

    /// <summary>True when the application is registered for automation and its executable exists.</summary>
    public static bool IsInstalled(OfficeApp app)
    {
        lock (InstalledCache)
        {
            if (InstalledCache.TryGetValue(app, out var cached))
                return cached;
            var installed = false;
            try
            {
                using var progId = Registry.ClassesRoot.OpenSubKey(ProgId(app) + @"\CLSID");
                if (progId?.GetValue(null) is string clsid)
                {
                    using var server = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\LocalServer32");
                    var command = server?.GetValue(null) as string;
                    var exe = ExecutableFrom(command);
                    installed = exe is not null && File.Exists(exe);
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                installed = false;
            }
            InstalledCache[app] = installed;
            return installed;
        }
    }

    private static string? ExecutableFrom(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }
        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? command[..(exe + 4)] : command;
    }

    /// <summary>Opens <paramref name="input"/> read-only in the Office app and exports it as PDF.</summary>
    public static Task ExportPdfAsync(OfficeApp app, string input, string outputPdf, TimeSpan timeout, CancellationToken ct) =>
        RunAsync(app, input, timeout, ct, (application, _) =>
        {
            switch (app)
            {
                case OfficeApp.Word: WordExport(application, input, outputPdf); break;
                case OfficeApp.Excel: ExcelExport(application, input, outputPdf); break;
                default: PowerPointExport(application, input, outputPdf); break;
            }
        });

    /// <summary>Saves a copy in another Office format (used to make legacy .ppt/.xls/.doc copies).</summary>
    public static Task SaveAsAsync(OfficeApp app, string input, string output, int fileFormat, TimeSpan timeout, CancellationToken ct) =>
        RunAsync(app, input, timeout, ct, (application, _) =>
        {
            switch (app)
            {
                case OfficeApp.Word:
                {
                    var doc = OpenWord(application, input);
                    try { doc.SaveAs2(FileName: output, FileFormat: fileFormat); }
                    finally { CloseWord(doc); }
                    break;
                }
                case OfficeApp.Excel:
                {
                    var wb = OpenExcel(application, input);
                    try { wb.SaveAs(Filename: output, FileFormat: fileFormat); }
                    finally { CloseExcel(wb); }
                    break;
                }
                default:
                {
                    var pres = OpenPowerPoint(application, input);
                    try { pres.SaveAs(FileName: output, FileFormat: fileFormat); }
                    finally { ClosePowerPoint(pres); }
                    break;
                }
            }
        });

    /// <summary>What becomes of the Office instance once our document is closed.</summary>
    internal enum Release { Quit, HandOver, Leave }

    /// <summary>
    /// Ours with nothing else open is quit. Ours with a document the user opened in it meanwhile (Office opens a double-clicked
    /// file in a running instance) is shown to them and left running. One that was already running is the user's, and is left.
    /// </summary>
    internal static Release ReleaseOf(OfficeApp app, bool owned, int openDocuments)
    {
        if (!owned && app == OfficeApp.PowerPoint)
            return Release.Leave;
        return openDocuments == 0 ? Release.Quit : Release.HandOver;
    }

    /// <summary>The documents open in the instance, or -1 when it can't say (taken as someone's).</summary>
    private static int OpenDocuments(OfficeApp app, dynamic application)
    {
        try
        {
            return app switch
            {
                OfficeApp.Word => (int)application.Documents.Count,
                OfficeApp.Excel => (int)application.Workbooks.Count,
                _ => (int)application.Presentations.Count,
            };
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>The instance as the user would have it: visible and asking its usual questions.</summary>
    private static void HandOver(OfficeApp app, dynamic application)
    {
        switch (app)
        {
            case OfficeApp.Word:
                TrySet(() => application.ScreenUpdating = true);
                TrySet(() => application.DisplayAlerts = -1); // wdAlertsAll
                break;
            case OfficeApp.Excel:
                TrySet(() => application.Interactive = true);
                TrySet(() => application.ScreenUpdating = true);
                TrySet(() => application.DisplayAlerts = true);
                TrySet(() => application.EnableEvents = true);
                break;
            default:
                TrySet(() => application.DisplayAlerts = 2); // ppAlertsAll
                break;
        }
        if (app == OfficeApp.PowerPoint)
            TrySet(() => application.Visible = -1); // msoTrue
        else
            TrySet(() => application.Visible = true);
        TrySet(() => application.UserControl = true);
    }

    /// <summary>What one run knows about the Office process it started, shared with whoever waits for it.</summary>
    private sealed class Job
    {
        public volatile bool Cancelled;
        private int _pid;

        public int? OwnedPid
        {
            get => Volatile.Read(ref _pid) is var pid and > 0 ? pid : null;
            set => Volatile.Write(ref _pid, value ?? 0);
        }
    }

    private static async Task RunAsync(OfficeApp app, string input, TimeSpan timeout, CancellationToken ct, Action<dynamic, int?> work)
    {
        if (app == OfficeApp.PowerPoint)
            RefuseEncrypted(input);
        var gate = Gates[app];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var name = ProcessName(app);
            var before = ProcessIds(name);
            var job = new Job();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Set once Office has been quit or handed back, which comes after the work's outcome.
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() =>
            {
                dynamic? application = null;
                bool owned = false;
                try
                {
                    var type = Type.GetTypeFromProgID(ProgId(app), throwOnError: true)!;
                    application = Activator.CreateInstance(type)!;
                    int? pid = ProcessIdOf(app, (object)application, before);
                    // PowerPoint is single-instance: a pid that existed before belongs to the user.
                    if (pid is { } p && !before.Contains(p))
                    {
                        job.OwnedPid = p;
                        owned = true;
                    }
                    // Cancelled while Office was starting: don't begin the work.
                    if (job.Cancelled)
                        throw new OperationCanceledException();
                    work(application, job.OwnedPid);
                    done.TrySetResult();
                }
                catch (Exception ex)
                {
                    done.TrySetException(Unwrap(ex));
                }
                finally
                {
                    if (application is not null)
                    {
                        try
                        {
                            switch (ReleaseOf(app, owned, OpenDocuments(app, (object)application)))
                            {
                                case Release.Quit when app == OfficeApp.Word:
                                    application.Quit(SaveChanges: 0);
                                    break;
                                case Release.Quit:
                                    application.Quit();
                                    break;
                                case Release.HandOver:
                                    // Not ours to end any more: nothing may kill it now.
                                    job.OwnedPid = null;
                                    HandOver(app, (object)application);
                                    break;
                            }
                        }
                        catch (Exception)
                        {
                            // Already gone, or killed after a timeout.
                        }
                        try { Marshal.FinalReleaseComObject(application); } catch (ArgumentException) { }
                    }
                    application = null;
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    released.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Name = $"Petal {app} automation",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            var finished = await Task.WhenAny(done.Task, Task.Delay(timeout, ct)).ConfigureAwait(false) == done.Task;
            if (!finished)
            {
                job.Cancelled = true;
                // Office may still be starting: wait to learn which process is ours, as any other may be the user's.
                for (int waited = 0; job.OwnedPid is null && !released.Task.IsCompleted && waited < 15_000; waited += 200)
                    await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
                // Hung or cancelled: killing our Office process makes the pending COM call fail and the thread exit.
                KillOwned(job.OwnedPid);
                // An Office that was still starting quits itself once it sees the job was cancelled; make sure it went.
                await Task.WhenAny(released.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken.None)).ConfigureAwait(false);
                EnsureExited(job.OwnedPid);
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException($"{app} did not finish within {timeout.TotalSeconds:0} seconds.");
            }
            thread.Join(TimeSpan.FromSeconds(10));
            EnsureExited(job.OwnedPid);
            await done.Task.ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static Exception Unwrap(Exception ex) =>
        ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex;

    private static HashSet<int> ProcessIds(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try { return processes.Select(p => p.Id).ToHashSet(); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    private static int? ProcessIdOf(OfficeApp app, object comObject, HashSet<int> before)
    {
        dynamic application = comObject;
        try
        {
            long hwnd = 0;
            if (app == OfficeApp.Excel) hwnd = (long)application.Hwnd;
            else if (app == OfficeApp.PowerPoint) hwnd = (long)application.HWND;
            if (hwnd != 0 && GetWindowThreadProcessId((nint)hwnd, out var pid) != 0)
                return (int)pid;
        }
        catch (Exception)
        {
            // Fall back to comparing process lists.
        }
        if (app == OfficeApp.Word)
        {
            try
            {
                // Word has no Hwnd property; give the hidden window a unique caption and find it.
                var caption = "Petal-" + Guid.NewGuid().ToString("N");
                application.Caption = caption;
                var hwnd = FindWindow("OpusApp", caption);
                if (hwnd != 0 && GetWindowThreadProcessId(hwnd, out var pid) != 0)
                    return (int)pid;
            }
            catch (Exception)
            {
                // Fall back to comparing process lists.
            }
        }
        var fresh = ProcessIds(ProcessName(app)).Except(before).ToList();
        if (fresh.Count == 1)
            return fresh[0];
        // Nothing new: we attached to an instance that was already running.
        var existing = ProcessIds(ProcessName(app));
        return existing.Count == 1 ? existing.First() : null;
    }

    /// <summary>
    /// Ends our Office process. Only one known to be ours, and not while it shows a window: then the user has it in front of
    /// them, with their own work in it.
    /// </summary>
    private static void KillOwned(int? pid)
    {
        if (pid is not { } id)
            return;
        try
        {
            using var process = Process.GetProcessById(id);
            if (ShowsWindow(process))
                return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already exited.
        }
    }

    private static bool ShowsWindow(Process process)
    {
        process.Refresh();
        var window = process.MainWindowHandle;
        return window != 0 && IsWindowVisible(window);
    }

    /// <summary>After Quit our process should end on its own; if it lingers, end it.</summary>
    private static void EnsureExited(int? pid)
    {
        if (pid is not { } id)
            return;
        try
        {
            using var process = Process.GetProcessById(id);
            if (!process.WaitForExit(10_000) && !ShowsWindow(process))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already exited.
        }
    }

    // ───────────────────────────── Word ─────────────────────────────

    private static dynamic OpenWord(dynamic app, string input)
    {
        app.Visible = false;
        app.DisplayAlerts = 0; // wdAlertsNone
        TrySet(() => app.ScreenUpdating = false);
        // ConfirmConversions and the dummy password below keep this file from asking anything; the matching Options are the
        // user's own settings, which Office would keep after we quit.
        TrySet(() => app.AutomationSecurity = 3); // msoAutomationSecurityForceDisable
        dynamic documents = app.Documents;
        try
        {
            // A dummy password makes protected files fail instead of showing a password prompt.
            return documents.Open(FileName: input, ConfirmConversions: false, ReadOnly: true, AddToRecentFiles: false,
                PasswordDocument: "\u0001petal", PasswordTemplate: "\u0001petal", Revert: false, Visible: false,
                OpenAndRepair: false, NoEncodingDialog: true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(documents);
        }
    }

    private static void CloseWord(dynamic doc)
    {
        try { doc.Close(SaveChanges: 0); } catch (COMException) { }
        Marshal.FinalReleaseComObject(doc);
    }

    private static void WordExport(dynamic app, string input, string output)
    {
        var doc = OpenWord(app, input);
        try
        {
            doc.ExportAsFixedFormat(OutputFileName: output, ExportFormat: 17 /* wdExportFormatPDF */, OpenAfterExport: false,
                OptimizeFor: 0, Range: 0, Item: 0, IncludeDocProps: true, KeepIRM: true, CreateBookmarks: 1 /* headings */,
                DocStructureTags: true, BitmapMissingFonts: true, UseISO19005_1: false);
        }
        finally
        {
            CloseWord(doc);
        }
    }

    // ───────────────────────────── Excel ─────────────────────────────

    private static dynamic OpenExcel(dynamic app, string input)
    {
        app.Visible = false;
        app.DisplayAlerts = false;
        TrySet(() => app.ScreenUpdating = false);
        // UpdateLinks: 0 below stops the question about links; AskToUpdateLinks is the user's own setting, which Excel keeps.
        TrySet(() => app.Interactive = false);
        TrySet(() => app.EnableEvents = false);
        TrySet(() => app.AutomationSecurity = 3);
        dynamic workbooks = app.Workbooks;
        try
        {
            return workbooks.Open(Filename: input, UpdateLinks: 0, ReadOnly: true, Password: "\u0001petal",
                IgnoreReadOnlyRecommended: true, Notify: false, AddToMru: false, Editable: false);
        }
        finally
        {
            Marshal.FinalReleaseComObject(workbooks);
        }
    }

    private static void CloseExcel(dynamic wb)
    {
        try { wb.Close(SaveChanges: false); } catch (COMException) { }
        Marshal.FinalReleaseComObject(wb);
    }

    private static void ExcelExport(dynamic app, string input, string output)
    {
        var wb = OpenExcel(app, input);
        try
        {
            wb.ExportAsFixedFormat(Type: 0 /* xlTypePDF */, Filename: output, Quality: 0, IncludeDocProperties: true,
                IgnorePrintAreas: false, OpenAfterPublish: false);
        }
        finally
        {
            CloseExcel(wb);
        }
    }

    // ───────────────────────────── PowerPoint ─────────────────────────────

    /// <summary>
    /// A presentation with a password to open would have PowerPoint wait on its own password box until the time runs out.
    /// A new one is then a compound file and not a zip; an old one says so inside (<see cref="PptPassword"/>).
    /// </summary>
    internal static void RefuseEncrypted(string input)
    {
        var ext = Path.GetExtension(input).ToLowerInvariant();
        if (ext is ".ppt" or ".pps" or ".pot")
        {
            if (PptPassword.NeedsOne(input))
                throw new NotSupportedException("This presentation is protected by a password.");
            return;
        }
        if (ext is not (".pptx" or ".pptm" or ".ppsx" or ".ppsm" or ".potx" or ".potm"))
            return;
        Span<byte> head = stackalloc byte[8];
        try
        {
            using var stream = File.OpenRead(input);
            if (stream.ReadAtLeast(head, 8, throwOnEndOfStream: false) < 8)
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (head.SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
            throw new NotSupportedException("This presentation is protected by a password.");
    }

    private static dynamic OpenPowerPoint(dynamic app, string input)
    {
        // PowerPoint refuses Visible = false; WithWindow: false keeps the presentation hidden instead.
        TrySet(() => app.DisplayAlerts = 1); // ppAlertsNone
        dynamic presentations = app.Presentations;
        try
        {
            return presentations.Open(FileName: input, ReadOnly: -1 /* msoTrue */, Untitled: 0, WithWindow: 0);
        }
        finally
        {
            Marshal.FinalReleaseComObject(presentations);
        }
    }

    private static void ClosePowerPoint(dynamic pres)
    {
        try { pres.Close(); } catch (COMException) { }
        Marshal.FinalReleaseComObject(pres);
    }

    private static void PowerPointExport(dynamic app, string input, string output)
    {
        int? previousSecurity = null;
        try { previousSecurity = (int)app.AutomationSecurity; app.AutomationSecurity = 3; } catch (Exception) { }
        var pres = OpenPowerPoint(app, input);
        try
        {
            pres.SaveAs(FileName: output, FileFormat: 32 /* ppSaveAsPDF */);
        }
        finally
        {
            ClosePowerPoint(pres);
            // The instance may be the user's own; put their setting back.
            if (previousSecurity is { } s)
                TrySet(() => app.AutomationSecurity = s);
        }
    }

    private static void TrySet(Action set)
    {
        try { set(); }
        catch (Exception)
        {
            // Not every Office version exposes every option.
        }
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? className, string windowName);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
}
