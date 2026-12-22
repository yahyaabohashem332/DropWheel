using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Petal.Core.Formats;
using Petal.Core.Jobs;
using Petal.Core.Models;
using Petal.Recipes.Study;
using Petal.Recipes.Translation;

namespace Petal.Recipes;

/// <summary>What a file is, as a rule names it.</summary>
public enum FileKind
{
    Picture,
    Screenshot,
    Video,
    Audio,
    Pdf,
    Invoice,
    Document,
    Spreadsheet,
    Slides,
    Text,
    Ebook,
    Archive,
    Installer,
    Font,
    Design,
    Other,
}

/// <summary>
/// One rule: the files that answer to all of its conditions go into <see cref="Folder"/>. A condition left empty doesn't
/// count, so a rule with none takes every file no earlier rule took.
/// </summary>
/// <param name="Folder">A folder inside the one being sorted; {year}, {month} and {kind} are filled in for each file.</param>
public sealed record SortRule(string Folder, IReadOnlyList<FileKind> Kinds, IReadOnlyList<string> Extensions, IReadOnlyList<string> NameWords,
    IReadOnlyList<string> TextWords, DateTime? Before, DateTime? After, double? LargerMb, double? SmallerMb)
{
    public bool Takes(SortedFile file)
    {
        if (Kinds.Count > 0 && !Kinds.Any(file.Kinds.Contains))
            return false;
        if (Extensions.Count > 0 && !Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
            return false;
        if (NameWords.Count > 0 && !NameWords.Any(w => file.FoldedName.Contains(OrganizeByWords.FoldWord(w), StringComparison.Ordinal)))
            return false;
        if (TextWords.Count > 0 && (file.FoldedText is not { } text || !TextWords.Any(w => text.Contains(OrganizeByWords.FoldWord(w), StringComparison.Ordinal))))
            return false;
        if (Before is { } before && file.When >= before)
            return false;
        if (After is { } after && file.When < after)
            return false;
        if (LargerMb is { } larger && file.Size <= larger * 1024 * 1024)
            return false;
        return SmallerMb is not { } smaller || file.Size < smaller * 1024 * 1024;
    }

    /// <summary>The folder a file goes to, inside <paramref name="root"/>.</summary>
    public string FolderFor(string root, SortedFile file)
    {
        var name = Folder.Replace("{year}", file.When.ToString("yyyy", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{month}", file.When.ToString("yyyy-MM", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{kind}", OrganizeByWords.KindFolder(file.Kinds[0]), StringComparison.OrdinalIgnoreCase);
        return Path.Combine([root, .. name.Split('/')]);
    }
}

/// <summary>A file of the folder, with what the rules ask about it.</summary>
/// <param name="Kinds">The most particular first (a screenshot is a picture too).</param>
/// <param name="When">When a photo was taken, else when the file last changed.</param>
/// <param name="FoldedText">Its words, folded, when a rule asks about them and they could be read.</param>
public sealed record SortedFile(string Path, string Extension, IReadOnlyList<FileKind> Kinds, long Size, DateTime When, string FoldedName, string? FoldedText);

/// <summary>A file and where it goes; <see cref="Rule"/> is the rule's place in the plan.</summary>
public sealed record SortMove(string From, string To, int Rule);

/// <summary>Where every file goes; files no rule takes stay.</summary>
public sealed record SortPlan(IReadOnlyList<SortRule> Rules, IReadOnlyList<SortMove> Moves, int Staying);

/// <summary>The model's reply couldn't be made into rules.</summary>
public sealed class SortRulesException(string message) : InvalidOperationException(message);

/// <summary>
/// Sorts a folder as the user describes it in their own words ("invoices in a folder, photos by year, the rest stays").
/// The model is shown what the folder holds and writes rules, never moves: DropWheel checks every rule (nothing leaves the
/// folder, nothing is deleted or written over) and works out where each file goes, for the user to see before anything moves.
/// </summary>
public static partial class OrganizeByWords
{
    /// <summary>The most rules kept from a reply, and the deepest a folder they name may be.</summary>
    internal const int MostRules = 30, Deepest = 4;

    /// <summary>For tests: writes the rules instead of a model (what it is told, what it is shown).</summary>
    internal static Func<string, string, string>? TestWriter { get; set; }

    /// <summary>What it needs on this PC, as Study Notes does: the program and a model that writes well, or a key.</summary>
    public static IReadOnlyList<ModelInfo> Models => StudyMaker.Models;

    public static bool Ready => TestWriter is not null || StudyMaker.Ready;

    private static readonly Dictionary<string, FileKind> KindNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["picture"] = FileKind.Picture, ["pictures"] = FileKind.Picture, ["photo"] = FileKind.Picture, ["photos"] = FileKind.Picture, ["image"] = FileKind.Picture, ["images"] = FileKind.Picture,
        ["screenshot"] = FileKind.Screenshot, ["screenshots"] = FileKind.Screenshot,
        ["video"] = FileKind.Video, ["videos"] = FileKind.Video,
        ["audio"] = FileKind.Audio, ["music"] = FileKind.Audio, ["sound"] = FileKind.Audio,
        ["pdf"] = FileKind.Pdf, ["pdfs"] = FileKind.Pdf,
        ["invoice"] = FileKind.Invoice, ["invoices"] = FileKind.Invoice, ["receipt"] = FileKind.Invoice, ["receipts"] = FileKind.Invoice,
        ["document"] = FileKind.Document, ["documents"] = FileKind.Document,
        ["spreadsheet"] = FileKind.Spreadsheet, ["spreadsheets"] = FileKind.Spreadsheet,
        ["slides"] = FileKind.Slides, ["presentation"] = FileKind.Slides, ["presentations"] = FileKind.Slides,
        ["text"] = FileKind.Text, ["ebook"] = FileKind.Ebook, ["ebooks"] = FileKind.Ebook, ["book"] = FileKind.Ebook,
        ["archive"] = FileKind.Archive, ["archives"] = FileKind.Archive,
        ["installer"] = FileKind.Installer, ["installers"] = FileKind.Installer, ["program"] = FileKind.Installer,
        ["font"] = FileKind.Font, ["fonts"] = FileKind.Font,
        ["design"] = FileKind.Design, ["other"] = FileKind.Other,
    };

    /// <summary>The English folder name {kind} becomes.</summary>
    public static string KindFolder(FileKind kind) => kind switch
    {
        FileKind.Picture => "Pictures",
        FileKind.Screenshot => "Screenshots",
        FileKind.Video => "Videos",
        FileKind.Audio => "Music",
        FileKind.Pdf => "PDFs",
        FileKind.Invoice => "Invoices",
        FileKind.Document => "Documents",
        FileKind.Spreadsheet => "Spreadsheets",
        FileKind.Slides => "Presentations",
        FileKind.Text => "Text",
        FileKind.Ebook => "Books",
        FileKind.Archive => "Archives",
        FileKind.Installer => "Installers",
        FileKind.Font => "Fonts",
        FileKind.Design => "Designs",
        _ => "Other",
    };

    /// <summary>What a file is from its name alone: screenshots and invoices are told later, from what they hold.</summary>
    public static FileKind PlainKind(string path)
    {
        var extension = Path.GetExtension(path);
        if (Organizer.InstallerExtensions.Contains(extension))
            return FileKind.Installer;
        if (Organizer.ArchiveExtensions.Contains(extension))
            return FileKind.Archive;
        return Formats.FromPath(path)?.Family switch
        {
            FormatFamily.Image or FormatFamily.Vector => FileKind.Picture,
            FormatFamily.Video => FileKind.Video,
            FormatFamily.Audio => FileKind.Audio,
            FormatFamily.Pdf => FileKind.Pdf,
            FormatFamily.Document => FileKind.Document,
            FormatFamily.Spreadsheet => FileKind.Spreadsheet,
            FormatFamily.Slides => FileKind.Slides,
            FormatFamily.Text or FormatFamily.Subtitle or FormatFamily.Data => FileKind.Text,
            FormatFamily.Ebook => FileKind.Ebook,
            FormatFamily.Archive => FileKind.Archive,
            FormatFamily.Font => FileKind.Font,
            FormatFamily.Project or FormatFamily.Palette or FormatFamily.Model or FormatFamily.Drawing => FileKind.Design,
            _ => FileKind.Other,
        };
    }

    internal static string FoldWord(string word) => AskPetal.Fold(word).Trim();

    // ---- What the model is shown ----

    /// <summary>
    /// What the folder holds, in few words: how many files of each kind and type, the years they span, and some of
    /// their names, spread over the folder. The model writes rules from this; it never sees every name of a big folder.
    /// </summary>
    public static string Describe(string root, IReadOnlyList<string> files)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Folder: {Path.GetFileName(Path.TrimEndingDirectorySeparator(root))}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Files: {files.Count}");
        foreach (var kind in files.GroupBy(PlainKind).OrderByDescending(g => g.Count()))
        {
            var types = kind.GroupBy(f => Path.GetExtension(f).ToLowerInvariant()).OrderByDescending(g => g.Count()).Take(8)
                .Select(g => $"{(g.Key.Length == 0 ? "no extension" : g.Key)} {g.Count()}");
            text.AppendLine(CultureInfo.InvariantCulture, $"- {kind.Key.ToString().ToLowerInvariant()}: {kind.Count()} ({string.Join(", ", types)})");
        }
        var years = files.Select(f => File.GetLastWriteTime(f).Year).ToList();
        if (years.Count > 0)
            text.AppendLine(CultureInfo.InvariantCulture, $"Last changed between {years.Min()} and {years.Max()}");
        // Some names, from all over the folder, so words like "invoice" or a client's name can be seen.
        const int Names = 80;
        int step = Math.Max(1, files.Count / Names);
        text.AppendLine("Some of the file names:");
        foreach (var file in files.Where((_, i) => i % step == 0).Take(Names))
            text.AppendLine(Path.GetRelativePath(root, file).Replace('\\', '/'));
        return text.ToString();
    }

    internal static string Instruction(string request) =>
        "You sort the files of one folder by writing rules, as JSON. The user said how they want it sorted: «" + request.Trim() + "». "
        + "You are shown what the folder holds. Reply with JSON only, in this form: "
        + "{\"rules\":[{\"folder\":\"Invoices\",\"kinds\":[\"invoice\"]},{\"folder\":\"Photos/{year}\",\"kinds\":[\"picture\"]}]}. "
        + "A rule's files go into its folder, inside the folder being sorted; a file goes by the first rule it answers to (so put particular rules, like screenshots, before general ones, like pictures), and a file no rule takes stays where it is. "
        + "Every condition a rule has must hold; leave out the ones it doesn't need. Conditions: "
        + "\"kinds\" (any of: picture, screenshot, video, audio, pdf, invoice, document, spreadsheet, slides, text, ebook, archive, installer, font, design, other), "
        + "\"extensions\" (like \".docx\"), \"name\" (words, any of which is in the file's name), \"text\" (words, any of which is in a document's text), "
        + "\"before\" and \"after\" (dates like \"2024-01-01\": when a photo was taken, else when the file last changed), "
        + "\"larger_mb\" and \"smaller_mb\" (sizes in MB). "
        + "A folder may hold {year}, {month} (like 2024-07) or {kind}, and \"/\" for a folder inside a folder. "
        + "Name folders in the language the user wrote in. Never name a folder outside the one being sorted, and never delete anything. "
        + "Only write rules the user asked for: what they said to leave as it is gets no rule.";

    // ---- The model's reply ----

    /// <summary>
    /// The rules in a reply, checked: the JSON may be wrapped in words or a code block; a folder that would leave the one
    /// being sorted, or can't be a folder name, is refused with its rule; a rule whose every condition was unknown is
    /// dropped (or it would take every file). No rule at all is an error.
    /// </summary>
    public static IReadOnlyList<SortRule> ReadRules(string reply)
    {
        int start = reply.IndexOf('{'), end = reply.LastIndexOf('}');
        // A list of rules alone.
        int opened = reply.IndexOf('[');
        if (opened >= 0 && (start < 0 || opened < start))
            (start, end) = (opened, reply.LastIndexOf(']'));
        if (start < 0 || end <= start)
            throw new SortRulesException("The AI model didn't write any rules. Try saying it another way.");
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(reply[start..(end + 1)], new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException)
        {
            throw new SortRulesException("The AI model didn't write any rules. Try saying it another way.");
        }
        using (json)
        {
            var list = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement
                : json.RootElement.TryGetProperty("rules", out var r) && r.ValueKind == JsonValueKind.Array ? r : default;
            if (list.ValueKind != JsonValueKind.Array)
                throw new SortRulesException("The AI model didn't write any rules. Try saying it another way.");
            var rules = new List<SortRule>();
            foreach (var item in list.EnumerateArray())
            {
                if (rules.Count == MostRules)
                    break;
                if (item.ValueKind == JsonValueKind.Object && Rule(item) is { } rule)
                    rules.Add(rule);
            }
            return rules.Count > 0 ? rules : throw new SortRulesException("The AI model didn't write any rules. Try saying it another way.");
        }
    }

    private static SortRule? Rule(JsonElement item)
    {
        if (Folder(Text(item, "folder")) is not { } folder)
            return null;
        int asked = 0;
        var kinds = new List<FileKind>();
        foreach (var name in Words(item, "kinds", ref asked).Concat(Words(item, "kind", ref asked)))
            if (KindNames.TryGetValue(name.Trim(), out var kind) && !kinds.Contains(kind))
                kinds.Add(kind);
        var extensions = Words(item, "extensions", ref asked).Select(e => "." + e.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 1 && e.Length <= 12 && !e[1..].Any(c => c is '.' or '/' or '\\')).Distinct().ToList();
        var names = Words(item, "name", ref asked).Where(w => FoldWord(w).Length > 0).ToList();
        var texts = Words(item, "text", ref asked).Where(w => FoldWord(w).Length > 0).ToList();
        var before = Date(item, "before", ref asked);
        var after = Date(item, "after", ref asked);
        var larger = Number(item, "larger_mb", ref asked);
        var smaller = Number(item, "smaller_mb", ref asked);
        bool kept = kinds.Count + extensions.Count + names.Count + texts.Count > 0 || before is not null || after is not null || larger is not null || smaller is not null;
        // Conditions were written and none could be read: without them the rule would take everything.
        if (asked > 0 && !kept)
            return null;
        return new SortRule(folder, kinds, extensions, names, texts, before, after, larger, smaller);
    }

    /// <summary>A folder inside the one being sorted, or null: no drive, no "..", nothing Windows refuses in a name.</summary>
    internal static string? Folder(string? asked)
    {
        if (string.IsNullOrWhiteSpace(asked) || asked.Contains(':') || asked.StartsWith('/') || asked.StartsWith('\\') || asked.StartsWith('~'))
            return null;
        var parts = asked.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().TrimEnd('.')).ToList();
        if (parts.Count == 0 || parts.Count > Deepest)
            return null;
        foreach (var part in parts)
        {
            var bare = Regex.Replace(part, @"\{(year|month|kind)\}", "x", RegexOptions.IgnoreCase);
            if (bare.Length == 0 || part.Length > 80 || part is "." or ".." || bare.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || bare.Contains('{') || bare.Contains('}')
                || Reserved().IsMatch(bare))
                return null;
        }
        return string.Join('/', parts);
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string> Words(JsonElement item, string name, ref int asked)
    {
        if (!item.TryGetProperty(name, out var value))
            return [];
        var words = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList(),
            _ => new List<string>(),
        };
        words = words.Where(w => !string.IsNullOrWhiteSpace(w)).Take(40).ToList();
        if (words.Count > 0)
            asked++;
        return words;
    }

    private static DateTime? Date(JsonElement item, string name, ref int asked)
    {
        if (Text(item, name) is not { } text)
            return null;
        asked++;
        return DateTime.TryParseExact(text.Trim(), ["yyyy-MM-dd", "yyyy-MM", "yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    private static double? Number(JsonElement item, string name, ref int asked)
    {
        if (!item.TryGetProperty(name, out var value))
            return null;
        asked++;
        double? number = value.ValueKind == JsonValueKind.Number ? value.GetDouble()
            : value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
        return number is > 0 and < 10_000_000 ? number : null;
    }

    // ---- Asking ----

    /// <summary>Asks the model for rules for <paramref name="request"/>, once more if its first reply held none.</summary>
    public static async Task<IReadOnlyList<SortRule>> RulesAsync(string root, IReadOnlyList<string> files, string request, CancellationToken cancellationToken = default)
    {
        var shown = Describe(root, files);
        var instruction = Instruction(request);
        for (int attempt = 0; ; attempt++)
        {
            var reply = await WriteAsync(attempt == 0 ? instruction : instruction + " Reply with the JSON and nothing else.", shown, cancellationToken).ConfigureAwait(false);
            try
            {
                return ReadRules(reply);
            }
            catch (SortRulesException) when (attempt == 0)
            {
            }
        }
    }

    private static async Task<string> WriteAsync(string instruction, string text, CancellationToken cancellationToken)
    {
        if (TestWriter is { } writer)
            return writer(instruction, text);
        if (Cloud.CloudAi.CanWrite)
            return await AskPetal.WriteAsync(instruction, text, 1500, cancellationToken, 0).ConfigureAwait(false);
        var clean = text.Replace("<|", "< |").Replace("|>", "| >").Trim();
        var prompt = $"<|turn>system\n{instruction}<turn|>\n<|turn>user\n{clean}<turn|>\n<|turn>model\n";
        return GemmaTranslation.Reply(await GemmaServer.CompleteAsync(Models[1], prompt, 1200, 0, 1.0, cancellationToken).ConfigureAwait(false));
    }

    // ---- The plan ----

    /// <summary>Reads what the rules ask about each file: screenshots and invoices from what they hold, text only when a rule asks.</summary>
    public static async Task<IReadOnlyList<SortedFile>> LookAsync(IReadOnlyList<string> files, IReadOnlyList<SortRule> rules,
        ConverterRegistry converters, ConversionSettings settings, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        bool screenshots = rules.Any(r => r.Kinds.Contains(FileKind.Screenshot)), invoices = rules.Any(r => r.Kinds.Contains(FileKind.Invoice));
        bool text = rules.Any(r => r.TextWords.Count > 0);
        bool dates = rules.Any(r => r.Before is not null || r.After is not null || r.Folder.Contains('{'));
        var options = new OrganizeOptions { ByKind = false, Screenshots = screenshots, Invoices = invoices };
        var looked = new List<SortedFile>(files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = files[i];
            var plain = PlainKind(path);
            var kinds = new List<FileKind>();
            if ((screenshots || invoices) && plain is FileKind.Picture or FileKind.Pdf
                && await Organizer.CategoryAsync(path, options, converters, settings, cancellationToken).ConfigureAwait(false) is { } category)
                kinds.Add(category == FileCategory.Screenshots ? FileKind.Screenshot : FileKind.Invoice);
            // An invoice kept as a document or a spreadsheet is known by its name.
            else if (invoices && plain is FileKind.Document or FileKind.Spreadsheet && Organizer.HasInvoiceName(path))
                kinds.Add(FileKind.Invoice);
            kinds.Add(plain);
            var info = new FileInfo(path);
            var when = info.LastWriteTime;
            if (dates && plain == FileKind.Picture && await Organizer.DateNameAsync(path, cancellationToken).ConfigureAwait(false) is { } taken
                && DateTime.TryParseExact(taken, "yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                when = date;
            string? words = text ? await ReadWordsAsync(path, converters, settings, cancellationToken).ConfigureAwait(false) : null;
            looked.Add(new SortedFile(path, Path.GetExtension(path), kinds, info.Length, when, AskPetal.Fold(Path.GetFileNameWithoutExtension(path)), words));
            progress?.Report((i + 1.0) / files.Count);
        }
        return looked;
    }

    private static async Task<string?> ReadWordsAsync(string path, ConverterRegistry converters, ConversionSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            if (Formats.FromPath(path) is not { } format || !DocumentText.CanRead(format, converters) || new FileInfo(path).Length > 20_000_000)
                return null;
            var words = await DocumentText.ReadAsync(path, converters, settings, null, cancellationToken).ConfigureAwait(false);
            return AskPetal.Fold(words.Length > 20_000 ? words[..20_000] : words);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where each file goes: by the first rule that takes it and is on, into a free name (a number added, as everywhere in
    /// DropWheel) that no other file of the plan takes. A file already where its rule puts it stays.
    /// </summary>
    public static SortPlan Plan(string root, IReadOnlyList<SortedFile> files, IReadOnlyList<SortRule> rules, IReadOnlySet<int>? off = null)
    {
        var moves = new List<SortMove>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fullRoot = Path.GetFullPath(root);
        int staying = 0;
        foreach (var file in files)
        {
            int index = Choose(file, rules, off);
            if (index < 0)
            {
                staying++;
                continue;
            }
            var folder = Path.GetFullPath(rules[index].FolderFor(root, file));
            // Checked again where it counts: nothing goes outside the folder.
            if (!folder.StartsWith(Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(folder, fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                staying++;
                continue;
            }
            if (string.Equals(folder, Path.GetDirectoryName(Path.GetFullPath(file.Path)), StringComparison.OrdinalIgnoreCase))
            {
                staying++;
                continue;
            }
            // A name no file has now, nor any file this plan has put there already; a file that is leaving frees nothing,
            // as it may stay after all (open in another program).
            var stem = Path.GetFileNameWithoutExtension(file.Path);
            var target = OutputNaming.Unique(folder, stem, OutputNaming.ExtensionOf(file.Path), p => File.Exists(p) || Directory.Exists(p) || taken.Contains(p));
            taken.Add(target);
            moves.Add(new SortMove(file.Path, target, index));
        }
        return new SortPlan(rules, moves, staying);
    }

    /// <summary>
    /// The rule a file goes by: the first that takes it, unless a later one asks for a more particular kind of file that
    /// this one is (screenshots after pictures, invoices after PDFs): the user who asked for both meant that one. -1 for none.
    /// </summary>
    internal static int Choose(SortedFile file, IReadOnlyList<SortRule> rules, IReadOnlySet<int>? off = null)
    {
        int Level(SortRule rule) => rule.Kinds.Count == 0 ? int.MaxValue : file.Kinds.Select((k, i) => rule.Kinds.Contains(k) ? i : int.MaxValue).Min();
        int chosen = -1;
        for (int i = 0; i < rules.Count; i++)
        {
            if (off?.Contains(i) == true || !rules[i].Takes(file))
                continue;
            if (chosen < 0)
                chosen = i;
            else if (rules[chosen].Kinds.Count > 0 && Level(rules[i]) < Level(rules[chosen]))
                chosen = i;
        }
        return chosen;
    }

    /// <summary>
    /// Moves the files of the plan. A file another program has open, or that went away meanwhile, stays and is named in
    /// <paramref name="left"/>; everything that moved is returned, for History to put back, and the folders it had to make
    /// are added to <paramref name="made"/>, for History to take away again once they are empty.
    /// </summary>
    public static IReadOnlyList<SortMove> Apply(IReadOnlyList<SortMove> moves, List<string> left, List<string> made, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var moved = new List<SortMove>();
        for (int i = 0; i < moves.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            var move = moves[i];
            try
            {
                if (File.Exists(move.To) || !File.Exists(move.From))
                    throw new IOException("Not free.");
                var folder = Path.GetDirectoryName(move.To)!;
                var missing = new List<string>();
                for (var f = folder; f is not null && !Directory.Exists(f); f = Path.GetDirectoryName(f))
                    missing.Add(f);
                Directory.CreateDirectory(folder);
                made.AddRange(missing);
                File.Move(move.From, move.To);
                moved.Add(move);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left.Add(move.From);
            }
            progress?.Report((i + 1.0) / moves.Count);
        }
        return moved;
    }
}
