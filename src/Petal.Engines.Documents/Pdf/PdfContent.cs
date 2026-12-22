using Petal.Engines.Documents.Model;
using Petal.Engines.Documents.Ocr;
using Petal.Engines.Documents.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// A word on a page. Coordinates are points from the top-left corner of the page as displayed;
/// Top/Bottom are normalised from the baseline and font size so lines compare reliably.
/// </summary>
internal sealed record PdfWord(string Text, double Left, double Right, double Top, double Bottom, double FontSize, bool Bold, bool Italic, string? FontName)
{
    public string? Link { get; set; }
    public double CenterY => (Top + Bottom) / 2;
    public double Height => Bottom - Top;
    public bool IsRtl => Bidi.ContainsRtl(Text);
    /// <summary>Fill colour as 0xRRGGBB when known.</summary>
    public int? Color { get; init; }
    /// <summary>Whether a space comes before the word where its line's reading order differs from its order on the page.</summary>
    public bool? SpaceBefore { get; init; }
    /// <summary>The file lays out a slash between numbers in Arabic text as it does a hyphen (Word does).</summary>
    public bool SlashSeparates { get; init; }
}

internal sealed record PdfPicture(double Left, double Top, double Right, double Bottom, ImageData Image);

internal sealed class PdfPageContent
{
    public int Index { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public List<PdfWord> Words { get; } = [];
    public List<PdfPicture> Pictures { get; } = [];

    /// <summary>The text came from OCR because the page had no text layer.</summary>
    public bool Scanned { get; set; }
}

internal sealed class PdfContentOptions
{
    public bool Ocr { get; init; } = true;
    public IReadOnlyList<string>? OcrLanguages { get; init; }
    public bool Pictures { get; init; } = true;
}

/// <summary>Pulls words (with fonts and positions), pictures and links out of every page.</summary>
internal static class PdfContent
{
    public static async Task<(List<PdfPageContent> Pages, DocMetadata Metadata)> ExtractAsync(
        string path, PdfContentOptions options, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var pages = new List<PdfPageContent>();
        var metadata = new DocMetadata();
        var needsOcr = new List<int>();

        using (var pdf = PigDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true }))
        {
            var info = pdf.Information;
            var slash = SlashSeparates(pdf);
            metadata.Title = Clean(info.Title);
            metadata.Author = Clean(info.Author);
            metadata.Subject = Clean(info.Subject);
            metadata.Keywords = Clean(info.Keywords);

            var count = pdf.NumberOfPages;
            // Read from the fonts themselves only when a page's text turns out to be glyph numbers.
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? glyphText = null;
            for (var n = 1; n <= count; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Page page;
                try
                {
                    page = pdf.GetPage(n);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // A broken page should not sink the whole document; OCR may still read it.
                    pages.Add(new PdfPageContent { Index = n - 1, Width = 612, Height = 792 });
                    needsOcr.Add(n - 1);
                    continue;
                }
                var content = ReadPage(page, n - 1, options, slashSeparates: slash);
                if (Unreadable(content))
                {
                    glyphText ??= PdfGlyphText.Read(bytes);
                    if (glyphText.Count > 0)
                        content = ReadPage(page, n - 1, options, glyphText, slash);
                }
                pages.Add(content);
                var letters = content.Words.Sum(w => w.Text.Count(char.IsLetterOrDigit));
                if (letters < 8)
                    needsOcr.Add(n - 1);
                progress?.Report(0.5 * n / count);
            }
        }

        if (options.Ocr && needsOcr.Count > 0 && OcrService.IsAvailable)
        {
            var done = 0;
            foreach (var index in needsOcr)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await OcrPageAsync(bytes, pages[index], options.OcrLanguages, cancellationToken).ConfigureAwait(false);
                progress?.Report(0.5 + 0.5 * ++done / needsOcr.Count);
            }
        }
        PdfArabicLetters.Tidy(pages);
        progress?.Report(1);
        return (pages, metadata);
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>One page's words as laid out (no OCR, no pictures): for finding words on it.</summary>
    internal static PdfPageContent ReadOne(string path, int index)
    {
        using var pdf = PigDocument.Open(File.ReadAllBytes(path), new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        if (index < 0 || index >= pdf.NumberOfPages)
            return new PdfPageContent { Index = index, Width = 612, Height = 792 };
        return ReadPage(pdf.GetPage(index + 1), index, new PdfContentOptions { Ocr = false, Pictures = false }, slashSeparates: SlashSeparates(pdf));
    }

    /// <summary>One page of an open document, its words only.</summary>
    internal static PdfPageContent ReadPageWords(Page page, int index) => ReadPage(page, index, new PdfContentOptions { Ocr = false, Pictures = false });

    /// <summary>
    /// Text that is not what its fonts draw: most of it signs (Word's codes without their map read as "(%'&$#"), or a
    /// letter no writing would put there: Greek, Coptic, Lao or rare Latin letters among Arabic ones (glyph numbers
    /// read as characters, "ϡΎόϟ"; MuPDF's map giving "Ǆ" for lam), control characters or private ones.
    /// </summary>
    internal static bool Unreadable(PdfPageContent content)
    {
        int total = 0, signs = 0;
        foreach (var word in content.Words)
        {
            bool rtl = word.Text.Any(PdfReadingOrder.IsRtlLetter);
            foreach (var c in word.Text)
            {
                if (char.IsWhiteSpace(c))
                    continue;
                total++;
                if (char.IsControl(c) || c is >= '\uE000' and <= '\uF8FF')
                    return true;
                if (rtl && c is >= '\u0180' and <= '\u02FF' or >= '\u0370' and <= '\u03FF' or >= '\u0E00' and <= '\u0EFF')
                    return true;
                if (c < '\u0080' && !char.IsLetterOrDigit(c) || c is >= '\u0370' and <= '\u03FF')
                    signs++;
            }
        }
        return total >= 20 && signs * 2 > total;
    }

    /// <summary>Whether Microsoft Word wrote the file, which lays out a slash between numbers in Arabic text as a hyphen.</summary>
    private static bool SlashSeparates(PigDocument pdf)
    {
        try
        {
            var info = pdf.Information;
            bool Word(string? s) => s is not null && s.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) && s.Contains("Word", StringComparison.OrdinalIgnoreCase);
            return Word(info.Producer) || Word(info.Creator);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static PdfPageContent ReadPage(Page page, int index, PdfContentOptions options,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? glyphText = null, bool slashSeparates = false)
    {
        // PdfPig already gives positions on the page as displayed (its /Rotate applied, the
        // visible box's bottom-left at the origin, y up), with Width and Height to match.
        double width = page.Width, height = page.Height;
        var content = new PdfPageContent { Index = index, Width = width, Height = height };

        // Maps a PdfPig point to top-left display coordinates.
        (double X, double Y) Map(double x, double y) => (x, height - y);

        IEnumerable<Word> words;
        try
        {
            // Arabic, and text read from the fonts, have their letters mended first (see PdfArabicLetters).
            var letters = page.Letters;
            words = glyphText is { Count: > 0 } || letters.Any(l => l.Value.Any(PdfReadingOrder.IsRtlLetter))
                ? UglyToad.PdfPig.Util.DefaultWordExtractor.Instance.GetWords(PdfArabicLetters.Repair(letters, glyphText))
                : page.GetWords();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            words = [];
        }

        foreach (var word in words)
        {
            var letters = word.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
            if (letters.Count == 0)
                continue;
            // Sideways or upside-down as displayed (a vertical label, say): not part of the flow.
            if (word.TextOrientation is not (TextOrientation.Horizontal or TextOrientation.Other))
                continue;

            var size = Median(letters.Select(l => l.PointSize > 0.5 ? l.PointSize : l.FontSize));
            if (size <= 0.5)
                size = Math.Max(1, word.BoundingBox.Height);

            // Right-to-left words may be stored in visual order; positions tell the logical one.
            var rtl = letters.Count(l => l.Value.Length > 0 && Bidi.IsRtlChar(l.Value[0])) * 2 > letters.Count;
            var ordered = rtl ? letters.OrderByDescending(l => l.StartBaseLine.X).ToList() : letters;
            // Digits and Latin letters inside an Arabic word ("2019م", "بـ15") still read from the left.
            if (letters.Any(l => l.Value.Length > 0 && PdfReadingOrder.IsRtlLetter(l.Value[0])))
                ordered = LeftToRightRuns(letters.OrderByDescending(l => l.StartBaseLine.X).ToList(), slashSeparates);
            // Presentation forms (MuPDF's "ﻡ" after a date) are letters whichever way the word reads.
            var text = Bidi.NormalizeExtracted(string.Concat(ordered.Select(l => l.Value)));
            text = text.Replace('\u00A0', ' ').Trim();
            if (text.Length == 0)
                continue;

            var baseline = height - Median(letters.Select(l => l.StartBaseLine.Y));
            double left = letters.Min(l => Math.Min(l.StartBaseLine.X, l.BoundingBox.Left));
            double right = letters.Max(l => Math.Max(l.EndBaseLine.X, l.BoundingBox.Right));
            double top = baseline - 0.78 * size, bottom = baseline + 0.22 * size;

            var font = letters[0].FontDetails;
            var name = letters[0].FontName ?? font?.Name ?? "";
            var bold = font?.IsBold == true || HasWeight(name);
            var italic = font?.IsItalic == true || name.Contains("Italic", StringComparison.OrdinalIgnoreCase) || name.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
            content.Words.Add(new PdfWord(text, left, right, top, bottom, size, bold, italic, StripSubset(name)) { Color = ColorOf(letters[0]), SlashSeparates = slashSeparates });
        }

        try
        {
            foreach (var link in page.GetHyperlinks())
            {
                if (string.IsNullOrWhiteSpace(link.Uri))
                    continue;
                var a = Map(link.Bounds.Left, link.Bounds.Bottom);
                var b = Map(link.Bounds.Right, link.Bounds.Top);
                double l = Math.Min(a.X, b.X), r = Math.Max(a.X, b.X), t = Math.Min(a.Y, b.Y), bt = Math.Max(a.Y, b.Y);
                foreach (var w in content.Words)
                {
                    var cx = (w.Left + w.Right) / 2;
                    if (cx >= l && cx <= r && w.CenterY >= t - 1 && w.CenterY <= bt + 1)
                        w.Link = link.Uri;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Links are a nicety.
        }

        if (options.Pictures)
            ReadPictures(page, content, Map);
        return content;
    }

    /// <summary>
    /// Letters from the right, with each run of Latin letters (and the signs inside it) put back to read from the left, and
    /// each number: in a run of numbers and signs only, the numbers read from the left and the run from the right, as an
    /// Arabic word lays them out (see <see cref="PdfReadingOrder.Numbers"/>).
    /// </summary>
    private static List<Letter> LeftToRightRuns(List<Letter> fromRight, bool slashSeparates)
    {
        bool Rtl(Letter l) => l.Value.Length > 0 && Bidi.IsRtlChar(l.Value[0]);
        bool Strong(Letter l) => l.Value.Length > 0 && char.IsLetterOrDigit(l.Value[0]) && !Rtl(l);
        for (int i = 0; i < fromRight.Count; i++)
        {
            if (!Strong(fromRight[i]))
                continue;
            int end = i;
            for (int j = i + 1; j < fromRight.Count && !Rtl(fromRight[j]); j++)
                if (Strong(fromRight[j]))
                    end = j;
            var run = fromRight.GetRange(i, end - i + 1);
            if (run.All(l => l.Value.Length == 1 && !char.IsLetter(l.Value[0])))
            {
                // From the left as shown, then its parts from the right.
                run.Reverse();
                var visual = string.Concat(run.Select(l => l.Value));
                var parts = PdfReadingOrder.NumberParts(visual, slashSeparates);
                parts.Reverse();
                var read = parts.SelectMany(p => run.GetRange(p.Start, p.Length)).ToList();
                for (int k = 0; k < read.Count; k++)
                    fromRight[i + k] = read[k];
            }
            else
                fromRight.Reverse(i, end - i + 1);
            i = end;
        }
        return fromRight;
    }

    private static void ReadPictures(Page page, PdfPageContent content, Func<double, double, (double X, double Y)> map)
    {
        IEnumerable<IPdfImage> images;
        try
        {
            images = page.GetImages().ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return;
        }
        foreach (var image in images)
        {
            try
            {
                if (image.IsImageMask || image.WidthInSamples < 8 || image.HeightInSamples < 8)
                    continue;
                var a = map(image.BoundingBox.Left, image.BoundingBox.Bottom);
                var b = map(image.BoundingBox.Right, image.BoundingBox.Top);
                double l = Math.Min(a.X, b.X), r = Math.Max(a.X, b.X), t = Math.Min(a.Y, b.Y), bt = Math.Max(a.Y, b.Y);
                if (r - l < 16 || bt - t < 16)
                    continue;
                byte[]? bytes = null;
                var raw = image.RawBytes.ToArray();
                if (Util.ImageTools.IsJpeg(raw) && IsDct(image))
                    bytes = raw;
                else if (image.TryGetPng(out var png))
                    bytes = png;
                if (bytes is null || ImageData.Create(bytes) is not { } data)
                    continue;
                data.WidthPt = r - l;
                data.HeightPt = bt - t;
                content.Pictures.Add(new PdfPicture(l, t, r, bt, data));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unsupported colour spaces or filters: skip the picture.
            }
        }
    }

    private static bool IsDct(IPdfImage image)
    {
        var filter = image.ImageDictionary?.Data.TryGetValue("Filter", out var f) == true ? f?.ToString() ?? "" : "";
        return filter.Contains("DCT", StringComparison.OrdinalIgnoreCase) && !filter.Contains("Flate", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ColorOf(Letter letter)
    {
        try
        {
            var (r, g, b) = letter.Color?.ToRGBValues() ?? (0, 0, 0);
            return ((int)Math.Round(r * 255) << 16) | ((int)Math.Round(g * 255) << 8) | (int)Math.Round(b * 255);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a picture on a page is a photo rather than a scanned sheet of paper: on paper most of the picture is one colour,
    /// the paper's; a photo's colours spread.
    /// </summary>
    private static bool IsPhoto(SkiaSharp.SKBitmap page, double scale, PdfPicture picture)
    {
        int left = Math.Clamp((int)(picture.Left * scale), 0, page.Width - 1), right = Math.Clamp((int)(picture.Right * scale), left + 1, page.Width);
        int top = Math.Clamp((int)(picture.Top * scale), 0, page.Height - 1), bottom = Math.Clamp((int)(picture.Bottom * scale), top + 1, page.Height);
        var counts = new Dictionary<int, int>();
        int all = 0;
        for (int y = top; y < bottom; y += 4)
            for (int x = left; x < right; x += 4)
            {
                var c = page.GetPixel(x, y);
                int key = (c.Red >> 4 << 8) | (c.Green >> 4 << 4) | (c.Blue >> 4);
                counts[key] = counts.GetValueOrDefault(key) + 1;
                all++;
            }
        return all > 0 && counts.Values.Max() < 0.5 * all;
    }

    private static bool HasWeight(string fontName) =>
        fontName.Contains("Bold", StringComparison.OrdinalIgnoreCase) || fontName.Contains("Black", StringComparison.OrdinalIgnoreCase) ||
        fontName.Contains("Heavy", StringComparison.OrdinalIgnoreCase) || fontName.Contains("Semibold", StringComparison.OrdinalIgnoreCase) ||
        fontName.Contains("Demi", StringComparison.OrdinalIgnoreCase) || fontName.EndsWith(",B", StringComparison.Ordinal);

    /// <summary>"ABCDEF+Calibri-Bold" → "Calibri-Bold".</summary>
    internal static string StripSubset(string name)
    {
        var plus = name.IndexOf('+');
        return plus == 6 ? name[(plus + 1)..] : name;
    }

    private static double Median(IEnumerable<double> values)
    {
        var list = values.Order().ToList();
        return list.Count == 0 ? 0 : list[list.Count / 2];
    }

    /// <summary>Renders the page and reads it with Windows OCR, replacing whatever text was found.</summary>
    private static async Task OcrPageAsync(byte[] pdf, PdfPageContent page, IReadOnlyList<string>? languages, CancellationToken cancellationToken)
    {
        // About 300 DPI, but within the recogniser's size limit.
        var maxSide = Math.Min(OcrService.MaxImageDimension, 4200);
        var dpi = Math.Min(300, maxSide / (Math.Max(page.Width, page.Height) / 72));
        SkiaSharp.SKBitmap bitmap;
        try
        {
            // Within the limit even for a poster: below 72 dpi rather than over what the recogniser takes.
            bitmap = PdfRaster.Render(pdf, page.Index, (int)Math.Clamp(dpi, 18, 300));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return;
        }
        using (bitmap)
        {
            IReadOnlyList<OcrWordBox> words;
            try
            {
                words = await OcrService.RecognizeAsync(bitmap, languages, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // One page the recogniser can't read doesn't sink the document.
                return;
            }
            if (words.Count == 0)
                return;
            var scale = bitmap.Width / page.Width;
            // A photo with a word or two in it (a sign, a label) is a picture, not a scanned page of text: it stays a picture.
            var covered = words.Sum(w => (double)w.Width * w.Height) / scale / scale;
            if (words.Count < 25 && covered < 0.1 * page.Width * page.Height && page.Pictures.Count > 0 && IsPhoto(bitmap, scale, page.Pictures.MaxBy(p => (p.Right - p.Left) * (p.Bottom - p.Top))!))
                return;
            page.Words.Clear();
            page.Pictures.Clear();
            page.Scanned = true;
            // A line's font size is estimated from its tallest word (ink height is ~0.9 em with descenders). A line whose
            // letters happen to reach neither up nor down ("العملاء.") measures a fifth smaller than its paragraph: sizes
            // within a quarter of the page's usual one are taken as that one.
            var lines = words.GroupBy(w => w.Line).ToList();
            var sizes = lines.Select(l => (Size: l.Max(w => w.Height) / scale / 0.9, Weight: l.Sum(w => w.Text.Length))).ToList();
            var usual = sizes.Count == 0 ? 0 : sizes.OrderBy(s => s.Size).SkipWhile((s, k) => sizes.OrderBy(t => t.Size).Take(k + 1).Sum(t => t.Weight) * 2 < sizes.Sum(t => t.Weight)).First().Size;
            for (int n = 0; n < lines.Count; n++)
            {
                var line = lines[n];
                var size = sizes[n].Size;
                if (usual > 0 && size > 0.75 * usual && size < 1.25 * usual)
                    size = usual;
                var top = line.Min(w => w.Y) / scale;
                var bottom = line.Max(w => w.Y + w.Height) / scale;
                var center = (top + bottom) / 2;
                foreach (var w in line)
                {
                    var left = w.X / scale;
                    page.Words.Add(new PdfWord(w.Text, left, left + w.Width / scale, center - size / 2, center + size / 2, size, false, false, null));
                }
            }
        }
    }
}
