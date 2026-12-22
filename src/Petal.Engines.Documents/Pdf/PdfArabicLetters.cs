using System.Globalization;
using System.Text;
using Petal.Engines.Documents.Text;
using UglyToad.PdfPig.Content;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// A page's letters made fit to read before they are put into words, where programs that write PDFs leave Arabic
/// broken:
/// <list type="bullet">
/// <item>a font with no ToUnicode map gives glyph numbers, and one with a wrong map gives letters it can't draw: put
/// back through the font's own character map (<see cref="PdfGlyphText"/>);</item>
/// <item>a diacritic (a fatha, a shadda) is drawn as a letter of its own, a little above or below the line, and read
/// as a word of its own ("وماَ َ توفيقيَْ"): it goes back onto the letter it sits on;</item>
/// <item>Word writes the alef of a lam-alef carrying a diacritic, and the ha of "الله", as letters of their own with no
/// width, apart from the ligature that draws them ("إلَّ … ا"): they go back into it.</item>
/// </list>
/// </summary>
internal static class PdfArabicLetters
{
    public static IReadOnlyList<Letter> Repair(IReadOnlyList<Letter> letters, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? glyphText)
    {
        if (letters.Count == 0)
            return letters;
        List<Letter> list = glyphText is { Count: > 0 } ? letters.Select(l => FromGlyph(l, glyphText)).ToList() : letters.ToList();
        for (int i = 0; i < list.Count; i++)
            if (MarkForm(list[i].Value) is { } marks)
                list[i] = With(list[i], marks);
        if (!list.Any(l => l.Value.Any(PdfReadingOrder.IsRtlLetter)))
            return list.Where(l => l.Value != PdfGlyphText.Unknown).ToList();
        return Riders(list).Where(l => l.Value != PdfGlyphText.Unknown).ToList();
    }

    private static Letter FromGlyph(Letter letter, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> glyphText)
    {
        if (letter.FontName is not { } name || !glyphText.TryGetValue(name, out var mend))
            return letter;
        return mend.TryGetValue(letter.Value, out var text) ? With(letter, text) : letter;
    }

    /// <summary>
    /// The marks a presentation form of marks stands for (Edge writes shadda with fatha as "ﱠ", U+FC60, which reads as a
    /// space and the two marks): only the marks.
    /// </summary>
    private static string? MarkForm(string value)
    {
        if (value.Length == 0 || !value.All(c => c is >= '\uFE70' and <= '\uFE7F' or >= '\uFC5E' and <= '\uFC63' or >= '\uFCF2' and <= '\uFCF4'))
            return null;
        var marks = new string(value.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c) && c != '\u0640').ToArray());
        return marks.Length > 0 && marks.All(IsMark) ? marks : null;
    }

    private static bool IsMark(char c) => CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    /// <summary>Only marks: fathas, kasras, shaddas and the like, with nothing to sit on.</summary>
    private static bool IsMark(string value) => value.Length > 0 && value.All(IsMark);

    /// <summary>Drawn with no width: a mark, or the second letter of a ligature that Word writes as a letter of its own.</summary>
    private static bool Riding(Letter l) =>
        l.Value.Length > 0 && Math.Abs(l.EndBaseLine.X - l.StartBaseLine.X) < 0.01 && l.GlyphRectangle.Width > 0
        && (l.Value == PdfGlyphText.Unknown || l.Value.All(c => IsMark(c) || PdfReadingOrder.IsRtlLetter(c)));

    /// <summary>
    /// Each mark onto the letter it is drawn over, and each letter drawn with no width into the glyph it belongs to: the
    /// letter on that line (its baseline within 0.6 of the type's size) whose drawing holds the middle of the rider's
    /// drawing; where drawings overlap, the one whose middle is nearest. Its letters come before its marks. A rider over
    /// no letter stays where it is.
    /// </summary>
    private static IReadOnlyList<Letter> Riders(List<Letter> letters)
    {
        var riders = letters.Where(Riding).ToList();
        if (riders.Count == 0)
            return letters;
        var bases = letters.Where(l => !Riding(l) && l.Value.Any(PdfReadingOrder.IsRtlLetter) && l.GlyphRectangle.Width > 0).ToList();
        var lettersAdded = new Dictionary<Letter, string>(ReferenceEqualityComparer.Instance);
        var marksAdded = new Dictionary<Letter, List<(string Marks, double X)>>(ReferenceEqualityComparer.Instance);
        var placed = new HashSet<Letter>(ReferenceEqualityComparer.Instance);
        foreach (var rider in riders)
        {
            var box = rider.GlyphRectangle;
            double x = (box.Left + box.Right) / 2, y = rider.StartBaseLine.Y;
            double size = Size(rider);
            Letter? best = null;
            double bestScore = double.MaxValue;
            foreach (var letter in bases)
            {
                var glyph = letter.GlyphRectangle;
                if (Math.Abs(letter.StartBaseLine.Y - y) > 0.6 * Math.Max(size, Size(letter)) || x < glyph.Left || x > glyph.Right)
                    continue;
                double score = Math.Abs(x - (glyph.Left + glyph.Right) / 2) / glyph.Width;
                if (score < bestScore)
                    (best, bestScore) = (letter, score);
            }
            if (best is null)
                continue;
            var value = rider.Value;
            if (value == PdfGlyphText.Unknown)
            {
                // A glyph without a name riding on a lam is the other half of lam-alef, the ligature Arabic always draws.
                if (new string(best.Value.Where(c => !IsMark(c)).ToArray()) != "\u0644")
                    continue;
                value = "\u0627";
            }
            if (IsMark(value))
            {
                if (!marksAdded.TryGetValue(best, out var list))
                    marksAdded[best] = list = [];
                list.Add((value, x));
            }
            else
                lettersAdded[best] = (lettersAdded.TryGetValue(best, out var had) ? had : "") + value;
            placed.Add(rider);
        }
        if (placed.Count == 0)
            return letters;
        var result = new List<Letter>(letters.Count - placed.Count);
        foreach (var letter in letters)
        {
            if (placed.Contains(letter))
                continue;
            bool more = lettersAdded.TryGetValue(letter, out var added);
            bool marked = marksAdded.TryGetValue(letter, out var marks);
            if (!more && !marked)
            {
                result.Add(letter);
                continue;
            }
            // A ligature whose text holds its marks ("لَّ") takes its other letter after them, as it is typed: "لَّا".
            var text = Plain(letter.Value) + added;
            result.Add(With(letter, marked ? Placed(text, marks!, letter.GlyphRectangle.Left, letter.GlyphRectangle.Right) : text.Normalize(NormalizationForm.FormC)));
        }
        return result;
    }

    private const string Opening = "([{«‹", Closing = ")]}»›";

    /// <summary>
    /// What a whole document's Arabic words need once read, where its writer gave the glyphs' characters, not the text's:
    /// <list type="bullet">
    /// <item>brackets and quotation marks drawn mirrored, as right-to-left text draws them, given as what they look like
    /// (Edge, MuPDF: "»النتائج … الخدمة«", ")أي … أعادته("): turned round when the words say so (<see cref="Mirrored"/>);</item>
    /// <item>letters and digits of one of Arabic, Persian and Urdu for another's whose glyphs they share (Arial's middle ي
    /// is also ی's; Edge gives Persian's ه as Urdu's ھ, and ۱ as ١): each line's own, by the letters only its language
    /// uses, else the document's (<see cref="Own"/>).</item>
    /// </list>
    /// </summary>
    public static void Tidy(IReadOnlyList<PdfPageContent> pages)
    {
        var words = pages.SelectMany(p => p.Words).Where(w => w.Text.Any(PdfReadingOrder.IsRtlLetter)).ToList();
        if (words.Count == 0)
            return;
        // Numbers in brackets in Arabic lines ("(2026)") show which way brackets were written too; such a word is kept as
        // shown, from the left, and read from the right later (PdfReadingOrder.Numbers), so it votes backwards.
        var bracketed = pages.SelectMany(p => p.Words.Where(w => Bracketed(w) && InArabicLine(p, w)).Select(w => (Page: p, Word: w))).ToList();
        bool mirror = Mirrored(words.Select(w => w.Text).Concat(bracketed.Select(b => new string(b.Word.Text.Reverse().ToArray()))));
        var lines = pages.ToDictionary(p => p, Lines);
        // The document's language: the one most of its lines that say so are in.
        var document = lines.Values.SelectMany(l => l).Where(s => s != Script.Unknown).GroupBy(s => s)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        foreach (var page in pages)
        {
            var scripts = lines[page];
            for (int i = 0; i < page.Words.Count; i++)
            {
                var word = page.Words[i];
                var script = scripts[i] == Script.Unknown ? document : scripts[i];
                if (!word.Text.Any(PdfReadingOrder.IsRtlLetter))
                {
                    var number = word.Text;
                    // A number in brackets with no letters, "(2026)", is drawn as the Arabic around it is.
                    if (mirror && bracketed.Any(b => ReferenceEquals(b.Word, word)))
                        number = new string(number.Select(Mirror).ToArray());
                    // Persian and Arabic digits drawn alike: the line's own.
                    if (number.Any(c => c is >= '\u0660' and <= '\u0669' or >= '\u06F0' and <= '\u06F9'))
                        number = Own(number, script);
                    if (number != word.Text)
                        page.Words[i] = word with { Text = number };
                    continue;
                }
                var text = word.Text;
                if (mirror)
                    text = new string(text.Select(Mirror).ToArray());
                text = Own(text, script);
                if (text != word.Text)
                    page.Words[i] = word with { Text = text };
            }
        }
    }

    internal enum Script { Unknown, Arabic, Persian, Urdu }

    /// <summary>The language of each of the page's words' lines (words whose middles are within half their size).</summary>
    private static Script[] Lines(PdfPageContent page)
    {
        var scripts = new Script[page.Words.Count];
        var order = Enumerable.Range(0, page.Words.Count).OrderBy(i => page.Words[i].CenterY).ToList();
        for (int start = 0; start < order.Count;)
        {
            int end = start + 1;
            while (end < order.Count && page.Words[order[end]].CenterY - page.Words[order[end - 1]].CenterY < 0.5 * page.Words[order[end]].FontSize)
                end++;
            var script = ScriptOf(string.Concat(order.Skip(start).Take(end - start).Select(i => page.Words[i].Text)));
            for (int k = start; k < end; k++)
                scripts[order[k]] = script;
            start = end;
        }
        return scripts;
    }

    /// <summary>Letters only Urdu writes: ٹ ڈ ڑ ں ے ۓ ہ.</summary>
    private const string UrduOnly = "\u0679\u0688\u0691\u06BA\u06D2\u06D3\u06C1";

    /// <summary>Letters and digits Persian writes and Arabic doesn't: پ چ ژ گ ۴ ۵ ۶.</summary>
    private const string PersianOnly = "\u067E\u0686\u0698\u06AF\u06F4\u06F5\u06F6";

    /// <summary>
    /// The language the text is written in, by letters only it writes: Urdu's first, then Persian's (which Urdu shares), then
    /// Arabic's ة; Unknown with none. ي and ك don't tell: a font with no map shares their glyphs with Persian's ی and ک.
    /// </summary>
    internal static Script ScriptOf(string text)
    {
        if (text.Any(c => UrduOnly.Contains(c)))
            return Script.Urdu;
        if (text.Any(c => PersianOnly.Contains(c)))
            return Script.Persian;
        return text.Contains('\u0629') ? Script.Arabic : Script.Unknown;
    }

    /// <summary>
    /// The letters and digits of <paramref name="script"/> for those of the others drawn alike: in Arabic ی is ي within a
    /// word and ى at its end, ھ is ه, ک is ك, and Persian digits shaped as Arabic ones are those; in Persian ي and ى are ی,
    /// ك is ک, ھ is ه, Arabic digits are Persian; in Urdu the same but ھ, which Urdu writes.
    /// </summary>
    internal static string Own(string text, Script script)
    {
        if (script == Script.Unknown)
            return text;
        var chars = text.ToCharArray();
        bool persianDigits = chars.Any(c => c is >= '\u06F4' and <= '\u06F6');
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (script == Script.Arabic)
            {
                switch (c)
                {
                    case '\u06BE':
                        chars[i] = '\u0647';
                        break;
                    case '\u06A9':
                        chars[i] = '\u0643';
                        break;
                    case '\u06CC':
                        int next = i + 1;
                        while (next < chars.Length && IsMark(chars[next]))
                            next++;
                        chars[i] = next < chars.Length && PdfReadingOrder.IsRtlLetter(chars[next]) ? '\u064A' : '\u0649';
                        break;
                    case >= '\u06F0' and <= '\u06F9' when !persianDigits && c is not ('\u06F4' or '\u06F5' or '\u06F6'):
                        chars[i] = (char)(c - '\u06F0' + '\u0660');
                        break;
                }
                continue;
            }
            chars[i] = c switch
            {
                '\u064A' or '\u0649' => '\u06CC',
                '\u0643' => '\u06A9',
                '\u06BE' when script == Script.Persian => '\u0647',
                >= '\u0660' and <= '\u0669' => (char)(c - '\u0660' + '\u06F0'),
                _ => c,
            };
        }
        return new string(chars);
    }

    private static bool Bracketed(PdfWord word) =>
        !word.Text.Any(char.IsLetter) && word.Text.Any(c => Opening.Contains(c) || Closing.Contains(c));

    /// <summary>Whether most of the words with letters on <paramref name="word"/>'s line are in a right-to-left script.</summary>
    private static bool InArabicLine(PdfPageContent page, PdfWord word)
    {
        int rtl = 0, ltr = 0;
        foreach (var other in page.Words)
        {
            if (ReferenceEquals(other, word) || Math.Abs(other.CenterY - word.CenterY) > 0.5 * Math.Max(other.FontSize, word.FontSize))
                continue;
            if (other.Text.Any(PdfReadingOrder.IsRtlLetter))
                rtl++;
            else if (other.Text.Any(char.IsLetter))
                ltr++;
        }
        return rtl > ltr;
    }

    private static char Mirror(char c)
    {
        int at = Opening.IndexOf(c);
        if (at >= 0)
            return Closing[at];
        at = Closing.IndexOf(c);
        return at >= 0 ? Opening[at] : c;
    }

    /// <summary>
    /// Whether Arabic words carry their brackets back to front: more of them begin with a closing one or end with an
    /// opening one (before a comma or full stop) than the other way round.
    /// </summary>
    internal static bool Mirrored(IEnumerable<string> words)
    {
        int mirrored = 0, proper = 0;
        foreach (var word in words)
        {
            var text = word.TrimEnd('.', ',', ':', ';', '!', '?', '\u060C', '\u061B', '\u061F');
            if (text.Length < 2)
                continue;
            if (Closing.Contains(text[0]))
                mirrored++;
            else if (Opening.Contains(text[0]))
                proper++;
            if (Opening.Contains(text[^1]))
                mirrored++;
            else if (Closing.Contains(text[^1]))
                proper++;
        }
        return mirrored > proper;
    }

    /// <summary>A presentation form (a ligature too: "ﻻ", "ﷲ") as its letters.</summary>
    private static string Plain(string value) =>
        value.Any(c => c is >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF') ? value.Normalize(NormalizationForm.FormKC) : value;

    /// <summary>
    /// <paramref name="text"/> with the marks drawn over its glyph, each after the letter it sits on. In a glyph of several
    /// letters (a ligature, "لله") each letter is given an equal share of its width, the first from the right; in lam-alef
    /// a mark is the lam's but for tanween fath and hamza, which are the alef's.
    /// </summary>
    internal static string Placed(string text, IReadOnlyList<(string Marks, double X)> marks, double left, double right)
    {
        var letters = new List<StringBuilder>();
        foreach (var c in text)
        {
            if (IsMark(c) && letters.Count > 0)
                letters[^1].Append(c);
            else
                letters.Add(new StringBuilder().Append(c));
        }
        if (letters.Count == 0)
            return text + string.Concat(marks.Select(m => m.Marks));
        bool lamAlef = letters.Count == 2 && letters[0][0] == '\u0644' && letters[1][0] is '\u0627' or '\u0623' or '\u0625' or '\u0622';
        double width = right - left;
        foreach (var (mark, x) in marks)
        {
            int at;
            if (letters.Count == 1 || width <= 0)
                at = letters.Count - 1;
            else if (lamAlef)
                at = mark.All(c => c is '\u064B' or '\u0654' or '\u0655') ? 1 : 0;
            else
                at = Math.Clamp((int)((right - x) / (width / letters.Count)), 0, letters.Count - 1);
            letters[at].Append(mark);
        }
        return string.Concat(letters.Select(l => l.ToString())).Normalize(NormalizationForm.FormC);
    }

    private static double Size(Letter l) => l.PointSize > 0.5 ? l.PointSize : l.FontSize;

    private static Letter With(Letter l, string value) =>
        new(value, l.GlyphRectangle, l.GlyphRectangleLoose, l.StartBaseLine, l.EndBaseLine, l.Width, l.FontSize, l.Font,
            l.RenderingMode, l.StrokeColor, l.FillColor, l.PointSize, l.TextSequence);
}
