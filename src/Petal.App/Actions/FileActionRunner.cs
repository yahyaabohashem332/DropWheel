using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using Petal.App.Hud;
using Petal.App.Input;
using Petal.App.Shell;
using Petal.Core.Actions;
using Petal.Core.Util;
using Petal.App.Localization;

namespace Petal.App.Actions;

/// <summary>The actions wheel: Share, Send to Phone, Clean for Sharing, Float, Copy, Move, Rename, ZIP, Copy Path and Terminal.</summary>
public sealed class FileActionRunner(Jobs.JobRunner jobs)
{

    public Task RunAsync(FileActionInfo action, IReadOnlyList<string> paths, ScreenPoint at)
    {
        switch (action.Id)
        {
            case FileActionId.Copy:
                CopyFiles(paths);
                Toast(at, paths.Count == 1 ? L.T("Copied") : L.P(paths.Count, "Copied {0} item", "Copied {0} items"), L.T("Paste in File Explorer with Ctrl+V"));
                break;
            case FileActionId.CopyName:
                Clipboard.SetText(string.Join(Environment.NewLine, paths.Select(p => Path.GetFileName(p.TrimEnd('\\')))));
                Toast(at, paths.Count == 1 ? L.T("Name copied") : L.P(paths.Count, "{0} name copied", "{0} names copied"), paths.Count == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : L.T("One name per line"));
                break;
            case FileActionId.OpenInCode:
                OpenInCode(paths, at);
                break;
            case FileActionId.OpenWith:
                OpenWithWindow.Show(paths, at);
                break;
            case FileActionId.Checksum:
                if (paths.FirstOrDefault(File.Exists) is { } file)
                    new ChecksumWindow(file).Show();
                break;
            case FileActionId.CopyPath:
                Clipboard.SetText(string.Join(Environment.NewLine, paths));
                Toast(at, paths.Count == 1 ? L.T("Path copied") : L.P(paths.Count, "{0} path copied", "{0} paths copied"), paths.Count == 1 ? paths[0] : L.T("One path per line"));
                break;
            case FileActionId.Move:
                _ = MoveAsync(paths, at);
                break;
            case FileActionId.Terminal:
                OpenTerminal(paths[0]);
                break;
            case FileActionId.Share:
                ShareSheet.Show(paths);
                break;
            case FileActionId.Phone:
                PhoneWindow.ShowFor(paths, at);
                break;
            case FileActionId.SendToPc:
                SendToPcWindow.Show(paths, at);
                break;
            case FileActionId.Clean:
                return CleanAsync(paths, at);
            case FileActionId.Rename:
                new Tools.Windows.RenameWindow(paths, at).ShowNear(at);
                break;
            case FileActionId.Zip:
                new Tools.Windows.ZipWindow(paths, jobs, at).ShowNear(at);
                break;
            case FileActionId.Ask:
                Tools.Windows.AskWindow.Show(paths, jobs, at);
                break;
            case FileActionId.Duplicates:
                Tools.Windows.DuplicatesWindow.Show(paths, at);
                break;
            case FileActionId.Float when paths.Count == 1 && File.Exists(paths[0]):
                return Float.FloatWindow.ShowAsync(paths[0], at);
            case FileActionId.Float:
                FloatShelf.Shared.AddAndShow(paths, at);
                break;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Clean copies ("photo Clean.jpg") beside each file; a folder's files go to a clean copy of its
    /// tree ("Trip (Clean)"). Files that can't be cleaned are left out.
    /// </summary>
    private async Task CleanAsync(IReadOnlyList<string> paths, ScreenPoint at)
    {
        var contents = await Task.Run(() => Petal.Core.Jobs.FolderContents.Read(paths));
        var lease = Jobs.FolderLease.Place(contents, f => Petal.Recipes.SharingCleaner.CanClean(f.Path), "Clean", Settings.SettingsStore.Current.OutputDirectoryFor);
        try
        {
            var work = lease.Files.Select(file => new Jobs.WorkItem(file, Path.GetFileName(file), async (p, ct) =>
            {
                var output = Petal.Core.Jobs.OutputNaming.WithSuffix(file, "Clean", Petal.Core.Jobs.OutputNaming.ExtensionOf(file));
                await Petal.Recipes.SharingCleaner.CleanAsync(file, output, p, ct);
                return (IReadOnlyList<string>)[output];
            })).ToList();
            if (work.Count == 0)
            {
                Toast(at, L.T("Nothing to clean"), L.T("Photos, videos, audio, PDFs and Office files can be cleaned."));
                return;
            }
            await jobs.RunAsync("Cleaning for sharing", "Cleaned for sharing", work, at,
                Jobs.FolderDrop.LeftOut(contents.Files.Count - work.Count), Jobs.JobRunner.BatchWidth(lease.Files));
        }
        finally
        {
            lease.Release();
        }
    }

    private static void Toast(ScreenPoint at, string title, string subtitle)
    {
        var card = HudCard.ShowAt(at, title, subtitle);
        card.Succeed(title, subtitle, null);
    }

    private static void CopyFiles(IReadOnlyList<string> paths)
    {
        var list = new StringCollection();
        list.AddRange(paths.ToArray());
        var data = new DataObject();
        data.SetFileDropList(list);
        // DROPEFFECT_COPY, so pasting copies rather than moves.
        data.SetData("Preferred DropEffect", new MemoryStream([5, 0, 0, 0]));
        Clipboard.SetDataObject(data, copy: true);
    }

    private static async Task MoveAsync(IReadOnlyList<string> paths, ScreenPoint at)
    {
        var dialog = new OpenFolderDialog
        {
            Title = paths.Count == 1 ? L.F("Move “{0}” to", Path.GetFileName(paths[0])) : L.P(paths.Count, "Move {0} item to", "Move {0} items to"),
            InitialDirectory = Path.GetDirectoryName(paths[0]),
        };
        if (dialog.ShowDialog() != true)
            return;
        var destination = dialog.FolderName;
        var moved = new List<string>();
        var renames = new List<Jobs.RenamedPath>();
        await TransferAllAsync(paths, path => Path.Combine(destination, Path.GetFileName(path)), move: true, (path, target, arrived, made) =>
        {
            if (arrived)
                moved.Add(target);
            if (made)
                renames.Add(new Jobs.RenamedPath(path, target));
        });
        if (moved.Count > 0)
        {
            // History keeps it, as it does for a folder petal: undo puts the files back.
            Jobs.History.Add(L.F("Moved to {0}", Path.GetFileName(destination.TrimEnd('\\'))), paths, [], renames);
            var card = HudCard.ShowAt(at, "Moved", "");
            card.Succeed(moved.Count == 1 ? L.T("Moved") : L.P(moved.Count, "Moved {0} item", "Moved {0} items"), Path.GetFileName(destination), () => ExplorerSelection.Reveal(moved));
        }
    }

    /// <summary>
    /// Each file or folder to its place, one after another, on a thread of their own so that DropWheel's windows go on
    /// working through a long copy. Cancel in Windows' progress window stops the rest. <paramref name="done"/> is called
    /// back on the calling thread once all is over, for each file that was tried.
    /// </summary>
    private static async Task TransferAllAsync(IReadOnlyList<string> paths, Func<string, string?> targetOf, bool move, Action<string, string, bool, bool> done)
    {
        var results = new List<(string Path, string Target, bool Arrived, bool Made)>();
        var finished = new TaskCompletionSource();
        // Windows' copy engine shows its own windows: it needs a thread of the single-threaded kind.
        var dispatcher = Application.Current.Dispatcher;
        var worker = new Thread(() =>
        {
            for (int i = 0; i < paths.Count; i++)
            {
                var path = paths[i];
                if (targetOf(path) is not { } target)
                    continue;
                try
                {
                    var (arrived, made, cancelled) = Transfer(path, target, move);
                    results.Add((path, target, arrived, made));
                    // Windows says the same for Cancel and for Skip on a name already there: the user tells which.
                    int left = paths.Count - i - 1;
                    if (cancelled && left > 0 && dispatcher.Invoke(() => Util.Ask.Confirm(null,
                            move ? L.P(left, "Stop moving? {0} more item isn't moved yet.", "Stop moving? {0} more items aren't moved yet.")
                                 : L.P(left, "Stop copying? {0} more item isn't copied yet.", "Stop copying? {0} more items aren't copied yet."),
                            "DropWheel")))
                        break;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"{(move ? "Moving" : "Copying")} {path}");
                }
            }
            finished.SetResult();
        }) { IsBackground = true, Name = "File transfer" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        await finished.Task;
        foreach (var (path, target, arrived, made) in results)
            done(path, target, arrived, made);
    }

    /// <summary>
    /// One file or folder to its place, by Windows' own copy engine: its progress, its questions about names already
    /// there, and Ctrl+Z in Explorer.
    /// </summary>
    /// <returns>
    /// Whether it arrived; and whether undoing may take away what is there now. It may not when something of the
    /// user's had that name before: a file that was replaced or kept, a folder the new one was put into.
    /// </returns>
    private static (bool Arrived, bool Made, bool Cancelled) Transfer(string path, string target, bool move)
    {
        bool folder = Directory.Exists(path);
        bool there = File.Exists(target) || Directory.Exists(target);
        var before = Jobs.FileMark.Of(target);
        bool cancelled = false;
        try
        {
            if (move && folder)
                FileSystem.MoveDirectory(path, target, UIOption.AllDialogs, UICancelOption.ThrowException);
            else if (move)
                FileSystem.MoveFile(path, target, UIOption.AllDialogs, UICancelOption.ThrowException);
            else if (folder)
                FileSystem.CopyDirectory(path, target, UIOption.AllDialogs, UICancelOption.ThrowException);
            else
                FileSystem.CopyFile(path, target, UIOption.AllDialogs, UICancelOption.ThrowException);
        }
        catch (OperationCanceledException)
        {
            // Cancel, or No in Windows' question about a name already there: what is there now is still worked out below.
            cancelled = true;
        }

        bool gone = !File.Exists(path) && !Directory.Exists(path);
        if (!File.Exists(target) && !Directory.Exists(target))
            return (false, false, cancelled);
        // Something had the name: it is the new one only if the old one went away (a move) or changed (a copy).
        if (there)
            return (move ? gone : folder || before != Jobs.FileMark.Of(target), false, cancelled);
        return (true, !move || gone, cancelled);
    }

    /// <summary>Files or folders in Visual Studio Code, one window for all of them.</summary>
    private static void OpenInCode(IReadOnlyList<string> paths, ScreenPoint at)
    {
        if (Overlay.CodeEditor.Path is not { } code)
        {
            HudCard.ShowAt(at, L.T("Open in VS Code"), "").Fail(L.T("Open in VS Code"), L.T("VS Code isn't installed"));
            return;
        }
        var start = new ProcessStartInfo(code) { UseShellExecute = false };
        foreach (var path in paths)
            start.ArgumentList.Add(path);
        Process.Start(start);
    }

    /// <summary>
    /// Copies or moves files onto a folder petal with Windows' own copy engine (its progress and its questions
    /// about names already there). History keeps it: copies go to the Recycle Bin on undo, moved files go back.
    /// </summary>
    public async Task ToFolderAsync(IReadOnlyList<string> paths, Wheels.FolderDestination destination, ScreenPoint at)
    {
        var folder = destination.Folder;
        var name = destination.Name ?? Path.GetFileName(folder.TrimEnd('\\'));
        if (!Directory.Exists(folder))
        {
            HudCard.ShowAt(at, name, "").Fail(name, L.T("The folder isn't there any more"));
            return;
        }
        var done = new List<string>();
        var made = new List<string>();
        var renames = new List<Jobs.RenamedPath>();
        await TransferAllAsync(paths, path =>
        {
            var target = Path.Combine(folder, Path.GetFileName(path.TrimEnd('\\')));
            return string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ? null : target;
        }, destination.Move, (path, target, arrived, isNew) =>
        {
            if (arrived)
                done.Add(target);
            if (isNew && destination.Move)
                renames.Add(new Jobs.RenamedPath(path, target));
            else if (isNew)
                made.Add(target);
        });
        if (done.Count == 0)
            return;
        if (destination.Move)
            Jobs.History.Add(L.F("Moved to {0}", name), paths, [], renames);
        else
            Jobs.History.Add(L.F("Copied to {0}", name), paths, made);
        var card = HudCard.ShowAt(at, name, "");
        var title = destination.Move
            ? done.Count == 1 ? L.T("Moved") : L.P(done.Count, "Moved {0} item", "Moved {0} items")
            : done.Count == 1 ? L.T("Copied") : L.P(done.Count, "Copied {0} item", "Copied {0} items");
        card.Succeed(title, name, () => ExplorerSelection.Reveal(done));
    }

    private static void OpenTerminal(string path)
    {
        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var wt = ToolLocator.Find("wt.exe", @"%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe");
        try
        {
            if (wt is not null)
            {
                // The folder goes as the working folder, never on the command line: Terminal reads a ";" there as a new command.
                Process.Start(new ProcessStartInfo(wt) { ArgumentList = { "-d", "." }, WorkingDirectory = folder, UseShellExecute = false });
                return;
            }
            var pwsh = ToolLocator.Find("pwsh.exe") ?? "powershell.exe";
            Process.Start(new ProcessStartInfo(pwsh) { ArgumentList = { "-NoExit", "-NoLogo" }, WorkingDirectory = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Opening terminal");
            Process.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = folder, UseShellExecute = true });
        }
    }
}
