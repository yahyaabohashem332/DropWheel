using System.Text;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// Sees to it that what a page has lost has left the file. Taking a picture off a page leaves it in the file for as long as
/// anything still points at it: resources kept on the page tree or shared between pages, a reply to a comment, a link to a page
/// that is no longer there. What was taken stays only where another page really shows it.
/// </summary>
internal sealed partial class PdfLeftovers(PdfDocument document)
{
    private readonly HashSet<PdfDictionary> _taken = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PdfDictionary> _shown = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PdfDictionary> _pruned = new(ReferenceEqualityComparer.Instance);

    /// <summary>Keys that lead away from a thing to what it belongs to or points at, not to what it is made of.</summary>
    private static readonly HashSet<string> Away = ["/Parent", "/P", "/StructParent", "/StructParents", "/Dest", "/A", "/AA", "/IRT", "/Popup", "/OC", "/Metadata"];

    /// <summary>Lists whose keys are names the file chose, so "/A" or "/P" in them is a picture like any other.</summary>
    private static readonly HashSet<string> Lists = ["/XObject", "/Pattern", "/Shading", "/Font", "/ExtGState", "/CharProcs", "/N", "/R", "/D"];

    /// <summary>Everything a page is about to lose with its content: its pictures, its forms, its patterns and the content itself.</summary>
    public void TakePage(PdfPage page)
    {
        foreach (var content in Contents(page))
            _taken.Add(content);
        _taken.UnionWith(Drawings(page.Elements["/Resources"]));
    }

    /// <summary>An annotation that has left its page, with whatever it is drawn with.</summary>
    public void TakeAnnotation(PdfDictionary annotation)
    {
        _taken.Add(annotation);
        _taken.UnionWith(Drawings(annotation));
    }

    /// <summary>Cuts every way to what was taken, and to pages that aren't among the file's pages. Call it last, before saving.</summary>
    public void Cut()
    {
        var pages = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        foreach (PdfPage page in document.Pages)
            pages.Add(page);
        // PDFsharp gives every page the resources it inherits, and leaves them on the page tree too.
        document.Internals.Catalog.Elements.GetDictionary("/Pages")?.Elements.Remove("/Resources");
        foreach (var page in pages)
        {
            Prune(page);
            _shown.UnionWith(Contents(page));
            _shown.UnionWith(Drawings(page.Elements["/Resources"]));
            foreach (var annotation in PdfWalk.Annotations(page))
            {
                if (_taken.Contains(annotation))
                    continue;
                foreach (var form in Drawings(annotation).Where(IsForm))
                    Prune(form);
                _shown.UnionWith(Drawings(annotation));
            }
        }
        bool Gone(PdfItem? item) => PdfWalk.Dictionary(item) is { } dictionary
            && ((_taken.Contains(dictionary) && !_shown.Contains(dictionary)) || (IsPage(dictionary) && !pages.Contains(dictionary)));
        Everything(document, dictionary =>
        {
            foreach (var key in dictionary.Elements.Keys.ToList())
                if (Gone(dictionary.Elements[key]))
                    dictionary.Elements.Remove(key);
        }, (array, key) =>
        {
            for (int i = array.Elements.Count - 1; i >= 0; i--)
            {
                if (!Gone(array.Elements[i]))
                    continue;
                if (key is "/Annots" or "/Kids" or "/Fields" or "/CO")
                    array.Elements.RemoveAt(i);
                else
                    array.Elements[i] = PdfNull.Value;
            }
        });
    }

    /// <summary>
    /// Takes what a file's pages never draw off their lists of resources: pages of a file taken apart would each carry the pictures of all the
    /// others. A page whose content can't be read here keeps its whole list.
    /// </summary>
    public static void DropUnused(PdfDocument document)
    {
        var leftovers = new PdfLeftovers(document) { _all = true };
        foreach (PdfPage page in document.Pages)
        {
            try
            {
                leftovers.Prune(page);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Every drawing counts as taken, so only those in use stay on the lists.</summary>
    private bool _all;

    private bool Taken(PdfDictionary drawing) => _all || _taken.Contains(drawing);

    /// <summary>Goes through everything the file will be saved with, each object before what it points at, so a way that is cut isn't gone down.</summary>
    internal static void Everything(PdfDocument document, Action<PdfDictionary> dictionaries, Action<PdfArray, string> arrays)
    {
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var todo = new Stack<(PdfItem? Item, string Key)>();
        todo.Push((document.Internals.Catalog, ""));
        todo.Push((document.Info, ""));
        while (todo.Count > 0)
        {
            var (item, under) = todo.Pop();
            switch (PdfWalk.Value(item))
            {
                case PdfDictionary dictionary when seen.Add(dictionary):
                    dictionaries(dictionary);
                    foreach (var key in dictionary.Elements.Keys.ToList())
                        todo.Push((dictionary.Elements[key], key));
                    break;
                case PdfArray array when seen.Add(array):
                    arrays(array, under);
                    foreach (var element in array.Elements)
                        todo.Push((element, under));
                    break;
            }
        }
    }

    /// <summary>
    /// Takes out of a page's or a form's resources what was taken elsewhere and isn't used here. Many files give all their pages one list of
    /// resources, so a page can hold a picture it never shows.
    /// </summary>
    private void Prune(PdfDictionary holder)
    {
        if (!_pruned.Add(holder) || holder.Elements.GetDictionary("/Resources") is not { } resources || !Drawings(resources).Any(Taken))
            return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in holder is PdfPage page ? Contents(page) : [holder])
            Names(content, used);
        var entries = resources.Elements.Keys.ToList()
            .Select(kind => (Kind: kind, Entries: resources.Elements.GetDictionary(kind)))
            .Where(k => k.Entries is not null && k.Kind is not ("/Properties" or "/ProcSet"))
            .SelectMany(k => k.Entries!.Elements.Keys.Select(name => (k.Kind, Name: name, Value: PdfWalk.Dictionary(k.Entries.Elements[name]))))
            .ToList();
        // A form without resources of its own draws with this list's.
        var followed = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        for (bool more = true; more;)
        {
            more = false;
            foreach (var (_, name, value) in entries)
            {
                if (value is null || !used.Contains(name))
                    continue;
                foreach (var form in Drawings(value).Where(f => f.Stream is not null && !f.Elements.ContainsKey("/Resources") && !IsPicture(f)))
                    if (followed.Add(form))
                    {
                        Names(form, used);
                        more = true;
                    }
            }
        }
        // The list may be shared with a page that does show it, so this one gets a list of its own.
        var own = resources.Clone();
        foreach (var kind in entries.Select(e => e.Kind).Distinct())
        {
            var kept = resources.Elements.GetDictionary(kind)!.Clone();
            foreach (var (_, name, value) in entries.Where(e => e.Kind == kind))
                if (value is not null && !used.Contains(name) && Drawings(value).Any(Taken))
                    kept.Elements.Remove(name);
            own.Elements[kind] = kept;
        }
        holder.Elements["/Resources"] = own;
        foreach (var form in Drawings(own).Where(IsForm))
            Prune(form);
    }

    /// <summary>Every name a content stream mentions, which is more than it draws and never less.</summary>
    private static void Names(PdfDictionary content, HashSet<string> names)
    {
        if (content.Stream is not { } stream)
            return;
        var filters = PdfWalk.Array(content.Elements["/Filter"])?.Elements.Select(PdfWalk.Text) ?? [PdfWalk.Text(content.Elements["/Filter"])];
        if (filters.Any(f => f is not (null or "/FlateDecode" or "/Fl" or "/LZWDecode" or "/LZW" or "/ASCII85Decode" or "/A85" or "/ASCIIHexDecode" or "/AHx")))
            throw new InvalidOperationException("This PDF could not be redacted reliably, so nothing was saved.");
        foreach (Match name in AnyName().Matches(Encoding.Latin1.GetString(stream.UnfilteredValue)))
            names.Add(ContentRewriter.DecodeName(name.Value));
    }

    [GeneratedRegex(@"/[^\s\x00()<>\[\]{}/%]*")]
    private static partial Regex AnyName();

    private static List<PdfDictionary> Contents(PdfDictionary page) => PdfWalk.Value(page.Elements["/Contents"]) switch
    {
        PdfArray several => several.Elements.Select(PdfWalk.Dictionary).OfType<PdfDictionary>().ToList(),
        PdfDictionary one => [one],
        _ => [],
    };

    private static bool IsPage(PdfDictionary dictionary) => dictionary is PdfPage || dictionary.Elements.GetName("/Type") is "/Page" or "/Template";

    private static bool IsForm(PdfDictionary dictionary) => dictionary.Stream is not null && dictionary.Elements.ContainsKey("/Resources");

    private static bool IsPicture(PdfDictionary dictionary) => dictionary.Elements.GetName("/Subtype") == "/Image";

    /// <summary>The pictures, forms, patterns, shadings and drawn letters something is made of. Colour profiles and font files, which tell nothing, aren't counted.</summary>
    private static HashSet<PdfDictionary> Drawings(PdfItem? from)
    {
        var found = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var todo = new Stack<(PdfItem? Item, bool Letters, bool List)>();
        todo.Push((from, false, false));
        while (todo.Count > 0)
        {
            var (item, letters, list) = todo.Pop();
            switch (PdfWalk.Value(item))
            {
                case PdfDictionary dictionary when seen.Add(dictionary):
                    if (IsPage(dictionary))
                        break;
                    if (dictionary.Stream is not null && (letters || dictionary.Elements.GetName("/Subtype") is "/Image" or "/Form"
                        || dictionary.Elements.ContainsKey("/PatternType") || dictionary.Elements.ContainsKey("/ShadingType") || dictionary.Elements.ContainsKey("/BBox")))
                        found.Add(dictionary);
                    foreach (var key in dictionary.Elements.Keys)
                        if ((list && dictionary.Stream is null) || !Away.Contains(key))
                            todo.Push((dictionary.Elements[key], letters || key == "/CharProcs", !list && Lists.Contains(key)));
                    break;
                case PdfArray array when seen.Add(array):
                    foreach (var element in array.Elements)
                        todo.Push((element, letters, false));
                    break;
            }
        }
        return found;
    }
}
