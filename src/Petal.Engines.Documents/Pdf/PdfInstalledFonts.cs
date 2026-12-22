using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// The letters a ligature glyph joins, from the same font installed on this PC. Programs that subset a font into a PDF
/// leave out its GSUB table, the one place that says which letters a ligature (Arial's "الله") stands for; Edge also
/// keeps the font's glyph numbers, so where the embedded font and the installed one agree glyph for glyph, the installed
/// one's ligatures tell.
/// </summary>
internal static class PdfInstalledFonts
{
    private static readonly Lazy<Dictionary<string, string>> Files = new(Find);
    private static readonly ConcurrentDictionary<string, Font?> Loaded = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Font(Dictionary<int, int> GlyphOf, Dictionary<int, string> Text, Dictionary<int, List<int[]>> Ligatures);

    /// <summary>
    /// The text of the glyphs in <paramref name="wanted"/> that the installed font named <paramref name="postScriptName"/>
    /// draws as ligatures, when the embedded font's characters (<paramref name="embedded"/>, character to glyph) lead to
    /// the same glyphs in it.
    /// </summary>
    public static Dictionary<int, string> Ligatures(string postScriptName, IReadOnlyDictionary<int, int> embedded, IEnumerable<int> wanted)
    {
        var result = new Dictionary<int, string>();
        if (embedded.Count < 10 || Load(postScriptName) is not { } font)
            return result;
        // Same glyph numbers for (nearly) every character the subset kept: the subset kept the numbering.
        int same = embedded.Count(p => font.GlyphOf.TryGetValue(p.Key, out var g) && g == p.Value);
        if (same * 20 < embedded.Count * 19)
            return result;
        foreach (var glyph in wanted)
        {
            if (!font.Ligatures.TryGetValue(glyph, out var ways))
                continue;
            // Of the ways to make it, the one whose letters are most plainly Arabic (Arial's "الله" also comes from Urdu's heh).
            string? best = null;
            int bestScore = int.MinValue;
            foreach (var way in ways)
            {
                var parts = way.Select(g => font.Text.TryGetValue(g, out var t) ? t : null).ToList();
                if (parts.Any(p => p is null))
                    continue;
                var text = string.Concat(parts);
                int score = -text.Count(c => c is > '\u06C0' and <= '\u06FF' or >= '\uFB50' and <= '\uFDFF');
                if (score > bestScore)
                    (best, bestScore) = (text, score);
            }
            if (best is not null)
                result[glyph] = best;
        }
        return result;
    }

    private static Font? Load(string postScriptName) => Loaded.GetOrAdd(postScriptName, name =>
    {
        if (!Files.Value.TryGetValue(name, out var path))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var glyphOf = new Dictionary<int, int>();
            foreach (var (code, glyph) in PdfGlyphText.CharacterMap(bytes))
                glyphOf.TryAdd(code, glyph);
            var text = PdfGlyphText.Glyphs(bytes) is { } glyphs ? new Dictionary<int, string>(glyphs) : [];
            var ligatures = Gsub(bytes);
            return new Font(glyphOf, text, ligatures);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
    });

    /// <summary>The PostScript name of every TrueType and OpenType font installed, for all users and this one.</summary>
    private static Dictionary<string, string> Find()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Fonts),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts"),
        };
        foreach (var folder in folders.Where(Directory.Exists))
        {
            IEnumerable<string> paths;
            try
            {
                paths = Directory.EnumerateFiles(folder).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".ttf" or ".otf").ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var path in paths)
                if (PostScriptName(path) is { } name)
                    files.TryAdd(name, path);
        }
        return files;
    }

    /// <summary>Name 6 of a font's 'name' table, reading only the table directory and that table.</summary>
    private static string? PostScriptName(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
            var head = new byte[12];
            stream.ReadExactly(head);
            int tables = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(4));
            if (tables is 0 or > 200)
                return null;
            var directory = new byte[16 * tables];
            stream.ReadExactly(directory);
            for (int i = 0; i < tables; i++)
            {
                if (Encoding.ASCII.GetString(directory, 16 * i, 4) != "name")
                    continue;
                long offset = BinaryPrimitives.ReadUInt32BigEndian(directory.AsSpan(16 * i + 8));
                int length = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(directory.AsSpan(16 * i + 12)), 1 << 20);
                var table = new byte[length];
                stream.Position = offset;
                stream.ReadExactly(table);
                int count = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(2));
                int strings = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4));
                for (int r = 0; r < count; r++)
                {
                    var record = table.AsSpan(6 + 12 * r);
                    int platform = BinaryPrimitives.ReadUInt16BigEndian(record);
                    int id = BinaryPrimitives.ReadUInt16BigEndian(record[6..]);
                    int size = BinaryPrimitives.ReadUInt16BigEndian(record[8..]);
                    int at = strings + BinaryPrimitives.ReadUInt16BigEndian(record[10..]);
                    if (id != 6 || at + size > table.Length)
                        continue;
                    return platform is 0 or 3 ? Encoding.BigEndianUnicode.GetString(table, at, size) : Encoding.ASCII.GetString(table, at, size);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // Not a font that can be read: left out.
        }
        return null;
    }

    /// <summary>Every ligature of the font's GSUB table (lookup type 4, also inside extensions): its glyph and the glyphs it joins.</summary>
    internal static Dictionary<int, List<int[]>> Gsub(byte[] font)
    {
        var ligatures = new Dictionary<int, List<int[]>>();
        if (PdfGlyphText.TableOf(font, "GSUB") is not { } gsub)
            return ligatures;
        var t = font.AsSpan(gsub.Offset, gsub.Length);
        int lookupList = BinaryPrimitives.ReadUInt16BigEndian(t[8..]);
        int lookups = BinaryPrimitives.ReadUInt16BigEndian(t[lookupList..]);
        for (int l = 0; l < lookups; l++)
        {
            int lookup = lookupList + BinaryPrimitives.ReadUInt16BigEndian(t[(lookupList + 2 + 2 * l)..]);
            int type = BinaryPrimitives.ReadUInt16BigEndian(t[lookup..]);
            int subtables = BinaryPrimitives.ReadUInt16BigEndian(t[(lookup + 4)..]);
            for (int s = 0; s < subtables; s++)
            {
                int subtable = lookup + BinaryPrimitives.ReadUInt16BigEndian(t[(lookup + 6 + 2 * s)..]);
                int kind = type;
                if (type == 7)
                {
                    kind = BinaryPrimitives.ReadUInt16BigEndian(t[(subtable + 2)..]);
                    subtable += (int)BinaryPrimitives.ReadUInt32BigEndian(t[(subtable + 4)..]);
                }
                if (kind == 4)
                    Ligature(t, subtable, ligatures);
            }
        }
        return ligatures;
    }

    private static void Ligature(ReadOnlySpan<byte> t, int at, Dictionary<int, List<int[]>> ligatures)
    {
        if (BinaryPrimitives.ReadUInt16BigEndian(t[at..]) != 1)
            return;
        var firsts = Coverage(t, at + BinaryPrimitives.ReadUInt16BigEndian(t[(at + 2)..]));
        int sets = BinaryPrimitives.ReadUInt16BigEndian(t[(at + 4)..]);
        for (int i = 0; i < sets && i < firsts.Count; i++)
        {
            int set = at + BinaryPrimitives.ReadUInt16BigEndian(t[(at + 6 + 2 * i)..]);
            int count = BinaryPrimitives.ReadUInt16BigEndian(t[set..]);
            for (int k = 0; k < count; k++)
            {
                int lig = set + BinaryPrimitives.ReadUInt16BigEndian(t[(set + 2 + 2 * k)..]);
                int glyph = BinaryPrimitives.ReadUInt16BigEndian(t[lig..]);
                int parts = BinaryPrimitives.ReadUInt16BigEndian(t[(lig + 2)..]);
                var joined = new int[parts];
                joined[0] = firsts[i];
                for (int p = 1; p < parts; p++)
                    joined[p] = BinaryPrimitives.ReadUInt16BigEndian(t[(lig + 4 + 2 * (p - 1))..]);
                if (!ligatures.TryGetValue(glyph, out var ways))
                    ligatures[glyph] = ways = [];
                ways.Add(joined);
            }
        }
    }

    private static List<int> Coverage(ReadOnlySpan<byte> t, int at)
    {
        var glyphs = new List<int>();
        int format = BinaryPrimitives.ReadUInt16BigEndian(t[at..]);
        int count = BinaryPrimitives.ReadUInt16BigEndian(t[(at + 2)..]);
        if (format == 1)
            for (int i = 0; i < count; i++)
                glyphs.Add(BinaryPrimitives.ReadUInt16BigEndian(t[(at + 4 + 2 * i)..]));
        else if (format == 2)
            for (int i = 0; i < count; i++)
            {
                var range = t[(at + 4 + 6 * i)..];
                int start = BinaryPrimitives.ReadUInt16BigEndian(range), end = BinaryPrimitives.ReadUInt16BigEndian(range[2..]);
                for (int g = start; g <= end && end - start < 0x10000; g++)
                    glyphs.Add(g);
            }
        return glyphs;
    }
}
