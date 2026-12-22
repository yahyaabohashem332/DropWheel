using System.Globalization;
using System.IO;
using Petal.Core.Formats;
using Petal.Core.Text;
using Petal.Engines.Documents;
using Petal.Engines.Documents.Office;
using Petal.Engines.Documents.Pdf;
using Petal.Engines.Imaging;
using Petal.Engines.Media;

namespace Petal.Recipes;

/// <summary>What a file tells about the people who made it, or holds that shouldn't go further.</summary>
public enum SharingKind
{
    /// <summary>Where a photo or video was taken.</summary>
    Location,
    /// <summary>The camera, phone or lens.</summary>
    Device,
    /// <summary>Who wrote, saved or owns it, and their company.</summary>
    Person,
    /// <summary>When it was taken or written.</summary>
    Date,
    /// <summary>The programs that made it.</summary>
    Software,
    /// <summary>Other hidden details: titles, keywords, tags, custom properties, a template's path.</summary>
    Other,
    /// <summary>Comments in an Office file, with the names of who wrote them.</summary>
    Comments,
    /// <summary>Word's tracked changes: what was deleted is still in the file.</summary>
    Changes,
    /// <summary>Word text formatted as hidden.</summary>
    Hidden,
    /// <summary>E-mail addresses, phone and card numbers, IBANs, IP addresses and passwords in the words.</summary>
    Private,
}

/// <param name="Value">What it says (a name, a camera, a place), or for <see cref="SharingKind.Private"/> one of them, partly hidden.</param>
/// <param name="Count">How many: comments, changes, pieces of hidden text, private details of one kind.</param>
public sealed record SharingFinding(SharingKind Kind, string Value, int Count = 1, PrivateKind? Private = null)
{
    /// <summary>Hidden details, which "Remove hidden details" takes out.</summary>
    public bool IsDetail => Kind is SharingKind.Location or SharingKind.Device or SharingKind.Person or SharingKind.Date or SharingKind.Software or SharingKind.Other;

    /// <summary>Taken out with an Office file's comments, changes and hidden text.</summary>
    public bool IsContent => Kind is SharingKind.Comments or SharingKind.Changes or SharingKind.Hidden;
}

/// <summary>A file looked through.</summary>
/// <param name="Cleanable">DropWheel can write a clean copy of it.</param>
/// <param name="Coverable">Private details in its words can be covered (PDFs and pictures).</param>
/// <param name="Problem">Why it couldn't be looked through, in English for the interface to translate.</param>
public sealed record SharingReport(string Path, IReadOnlyList<SharingFinding> Findings, bool Cleanable, bool Coverable, string? Problem = null)
{
    public bool Clear => Findings.Count == 0 && Problem is null;
}

/// <param name="Details">Take out the hidden details: place, device, people, dates, programs, other properties.</param>
/// <param name="Content">Office files: remove comments, accept tracked changes, take out hidden text.</param>
/// <param name="Cover">PDFs and pictures: cover the private details in their words (in a PDF, the words themselves are taken out).</param>
public sealed record SharingOptions(bool Details = true, bool Content = true, bool Cover = false);

/// <param name="Left">What is still in the clean copy of what was asked to go, from looking through it again.</param>
/// <param name="Covered">Private details covered.</param>
public sealed record SharingCleaned(string Output, IReadOnlyList<SharingFinding> Left, int Covered);

/// <summary>
/// Check Before Sending: looks through files for what they tell about their makers or hold that shouldn't be passed on, makes
/// clean copies with what the user chose taken out, and looks through each copy again to be sure. The originals aren't touched.
/// </summary>
public static class SharingCheck
{
    /// <summary>Technical tags every media file has, which tell nothing about anyone.</summary>
    private static readonly HashSet<string> Technical = new(StringComparer.OrdinalIgnoreCase)
    {
        "major_brand", "minor_version", "compatible_brands", "handler_name", "vendor_id", "language", "encoder", "duration",
        "timecode", "rotate", "creation_time_is_utc", "_statistics_tags", "_statistics_writing_app", "_statistics_writing_date_utc",
        "number_of_frames", "number_of_bytes", "bps", "duration-eng", "number_of_frames-eng", "number_of_bytes-eng", "bps-eng",
    };

    private const long TextLimit = 20L * 1024 * 1024;

    public static bool CanCheck(string path) => SharingCleaner.CanClean(path) || IsText(path);

    /// <summary>Plain text, a CSV or Markdown: looked through for private details, but not changed.</summary>
    private static bool IsText(string path) =>
        Formats.FromPath(path) is { } f && (f.Family == FormatFamily.Text || f == Formats.Csv || f == Formats.Md || f == Formats.Json || f == Formats.Html);

    private static bool IsPicture(string path) =>
        Formats.FromPath(path) is { Family: FormatFamily.Image } f && f != Formats.Psd && f != Formats.Psb;

    public static async Task<SharingReport> InspectAsync(string path, bool readPictures = true, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var format = Formats.FromPath(path);
        bool cleanable = SharingCleaner.CanClean(path);
        bool coverable = format?.Family == FormatFamily.Pdf || IsPicture(path);
        var found = new List<SharingFinding>();
        try
        {
            if (OfficeMetadata.CanClean(path))
                await OfficeAsync(path, found, cancellationToken).ConfigureAwait(false);
            else if (format?.Family == FormatFamily.Pdf)
                await PdfAsync(path, found, progress, cancellationToken).ConfigureAwait(false);
            else if (format?.Family is FormatFamily.Image)
                await PictureAsync(path, found, readPictures && IsPicture(path), cancellationToken).ConfigureAwait(false);
            else if (format?.Family is FormatFamily.Audio or FormatFamily.Video)
                await MediaAsync(path, found, cancellationToken).ConfigureAwait(false);
            else if (IsText(path))
                await Task.Run(() => TextFile(path, found), cancellationToken).ConfigureAwait(false);
            else
                return new SharingReport(path, [], false, false, "DropWheel can't look through this kind of file.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PdfOpenException ex) when (ex.NeedsPassword)
        {
            return new SharingReport(path, found, false, false, "This PDF has a password. Open it with Edit PDF first.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new SharingReport(path, found, cleanable, coverable, "DropWheel couldn't read all of this file.");
        }
        progress?.Report(1);
        return new SharingReport(path, Merge(found), cleanable, coverable);
    }

    /// <summary>
    /// Writes a clean copy to <paramref name="output"/> with what <paramref name="options"/> asks taken out, then looks through it
    /// again: what is still there of what was asked to go comes back in <see cref="SharingCleaned.Left"/>.
    /// </summary>
    public static async Task<SharingCleaned> CleanAsync(string input, string output, SharingOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!SharingCleaner.CanClean(input))
            throw new NotSupportedException("DropWheel can't clean this kind of file.");
        var format = Formats.FromPath(input);
        int covered = 0;
        var making = Util.Scaled(progress, 0, 0.8);
        if (OfficeMetadata.CanClean(input))
            await OfficeMetadata.CleanAsync(input, output, options.Details, options.Content, cancellationToken).ConfigureAwait(false);
        else if (format?.Family == FormatFamily.Pdf && options.Cover)
            covered = await CoverPdfAsync(input, output, options.Details, making, cancellationToken).ConfigureAwait(false);
        else if (IsPicture(input) && options.Cover)
            covered = await CoverPictureAsync(input, output, options.Details, making, cancellationToken).ConfigureAwait(false);
        else if (options.Details)
            await SharingCleaner.CleanAsync(input, output, making, cancellationToken).ConfigureAwait(false);
        else
            await Task.Run(() => File.Copy(input, output, overwrite: false), cancellationToken).ConfigureAwait(false);

        // Looked through again, as a stranger would: only what was asked to go counts as left.
        var after = await InspectAsync(output, options.Cover, Util.Scaled(progress, 0.8, 1), cancellationToken).ConfigureAwait(false);
        var left = after.Findings.Where(f => options.Details && f.IsDetail
                                             || options.Content && f.IsContent
                                             || options.Cover && after.Coverable && f.Kind == SharingKind.Private).ToList();
        progress?.Report(1);
        return new SharingCleaned(output, left, covered);
    }

    // ---------- looking through ----------

    private static async Task OfficeAsync(string path, List<SharingFinding> found, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            using var package = System.IO.Packaging.Package.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var core = package.PackageProperties;
            Add(found, SharingKind.Person, core.Creator);
            Add(found, SharingKind.Person, core.LastModifiedBy);
            Add(found, SharingKind.Date, core.Created?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            Add(found, SharingKind.Other, core.Identifier);
            Add(found, SharingKind.Other, core.ContentStatus);
            Add(found, SharingKind.Date, core.LastPrinted?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            foreach (var part in package.GetParts())
            {
                var name = part.Uri.OriginalString;
                if (name.Equals("/docProps/app.xml", StringComparison.OrdinalIgnoreCase))
                {
                    var app = Xml(part);
                    Add(found, SharingKind.Person, Value(app, "Company"));
                    Add(found, SharingKind.Person, Value(app, "Manager"));
                    Add(found, SharingKind.Other, Value(app, "HyperlinkBase"));
                    var template = Value(app, "Template");
                    if (template is { Length: > 0 } && !template.Equals("Normal.dotm", StringComparison.OrdinalIgnoreCase) && !template.Equals("Normal", StringComparison.OrdinalIgnoreCase))
                        Add(found, SharingKind.Other, template);
                }
                else if (name.Equals("/docProps/custom.xml", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var property in Xml(part).Descendants().Where(e => e.Name.LocalName == "property"))
                        Add(found, SharingKind.Other, property.Attribute("name")?.Value + ": " + property.Value);
                }
                else if (name.EndsWith("/settings.xml", StringComparison.OrdinalIgnoreCase) && name.StartsWith("/word/", StringComparison.OrdinalIgnoreCase))
                {
                    // A template named by where it was on someone's PC.
                    foreach (var rel in part.GetRelationships().Where(r => r.TargetMode == System.IO.Packaging.TargetMode.External && r.RelationshipType.EndsWith("/attachedTemplate", StringComparison.Ordinal)))
                        Add(found, SharingKind.Other, Uri.UnescapeDataString(rel.TargetUri.OriginalString));
                }
            }
        }, ct).ConfigureAwait(false);

        // What cleaning would take out of the content, counted on a copy that is thrown away.
        var scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "petal-check-" + Guid.NewGuid().ToString("N") + System.IO.Path.GetExtension(path));
        try
        {
            var counted = await OfficeMetadata.CleanAsync(path, scratch, details: false, content: true, ct).ConfigureAwait(false);
            if (counted.Comments > 0) found.Add(new SharingFinding(SharingKind.Comments, "", counted.Comments));
            if (counted.Changes > 0) found.Add(new SharingFinding(SharingKind.Changes, "", counted.Changes));
            if (counted.Hidden > 0) found.Add(new SharingFinding(SharingKind.Hidden, "", counted.Hidden));
        }
        finally
        {
            try { File.Delete(scratch); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var lines = await Task.Run(() => OfficeText.Lines(path), ct).ConfigureAwait(false);
        Private(found, lines);
    }

    private static async Task PdfAsync(string path, List<SharingFinding> found, IProgress<double>? progress, CancellationToken ct)
    {
        foreach (var field in await PdfMetadataEditor.ReadAsync(path, ct).ConfigureAwait(false))
        {
            if (field.Value.Length == 0)
                continue;
            var kind = field.Key switch
            {
                "Author" or "dc:creator" or "pdfx:Company" => SharingKind.Person,
                "Creator" or "Producer" or "xmp:CreatorTool" or "pdf:Producer" => SharingKind.Software,
                "CreationDate" or "ModDate" or "xmp:CreateDate" or "xmp:ModifyDate" or "xmp:MetadataDate" => SharingKind.Date,
                _ => SharingKind.Other,
            };
            // XMP repeats the document's own details under other names, and holds identifiers that tell nothing on their own.
            if (field.Group == PdfMetadataGroup.Xmp && kind == SharingKind.Other)
                continue;
            Add(found, kind, kind == SharingKind.Other ? field.Label + ": " + field.Value : field.Value);
        }
        using var session = PdfEditSession.Open(path);
        var marks = await session.FindPrivateAsync(progress, ct).ConfigureAwait(false);
        Private(found, marks.Select(m => m.Text));
    }

    private static async Task PictureAsync(string path, List<SharingFinding> found, bool read, CancellationToken ct)
    {
        var report = await ImageMetadata.ReadAsync(path, ct).ConfigureAwait(false);
        var summary = report.Summary;
        if (summary.Location is { } place)
            Add(found, SharingKind.Location, place.Latitude.ToString("0.0000", CultureInfo.InvariantCulture) + ", " + place.Longitude.ToString("0.0000", CultureInfo.InvariantCulture));
        Add(found, SharingKind.Device, summary.Camera);
        Add(found, SharingKind.Device, summary.Lens);
        Add(found, SharingKind.Person, summary.Author);
        Add(found, SharingKind.Date, summary.DateTaken);
        Add(found, SharingKind.Software, summary.Software);
        if (read)
        {
            var marks = await ImageRedactor.DetectPrivateAsync(path, ct).ConfigureAwait(false);
            foreach (var kind in marks.GroupBy(m => m.Kind))
                found.Add(new SharingFinding(SharingKind.Private, "", kind.Count(), kind.Key));
        }
    }

    private static async Task MediaAsync(string path, List<SharingFinding> found, CancellationToken ct)
    {
        var info = await MediaProbe.ProbeAsync(path, ct).ConfigureAwait(false);
        foreach (var (key, value) in info.Tags.Concat(info.Streams.SelectMany(s => s.Tags)))
        {
            if (value.Length == 0 || Technical.Contains(key))
                continue;
            var k = key.ToLowerInvariant();
            var kind = k.Contains("location") || k.Contains("gps") ? SharingKind.Location
                : k.Contains("make") || k.Contains("model") || k.Contains("manufacturer") || k.Contains("device") ? SharingKind.Device
                : k.Contains("date") || k.Contains("time") ? SharingKind.Date
                : k.Contains("software") || k.Contains("version") || k == "writing_application" ? SharingKind.Software
                : k is "artist" or "author" or "composer" or "album_artist" or "copyright" or "performer" or "publisher" or "encoded_by" || k.Contains("author") ? SharingKind.Person
                : SharingKind.Other;
            Add(found, kind, kind == SharingKind.Other ? key + ": " + value : value);
        }
    }

    private static void TextFile(string path, List<SharingFinding> found)
    {
        if (new FileInfo(path).Length > TextLimit)
            throw new IOException("Too long to look through.");
        Private(found, DocumentEngine.ReadTextFile(path).Split('\n'));
    }

    // ---------- making clean copies ----------

    private static async Task<int> CoverPdfAsync(string input, string output, bool details, IProgress<double>? progress, CancellationToken ct)
    {
        using var session = PdfEditSession.Open(input);
        var marks = await session.FindPrivateAsync(Util.Scaled(progress, 0, 0.5), ct).ConfigureAwait(false);
        if (marks.Count == 0)
        {
            session.Dispose();
            if (details)
                await PdfMetadataEditor.RemoveAllAsync(input, output, ct).ConfigureAwait(false);
            else
                await Task.Run(() => File.Copy(input, output, overwrite: false), ct).ConfigureAwait(false);
            return 0;
        }
        var request = new PdfEditRequest
        {
            Items = marks.Select(m => (PdfPageItem)new PdfRedactItem(m.Page, m.Area)).ToList(),
            // The words also leave the file's other places: bookmarks, comments, form fields.
            Secrets = marks.Select(m => m.Text).Distinct().ToList(),
            RemoveHiddenDetails = details,
        };
        await session.SaveAsync(request, output, Util.Scaled(progress, 0.5, 1), ct).ConfigureAwait(false);
        return marks.Count;
    }

    private static async Task<int> CoverPictureAsync(string input, string output, bool details, IProgress<double>? progress, CancellationToken ct)
    {
        var marks = await ImageRedactor.DetectPrivateAsync(input, ct).ConfigureAwait(false);
        progress?.Report(0.4);
        if (marks.Count == 0)
        {
            if (details)
                await ImageMetadata.RemoveAllAsync(input, output, null, ct).ConfigureAwait(false);
            else
                await Task.Run(() => File.Copy(input, output, overwrite: false), ct).ConfigureAwait(false);
            return 0;
        }
        var regions = marks.Select(m => new RedactionRegion(Grown(m.Bounds))).ToList();
        if (!details)
        {
            await ImageRedactor.RedactAsync(input, output, regions, null, ct).ConfigureAwait(false);
            return marks.Count;
        }
        var scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "petal-cover-" + Guid.NewGuid().ToString("N") + System.IO.Path.GetExtension(input));
        try
        {
            await ImageRedactor.RedactAsync(input, scratch, regions, null, ct).ConfigureAwait(false);
            await ImageMetadata.RemoveAllAsync(scratch, output, null, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(scratch); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return marks.Count;
    }

    /// <summary>A little more than the words' own box, so the tops and tails of letters don't show at its edges.</summary>
    private static PixelRect Grown(PixelRect r)
    {
        int by = Math.Max(2, r.Height / 6);
        return new(r.X - by, r.Y - by, r.Width + 2 * by, r.Height + 2 * by);
    }

    // ---------- findings ----------

    private static void Add(List<SharingFinding> found, SharingKind kind, string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value) || found.Any(f => f.Kind == kind && f.Value == value))
            return;
        found.Add(new SharingFinding(kind, value));
    }

    private static void Private(List<SharingFinding> found, IEnumerable<string> lines)
    {
        var seen = new Dictionary<PrivateKind, (int Count, string Example)>();
        foreach (var line in lines)
            foreach (var match in PrivateInfo.Find(line))
            {
                var text = line.Substring(match.Start, match.Length);
                seen[match.Kind] = seen.TryGetValue(match.Kind, out var had) ? (had.Count + 1, had.Example) : (1, Masked(text, match.Kind));
            }
        foreach (var (kind, (count, example)) in seen.OrderBy(p => p.Key))
            found.Add(new SharingFinding(SharingKind.Private, example, count, kind));
    }

    /// <summary>One detail found, enough of it to know it again and not enough to read it off the screen.</summary>
    public static string Masked(string text, PrivateKind kind)
    {
        text = text.Trim();
        if (kind == PrivateKind.Secret)
            return "••••••";
        if (kind == PrivateKind.Email && text.IndexOf('@') is > 0 and var at)
            return text[..Math.Min(2, at)] + "•••" + text[at..];
        if (text.Length <= 5)
            return new string('•', text.Length);
        return text[..2] + new string('•', Math.Min(6, text.Length - 4)) + text[^2..];
    }

    /// <summary>The same kind and value once; counts of the same kind together.</summary>
    private static List<SharingFinding> Merge(List<SharingFinding> found) =>
        found.GroupBy(f => (f.Kind, f.Private, f.IsContent || f.Kind == SharingKind.Private ? "" : f.Value))
            .Select(g => g.Count() == 1 ? g.First() : g.First() with { Count = g.Sum(f => f.Count) })
            .OrderBy(f => f.Kind)
            .ToList();

    private static System.Xml.Linq.XDocument Xml(System.IO.Packaging.PackagePart part)
    {
        using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        return System.Xml.Linq.XDocument.Load(stream);
    }

    private static string? Value(System.Xml.Linq.XDocument xml, string name) =>
        xml.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    private static class Util
    {
        /// <summary>A part of the whole, passed on at once (a <see cref="Progress{T}"/> here would reach the window late and out of order).</summary>
        public static IProgress<double>? Scaled(IProgress<double>? progress, double from, double to) =>
            progress is null ? null : new Part(f => progress.Report(from + (to - from) * Math.Clamp(f, 0, 1)));

        private sealed class Part(Action<double> report) : IProgress<double>
        {
            public void Report(double value) => report(value);
        }
    }
}
