namespace KoraKagaz;

internal sealed partial class PdfComposer
{
    /// <summary>
    /// What is different in a document besides further signatures and the proofs that belong to them. Null when nothing is.
    /// <para>
    /// A PDF can be changed by adding to its end, and the signed part stays as it was. So the signature still fits, while every page may show something else.
    /// Here the two states are compared as they are read, object by object, so it does not matter in which way the change was written.
    /// </para>
    /// </summary>
    /// <param name="signed">The document as it was signed, from <see cref="Prepare"/>.</param>
    /// <param name="now">The document as it is, from <see cref="Prepare"/>.</param>
    public static string? ChangedBesidesSigning(byte[] signed, byte[] now)
    {
        var c = new PdfComposer();
        string version = "1.4";
        Source a = c.Load(signed, ref version), b = c.Load(now, ref version);
        return c.Changed(a, b);
    }

    private readonly Queue<(object, object)> _toCompare = new();
    private readonly HashSet<(int, int)> _compared = [];
    private readonly List<(int, int)> _pairs = [];

    private string? Changed(Source a, Source b)
    {
        if (a.Pages.Count != b.Pages.Count) return $"{a.Pages.Count} pages became {b.Pages.Count}";
        for (int i = 0; i < a.Pages.Count; i++) _compared.Add((a.Pages[i], b.Pages[i])); // a note points back to its page, which is looked at here
        int Number(Dict d) => _objects.First(x => ReferenceEquals(x.Value, d)).Key;
        _compared.Add((Number(a.Catalog), Number(b.Catalog))); // and the signature of a certified document to the document itself
        for (int i = 0; i < a.Pages.Count; i++)
        {
            Dict p = (Dict)_objects[a.Pages[i]], q = (Dict)_objects[b.Pages[i]];
            if (!Alike(p, q, "/Parent", "/Annots", "/LastModified", "/Metadata", "/PieceInfo", "/Tabs")) return $"page {i + 1}";
            if (!OnlySignaturesAdded(Get(p, "/Annots"), Get(q, "/Annots"), null, null)) return $"notes or fields on page {i + 1}";
        }
        if (!Alike(a.Catalog, b.Catalog, "/Pages", "/AcroForm", "/DSS", "/Extensions", "/Version", "/Metadata")) return "settings of the document";
        if (Get(b.Catalog, "/AcroForm") is not null || Get(a.Catalog, "/AcroForm") is not null)
        {
            Dict f = Get(a.Catalog, "/AcroForm") as Dict ?? [], g = Get(b.Catalog, "/AcroForm") as Dict ?? [];
            if (!OnlySignaturesAdded(Get(f, "/Fields"), Get(g, "/Fields"), null, null)) return "form fields";
            foreach (string key in new[] { "/XFA", "/CO", "/DA", "/Q" }) if (f.ContainsKey(key) && !Alike(f[key], g.GetValueOrDefault(key))) return "the form";
            if (!f.ContainsKey("/XFA") && g.ContainsKey("/XFA")) return "the form";
            // Fonts may be added, never exchanged
            if (Get(f, "/DR") is Dict had)
                foreach (string kind in had.Keys)
                    foreach (var (name, font) in Get(had, kind) as Dict ?? [])
                        if (!Alike(font, Get(g, "/DR") is Dict has && Get(has, kind) is Dict kept ? kept.GetValueOrDefault(name) : null)) return "fonts of the form";
        }
        return null;
    }

    /// <summary>Two lists of notes or fields: the same, apart from new signatures, and empty signature boxes that were signed.</summary>
    private bool OnlySignaturesAdded(object? before, object? after, object? kindBefore, object? kindAfter, int depth = 0)
    {
        if (depth > 60) return false;
        List<object> Of(object? list, object? kind, bool signatures) => [.. (list as List<object> ?? []).Where(x => Resolve(x) is Dict d && IsSignature(d, kind, 0) == signatures)];
        List<object> was = Of(before, kindBefore, false), now = Of(after, kindAfter, false);
        if (was.Count != now.Count) return false;
        for (int i = 0; i < was.Count; i++)
        {
            if (!Alike(was[i], now[i])) return false;
            Dict p = (Dict)Resolve(was[i])!, q = (Dict)Resolve(now[i])!;
            if (IsField(p) && !OnlySignaturesAdded(Get(p, "/Kids"), Get(q, "/Kids"), Get(p, "/FT") ?? kindBefore, Get(q, "/FT") ?? kindAfter, depth + 1)) return false;
        }
        List<Dict> had = [.. Of(before, kindBefore, true).Select(x => (Dict)Resolve(x)!)], has = [.. Of(after, kindAfter, true).Select(x => (Dict)Resolve(x)!)];
        foreach (Dict p in had)
        {
            Dict? q = has.FirstOrDefault(x => WholeName(x) == WholeName(p));
            if (q is null || !has.Remove(q)) return false;
            if (Alike(p, q)) continue;
            // An empty box may be signed, at the place where it was
            if (Signed(p) || !Signed(q) || !Alike(p.GetValueOrDefault("/Rect"), q.GetValueOrDefault("/Rect"))) return false;
        }
        // A new one shows something only if somebody stands for it
        return has.TrueForAll(x => Signed(x) || !x.ContainsKey("/AP"));
    }

    private static bool IsField(Dict d) => d.ContainsKey("/T") || d.ContainsKey("/FT");

    private bool IsSignature(Dict d, object? kind, int depth) => (Get(d, "/FT") ?? kind) is Name { Raw: "/Sig" }
        || depth < 20 && !d.ContainsKey("/FT") && (d.ContainsKey("/Subtype") || !d.ContainsKey("/Kids")) && Get(d, "/Parent") is Dict up && IsField(up) && IsSignature(up, null, depth + 1)
        // Only a holder of signatures
        || depth < 20 && !d.ContainsKey("/FT") && !d.ContainsKey("/Subtype") && Get(d, "/Kids") is List<object> { Count: > 0 } kids && kids.TrueForAll(k => Resolve(k) is Dict kid && kid.ContainsKey("/T") && IsSignature(kid, null, depth + 1));

    private bool Signed(Dict d, int depth = 0) => Get(d, "/V") is Dict v ? Get(v, "/ByteRange") is List<object> { Count: 4 } && v.ContainsKey("/Contents")
        : depth < 20 && (Get(d, "/Parent") is Dict up && IsField(up) && Signed(up, depth + 1) || Get(d, "/Kids") is List<object> { Count: > 0 } kids && !d.ContainsKey("/FT") && kids.TrueForAll(k => Resolve(k) is Dict kid && Get(kid, "/V") is Dict own && own.ContainsKey("/ByteRange")));

    private string WholeName(Dict d, int depth = 0) => (depth < 20 && Get(d, "/Parent") is Dict up && IsField(up) ? WholeName(up, depth + 1) + "." : "") + FieldName(d);

    /// <summary>Whether two values are the same, with everything they lead to.</summary>
    private bool Alike(object? a, object? b, params string[] besides)
    {
        _pairs.Clear();
        bool same = Same(a, b, besides);
        while (same && _toCompare.TryDequeue(out var next)) same = Same(next.Item1, next.Item2, []);
        if (same) return true;
        _toCompare.Clear();
        _compared.ExceptWith(_pairs); // not finished, so nothing is known about them
        return false;
    }

    private bool Same(object? a, object? b, string[] besides)
    {
        if (a is Ref r && b is Ref s)
        {
            if (!_compared.Add((r.Num, s.Num))) return true;
            _pairs.Add((r.Num, s.Num));
            _toCompare.Enqueue((Resolve(r) ?? Null, Resolve(s) ?? Null)); // later: bookmarks lead from one to the next, thousands deep
            return true;
        }
        a = a is null ? Null : Resolve(a) ?? Null;
        b = b is null ? Null : Resolve(b) ?? Null;
        switch (a, b)
        {
            case (Dict p, Dict q):
                // The fields below a field are compared as a list, where a new signature may stand among them
                if (IsField(p) && IsField(q)) besides = [.. besides, "/Kids"];
                foreach (string key in p.Keys.Union(q.Keys)) if (!besides.Contains(key) && !Same(p.GetValueOrDefault(key), q.GetValueOrDefault(key), [])) return false;
                return true;
            case (List<object> p, List<object> q):
                if (p.Count != q.Count) return false;
                for (int i = 0; i < p.Count; i++) if (!Same(p[i], q[i], [])) return false;
                return true;
            case (StreamObj p, StreamObj q):
                return Same(p.Head, q.Head, ["/Length"]) && p.Data.AsSpan(p.Start, p.Length).SequenceEqual(q.Data.AsSpan(q.Start, q.Length));
            case (Raw p, Raw q): return p.Text == q.Text || p.Text[0] is '(' or '<' && q.Text[0] is '(' or '<' && TextOf(p) == TextOf(q);
            default: return a.Equals(b);
        }
    }
}
