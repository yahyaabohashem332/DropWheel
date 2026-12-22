using System.Buffers.Binary;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// Text for fonts a PDF gives no ToUnicode map: some programs leave it out, and a reader then has only glyph numbers
/// ("ϡΎόϟ" for an Arabic word). A font embedded with its own character map still says which character each glyph
/// draws, Arabic's joined forms included (as presentation forms), so the map is read backwards.
/// </summary>
internal static class PdfGlyphText
{
    /// <summary>
    /// For each font (by its name as written, subset prefix and all) whose codes are glyph numbers (Identity-H, with a
    /// TrueType or OpenType program embedded): what to put for a letter as it is read, by the font's own character map.
    /// With no ToUnicode a letter is read as its code, and every code is given; with a ToUnicode, only characters the
    /// font can't draw at all, where the rest of the map agrees with the font (MuPDF's map sends lam to "Ǆ"). Empty when
    /// there is nothing to mend, or the file can't be read this way.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Read(byte[] pdf)
    {
        var found = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import);
            var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            foreach (var page in document.Pages)
                Fonts(page.Elements.GetDictionary("/Resources"), found, refused, seen, 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A file PDFsharp can't open (a password, damage) is read as it is.
        }
        foreach (var name in refused)
            found.Remove(name);
        return found;
    }

    private static void Fonts(PdfDictionary? resources, Dictionary<string, IReadOnlyDictionary<string, string>> found, HashSet<string> refused,
        HashSet<PdfDictionary> seen, int depth)
    {
        if (resources is null || depth > 8 || !seen.Add(resources))
            return;
        if (resources.Elements.GetDictionary("/Font") is { } fonts)
            foreach (var key in fonts.Elements.Keys)
                if (fonts.Elements.GetDictionary(key) is { } font && seen.Add(font))
                    Font(font, found, refused);
        // Forms drawn on the page have resources of their own.
        if (resources.Elements.GetDictionary("/XObject") is { } objects)
            foreach (var key in objects.Elements.Keys)
                if (objects.Elements.GetDictionary(key) is { } form && form.Elements.GetName("/Subtype") == "/Form")
                    Fonts(form.Elements.GetDictionary("/Resources"), found, refused, seen, depth + 1);
    }

    private static PdfItem? Resolved(PdfItem? item) => item is PdfReference reference ? reference.Value : item;

    private static void Font(PdfDictionary font, Dictionary<string, IReadOnlyDictionary<string, string>> found, HashSet<string> refused)
    {
        if (font.Elements.GetName("/Subtype") != "/Type0" || font.Elements.GetName("/Encoding") is not ("/Identity-H" or "/Identity-V"))
            return;
        if (Resolved(font.Elements["/DescendantFonts"]) is not PdfArray { Elements.Count: > 0 } descendants || Resolved(descendants.Elements[0]) is not PdfDictionary cid)
            return;
        var names = new List<string>();
        foreach (var name in new[] { font.Elements.GetName("/BaseFont"), cid.Elements.GetName("/BaseFont") })
            if (name is { Length: > 1 })
                names.Add(name[1..]);
        var descriptor = cid.Elements.GetDictionary("/FontDescriptor");
        PdfDictionary.PdfStream? program = null;
        if (cid.Elements.GetName("/Subtype") == "/CIDFontType2")
            program = descriptor?.Elements.GetDictionary("/FontFile2")?.Stream;
        else if (descriptor?.Elements.GetDictionary("/FontFile3") is { } file3 && file3.Elements.GetName("/Subtype") == "/OpenType")
            program = file3.Stream;
        if (program is null || names.Count == 0)
            return;
        Func<int, int>? glyphOf = c => c;
        int codes = -1;
        if (Resolved(cid.Elements["/CIDToGIDMap"]) is PdfDictionary { Stream: { } map })
        {
            var bytes = Bytes(map);
            glyphOf = bytes is null ? null : c => 2 * c + 1 < bytes.Length ? bytes[2 * c] << 8 | bytes[2 * c + 1] : 0;
            codes = bytes is null ? 0 : bytes.Length / 2;
        }
        else if (cid.Elements.ContainsKey("/CIDToGIDMap") && cid.Elements.GetName("/CIDToGIDMap") != "/Identity")
            glyphOf = null;
        if (glyphOf is null || Bytes(program) is not { } fontBytes || Glyphs(fontBytes) is not { Count: > 0 } known)
            return;
        var glyphs = WithLigatures(names[0], fontBytes, known);
        if (codes < 0)
            codes = GlyphCount(fontBytes);
        codes = Math.Min(codes, 0x10000);

        Dictionary<string, string>? mend;
        if (Resolved(font.Elements["/ToUnicode"]) is PdfDictionary { Stream: { } toUnicode })
            mend = Bytes(toUnicode) is { } cmap ? Mend(ToUnicode(cmap), glyphs, glyphOf, Drawable(fontBytes), codes) : null;
        else
        {
            mend = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int c = 1; c < codes; c++)
                if (c is < 0xD800 or > 0xDFFF && glyphOf(c) != 0)
                    mend[((char)c).ToString()] = glyphs.TryGetValue(glyphOf(c), out var text) ? text : Unknown;
        }
        if (mend is not { Count: > 0 })
            return;
        foreach (var name in names.Distinct())
        {
            // The same name for fonts mended differently: which one a letter came from can't be told.
            if (found.TryGetValue(name, out var had) && !had.OrderBy(p => p.Key).SequenceEqual(mend.OrderBy(p => p.Key)))
                refused.Add(name);
            found[name] = mend;
        }
    }

    private static byte[]? Bytes(PdfDictionary.PdfStream stream)
    {
        try
        {
            return stream.UnfilteredValue;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// What a ToUnicode map put for characters the font can't draw, as the font says: kept only when four in five of the
    /// map's entries the font can draw agree with it (so codes are surely glyph numbers), and each such character always
    /// stands for the same thing.
    /// </summary>
    internal static Dictionary<string, string>? Mend(IReadOnlyDictionary<int, string> map, IReadOnlyDictionary<int, string> glyphs, Func<int, int> glyphOf, ISet<int> drawable, int codes)
    {
        int checkedCount = 0, agree = 0;
        var mend = new Dictionary<string, string>(StringComparer.Ordinal);
        var mixed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (code, text) in map)
        {
            if (!glyphs.TryGetValue(glyphOf(code), out var drawn))
                continue;
            // A glyph the map gives nothing for (Edge's "الله" is U+0000) is read as that nothing.
            if (text.Length == 0 || text == "\0")
            {
                if (mend.TryGetValue("\0", out var before) && before != drawn)
                    mixed.Add("\0");
                mend["\0"] = drawn;
                continue;
            }
            var first = char.ConvertToUtf32(text, 0);
            if (drawable.Contains(first) || char.IsWhiteSpace(text, 0) || first == 0)
            {
                checkedCount++;
                if (Plain(text) == drawn)
                    agree++;
                continue;
            }
            if (text == drawn)
                continue;
            if (mend.TryGetValue(text, out var had) && had != drawn)
                mixed.Add(text);
            mend[text] = drawn;
        }
        // Codes the map leaves out (the forms shaping put in place of the plain ones) are read as the code itself.
        var given = new HashSet<string>(map.Values, StringComparer.Ordinal);
        for (int code = 1; code < codes; code++)
        {
            if (map.ContainsKey(code) || code is >= 0xD800 and <= 0xDFFF || glyphOf(code) == 0)
                continue;
            var drawn = glyphs.TryGetValue(glyphOf(code), out var text) ? text : Unknown;
            var read = ((char)code).ToString();
            if (given.Contains(read))
                continue;
            if (mend.TryGetValue(read, out var had) && had != drawn)
                mixed.Add(read);
            mend[read] = drawn;
        }
        foreach (var text in mixed)
            mend.Remove(text);
        return checkedCount >= 10 && agree * 5 >= checkedCount * 4 && mend.Count > 0 ? mend : null;
    }

    /// <summary>
    /// What is put for a glyph neither the font's map nor its name explains: <see cref="PdfArabicLetters"/> makes it the
    /// alef of a lam-alef where it rides on a lam, and leaves it out elsewhere, rather than show a wrong letter.
    /// </summary>
    internal const string Unknown = "\uFFFC";

    /// <summary>
    /// <paramref name="known"/> and the ligatures among the font's other glyphs, from the same font installed on this PC
    /// (<see cref="PdfInstalledFonts"/>).
    /// </summary>
    private static IReadOnlyDictionary<int, string> WithLigatures(string name, byte[] font, IReadOnlyDictionary<int, string> known)
    {
        int count = GlyphCount(font);
        if (count <= known.Count)
            return known;
        var plus = PdfInstalledFonts.Ligatures(name.Contains('+') && name.IndexOf('+') == 6 ? name[7..] : name,
            CharacterMap(font).GroupBy(p => p.Code).ToDictionary(g => g.Key, g => g.First().Glyph),
            Enumerable.Range(1, count - 1).Where(g => !known.ContainsKey(g)));
        if (plus.Count == 0)
            return known;
        var all = new Dictionary<int, string>(known);
        foreach (var (glyph, text) in plus)
            all[glyph] = Plain(text);
        return all;
    }

    /// <summary>Every (character, glyph) of the font's Unicode character maps.</summary>
    internal static List<(int Code, int Glyph)> CharacterMap(byte[] font)
    {
        try
        {
            return Table(font, "cmap") is { } cmap ? Characters(font.AsSpan(cmap.Offset, cmap.Length)) : [];
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return [];
        }
    }

    internal static (int Offset, int Length)? TableOf(byte[] font, string tag)
    {
        try
        {
            return Table(font, tag);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>How many glyphs the font has ('maxp').</summary>
    private static int GlyphCount(byte[] font)
    {
        try
        {
            return Table(font, "maxp") is { } maxp ? BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(maxp.Offset + 4)) : 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return 0;
        }
    }

    /// <summary>A ToUnicode CMap's codes and text: bfchar and bfrange, both forms of range.</summary>
    internal static Dictionary<int, string> ToUnicode(byte[] cmap)
    {
        var map = new Dictionary<int, string>();
        var tokens = Tokens(Encoding.Latin1.GetString(cmap)).ToList();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] == "beginbfchar")
            {
                for (i++; i + 1 < tokens.Count && tokens[i] != "endbfchar"; i += 2)
                    if (Hex(tokens[i]) is { } code && Text(tokens[i + 1]) is { } text)
                        map[Code(code)] = text;
            }
            else if (tokens[i] == "beginbfrange")
            {
                for (i++; i + 2 < tokens.Count && tokens[i] != "endbfrange"; )
                {
                    var lo = Hex(tokens[i]);
                    var hi = Hex(tokens[i + 1]);
                    if (tokens[i + 2] == "[")
                    {
                        int at = i + 3, n = 0;
                        for (; at < tokens.Count && tokens[at] != "]"; at++, n++)
                            if (lo is not null && Text(tokens[at]) is { } text)
                                map[Code(lo) + n] = text;
                        i = at + 1;
                        continue;
                    }
                    if (lo is not null && hi is not null && Hex(tokens[i + 2]) is { Length: > 0 } start)
                    {
                        int from = Code(lo), to = Math.Min(Code(hi), from + 0xFFFF);
                        for (int c = from; c <= to; c++)
                        {
                            // The last byte counts up, as the specification says.
                            var bytes = (byte[])start.Clone();
                            int last = bytes[^1] + (c - from);
                            if (last > 0xFF)
                                break;
                            bytes[^1] = (byte)last;
                            map[c] = Encoding.BigEndianUnicode.GetString(bytes);
                        }
                    }
                    i += 3;
                }
            }
        }
        return map;
    }

    private static int Code(byte[] bytes) => bytes.Aggregate(0, (n, b) => n << 8 | b);

    private static string? Text(string token) => Hex(token) is { Length: > 0 } bytes ? Encoding.BigEndianUnicode.GetString(bytes) : null;

    private static byte[]? Hex(string token)
    {
        if (token.Length < 2 || token[0] != '<' || token[^1] != '>')
            return null;
        var digits = new string(token[1..^1].Where(Uri.IsHexDigit).ToArray());
        if (digits.Length % 2 == 1)
            digits += "0";
        try
        {
            return Convert.FromHexString(digits);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Tokens(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
                i++;
            else if (c == '%')
                while (i < text.Length && text[i] is not ('\n' or '\r'))
                    i++;
            else if (c == '<' && i + 1 < text.Length && text[i + 1] != '<')
            {
                int end = text.IndexOf('>', i);
                if (end < 0)
                    yield break;
                yield return text[i..(end + 1)];
                i = end + 1;
            }
            else if (c is '[' or ']')
            {
                yield return c.ToString();
                i++;
            }
            else
            {
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('[' or ']' or '<' or '%'))
                    i++;
                if (i == start)
                    i++;
                yield return text[start..i];
            }
        }
    }

    /// <summary>Every character the font's Unicode maps hold.</summary>
    internal static ISet<int> Drawable(byte[] font)
    {
        try
        {
            return Table(font, "cmap") is { } cmap ? Characters(font.AsSpan(cmap.Offset, cmap.Length)).Where(p => p.Glyph != 0).Select(p => p.Code).ToHashSet() : new HashSet<int>();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return new HashSet<int>();
        }
    }

    /// <summary>
    /// What each glyph of a TrueType or OpenType program draws, from its Unicode character map read backwards. A glyph
    /// that more than one character shows (an alef and its isolated form) is the plain character; one only a
    /// presentation form shows is that form's letters ("لا" for the lam-alef ligature).
    /// </summary>
    internal static IReadOnlyDictionary<int, string>? Glyphs(byte[] font)
    {
        try
        {
            if (Table(font, "cmap") is not { } cmap)
                return null;
            var byGlyph = new Dictionary<int, int>();
            foreach (var (code, glyph) in Characters(font.AsSpan(cmap.Offset, cmap.Length)))
            {
                if (glyph == 0 || code is < 0x20 or > 0x10FFFF or >= 0xD800 and <= 0xDFFF)
                    continue;
                if (!byGlyph.TryGetValue(glyph, out var had) || Better(code, had))
                    byGlyph[glyph] = code;
            }
            var text = new Dictionary<int, string>(byGlyph.Count);
            foreach (var (glyph, code) in byGlyph)
                text[glyph] = Plain(char.ConvertFromUtf32(code));
            // Glyphs no character leads to (the forms shaping picks: "uni0644.init", "lam_alef") by their names.
            foreach (var (glyph, name) in Names(font))
                if (!text.ContainsKey(glyph) && FromName(name) is { } named)
                    text[glyph] = named;
            return text;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text a glyph name stands for, by the Adobe Glyph List's rules for "uniXXXX" (any number of them), "uXXXX[XX]",
    /// joined by "_" for a ligature, with what follows a full stop left out ("uni0644.init" is "ل"). Other names (the
    /// list's own, "lam_alef") aren't guessed.
    /// </summary>
    internal static string? FromName(string name)
    {
        var dot = name.IndexOf('.');
        if (dot == 0)
            return null;
        if (dot > 0)
            name = name[..dot];
        var text = new StringBuilder();
        foreach (var part in name.Split('_'))
        {
            if (part.StartsWith("uni", StringComparison.Ordinal) && part.Length >= 7 && (part.Length - 3) % 4 == 0)
            {
                for (int i = 3; i < part.Length; i += 4)
                {
                    if (!int.TryParse(part.AsSpan(i, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var c) || c is >= 0xD800 and <= 0xDFFF)
                        return null;
                    text.Append((char)c);
                }
            }
            else if (part.Length is >= 5 and <= 7 && part[0] == 'u'
                && int.TryParse(part.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var code)
                && code is <= 0x10FFFF and (< 0xD800 or > 0xDFFF))
                text.Append(char.ConvertFromUtf32(code));
            else
                return null;
        }
        var result = text.ToString();
        return result.Length == 0 || result.Any(char.IsControl) ? null : Plain(result);
    }

    /// <summary>Glyph names: a TrueType 'post' table of format 2, or a CFF program's charset (custom names only).</summary>
    private static IEnumerable<(int Glyph, string Name)> Names(byte[] font)
    {
        var names = new List<(int, string)>();
        try
        {
            if (Table(font, "post") is { } post && BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(post.Offset)) == 0x00020000)
                PostNames(font.AsSpan(post.Offset, post.Length), names);
            else if (Table(font, "CFF ") is { } cff)
                CffNames(font.AsSpan(cff.Offset, cff.Length), names);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // Names are a help, not needed.
        }
        return names;
    }

    private static void PostNames(ReadOnlySpan<byte> post, List<(int, string)> names)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(post[32..]);
        var indexes = new int[count];
        for (int g = 0; g < count; g++)
            indexes[g] = BinaryPrimitives.ReadUInt16BigEndian(post[(34 + 2 * g)..]);
        var strings = new List<string>();
        for (int at = 34 + 2 * count; at < post.Length; )
        {
            int length = post[at];
            if (at + 1 + length > post.Length)
                break;
            strings.Add(Encoding.ASCII.GetString(post.Slice(at + 1, length)));
            at += 1 + length;
        }
        // Indexes under 258 are the standard Macintosh names, all Latin.
        for (int g = 0; g < count; g++)
            if (indexes[g] >= 258 && indexes[g] - 258 < strings.Count)
                names.Add((g, strings[indexes[g] - 258]));
    }

    private static void CffNames(ReadOnlySpan<byte> cff, List<(int, string)> names)
    {
        int at = cff[2];
        at = SkipIndex(cff, at); // names
        var topDict = Index(cff, at, out at);
        var strings = Index(cff, at, out _);
        if (topDict.Count == 0)
            return;
        var top = cff.Slice(topDict[0].Offset, topDict[0].Length);
        int? charset = null, charStrings = null;
        bool cid = false;
        var operands = new List<double>();
        for (int i = 0; i < top.Length; )
        {
            int b = top[i];
            if (b <= 21)
            {
                int op = b == 12 ? 1200 + top[++i] : b;
                i++;
                if (op == 15 && operands.Count > 0)
                    charset = (int)operands[^1];
                else if (op == 17 && operands.Count > 0)
                    charStrings = (int)operands[^1];
                else if (op == 1230)
                    cid = true;
                operands.Clear();
            }
            else
                operands.Add(Operand(top, ref i));
        }
        // A CID-keyed program's charset names CIDs, not glyphs; and without a charset every name is standard.
        if (cid || charset is not > 2 || charStrings is not { } glyphsAt)
            return;
        int glyphs = BinaryPrimitives.ReadUInt16BigEndian(cff[glyphsAt..]);
        var sids = new List<int> { 0 };
        int c = charset.Value, format = cff[c++];
        if (format == 0)
            for (int g = 1; g < glyphs; g++, c += 2)
                sids.Add(BinaryPrimitives.ReadUInt16BigEndian(cff[c..]));
        else
            while (sids.Count < glyphs)
            {
                int first = BinaryPrimitives.ReadUInt16BigEndian(cff[c..]);
                int left = format == 1 ? cff[c + 2] : BinaryPrimitives.ReadUInt16BigEndian(cff[(c + 2)..]);
                c += format == 1 ? 3 : 4;
                for (int n = 0; n <= left && sids.Count < glyphs; n++)
                    sids.Add(first + n);
            }
        for (int g = 1; g < sids.Count; g++)
            if (sids[g] >= 391 && sids[g] - 391 < strings.Count)
                names.Add((g, Encoding.ASCII.GetString(cff.Slice(strings[sids[g] - 391].Offset, strings[sids[g] - 391].Length))));
    }

    private static double Operand(ReadOnlySpan<byte> dict, ref int i)
    {
        int b = dict[i];
        if (b is >= 32 and <= 246) { i++; return b - 139; }
        if (b is >= 247 and <= 250) { i += 2; return (b - 247) * 256 + dict[i - 1] + 108; }
        if (b is >= 251 and <= 254) { i += 2; return -(b - 251) * 256 - dict[i - 1] - 108; }
        if (b == 28) { i += 3; return BinaryPrimitives.ReadInt16BigEndian(dict[(i - 2)..]); }
        if (b == 29) { i += 5; return BinaryPrimitives.ReadInt32BigEndian(dict[(i - 4)..]); }
        if (b == 30)
        {
            // A real number: nibbles to the end marker; its value isn't needed here.
            for (i++; i < dict.Length; i++)
                if ((dict[i] & 0x0F) == 0x0F || (dict[i] & 0xF0) == 0xF0)
                {
                    i++;
                    break;
                }
            return 0;
        }
        i++;
        return 0;
    }

    private static int SkipIndex(ReadOnlySpan<byte> cff, int at)
    {
        Index(cff, at, out var end);
        return end;
    }

    /// <summary>A CFF INDEX: where each of its items lies in the program.</summary>
    private static List<(int Offset, int Length)> Index(ReadOnlySpan<byte> cff, int at, out int end)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(cff[at..]);
        var items = new List<(int, int)>(count);
        if (count == 0)
        {
            end = at + 2;
            return items;
        }
        int size = cff[at + 2];
        int offsets = at + 3, data = offsets + (count + 1) * size - 1;
        for (int n = 0; n < count; n++)
            items.Add((data + Offset(cff, offsets, size, n), Offset(cff, offsets, size, n + 1) - Offset(cff, offsets, size, n)));
        end = data + Offset(cff, offsets, size, count);
        return items;
    }

    private static int Offset(ReadOnlySpan<byte> cff, int offsets, int size, int n)
    {
        int v = 0;
        for (int k = 0; k < size; k++)
            v = v << 8 | cff[offsets + n * size + k];
        return v;
    }

    /// <summary>A presentation form as its letters (a form of marks as only the marks: "ﱠ" is shadda and fatha); anything else as it is.</summary>
    private static string Plain(string text)
    {
        if (!(text.Length == 1 && text[0] is >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF'))
            return text;
        var plain = text.Normalize(NormalizationForm.FormKC);
        var marks = new string(plain.Where(c => c != ' ' && c != '\u0640').ToArray());
        return marks.Length > 0 && marks.All(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) ? marks : plain;
    }

    /// <summary>Whether <paramref name="code"/> names a glyph better than <paramref name="had"/>: a plain character before a presentation form, Forms-B before Forms-A, a private one last.</summary>
    private static bool Better(int code, int had)
    {
        // Forms-B are the Arabic letters' own; Forms-A, Persian's and Urdu's, share their glyphs (Arial draws ي's middle
        // form and ی's with one glyph), so an Arabic letter is the better guess.
        static int Rank(int c) => c is >= 0xE000 and <= 0xF8FF or >= 0xF0000 ? 4 : c is >= 0xFB50 and <= 0xFDFF ? 3 : c is >= 0xFE70 and <= 0xFEFF ? 2 : 1;
        int a = Rank(code), b = Rank(had);
        return a != b ? a < b : code < had;
    }

    private static (int Offset, int Length)? Table(byte[] font, string tag)
    {
        // A TrueType collection isn't embedded in PDFs; a plain sfnt is.
        int count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (int i = 0; i < count; i++)
        {
            int at = 12 + 16 * i;
            if (Encoding.ASCII.GetString(font, at, 4) != tag)
                continue;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(at + 8));
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(at + 12));
            return offset >= 0 && length > 0 && offset + length <= font.Length ? (offset, length) : null;
        }
        return null;
    }

    /// <summary>Every (character, glyph) of the font's Unicode maps: Windows Unicode (3,1 and 3,10) and Unicode (0,*), formats 4 and 12.</summary>
    private static List<(int Code, int Glyph)> Characters(ReadOnlySpan<byte> cmap)
    {
        var pairs = new List<(int, int)>();
        int tables = BinaryPrimitives.ReadUInt16BigEndian(cmap[2..]);
        for (int i = 0; i < tables; i++)
        {
            int platform = BinaryPrimitives.ReadUInt16BigEndian(cmap[(4 + 8 * i)..]);
            int encoding = BinaryPrimitives.ReadUInt16BigEndian(cmap[(6 + 8 * i)..]);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(cmap[(8 + 8 * i)..]);
            if (!(platform == 3 && encoding is 1 or 10 || platform == 0) || offset >= cmap.Length)
                continue;
            var table = cmap[offset..];
            switch (BinaryPrimitives.ReadUInt16BigEndian(table))
            {
                case 4:
                    Format4(table, pairs);
                    break;
                case 12:
                    Format12(table, pairs);
                    break;
            }
        }
        return pairs;
    }

    private static void Format4(ReadOnlySpan<byte> t, List<(int, int)> pairs)
    {
        int segments = BinaryPrimitives.ReadUInt16BigEndian(t[6..]) / 2;
        int ends = 14, starts = ends + 2 * segments + 2, deltas = starts + 2 * segments, ranges = deltas + 2 * segments;
        for (int s = 0; s < segments; s++)
        {
            int end = BinaryPrimitives.ReadUInt16BigEndian(t[(ends + 2 * s)..]);
            int start = BinaryPrimitives.ReadUInt16BigEndian(t[(starts + 2 * s)..]);
            int delta = BinaryPrimitives.ReadInt16BigEndian(t[(deltas + 2 * s)..]);
            int range = BinaryPrimitives.ReadUInt16BigEndian(t[(ranges + 2 * s)..]);
            if (start > end || start == 0xFFFF)
                continue;
            for (int c = start; c <= end; c++)
            {
                int glyph;
                if (range == 0)
                    glyph = (c + delta) & 0xFFFF;
                else
                {
                    int at = ranges + 2 * s + range + 2 * (c - start);
                    if (at + 2 > t.Length)
                        break;
                    glyph = BinaryPrimitives.ReadUInt16BigEndian(t[at..]);
                    if (glyph != 0)
                        glyph = (glyph + delta) & 0xFFFF;
                }
                pairs.Add((c, glyph));
            }
        }
    }

    private static void Format12(ReadOnlySpan<byte> t, List<(int, int)> pairs)
    {
        long groups = BinaryPrimitives.ReadUInt32BigEndian(t[12..]);
        for (long g = 0; g < groups && 16 + 12 * g + 12 <= t.Length; g++)
        {
            var at = t[(int)(16 + 12 * g)..];
            long start = BinaryPrimitives.ReadUInt32BigEndian(at), end = BinaryPrimitives.ReadUInt32BigEndian(at[4..]);
            long glyph = BinaryPrimitives.ReadUInt32BigEndian(at[8..]);
            // A group over the whole of Unicode is no map; keep to what a font can hold.
            if (end - start > 0x30000)
                continue;
            for (long c = start; c <= end; c++)
                pairs.Add(((int)c, (int)(glyph + c - start)));
        }
    }
}
