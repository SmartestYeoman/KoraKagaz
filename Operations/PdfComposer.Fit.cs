using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace KoraKagaz;

/// <param name="Width">New size of the page as it is seen, or null to keep the size.</param>
/// <param name="TurnDegrees">Turn to the left around the middle, to straighten a crooked scan.</param>
/// <param name="KeepWords">The words of the page stay findable and copyable under the cleaned picture.</param>
/// <param name="Jpeg">A cleaned picture of the page as it is seen, to take the place of what is drawn on it.</param>
internal sealed record PageFit(double? Width, double? Height, double TurnDegrees, byte[]? Jpeg = null, int JpegWidth = 0, int JpegHeight = 0, bool JpegIsGrey = false, bool KeepWords = false);

internal sealed partial class PdfComposer
{
    /// <summary>Resizes and straightens pages where they are. Links, bookmarks, form fields, notes and everything else of the document stay, and move along with the page.</summary>
    public static byte[] Fit(byte[] prepared, IReadOnlyDictionary<int, PageFit> fits, CancellationToken ct)
    {
        var c = new PdfComposer();
        string version = "1.4";
        Source doc = c.Load(prepared, ref version);
        var moves = new Dictionary<int, Mat>();
        var done = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var (index, fit) in fits)
        {
            ct.ThrowIfCancellationRequested();
            if (moves.ContainsKey(doc.Pages[index])) continue; // the same page listed twice
            moves[doc.Pages[index]] = c.FitPage((Dict)c._objects[doc.Pages[index]], fit, done);
        }
        // Jumps to a place on such a page
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (object o in c._objects.Values.ToList()) c.MoveTargets(o, moves, seen, 0);
        return QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(doc.Catalog), doc.Info, ct), null, objectStreams: true)
            ?? throw new InvalidDataException("The new document failed its structure check.");
    }

    private Mat FitPage(Dict page, PageFit fit, HashSet<object> done)
    {
        Area media = BoxOf(page, "/MediaBox") ?? new Area(0, 0, 612, 792), box = media;
        if (BoxOf(page, "/CropBox") is { } crop && crop.Meets(media)) box = new(Math.Max(crop.L, media.L), Math.Max(crop.B, media.B), Math.Min(crop.R, media.R), Math.Min(crop.T, media.T));
        int turn = ((Int(Get(page, "/Rotate")) / 90 % 4) + 4) % 4;
        double w = box.R - box.L, h = box.T - box.B, midX = (box.L + box.R) / 2, midY = (box.B + box.T) / 2;

        double scale = 1, toX = midX, toY = midY;
        if (fit is { Width: { } seenW, Height: { } seenH })
        {
            (double newW, double newH) = turn % 2 == 0 ? (seenW, seenH) : (seenH, seenW);
            scale = Math.Min(newW / w, newH / h);
            (toX, toY) = (newW / 2, newH / 2);
            page["/MediaBox"] = new List<object> { Num(0), Num(0), Real(newW), Real(newH) };
            page.Remove("/CropBox");
        }
        double angle = fit.TurnDegrees * Math.PI / 180, cos = Math.Cos(angle) * scale, sin = Math.Sin(angle) * scale;
        Mat move = new Mat(1, 0, 0, 1, -midX, -midY).Then(new Mat(cos, sin, -sin, cos, toX, toY));
        foreach (string k in new[] { "/BleedBox", "/TrimBox", "/ArtBox" })
            if (BoxOf(page, k) is { } extra && fit.Width is not null) page[k] = ListOf(Area.Of(move, extra.L, extra.B, extra.R, extra.T));

        // What was cut off stays out of sight
        string start = $"q\n{Text(move)} cm\n{Plain(box.L)} {Plain(box.B)} {Plain(w)} {Plain(h)} re W n\n";
        if (fit.Jpeg is { } jpeg)
        {
            var image = new Dict
            {
                ["/Type"] = new Name("/XObject"), ["/Subtype"] = new Name("/Image"), ["/Width"] = Num(fit.JpegWidth), ["/Height"] = Num(fit.JpegHeight),
                ["/ColorSpace"] = new Name(fit.JpegIsGrey ? "/DeviceGray" : "/DeviceRGB"), ["/BitsPerComponent"] = Num(8), ["/Filter"] = new Name("/DCTDecode"), ["/Length"] = Num(jpeg.Length)
            };
            Mat place = turn switch { 1 => new(0, h, -w, 0, box.R, box.B), 2 => new(-w, 0, 0, -h, box.R, box.T), 3 => new(0, -h, w, 0, box.L, box.T), _ => new(w, 0, 0, h, box.L, box.B) };
            var picture = new Ref(Add(new StreamObj(image, jpeg, 0, jpeg.Length)));
            string drawn = $"q {Text(place)} cm /KKClean Do Q\n";
            if (fit.KeepWords)
            {
                // The words lie behind the picture, as in a scan with recognised text. Every program finds them there; behind a clip some do not
                (byte[] old, string more, string end) = ContentOf(page);
                var resources = Get(page, "/Resources") is Dict had ? new Dict(had) : new Dict();
                var objects = new Dict();
                foreach (var (name, value) in Get(resources, "/XObject") as Dict ?? [])
                    objects[name] = Resolve(value) is StreamObj s && Get(s.Head, "/Subtype") is Name { Raw: "/Image" } ? new Ref(EmptyPicture()) : value;
                objects["/KKClean"] = picture;
                resources["/XObject"] = objects;
                page["/Resources"] = resources;
                page["/Contents"] = Packed([], [.. Encoding.ASCII.GetBytes($"{start}q 3 Tr\n{more}"), .. old, .. Encoding.ASCII.GetBytes($"\n{end}{drawn}Q\n")]);
            }
            else
            {
                page["/Resources"] = new Dict { ["/XObject"] = new Dict { ["/KKClean"] = picture } };
                page["/Contents"] = Packed([], Encoding.ASCII.GetBytes($"{start}{drawn}Q\n"));
                page.Remove("/StructParents");
            }
        }
        else
        {
            (byte[] content, string more, string end) = ContentOf(page);
            page["/Contents"] = Packed([], [.. Encoding.ASCII.GetBytes(start + more), .. content, .. Encoding.ASCII.GetBytes("\n" + end)]);
            MovePatterns(page, move);
        }
        foreach (object a in Get(page, "/Annots") as List<object> ?? [])
            if (Resolve(a) is Dict note && done.Add(note)) MoveNote(note, move, scale, fit.TurnDegrees != 0);
        page.Remove("/Thumb");
        return move;
    }

    private int _emptyPicture;

    /// <summary>One white dot, in place of a picture that is no longer shown.</summary>
    private int EmptyPicture() => _emptyPicture != 0 ? _emptyPicture : _emptyPicture = Add(new StreamObj(new Dict
    {
        ["/Type"] = new Name("/XObject"), ["/Subtype"] = new Name("/Image"), ["/Width"] = Num(1), ["/Height"] = Num(1), ["/ColorSpace"] = new Name("/DeviceGray"), ["/BitsPerComponent"] = Num(8), ["/Length"] = Num(1)
    }, [255], 0, 1));

    /// <summary>What a page draws, and what to put before and after it so that it cannot close our own part or leave something open.</summary>
    private (byte[] Content, string Before, string After) ContentOf(Dict page)
    {
        using var content = new MemoryStream();
        object? contents = Get(page, "/Contents");
        foreach (object part in contents is List<object> all ? all : contents is null ? [] : [contents])
        {
            if (Resolve(part) is not StreamObj s) continue;
            content.Write(Decoded(s));
            content.WriteByte((byte)'\n');
        }
        (int open, int lowest) = Depth(content.ToArray());
        return (content.ToArray(), string.Concat(Enumerable.Repeat("q\n", -lowest)), string.Concat(Enumerable.Repeat("Q\n", 1 - lowest + open)));
    }

    /// <summary>How many states a page leaves open, and how far it closes more than it opened.</summary>
    private static (int Open, int Lowest) Depth(byte[] content)
    {
        byte[] data = [.. content, .. "\n\n\n\n"u8];
        var r = new Reader(data, 0, 0);
        int depth = 0, lowest = 0;
        while (true)
        {
            r.Skip();
            if (r.At >= content.Length) return (depth, lowest);
            byte b = data[r.At];
            if (b is (byte)'/' or (byte)'[' or (byte)'(' or (byte)'<' or (byte)'+' or (byte)'-' or (byte)'.' || char.IsAsciiDigit((char)b)) { r.Value(); continue; }
            switch (r.Token())
            {
                case "q": depth++; break;
                case "Q": lowest = Math.Min(lowest, --depth); break;
                case "BI": r.PastInlineImage(content.Length); break;
            }
        }
    }

    // Patterns are fixed to the page, not to what is drawn, so they have to move as well
    private void MovePatterns(Dict page, Mat move)
    {
        if (Get(page, "/Resources") is not Dict resources || Get(resources, "/Pattern") is not Dict patterns || patterns.Count == 0) return;
        var moved = new Dict();
        foreach (var (name, value) in patterns)
            moved[name] = Resolve(value) switch
            {
                StreamObj tile => new Ref(Add(tile with { Head = new Dict(tile.Head) { ["/Matrix"] = ListOf(MatrixOf(Get(tile.Head, "/Matrix")).Then(move)) } })),
                Dict shade => new Ref(Add(new Dict(shade) { ["/Matrix"] = ListOf(MatrixOf(Get(shade, "/Matrix")).Then(move)) })),
                _ => value,
            };
        page["/Resources"] = new Dict(resources) { ["/Pattern"] = moved };
    }

    private void MoveNote(Dict note, Mat move, double scale, bool turned)
    {
        if (BoxOf(note, "/Rect") is not { } rect) return;
        string kind = Get(note, "/Subtype") is Name n ? n.Raw : "";
        Area at = Area.Of(move, rect.L, rect.B, rect.R, rect.T);
        bool upright = kind is "/Text" or "/FileAttachment" or "/Widget" or "/Popup" or "/Link";
        if (upright)
        {
            // Icons, boxes to fill in and links stay straight: their middle moves, and icons keep their size
            double k = kind is "/Text" or "/FileAttachment" ? 1 : scale, halfW = (rect.R - rect.L) * k / 2, halfH = (rect.T - rect.B) * k / 2;
            var (x, y) = move.At((rect.L + rect.R) / 2, (rect.B + rect.T) / 2);
            at = new(x - halfW, y - halfH, x + halfW, y + halfH);
        }
        note["/Rect"] = ListOf(at);

        foreach (string k in new[] { "/QuadPoints", "/Vertices", "/L", "/CL" })
            if (Get(note, k) is List<object> points) note[k] = MovedPoints(points, move);
        if (Get(note, "/InkList") is List<object> strokes)
            note["/InkList"] = strokes.Select(s => Resolve(s) is List<object> p ? MovedPoints(p, move) : s).ToList();
        if (Get(note, "/DA") is Raw da && Math.Abs(scale - 1) > 0.001)
            note["/DA"] = Text(Regex.Replace(TextOf(da), @"(\d*\.?\d+)(\s+Tf)", m => Plain(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * scale) + m.Groups[2].Value));

        // Our own arrows remember where they start and end
        foreach (string key in new[] { "/KoraKagazMeta" })
            if (Get(note, key) is Raw meta && TextOf(meta).Split('|') is { Length: >= 7 } p && p[0] == "L"
                && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x1) && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y1)
                && double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double x2) && double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double y2))
            {
                (double X, double Y) s = move.At(x1, y1), e = move.At(x2, y2);
                (p[1], p[2], p[3], p[4]) = (Plain(s.X), Plain(s.Y), Plain(e.X), Plain(e.Y));
                note[key] = Text(string.Join('|', p));
            }

        // Readers fit the drawing of a note into its box. When the page turns, the drawing has to turn as well.
        if (!turned || upright || Shown(note) is not { } form) return;
        Mat old = MatrixOf(Get(form.Head, "/Matrix"));
        note["/AP"] = new Dict { ["/N"] = new Ref(Add(form with { Head = new Dict(form.Head) { ["/Matrix"] = ListOf(old.Then(move with { E = 0, F = 0 })) } })) };
        if (BoxOf(form.Head, "/BBox") is { } inner)
        {
            Area now = Area.Of(old.Then(move), inner.L, inner.B, inner.R, inner.T);
            var (x, y) = move.At((rect.L + rect.R) / 2, (rect.B + rect.T) / 2);
            double halfW = (now.R - now.L) / 2, halfH = (now.T - now.B) / 2;
            note["/Rect"] = ListOf(new Area(x - halfW, y - halfH, x + halfW, y + halfH));
        }
    }

    /// <summary>The drawing of a note as it is shown now.</summary>
    private StreamObj? Shown(Dict note)
    {
        object? look = Get(note, "/AP") is Dict looks ? Get(looks, "/N") : null;
        if (look is Dict states) look = Get(note, "/AS") is Name now ? Get(states, now.Raw) : null;
        return look as StreamObj;
    }

    private List<object> MovedPoints(List<object> points, Mat move)
    {
        var moved = new List<object>(points.Count);
        for (int i = 0; i + 1 < points.Count; i += 2)
        {
            var (x, y) = move.At(Number(points[i]), Number(points[i + 1]));
            moved.Add(Real(x)); moved.Add(Real(y));
        }
        return moved;
    }

    private void MoveTargets(object? o, Dictionary<int, Mat> moves, HashSet<object> seen, int depth)
    {
        if (o is null || depth > 100) return;
        switch (o)
        {
            case StreamObj s: MoveTargets(s.Head, moves, seen, depth + 1); break;
            case Dict d when seen.Add(d): foreach (object v in d.Values.ToList()) MoveTargets(v, moves, seen, depth + 1); break;
            case List<object> list when seen.Add(list):
                if (list.Count > 2 && list[0] is Ref page && list[1] is Name how && moves.TryGetValue(page.Num, out Mat move))
                {
                    double? At(int i) => i < list.Count && Resolve(list[i]) is Raw r && double.TryParse(r.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
                    if (how.Raw == "/XYZ" && list.Count >= 4)
                    {
                        var (x, y) = move.At(At(2) ?? 0, At(3) ?? 0);
                        if (At(2) is not null) list[2] = Real(x);
                        if (At(3) is not null) list[3] = Real(y);
                    }
                    else if (how.Raw is "/FitH" or "/FitBH" && At(2) is { } top) list[2] = Real(move.At(0, top).Y);
                    else if (how.Raw is "/FitV" or "/FitBV" && At(2) is { } left) list[2] = Real(move.At(left, 0).X);
                    else if (how.Raw == "/FitR" && At(2) is { } l && At(3) is { } b && At(4) is { } r && At(5) is { } t)
                    {
                        Area a = Area.Of(move, l, b, r, t);
                        (list[2], list[3], list[4], list[5]) = (Real(a.L), Real(a.B), Real(a.R), Real(a.T));
                    }
                }
                foreach (object v in list.ToList()) MoveTargets(v, moves, seen, depth + 1);
                break;
        }
    }

    private Area? BoxOf(Dict d, string key)
    {
        if (Get(d, key) is not List<object> { Count: 4 } v) return null;
        double[] p = [.. v.Select(Number)];
        return new Area(Math.Min(p[0], p[2]), Math.Min(p[1], p[3]), Math.Max(p[0], p[2]), Math.Max(p[1], p[3]));
    }

    private static List<object> ListOf(Area a) => [Real(a.L), Real(a.B), Real(a.R), Real(a.T)];
    private static List<object> ListOf(Mat m) => [Real(m.A), Real(m.B), Real(m.C), Real(m.D), Real(m.E), Real(m.F)];
    private static string Plain(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);
    private static string Text(Mat m) => string.Join(' ', new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(v => v.ToString("0.########", CultureInfo.InvariantCulture)));
}
