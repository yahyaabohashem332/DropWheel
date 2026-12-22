using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Localization;
using Petal.Core.Jobs;
using Petal.Core.Text;
using Petal.Core.Tools;
using Petal.Recipes;

namespace Petal.App.Tools.Windows;

/// <summary>
/// Check Before Sending: each file is looked through first, and what it tells about who made it or holds that shouldn't go
/// further is shown file by file: where a photo was taken, the camera, names, comments, tracked changes, hidden text, e-mail
/// addresses and card numbers. The user then chooses what comes out, and gets clean copies, each looked through again.
/// </summary>
public sealed class CheckBeforeSendingWindow : ToolWindow
{
    private readonly ToolInfo _tool;
    private readonly IReadOnlyList<string> _files;
    private readonly JobRunner _jobs;
    private readonly ScreenPoint _at;
    private readonly TextBlock _status = Text("", "Petal.Caption");
    private readonly StackPanel _found = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _options = new() { Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed };
    private readonly CheckBox _details = new() { Content = L.T("Remove hidden details: places, devices, names, dates and programs"), IsChecked = true };
    private readonly CheckBox _content = new() { Content = L.T("Remove comments, accept tracked changes and remove hidden text (Word, Excel, PowerPoint)"), IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox _cover = new() { Content = L.T("Cover e-mail addresses, phone and card numbers and passwords (PDFs and pictures)"), IsChecked = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox _zip = new() { Content = L.T("Put the clean copies in one ZIP"), IsChecked = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _onlyLooked = Text("", "Petal.Caption");
    private readonly CancellationTokenSource _closing = new();
    private IReadOnlyList<SharingReport>? _reports;
    private readonly TaskCompletionSource _looked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>For tests: ends once every file has been looked through, or looking failed.</summary>
    internal Task Looked => _looked.Task;

    /// <summary>For tests: making the clean copies, once asked for.</summary>
    internal Task? Making { get; private set; }

    internal CheckBox ZipBox => _zip;

    internal CheckBox CoverBox => _cover;

    internal void MakeCopies() => Make();

    public CheckBeforeSendingWindow(ToolInfo tool, IReadOnlyList<string> files, JobRunner jobs, ScreenPoint at) : base(tool.Name, 600)
    {
        _tool = tool;
        _files = files.Where(SharingCheck.CanCheck).ToList();
        _jobs = jobs;
        _at = at;
        Body.Children.Add(Text(FileLabel(_files), "Petal.Section"));
        Body.Children.Add(Text("Looked through on this PC: the files don't leave it, and the originals aren't changed.", "Petal.Caption").WithMarginT(6));
        _status.Margin = new Thickness(0, 12, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(_status);
        Body.Children.Add(_found);
        foreach (var box in new[] { _details, _content, _cover, _zip })
        {
            box.Click += (_, _) => Sync();
            _options.Children.Add(box);
        }
        _onlyLooked.Margin = new Thickness(0, 10, 0, 0);
        _onlyLooked.TextWrapping = TextWrapping.Wrap;
        _options.Children.Add(_onlyLooked);
        Body.Children.Add(_options);
        PrimaryButton.Content = L.T("Make Clean Copies");
        PrimaryButton.IsEnabled = false;
        PrimaryButton.Click += (_, _) => Make();
        Closed += (_, _) => _closing.Cancel();
        Loaded += async (_, _) => await LookAsync();
    }

    /// <summary>For the design snapshots: what looking through found, shown without looking.</summary>
    internal CheckBeforeSendingWindow(ToolInfo tool, IReadOnlyList<SharingReport> reports, JobRunner jobs, ScreenPoint at)
        : this(tool, reports.Select(r => r.Path).ToList(), jobs, at)
    {
        Show(reports);
    }

    private async Task LookAsync()
    {
        if (_reports is not null)
            return;
        var reports = new List<SharingReport>();
        try
        {
            for (int i = 0; i < _files.Count; i++)
            {
                var file = _files[i];
                var (index, count) = (i, _files.Count);
                void Say(double f) => _status.Text = L.F("Looking through {0}…", Path.GetFileName(file))
                    + (count > 1 ? $" {index + 1}/{count}" : "") + " " + (int)(Math.Clamp(f, 0, 1) * 100) + "%";
                Say(0);
                reports.Add(await SharingCheck.InspectAsync(file, true, new Progress<double>(Say), _closing.Token));
            }
            Show(reports);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(ex, "Checking files before sending");
            _status.Text = L.T("That didn't work.") + " " + L.T(ex.Message);
        }
        finally
        {
            _looked.TrySetResult();
        }
    }

    private void Show(IReadOnlyList<SharingReport> reports)
    {
        _reports = reports;
        _found.Children.Clear();
        int things = reports.Sum(r => r.Findings.Count);
        _status.Text = things == 0
            ? L.T("Nothing was found that tells who made these files or shouldn't go further.")
            : L.T("Found in the files, before anything is sent:");
        foreach (var report in reports)
            _found.Children.Add(Block(report));

        bool office = reports.Any(r => r.Cleanable && Petal.Engines.Documents.Office.OfficeMetadata.CanClean(r.Path));
        bool coverable = reports.Any(r => r.Coverable && r.Findings.Any(f => f.Kind == SharingKind.Private));
        _content.Visibility = office ? Visibility.Visible : Visibility.Collapsed;
        _cover.Visibility = coverable ? Visibility.Visible : Visibility.Collapsed;
        _zip.Visibility = reports.Count(r => r.Cleanable) > 1 ? Visibility.Visible : Visibility.Collapsed;
        int onlyLooked = reports.Count(r => !r.Cleanable);
        _onlyLooked.Text = onlyLooked == 0 ? "" : L.P(onlyLooked, "{0} file can only be looked through: DropWheel doesn't change text files or files it couldn't open.",
            "{0} files can only be looked through: DropWheel doesn't change text files or files it couldn't open.");
        _onlyLooked.Visibility = onlyLooked == 0 ? Visibility.Collapsed : Visibility.Visible;
        // Office files hold private details in their words too, which only their own program can take out.
        if (reports.Any(r => r.Cleanable && !r.Coverable && r.Findings.Any(f => f.Kind == SharingKind.Private)))
            _onlyLooked.Text = (_onlyLooked.Text + " " + L.T("E-mail addresses and numbers in Word, Excel and PowerPoint files stay: change them there before sending.")).Trim();
        if (_onlyLooked.Text.Length > 0)
            _onlyLooked.Visibility = Visibility.Visible;
        _options.Visibility = reports.Any(r => r.Cleanable) ? Visibility.Visible : Visibility.Collapsed;
        Sync();
    }

    private static UIElement Block(SharingReport report)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var name = PlainText(Path.GetFileName(report.Path), "Petal.Body");
        name.FontWeight = FontWeights.SemiBold;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        panel.Children.Add(name);
        if (report.Problem is { } problem)
            panel.Children.Add(Line(L.T(problem)));
        if (report.Findings.Count == 0 && report.Problem is null)
            panel.Children.Add(Line(L.T("Nothing found.")));
        foreach (var finding in report.Findings.Take(12))
            panel.Children.Add(Line(Say(finding)));
        if (report.Findings.Count > 12)
            panel.Children.Add(Line(L.P(report.Findings.Count - 12, "and {0} more", "and {0} more")));
        return panel;
    }

    private static TextBlock Line(string text)
    {
        var line = PlainText("", "Petal.Caption");
        line.Text = "•  " + text;
        line.TextWrapping = TextWrapping.Wrap;
        line.Margin = new Thickness(8, 3, 0, 0);
        return line;
    }

    /// <summary>One thing found, in the interface's words; a value with digits and Latin letters (a place, a date, a card) reads left to right.</summary>
    internal static string Say(SharingFinding f) => f.Kind switch
    {
        SharingKind.Location => L.F("Where it was taken: {0}", Ltr(f.Value)),
        SharingKind.Device => L.F("Camera or device: {0}", Ltr(f.Value)),
        SharingKind.Person => L.F("Name: {0}", Ltr(f.Value)),
        SharingKind.Date => L.F("Date: {0}", Ltr(f.Value)),
        SharingKind.Software => L.F("Made with: {0}", Ltr(f.Value)),
        SharingKind.Other => L.F("Hidden detail: {0}", Ltr(f.Value)),
        SharingKind.Comments => L.P(f.Count, "{0} comment, with who wrote it", "{0} comments, with who wrote them"),
        SharingKind.Changes => L.P(f.Count, "{0} tracked change: what was deleted is still in the file", "{0} tracked changes: what was deleted is still in the file"),
        SharingKind.Hidden => L.P(f.Count, "{0} piece of hidden text", "{0} pieces of hidden text"),
        SharingKind.Private => (f.Private switch
        {
            PrivateKind.Email => L.P(f.Count, "{0} e-mail address", "{0} e-mail addresses"),
            PrivateKind.Phone => L.P(f.Count, "{0} phone number", "{0} phone numbers"),
            PrivateKind.Card => L.P(f.Count, "{0} card number", "{0} card numbers"),
            PrivateKind.Iban => L.P(f.Count, "{0} IBAN", "{0} IBANs"),
            PrivateKind.Address => L.P(f.Count, "{0} IP address", "{0} IP addresses"),
            _ => L.P(f.Count, "{0} password", "{0} passwords"),
        }) + (f.Value.Length > 0 ? " (" + Ltr(f.Value) + ")" : ""),
        _ => f.Value,
    };

    /// <summary>
    /// A value held left to right as a whole in a right-to-left interface: marks at its ends aren't enough for WPF once it has
    /// several runs ("41.0082, 28.9784", "2026:07:14 18:32:05", "41••••••11"), so it is embedded.
    /// </summary>
    private static string Ltr(string value) => L.IsRightToLeft && value.Length > 0 ? "\u202A" + value + "\u202C" : value;

    private SharingOptions Options => new(
        _details.IsChecked == true,
        _content.IsChecked == true && _content.Visibility == Visibility.Visible,
        _cover.IsChecked == true && _cover.Visibility == Visibility.Visible);

    private void Sync()
    {
        var options = Options;
        PrimaryButton.IsEnabled = _reports is { } reports && reports.Any(r => r.Cleanable) && (options.Details || options.Content || options.Cover);
        FooterNote = _reports?.FirstOrDefault(r => r.Cleanable) is { } first ? Path.GetFileName(OutputNaming.ForTool(first.Path, _tool)) : "";
    }

    private void Make()
    {
        if (_reports is not { } reports)
            return;
        var files = reports.Where(r => r.Cleanable).Select(r => r.Path).ToList();
        var options = Options;
        bool zip = _zip.IsChecked == true && _zip.Visibility == Visibility.Visible;
        var tool = _tool;
        var left = new ConcurrentQueue<(string File, SharingFinding Finding)>();
        int covered = 0;
        Close();

        async Task<string> CleanOne(string file, IProgress<double>? progress, CancellationToken ct)
        {
            var output = OutputNaming.ForTool(file, tool);
            var cleaned = await SharingCheck.CleanAsync(file, output, options, progress, ct);
            Interlocked.Add(ref covered, cleaned.Covered);
            foreach (var finding in cleaned.Left)
                left.Enqueue((file, finding));
            if (cleaned.Left.Count > 0)
                Log.Info($"Check Before Sending: {cleaned.Left.Count} things still in a clean copy ({string.Join(", ", cleaned.Left.Select(f => f.Kind).Distinct())})");
            return output;
        }

        string? Describe(IReadOnlyList<string> _)
        {
            var parts = new List<string>();
            if (covered > 0)
                parts.Add(L.P(covered, "{0} private detail covered", "{0} private details covered"));
            parts.Add(left.IsEmpty
                ? L.T("Checked again: nothing chosen is left")
                : L.P(left.Count, "Checked again: {0} thing is still there, open the copy to see", "Checked again: {0} things are still there, open the copies to see"));
            return string.Join(" · ", parts);
        }

        List<WorkItem> work;
        if (!zip)
            work = files.Select(file => new WorkItem(file, Path.GetFileName(file), async (p, ct) =>
                (IReadOnlyList<string>)[await CleanOne(file, p, ct)])).ToList();
        else
            work = [new WorkItem(files[0], L.P(files.Count, "{0} file", "{0} files"), async (p, ct) =>
            {
                var made = new List<string>();
                try
                {
                    for (int i = 0; i < files.Count; i++)
                    {
                        int index = i;
                        made.Add(await CleanOne(files[i], new Progress<double>(f => p.Report((index + f) / (files.Count + 1))), ct));
                    }
                    var folder = OutputNaming.DirectoryFor(files[0]);
                    var archive = OutputNaming.Unique(folder, L.T("Clean copies"), "zip");
                    await Task.Run(() =>
                    {
                        using var zipFile = ZipFile.Open(archive, ZipArchiveMode.Create);
                        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var file in made)
                        {
                            var entry = Path.GetFileName(file);
                            for (int n = 2; !names.Add(entry); n++)
                                entry = Path.GetFileNameWithoutExtension(file) + " " + n + Path.GetExtension(file);
                            zipFile.CreateEntryFromFile(file, entry, CompressionLevel.Optimal);
                        }
                    }, ct);
                    return (IReadOnlyList<string>)[archive];
                }
                finally
                {
                    // The copies made for the ZIP are DropWheel's own, made just now: only the ZIP stays.
                    foreach (var file in made)
                        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            })];
        Making = _jobs.RunAsync("Making clean copies", "Clean copies made", work, _at, Describe, JobRunner.BatchWidth(files));
    }
}
