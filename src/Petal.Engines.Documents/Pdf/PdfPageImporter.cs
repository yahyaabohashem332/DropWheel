using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Petal.Engines.Documents.Pdf;

/// <summary>
/// Brings pages of one PDF into a new one. PDFsharp copies a page with everything it refers to, and a link to another page
/// refers to that whole page: a page split off or kept would carry the pages it links to, unseen. So links are taken off before the
/// copying and pointed at the new pages after it. What belongs to the file and not to a page comes along too: which layers are switched off,
/// so nothing hidden comes to light, and the form its fields belong to, so they can still be filled in.
/// </summary>
internal sealed class PdfPageImporter
{
    /// <summary>Marks that hold for the time of the copying: an annotation's number, and a parcel for what belongs to the file.</summary>
    private const string Tag = "/PetalTag", Parcel = "/PetalParcel";

    /// <summary>What a field's places take from it.</summary>
    private static readonly string[] InheritedKeys = ["/FT", "/Ff", "/V", "/DV", "/DA", "/Q", "/MaxLen", "/Opt", "/TI", "/I", "/TU", "/TM", "/DS", "/RV"];

    private readonly PdfDocument _source;
    private readonly bool _attachments;
    private readonly List<Note> _notes = [];
    private readonly Dictionary<PdfDictionary, int> _pages = new(ReferenceEqualityComparer.Instance);
    private Dictionary<string, PdfItem>? _named;

    /// <summary>What was taken off an annotation: where its link led, or the field it is a place of.</summary>
    private sealed class Note
    {
        public bool WasLink { get; set; }
        public int? Target { get; set; }
        public List<PdfItem> View { get; set; } = [];
        public PdfDictionary? Field { get; set; }
        public bool OwnField { get; set; }
        public string Name { get; set; } = "";
    }

    /// <param name="attachments">Bring the files attached to the PDF too: right when the result is still that document, not when it is a part of it.</param>
    public PdfPageImporter(PdfDocument source, bool attachments = false)
    {
        _source = source;
        _attachments = attachments;
        for (int i = 0; i < source.PageCount; i++)
            _pages[source.Pages[i]] = i;
        foreach (var page in _pages.Keys)
            foreach (var annotation in PdfWalk.Annotations(page))
                if (!annotation.Elements.ContainsKey(Tag))
                    Prepare(annotation);
        // Whatever else leads to a page would drag it along.
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        foreach (var page in _pages.Keys)
        {
            CutPages(page.Elements["/Annots"], seen);
            CutPages(page.Elements["/Resources"], seen);
        }
    }

    public Batch Into(PdfDocument document) => new(this, document);

    /// <summary>The pages of this source that go into one new document.</summary>
    public sealed class Batch
    {
        private readonly PdfPageImporter _from;
        private readonly PdfDocument _to;
        private readonly Dictionary<int, PdfPage> _first = [];
        private readonly List<(PdfPage Page, PdfDictionary Annotation, Note Note)> _placed = [];
        private readonly HashSet<PdfDictionary> _used = new(ReferenceEqualityComparer.Instance);
        private PdfDictionary? _parcel;

        internal Batch(PdfPageImporter from, PdfDocument to)
        {
            _from = from;
            _to = to;
        }

        public PdfPage Add(int index)
        {
            var source = _from._source.Pages[index];
            bool packed = _parcel is null && _from.Pack(source);
            PdfPage page;
            try
            {
                page = _to.AddPage(source);
            }
            finally
            {
                if (packed)
                    source.Elements.GetDictionary("/Resources")!.Elements.Remove(Parcel);
            }
            if (packed && page.Elements.GetDictionary("/Resources") is { } resources)
            {
                _parcel = resources.Elements.GetDictionary(Parcel);
                resources.Elements.Remove(Parcel);
            }
            _first.TryAdd(index, page);
            Place(page);
            return page;
        }

        /// <summary>The new annotations with what was noted about them. A page's second copy gets annotations of its own, for the two may be scaled apart.</summary>
        private void Place(PdfPage page)
        {
            var annotations = PdfWalk.Annotations(page);
            if (annotations.Any(_used.Contains))
            {
                var copies = new Dictionary<PdfDictionary, PdfDictionary>(ReferenceEqualityComparer.Instance);
                var list = new PdfArray(_to);
                foreach (var annotation in annotations)
                {
                    var copy = annotation.Clone();
                    _to.Internals.AddObject(copy);
                    copies[annotation] = copy;
                    list.Elements.Add(copy.Reference!);
                }
                foreach (var copy in copies.Values)
                    foreach (var key in new[] { "/Popup", "/Parent", "/IRT" })
                        if (PdfWalk.Dictionary(copy.Elements[key]) is { } other && copies.TryGetValue(other, out var its))
                            copy.Elements[key] = its.Reference!;
                page.Elements["/Annots"] = list;
                annotations = [.. copies.Values];
            }
            foreach (var annotation in annotations)
            {
                _used.Add(annotation);
                if (annotation.Elements.ContainsKey(Tag))
                    _placed.Add((page, annotation, _from._notes[annotation.Elements.GetInteger(Tag)]));
            }
        }

        /// <summary>Points the links at the new pages, takes out those whose page isn't here, and gives the file its layers and its form.</summary>
        public void Finish()
        {
            foreach (var (page, annotation, note) in _placed)
            {
                annotation.Elements.Remove(Tag);
                if (!note.WasLink)
                    continue;
                if (note.Target is { } target && _first.TryGetValue(target, out var there))
                    annotation.Elements["/Dest"] = new PdfArray(_to, [there.Reference!, .. note.View]);
                else
                    Remove(page, annotation);
            }
            if (_parcel is null)
                return;
            var catalog = _to.Internals.Catalog.Elements;
            if (_parcel.Elements.GetDictionary("/Layers") is { } layers)
                Layers(catalog, layers);
            if (_parcel.Elements.GetDictionary("/Files") is { } files && !catalog.ContainsKey("/Names"))
            {
                var names = new PdfDictionary(_to);
                names.Elements["/EmbeddedFiles"] = Item(files);
                catalog["/Names"] = names;
            }
            if (_parcel.Elements.GetDictionary("/Form") is { } form)
                Form(catalog, form);
        }

        private static PdfItem Item(PdfObject thing) => (PdfItem?)thing.Reference ?? thing;

        private static void Remove(PdfPage page, PdfDictionary annotation)
        {
            if (page.Elements.GetArray("/Annots") is not { } annots)
                return;
            for (int i = annots.Elements.Count - 1; i >= 0; i--)
                if (ReferenceEquals(PdfWalk.Dictionary(annots.Elements[i]), annotation))
                    annots.Elements.RemoveAt(i);
            if (annots.Elements.Count == 0)
                page.Elements.Remove("/Annots");
        }

        /// <summary>The layers as this file sets them, joined to those of the files before it.</summary>
        private void Layers(PdfDictionary.DictionaryElements catalog, PdfDictionary layers)
        {
            if (catalog.GetDictionary("/OCProperties") is not { } known)
            {
                catalog["/OCProperties"] = Item(layers);
                return;
            }
            var groups = Items(layers, "/OCGs");
            var set = layers.Elements.GetDictionary("/D");
            var on = Items(set, "/ON").Select(PdfWalk.Dictionary).ToHashSet();
            var off = set?.Elements.GetName("/BaseState") == "/OFF" ? groups.Where(g => !on.Contains(PdfWalk.Dictionary(g))).ToList() : Items(set, "/OFF");
            var hidden = off.Select(PdfWalk.Dictionary).ToHashSet();
            Join(known, "/OCGs", groups);
            if (known.Elements.GetDictionary("/D") is not { } first)
                known.Elements["/D"] = first = new PdfDictionary(_to);
            if (first.Elements.GetName("/BaseState") == "/OFF")
                Join(first, "/ON", groups.Where(g => !hidden.Contains(PdfWalk.Dictionary(g))).ToList());
            else
                Join(first, "/OFF", off);
            foreach (var key in new[] { "/Order", "/AS", "/RBGroups", "/Locked" })
                Join(first, key, Items(set, key));
        }

        private static List<PdfItem> Items(PdfDictionary? of, string key) => of?.Elements.GetArray(key)?.Elements.ToList() ?? [];

        private void Join(PdfDictionary to, string key, List<PdfItem> items)
        {
            if (items.Count == 0)
                return;
            if (to.Elements.GetArray(key) is not { } list)
                to.Elements[key] = list = new PdfArray(_to);
            foreach (var item in items)
                list.Elements.Add(item);
        }

        /// <summary>The form again, from the fields whose places came along, each with its value and settings. A name another file's form uses gets a number.</summary>
        private void Form(PdfDictionary.DictionaryElements catalog, PdfDictionary settings)
        {
            var fields = _placed.Where(p => p.Note.Field is not null).GroupBy(p => p.Note.Field!, ReferenceEqualityComparer.Instance).ToList();
            if (fields.Count == 0)
                return;
            var form = catalog.GetDictionary("/AcroForm");
            if (form is null)
            {
                form = settings;
                form.Elements["/Fields"] = new PdfArray(_to);
                if (form.Reference is null)
                    _to.Internals.AddObject(form);
                catalog["/AcroForm"] = form.Reference!;
            }
            else
            {
                Settings(form, settings);
            }
            var roots = form.Elements.GetArray("/Fields")!;
            var taken = roots.Elements.Select(PdfWalk.Dictionary).OfType<PdfDictionary>().Select(f => PdfWalk.Text(f.Elements["/T"]) ?? "").ToHashSet(StringComparer.Ordinal);
            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
            var branches = new Dictionary<string, PdfDictionary>(StringComparer.Ordinal);
            foreach (var group in fields)
            {
                var note = group.First().Note;
                var widgets = group.Select(p => p.Annotation).ToList();
                var field = widgets.Count == 1 && note.OwnField ? widgets[0] : Gather(widgets);
                // "address.city" is a field "city" under one called "address".
                var parts = note.Name.Split('.');
                if (!renamed.TryGetValue(parts[0], out var root))
                {
                    root = parts[0];
                    for (int n = 2; !taken.Add(root); n++)
                        root = $"{parts[0]} {n}";
                    renamed[parts[0]] = root;
                }
                parts[0] = root;
                var under = roots;
                PdfDictionary? above = null;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    var path = string.Join('.', parts.Take(i + 1));
                    if (!branches.TryGetValue(path, out var branch))
                    {
                        branches[path] = branch = new PdfDictionary(_to);
                        _to.Internals.AddObject(branch);
                        branch.Elements["/T"] = Title(parts[i]);
                        branch.Elements["/Kids"] = new PdfArray(_to);
                        if (above is not null)
                            branch.Elements["/Parent"] = above.Reference!;
                        under.Elements.Add(branch.Reference!);
                    }
                    above = branch;
                    under = branch.Elements.GetArray("/Kids")!;
                }
                field.Elements["/T"] = Title(parts[^1]);
                if (above is not null)
                    field.Elements["/Parent"] = above.Reference!;
                under.Elements.Add(field.Reference!);
            }
        }

        /// <summary>One field over its several places, such as the buttons of one choice.</summary>
        private PdfDictionary Gather(List<PdfDictionary> widgets)
        {
            var field = new PdfDictionary(_to);
            _to.Internals.AddObject(field);
            var kids = new PdfArray(_to);
            foreach (var widget in widgets)
            {
                foreach (var key in InheritedKeys)
                {
                    if (widget.Elements[key] is not { } value)
                        continue;
                    if (!field.Elements.ContainsKey(key))
                        field.Elements[key] = value;
                    // How it is written may differ from place to place.
                    if (key is not ("/DA" or "/Q"))
                        widget.Elements.Remove(key);
                }
                widget.Elements.Remove("/T");
                widget.Elements["/Parent"] = field.Reference!;
                kids.Elements.Add(widget.Reference!);
            }
            field.Elements["/Kids"] = kids;
            return field;
        }

        /// <summary>The fonts a further file's fields are written in, beside those of the form before it.</summary>
        private void Settings(PdfDictionary form, PdfDictionary more)
        {
            if (more.Elements.GetBoolean("/NeedAppearances"))
                form.Elements.SetBoolean("/NeedAppearances", true);
            if (more.Elements.GetDictionary("/DR") is not { } added)
                return;
            if (form.Elements.GetDictionary("/DR") is not { } shared)
            {
                form.Elements["/DR"] = Item(added);
                return;
            }
            foreach (var kind in added.Elements.Keys.ToList())
            {
                if (added.Elements.GetDictionary(kind) is not { } from)
                    continue;
                if (shared.Elements.GetDictionary(kind) is not { } into)
                    shared.Elements[kind] = into = new PdfDictionary(_to);
                foreach (var name in from.Elements.Keys.ToList())
                    if (!into.Elements.ContainsKey(name))
                        into.Elements[name] = from.Elements[name]!;
            }
        }

        private static PdfString Title(string text) => new(text, text.All(char.IsAscii) ? PdfStringEncoding.RawEncoding : PdfStringEncoding.Unicode);
    }

    // ---------- before the copying ----------

    private void Prepare(PdfDictionary annotation)
    {
        var note = new Note();
        annotation.Elements.Remove("/P");
        if (annotation.Elements["/Dest"] is { } dest)
        {
            Follow(dest, note);
            annotation.Elements.Remove("/Dest");
        }
        else if (PdfWalk.Dictionary(annotation.Elements["/A"]) is { } action && action.Elements.GetName("/S") == "/GoTo")
        {
            Follow(action.Elements["/D"], note);
            annotation.Elements.Remove("/A");
        }
        if (annotation.Elements.GetName("/Subtype") == "/Widget")
        {
            // A button that leads nowhere is still a button.
            note.WasLink &= note.Target is not null;
            Unhang(annotation, note);
        }
        annotation.Elements.SetInteger(Tag, _notes.Count);
        _notes.Add(note);
    }

    /// <summary>Where a link leads: a page and how to show it, given there or by a name the file keeps.</summary>
    private void Follow(PdfItem? destination, Note note)
    {
        note.WasLink = true;
        for (int i = 0; i < 8; i++)
        {
            switch (PdfWalk.Value(destination))
            {
                case PdfDictionary named:
                    destination = named.Elements["/D"];
                    continue;
                case PdfArray { Elements.Count: > 0 } view:
                    if (PdfWalk.Dictionary(view.Elements[0]) is { } page && _pages.TryGetValue(page, out var index))
                    {
                        note.Target = index;
                        note.View = view.Elements.Skip(1).Select(Plain).ToList();
                    }
                    return;
                default:
                    if (PdfWalk.Text(destination) is not { } name || !Named().TryGetValue(name, out var found))
                        return;
                    destination = found;
                    continue;
            }
        }
    }

    private static PdfItem Plain(PdfItem item) => PdfWalk.Number(item) is { } number ? new PdfReal(number) : PdfWalk.Value(item) switch
    {
        PdfName name => new PdfName(name.Value),
        PdfNameObject name => new PdfName(name.Value),
        _ => PdfNull.Value,
    };

    /// <summary>The places the file has names for, listed in the old way or in the new.</summary>
    private Dictionary<string, PdfItem> Named()
    {
        if (_named is not null)
            return _named;
        _named = new Dictionary<string, PdfItem>(StringComparer.Ordinal);
        var catalog = _source.Internals.Catalog.Elements;
        if (catalog.GetDictionary("/Dests") is { } old)
            foreach (var key in old.Elements.Keys)
                _named.TryAdd(key, old.Elements[key]!);
        var seen = new HashSet<PdfObject>(ReferenceEqualityComparer.Instance);
        var todo = new Stack<PdfDictionary>();
        if (catalog.GetDictionary("/Names")?.Elements.GetDictionary("/Dests") is { } tree)
            todo.Push(tree);
        while (todo.Count > 0)
        {
            var node = todo.Pop();
            if (!seen.Add(node))
                continue;
            if (node.Elements.GetArray("/Names") is { } names)
                for (int i = 0; i + 1 < names.Elements.Count; i += 2)
                    if (PdfWalk.Text(names.Elements[i]) is { } name)
                        _named.TryAdd(name, names.Elements[i + 1]);
            foreach (var kid in node.Elements.GetArray("/Kids")?.Elements.Select(PdfWalk.Dictionary).OfType<PdfDictionary>() ?? [])
                todo.Push(kid);
        }
        return _named;
    }

    /// <summary>A field's place taken off its field, which would bring its places on other pages with it; what it had from the field is written on it.</summary>
    private static void Unhang(PdfDictionary widget, Note note)
    {
        var parent = widget.Elements.GetDictionary("/Parent");
        if (PdfWalk.Text(PdfForms.Inherited(widget, "/FT")) is not { } type || type == "/Sig")
        {
            // A signature can't hold for a file made anew, and it refers to the whole of the one it signed.
            widget.Elements.Remove("/V");
            widget.Elements.Remove("/Parent");
            return;
        }
        note.OwnField = parent is null || widget.Elements.ContainsKey("/T");
        note.Field = note.OwnField ? widget : parent;
        var names = new List<string>();
        for (var (at, depth) = (widget, 0); at is not null && depth < PdfForms.DeepestField; at = at.Elements.GetDictionary("/Parent"), depth++)
            if (PdfWalk.Text(at.Elements["/T"]) is { Length: > 0 } name)
                names.Insert(0, name);
        note.Name = names.Count > 0 ? string.Join('.', names) : "Field";
        foreach (var key in InheritedKeys)
            if (!widget.Elements.ContainsKey(key) && PdfForms.Inherited(widget, key) is { } value)
                widget.Elements[key] = value;
        widget.Elements.Remove("/Parent");
    }

    private void CutPages(PdfItem? from, HashSet<PdfObject> seen)
    {
        bool Leads(PdfItem? item) => PdfWalk.Dictionary(item) is { } dictionary && (_pages.ContainsKey(dictionary)
            || dictionary.Elements.GetName("/Type") is "/Page" or "/Pages" or "/Catalog" or "/StructElem" or "/StructTreeRoot");
        var todo = new Stack<PdfItem?>();
        todo.Push(from);
        while (todo.Count > 0)
        {
            switch (PdfWalk.Value(todo.Pop()))
            {
                case PdfDictionary dictionary when seen.Add(dictionary):
                    foreach (var key in dictionary.Elements.Keys.ToList())
                    {
                        if (Leads(dictionary.Elements[key]))
                            dictionary.Elements.Remove(key);
                        else
                            todo.Push(dictionary.Elements[key]);
                    }
                    break;
                case PdfArray array when seen.Add(array):
                    for (int i = 0; i < array.Elements.Count; i++)
                    {
                        if (Leads(array.Elements[i]))
                            array.Elements[i] = PdfNull.Value;
                        else
                            todo.Push(array.Elements[i]);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Puts what belongs to the file on a page's list of resources, for it to be copied with the page and stay tied to the same layers and
    /// fonts. False when there is nothing of the kind.
    /// </summary>
    private bool Pack(PdfPage page)
    {
        var catalog = _source.Internals.Catalog.Elements;
        var parcel = new PdfDictionary(_source);
        if (catalog.GetDictionary("/OCProperties") is not null)
            parcel.Elements["/Layers"] = catalog["/OCProperties"]!;
        if (_attachments && catalog.GetDictionary("/Names")?.Elements["/EmbeddedFiles"] is { } files)
            parcel.Elements["/Files"] = files;
        if (_notes.Any(n => n.Field is not null) && catalog.GetDictionary("/AcroForm") is { } form)
        {
            var own = new PdfDictionary(_source);
            foreach (var key in new[] { "/DR", "/DA", "/Q", "/NeedAppearances" })
                if (form.Elements[key] is { } value)
                    own.Elements[key] = value;
            parcel.Elements["/Form"] = own;
        }
        if (parcel.Elements.Count == 0)
            return false;
        if (page.Elements.GetDictionary("/Resources") is not { } resources)
            page.Elements["/Resources"] = resources = new PdfDictionary(_source);
        resources.Elements[Parcel] = parcel;
        return true;
    }
}
