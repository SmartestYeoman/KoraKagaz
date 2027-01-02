using System.Globalization;
using System.IO;
using System.Text;

namespace KoraKagaz;

/// <summary>One page of the result: which source document, which page of it (from 0) and how far to turn it clockwise.</summary>
internal readonly record struct PagePick(int Source, int Page, int Rotate = 0);

/// <summary>The picture that replaces a page: compressed rows (PNG "up" filter) and where the picture lies in page coordinates.</summary>
internal sealed record BurnedPage(int Width, int Height, bool Gray, byte[] Data, double[] Matrix);

/// <summary>
/// Builds a PDF from chosen pages of one or more PDFs and keeps what belongs to those pages: bookmarks, links, form fields, notes,
/// layers and attachments. Merge, split, extract, delete, reorder, reverse and duplicate all go through here.
/// <para>
/// PDFium's page import copies page content only, so it silently lost all of the above. Here every object of the sources is taken over as it is,
/// a new page list is made, and only what points to pages that are not in the result is removed. Content of removed pages never stays in the file.
/// </para>
/// </summary>
internal sealed partial class PdfComposer
{
    private sealed record Name(string Raw);
    private sealed record Ref(int Num);
    /// <summary>A number, true, false, null or a string, exactly as written in the file.</summary>
    private sealed record Raw(string Text);
    private sealed class Dict : Dictionary<string, object>
    {
        public Dict() : base(StringComparer.Ordinal) { }
        public Dict(Dict other) : base(other, StringComparer.Ordinal) { }
    }
    private sealed record StreamObj(Dict Head, byte[] Data, int Start, int Length);

    private sealed class Source
    {
        public required Dict Catalog;
        public object? Info;
        public readonly List<int> Pages = [];
        public readonly Dictionary<string, object> NamedByString = new(StringComparer.Ordinal), NamedByName = new(StringComparer.Ordinal);
        public readonly HashSet<int> LiveWidgets = [], DeadWidgets = [];
        public List<object> Fields = [];
    }

    private static readonly Raw Null = new("null");
    private readonly Dictionary<int, object> _objects = [];
    private readonly HashSet<int> _livePages = [], _deadPages = [];
    private int _next = 1;

    /// <summary>Decrypts a PDF and writes every object plainly, the form <see cref="Compose"/> reads. Reuse it when building several files from one source.</summary>
    public static byte[] Prepare(byte[] pdf, string? password) =>
        QpdfNativeOptimizer.Rewrite(pdf, password, objectStreams: false) ?? throw new InvalidDataException("The document structure could not be read.");

    /// <param name="prepared">Sources from <see cref="Prepare"/>.</param>
    /// <param name="keepAttachments">False for extract and split, where every part would otherwise carry all files attached to the whole document.</param>
    public static byte[] Compose(IReadOnlyList<byte[]> prepared, IReadOnlyList<PagePick> picks, bool keepAttachments, CancellationToken ct = default)
    {
        if (picks.Count == 0) throw new ArgumentException("No pages selected.", nameof(picks));
        byte[] plain = new PdfComposer().Build(prepared, picks, keepAttachments, ct);
        ct.ThrowIfCancellationRequested();
        return QpdfNativeOptimizer.Rewrite(plain, null, objectStreams: true) ?? throw new InvalidDataException("The new document failed its structure check.");
    }

    /// <summary>How many attached files, and how many scripts or actions that run something, a document holds.</summary>
    public static (int Files, int Scripts) CountHidden(byte[] prepared)
    {
        var c = new PdfComposer();
        string version = "1.4";
        Source doc = c.Load(prepared, ref version);
        int files = 0, scripts = 0;
        void Names(object? tree, ref int n, int depth)
        {
            if (depth > 50 || tree is not Dict d) return;
            if (c.Get(d, "/Names") is List<object> pairs) n += pairs.Count / 2;
            foreach (object kid in c.Get(d, "/Kids") as List<object> ?? []) Names(c.Resolve(kid), ref n, depth + 1);
        }
        if (c.Get(doc.Catalog, "/Names") is Dict names) { Names(c.Get(names, "/EmbeddedFiles"), ref files, 0); Names(c.Get(names, "/JavaScript"), ref scripts, 0); }
        foreach (int p in doc.Pages)
            files += (c.Get((Dict)c._objects[p], "/Annots") as List<object> ?? []).Count(a => c.Resolve(a) is Dict d && c.Get(d, "/Subtype") is Name { Raw: "/FileAttachment" });
        void Look(object o, int depth)
        {
            if (depth > 500) return;
            if (o is StreamObj s) o = s.Head;
            if (o is List<object> list) foreach (object v in list) Look(v, depth + 1);
            if (o is not Dict d) return;
            if (c.Get(d, "/AA") is Dict aa) scripts += aa.Count;
            foreach (string k in s_actions) if (c.Runs(d, k)) scripts++;
            foreach (var (k, v) in d) if (k != "/AA") Look(v, depth + 1);
        }
        foreach (object o in c._objects.Values.ToList()) Look(o, 0);
        return (files, scripts);
    }

    private static readonly string[] s_actions = ["/A", "/OpenAction", "/Next"];

    private bool Runs(Dict d, string key) => Get(d, key) is Dict a && Get(a, "/S") is Name { Raw: "/JavaScript" or "/Launch" or "/ImportData" };

    /// <summary>The same document without hidden data. Visible content is untouched.</summary>
    /// <param name="hiddenData">Properties, thumbnails, private program data.</param>
    public static byte[] Clean(byte[] prepared, bool hiddenData, bool bookmarks, bool files, bool scripts)
    {
        var c = new PdfComposer();
        string version = "1.4";
        Source doc = c.Load(prepared, ref version);
        if (bookmarks) { doc.Catalog.Remove("/Outlines"); if (c.Get(doc.Catalog, "/PageMode") is Name { Raw: "/UseOutlines" }) doc.Catalog.Remove("/PageMode"); }
        var inNames = c.Get(doc.Catalog, "/Names") as Dict;
        if (scripts) inNames?.Remove("/JavaScript");
        if (files)
        {
            doc.Catalog.Remove("/AF");
            doc.Catalog.Remove("/Collection");
            inNames?.Remove("/EmbeddedFiles");
            foreach (int p in doc.Pages)
                if (c.Get((Dict)c._objects[p], "/Annots") is List<object> annots)
                    annots.RemoveAll(a => c.Resolve(a) is Dict d && c.Get(d, "/Subtype") is Name { Raw: "/FileAttachment" });
        }
        // The result is a changed file, so its signatures cannot be valid, and they hold the certificate of the signer. What they show on the page stays.
        if (c.Get(doc.Catalog, "/AcroForm") is Dict form && c.Get(form, "/Fields") is List<object>)
        {
            c.PruneForm(doc);
            form["/Fields"] = doc.Fields;
            form.Remove("/SigFlags");
            if (doc.Fields.Count == 0 && !form.ContainsKey("/XFA")) doc.Catalog.Remove("/AcroForm");
        }
        doc.Catalog.Remove("/Perms");
        doc.Catalog.Remove("/DSS");
        if (hiddenData || scripts || files) foreach (object o in c._objects.Values.ToList()) c.Scrub(o, 0, hiddenData, scripts, files);
        return QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(doc.Catalog), hiddenData ? null : doc.Info, CancellationToken.None), null, objectStreams: true)
            ?? throw new InvalidDataException("The cleaned document failed its structure check.");
    }

    /// <summary>
    /// Notes that stay upright on a turned page get an appearance that is turned back, so that flattening, which knows nothing of that wish,
    /// draws them as readers show them. Null when the document has none.
    /// </summary>
    public static byte[]? StandNotesUp(byte[] prepared, IReadOnlyCollection<int> pages)
    {
        var c = new PdfComposer();
        string version = "1.4";
        Source doc = c.Load(prepared, ref version);
        bool any = false;
        foreach (int p in pages.Where(p => p < doc.Pages.Count))
        {
            var page = (Dict)c._objects[doc.Pages[p]];
            int turn = c.Get(page, "/Rotate") is Raw r ? (((int)c.Number(r) % 360) + 360) % 360 : 0;
            if (turn is not (90 or 180 or 270) || c.Get(page, "/Annots") is not List<object> annots) continue;
            Mat back = turn switch { 90 => new(0, 1, -1, 0, 0, 0), 180 => new(-1, 0, 0, -1, 0, 0), _ => new(0, -1, 1, 0, 0, 0) };
            foreach (object a in annots)
            {
                if (c.Resolve(a) is not Dict note || c.Get(note, "/F") is not Raw f || ((int)c.Number(f) & 16) == 0) continue;
                if (c.Get(note, "/Rect") is not List<object> { Count: 4 } box || c.Get(note, "/AP") is not Dict looks) continue;
                object? shown = c.Get(looks, "/N");
                if (shown is Dict states) shown = c.Get(note, "/AS") is Name now ? c.Get(states, now.Raw) : null;
                if (shown is not StreamObj look) continue;
                double[] b = [.. box.Select(v => c.Number(c.Resolve(v)))];
                double left = Math.Min(b[0], b[2]), top = Math.Max(b[1], b[3]), w = Math.Abs(b[2] - b[0]), h = Math.Abs(b[3] - b[1]);
                // The upper left corner stays where it is.
                Area place = Area.Of(back, 0, -h, w, 0);
                note["/Rect"] = new List<object> { Real(left + place.L), Real(top + place.B), Real(left + place.R), Real(top + place.T) };
                Mat m = c.MatrixOf(c.Get(look.Head, "/Matrix")).Then(back);
                var head = new Dict(look.Head) { ["/Matrix"] = new List<object> { Real(m.A), Real(m.B), Real(m.C), Real(m.D), Real(m.E), Real(m.F) } };
                note["/AP"] = new Dict { ["/N"] = new Ref(c.Add(look with { Head = head })) };
                note["/F"] = Num((int)c.Number(f) & ~16);
                any = true;
            }
        }
        return !any ? null : QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(doc.Catalog), doc.Info, CancellationToken.None), null, objectStreams: true);
    }

    /// <summary>The same document with form fields, but without comments, links and signatures on its pages.</summary>
    public static byte[] OnlyFields(byte[] prepared)
    {
        var c = new PdfComposer();
        string version = "1.4";
        Source doc = c.Load(prepared, ref version);
        foreach (int p in doc.Pages)
            if (c.Get((Dict)c._objects[p], "/Annots") is List<object> annots)
                annots.RemoveAll(a => c.Resolve(a) is not Dict d || c.Get(d, "/Subtype") is not Name { Raw: "/Widget" } || c.IsSignature(d, null, 0));
        return QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(doc.Catalog), doc.Info, CancellationToken.None), null, objectStreams: true)
            ?? throw new InvalidDataException("The form could not be read.");
    }

    /// <summary>
    /// Flattening draws notes and fields into the page and drops everything else that lies on it, links too, which have nothing to draw. So the links wait
    /// under another name meanwhile. Null when there are none.
    /// </summary>
    public static byte[]? Links(byte[] prepared, bool setAside)
    {
        const string aside = "/KKLinks";
        var c = new PdfComposer();
        string version = "1.4";
        Source doc = c.Load(prepared, ref version);
        bool any = false;
        foreach (int number in doc.Pages)
        {
            var page = (Dict)c._objects[number];
            if (setAside)
            {
                if (c.Get(page, "/Annots") is not List<object> annots) continue;
                List<object> links = [.. annots.Where(a => c.Resolve(a) is Dict note && c.Get(note, "/Subtype") is Name { Raw: "/Link" }
                    && (note.ContainsKey("/Dest") || c.Get(note, "/A") is Dict act && c.Get(act, "/S") is Name { Raw: "/URI" or "/GoTo" or "/GoToR" }))];
                if (links.Count == 0) continue;
                page[aside] = links;
                List<object> rest = [.. annots.Where(a => c.Resolve(a) is not Dict note || c.Get(note, "/Subtype") is not Name { Raw: "/Link" })];
                if (rest.Count > 0) page["/Annots"] = rest; else page.Remove("/Annots");
            }
            else
            {
                if (c.Get(page, aside) is not List<object> links) continue;
                page["/Annots"] = (List<object>)[.. c.Get(page, "/Annots") as List<object> ?? [], .. links];
                page.Remove(aside);
            }
            any = true;
        }
        return !any ? null : QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(doc.Catalog), doc.Info, CancellationToken.None), null, objectStreams: true);
    }

    /// <summary>The parts of a document that may outlive a redaction. Everything else (properties, scripts, attachments, the reading structure) goes.</summary>
    private static readonly string[] s_keptByBurn = ["/Type", "/Version", "/Pages", "/Outlines", "/AcroForm", "/PageLabels", "/PageMode", "/PageLayout", "/ViewerPreferences", "/Lang", "/OCProperties", "/OutputIntents", "/OpenAction"];

    /// <summary>
    /// Replaces pages by pictures of them. Nothing of the old page stays except its size and its jumps to other pages. The other pages keep
    /// their text, links, notes and form fields.
    /// </summary>
    /// <param name="reveals">Whether a text would give away what was blacked out. The second value asks for the strict reading, for headings and names that nobody misses.</param>
    /// <param name="without">A text with what was blacked out taken out of it; the same text when there is nothing of it inside. The second value: the text can be seen on a page, where a single common word is left alone.</param>
    /// <param name="files">How many attached files were taken out. Nobody can tell what stands in them.</param>
    /// <param name="burned">The boxes of each page that has some.</param>
    /// <param name="picture">Makes the picture of a page. Asked only for pages in <paramref name="asPicture"/> and pages that cannot be cut.</param>
    /// <param name="why">Gets the reason for each page that could not be cut.</param>
    /// <param name="cut">What was taken out of each page that kept its text.</param>
    public static byte[] Burn(byte[] prepared, IReadOnlyDictionary<int, List<PdfRect>> burned, Func<int, BurnedPage> picture, IReadOnlySet<int> asPicture, Func<string, bool, bool> reveals, Func<string, bool, string> without, Dictionary<int, string> why, out Dictionary<int, CutReport> cut, out int files)
    {
        var c = new PdfComposer();
        string version = "1.5";
        Source doc = c.Load(prepared, ref version);
        c._livePages.UnionWith(doc.Pages);
        files = c.Get(doc.Catalog, "/Names") is Dict names && names.TryGetValue("/EmbeddedFiles", out object? attached) ? c.CountFiles(attached, 0) : 0;
        c.ReadAnnotations(doc);
        c.RepairLinks(doc);
        foreach (int num in doc.Pages)
        {
            var page = (Dict)c._objects[num];
            foreach (string k in new[] { "/AF", "/B" }) page.Remove(k);
            if (page.GetValueOrDefault("/Annots") is List<object> carriers)
                files += carriers.RemoveAll(a => c.Resolve(a) is Dict d && c.Get(d, "/Subtype") is Name { Raw: "/FileAttachment" or "/Sound" or "/Movie" or "/Screen" or "/RichMedia" or "/3D" });
            if (page.GetValueOrDefault("/Annots") is List<object> annots)
                annots.RemoveAll(a => c.Resolve(a) is Dict d && c.Get(d, "/Subtype") is Name { Raw: "/Link" } && c.LinkText(d).Any(t => reveals(t, false)));
        }
        cut = [];
        foreach (var (index, rects) in burned)
        {
            var page = (Dict)c._objects[doc.Pages[index]];
            if (!asPicture.Contains(index))
                try { cut[index] = c.CutPage(doc, page, rects); continue; }
                catch (Exception ex) when (ex is CannotCutException or InvalidDataException or FormatException or IndexOutOfRangeException or ArgumentException or InvalidCastException or NotSupportedException)
                {
                    why[index] = ex is CannotCutException ? ex.Message : ex.GetType().Name;
                }
            c.BurnPage(doc, page, picture(index));
        }
        c.PruneForm(doc);

        Dict old = doc.Catalog;
        var catalog = new Dict();
        foreach (string k in s_keptByBurn) if (old.TryGetValue(k, out object? v)) catalog[k] = v;
        doc.Catalog = catalog;
        var root = new Dict { ["/Type"] = new Name("/Pages"), ["/Kids"] = doc.Pages.Select(p => (object)new Ref(p)).ToList(), ["/Count"] = Num(doc.Pages.Count) };
        int rootNum = c.Add(root);
        foreach (int p in doc.Pages) ((Dict)c._objects[p])["/Parent"] = new Ref(rootNum);
        catalog["/Pages"] = new Ref(rootNum);
        if (catalog.TryGetValue("/OpenAction", out object? open))
        {
            object? dest = c.Resolve(open) is Dict a ? (c.Get(a, "/S") is Name { Raw: "/GoTo" } ? a.GetValueOrDefault("/D") : null) : open;
            if (c.Target(doc, dest) is { } t) catalog["/OpenAction"] = t.Explicit; else catalog.Remove("/OpenAction");
        }
        c.JoinOutlines(catalog, [doc]);
        if (c.Get(catalog, "/Outlines") is Dict outlines) c.NeutralTitles(doc, outlines, reveals, 0);
        c.JoinForms(catalog, [doc], whole: false);
        int layer = 0, field = 0;
        if (c.AnyText(catalog.GetValueOrDefault("/PageLabels"), t => reveals(t, true), [], 0)) catalog.Remove("/PageLabels");
        if (c.Get(catalog, "/OCProperties") is Dict layers) c.MaskTexts(layers, t => reveals(t, true) ? $"Layer {++layer}" : null, [], 0);
        foreach (object f in doc.Fields) c.NeutralFieldNames(f, reveals, ref field, 0);
        foreach (object o in c._objects.Values.ToList()) c.Scrub(o, 0, hidden: true, scripts: true, files: true);
        c.SweepTexts(doc, without);
        return QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(catalog), null, CancellationToken.None), null, objectStreams: true)
            ?? throw new InvalidDataException("The redacted document failed its structure check.");
    }

    private void BurnPage(Source doc, Dict page, BurnedPage picture)
    {
        List<object> links = KeptLinks(doc, page);
        foreach (string k in page.Keys.ToList()) if (k is not ("/Type" or "/MediaBox" or "/CropBox" or "/Rotate" or "/UserUnit")) page.Remove(k);
        var image = new Dict
        {
            ["/Type"] = new Name("/XObject"), ["/Subtype"] = new Name("/Image"), ["/Width"] = Num(picture.Width), ["/Height"] = Num(picture.Height),
            ["/ColorSpace"] = new Name(picture.Gray ? "/DeviceGray" : "/DeviceRGB"), ["/BitsPerComponent"] = Num(8), ["/Filter"] = new Name("/FlateDecode"),
            ["/DecodeParms"] = new Dict { ["/Predictor"] = Num(15), ["/Colors"] = Num(picture.Gray ? 1 : 3), ["/Columns"] = Num(picture.Width) }, ["/Length"] = Num(picture.Data.Length)
        };
        byte[] draw = Encoding.ASCII.GetBytes("q " + string.Join(' ', picture.Matrix.Select(v => v.ToString("0.#####", CultureInfo.InvariantCulture))) + " cm /P Do Q");
        page["/Resources"] = new Dict { ["/XObject"] = new Dict { ["/P"] = new Ref(Add(new StreamObj(image, picture.Data, 0, picture.Data.Length))) } };
        page["/Contents"] = new Ref(Add(new StreamObj(new Dict { ["/Length"] = Num(draw.Length) }, draw, 0, draw.Length)));
        if (links.Count > 0) page["/Annots"] = links;
    }

    /// <summary>The jumps of a redacted page to other pages. Its form fields are no longer fields.</summary>
    private List<object> KeptLinks(Source doc, Dict page)
    {
        var links = new List<object>();
        foreach (object a in page.GetValueOrDefault("/Annots") as List<object> ?? [])
        {
            if (a is Ref w && doc.LiveWidgets.Remove(w.Num)) { doc.DeadWidgets.Add(w.Num); continue; }
            // A jump inside the document says nothing about the page; web addresses and notes might.
            if (Resolve(a) is Dict d && Get(d, "/Subtype") is Name { Raw: "/Link" } && DestinationOf(d) is { } at && Target(doc, at.Holder[at.Key]) is { } t && d.TryGetValue("/Rect", out object? rect))
                links.Add(new Ref(Add(new Dict { ["/Type"] = new Name("/Annot"), ["/Subtype"] = new Name("/Link"), ["/Rect"] = Resolve(rect), ["/Border"] = new List<object> { Num(0), Num(0), Num(0) }, ["/Dest"] = t.Explicit })));
        }
        return links;
    }

    /// <summary>A document of its own with just the picture.</summary>
    public static byte[] PicturePage(BurnedPage picture, PdfPageSize size)
    {
        var c = new PdfComposer();
        var page = new Dict { ["/Type"] = new Name("/Page"), ["/MediaBox"] = new List<object> { Num(0), Num(0), Real(size.WidthPt), Real(size.HeightPt) } };
        c.BurnPage(new Source { Catalog = [] }, page, picture with { Matrix = [size.WidthPt, 0, 0, size.HeightPt, 0, 0] });
        var root = new Dict { ["/Type"] = new Name("/Pages"), ["/Kids"] = new List<object> { new Ref(c.Add(page)) }, ["/Count"] = Num(1) };
        page["/Parent"] = new Ref(c.Add(root));
        return c.Write("1.5", c.Add(new Dict { ["/Type"] = new Name("/Catalog"), ["/Pages"] = page["/Parent"] }), null, CancellationToken.None);
    }

    private static Raw Real(double v) => new(v.ToString("0.#####", CultureInfo.InvariantCulture));

    private IEnumerable<string> LinkText(Dict link)
    {
        foreach (string k in new[] { "/Contents", "/Dest" }) if (Get(link, k) is Raw or Name) yield return Readable(Get(link, k)!);
        if (Get(link, "/A") is not Dict a) yield break;
        foreach (string k in new[] { "/URI", "/D", "/F" }) if (Get(a, k) is Raw or Name) yield return Readable(Get(a, k)!);
    }

    private static string Readable(object o) => o is Name n ? n.Raw : TextOf(o);

    private void NeutralTitles(Source doc, Dict parent, Func<string, bool, bool> reveals, int depth)
    {
        var seen = new HashSet<Dict>(ReferenceEqualityComparer.Instance);
        for (Dict? item = Get(parent, "/First") as Dict; item is not null && depth < 100 && seen.Add(item); item = Get(item, "/Next") as Dict)
        {
            foreach (string k in item.Keys.ToList()) if (k is not ("/Title" or "/Parent" or "/Prev" or "/Next" or "/First" or "/Last" or "/Count" or "/Dest" or "/A" or "/C" or "/F")) item.Remove(k);
            var at = DestinationOf(item);
            int page = at is { } d && Target(doc, d.Holder[d.Key]) is { } t ? doc.Pages.IndexOf(t.Page) : -1;
            // Only jumps inside the document stay; another action could carry an address or a file name.
            object? explicitDest = page >= 0 ? Target(doc, at!.Value.Holder[at.Value.Key])!.Value.Explicit : null;
            item.Remove("/A"); item.Remove("/Dest");
            if (explicitDest is not null) item["/Dest"] = explicitDest;
            if (reveals(TextOf(Get(item, "/Title") ?? Null), true)) item["/Title"] = Text(page >= 0 ? $"Page {page + 1}" : "Section");
            NeutralTitles(doc, item, reveals, depth + 1);
        }
    }

    private void NeutralFieldNames(object field, Func<string, bool, bool> reveals, ref int count, int depth)
    {
        if (depth > 100 || Resolve(field) is not Dict d) return;
        foreach (string k in new[] { "/TU", "/TM" }) if (reveals(TextOf(Get(d, k) ?? Null), true)) d.Remove(k);
        if (reveals(TextOf(Get(d, "/DV") ?? Null), true)) d.Remove("/DV");
        if (reveals(TextOf(Get(d, "/T") ?? Null), true)) d["/T"] = Text($"Field {++count}");
        foreach (object kid in Get(d, "/Kids") as List<object> ?? []) NeutralFieldNames(kid, reveals, ref count, depth + 1);
    }

    private bool AnyText(object? o, Func<string, bool> test, HashSet<int> seen, int depth)
    {
        if (depth > 100 || o is null || (o is Ref r && !seen.Add(r.Num))) return false;
        return Resolve(o) switch
        {
            Raw raw => TextOf(raw) is { Length: > 0 } t && test(t),
            List<object> list => list.Any(v => AnyText(v, test, seen, depth + 1)),
            Dict d => d.Values.Any(v => AnyText(v, test, seen, depth + 1)),
            _ => false
        };
    }

    /// <summary>Replaces the texts for which <paramref name="mask"/> has another one.</summary>
    private void MaskTexts(object o, Func<string, string?> mask, HashSet<int> seen, int depth)
    {
        if (depth > 100) return;
        object? Next(object v)
        {
            if (Resolve(v) is Raw raw) return TextOf(raw) is { Length: > 0 } t && mask(t) is { } other ? Text(other) : null;
            if (v is not Ref r || seen.Add(r.Num)) MaskTexts(Resolve(v), mask, seen, depth + 1);
            return null;
        }
        if (o is List<object> list) for (int i = 0; i < list.Count; i++) list[i] = Next(list[i]) ?? list[i];
        if (o is Dict d) foreach (string k in d.Keys.ToList()) d[k] = Next(d[k]) ?? d[k];
    }

    /// <summary>The document with every note, stamp and field blacked out that shows what is to go; null when none does.</summary>
    public static byte[]? BlackNotes(byte[] prepared, Func<string, bool, string> without)
    {
        var c = new PdfComposer();
        string version = "1.5";
        Source doc = c.Load(prepared, ref version);
        List<Dict> notes = [.. c.NotesThatShow(doc, without, true).Where(d => d.ContainsKey("/AP"))];
        if (notes.Count == 0) return null;
        foreach (Dict d in notes)
        {
            double[] r = [.. ((List<object>)c.Get(d, "/Rect")!).Select(c.Number)];
            string w = Real(Math.Abs(r[2] - r[0])).Text, h = Real(Math.Abs(r[3] - r[1])).Text;
            d["/AP"] = new Dict { ["/N"] = c.Packed(new Dict { ["/Type"] = new Name("/XObject"), ["/Subtype"] = new Name("/Form"), ["/BBox"] = new List<object> { Num(0), Num(0), new Raw(w), new Raw(h) } }, Encoding.ASCII.GetBytes($"0 g 0 0 {w} {h} re f")) };
            foreach (string k in new[] { "/MK", "/AS", "/Contents", "/RC" }) d.Remove(k);
            // A field is drawn again from its value
            d.Remove("/V");
            if (c.Get(d, "/Parent") is Dict field) field.Remove("/V");
        }
        return WholeFile(c, doc, version) ?? throw new InvalidDataException("The document failed its structure check.");
    }

    /// <summary>The document with a form that lists nothing, for pages whose fields lost theirs. Null when there is a form.</summary>
    public static byte[]? WithEmptyForm(byte[] prepared)
    {
        var c = new PdfComposer();
        string version = "1.5";
        Source doc = c.Load(prepared, ref version);
        if (c.Get(doc.Catalog, "/AcroForm") is Dict) return null;
        doc.Catalog["/AcroForm"] = new Dict { ["/Fields"] = new List<object>() };
        return WholeFile(c, doc, version);
    }

    /// <summary>The pages (from 0) with a note that says how to draw it but holds no drawing.</summary>
    public static List<int> PagesWithBareNotes(byte[] prepared, IEnumerable<int> pages)
    {
        var c = new PdfComposer();
        string version = "1.5";
        Source doc = c.Load(prepared, ref version);
        return [.. pages.Where(p => p >= 0 && p < doc.Pages.Count && (c.Get((Dict)c._objects[doc.Pages[p]], "/Annots") as List<object> ?? [])
            .Any(a => c.Resolve(a) is Dict d && !d.ContainsKey("/AP") && c.Get(d, "/Subtype") is Name { Raw: not ("/Link" or "/Popup" or "/Widget") }))];
    }

    /// <summary>Notes, stamps and fields (with the field they belong to) on whose face the text can be read.</summary>
    /// <param name="seen">For the blacked out ones. Otherwise those that only show a single common word.</param>
    private HashSet<Dict> NotesThatShow(Source doc, Func<string, bool, string> without, bool seen)
    {
        var found = new HashSet<Dict>(ReferenceEqualityComparer.Instance);
        foreach (int num in doc.Pages)
            foreach (object a in Get((Dict)_objects[num], "/Annots") as List<object> ?? [])
            {
                if (Resolve(a) is not Dict d || !d.ContainsKey("/AP") || Get(d, "/Rect") is not List<object> { Count: 4 }) continue;
                bool Says(object? o) => TextOf(o ?? Null) is { Length: > 0 } t && !ReferenceEquals(without(t, seen), t);
                Dict? parent = null;
                bool shown = Get(d, "/Subtype") is Name { Raw: "/Widget" }
                    ? Says(Get(d, "/V")) || (parent = Get(d, "/Parent") as Dict) is not null && Says(Get(parent, "/V")) || Get(d, "/MK") is Dict mk && Says(Get(mk, "/CA"))
                    : Get(d, "/Subtype") is Name { Raw: "/FreeText" or "/Stamp" or "/Line" or "/PolyLine" or "/Polygon" or "/Redact" } && (Says(Get(d, "/Contents")) || Says(Get(d, "/RC")));
                if (!shown) continue;
                found.Add(d);
                if (parent is not null) found.Add(parent);
            }
        return found;
    }

    private int CountFiles(object? tree, int depth) => depth > 60 || Resolve(tree ?? Null) is not Dict d ? 0
        : (Get(d, "/Names") as List<object> ?? []).Count / 2 + (Get(d, "/Kids") as List<object> ?? []).Sum(k => CountFiles(k, depth + 1));

    /// <summary>
    /// What was blacked out can stand anywhere else in the file: in a comment, the choices of a field, the words for a screen reader, a remark between drawing
    /// commands. It is taken out of every text that is left, on the pages without a black box too.
    /// </summary>
    private void SweepTexts(Source doc, Func<string, bool, string> without)
    {
        bool Says(object? o) => TextOf(o ?? Null) is { Length: > 0 } t && !ReferenceEquals(without(t, false), t);
        // They show a word that also stands under a box, like "Total": what is seen and what is stored stay the same
        HashSet<Dict> stays = NotesThatShow(doc, without, false);
        stays.ExceptWith(NotesThatShow(doc, without, true));

        object? Clean(object? v) => v is Raw raw && Says(raw) ? Text(without(TextOf(raw), false)) : null;
        void Walk(object o, int depth)
        {
            if (depth > 100) return;
            // Bytes that are no text: the colours of a palette
            if (o is List<object> list && !(list.Count > 0 && list[0] is Name { Raw: "/Indexed" or "/I" }))
                for (int i = 0; i < list.Count; i++) { if (Clean(list[i]) is { } other) list[i] = other; else Walk(list[i], depth + 1); }
            if (o is Dict d && !d.ContainsKey("/ByteRange") && !stays.Contains(d))
                foreach (string k in d.Keys.ToList())
                {
                    if (k is "/M" or "/CreationDate" or "/ModDate" or "/DA" or "/ID" && d.ContainsKey("/Size")) continue;
                    if (Clean(d[k]) is { } other) d[k] = other; else Walk(d[k], depth + 1);
                }
        }
        foreach (int num in _objects.Keys.ToList())
        {
            if (Clean(_objects[num]) is { } other) _objects[num] = other;
            else Walk(_objects[num] is StreamObj s ? s.Head : _objects[num], 0);
        }

        // Between the drawing commands: words for a screen reader, and remarks
        var drawn = new HashSet<int>();
        foreach (int num in doc.Pages)
            foreach (object part in ((Dict)_objects[num]).GetValueOrDefault("/Contents") is { } all ? all is List<object> l ? l : Resolve(all) as List<object> ?? [all] : [])
                if (part is Ref r) drawn.Add(r.Num);
        drawn.UnionWith(_objects.Where(o => o.Value is StreamObj s && Get(s.Head, "/Subtype") is Name { Raw: "/Form" }).Select(o => o.Key));
        foreach (int num in drawn)
        {
            if (_objects.GetValueOrDefault(num) is not StreamObj s) continue;
            string body;
            try { body = Encoding.Latin1.GetString(Decoded(s)); }
            catch (CannotCutException) { continue; }
            if (!body.Contains('%') && !body.Contains("/Alt") && !body.Contains("/ActualText") && !body.Contains("/E")) continue;
            string clean = SpokenText().Replace(body, m => Says(new Raw(m.Groups[2].Value)) ? m.Groups[1].Value + "()" : m.Value);
            clean = Remark().Replace(clean, m => ReferenceEquals(without(m.Value, false), m.Value) ? m.Value : "%");
            if (clean != body) _objects[num] = Pack(new Dict(s.Head), Encoding.Latin1.GetBytes(clean));
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(/(?:Alt|ActualText|E)\s*)(\((?:\\[\s\S]|[^\\()]|\((?:\\[\s\S]|[^\\()])*\))*\)|<[0-9A-Fa-f\s]*>)")]
    private static partial System.Text.RegularExpressions.Regex SpokenText();
    // Only a whole line, so that a percent sign inside a printed text is no remark
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<=^|[\r\n]|(?:ET|EMC|Q|BT|q|[fSsnWB]) )%[^\r\n]*")]
    private static partial System.Text.RegularExpressions.Regex Remark();

    private void Scrub(object o, int depth, bool hidden, bool scripts, bool files)
    {
        if (depth > 500) return;
        if (o is StreamObj s) o = s.Head;
        if (o is List<object> list) foreach (object v in list) Scrub(v, depth + 1, hidden, scripts, files);
        if (o is not Dict d) return;
        if (hidden) foreach (string k in new[] { "/Metadata", "/PieceInfo", "/LastModified", "/Thumb" }) d.Remove(k);
        if (files) d.Remove("/AF");
        if (scripts)
        {
            d.Remove("/AA");
            foreach (string k in s_actions) if (Runs(d, k)) d.Remove(k);
        }
        foreach (object v in d.Values) Scrub(v, depth + 1, hidden, scripts, files);
    }

    private byte[] Build(IReadOnlyList<byte[]> prepared, IReadOnlyList<PagePick> picks, bool keepAttachments, CancellationToken ct)
    {
        var sources = new SortedDictionary<int, Source>();
        string version = "1.4";
        foreach (int s in picks.Select(p => p.Source).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            sources[s] = Load(prepared[s], ref version);
        }

        var root = new Dict { ["/Type"] = new Name("/Pages") };
        int rootNum = Add(root);
        var kids = new List<object>();
        var copies = new List<(Source Doc, Dict Page)>();
        foreach (PagePick pick in picks)
        {
            Source doc = sources[pick.Source];
            if (pick.Page < 0 || pick.Page >= doc.Pages.Count) throw new ArgumentOutOfRangeException(nameof(picks), $"Page {pick.Page + 1} does not exist.");
            int num = doc.Pages[pick.Page];
            var page = (Dict)_objects[num];
            if (!_livePages.Add(num))
            {
                page = new Dict(page);
                num = Add(page);
                copies.Add((doc, page));
            }
            page["/Parent"] = new Ref(rootNum);
            if (pick.Rotate % 360 != 0) page["/Rotate"] = Num(((Int(page.GetValueOrDefault("/Rotate")) + pick.Rotate) % 360 + 360) % 360);
            kids.Add(new Ref(num));
        }
        foreach (Source doc in sources.Values) _deadPages.UnionWith(doc.Pages.Where(p => !_livePages.Contains(p)));
        root["/Kids"] = kids;
        root["/Count"] = Num(kids.Count);

        Source first = sources.Values.First();
        bool single = sources.Count == 1, whole = single && _deadPages.Count == 0;
        foreach (Source doc in sources.Values)
        {
            ct.ThrowIfCancellationRequested();
            ReadAnnotations(doc);
            if (!whole) RepairLinks(doc);
            PruneForm(doc);
        }
        foreach (var (doc, page) in copies) CopyAnnotations(doc, page);

        Dict catalog = single ? first.Catalog : new Dict { ["/Type"] = new Name("/Catalog") };
        catalog["/Pages"] = new Ref(rootNum);
        catalog.Remove("/Perms"); // rights and signatures were given to the old document
        catalog.Remove("/DSS");
        bool sameOrder = single && picks.Select(p => p.Page).SequenceEqual(Enumerable.Range(0, first.Pages.Count));
        if (!sameOrder) { catalog.Remove("/PageLabels"); catalog.Remove("/Threads"); }
        if (!whole)
        {
            catalog.Remove("/StructTreeRoot"); // describes the old page set
            catalog.Remove("/MarkInfo");
            catalog.Remove("/Dests"); // links now name their page directly
            if (Get(catalog, "/OpenAction") is { } open && PointsToDeadPage(first, open)) catalog.Remove("/OpenAction");
            JoinOutlines(catalog, sources.Values);
        }
        JoinForms(catalog, [.. sources.Values], whole);
        JoinNames(catalog, [.. sources.Values], whole, keepAttachments);
        if (!single)
        {
            JoinLayers(catalog, sources.Values);
            if (first.Catalog.TryGetValue("/Lang", out object? lang)) catalog["/Lang"] = lang;
        }
        return Write(version, Add(catalog), single ? first.Info : null, ct);
    }

    // ---- reading ----

#if INCLUDE_QA_TOOLS
    /// <summary>For tests: as if no document could be read here. Every tool must then still give a right result, or say why not.</summary>
    internal static bool ReadsNothing { get; set; } = Environment.GetEnvironmentVariable("KK_ODD") == "1";
#endif

    private Source Load(byte[] pdf, ref string version)
    {
#if INCLUDE_QA_TOOLS
        if (ReadsNothing) throw new InvalidDataException("made up: the document structure could not be read.");
#endif
        string head = Encoding.ASCII.GetString(pdf, 0, Math.Min(8, pdf.Length));
        if (head.StartsWith("%PDF-", StringComparison.Ordinal) && string.CompareOrdinal(head[5..], version) > 0) version = head[5..];
        int offset = _next - 1, at = pdf.AsSpan().LastIndexOf("startxref"u8);
        if (at < 0) throw new InvalidDataException("No cross-reference table.");
        var r = new Reader(pdf, at + 9, offset);
        r.Seek(int.Parse(r.Token(), CultureInfo.InvariantCulture));
        if (r.Token() != "xref") throw new InvalidDataException("Unexpected cross-reference form.");
        int start = int.Parse(r.Token(), CultureInfo.InvariantCulture), count = int.Parse(r.Token(), CultureInfo.InvariantCulture);
        var places = new List<(int Num, int At)>(count);
        for (int i = 0; i < count; i++)
        {
            int place = int.Parse(r.Token(), CultureInfo.InvariantCulture);
            r.Token();
            if (r.Token() == "n") places.Add((start + i, place));
        }
        if (r.Token() != "trailer") throw new InvalidDataException("No trailer.");
        var trailer = (Dict)r.Value();
        foreach (var (num, place) in places) _objects[num + offset] = r.ObjectAt(place, num);
        _next = offset + start + count;

        var doc = new Source { Catalog = Get(trailer, "/Root") as Dict ?? throw new InvalidDataException("No catalog."), Info = trailer.GetValueOrDefault("/Info") };
        if (Get(doc.Catalog, "/Pages") is not Dict tree) throw new InvalidDataException("No page tree.");
        var seen = new HashSet<Dict>(ReferenceEqualityComparer.Instance) { tree };
        FlattenPages(tree, [], doc, seen, 0);
        if (Get(doc.Catalog, "/Dests") is Dict old) foreach (var (k, v) in old) doc.NamedByName[k] = v;
        if (Get(doc.Catalog, "/Names") is Dict names && Get(names, "/Dests") is Dict destTree)
            foreach (var (key, value) in NameTree(destTree, 0)) doc.NamedByString.TryAdd(TextOf(key), value);
        return doc;
    }

    private static readonly string[] s_inherited = ["/Resources", "/MediaBox", "/CropBox", "/Rotate"];

    private void FlattenPages(Dict node, Dict inherited, Source doc, HashSet<Dict> seen, int depth)
    {
        if (depth > 200) throw new InvalidDataException("The page tree is too deep.");
        var pass = new Dict(inherited);
        foreach (string k in s_inherited) if (node.TryGetValue(k, out object? v)) pass[k] = v;
        if (Get(node, "/Kids") is not List<object> kids) return;
        foreach (object kid in kids)
        {
            if (Resolve(kid) is not Dict d) continue;
            if (d.ContainsKey("/Kids"))
            {
                if (seen.Add(d)) FlattenPages(d, pass, doc, seen, depth + 1);
                continue;
            }
            int num = kid is Ref r && seen.Add(d) ? r.Num : Add(d = new Dict(d));
            foreach (var (k, v) in pass) d.TryAdd(k, v);
            doc.Pages.Add(num);
        }
    }

    private IEnumerable<(object Key, object Value)> NameTree(Dict node, int depth)
    {
        if (depth > 60) yield break;
        if (Get(node, "/Names") is List<object> pairs)
            for (int i = 0; i + 1 < pairs.Count; i += 2) yield return (Resolve(pairs[i]), pairs[i + 1]);
        if (Get(node, "/Kids") is List<object> kids)
            foreach (object kid in kids)
                if (Resolve(kid) is Dict d) foreach (var pair in NameTree(d, depth + 1)) yield return pair;
    }

    // ---- links and bookmarks ----

    /// <summary>The page a destination leads to, with the destination in its explicit form. Null when it cannot be found out.</summary>
    private (int Page, List<object> Explicit)? Target(Source doc, object? dest, int depth = 0)
    {
        object? d = dest is null ? null : Resolve(dest);
        if (depth > 5) return null;
        if (d is Name n) return doc.NamedByName.TryGetValue(n.Raw, out object? v1) ? Target(doc, v1, depth + 1) : null;
        if (d is Raw { Text: ['(' or '<', ..] } s) return doc.NamedByString.TryGetValue(TextOf(s), out object? v2) ? Target(doc, v2, depth + 1) : null;
        if (d is Dict holder) return Target(doc, holder.GetValueOrDefault("/D"), depth + 1);
        if (d is not List<object> { Count: > 0 } list) return null;
        if (list[0] is Ref r) return (r.Num, list);
        // Some programs write the page number where the page itself belongs.
        if (list[0] is Raw raw && int.TryParse(raw.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < doc.Pages.Count)
            return (doc.Pages[index], [new Ref(doc.Pages[index]), .. list.Skip(1)]);
        return null;
    }

    /// <summary>Destination of a link, bookmark or action holder: its /Dest, or the /D of its "go to" action.</summary>
    private (Dict Holder, string Key)? DestinationOf(Dict d)
    {
        if (d.ContainsKey("/Dest")) return (d, "/Dest");
        return Get(d, "/A") is Dict a && Get(a, "/S") is Name { Raw: "/GoTo" } && a.ContainsKey("/D") ? (a, "/D") : null;
    }

    private bool PointsToDeadPage(Source doc, object action)
    {
        object? dest = Resolve(action) is Dict a ? (Get(a, "/S") is Name { Raw: "/GoTo" } ? a.GetValueOrDefault("/D") : null) : action;
        return Target(doc, dest) is { } t && _deadPages.Contains(t.Page);
    }

    private void ReadAnnotations(Source doc)
    {
        foreach (int p in doc.Pages)
        {
            var page = (Dict)_objects[p];
            if (Get(page, "/Annots") is not List<object> annots) continue;
            // Each one gets a number of its own, so that forms and copies can refer to it.
            var own = annots.Select(a => a is Ref || Resolve(a) is not Dict d ? a : new Ref(Add(d))).ToList();
            page["/Annots"] = own;
            foreach (Ref a in own.OfType<Ref>())
                if (Resolve(a) is Dict d && Get(d, "/Subtype") is Name { Raw: "/Widget" }) (_livePages.Contains(p) ? doc.LiveWidgets : doc.DeadWidgets).Add(a.Num);
        }
        doc.DeadWidgets.ExceptWith(doc.LiveWidgets);
    }

    private void RepairLinks(Source doc)
    {
        foreach (int p in doc.Pages.Where(_livePages.Contains))
        {
            var page = (Dict)_objects[p];
            if (page.GetValueOrDefault("/Annots") is not List<object> annots) continue;
            annots.RemoveAll(a =>
            {
                if (Resolve(a) is not Dict d || DestinationOf(d) is not { } at || Target(doc, at.Holder[at.Key]) is not { } t) return false;
                if (!_deadPages.Contains(t.Page)) { at.Holder[at.Key] = t.Explicit; return false; }
                if (Get(d, "/Subtype") is Name { Raw: "/Link" }) return true;
                d.Remove("/A"); // a button stays, it just no longer jumps
                return false;
            });
        }
    }

    private void JoinOutlines(Dict catalog, IEnumerable<Source> sources)
    {
        var items = new List<Ref>();
        foreach (Source doc in sources)
            if (Get(doc.Catalog, "/Outlines") is Dict outlines) items.AddRange(LiveItems(doc, outlines, [], 0));
        catalog.Remove("/Outlines");
        if (items.Count == 0) return;
        var root = new Dict { ["/Type"] = new Name("/Outlines") };
        int num = Add(root);
        Chain(root, num, items, open: true);
        catalog["/Outlines"] = new Ref(num);
    }

    private List<Ref> LiveItems(Source doc, Dict parent, HashSet<int> seen, int depth)
    {
        var live = new List<Ref>();
        object? next = parent.GetValueOrDefault("/First");
        while (depth < 100 && next is Ref r && seen.Add(r.Num) && Resolve(r) is Dict item)
        {
            next = item.GetValueOrDefault("/Next");
            List<Ref> children = LiveItems(doc, item, seen, depth + 1);
            bool dead = false;
            if (DestinationOf(item) is { } at && Target(doc, at.Holder[at.Key]) is { } t)
            {
                dead = _deadPages.Contains(t.Page);
                if (!dead) at.Holder[at.Key] = t.Explicit;
            }
            if (dead)
            {
                if (children.Count == 0) continue; // its page is gone
                item.Remove("/Dest"); // still the heading of others
                item.Remove("/A");
            }
            item.Remove("/SE");
            Chain(item, r.Num, children, open: Int(item.GetValueOrDefault("/Count")) > 0);
            live.Add(r);
        }
        return live;
    }

    private void Chain(Dict parent, int parentNum, List<Ref> children, bool open)
    {
        foreach (string k in new[] { "/First", "/Last", "/Count" }) parent.Remove(k);
        if (children.Count == 0) return;
        int visible = 0;
        for (int i = 0; i < children.Count; i++)
        {
            var c = (Dict)Resolve(children[i]);
            c["/Parent"] = new Ref(parentNum);
            if (i > 0) c["/Prev"] = children[i - 1]; else c.Remove("/Prev");
            if (i + 1 < children.Count) c["/Next"] = children[i + 1]; else c.Remove("/Next");
            visible += 1 + Math.Max(0, Int(c.GetValueOrDefault("/Count")));
        }
        parent["/First"] = children[0];
        parent["/Last"] = children[^1];
        parent["/Count"] = Num(open ? visible : -visible);
    }

    // ---- forms ----

    private void PruneForm(Source doc)
    {
        if (Get(doc.Catalog, "/AcroForm") is not Dict form || Get(form, "/Fields") is not List<object> fields) return;
        var seen = new HashSet<int>();
        doc.Fields = [.. fields.Select(f => f is Ref || Resolve(f) is not Dict d ? f : new Ref(Add(d))).Where(f => f is Ref r && KeepField(doc, r, null, false, seen, 0))];
    }

    private bool KeepField(Source doc, Ref field, string? type, bool signed, HashSet<int> seen, int depth)
    {
        if (depth > 100 || !seen.Add(field.Num) || Resolve(field) is not Dict d) return false;
        type = Get(d, "/FT") is Name n ? n.Raw : type;
        signed |= type == "/Sig" && Get(d, "/V") is Dict;
        if (Get(d, "/Kids") is not List<object> kids || kids.Count == 0)
        {
            if (signed) BecomeStamp(d);
            return !signed && !doc.DeadWidgets.Contains(field.Num);
        }
        var live = kids.Select(k => k is Ref || Resolve(k) is not Dict kd ? k : new Ref(Add(kd))).Where(k => k is Ref r && KeepField(doc, r, type, signed, seen, depth + 1)).ToList();
        d["/Kids"] = live;
        return live.Count > 0;
    }

    /// <summary>
    /// A signature covers the exact old file, so it cannot be valid in the new one. An emptied signature field shows as blank in some readers;
    /// what people saw on the page therefore stays as an ordinary stamp.
    /// </summary>
    private static void BecomeStamp(Dict widget)
    {
        foreach (string k in new[] { "/FT", "/T", "/TU", "/TM", "/V", "/DV", "/Ff", "/Kids", "/Parent", "/Lock", "/SV", "/MK", "/DA", "/A", "/AA" }) widget.Remove(k);
        widget["/Subtype"] = new Name("/Stamp");
        widget["/F"] = Num(4 | 64 | 128); // printed, not editable, not movable
    }

    /// <summary>A second copy of a page needs notes and fields of its own; a field needs a new name, or both would share one value.</summary>
    private void CopyAnnotations(Source doc, Dict page)
    {
        page.Remove("/StructParents");
        if (page.GetValueOrDefault("/Annots") is not List<object> annots) return;
        int pageNum = _next - 1;
        foreach (var (num, obj) in _objects) if (ReferenceEquals(obj, page)) { pageNum = num; break; }
        var map = new Dictionary<int, Ref>();
        var copied = new List<object>();
        foreach (object a in annots)
        {
            if (a is not Ref r || Resolve(r) is not Dict d) { copied.Add(a); continue; }
            var c = new Dict(d) { ["/P"] = new Ref(pageNum) };
            c.Remove("/StructParent");
            map[r.Num] = new Ref(Add(c));
            copied.Add(map[r.Num]);
        }
        page["/Annots"] = copied;
        var parents = new Dictionary<int, Ref>();
        foreach (Ref copy in map.Values)
        {
            var c = (Dict)Resolve(copy);
            foreach (string k in c.Keys.ToList()) if (k != "/P" && c[k] is Ref r && map.TryGetValue(r.Num, out Ref? own)) c[k] = own;
            if (Get(c, "/Subtype") is Name { Raw: "/Widget" } && doc.Fields.Count > 0) AttachField(doc, copy, c, parents, 0);
        }
    }

    private void AttachField(Source doc, Ref self, Dict field, Dictionary<int, Ref> parents, int depth)
    {
        if (depth < 100 && field.GetValueOrDefault("/Parent") is Ref up && Resolve(up) is Dict original)
        {
            if (!parents.TryGetValue(up.Num, out Ref? copy))
            {
                var c = new Dict(original) { ["/Kids"] = new List<object>() };
                parents[up.Num] = copy = new Ref(Add(c));
                AttachField(doc, copy, c, parents, depth + 1);
            }
            field["/Parent"] = copy;
            ((List<object>)((Dict)Resolve(copy))["/Kids"]).Add(self);
            return;
        }
        Rename(field, [.. doc.Fields.Select(FieldName)]);
        doc.Fields.Add(self);
    }

    private string FieldName(object field) => Resolve(field) is Dict d && d.TryGetValue("/T", out object? t) ? TextOf(Resolve(t)) : "";

    private void Rename(Dict field, HashSet<string> taken)
    {
        string name = field.TryGetValue("/T", out object? t) ? TextOf(Resolve(t)) : "";
        if (name.Length == 0 || !taken.Contains(name)) return;
        int n = 2;
        while (taken.Contains($"{name}_{n}")) n++;
        field["/T"] = Text($"{name}_{n}");
    }

    private void JoinForms(Dict catalog, List<Source> sources, bool whole)
    {
        var withForm = sources.Where(s => s.Fields.Count > 0).ToList();
        if (withForm.Count == 0) { if (!whole) catalog.Remove("/AcroForm"); }
        if (withForm.Count == 0) return;
        var form = new Dict((Dict)Get(withForm[0].Catalog, "/AcroForm")!);
        form.Remove("/SigFlags");
        if (!whole) form.Remove("/XFA"); // describes the old page set; the ordinary fields stay
        var all = new List<object>();
        var order = new List<object>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (Source doc in withForm)
        {
            var own = (Dict)Get(doc.Catalog, "/AcroForm")!;
            foreach (object f in doc.Fields)
            {
                Rename((Dict)Resolve(f), taken);
                taken.Add(FieldName(f));
                all.Add(f);
            }
            if (Get(own, "/CO") is List<object> co) order.AddRange(co.Where(c => c is Ref r && !doc.DeadWidgets.Contains(r.Num)));
            if (!ReferenceEquals(doc, withForm[0])) AddResources(form, own);
            if (Get(own, "/NeedAppearances") is Raw { Text: "true" } yes) form["/NeedAppearances"] = yes;
        }
        form["/Fields"] = all;
        form.Remove("/CO");
        if (order.Count > 0) form["/CO"] = order;
        catalog["/AcroForm"] = new Ref(Add(form));
    }

    private void AddResources(Dict form, Dict other)
    {
        if (Get(other, "/DR") is not Dict more) return;
        var dr = Get(form, "/DR") is Dict have ? new Dict(have) : [];
        foreach (var (kind, value) in more)
        {
            if (Resolve(value) is not Dict items) { dr.TryAdd(kind, value); continue; }
            var merged = Get(dr, kind) is Dict mine ? new Dict(mine) : [];
            foreach (var (k, v) in items) merged.TryAdd(k, v);
            dr[kind] = merged;
        }
        form["/DR"] = dr;
    }

    // ---- attachments, scripts, layers ----

    private void JoinNames(Dict catalog, List<Source> sources, bool whole, bool keepAttachments)
    {
        if (whole && keepAttachments) return;
        var names = sources.Count == 1 && Get(catalog, "/Names") is Dict old ? new Dict(old) : [];
        if (!whole) names.Remove("/Dests");
        foreach (string kind in new[] { "/EmbeddedFiles", "/JavaScript" })
        {
            names.Remove(kind);
            if (kind == "/EmbeddedFiles" && !keepAttachments) continue;
            var entries = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (Source doc in sources)
                if (Get(doc.Catalog, "/Names") is Dict n && Get(n, kind) is Dict tree)
                    foreach (var (key, value) in NameTree(tree, 0))
                    {
                        string name = TextOf(key), unique = name;
                        for (int i = 2; entries.ContainsKey(unique); i++) unique = $"{name}_{i}";
                        entries[unique] = value;
                    }
            if (entries.Count > 0) names[kind] = new Dict { ["/Names"] = entries.SelectMany(e => new[] { Text(e.Key), e.Value }).ToList() };
        }
        catalog.Remove("/Names");
        if (!keepAttachments) { catalog.Remove("/AF"); catalog.Remove("/Collection"); }
        if (names.Count > 0) catalog["/Names"] = names;
    }

    private void JoinLayers(Dict catalog, IEnumerable<Source> sources)
    {
        var groups = new List<object>();
        var lists = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        foreach (Source doc in sources)
        {
            if (Get(doc.Catalog, "/OCProperties") is not Dict props) continue;
            var own = Get(props, "/OCGs") as List<object> ?? [];
            groups.AddRange(own);
            if (Get(props, "/D") is not Dict d) continue;
            foreach (string k in new[] { "/ON", "/OFF", "/Order", "/RBGroups", "/Locked", "/AS" })
                if (Get(d, k) is List<object> items) (lists.TryGetValue(k, out var l) ? l : lists[k] = []).AddRange(items);
            // "All off, except these" of one file must not switch off the layers of the others.
            if (Get(d, "/BaseState") is Name { Raw: "/OFF" })
            {
                var on = (Get(d, "/ON") as List<object> ?? []).OfType<Ref>().Select(r => r.Num).ToHashSet();
                (lists.TryGetValue("/OFF", out var off) ? off : lists["/OFF"] = []).AddRange(own.Where(g => g is Ref r && !on.Contains(r.Num)));
            }
        }
        if (groups.Count == 0) return;
        var state = new Dict();
        foreach (var (k, v) in lists) state[k] = v;
        catalog["/OCProperties"] = new Dict { ["/OCGs"] = groups, ["/D"] = state };
    }

    // ---- objects ----

    private int Add(object o) { _objects[_next] = o; return _next++; }

    private object Resolve(object? o)
    {
        for (int i = 0; o is Ref r; i++)
        {
            if (i > 20 || !_objects.TryGetValue(r.Num, out object? target)) return Null;
            o = target;
        }
        return o ?? Null;
    }

    private object? Get(Dict d, string key) => d.TryGetValue(key, out object? v) ? Resolve(v) : null;

    private static Raw Num(int n) => new(n.ToString(CultureInfo.InvariantCulture));

    private int Int(object? o) => Resolve(o) is Raw r && double.TryParse(r.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? (int)v : 0;

    private static Raw Text(string s) =>
        new("<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(s)) + ">");

    /// <summary>The characters of a PDF string, whichever way it is written.</summary>
    private static string TextOf(object o)
    {
        if (o is not Raw { Text: { Length: > 1 } s }) return "";
        byte[] b;
        if (s[0] == '<')
        {
            string hex = string.Concat(s[1..^1].Where(char.IsAsciiHexDigit));
            b = Convert.FromHexString(hex.Length % 2 == 1 ? hex + "0" : hex);
        }
        else b = s[0] == '(' ? StringBytes(s) : [];
        if (b is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        if (b is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        return Encoding.Latin1.GetString(b);
    }

    /// <summary>The bytes of a string written in brackets.</summary>
    private static byte[] StringBytes(string s)
    {
        var bytes = new List<byte>(s.Length);
        for (int i = 1; i < s.Length - 1; i++)
        {
            char c = s[i];
            if (c != '\\') { bytes.Add((byte)c); continue; }
            if (++i >= s.Length - 1) break;
            c = s[i];
            if (c is >= '0' and <= '7')
            {
                int v = 0, n = 0;
                for (; n < 3 && i < s.Length - 1 && s[i] is >= '0' and <= '7'; n++, i++) v = v * 8 + (s[i] - '0');
                i--;
                bytes.Add((byte)v);
            }
            else if (c == '\r') { if (s[i + 1] == '\n') i++; }
            else if (c != '\n') bytes.Add((byte)(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => c }));
        }
        return [.. bytes];
    }

    // ---- writing ----

    private byte[] Write(string version, int catalog, object? info, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        void Put(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        Put($"%PDF-{version}\n%\u00e2\u00e3\u00cf\u00d3\n");
        // Only what can be reached from the new catalog is written; that is what keeps removed pages out of the file.
        var numbers = new Dictionary<int, int>();
        var queue = new Queue<int>();
        int Number(int old)
        {
            if (_deadPages.Contains(old) || !_objects.ContainsKey(old)) return 0;
            if (!numbers.TryGetValue(old, out int n)) { numbers[old] = n = numbers.Count + 1; queue.Enqueue(old); }
            return n;
        }
        var sb = new StringBuilder();
        void Print(object o, int depth)
        {
            if (depth > 500) throw new InvalidDataException("Objects are nested too deeply.");
            switch (o)
            {
                case Ref r: int n = Number(r.Num); sb.Append(n == 0 ? "null" : $"{n} 0 R"); break;
                case Name name: sb.Append(name.Raw); break;
                case Raw raw: sb.Append(raw.Text); break;
                case List<object> list:
                    sb.Append('[');
                    foreach (object v in list) { sb.Append(' '); Print(v, depth + 1); }
                    sb.Append(" ]");
                    break;
                case Dict d:
                    sb.Append("<<");
                    foreach (var (k, v) in d) { sb.Append(' ').Append(k).Append(' '); Print(v, depth + 1); }
                    sb.Append(" >>");
                    break;
                default: throw new InvalidDataException("Unexpected object.");
            }
        }
        int root = Number(catalog), infoNum = info is Ref i ? Number(i.Num) : 0;
        var places = new List<long>();
        while (queue.TryDequeue(out int old))
        {
            if (places.Count % 500 == 0) ct.ThrowIfCancellationRequested();
            places.Add(ms.Position);
            object o = _objects[old];
            sb.Clear().Append(places.Count).Append(" 0 obj\n");
            Print(o is StreamObj s ? s.Head : o, 0);
            if (o is StreamObj st)
            {
                Put(sb.Append("\nstream\n").ToString());
                ms.Write(st.Data, st.Start, st.Length);
                Put("\nendstream\nendobj\n");
            }
            else Put(sb.Append("\nendobj\n").ToString());
        }
        long xref = ms.Position;
        sb.Clear().Append("xref\n0 ").Append(places.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (long p in places) sb.Append(p.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(places.Count + 1).Append(" /Root ").Append(root).Append(" 0 R");
        if (infoNum != 0) sb.Append(" /Info ").Append(infoNum).Append(" 0 R");
        Put(sb.Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n").ToString());
        return ms.ToArray();
    }

    /// <summary>Reads the plain form QPDF writes: classic cross-reference table, no object streams, direct stream lengths.</summary>
    private sealed class Reader(byte[] data, int at, int offset)
    {
        private int _at = at;

        public void Seek(int at) => _at = at >= 0 && at < data.Length ? at : throw new InvalidDataException("Offset outside the file.");

        private static bool IsSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
        private static bool IsEnd(byte b) => IsSpace(b) || b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

        public int At => _at;

        /// <summary>After "BI": past the head, the data and the closing "EI". Returns where the data begins.</summary>
        public int PastInlineImage(int end)
        {
            var head = new Dictionary<string, string>();
            for (string key = ""; key != "ID";)
            {
                Skip();
                if (_at >= end) throw new InvalidDataException("A picture without an end.");
                if (data[_at] != '/') { key = Token(); continue; }
                string name = ((Name)Value()).Raw;
                Skip();
                head[name] = char.IsAsciiLetter((char)data[_at]) ? Token() : Value() switch { Raw r => r.Text, Name n => n.Raw, _ => "" };
            }
            int body = _at + 1;
            // Without packing the length follows from the size, and nothing has to be guessed
            string Of(string a, string b) => head.GetValueOrDefault(a) ?? head.GetValueOrDefault(b) ?? "";
            if (Of("/F", "/Filter").Length == 0 && int.TryParse(Of("/W", "/Width"), out int w) && int.TryParse(Of("/H", "/Height"), out int h))
            {
                bool mask = Of("/IM", "/ImageMask") == "true";
                int parts = mask ? 1 : Of("/CS", "/ColorSpace") switch { "/G" or "/DeviceGray" => 1, "/RGB" or "/DeviceRGB" => 3, "/CMYK" or "/DeviceCMYK" => 4, _ => 0 };
                if (parts > 0 && (mask ? 1 : int.TryParse(Of("/BPC", "/BitsPerComponent"), out int bits) ? bits : 0) is > 0 and var depth)
                {
                    long stop = body + ((long)w * parts * depth + 7) / 8 * h;
                    if (stop + 2 <= end)
                    {
                        int at = _at;
                        _at = (int)stop;
                        Skip();
                        if (_at + 2 <= end && data[_at] == 'E' && data[_at + 1] == 'I' && (_at + 2 >= end || IsEnd(data[_at + 2]))) { _at += 2; return body; }
                        _at = at;
                    }
                }
            }
            int begin = _at;
            for (_at++; _at + 2 < end; _at++)
                if (IsSpace(data[_at]) && data[_at + 1] == 'E' && data[_at + 2] == 'I' && (_at + 3 >= end || IsSpace(data[_at + 3])))
                {
                    // The two letters can also be part of the data: what follows must look like page content.
                    if (data.AsSpan(_at + 3, Math.Min(12, end - _at - 3)).ContainsAnyExcept(s_text)) continue;
                    _at += 3;
                    return body;
                }
            // Some programs write the end right after the data
            for (_at = begin; _at + 2 < end; _at++)
                if (data[_at] == 'E' && data[_at + 1] == 'I' && IsSpace(data[_at + 2]) && !data.AsSpan(_at + 2, Math.Min(24, end - _at - 2)).ContainsAnyExcept(s_text)) { _at += 2; return body; }
            throw new InvalidDataException("A picture without an end.");
        }

        private static readonly System.Buffers.SearchValues<byte> s_text = System.Buffers.SearchValues.Create([0, 9, 10, 12, 13, .. Enumerable.Range(32, 95).Select(i => (byte)i)]);

        public void Skip() { while (_at < data.Length && IsSpace(data[_at])) _at++; }

        private string Cut(int from) => Encoding.Latin1.GetString(data, from, _at - from);

        public string Token()
        {
            Skip();
            int from = _at;
            while (_at < data.Length && !IsEnd(data[_at])) _at++;
            return _at > from ? Cut(from) : throw new InvalidDataException("Unexpected character in the file.");
        }

        public object ObjectAt(int place, int num)
        {
            Seek(place);
            if (Token() != num.ToString(CultureInfo.InvariantCulture)) throw new InvalidDataException("The cross-reference table does not fit the file.");
            Token();
            Token();
            object value = Value();
            Skip();
            if (value is not Dict d || !data.AsSpan(_at).StartsWith("stream"u8)) return value;
            _at += 6;
            if (data[_at] == 13) _at++;
            if (data[_at] == 10) _at++;
            int length = d.GetValueOrDefault("/Length") is Raw r ? int.Parse(r.Text, CultureInfo.InvariantCulture) : throw new InvalidDataException("A stream has no direct length.");
            if (length < 0 || _at + (long)length > data.Length) throw new InvalidDataException("A stream is longer than the file.");
            return new StreamObj(d, data, _at, length);
        }

        public object Value(int depth = 0)
        {
            if (depth > 500) throw new InvalidDataException("Objects are nested too deeply.");
            Skip();
            int from = _at;
            switch (data[_at])
            {
                case (byte)'/':
                    _at++;
                    while (!IsEnd(data[_at])) _at++;
                    return new Name(Cut(from));
                case (byte)'[':
                    _at++;
                    var list = new List<object>();
                    for (Skip(); data[_at] != ']'; Skip()) list.Add(Value(depth + 1));
                    _at++;
                    return list;
                case (byte)'<' when data[_at + 1] == '<':
                    _at += 2;
                    var dict = new Dict();
                    for (Skip(); data[_at] != '>'; Skip())
                    {
                        if (Value(depth + 1) is not Name key) throw new InvalidDataException("A dictionary key is not a name.");
                        dict[key.Raw] = Value(depth + 1);
                    }
                    _at += 2;
                    return dict;
                case (byte)'<':
                    while (data[_at] != '>') _at++;
                    _at++;
                    return new Raw(Cut(from));
                case (byte)'(':
                    int open = 0;
                    do
                    {
                        byte b = data[_at++];
                        if (b == '\\') _at++;
                        else if (b == '(') open++;
                        else if (b == ')') open--;
                    } while (open > 0);
                    return new Raw(Cut(from));
            }
            string token = Token();
            if (!token.All(char.IsAsciiDigit)) return new Raw(token);
            int back = _at;
            Skip();
            int second = _at;
            while (_at < data.Length && char.IsAsciiDigit((char)data[_at])) _at++;
            if (_at > second)
            {
                Skip();
                if (data[_at] == 'R' && IsEnd(data[_at + 1])) { _at++; return new Ref(int.Parse(token, CultureInfo.InvariantCulture) + offset); }
            }
            _at = back;
            return new Raw(token);
        }
    }
}
