using System.IO;

namespace KoraKagaz;

internal sealed partial class PdfComposer
{
    /// <summary>The answer when no letter, line or picture lies under the boxes.</summary>
    public const string NothingThere = "nothing there";
    /// <summary>Said together with a result: what a picture shows under the boxes could not be taken out of it.</summary>
    public const string PictureKept = "picture kept";

    /// <summary>
    /// Takes the letters under the boxes out of one page and copies everything else as it is. PDFium would write the whole page anew to do this,
    /// and loses what it cannot write: pictures inside the page text, shadings, masks, unusual colours.
    /// Null when nothing was found there or when it is not certain that everything was; the caller then takes the older way.
    /// </summary>
    /// <param name="angle">Only text that runs in this direction.</param>
    /// <param name="drawings">Lines and pictures that lie completely under the boxes go as well.</param>
    /// <param name="onlyPictures">With <paramref name="points"/>: text and lines stay.</param>
    /// <param name="points">Of pictures that lie only partly under the boxes, such as a scan, that part is made black. Something has to be put over it.</param>
    public static byte[]? CutLetters(byte[] pdf, string? password, int page, IReadOnlyList<PdfRect> rects, bool drawings, out string? why, double? angle = null, IReadOnlyList<System.Windows.Point>? unseenOn = null, PdfRect? window = null, bool points = false, bool onlyPictures = false)
    {
        why = null;
        try
        {
            var c = new PdfComposer();
            string version = "1.4";
            Source doc = c.Load(Prepare(pdf, password), ref version);
            if (page < 0 || page >= doc.Pages.Count) { why = "no such page"; return null; }
            var dict = (Dict)c._objects[doc.Pages[page]];
            using var all = new MemoryStream();
            all.Write("q\n"u8); // so that what is added later starts from a clean state
            object? contents = c.Get(dict, "/Contents");
            foreach (object part in contents is List<object> many ? many : contents is null ? [] : [contents])
            {
                if (c.Resolve(part) is not StreamObj s) continue;
                all.Write(c.Decoded(s));
                all.WriteByte((byte)'\n');
            }
            all.Write("Q\n"u8);
            var cutter = new Cutter(c, [.. rects.Select(r => new Area(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)))], gentle: true, drawings, angle, unseenOn, window is PdfRect cell ? new Area(cell.Left, cell.Bottom, cell.Right, cell.Top) : null, points, onlyPictures);
            var (content, resources) = cutter.Run(all.ToArray(), c.Get(dict, "/Resources") as Dict ?? [], Mat.One, 0);
            if (cutter.Glyphs + cutter.Lines + cutter.Pictures == 0) { why = cutter.PictureKept ? PictureKept : cutter.Unsure ? "a font that cannot be measured" : NothingThere; return null; }
            if (cutter.PictureKept) why = PictureKept;
            dict["/Contents"] = c.Packed([], content);
            dict["/Resources"] = resources;
            return WholeFile(c, doc, version);
        }
        catch (Exception ex) when (ex is CannotCutException or InvalidDataException or FormatException or IndexOutOfRangeException or ArgumentException or InvalidCastException or NotSupportedException)
        {
            why = ex is CannotCutException or InvalidDataException ? ex.Message : ex.GetType().Name;
            return null;
        }
    }

    private static byte[]? WholeFile(PdfComposer c, Source doc, string version)
    {
        // One flat list, because a page that stands in the old one twice was read as two
        var root = new Dict { ["/Type"] = new Name("/Pages"), ["/Kids"] = doc.Pages.Select(p => (object)new Ref(p)).ToList(), ["/Count"] = Num(doc.Pages.Count) };
        int rootNum = c.Add(root);
        foreach (int p in doc.Pages) ((Dict)c._objects[p])["/Parent"] = new Ref(rootNum);
        doc.Catalog["/Pages"] = new Ref(rootNum);
        return QpdfNativeOptimizer.Rewrite(c.Write(version, c.Add(doc.Catalog), doc.Info, CancellationToken.None), null, objectStreams: true);
    }

    /// <summary>What was written last on the page is only seen inside <paramref name="window"/>. Null when the page is not built that way.</summary>
    public static byte[]? ClipLastContent(byte[] pdf, string? password, int page, PdfRect window)
    {
        try
        {
            var c = new PdfComposer();
            string version = "1.4";
            Source doc = c.Load(Prepare(pdf, password), ref version);
            var dict = (Dict)c._objects[doc.Pages[page]];
            if (c.Get(dict, "/Contents") is not List<object> { Count: > 1 } parts || c.Resolve(parts[^1]) is not StreamObj last) return null;
            string N(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            string cell = $"q\n{N(window.Left)} {N(window.Bottom)} {N(window.Right - window.Left)} {N(window.Top - window.Bottom)} re W n\n";
            dict["/Contents"] = new List<object>(parts.SkipLast(1)) { c.Packed([], [.. System.Text.Encoding.ASCII.GetBytes(cell), .. c.Decoded(last), .. "\nQ\n"u8]) };
            return WholeFile(c, doc, version);
        }
        catch (Exception ex) when (ex is CannotCutException or InvalidDataException or FormatException or IndexOutOfRangeException or ArgumentException or InvalidCastException or NotSupportedException)
        {
            AppLogger.Info("EditText", $"The new text is not cut off at its cell: {ex.GetType().Name}");
            return null;
        }
    }
}
