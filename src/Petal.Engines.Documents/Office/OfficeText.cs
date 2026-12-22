using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Petal.Engines.Documents.Office;

/// <summary>
/// The words a Word, Excel or PowerPoint file holds, a paragraph, cell or shared string a line, read from its parts as they
/// are: the body, headers and footers, notes, comments and tracked insertions and deletions alike, since a file sent on
/// holds them all. For looking through, not for showing.
/// </summary>
public static class OfficeText
{
    /// <summary>The most text read from one file, so a huge sheet can't hold the check up.</summary>
    private const int Most = 4_000_000;

    public static IReadOnlyList<string> Lines(string path)
    {
        var lines = new List<string>();
        int total = 0;
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries.Where(e => Holds(e.FullName)).OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            XDocument xml;
            try
            {
                using var stream = entry.Open();
                xml = XDocument.Load(stream, LoadOptions.None);
            }
            catch (XmlException)
            {
                continue;
            }
            foreach (var block in xml.Descendants().Where(e => e.Name.LocalName is "p" or "si" or "is" or "comment" or "threadedComment" && !e.Ancestors().Any(a => a.Name.LocalName is "p" or "si" or "is" or "comment" or "threadedComment")))
            {
                // A threaded comment's words are its text element's own.
                var text = block.Name.LocalName == "threadedComment" ? string.Concat(block.Elements().Where(t => t.Name.LocalName == "text").Select(t => t.Value)) : string.Concat(block.Descendants().Where(t => t.Name.LocalName is "t" or "delText" or "instrText").Select(t => t.Value));
                if (text.Length == 0)
                    continue;
                lines.Add(text);
                total += text.Length;
                if (total > Most)
                    return lines;
            }
        }
        return lines;
    }

    /// <summary>The parts that hold words people wrote.</summary>
    private static bool Holds(string name)
    {
        name = name.ToLowerInvariant();
        if (!name.EndsWith(".xml", StringComparison.Ordinal))
            return false;
        return name.StartsWith("word/", StringComparison.Ordinal) && Path.GetFileName(name) is var file
                && (file == "document.xml" || file.StartsWith("header", StringComparison.Ordinal) || file.StartsWith("footer", StringComparison.Ordinal)
                    || file is "footnotes.xml" or "endnotes.xml" or "comments.xml")
            || name == "xl/sharedstrings.xml" || name.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal) || name.StartsWith("xl/comments", StringComparison.Ordinal)
            || name.StartsWith("xl/threadedcomments/", StringComparison.Ordinal)
            || name.StartsWith("ppt/slides/slide", StringComparison.Ordinal) || name.StartsWith("ppt/notesslides/", StringComparison.Ordinal)
            || name.StartsWith("ppt/comments/", StringComparison.Ordinal);
    }
}
