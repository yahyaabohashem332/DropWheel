using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Petal.Core.Text;

/// <summary>
/// Arabic copied out of a PDF, an old program or a web page that broke it, put back as text: letters stored in the order
/// they are drawn (from the left, "مالسلا" for "السلام"), the shaped letters of Arabic Presentation Forms (ﻢﻼﺴﻟﺍ) and
/// letters set apart by spaces (ا ل س ل ا م). Nothing is changed on a guess: a line is turned round only when its own
/// letters say it was drawn from the left (shaped forms that join the wrong way, ة or ى starting words, the article
/// ending them), or, with nothing to tell either way, when the rest of the text says so clearly.
/// </summary>
public static partial class ArabicRepair
{
    /// <summary>The text put right; the same text when nothing in it is broken, or it can't be told what was meant.</summary>
    public static string Fix(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(IsArabicLetter))
            return text;
        var parts = LineBreak().Split(text);
        // Lines and the breaks between them alternate: even entries are lines.
        var lines = new List<Line>();
        for (int i = 0; i < parts.Length; i += 2)
            lines.Add(Read(parts[i]));
        bool documentReversed = Decisive(lines.Sum(l => l.Reversed), lines.Sum(l => l.Normal), lines.Sum(l => l.Strong));
        var turned = new List<int>();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.Arabic)
                continue;
            // The line's own letters decide when they can; when they say little, the rest of the text does.
            bool reverse = Decisive(line.Reversed, line.Normal, line.Strong)
                || documentReversed && line.Reversed >= line.Normal && !Decisive(line.Normal, line.Reversed, line.Normal);
            var fixedLine = line.Text;
            if (reverse)
            {
                fixedLine = Reverse(fixedLine);
                turned.Add(i);
            }
            if (line.Separated)
                fixedLine = Join(fixedLine);
            parts[2 * i] = fixedLine;
        }
        // Brackets drawn by shape come out mirrored when their line is turned round: "(أكثر)" read as ")أكثر(".
        if (turned.Count > 0 && Mirrored(turned.SelectMany(i => Words(parts[2 * i]))))
            foreach (var i in turned)
                parts[2 * i] = new string(parts[2 * i].Select(Mirror).ToArray());
        for (int i = 0; i < parts.Length; i += 2)
            parts[i] = Plain(parts[i]);
        return string.Concat(parts);
    }

    /// <summary>One line and what it says about the order it was stored in.</summary>
    /// <param name="Strong">How many of the signs it was drawn from the left are ones that can't be anything else.</param>
    private sealed record Line(string Text, bool Arabic, bool Separated, int Normal, int Reversed, int Strong);

    private static Line Read(string text)
    {
        if (!text.Any(IsArabicLetter))
            return new Line(text, false, false, 0, 0, 0);
        var tokens = Words(text).Where(w => w.Any(IsArabicLetter)).ToList();
        int single = tokens.Count(t => t.Count(IsArabicLetter) == 1);
        bool separated = single >= 4 && single >= 0.7 * tokens.Count && CanJoin(text);
        var (logical, drawn) = Shapes(text, separated);
        // Shaped letters joined the wrong way can't be anything else.
        if (logical + drawn > 0)
            return new Line(text, true, separated, logical, drawn, drawn);
        // Letters set apart by narrow gaps, with wider ones between words: the words they make tell the order.
        var (normal, reversed, strong) = Letters(Plain(separated ? Join(text) : text));
        return new Line(text, true, separated, normal, reversed, strong);
    }

    /// <summary>
    /// Decided: clearly more says so than not, enough to be sure, and at least one sign that can't be anything else (a word
    /// ending in لا may be إلا or Persian's بالا, but none starts with ة).
    /// </summary>
    private static bool Decisive(int reversed, int normal, int strong) => reversed >= 3 && reversed >= 4 * normal && strong >= 1;

    // ---------- shaped letters (Arabic Presentation Forms) ----------

    private enum Form { Isolated, Final, Initial, Medial }

    /// <summary>A presentation form's letters, its form, and whether the letter joins on both sides.</summary>
    private readonly record struct Shape(string Letters, Form Form, bool Dual);

    private static readonly Lazy<Dictionary<char, Shape>> Shaped = new(() =>
    {
        var shapes = new Dictionary<char, Shape>();
        foreach (var (from, to) in new[] { (0xFB50, 0xFBFF), (0xFE80, 0xFEFC) })
        {
            int start = from;
            while (start <= to)
            {
                var letters = ((char)start).ToString().Normalize(NormalizationForm.FormKC);
                int end = start;
                while (end + 1 <= to && ((char)(end + 1)).ToString().Normalize(NormalizationForm.FormKC) == letters)
                    end++;
                int count = end - start + 1;
                if (letters.Length is 1 or 2 && letters.All(IsArabicLetter) && count is 1 or 2 or 4)
                    for (int k = 0; k < count; k++)
                        shapes[(char)(start + k)] = new Shape(letters, (Form)k, count == 4);
                start = end + 1;
            }
        }
        return shapes;
    });

    /// <summary>
    /// What the shaped letters say: a letter joined to the next one in the order the text is stored (initial then medial
    /// or final) says it is in reading order; joined the other way (final then medial or initial), drawn from the left.
    /// </summary>
    private static (int Logical, int Drawn) Shapes(string text, bool acrossSpaces)
    {
        int logical = 0, drawn = 0;
        Form? before = null;
        foreach (var c in text)
        {
            if (IsMark(c) || acrossSpaces && c == ' ')
                continue;
            if (!Shaped.Value.TryGetValue(c, out var shape))
            {
                // A word's edge: a final letter at its start, or an initial one at its end, is drawn from the left.
                if (before == Form.Initial)
                    drawn++;
                else if (before == Form.Final)
                    logical++;
                before = null;
                continue;
            }
            var form = shape.Form;
            if (before is null)
            {
                if (form == Form.Final)
                    drawn++;
                else if (form == Form.Initial)
                    logical++;
            }
            else if (before is Form.Initial or Form.Medial && form is Form.Medial or Form.Final && !(before == Form.Medial && form == Form.Medial))
                logical++;
            else if (before is Form.Final or Form.Medial && form is Form.Medial or Form.Initial && !(before == Form.Medial && form == Form.Medial))
                drawn++;
            before = form;
        }
        if (before == Form.Initial)
            drawn++;
        else if (before == Form.Final)
            logical++;
        return (logical, drawn);
    }

    // ---------- plain letters ----------

    /// <summary>
    /// What a line's words say of its order. ة and ى end words and never start them, nor does ئ, ؤ or ء; إ starts words
    /// and never ends them; the article ال starts words, and a word that ends in لا is rarer. Each found the wrong way
    /// round counts for the line being drawn from the left.
    /// </summary>
    private static (int Normal, int Reversed, int Strong) Letters(string text)
    {
        int normal = 0, reversed = 0, strong = 0;
        // Persian and Urdu end words in ی and the plural ها.
        bool persian = text.Any(c => c is 'ی' or 'ک' or 'گ' or 'پ' or 'چ' or 'ژ' or 'ہ' or 'ے');
        foreach (var token in Words(text))
        {
            var word = new string(token.Where(IsArabicLetter).ToArray());
            if (word.Length < 2)
                continue;
            char first = word[0], last = word[^1];
            if (last is 'ة' or 'ى')
                normal += 2;
            if (first is 'ة' or 'ى' or 'ئ' or 'ؤ' or 'ے')
            {
                reversed += 2;
                strong++;
            }
            if (last == 'ے')
                normal += 2;
            if (first == 'إ')
                normal += 2;
            if (last == 'إ')
            {
                reversed += 2;
                strong++;
            }
            if (persian && (last == 'ی' || word.EndsWith("ها", StringComparison.Ordinal)))
                normal++;
            if (last == 'ء')
                normal++;
            if (first == 'ء')
                reversed++;
            if (word.Length >= 4 && word.StartsWith("ال", StringComparison.Ordinal))
                normal++;
            if (word.Length >= 4 && word.EndsWith("لا", StringComparison.Ordinal))
                reversed++;
        }
        return (normal, reversed, strong);
    }

    // ---------- turning a line round ----------

    /// <summary>
    /// A line stored as drawn, from the left, in reading order. Latin words and numbers are drawn from the left within a
    /// right-to-left line and keep their order; the runs between them, and the order of the runs, are turned round.
    /// </summary>
    internal static string Reverse(string line)
    {
        var runs = new List<(string Text, bool Keep)>();
        int i = 0;
        while (i < line.Length)
        {
            int end = Kept(line, i);
            if (end > i)
            {
                runs.Add((line[i..end], true));
                i = end;
                continue;
            }
            int start = i;
            while (i < line.Length && Kept(line, i) == i)
                i++;
            runs.Add((line[start..i], false));
        }
        return Flip(runs, MarksAfterLetters(runs));
    }

    private static string Flip(List<(string Text, bool Keep)> runs, bool clusters)
    {
        var sb = new StringBuilder();
        for (int r = runs.Count - 1; r >= 0; r--)
        {
            var (text, keep) = runs[r];
            if (keep)
            {
                sb.Append(text);
                continue;
            }
            if (!clusters)
            {
                for (int k = text.Length - 1; k >= 0; k--)
                    sb.Append(text[k]);
                continue;
            }
            // A letter with the marks after it, as one.
            var pieces = new List<string>();
            int p = 0;
            while (p < text.Length)
            {
                int q = p + 1;
                while (q < text.Length && IsMark(text[q]))
                    q++;
                pieces.Add(text[p..q]);
                p = q;
            }
            for (int k = pieces.Count - 1; k >= 0; k--)
                sb.Append(pieces[k]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Whether a line drawn from the left kept each letter's marks after it, rather than every character turned round: the
    /// reading that puts fewer marks where Arabic never has them. A word never starts with a mark; alef and alef maqsura
    /// carry none but tanween; no word's first letter has a sukun or a shadda. With nothing to tell, the marks were turned
    /// round with the rest.
    /// </summary>
    private static bool MarksAfterLetters(List<(string Text, bool Keep)> runs) => Misplaced(Flip(runs, true)) < Misplaced(Flip(runs, false));

    private static int Misplaced(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!IsMark(c) || c == 'ـ')
                continue;
            // The letter the mark is on, past any marks before it.
            int k = i - 1;
            while (k >= 0 && IsMark(text[k]))
                k--;
            if (k < 0 || !IsArabicLetter(text[k]))
            {
                count++;
                continue;
            }
            bool first = k == 0 || !IsArabicLetter(text[k - 1]) && !IsMark(text[k - 1]);
            if (text[k] is 'ا' or 'ى' && c is not ('\u064B' or '\u0670'))
                count++;
            else if (first && c is '\u0651' or '\u0652')
                count++;
        }
        return count;
    }

    /// <summary>
    /// Where a run that keeps its order, starting at <paramref name="i"/>, ends (<paramref name="i"/> when none starts
    /// there). Latin: from a Latin letter to the last Latin letter or digit before any Arabic letter, so "Microsoft Excel",
    /// "Windows 11" and "sales@example.com" stay whole. A number: digits joined by , . : / or Arabic's separators, never by a
    /// space, a hyphen or a sign, which Arabic around it turns round ("5-10" is drawn "10-5").
    /// </summary>
    private static int Kept(string line, int i)
    {
        char c = line[i];
        if (IsLatin(c))
        {
            int last = i;
            for (int k = i + 1; k < line.Length; k++)
            {
                if (IsArabicLetter(line[k]) || IsMark(line[k]))
                    break;
                if (IsLatin(line[k]) || char.IsDigit(line[k]))
                    last = k;
            }
            return last + 1;
        }
        if (char.IsDigit(c))
        {
            int end = i + 1;
            while (end < line.Length)
            {
                if (char.IsDigit(line[end]))
                    end++;
                else if (end + 1 < line.Length && Joins(line[end]) && char.IsDigit(line[end + 1]))
                    end += 2;
                else
                    break;
            }
            return end;
        }
        return i;
    }

    private static bool Joins(char c) => c is ',' or '.' or ':' or '/' or '\u00A0' or '\u060C' or '\u066B' or '\u066C';

    // ---------- letters set apart ----------

    /// <summary>Whether a line's letters set apart can be joined into words: by wider gaps between words, or by their shapes.</summary>
    private static bool CanJoin(string text) => text.Contains("  ", StringComparison.Ordinal) || text.Any(Shaped.Value.ContainsKey);

    /// <summary>
    /// Letters set apart joined into words. Where the gaps between words are wider, they part the words; otherwise the
    /// shapes do: a letter that joins on both sides but not to the next one ends its word.
    /// </summary>
    private static string Join(string line)
    {
        if (line.Contains("  ", StringComparison.Ordinal))
            return WideGap().Replace(SingleGap().Replace(line, ""), " ");
        var sb = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] != ' ' || i == 0 || i == line.Length - 1)
            {
                sb.Append(line[i]);
                continue;
            }
            // The letters on either side of the space, past any marks.
            int a = i - 1;
            while (a > 0 && IsMark(line[a]))
                a--;
            int b = i + 1;
            if (!Shaped.Value.TryGetValue(line[a], out var left) || !Shaped.Value.TryGetValue(line[b], out var right))
            {
                sb.Append(' ');
                continue;
            }
            bool joined = left.Form is Form.Initial or Form.Medial && right.Form is Form.Medial or Form.Final;
            bool ends = !joined && left.Dual;
            if (ends)
                sb.Append(' ');
        }
        return sb.ToString();
    }

    // ---------- brackets ----------

    private const string Opening = "([{«‹";
    private const string Closing = ")]}»›";

    /// <summary>Brackets the wrong way round: more words closing before their letters, or opening after them, than not.</summary>
    internal static bool Mirrored(IEnumerable<string> words)
    {
        int wrong = 0, right = 0;
        foreach (var word in words)
        {
            if (word.Length < 2)
                continue;
            if (Closing.Contains(word[0]))
                wrong++;
            if (Opening.Contains(word[^1]))
                wrong++;
            if (Opening.Contains(word[0]))
                right++;
            if (Closing.Contains(word[^1]))
                right++;
        }
        return wrong > right;
    }

    private static char Mirror(char c)
    {
        int k = Opening.IndexOf(c);
        if (k >= 0)
            return Closing[k];
        k = Closing.IndexOf(c);
        return k >= 0 ? Opening[k] : c;
    }

    // ---------- plain letters from shaped ones ----------

    /// <summary>
    /// Shaped letters as the letters they are: the presentation forms by compatibility (ﻻ is لا), and the forms of the
    /// marks (ﹰ, ﹱ) as the marks alone, without the space or tatweel compatibility gives them.
    /// </summary>
    internal static string Plain(string text)
    {
        if (!text.Any(c => c is >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF'))
            return text;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is >= '\uFE70' and <= '\uFE7F')
                sb.Append(c.ToString().Normalize(NormalizationForm.FormKC).Where(IsMark).Where(m => m != 'ـ').ToArray());
            else if (c is >= '\uFB50' and <= '\uFDFF' or >= '\uFE80' and <= '\uFEFC')
                sb.Append(c.ToString().Normalize(NormalizationForm.FormKC));
            else
                sb.Append(c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    // ---------- characters ----------

    private static IEnumerable<string> Words(string text) => text.Split([' ', '\t', '\u00A0'], StringSplitOptions.RemoveEmptyEntries);

    private static bool IsArabicLetter(char c) =>
        c is >= '\u0620' and <= '\u063F' or >= '\u0641' and <= '\u064A' or >= '\u066E' and <= '\u06D3' or '\u06D5' or >= '\u06FA' and <= '\u06FF'
            or >= '\uFB50' and <= '\uFDFF' or >= '\uFE80' and <= '\uFEFC' or '\u0621';

    private static bool IsMark(char c) =>
        CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark && c is >= '\u0610' and <= '\u06ED' || c == 'ـ' || c is >= '\uFE70' and <= '\uFE7F';

    private static bool IsLatin(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '\u00C0' and <= '\u024F';

    [GeneratedRegex("(\r\n|\n|\r)")]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"(?<=\S) (?=\S)")]
    private static partial Regex SingleGap();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex WideGap();
}
