using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Petal.Engines.Documents.Util;

namespace Petal.Engines.Documents.Office;

/// <summary>What cleaning an Office file took out of its content, besides the personal details.</summary>
/// <param name="Comments">Comments, with their replies (Word, Excel, PowerPoint).</param>
/// <param name="Changes">Tracked changes accepted (Word): insertions kept, deletions gone, formatting changes settled.</param>
/// <param name="Hidden">Pieces of hidden text taken out (Word).</param>
public readonly record struct OfficeCleaned(int Comments, int Changes, int Hidden);

/// <summary>
/// Personal details in Word, Excel and PowerPoint files: who wrote and last saved them, their company and manager,
/// custom properties, and the path of a Word document's template (which names the user's folder). And what Office's
/// own Document Inspector takes out before a file is sent: comments and the names of those who wrote them, Word's
/// tracked changes (accepted, as if Accept All had been chosen) and its hidden text. The rest of the content and
/// its formatting are left as they are.
/// </summary>
public static partial class OfficeMetadata
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static bool CanClean(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".xlsx" or ".pptx" or ".docm" or ".xlsm" or ".pptm";

    /// <summary>Writes a copy without the personal details (Clean for Sharing); the content is left as it is.</summary>
    public static Task CleanAsync(string input, string output, CancellationToken cancellationToken = default) =>
        CleanAsync(input, output, details: true, content: false, cancellationToken);

    /// <summary>
    /// Writes a copy without the personal details (<paramref name="details"/>) and without comments, tracked changes and hidden
    /// text (<paramref name="content"/>); says what came out of the content.
    /// </summary>
    public static Task<OfficeCleaned> CleanAsync(string input, string output, bool details, bool content, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            SafeOutput.EnsureNotInput(input, output);
            var cleaned = default(OfficeCleaned);
            SafeOutput.Write(output, temp =>
            {
                File.Copy(input, temp, overwrite: true);
                // The copy of a read-only file (from a disc, an e-mail) is read-only too, and couldn't be changed.
                File.SetAttributes(temp, FileAttributes.Normal);
                cancellationToken.ThrowIfCancellationRequested();
                using OpenXmlPackage package = Path.GetExtension(input).ToLowerInvariant() switch
                {
                    ".docx" or ".docm" => WordprocessingDocument.Open(temp, true),
                    ".xlsx" or ".xlsm" => SpreadsheetDocument.Open(temp, true),
                    ".pptx" or ".pptm" => PresentationDocument.Open(temp, true),
                    _ => throw new NotSupportedException("Only Word, Excel and PowerPoint files can be cleaned this way."),
                };
                if (details)
                    RemoveProperties(package);
                if (!content)
                    return;
                cleaned = package switch
                {
                    WordprocessingDocument word => CleanWord(word, cancellationToken),
                    SpreadsheetDocument sheet => new OfficeCleaned(CleanExcel(sheet), 0, 0),
                    PresentationDocument slides => new OfficeCleaned(CleanPowerPoint(slides), 0, 0),
                    _ => default,
                };
            });
            return cleaned;
        }, cancellationToken);

    private static void RemoveProperties(OpenXmlPackage package)
    {
        var core = package.PackageProperties;
        core.Creator = null;
        core.LastModifiedBy = null;
        core.LastPrinted = null;
        core.Revision = null;
        core.Identifier = null;
        core.ContentStatus = null;

        if (package.GetPartsOfType<ExtendedFilePropertiesPart>().FirstOrDefault() is { Properties: { } app } appPart)
        {
            app.Company?.Remove();
            app.Manager?.Remove();
            app.Template?.Remove();
            app.HyperlinkBase?.Remove();
            app.TotalTime?.Remove();
            appPart.Properties.Save();
        }
        foreach (var custom in package.GetPartsOfType<CustomFilePropertiesPart>().ToList())
            package.DeletePart(custom);

        // A Word document's template is named by its path (C:\Users\<name>\…).
        if (package is WordprocessingDocument { MainDocumentPart.DocumentSettingsPart: { Settings: { } settings } settingsPart })
        {
            foreach (var e in settings.ChildElements.Where(e => Is(e, "attachedTemplate")).ToList())
            {
                if (e.GetAttributes().FirstOrDefault(a => a.LocalName == "id").Value is { } id
                    && settingsPart.ExternalRelationships.FirstOrDefault(r => r.Id == id) is { } template)
                    settingsPart.DeleteExternalRelationship(template);
                e.Remove();
            }
            settings.Save();
        }
    }

    // ---------- Word ----------

    private static OfficeCleaned CleanWord(WordprocessingDocument word, CancellationToken ct)
    {
        var main = word.MainDocumentPart;
        if (main is null)
            return default;
        int comments = main.WordprocessingCommentsPart?.Comments?.ChildElements.Count(e => e.LocalName == "comment") ?? 0;
        // The comments themselves, their threads and ids, and the list of the people who wrote them.
        DeleteRelated(main, "/comments", "/commentsExtended", "/commentsIds", "/commentsExtensible", "/people");

        int changes = 0, hidden = 0;
        var roots = new List<OpenXmlPartRootElement?> { main.Document };
        roots.AddRange(main.HeaderParts.Select(p => (OpenXmlPartRootElement?)p.Header));
        roots.AddRange(main.FooterParts.Select(p => (OpenXmlPartRootElement?)p.Footer));
        roots.Add(main.FootnotesPart?.Footnotes);
        roots.Add(main.EndnotesPart?.Endnotes);
        foreach (var root in roots.OfType<OpenXmlPartRootElement>())
        {
            ct.ThrowIfCancellationRequested();
            RemoveCommentMarks(root);
            changes += AcceptChanges(root);
            hidden += RemoveHidden(root);
            root.Save();
        }
        // Styles and numbering hold tracked formatting changes too.
        foreach (var root in new OpenXmlPartRootElement?[] { main.StyleDefinitionsPart?.Styles, main.NumberingDefinitionsPart?.Numbering }.OfType<OpenXmlPartRootElement>())
        {
            changes += AcceptChanges(root);
            root.Save();
        }

        // Changes aren't tracked from here on.
        if (main.DocumentSettingsPart is { Settings: { } settings })
        {
            foreach (var e in settings.ChildElements.Where(e => Is(e, "trackRevisions")).ToList())
                e.Remove();
            settings.Save();
        }
        return new OfficeCleaned(comments, changes, hidden);
    }

    private static bool Is(OpenXmlElement e, params string[] names) => e.NamespaceUri == W && names.Contains(e.LocalName);

    private static void RemoveCommentMarks(OpenXmlElement root)
    {
        foreach (var mark in root.Descendants().Where(e => Is(e, "commentRangeStart", "commentRangeEnd", "commentReference")).ToList())
        {
            var run = mark.Parent;
            mark.Remove();
            // The run that only held the reference goes too.
            if (run is not null && Is(run, "r") && run.ChildElements.All(c => Is(c, "rPr")))
                run.Remove();
        }
    }

    /// <summary>Accepts every tracked change, as Word's Accept All does; gives how many there were.</summary>
    internal static int AcceptChanges(OpenXmlElement root)
    {
        int count = 0;
        // Formatting changes: the formatting now is kept, what it was before goes.
        foreach (var e in root.Descendants().Where(e => Is(e, "rPrChange", "pPrChange", "sectPrChange", "tblPrChange", "trPrChange",
                     "tcPrChange", "tblGridChange", "tblPrExChange", "numberingChange")).ToList())
        {
            e.Remove();
            count++;
        }
        // Rows inserted stay; rows deleted go.
        foreach (var row in root.Descendants().Where(e => Is(e, "tr")).ToList())
        {
            var marks = row.ChildElements.FirstOrDefault(c => Is(c, "trPr"))?.ChildElements.Where(c => Is(c, "ins", "del")).ToList() ?? [];
            if (marks.Count == 0)
                continue;
            count++;
            if (marks.Any(m => Is(m, "del")))
                row.Remove();
            else
                marks.ForEach(m => m.Remove());
        }
        // Text deleted or moved away goes, with the marks where a move began and ended.
        foreach (var e in root.Descendants().Where(e => Is(e, "del", "moveFrom") && !Is(e.Parent!, "rPr", "trPr")).ToList())
        {
            e.Remove();
            count++;
        }
        foreach (var e in root.Descendants().Where(e => Is(e, "moveFromRangeStart", "moveFromRangeEnd", "moveToRangeStart", "moveToRangeEnd")).ToList())
            e.Remove();
        // Text inserted or moved here stays, out of its wrapper.
        foreach (var e in root.Descendants().Where(e => Is(e, "ins", "moveTo") && !Is(e.Parent!, "rPr", "trPr")).ToList())
        {
            var parent = e.Parent!;
            foreach (var child in e.ChildElements.ToList())
            {
                child.Remove();
                parent.InsertBefore(child, e);
            }
            e.Remove();
            count++;
        }
        // A paragraph's own mark: an inserted one stays; a deleted one joins the paragraph to the next.
        foreach (var paragraph in root.Descendants().Where(e => Is(e, "p")).ToList())
        {
            var markProperties = paragraph.ChildElements.FirstOrDefault(c => Is(c, "pPr"))?.ChildElements.FirstOrDefault(c => Is(c, "rPr"));
            if (markProperties is null)
                continue;
            foreach (var inserted in markProperties.ChildElements.Where(c => Is(c, "ins", "moveTo")).ToList())
            {
                inserted.Remove();
                count++;
            }
            var deleted = markProperties.ChildElements.Where(c => Is(c, "del", "moveFrom")).ToList();
            if (deleted.Count == 0)
                continue;
            deleted.ForEach(d => d.Remove());
            count++;
            if (paragraph.NextSibling() is { } next && Is(next, "p") && paragraph.Parent is not null)
            {
                foreach (var child in next.ChildElements.Where(c => !Is(c, "pPr")).ToList())
                {
                    child.Remove();
                    paragraph.AppendChild(child);
                }
                next.Remove();
            }
        }
        return count;
    }

    /// <summary>Takes out runs of text formatted as hidden; gives how many held text.</summary>
    internal static int RemoveHidden(OpenXmlElement root)
    {
        int count = 0;
        foreach (var run in root.Descendants().Where(e => Is(e, "r")).ToList())
        {
            var vanish = run.ChildElements.FirstOrDefault(c => Is(c, "rPr"))?.ChildElements.FirstOrDefault(c => Is(c, "vanish"));
            if (vanish is null || vanish.GetAttributes().FirstOrDefault(a => a.LocalName == "val").Value is "false" or "0" or "off")
                continue;
            // A field's own marks hold its structure: they stay.
            if (run.ChildElements.Any(c => Is(c, "fldChar", "instrText")))
                continue;
            if (run.ChildElements.Any(c => Is(c, "t") && c.InnerText.Length > 0))
                count++;
            run.Remove();
        }
        return count;
    }

    private static bool Ends(string relationship, string name) => relationship.EndsWith(name, StringComparison.Ordinal);

    /// <summary>Deletes the parts a part holds by these relationships (the ending of their type), whichever namespace names them.</summary>
    private static void DeleteRelated(OpenXmlPartContainer container, params string[] endings)
    {
        foreach (var pair in container.Parts.Where(p => endings.Any(e => Ends(p.OpenXmlPart.RelationshipType, e))).ToList())
            container.DeletePart(pair.OpenXmlPart);
    }

    // ---------- Excel ----------

    private static int CleanExcel(SpreadsheetDocument sheet)
    {
        var book = sheet.WorkbookPart;
        if (book is null)
            return 0;
        int comments = 0;
        bool threadsLeft = false;
        foreach (var worksheet in book.WorksheetParts)
        {
            // Notes (Excel's older comments) are drawn by a VML part that holds their words too: it goes only when it
            // draws nothing else, such as a form's buttons, and the notes stay with it otherwise.
            var notesDrawn = worksheet.VmlDrawingParts.ToList();
            bool onlyNotes = notesDrawn.All(OnlyNotes);
            if (worksheet.WorksheetCommentsPart is { } notes && onlyNotes)
            {
                comments += notes.Comments?.CommentList?.ChildElements.Count ?? 0;
                worksheet.DeletePart(notes);
                foreach (var vml in notesDrawn)
                {
                    var id = worksheet.GetIdOfPart(vml);
                    foreach (var legacy in worksheet.Worksheet.Descendants().Where(e => e.LocalName == "legacyDrawing" && e.GetAttributes().Any(a => a.LocalName == "id" && a.Value == id)).ToList())
                        legacy.Remove();
                    worksheet.DeletePart(vml);
                }
                worksheet.Worksheet.Save();
            }
            foreach (var threads in worksheet.WorksheetThreadedCommentsParts.ToList())
            {
                if (!onlyNotes)
                {
                    threadsLeft = true;
                    continue;
                }
                comments += threads.ThreadedComments?.ChildElements.Count(e => e.LocalName == "threadedComment" && !e.GetAttributes().Any(a => a.LocalName == "parentId")) ?? 0;
                worksheet.DeletePart(threads);
            }
        }
        // The people who wrote the comments.
        if (!threadsLeft)
            foreach (var persons in book.WorkbookPersonParts.ToList())
                book.DeletePart(persons);
        return comments;
    }

    private static bool OnlyNotes(VmlDrawingPart vml)
    {
        using var reader = new StreamReader(vml.GetStream());
        var kinds = ObjectType().Matches(reader.ReadToEnd()).Select(m => m.Groups[1].Value).Distinct().ToList();
        return kinds.All(k => k == "Note");
    }

    [GeneratedRegex("ObjectType\\s*=\\s*\"(\\w+)\"")]
    private static partial Regex ObjectType();

    // ---------- PowerPoint ----------

    private static int CleanPowerPoint(PresentationDocument slides)
    {
        var presentation = slides.PresentationPart;
        if (presentation is null)
            return 0;
        int comments = 0;
        foreach (var slide in presentation.SlideParts)
            foreach (var pair in slide.Parts.Where(p => Ends(p.OpenXmlPart.RelationshipType, "/comments")).ToList())
            {
                // Both kinds hold one element a comment (p:cm, or p188:cm in the newer threaded kind).
                comments += pair.OpenXmlPart.RootElement?.ChildElements.Count(e => e.LocalName == "cm") ?? 0;
                slide.DeletePart(pair.OpenXmlPart);
            }
        DeleteRelated(presentation, "/commentAuthors", "/authors");
        return comments;
    }
}
