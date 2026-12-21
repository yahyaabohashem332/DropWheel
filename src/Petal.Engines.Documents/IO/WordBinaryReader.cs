using System.Buffers.Binary;
using System.Text;
using Petal.Engines.Documents.Model;

namespace Petal.Engines.Documents.IO;

/// <summary>
/// The words of a Word 97–2003 document (.doc, [MS-DOC]) when neither Word nor LibreOffice is there to open it:
/// its paragraphs, line and page breaks and tables, from the main text's pieces; the formatting is not read. Fields
/// give what they show (a page number, a link's words), not their codes; pictures and notes' marks are left out.
/// </summary>
internal static class WordBinaryReader
{
    public static DocModel Read(string path)
    {
        var file = CompoundFile.Open(path);
        var word = file.Read("WordDocument") ?? throw new InvalidDataException("This is not a Word document.");
        if (word.Length < 0x200 || BinaryPrimitives.ReadUInt16LittleEndian(word) != 0xA5EC)
            throw new InvalidDataException("This is not a Word document.");
        var nFib = BinaryPrimitives.ReadUInt16LittleEndian(word.AsSpan(2));
        if (nFib < 0xC1)
            throw new NotSupportedException("This Word document is from before Word 97; open it in Word and save it again.");
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(word.AsSpan(0x0A));
        if ((flags & 0x0100) != 0)
            throw new NotSupportedException("This Word document is protected by a password.");
        var table = file.Read((flags & 0x0200) != 0 ? "1Table" : "0Table") ?? throw new InvalidDataException("The document's table stream is missing.");

        // The FIB's parts have lengths of their own: the count of 16-bit values, then of 32-bit ones, then the pairs.
        int csw = BinaryPrimitives.ReadUInt16LittleEndian(word.AsSpan(32));
        var longs = 34 + csw * 2;
        int cslw = BinaryPrimitives.ReadUInt16LittleEndian(word.AsSpan(longs));
        var lw = longs + 2;
        var ccpText = BinaryPrimitives.ReadInt32LittleEndian(word.AsSpan(lw + 12));
        var pairs = lw + cslw * 4 + 2;
        var fcClx = BinaryPrimitives.ReadUInt32LittleEndian(word.AsSpan(pairs + 33 * 8));
        var lcbClx = BinaryPrimitives.ReadUInt32LittleEndian(word.AsSpan(pairs + 33 * 8 + 4));
        if (lcbClx == 0 || fcClx + lcbClx > table.Length)
            throw new InvalidDataException("The document's text can't be found.");

        var pieces = new List<(int Start, int End, long Fc, bool Ansi)>();
        var text = MainText(word, table.AsSpan((int)fcClx, (int)lcbClx), ccpText, pieces);
        var doc = new DocModel();
        Build(text, doc, RowEnds(word, table, pairs, text, pieces));
        return doc;
    }

    /// <summary>
    /// Where each table row ends, from the paragraph properties of the cell marks (sprmPFTtp): a row's own mark and
    /// an empty cell's are the same character. Null when the properties can't be read; the reader then guesses.
    /// </summary>
    private static HashSet<int>? RowEnds(byte[] word, byte[] table, int pairs, string text, List<(int Start, int End, long Fc, bool Ansi)> pieces)
    {
        try
        {
            var fcBte = BinaryPrimitives.ReadUInt32LittleEndian(word.AsSpan(pairs + 13 * 8));
            var lcbBte = BinaryPrimitives.ReadUInt32LittleEndian(word.AsSpan(pairs + 13 * 8 + 4));
            if (lcbBte < 12 || fcBte + lcbBte > table.Length)
                return null;
            var bte = table.AsSpan((int)fcBte, (int)lcbBte);
            var pages = (bte.Length - 4) / 8;
            var runs = new List<(long From, long To, int Page, int Index)>();
            for (var i = 0; i < pages; i++)
            {
                var pn = (int)(BinaryPrimitives.ReadUInt32LittleEndian(bte[((pages + 1) * 4 + i * 4)..]) & 0x3FFFFF);
                if ((long)pn * 512 + 512 > word.Length)
                    return null;
                var fkp = word.AsSpan(pn * 512, 512);
                int crun = fkp[511];
                if (crun * 17 + 4 > 511)
                    return null;
                for (var r = 0; r < crun; r++)
                    runs.Add((BinaryPrimitives.ReadUInt32LittleEndian(fkp[(r * 4)..]), BinaryPrimitives.ReadUInt32LittleEndian(fkp[((r + 1) * 4)..]), pn, r));
            }
            if (runs.Count == 0)
                return null;
            var ends = new HashSet<int>();
            for (var cp = text.IndexOf('\u0007'); cp >= 0; cp = text.IndexOf('\u0007', cp + 1))
            {
                var piece = pieces.FindLast(p => p.Start <= cp && cp < p.End);
                if (piece.End == 0)
                    return null;
                var fc = piece.Fc + (cp - piece.Start) * (piece.Ansi ? 1 : 2);
                var run = runs.FindIndex(r => r.From <= fc && fc < r.To);
                if (run < 0)
                    return null;
                if (IsRowEnd(word.AsSpan(runs[run].Page * 512, 512), runs[run].Index, out var known) && known)
                    ends.Add(cp);
                else if (!known)
                    return null;
            }
            return ends;
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Whether the paragraph of a run in a PAPX page says it ends a table row; known is false when its properties don't parse.</summary>
    private static bool IsRowEnd(ReadOnlySpan<byte> fkp, int index, out bool known)
    {
        known = true;
        int crun = fkp[511];
        var offset = fkp[(crun + 1) * 4 + index * 13] * 2;
        if (offset == 0)
            return false;
        int cb = fkp[offset];
        var size = cb != 0 ? cb * 2 - 1 : fkp[offset + 1] * 2;
        var start = offset + (cb != 0 ? 1 : 2);
        if (start + size > 511 || size < 2)
        {
            known = size >= 0 && start + size <= 511;
            return false;
        }
        var grpprl = fkp.Slice(start + 2, size - 2); // after the style's number
        for (var at = 0; at + 2 <= grpprl.Length;)
        {
            var sprm = BinaryPrimitives.ReadUInt16LittleEndian(grpprl[at..]);
            at += 2;
            int operand;
            switch (sprm >> 13)
            {
                case 0 or 1: operand = 1; break;
                case 2 or 4 or 5: operand = 2; break;
                case 3: operand = 4; break;
                case 7: operand = 3; break;
                case 6 when sprm == 0xD608:
                    // sprmTDefTable, which a row's mark carries: two bytes of length, one more than follow them.
                    if (at + 2 > grpprl.Length)
                    {
                        known = false;
                        return false;
                    }
                    operand = 1 + BinaryPrimitives.ReadUInt16LittleEndian(grpprl[at..]);
                    break;
                default:
                    // Variable: a byte of length first; sprmPChgTabs's may say 255 and hold its own counts.
                    if (at >= grpprl.Length || sprm == 0xC615 && grpprl[at] == 255)
                    {
                        known = false;
                        return false;
                    }
                    operand = 1 + grpprl[at];
                    break;
            }
            // sprmPFTtp, and sprmPFInnerTtp for a table within a table.
            if (sprm is 0x2417 or 0x244C && at < grpprl.Length)
                return grpprl[at] != 0;
            at += operand;
        }
        return false;
    }

    /// <summary>The main text, its pieces put together in order: 8-bit (Windows-1252) or UTF-16 each.</summary>
    private static string MainText(byte[] word, ReadOnlySpan<byte> clx, int ccpText, List<(int Start, int End, long Fc, bool Ansi)> placed)
    {
        // Formatting entries (0x01) come first; the piece table (0x02) after them.
        var at = 0;
        while (at < clx.Length && clx[at] == 0x01)
            at += 3 + BinaryPrimitives.ReadUInt16LittleEndian(clx[(at + 1)..]);
        if (at >= clx.Length || clx[at] != 0x02)
            throw new InvalidDataException("The document's text can't be found.");
        var lcb = (int)BinaryPrimitives.ReadUInt32LittleEndian(clx[(at + 1)..]);
        var plc = clx.Slice(at + 5, Math.Min(lcb, clx.Length - at - 5));
        var pieces = (plc.Length - 4) / 12;
        Text.TextFile.EnsureCodePages();
        var ansi = Encoding.GetEncoding(1252);
        var sb = new StringBuilder(ccpText);
        for (var i = 0; i < pieces && sb.Length < ccpText; i++)
        {
            var start = BinaryPrimitives.ReadInt32LittleEndian(plc[(i * 4)..]);
            var end = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(plc[((i + 1) * 4)..]), ccpText);
            if (end <= start)
                continue;
            var pcd = plc[((pieces + 1) * 4 + i * 8)..];
            var fc = BinaryPrimitives.ReadUInt32LittleEndian(pcd[2..]);
            var count = end - start;
            if ((fc & 0x40000000) != 0)
            {
                var offset = (int)((fc & 0x3FFFFFFF) / 2);
                if (offset + count > word.Length)
                    throw new InvalidDataException("The document is cut short.");
                placed.Add((sb.Length, sb.Length + count, offset, true));
                sb.Append(ansi.GetString(word, offset, count));
            }
            else
            {
                var offset = (int)fc;
                if (offset + count * 2 > word.Length)
                    throw new InvalidDataException("The document is cut short.");
                placed.Add((sb.Length, sb.Length + count, offset, false));
                sb.Append(Encoding.Unicode.GetString(word, offset, count * 2));
            }
        }
        return sb.ToString();
    }

    /// <summary>Paragraphs, breaks and tables from the text's marks; a field shows its result, not its code.</summary>
    private static void Build(string text, DocModel doc, HashSet<int>? rowEnds)
    {
        var fields = new Stack<bool>(); // true once the field's result has begun
        var line = new StringBuilder();
        var inlines = new List<Inline>();
        Table? table = null;
        TableRow? row = null;
        TableCell? cell = null;
        var lastWasCellEnd = false;

        void FlushRun()
        {
            if (line.Length > 0)
                inlines.Add(new TextRun(line.ToString()));
            line.Clear();
        }

        Paragraph TakeParagraph()
        {
            FlushRun();
            var paragraph = new Paragraph();
            paragraph.Inlines.AddRange(inlines);
            inlines.Clear();
            return paragraph;
        }

        void EndTable()
        {
            if (table is { Rows.Count: > 0 })
                doc.Blocks.Add(table);
            table = null;
            row = null;
            cell = null;
        }

        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c == '\u0013')
            {
                fields.Push(false);
                continue;
            }
            if (c == '\u0014')
            {
                if (fields.Count > 0)
                {
                    fields.Pop();
                    fields.Push(true);
                }
                continue;
            }
            if (c == '\u0015')
            {
                if (fields.Count > 0)
                    fields.Pop();
                continue;
            }
            if (fields.Any(result => !result))
                continue;

            switch (c)
            {
                case '\r':
                case '\u000E':
                {
                    var paragraph = TakeParagraph();
                    if (row is { Cells.Count: > 0 } || cell is not null)
                        (cell ??= new TableCell()).Blocks.Add(paragraph);
                    else
                    {
                        EndTable();
                        doc.Blocks.Add(paragraph);
                    }
                    lastWasCellEnd = false;
                    break;
                }
                case '\u0007':
                {
                    var empty = line.Length == 0 && inlines.Count == 0 && cell is null;
                    if (rowEnds?.Contains(index) ?? lastWasCellEnd && empty)
                    {
                        // The row's own mark, after its last cell.
                        if (row is { Cells.Count: > 0 })
                            (table ??= new Table()).Rows.Add(row);
                        row = null;
                        lastWasCellEnd = false;
                        break;
                    }
                    cell ??= new TableCell();
                    cell.Blocks.Add(TakeParagraph());
                    (row ??= new TableRow()).Cells.Add(cell);
                    cell = null;
                    lastWasCellEnd = true;
                    break;
                }
                case '\u000B':
                    FlushRun();
                    inlines.Add(new LineBreak());
                    break;
                case '\u000C':
                {
                    var paragraph = TakeParagraph();
                    EndTable();
                    if (paragraph.Inlines.Count > 0)
                        doc.Blocks.Add(paragraph);
                    doc.Blocks.Add(new PageBreak());
                    lastWasCellEnd = false;
                    break;
                }
                case '\t':
                    line.Append('\t');
                    break;
                case '\u001E':
                    line.Append('-');
                    break;
                case ' ':
                    line.Append(' ');
                    break;
                default:
                    if (c >= ' ')
                    {
                        line.Append(c);
                        lastWasCellEnd = false;
                    }
                    break;
            }
        }
        EndTable();
        if (line.Length > 0 || inlines.Count > 0)
            doc.Blocks.Add(TakeParagraph());
        // Empty paragraphs (Word's spacing) say nothing.
        doc.Blocks.RemoveAll(b => b is Paragraph p && p.Inlines.OfType<TextRun>().All(r => string.IsNullOrWhiteSpace(r.Text)) && !p.Inlines.Any(i => i is InlineImage));
    }
}
