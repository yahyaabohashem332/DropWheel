using System.Globalization;
using System.Text.RegularExpressions;
using Petal.Engines.Documents.Text;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// The order a line's words are read in. A right-to-left line is read from the right, but the Latin words and numbers in it
/// still read from the left, and a left-to-right line may hold an Arabic phrase that reads from the right. The page shows words
/// as the bidirectional algorithm laid them out; this undoes that. Words keep their places; only their order, a few signs at
/// their edges, and whether a space comes before each are worked out here.
/// </summary>
internal static partial class PdfReadingOrder
{
    /// <summary>Punctuation that ends a stretch of Latin words or a number in a right-to-left line, which shows on its left.</summary>
    private const string Trailing = ".,:;!?%٪،؛؟";

    /// <summary>A letter or mark of a right-to-left script; Arabic punctuation and digits don't make a word right-to-left.</summary>
    public static bool IsRtlLetter(char c) =>
        Bidi.IsRtlChar(c) && (char.IsLetter(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark);

    public static bool HasRtlLetter(string text) => text.Any(IsRtlLetter);

    /// <summary>A line reads right to left when more of its words are in a right-to-left script than in a left-to-right one.</summary>
    public static bool IsRightToLeft(IReadOnlyList<PdfWord> words)
    {
        int rtl = 0, ltr = 0, rtlLetters = 0, ltrLetters = 0;
        foreach (var word in words)
        {
            if (word.IsRtl)
            {
                rtl++;
                rtlLetters += word.Text.Count(Bidi.IsRtlChar);
            }
            else if (word.Text.Any(char.IsLetter))
            {
                ltr++;
                ltrLetters += word.Text.Count(char.IsLetter);
            }
        }
        // Numbers and signs take no side.
        return rtl > ltr || rtl > 0 && rtl == ltr && rtlLetters >= ltrLetters;
    }

    /// <summary>The words in reading order. Words of one direction only are returned as they are, sorted.</summary>
    public static List<PdfWord> Order(List<PdfWord> words, bool rtl)
    {
        if (rtl && words.All(w => HasRtlLetter(w.Text)))
            return words.OrderByDescending(w => w.Right).ToList();
        if (!rtl && !words.Any(w => w.IsRtl))
            return words.OrderBy(w => w.Left).ToList();
        var visual = words.OrderBy(w => w.Left).ToList();
        var result = new List<PdfWord>(words.Count + 2);
        bool Gap(int k) => k >= 0 && k + 1 < visual.Count &&
                           visual[k + 1].Left - visual[k].Right > 0.1 * Math.Min(visual[k].FontSize, visual[k + 1].FontSize);
        bool Latin(int k) => !visual[k].IsRtl && visual[k].Text.Any(char.IsLetter);

        if (rtl)
        {
            RightToLeft(visual, 0, visual.Count - 1, null, lineStart: true, Gap, result);
            return result;
        }
        for (int k = 0; k < visual.Count;)
        {
            if (!HasRtlLetter(visual[k].Text))
            {
                result.Add(visual[k] with { SpaceBefore = k == 0 ? null : Gap(k - 1) });
                k++;
                continue;
            }
            // An Arabic phrase: from this word to the last right-to-left word before the next Latin one.
            int end = k;
            for (int j = k + 1; j < visual.Count && !Latin(j); j++)
                if (HasRtlLetter(visual[j].Text))
                    end = j;
            RightToLeft(visual, k, end, k == 0 ? null : Gap(k - 1), lineStart: false, Gap, result);
            k = end + 1;
        }
        return result;
    }

    /// <summary>Words <paramref name="lo"/> to <paramref name="hi"/> (in order from the left) read from the right.</summary>
    private static void RightToLeft(List<PdfWord> visual, int lo, int hi, bool? firstSpace, bool lineStart, Func<int, bool> gap, List<PdfWord> result)
    {
        bool first = true;
        bool? Space(int right)
        {
            var space = first ? firstSpace : gap(right);
            first = false;
            return space;
        }
        for (int k = hi; k >= lo;)
        {
            if (HasRtlLetter(visual[k].Text))
            {
                result.Add(visual[k] with { SpaceBefore = Space(k) });
                k--;
                continue;
            }
            // Words with no right-to-left letters, from k leftwards.
            int start = k;
            while (start - 1 >= lo && !HasRtlLetter(visual[start - 1].Text))
                start--;
            // A list's number or bullet at the start of the line stays first.
            int right = k;
            if (lineStart && k == hi && right > start && IsMarker(visual[right].Text))
            {
                result.Add(Fixed(visual[right]) with { SpaceBefore = Space(right) });
                right--;
            }
            // Signs alone at either end of the stretch read from the right like the words around them.
            while (right >= start && !visual[right].Text.Any(char.IsLetterOrDigit))
            {
                result.Add(visual[right] with { SpaceBefore = Space(right) });
                right--;
            }
            var tail = new List<PdfWord>();
            int left = start;
            while (left <= right && !visual[left].Text.Any(char.IsLetterOrDigit))
            {
                tail.Insert(0, visual[left]);
                left++;
            }
            if (left <= right)
                Stretch(visual, left, right, Space(right), gap, result);
            foreach (var sign in tail)
                result.Add(sign with { SpaceBefore = Space(visual.IndexOf(sign)) });
            k = start - 1;
        }
    }

    /// <summary>
    /// A stretch of Latin words or numbers in a right-to-left line. Latin words read from the left. Numbers alone read from the
    /// left only when the page shows them so, as a phone number's leading plus or zero tells; otherwise they were laid out
    /// one by one from the right, as a range or a date is in Arabic text.
    /// </summary>
    private static void Stretch(List<PdfWord> visual, int left, int right, bool? space, Func<int, bool> gap, List<PdfWord> result)
    {
        bool latin = Enumerable.Range(left, right - left + 1).Any(k => visual[k].Text.Any(char.IsLetter));
        string first = visual[left].Text, last = visual[right].Text;
        static bool Zero(string text) => text.Length > 0 && char.IsDigit(text[0]) && char.GetNumericValue(text[0]) == 0;
        bool fromLeft = latin || left < right && (first.StartsWith('+') || first.StartsWith('(') || Zero(first))
                                              && !(last.StartsWith('+') || Zero(last) || last.EndsWith('+'));
        if (!fromLeft)
        {
            for (int k = right; k >= left; k--)
                result.Add(Fixed(visual[k]) with { SpaceBefore = k == right ? space : gap(k) });
            return;
        }
        // A full stop or comma after the stretch shows at its left end, stuck to its first word.
        var head = visual[left];
        string? sign = null;
        if (head.Text.Length > 1 && Trailing.Contains(head.Text[0]) && char.IsLetterOrDigit(head.Text[1]) || head.Text.Length > 2 && Trailing.Contains(head.Text[0]) && head.Text[1] == '+')
        {
            sign = head.Text[..1];
            head = head with { Text = head.Text[1..] };
            if (left == right)
            {
                result.Add(head with { Text = head.Text + sign, SpaceBefore = space });
                return;
            }
        }
        for (int k = left; k <= right; k++)
            result.Add((k == left ? head : visual[k]) with { SpaceBefore = k == left ? space : gap(k - 1) });
        if (sign is not null)
            result.Add(visual[left] with { Text = sign, SpaceBefore = false });
    }

    /// <summary>
    /// A number or sign as the page showed it in right-to-left text, turned back: ".5" was "5.", "90+" was "+90", "%25"
    /// was "25%", "10-5" was "5-10", "4567-123-0532" was "0532-123-4567" (see <see cref="Numbers"/>).
    /// </summary>
    private static PdfWord Fixed(PdfWord word) =>
        word.Text.Any(char.IsLetter) ? word : word with { Text = Numbers(word.Text, word.SlashSeparates) };

    /// <summary>
    /// Numbers and signs as the bidirectional algorithm laid them out after an Arabic letter, read back. There digits are
    /// Arabic numbers, which only common separators join (a comma, a full stop, a colon; a slash too, except in Word,
    /// which keeps the rule from before Unicode 6.3), so "5-10" shows as "10-5" and "15/11/2026" from Word as
    /// "2026/11/15": each number reads from the left and the numbers and the signs between them from the right.
    /// </summary>
    /// <param name="visual">The word's characters from the left, as shown.</param>
    internal static string Numbers(string visual, bool slashSeparates)
    {
        var parts = NumberParts(visual, slashSeparates).Select(p => visual.Substring(p.Start, p.Length)).ToList();
        parts.Reverse();
        return string.Concat(parts);
    }

    /// <summary>The numbers (with what joins them) and the signs of <paramref name="visual"/>, from the left.</summary>
    internal static List<(int Start, int Length)> NumberParts(string visual, bool slashSeparates)
    {
        var parts = new List<(int, int)>();
        for (int i = 0; i < visual.Length;)
        {
            int start = i;
            // A sign before a number at the start stays with it ("+90"): the algorithm puts it after, so the page
            // that shows it before (Word, a scan read by OCR) wrote the number from the left.
            if (i == 0 && visual.Length > 1 && visual[0] is '+' or '-' or '\u2212' && char.IsDigit(visual[1]))
                i++;
            if (i < visual.Length && char.IsDigit(visual[i]))
            {
                i++;
                while (i < visual.Length && (char.IsDigit(visual[i])
                       || Joins(visual[i], slashSeparates) && i + 1 < visual.Length && char.IsDigit(visual[i + 1]) && char.IsDigit(visual[i - 1])))
                    i++;
            }
            else
                i++;
            parts.Add((start, i - start));
        }
        return parts;
    }

    private static bool Joins(char c, bool slashSeparates) => c is ',' or '.' or ':' or '\u060C' or '\u066B' or '\u066C' or '\u00A0' || c == '/' && !slashSeparates;

    private static bool IsMarker(string text) => Marker().IsMatch(text);

    [GeneratedRegex(@"^(\(?\d{1,3}[.)]|[.]\d{1,3})$")]
    private static partial Regex Marker();

}
