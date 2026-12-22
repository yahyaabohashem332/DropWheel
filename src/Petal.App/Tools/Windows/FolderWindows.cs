using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Petal.App.Input;
using Petal.App.Jobs;
using Petal.App.Localization;
using Petal.App.Settings;
using Petal.App.Tools.Parts;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Core.Tools;
using Petal.Recipes;
using Petal.Recipes.Cloud;

namespace Petal.App.Tools.Windows;

/// <summary>The tools for a dropped folder as a whole.</summary>
public static class FolderToolSetup
{
    public static void Register()
    {
        ToolLauncher.RegisterFolder(ToolId.OrganizeFolder, (t, c, j, a) => new OrganizeFolderWindow(t, c, j, a));
        ToolLauncher.RegisterFolder(ToolId.FolderPdf, (t, c, j, a) => new FolderPdfWindow(t, c, j, a));
        ToolLauncher.RegisterFolder(ToolId.ContactSheet, (t, c, j, a) => new ContactSheetWindow(t, c, j, a));
        ToolLauncher.RegisterFolder(ToolId.FolderReport, (t, c, j, a) => new FolderReportWindow(t, c, j, a));
        ToolLauncher.RegisterFolder(ToolId.GatherFiles, (t, c, j, a) => new GatherFilesWindow(t, c, j, a));
    }
}

/// <summary>A window for one or more dropped folders; each folder is worked on by itself.</summary>
public abstract class FolderToolWindow : ToolWindow
{
    protected FolderToolWindow(ToolInfo tool, FolderContents contents, JobRunner jobs, ScreenPoint at, double width = 420)
        : base(tool.Name, width)
    {
        Tool = tool;
        Contents = contents;
        Jobs = jobs;
        At = at;
    }

    protected ToolInfo Tool { get; }
    protected FolderContents Contents { get; }
    protected JobRunner Jobs { get; }
    protected ScreenPoint At { get; }

    /// <summary>"Trip", or "3 folders".</summary>
    protected string FolderLabel => Contents.Folders.Count == 1 ? FolderContents.NameOf(Contents.Folders[0]) : L.P(Contents.Folders.Count, "{0} folder", "{0} folders");

    /// <summary>A folder's files, or only those directly inside it.</summary>
    protected IReadOnlyList<FolderFile> FilesOf(string root, bool subfolders) =>
        Contents.Files.Where(f => string.Equals(f.Root, root, StringComparison.OrdinalIgnoreCase) && (subfolders || f.RelativeDirectory.Length == 0)).ToList();

    protected IReadOnlyList<FolderFile> AllFiles(bool subfolders) => Contents.Folders.SelectMany(r => FilesOf(r, subfolders)).ToList();

    /// <summary>A new file or folder beside the dropped folder (or in the folder chosen for results): "Trip Report.xlsx".</summary>
    protected static string Beside(string root, string stem, string? extension) =>
        OutputNaming.Unique(SettingsStore.Current.OutputDirectoryFor(root) ?? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)) ?? OnDrive(root), stem, extension);

    /// <summary>
    /// A whole drive has nothing beside it: what is made of it goes at its top, except on Windows' own drive, whose top
    /// isn't the user's to write in; there it goes into Documents.
    /// </summary>
    private static string OnDrive(string root) =>
        string.Equals(Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : root;

    protected static CheckBox Check(string label, bool on) =>
        new() { Content = new TextBlock { Text = L.T(label), TextWrapping = TextWrapping.Wrap }, IsChecked = on, Margin = new Thickness(0, 10, 0, 0) };

    /// <summary>A file name for the footer; in Arabic a closing bracket stays with the name it belongs to.</summary>
    protected static string Name(string path) => L.IsRightToLeft ? Path.GetFileName(path) + "\u200E" : Path.GetFileName(path);

    protected static bool On(CheckBox box) => box.IsChecked == true;

    protected static bool IsPicture(FolderFile f) => f.Kind == FormatFamily.Image;
}

/// <summary>
/// Sorts a folder's files into folders by what they are, by the month they are from, or as the user describes it in their
/// own words: then the AI model writes rules, DropWheel shows where every file would go, and nothing moves before the user
/// says so. Undone from History.
/// </summary>
public sealed class OrganizeFolderWindow : FolderToolWindow
{
    private readonly Segmented<string> _by = Segments([("kind", "By kind"), ("month", "By month"), ("words", "As I describe")], "kind");
    private readonly CheckBox _screenshots = Check("Screenshots in a folder of their own", true);
    private readonly CheckBox _invoices = Check("Invoices and receipts in a folder of their own", true);
    private readonly CheckBox _rename = Check("Rename photos after the moment they were taken", false);
    private readonly CheckBox _subfolders = Check("Include files in subfolders", false);
    private readonly StackPanel _kindOptions = new();
    private readonly TextBlock _summary;

    // As I describe.
    private readonly StackPanel _words = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox _request = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxHeight = 140, MaxLength = 600,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8, 7, 8, 7), Margin = new Thickness(0, 6, 0, 0),
    };
    private readonly ModelPanel _writer = new(OrganizeByWords.Models) { Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _where = Text("", "Petal.Caption");
    private readonly TextBlock _status = Text("", "Petal.Caption");
    private readonly StackPanel _plan = new() { Margin = new Thickness(0, 12, 0, 0) };
    private IReadOnlyList<SortRule>? _rules;
    private Dictionary<string, IReadOnlyList<SortedFile>>? _looked;
    private readonly HashSet<int> _off = [];
    private readonly HashSet<string> _kept = new(StringComparer.OrdinalIgnoreCase);
    private string _planned = "";
    private bool _planSubfolders;
    private CancellationTokenSource? _cts;

    /// <summary>The most files listed under a rule, each with a box to keep it where it is.</summary>
    private const int Listed = 200;

    public OrganizeFolderWindow(ToolInfo tool, FolderContents contents, JobRunner jobs, ScreenPoint at) : base(tool, contents, jobs, at, 460)
    {
        // History can put it back only when a history is kept (Settings).
        Body.Children.Add(Text(SettingsStore.Current.KeepHistory
            ? L.F("Sorts the files of “{0}” into folders. Nothing is copied or deleted, and History can put everything back.", FolderLabel)
            : L.F("Sorts the files of “{0}” into folders. Nothing is copied or deleted.", FolderLabel), "Petal.Caption"));
        Body.Children.Add(Row("Sort", _by, 90, 12));
        _kindOptions.Children.Add(_screenshots);
        _kindOptions.Children.Add(_invoices);
        _kindOptions.Children.Add(Text("Invoices are recognised by reading the text of PDFs and photos, which takes a little longer.", "Petal.Caption").WithMarginT(4));
        Body.Children.Add(_kindOptions);

        var hint = Text("Say how you want it sorted, in your own words. For example: invoices in one folder, photos by year, and leave the rest as it is.", "Petal.Caption");
        hint.Margin = new Thickness(0, 12, 0, 0);
        _words.Children.Add(hint);
        _words.Children.Add(_request);
        _words.Children.Add(_writer);
        _where.Margin = new Thickness(0, 6, 0, 0);
        _words.Children.Add(_where);
        _status.Margin = new Thickness(0, 8, 0, 0);
        _words.Children.Add(_status);
        _words.Children.Add(_plan);
        // Subfolders change the plan: they come before it.
        Body.Children.Add(_rename);
        Body.Children.Add(_subfolders);
        Body.Children.Add(_words);
        _summary = Text("", "Petal.Caption");
        _summary.TextWrapping = TextWrapping.Wrap;
        _summary.Margin = new Thickness(0, 14, 0, 0);
        Body.Children.Add(_summary);
        _by.Changed += _ => Sync();
        _subfolders.Checked += (_, _) => Sync();
        _subfolders.Unchecked += (_, _) => Sync();
        _request.TextChanged += (_, _) => SyncButton();
        _writer.Ready += Sync;
        _writer.Switched += Sync;
        PrimaryButton.Content = L.T("Organize");
        PrimaryButton.Click += (_, _) => Primary();
        Closed += (_, _) => _cts?.Cancel();
        Sync();
    }

    private bool ByWords => _by.Value == "words";

    /// <summary>A plan is shown, made for what the box says now and the same files.</summary>
    private bool Planned => _rules is not null && _planned == _request.Text.Trim() && _planSubfolders == On(_subfolders);

    private void Sync()
    {
        _kindOptions.Visibility = _by.Value == "kind" ? Visibility.Visible : Visibility.Collapsed;
        _words.Visibility = ByWords ? Visibility.Visible : Visibility.Collapsed;
        _rename.Visibility = ByWords ? Visibility.Collapsed : Visibility.Visible;
        _summary.Visibility = ByWords ? Visibility.Collapsed : Visibility.Visible;
        _writer.Wanted = ByWords;
        _where.Text = CloudAi.CanWrite ? L.F("What the folder holds (names, types and dates, never the files) goes to {0}, on your own API key.", CloudAi.Name(CloudAi.Writing!.Provider))
            : L.T("It runs on this PC: nothing about the folder leaves it.");
        SyncButton();
        if (ByWords)
            return;
        var files = AllFiles(On(_subfolders));
        if (_by.Value == "month")
        {
            _summary.Text = L.P(files.Count, "{0} file goes into a folder for its year and month (2024 › 2024-07): photos by the day they were taken, the rest by the day they last changed.",
                "{0} files go into folders for their year and month (2024 › 2024-07): photos by the day they were taken, the rest by the day they last changed.");
            return;
        }
        // By what they are; screenshots and invoices are told apart while sorting.
        var plain = new OrganizeOptions { Screenshots = false, Invoices = false };
        var counts = files.GroupBy(f => Organizer.CategoryAsync(f.Path, plain, Jobs.Converters, SettingsStore.Current.Conversion).GetAwaiter().GetResult())
            .ToDictionary(g => g.Key ?? (FileCategory)(-1), g => g.Count());
        var parts = Enum.GetValues<FileCategory>().Where(counts.ContainsKey)
            .Select(c => $"{(L.IsArabic ? Organizer.Names(c)[1] : L.T(Organizer.Names(c)[0]))} {counts[c]}").ToList();
        if (counts.TryGetValue((FileCategory)(-1), out var stay))
            parts.Add(L.P(stay, "{0} other file stays where it is", "{0} other files stay where they are"));
        _summary.Text = parts.Count == 0 ? L.T("There are no files to sort.") : string.Join(" · ", parts);
    }

    private void SyncButton()
    {
        if (!ByWords)
        {
            PrimaryButton.Content = L.T("Organize");
            PrimaryButton.IsEnabled = true;
            return;
        }
        bool planned = Planned;
        PrimaryButton.Content = L.T(planned ? "Organize" : "Make a Plan");
        PrimaryButton.IsEnabled = _cts is null && (planned ? Moves().Count > 0 : _request.Text.Trim().Length > 0 && (_writer.IsReady || OrganizeByWords.Ready));
        _plan.Opacity = planned || _rules is null ? 1 : 0.45;
    }

    private void Primary()
    {
        if (!ByWords)
            Apply();
        else if (Planned)
            ApplyPlan();
        else
            _ = MakePlanAsync();
    }

    // ---- As I describe ----

    /// <summary>For tests: making the plan, once asked for.</summary>
    internal Task? Planning { get; private set; }

    /// <summary>For tests: moving the files of the plan, once asked for.</summary>
    internal Task? Organizing { get; private set; }

    internal TextBox RequestBox => _request;

    internal bool IncludeSubfolders
    {
        set => _subfolders.IsChecked = value;
    }

    internal void Describe() => _by.Value = "words";

    internal void Press() => Primary();

    private Task MakePlanAsync() => Planning = MakePlanCoreAsync();

    private async Task MakePlanCoreAsync()
    {
        var request = _request.Text.Trim();
        bool subfolders = On(_subfolders);
        var roots = Contents.Folders;
        var files = roots.ToDictionary(r => r, r => (IReadOnlyList<string>)FilesOf(r, subfolders).Select(f => f.Path).ToList(), StringComparer.OrdinalIgnoreCase);
        var all = files.Values.SelectMany(f => f).ToList();
        if (all.Count == 0)
        {
            _status.Text = L.T("There are no files to sort.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _cts = cts;
        _plan.Children.Clear();
        _rules = null;
        SyncButton();
        try
        {
            _status.Text = L.T("The AI model is writing the rules…");
            var rules = await OrganizeByWords.RulesAsync(roots[0], all, request, cts.Token);
            _status.Text = L.T("Seeing where each file goes…");
            var looked = new Dictionary<string, IReadOnlyList<SortedFile>>(StringComparer.OrdinalIgnoreCase);
            var settings = SettingsStore.Current.Conversion;
            int done = 0;
            foreach (var root in roots)
            {
                int before = done;
                var progress = new Progress<double>(p => _status.Text = L.F("Seeing where each file goes… {0}%", (int)(100 * (before + p * files[root].Count) / all.Count)));
                looked[root] = await Task.Run(() => OrganizeByWords.LookAsync(files[root], rules, Jobs.Converters, settings, progress, cts.Token), cts.Token);
                done += files[root].Count;
            }
            ShowPlan(rules, looked, request, subfolders);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "";
        }
        catch (Exception ex) when (ex is SortRulesException or InvalidOperationException or IOException or System.Net.Http.HttpRequestException)
        {
            _status.Text = L.T("That didn't work.") + " " + L.T(ex.Message);
        }
        finally
        {
            _cts = null;
            SyncButton();
        }
    }

    /// <summary>Shows where the files would go, rule by rule; each rule and each file can be left out.</summary>
    internal void ShowPlan(IReadOnlyList<SortRule> rules, Dictionary<string, IReadOnlyList<SortedFile>> looked, string request, bool subfolders)
    {
        _rules = rules;
        _looked = looked;
        _planned = request;
        _planSubfolders = subfolders;
        _off.Clear();
        _kept.Clear();
        Redraw();
        SyncButton();
    }

    private IReadOnlyList<SortMove> AllMoves(out int staying)
    {
        var moves = new List<SortMove>();
        staying = 0;
        foreach (var (root, files) in _looked!)
        {
            var plan = OrganizeByWords.Plan(root, files, _rules!, _off);
            moves.AddRange(plan.Moves);
            staying += plan.Staying;
        }
        return moves;
    }

    /// <summary>The moves the user kept: rules on, files not unticked.</summary>
    private List<SortMove> Moves() => _rules is null ? [] : AllMoves(out _).Where(m => !_kept.Contains(m.From)).ToList();

    private void Redraw()
    {
        _plan.Children.Clear();
        var moves = AllMoves(out int staying);
        int moving = moves.Count(m => !_kept.Contains(m.From));
        staying += moves.Count - moving;
        _status.Text = moving == 0 ? L.T("No file would move: every file is where these rules put it, or no rule takes it.")
            : L.P(moving, "{0} file would move", "{0} files would move") + " · " + L.P(staying, "{0} file stays where it is", "{0} files stay where they are");
        for (int i = 0; i < _rules!.Count; i++)
        {
            int index = i;
            var rule = _rules[i];
            var mine = moves.Where(m => m.Rule == i).ToList();
            var head = new CheckBox
            {
                IsChecked = !_off.Contains(i),
                Margin = new Thickness(0, 8, 0, 0),
                Content = new TextBlock { Text = Into(rule, mine) + " · " + (_off.Contains(i) ? L.T("off") : L.P(mine.Count, "{0} file", "{0} files")), TextWrapping = TextWrapping.Wrap },
            };
            head.Checked += (_, _) => { _off.Remove(index); Redraw(); SyncButton(); };
            head.Unchecked += (_, _) => { _off.Add(index); Redraw(); SyncButton(); };
            _plan.Children.Add(head);
            var conditions = Conditions(rule);
            if (conditions.Length > 0)
                _plan.Children.Add(Text(conditions, "Petal.Caption").WithMarginT(2));
            if (mine.Count == 0)
                continue;
            var list = new StackPanel { Margin = new Thickness(26, 2, 0, 0) };
            foreach (var move in mine.Take(Listed))
            {
                var root = _looked!.Keys.First(r => move.From.StartsWith(r, StringComparison.OrdinalIgnoreCase));
                var file = new CheckBox
                {
                    IsChecked = !_kept.Contains(move.From),
                    Margin = new Thickness(0, 3, 0, 0),
                    Content = new TextBlock { Text = Row(root, move), TextTrimming = TextTrimming.CharacterEllipsis },
                };
                file.Checked += (_, _) => { _kept.Remove(move.From); Redraw(); SyncButton(); };
                file.Unchecked += (_, _) => { _kept.Add(move.From); Redraw(); SyncButton(); };
                list.Children.Add(file);
            }
            if (mine.Count > Listed)
                list.Children.Add(Text(L.F("and {0} more", mine.Count - Listed), "Petal.Caption").WithMarginT(3));
            _plan.Children.Add(new Expander { Header = L.T("Files"), Content = list, Margin = new Thickness(26, 2, 0, 0), IsExpanded = _rules.Count == 1 || moves.Count <= 12 });
        }
    }

    /// <summary>
    /// Where a rule puts its files: the folders themselves where it names them by year, month or kind ("Photos › 2022",
    /// "Photos › 2023" and how many more), never "{year}".
    /// </summary>
    private string Into(SortRule rule, IReadOnlyList<SortMove> mine)
    {
        static string Shown(string folder) => folder.Replace("/", " › ").Replace("\\", " › ");
        if (!rule.Folder.Contains('{'))
            return L.F("Into “{0}”", Shown(rule.Folder));
        var folders = mine.Select(m =>
        {
            var root = _looked!.Keys.First(r => m.From.StartsWith(r, StringComparison.OrdinalIgnoreCase));
            return Path.GetRelativePath(root, Path.GetDirectoryName(m.To)!);
        }).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count == 0)
            return L.F("Into “{0}”", Shown(Regex.Replace(rule.Folder, @"/?\{(year|month|kind)\}", "", RegexOptions.IgnoreCase)));
        var named = string.Join(L.IsRightToLeft ? "، " : ", ", folders.Take(3).Select(Shown));
        return L.F("Into “{0}”", named) + (folders.Count > 3 ? " " + L.F("and {0} more", folders.Count - 3) : "");
    }

    /// <summary>
    /// A file and where it goes: "Day 2 › beach.jpg → Photos › 2022", with its new name only when a number had to be added.
    /// Right to left, each name is held in its own direction, so a Latin name and an Arabic folder don't run into each other.
    /// </summary>
    private static string Row(string root, SortMove move)
    {
        static string Held(string part) => !L.IsRightToLeft ? part
            : part.FirstOrDefault(char.IsLetterOrDigit) is var c && c is >= '\u0590' and <= '\u08FF' ? "\u202B" + part + "\u202C" : "\u202A" + part + "\u202C";
        static string Path(string relative) => string.Join(" › ", relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(Held));
        var from = System.IO.Path.GetRelativePath(root, move.From);
        var to = System.IO.Path.GetRelativePath(root, move.To);
        bool renamed = !string.Equals(System.IO.Path.GetFileName(move.From), System.IO.Path.GetFileName(move.To), StringComparison.Ordinal);
        var folder = System.IO.Path.GetDirectoryName(to) ?? "";
        return Path(from) + (L.IsRightToLeft ? "  ←  " : "  →  ") + Path(renamed ? to : folder);
    }

    /// <summary>What a rule asks, in the interface's words.</summary>
    private static string Conditions(SortRule rule)
    {
        var parts = new List<string>();
        var comma = L.IsRightToLeft ? "، " : ", ";
        if (rule.Kinds.Count > 0)
            parts.Add(string.Join(comma, rule.Kinds.Select(k => L.T(OrganizeByWords.KindFolder(k)))));
        if (rule.Extensions.Count > 0)
            parts.Add(string.Join(comma, rule.Extensions));
        if (rule.NameWords.Count > 0)
            parts.Add(L.F("name has: {0}", string.Join(comma, rule.NameWords)));
        if (rule.TextWords.Count > 0)
            parts.Add(L.F("text has: {0}", string.Join(comma, rule.TextWords)));
        if (rule.After is { } after)
            parts.Add(L.F("from {0}", after.ToString("d", L.Culture)));
        if (rule.Before is { } before)
            parts.Add(L.F("before {0}", before.ToString("d", L.Culture)));
        if (rule.LargerMb is { } larger)
            parts.Add(L.F("over {0} MB", larger.ToString("0.#", L.Culture)));
        if (rule.SmallerMb is { } smaller)
            parts.Add(L.F("under {0} MB", smaller.ToString("0.#", L.Culture)));
        return parts.Count == 0 ? L.T("every other file") : string.Join(" · ", parts);
    }

    private void ApplyPlan()
    {
        var moves = Moves();
        if (moves.Count == 0)
            return;
        var roots = _looked!.Keys.ToList();
        int moved = 0, left = 0;
        Close();
        var work = roots.Select(root => new WorkItem(root, FolderContents.NameOf(root), (p, ct) =>
        {
            var mine = moves.Where(m => m.From.StartsWith(root, StringComparison.OrdinalIgnoreCase)).ToList();
            var stayed = new List<string>();
            var made = new List<string>();
            var done = OrganizeByWords.Apply(mine, stayed, made, p, ct);
            Interlocked.Add(ref moved, done.Count);
            Interlocked.Add(ref left, stayed.Count);
            // Kept as renames, so undoing moves everything back (never into the Recycle Bin).
            if (done.Count > 0)
                History.Add(L.F("Organized {0}", FolderContents.NameOf(root)), done.Select(m => m.From).ToList(), [], done.Select(m => new RenamedPath(m.From, m.To)).ToList(), folders: made);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult((IReadOnlyList<string>)[]);
        })).ToList();
        Organizing = Jobs.RunAsync("Organizing", "Folder organized", work, At, _ =>
            L.P(moved, "{0} file moved", "{0} files moved") + (left == 0 ? "" : " · " + L.P(left, "{0} file is open in another program and stayed", "{0} files are open in another program and stayed")));
    }

    // ---- By kind, by month ----
    private void Apply()
    {
        bool byMonth = _by.Value == "month", subfolders = On(_subfolders), rename = On(_rename);
        var options = new OrganizeOptions { Screenshots = On(_screenshots), Invoices = On(_invoices), RenameByDate = rename };
        var settings = SettingsStore.Current.Conversion;
        int moved = 0;
        Close();
        var work = Contents.Folders.Select(root => new WorkItem(root, FolderContents.NameOf(root), async (p, ct) =>
        {
            var files = FilesOf(root, subfolders);
            var moves = new List<RenamedPath>();
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var from = files[i].Path;
                    var to = byMonth
                        ? await Organizer.OrganizeByMonthAsync(from, root, rename, ct)
                        : await Organizer.OrganizeAsync(from, root, options, Jobs.Converters, settings, ct);
                    if (to is not null)
                        moves.Add(new RenamedPath(from, to));
                    p.Report((i + 1.0) / files.Count);
                }
            }
            finally
            {
                // Cancelled or failed half way: what was moved is still kept, so undo can put it back.
                Interlocked.Add(ref moved, moves.Count);
                // Kept as renames, so undoing moves everything back (never into the Recycle Bin).
                if (moves.Count > 0)
                    History.Add(L.F("Organized {0}", FolderContents.NameOf(root)), moves.Select(m => m.From).ToList(), [], moves);
            }
            return (IReadOnlyList<string>)[];
        })).ToList();
        _ = Jobs.RunAsync("Organizing", "Folder organized", work, At,
            _ => moved == 0 ? L.T("Everything was in its place already.") : L.P(moved, "{0} file moved", "{0} files moved"));
    }
}

/// <summary>A folder's pictures and PDFs, in their order in the folder, as one PDF beside it.</summary>
public sealed class FolderPdfWindow : FolderToolWindow
{
    private readonly CheckBox _subfolders = Check("Include subfolders", true);
    private readonly Segmented<Petal.Engines.Imaging.PdfPageSize> _page = Segments<Petal.Engines.Imaging.PdfPageSize>(
        [(Petal.Engines.Imaging.PdfPageSize.FitImage, "Picture size"), (Petal.Engines.Imaging.PdfPageSize.A4, "A4"), (Petal.Engines.Imaging.PdfPageSize.Letter, "Letter")],
        Petal.Engines.Imaging.PdfPageSize.FitImage);
    private readonly CheckBox _searchable = Check("Read the text of scanned pages, so the PDF can be searched", false);
    private readonly TextBlock _summary;

    public FolderPdfWindow(ToolInfo tool, FolderContents contents, JobRunner jobs, ScreenPoint at) : base(tool, contents, jobs, at)
    {
        _summary = Text("", "Petal.Caption");
        _summary.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(_summary);
        Body.Children.Add(Row("Pages", _page, 90, 12));
        Body.Children.Add(_subfolders);
        _searchable.IsEnabled = Petal.Engines.Documents.Pdf.SearchablePdf.IsAvailable;
        Body.Children.Add(_searchable);
        _subfolders.Checked += (_, _) => Sync();
        _subfolders.Unchecked += (_, _) => Sync();
        PrimaryButton.Content = L.T("Create PDF");
        PrimaryButton.Click += (_, _) => Apply();
        Sync();
    }

    private IReadOnlyList<FolderFile> Pages(string root) => FilesOf(root, On(_subfolders)).Where(f => IsPicture(f) || f.Format == Formats.Pdf).ToList();

    private void Sync()
    {
        var all = Contents.Folders.SelectMany(Pages).ToList();
        int pictures = all.Count(IsPicture), pdfs = all.Count - pictures;
        var parts = new List<string>();
        if (pictures > 0) parts.Add(L.P(pictures, "{0} picture", "{0} pictures"));
        if (pdfs > 0) parts.Add(L.P(pdfs, "{0} PDF", "{0} PDFs"));
        _summary.Text = all.Count == 0
            ? L.T("There are no pictures or PDFs here.")
            : L.F("{0} become one PDF, in the order they have in the folder.", string.Join(" · ", parts));
        PrimaryButton.IsEnabled = all.Count > 0;
        FooterNote = Contents.Folders.Count == 1 ? Name(Beside(Contents.Folders[0], FolderContents.NameOf(Contents.Folders[0]), "pdf")) : FolderLabel;
    }

    private void Apply()
    {
        var options = new FolderPdfOptions { PageSize = _page.Value, Searchable = On(_searchable) && _searchable.IsEnabled };
        var lists = Contents.Folders.Select(root => (Root: root, Files: Pages(root).Select(f => f.Path).ToList())).Where(l => l.Files.Count > 0).ToList();
        Close();
        var work = lists.Select(l => new WorkItem(l.Root, FolderContents.NameOf(l.Root), async (p, ct) =>
        {
            var output = Beside(l.Root, FolderContents.NameOf(l.Root), "pdf");
            await FolderPdf.CreateAsync(l.Files, output, options with { Title = FolderContents.NameOf(l.Root) }, p, ct);
            return (IReadOnlyList<string>)[output];
        })).ToList();
        _ = Jobs.RunAsync("Creating PDF", "PDF created", work, At);
    }
}

/// <summary>Every picture of a folder as a small print with its name, page after page, in one PDF.</summary>
public sealed class ContactSheetWindow : FolderToolWindow
{
    private readonly Segmented<int> _columns = Segments([(3, "3"), (4, "4"), (5, "5"), (6, "6")], 4);
    private readonly Segmented<SheetPaper> _paper = Segments([(SheetPaper.A4Portrait, "A4"), (SheetPaper.A4Landscape, "A4 landscape"), (SheetPaper.Letter, "Letter")], SheetPaper.A4Portrait);
    private readonly CheckBox _names = Check("Show file names", true);
    private readonly CheckBox _subfolders = Check("Include subfolders", true);
    private readonly TextBlock _summary;

    public ContactSheetWindow(ToolInfo tool, FolderContents contents, JobRunner jobs, ScreenPoint at) : base(tool, contents, jobs, at)
    {
        _summary = Text("", "Petal.Caption");
        Body.Children.Add(_summary);
        Body.Children.Add(Row("Columns", _columns, 90, 12));
        Body.Children.Add(Row("Paper", _paper, 90, 10));
        Body.Children.Add(_names);
        Body.Children.Add(_subfolders);
        _columns.Changed += _ => Sync();
        _paper.Changed += _ => Sync();
        foreach (var box in new[] { _names, _subfolders })
        {
            box.Checked += (_, _) => Sync();
            box.Unchecked += (_, _) => Sync();
        }
        PrimaryButton.Content = L.T("Create Contact Sheet");
        PrimaryButton.Click += (_, _) => Apply();
        Sync();
    }

    private ContactSheetOptions Options(string title) => new()
    {
        Columns = _columns.Value,
        Paper = _paper.Value,
        Names = On(_names),
        Title = title,
        RightToLeft = L.IsRightToLeft,
        PageLabel = (page, pages) => L.F("Page {0} of {1}", page, pages),
    };

    private IReadOnlyList<string> Pictures(string root) => FilesOf(root, On(_subfolders)).Where(IsPicture).Select(f => f.Path).ToList();

    private void Sync()
    {
        var (columns, rows, _, _, _) = ContactSheet.Layout(Options(""));
        var counts = Contents.Folders.Select(r => Pictures(r).Count).ToList();
        int pictures = counts.Sum(), pages = counts.Sum(n => (n + columns * rows - 1) / (columns * rows));
        string[] parts =
        [
            L.P(pictures, "{0} picture", "{0} pictures"),
            L.P(pages, "{0} page", "{0} pages"),
            L.P(columns * rows, "{0} picture a page", "{0} pictures a page"),
        ];
        _summary.Text = pictures == 0 ? L.T("There are no pictures here.") : string.Join(" · ", parts);
        PrimaryButton.IsEnabled = pictures > 0;
        FooterNote = Contents.Folders.Count == 1 ? Name(Beside(Contents.Folders[0], $"{FolderContents.NameOf(Contents.Folders[0])} {Tool.OutputSuffix}", "pdf")) : FolderLabel;
    }

    private void Apply()
    {
        var lists = Contents.Folders.Select(root => (Root: root, Files: Pictures(root))).Where(l => l.Files.Count > 0).ToList();
        var options = lists.ToDictionary(l => l.Root, l => Options(FolderContents.NameOf(l.Root)));
        Close();
        var work = lists.Select(l => new WorkItem(l.Root, FolderContents.NameOf(l.Root), async (p, ct) =>
        {
            var output = Beside(l.Root, $"{FolderContents.NameOf(l.Root)} {Tool.OutputSuffix}", "pdf");
            await ContactSheet.CreateAsync(l.Files, output, options[l.Root], p, ct);
            return (IReadOnlyList<string>)[output];
        })).ToList();
        _ = Jobs.RunAsync("Creating contact sheet", "Contact sheet created", work, At);
    }
}

/// <summary>A spreadsheet of everything in a folder, and of what takes its space.</summary>
public sealed class FolderReportWindow : FolderToolWindow
{
    private readonly Segmented<bool> _format = Segments([(false, "Excel"), (true, "CSV")], false);
    private readonly CheckBox _details;
    private readonly CheckBox _subfolders = Check("Include subfolders", true);
    private readonly TextBlock _summary;

    public FolderReportWindow(ToolInfo tool, FolderContents contents, JobRunner jobs, ScreenPoint at) : base(tool, contents, jobs, at)
    {
        _details = Check("Picture sizes, durations and page counts (reads every file, so it takes longer)", contents.Files.Count <= 1000);
        _summary = Text("", "Petal.Caption");
        _summary.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(_summary);
        Body.Children.Add(Row("Save as", _format, 90, 12));
        Body.Children.Add(_details);
        Body.Children.Add(_subfolders);
        _format.Changed += _ => Sync();
        _subfolders.Checked += (_, _) => Sync();
        _subfolders.Unchecked += (_, _) => Sync();
        PrimaryButton.Content = L.T("Create Report");
        PrimaryButton.Click += (_, _) => Apply();
        Sync();
    }

    private string Extension => _format.Value ? "csv" : "xlsx";

    private void Sync()
    {
        var files = AllFiles(On(_subfolders));
        var parts = new List<string> { L.P(files.Count, "{0} file", "{0} files"), Util.Sizes.Format(files.Sum(f => f.Length)) };
        if (!_format.Value)
            parts.Add(L.T("A sheet of every file, then the space taken by kind, the largest folders and the largest files."));
        _summary.Text = string.Join(" · ", parts);
        PrimaryButton.IsEnabled = files.Count > 0;
        FooterNote = Contents.Folders.Count == 1 ? Name(Beside(Contents.Folders[0], $"{FolderContents.NameOf(Contents.Folders[0])} {Tool.OutputSuffix}", Extension)) : FolderLabel;
    }

    private void Apply()
    {
        bool subfolders = On(_subfolders);
        var options = new FolderReportOptions { Csv = _format.Value, Details = On(_details), RightToLeft = L.IsRightToLeft };
        var text = new FolderReportText(
            L.T("Files"), L.T("By kind"), L.T("Largest folders"), L.T("Largest files"),
            L.T("Name"), L.T("Folder"), L.T("Type"), L.T("Size"), L.T("Modified"), L.T("Created"),
            L.T("Width"), L.T("Height"), L.T("Duration"), L.T("Pages"), L.T("Files"));
        var extension = Extension;
        var lists = Contents.Folders.Select(root => (Root: root, Files: FilesOf(root, subfolders))).Where(l => l.Files.Count > 0).ToList();
        Close();
        var work = lists.Select(l => new WorkItem(l.Root, FolderContents.NameOf(l.Root), async (p, ct) =>
        {
            var output = Beside(l.Root, $"{FolderContents.NameOf(l.Root)} {Tool.OutputSuffix}", extension);
            await FolderReport.CreateAsync(l.Root, l.Files, output, options, text, p, ct);
            return (IReadOnlyList<string>)[output];
        })).ToList();
        _ = Jobs.RunAsync("Creating report", "Report created", work, At);
    }
}

/// <summary>Copies every file of a folder's tree (or only one kind) into one new folder beside it.</summary>
public sealed class GatherFilesWindow : FolderToolWindow
{
    private static readonly (string Key, FormatFamily Kind, string Label)[] Kinds =
        [("pictures", FormatFamily.Image, "Pictures"), ("videos", FormatFamily.Video, "Videos"), ("music", FormatFamily.Audio, "Music"), ("pdfs", FormatFamily.Pdf, "PDFs")];

    private readonly ComboBox _kind;
    private readonly TextBlock _summary;

    public GatherFilesWindow(ToolInfo tool, FolderContents contents, JobRunner jobs, ScreenPoint at) : base(tool, contents, jobs, at)
    {
        var kinds = new List<(string Value, string Label)> { ("all", "All files") };
        foreach (var (key, kind, label) in Kinds)
            if (contents.Files.Any(f => f.Root is not null && f.Kind == kind))
                kinds.Add((key, label));
        _kind = Choice(kinds, "all");
        _summary = Text("", "Petal.Caption");
        _summary.TextWrapping = TextWrapping.Wrap;
        Body.Children.Add(Row("Files", _kind, 90, 0));
        Body.Children.Add(_summary.WithMarginT(12));
        _kind.SelectionChanged += (_, _) => Sync();
        PrimaryButton.Content = L.T("Gather Files");
        PrimaryButton.Click += (_, _) => Apply();
        Sync();
    }

    private IReadOnlyList<string> Chosen(string root)
    {
        var only = Kinds.FirstOrDefault(k => k.Key == ValueOf<string>(_kind));
        return FilesOf(root, true).Where(f => only.Key is null || f.Kind == only.Kind).Select(f => f.Path).ToList();
    }

    private void Sync()
    {
        int count = Contents.Folders.Sum(r => Chosen(r).Count);
        _summary.Text = L.P(count, "{0} file is copied into one new folder. Files with the same name are numbered; the originals stay where they are.",
            "{0} files are copied into one new folder. Files with the same name are numbered; the originals stay where they are.");
        PrimaryButton.IsEnabled = count > 0;
        FooterNote = Contents.Folders.Count == 1 ? Name(Beside(Contents.Folders[0], $"{FolderContents.NameOf(Contents.Folders[0])} ({Tool.OutputSuffix})", null)) : FolderLabel;
    }

    private void Apply()
    {
        var lists = Contents.Folders.Select(root => (Root: root, Files: Chosen(root))).Where(l => l.Files.Count > 0).ToList();
        Close();
        var work = lists.Select(l => new WorkItem(l.Root, FolderContents.NameOf(l.Root), async (p, ct) =>
        {
            var folder = Beside(l.Root, $"{FolderContents.NameOf(l.Root)} ({Tool.OutputSuffix})", null);
            await Gatherer.CopyAsync(l.Files, folder, p, ct);
            return (IReadOnlyList<string>)[folder];
        })).ToList();
        _ = Jobs.RunAsync("Gathering files", "Files gathered", work, At);
    }
}
