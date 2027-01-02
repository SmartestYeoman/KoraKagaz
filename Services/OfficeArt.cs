using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using PdfSharp.Drawing;

namespace KoraKagaz;

/// <summary>
/// Draws what Word, Excel and PowerPoint share: shapes with their colours, lines and text, the diagrams made of them, and (in <see cref="OfficeChart"/>) charts.
/// Works on the XML itself, because the same drawing stands in four namespaces. Lengths are points, a file counts 12,700 of its units for one.
/// </summary>
internal sealed class OfficeArt
{
    private const double Unit = 12700.0;
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private readonly Dictionary<string, XColor> _theme = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal) { ["bg1"] = "lt1", ["tx1"] = "dk1", ["bg2"] = "lt2", ["tx2"] = "dk2" };
    private readonly List<double> _lineWidths = [];
    private readonly string _major = "", _minor = "";

    public OfficeArt(ThemePart? theme, XElement? colourMap = null)
    {
        foreach ((string name, string hex) in new[] { ("dk1", "000000"), ("lt1", "FFFFFF"), ("dk2", "44546A"), ("lt2", "E7E6E6"), ("accent1", "4472C4"), ("accent2", "ED7D31"), ("accent3", "A5A5A5"), ("accent4", "FFC000"), ("accent5", "5B9BD5"), ("accent6", "70AD47"), ("hlink", "0563C1"), ("folHlink", "954F72") })
            _theme[name] = Hex(hex)!.Value;
        if (theme is not null && Xml(theme) is { } root)
        {
            foreach (XElement c in root.Descendants().FirstOrDefault(e => e.Name.LocalName == "clrScheme")?.Elements() ?? [])
                if (Colour(c, null) is { } colour) _theme[c.Name.LocalName] = colour;
            foreach (XElement ln in root.Descendants().FirstOrDefault(e => e.Name.LocalName == "lnStyleLst")?.Elements() ?? []) _lineWidths.Add(Num(ln, "w", 9525) / Unit);
            string Face(string which) => root.Descendants().FirstOrDefault(e => e.Name.LocalName == which)?.Child("latin")?.Attribute("typeface")?.Value ?? "";
            (_major, _minor) = (Face("majorFont"), Face("minorFont"));
        }
        foreach (XAttribute a in colourMap?.Attributes() ?? []) _map[a.Name.LocalName] = a.Value;
    }

    public static XElement? Xml(OpenXmlPart part)
    {
        using Stream s = part.GetStream(FileMode.Open, FileAccess.Read);
        return XDocument.Load(s).Root;
    }

    public static double Num(XElement? e, string attribute, double otherwise) =>
        double.TryParse(e?.Attribute(attribute)?.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : otherwise;

    private static bool? Flag(XElement? e, string attribute) => e?.Attribute(attribute)?.Value is { } v ? v is "1" or "true" or "on" : null;

    // ---------------------------------------------------------------- colours

    private static XColor? Hex(string? hex) => hex is { Length: 6 } && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v) ? XColor.FromArgb(v >> 16, v >> 8 & 255, v & 255) : null;

    public XColor Accent(int i)
    {
        XColor c = _theme["accent" + (i % 6 + 1)];
        double k = (i / 6 % 4) switch { 1 => 0.6, 2 => 1.35, 3 => 0.8, _ => 1 };
        return k == 1 ? c : k < 1 ? XColor.FromArgb((int)(c.R * k), (int)(c.G * k), (int)(c.B * k)) : XColor.FromArgb((int)(255 - (255 - c.R) / k), (int)(255 - (255 - c.G) / k), (int)(255 - (255 - c.B) / k));
    }

    /// <summary>The colour that stands inside an element such as solidFill. <paramref name="held"/> is what "the colour of the place" means there.</summary>
    public XColor? Colour(XElement? holder, XColor? held)
    {
        XElement? e = holder?.Elements().FirstOrDefault(x => x.Name.LocalName.EndsWith("Clr", StringComparison.Ordinal));
        if (e is null) return null;
        string val = e.Attribute("val")?.Value ?? "";
        XColor? found = e.Name.LocalName switch
        {
            "srgbClr" => Hex(val),
            "sysClr" => Hex(e.Attribute("lastClr")?.Value) ?? (val == "window" ? XColors.White : XColors.Black),
            "schemeClr" => val == "phClr" ? held : _theme.TryGetValue(_map.GetValueOrDefault(val, val), out XColor t) ? t : null,
            "scrgbClr" => XColor.FromArgb((int)(Num(e, "r", 0) * 255 / 100000), (int)(Num(e, "g", 0) * 255 / 100000), (int)(Num(e, "b", 0) * 255 / 100000)),
            "prstClr" => System.Drawing.Color.FromName(val.Replace("dk", "Dark").Replace("lt", "Light").Replace("med", "Medium")) is { IsKnownColor: true } known ? XColor.FromArgb(known.R, known.G, known.B) : XColors.Black,
            "hslClr" => FromHsl(Num(e, "hue", 0) / 21600000, Num(e, "sat", 0) / 100000, Num(e, "lum", 0) / 100000),
            _ => null
        };
        if (found is not { } c) return null;
        double alpha = 1, r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        foreach (XElement change in e.Elements())
        {
            double v = Num(change, "val", 100000) / 100000;
            switch (change.Name.LocalName)
            {
                case "alpha": alpha = Math.Clamp(v, 0, 1); break;
                case "shade": (r, g, b) = (Shade(r, v), Shade(g, v), Shade(b, v)); break;
                case "tint": (r, g, b) = (1 - Shade(1 - r, v), 1 - Shade(1 - g, v), 1 - Shade(1 - b, v)); break;
                case "lumMod": Hsl((h, s, l) => (h, s, l * v)); break;
                case "lumOff": Hsl((h, s, l) => (h, s, l + Num(change, "val", 0) / 100000)); break;
                case "lum": Hsl((h, s, l) => (h, s, v)); break;
                case "satMod": Hsl((h, s, l) => (h, s * v, l)); break;
                case "satOff": Hsl((h, s, l) => (h, s + Num(change, "val", 0) / 100000, l)); break;
                case "hueOff": Hsl((h, s, l) => (h + Num(change, "val", 0) / 21600000, s, l)); break;
                case "gray": r = g = b = 0.3 * r + 0.59 * g + 0.11 * b; break;
                case "inv": (r, g, b) = (1 - r, 1 - g, 1 - b); break;
            }
        }
        return XColor.FromArgb((int)Math.Round(alpha * 255), Byte(r), Byte(g), Byte(b));

        // Office darkens in light, not in the numbers of the screen
        static double Shade(double x, double v) => Math.Pow(Math.Pow(Math.Clamp(x, 0, 1), 2.2) * v, 1 / 2.2);
        static int Byte(double x) => (int)Math.Round(Math.Clamp(x, 0, 1) * 255);
        void Hsl(Func<double, double, double, (double, double, double)> change)
        {
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min, l = (max + min) / 2;
            double s = d == 0 ? 0 : d / (1 - Math.Abs(2 * l - 1)), h = d == 0 ? 0 : max == r ? ((g - b) / d + 6) % 6 / 6 : max == g ? ((b - r) / d + 2) / 6 : ((r - g) / d + 4) / 6;
            (h, s, l) = change(h, s, l);
            XColor n = FromHsl(h - Math.Floor(h), Math.Clamp(s, 0, 1), Math.Clamp(l, 0, 1));
            (r, g, b) = (n.R / 255.0, n.G / 255.0, n.B / 255.0);
        }
    }

    private static XColor FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double Part(double n) { double k = (n + h * 12) % 12; return l - c / 2 * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1)); }
        return XColor.FromArgb((int)Math.Round(Part(0) * 255), (int)Math.Round(Part(8) * 255), (int)Math.Round(Part(4) * 255));
    }

    public static bool IsDark(XColor c) => c.A > 0.4 && (c.R * 299 + c.G * 587 + c.B * 114) / 1000 < 130;

    /// <summary>The brush of a shape and the colour that it mostly is, or null for none. A style of the theme counts where the shape itself says nothing.</summary>
    public (XBrush Brush, XColor Main)? Fill(XElement? props, XElement? style, XRect box)
    {
        foreach (XElement e in props?.Elements() ?? [])
            switch (e.Name.LocalName)
            {
                case "noFill": return null;
                case "solidFill": return Colour(e, null) is { } c ? (new XSolidBrush(c), c) : null;
                case "pattFill": return Colour(e.Child("bgClr"), null) is { } p ? (new XSolidBrush(p), p) : null;
                case "gradFill":
                    var stops = (e.Child("gsLst")?.Elements() ?? []).Select(g => (At: Num(g, "pos", 0), Colour: Colour(g, null))).Where(g => g.Colour is not null).OrderBy(g => g.At).ToList();
                    if (stops.Count == 0) return null;
                    XColor first = stops[0].Colour!.Value, last = stops[^1].Colour!.Value;
                    double way = Num(e.Child("lin"), "ang", 5400000) / 60000 * Math.PI / 180;
                    double reach = (Math.Abs(Math.Cos(way)) * box.Width + Math.Abs(Math.Sin(way)) * box.Height) / 2;
                    XPoint mid = box.Center;
                    if (reach < 0.5) return (new XSolidBrush(first), first);
                    return (new XLinearGradientBrush(new XPoint(mid.X - Math.Cos(way) * reach, mid.Y - Math.Sin(way) * reach), new XPoint(mid.X + Math.Cos(way) * reach, mid.Y + Math.Sin(way) * reach), first, last), first);
            }
        return Num(style?.Child("fillRef"), "idx", 0) >= 1 && Colour(style!.Child("fillRef"), null) is { } s ? (new XSolidBrush(s), s) : null;
    }

    public XPen? Line(XElement? ln, XElement? style, double scale, XColor? otherwise = null, double width = 0.75)
    {
        if (ln?.Child("noFill") is not null) return null;
        XElement? reference = style?.Child("lnRef");
        int idx = (int)Num(reference, "idx", 0);
        XColor? colour = Colour(ln?.Child("solidFill"), null) ?? Colour(ln?.Child("gradFill")?.Child("gsLst")?.Elements().FirstOrDefault(), null) ?? (idx > 0 ? Colour(reference, null) : null) ?? otherwise;
        if (colour is not { } c) return null;
        double w = ln?.Attribute("w") is not null ? Num(ln, "w", 9525) / Unit : idx > 0 && idx <= _lineWidths.Count ? _lineWidths[idx - 1] : width;
        return new XPen(c, Math.Max(0.3, w * scale))
        {
            LineJoin = XLineJoin.Round,
            DashStyle = ln?.Child("prstDash")?.Attribute("val")?.Value switch { null or "solid" => XDashStyle.Solid, { } d when d.Contains("DashDotDot") => XDashStyle.DashDotDot, { } d when d.Contains("DashDot") => XDashStyle.DashDot, { } d when d.Contains("Dash") || d == "dash" => XDashStyle.Dash, _ => XDashStyle.Dot }
        };
    }

    // ---------------------------------------------------------------- shapes

    /// <summary>Draws one shape. Its place comes from itself, or from <paramref name="placed"/> where the file leaves it to the layout.</summary>
    /// <param name="styles">Lists of text styles, the nearest one first.</param>
    public void Shape(XGraphics g, XElement sp, Func<XRect, XRect> place, double scale, XElement? placed = null, IReadOnlyList<XElement>? styles = null, XElement? body = null, Action<XElement, XRect>? picture = null, bool inBox = false)
    {
        XElement? props = sp.Child("spPr"), style = sp.Child("style"), xfrm = props?.Child("xfrm") ?? placed;
        if (xfrm is null) return;
        XRect box = place(Frame(xfrm));
        bool line = sp.Name.LocalName == "cxnSp" || props?.Child("prstGeom")?.Attribute("prst")?.Value is "line" or "straightConnector1";
        double turn = Num(xfrm, "rot", 0) / 60000;
        bool flipH = Flag(xfrm, "flipH") == true, flipV = Flag(xfrm, "flipV") == true;
        XGraphicsState all = g.Save();
        try
        {
            if (turn != 0) g.RotateAtTransform(turn, box.Center);
            XGraphicsState plain = g.Save();
            if (flipH || flipV)
            {
                g.TranslateTransform(box.Center.X, box.Center.Y);
                g.ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1);
                g.TranslateTransform(-box.Center.X, -box.Center.Y);
            }
            (XBrush Brush, XColor Main)? fill = line ? null : Fill(props, style, box);
            XPen? pen = Line(props?.Child("ln"), style, scale);
            (List<XGraphicsPath> paths, XRect inside) = OfficeShapes.Outline(props, box, scale);
            foreach (XGraphicsPath path in paths)
            {
                if (fill is { } f) g.DrawPath(f.Brush, path);
                if (!line && props?.Child("blipFill") is { } blip && picture is not null)
                {
                    XGraphicsState cut = g.Save();
                    g.IntersectClip(path);
                    picture(blip, box);
                    g.Restore(cut);
                }
                if (pen is not null) g.DrawPath(pen, path);
            }
            if (line && pen is not null && paths.Count > 0) Ends(g, props?.Child("ln"), pen, props, box);
            g.Restore(plain);
            if ((sp.Child("txBody") ?? sp.Child("txbxContent")) is { } words)
            {
                if (sp.Child("txXfrm") is { } own) inside = place(Frame(own));
                XColor? said = Colour(style?.Child("fontRef"), null);
                Text(g, words, inside, scale, [.. styles ?? []], said ?? (fill is { } dark && IsDark(dark.Main) ? XColors.White : null), body, inBox);
            }
        }
        finally { g.Restore(all); }
    }

    public static XRect Frame(XElement xfrm)
    {
        XElement? off = xfrm.Child("off"), ext = xfrm.Child("ext");
        return new XRect(Num(off, "x", 0) / Unit, Num(off, "y", 0) / Unit, Math.Max(0, Num(ext, "cx", 0) / Unit), Math.Max(0, Num(ext, "cy", 0) / Unit));
    }

    private static void Ends(XGraphics g, XElement? ln, XPen pen, XElement? props, XRect box)
    {
        bool bent = props?.Child("prstGeom")?.Attribute("prst")?.Value.StartsWith("bent", StringComparison.Ordinal) == true;
        foreach ((string end, XPoint tip, XPoint from) in new[] { ("headEnd", box.TopLeft, box.BottomRight), ("tailEnd", box.BottomRight, box.TopLeft) })
        {
            if (ln?.Child(end)?.Attribute("type")?.Value is null or "none") continue;
            double way = bent ? (from.X < tip.X ? 0 : Math.PI) : Math.Atan2(tip.Y - from.Y, tip.X - from.X), size = Math.Max(4, pen.Width * 3);
            XPoint Back(double a) => new(tip.X - Math.Cos(way + a) * size, tip.Y - Math.Sin(way + a) * size);
            g.DrawPolygon(new XSolidBrush(pen.Color), [tip, Back(0.42), Back(-0.42)], XFillMode.Winding);
        }
    }

    /// <summary>A diagram as its program drew it the last time. Without that drawing only its words are known.</summary>
    public bool Diagram(XGraphics g, XElement drawing, XRect box, double scale)
    {
        var shapes = drawing.Descendants().Where(e => e.Name.LocalName == "sp").ToList();
        foreach (XElement sp in shapes) Shape(g, sp, r => new XRect(box.X + r.X * scale, box.Y + r.Y * scale, r.Width * scale, r.Height * scale), scale, inBox: true);
        return shapes.Count > 0;
    }

    public static XElement? DiagramDrawing(OpenXmlPart owner, string? dataId)
    {
        if (dataId is null || !owner.TryGetPartById(dataId, out OpenXmlPart? data)) return null;
        string? id = Xml(data)?.Descendants().FirstOrDefault(e => e.Name.LocalName == "dataModelExt")?.Attribute("relId")?.Value;
        return id is not null && owner.TryGetPartById(id, out OpenXmlPart? drawn) ? Xml(drawn) : null;
    }

    public static string? RelationId(XElement? e, string name) => e?.Attribute(R + name)?.Value;

    // ---------------------------------------------------------------- text

    public readonly record struct Piece(string Text, XFont Font, XColor Colour, bool Under);

    public XFont Font(string text, double size, bool bold, bool italic, string? face)
    {
        face = face switch { null or "" or "+mn-lt" or "+mn-ea" or "+mn-cs" => _minor, "+mj-lt" or "+mj-ea" or "+mj-cs" => _major, _ => face };
        // The letters of Segoe UI are wider than those of Aptos, which comes with Office and not with Windows
        if (face.StartsWith("Aptos", StringComparison.Ordinal) && !Installed(face)) size *= face.EndsWith("Display", StringComparison.Ordinal) ? 0.93 : 0.96;
        if (PdfOperations.ContainsIndic(text)) face = "Nirmala UI";
        else if (!Installed(face)) face = face.StartsWith("Calibri", StringComparison.Ordinal) && Installed("Calibri") ? "Calibri" : "Segoe UI";
        XFontStyleEx style = (bold, italic) switch { (true, true) => XFontStyleEx.BoldItalic, (true, false) => XFontStyleEx.Bold, (false, true) => XFontStyleEx.Italic, _ => XFontStyleEx.Regular };
        try { return new XFont(face, Math.Max(1, size), style); }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            AppLogger.Warn("Convert", $"The font '{face}' cannot be put into a PDF, Segoe UI is used", ex.Message);
            return new XFont("Segoe UI", Math.Max(1, size), style);
        }
    }

    private static readonly Lazy<HashSet<string>> s_fonts = new(() => [.. System.Windows.Media.Fonts.SystemFontFamilies.SelectMany(f => f.FamilyNames.Values.Append(f.Source))]);
    private static bool Installed(string face) => face.Length > 0 && s_fonts.Value.Contains(face);

    /// <summary>Lays the paragraphs of a shape into its box: every word with its own font, as large as the styles say, and never past the page.</summary>
    public void Text(XGraphics g, XElement txBody, XRect box, double scale, List<XElement> styles, XColor? otherwise, XElement? inherited = null, bool inBox = false)
    {
        XElement? own = txBody.Child("bodyPr");
        string? Setting(string name) => own?.Attribute(name)?.Value ?? inherited?.Attribute(name)?.Value;
        double Inset(string name, double normal) => (double.TryParse(Setting(name), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : normal) / Unit * scale;
        double left = Inset("lIns", 91440), right = Inset("rIns", 91440), top = Inset("tIns", 45720), bottom = Inset("bIns", 45720);
        string vert = Setting("vert") ?? "horz";
        XGraphicsState before = g.Save();
        if (vert is "vert" or "vert270" or "eaVert")
        {
            g.RotateAtTransform(vert == "vert270" ? -90 : 90, box.Center);
            box = new XRect(box.Center.X - box.Height / 2, box.Center.Y - box.Width / 2, box.Height, box.Width);
        }
        XRect area = new(box.X + left, box.Y + top, Math.Max(6, box.Width - left - right), Math.Max(4, box.Height - top - bottom));
        XElement? auto = own?.Child("normAutofit") ?? (own?.Elements().Any(e => e.Name.LocalName.EndsWith("utofit", StringComparison.Ordinal) || e.Name.LocalName.EndsWith("AutoFit", StringComparison.Ordinal)) == true ? null : inherited?.Child("normAutofit"));
        double smaller = Num(auto, "fontScale", 100000) / 100000, tighter = 1 - Num(auto, "lnSpcReduction", 0) / 100000;
        if (txBody.Child("lstStyle") is { HasElements: true } list) styles = [list, .. styles];
        bool wrap = Setting("wrap") != "none";

        // It may run past its box as it does on the slide, but not past the page: it is made smaller until it fits
        double page = g.PageSize.Height, fit = 1;
        double height = Lay(1, 0, false);
        while (fit > 0.3 && (Top(height) + height > page || inBox && height > box.Height)) { fit *= 0.92; height = Lay(fit, 0, false); }
        Lay(fit, Top(height), true);
        g.Restore(before);

        double Top(double h) => (Setting("anchor") ?? "t") switch
        {
            "ctr" => Math.Max(Math.Min(area.Y, box.Y), area.Y + (area.Height - h) / 2),
            "b" => Math.Max(Math.Min(area.Y, box.Y), area.Bottom - h),
            _ => area.Y
        };

        double Lay(double shrink, double y, bool draw)
        {
            double start = y;
            var counters = new int[9];
            bool first = true;
            foreach (XElement p in txBody.Elements().Where(e => e.Name.LocalName == "p"))
            {
                XElement? pPr = p.Child("pPr");
                int level = (int)Math.Clamp(Num(pPr, "lvl", 0), 0, 8);
                List<XElement> chain = [.. styles.SelectMany(s => new[] { s.Child($"lvl{level + 1}pPr"), s.Child("defPPr") }).OfType<XElement>()];
                if (pPr is not null) chain.Insert(0, pPr);
                string? Of(string name) => chain.Select(c => c.Attribute(name)?.Value).FirstOrDefault(v => v is not null);
                XElement? Part(string name) => chain.Select(c => c.Child(name)).FirstOrDefault(v => v is not null);
                double Length(string name) => double.TryParse(Of(name), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v / Unit * scale : 0;
                List<XElement> fonts = [.. chain.Select(c => c.Child("defRPr")).OfType<XElement>()];

                Piece Dress(string text, XElement? rPr)
                {
                    List<XElement> looks = rPr is null ? fonts : [rPr, .. fonts];
                    string? Look(string name) => looks.Select(c => c.Attribute(name)?.Value).FirstOrDefault(v => v is not null);
                    double size = (double.TryParse(Look("sz"), NumberStyles.Any, CultureInfo.InvariantCulture, out double z) ? z / 100 : 18) * scale * smaller * shrink;
                    // What the run says comes first, then the colour of the shape's style, then the lists
                    XColor colour = Colour(rPr?.Child("solidFill"), null) ?? (rPr?.Child("hlinkClick") is not null ? _theme["hlink"] : (XColor?)null) ?? otherwise ?? fonts.Select(f => Colour(f.Child("solidFill"), null)).FirstOrDefault(c => c is not null) ?? _theme[_map["tx1"]];
                    string shown = Look("cap") == "all" ? text.ToUpperInvariant() : text;
                    return new Piece(shown, Font(shown, size, Look("b") is "1" or "true", Look("i") is "1" or "true", looks.Select(c => c.Child("latin")?.Attribute("typeface")?.Value).FirstOrDefault(v => v is not null)), colour, Look("u") is { } u && u != "none" || rPr?.Child("hlinkClick") is not null);
                }

                var lines = new List<List<Piece>> { new() };
                XElement? lastLook = p.Child("endParaRPr");
                foreach (XElement run in p.Elements())
                {
                    if (run.Name.LocalName == "br") { lines.Add([]); continue; }
                    if (run.Name.LocalName is not ("r" or "fld") || run.Child("t")?.Value is not { Length: > 0 } words) continue;
                    lastLook = run.Child("rPr");
                    string[] parts = words.Replace("\r", "").Split('\n', '\v');
                    for (int i = 0; i < parts.Length; i++) { if (i > 0) lines.Add([]); if (parts[i].Length > 0) lines[^1].Add(Dress(parts[i].Replace("\t", "    "), lastLook)); }
                }

                double normal = Dress("x", lastLook).Font.Size;
                double Space(string name) => Part(name) is { } s ? s.Child("spcPts") is { } pts ? Num(pts, "val", 0) / 100 * scale * shrink * tighter : Num(s.Child("spcPct"), "val", 0) / 100000 * normal * 1.2 : 0;
                XElement? spacing = Part("lnSpc");
                double Step(double size) => spacing?.Child("spcPts") is { } exact ? Num(exact, "val", 1200) / 100 * scale * shrink : size * 1.2 * Math.Max(0.5, Num(spacing?.Child("spcPct"), "val", 100000) / 100000 - (1 - tighter));
                if (!first) y += Space("spcBef");
                first = false;
                bool any = lines.Exists(l => l.Count > 0);
                if (!any) { y += Step(normal) * lines.Count + Space("spcAft"); continue; }

                // The sign before the line: the nearest list that says anything about it decides
                XElement? sign = chain.Select(c => c.Elements().FirstOrDefault(e => e.Name.LocalName is "buNone" or "buChar" or "buAutoNum" or "buBlip")).FirstOrDefault(v => v is not null);
                string bullet = sign?.Name.LocalName switch { "buChar" => sign.Attribute("char")?.Value is { Length: > 0 } c ? c[0] is >= '\uF000' and <= '\uF0FF' || c == "§" ? "▪" : c : "•", "buBlip" => "•", "buAutoNum" => Number(sign, ++counters[level]), _ => "" };
                if (sign?.Name.LocalName != "buAutoNum") counters[level] = 0;
                for (int deeper = level + 1; deeper < 9; deeper++) counters[deeper] = 0;
                double margin = Length("marL"), indent = Length("indent");
                string align = Of("algn") ?? "l";
                bool head = true;
                foreach (List<Piece> line in lines)
                {
                    double avail = Math.Max(6, area.Width - margin);
                    double hang = head && bullet.Length == 0 ? indent : 0;
                    List<List<(Piece Piece, double Width)>> rows = Rows(line, wrap ? avail : double.MaxValue, hang);
                    for (int r = 0; r < rows.Count; r++)
                    {
                        List<(Piece Piece, double Width)> row = rows[r];
                        double size = row.Count > 0 ? row.Max(w => w.Piece.Font.Size) : normal, step = Step(size), wide = row.Sum(w => w.Width);
                        double baseline = y + step - size * 0.27;
                        if (draw)
                        {
                            double x = area.X + margin + (r == 0 ? hang : 0);
                            double rest = avail - (r == 0 ? hang : 0) - wide;
                            x += align switch { "ctr" => rest / 2, "r" => rest, _ => 0 };
                            if (head && r == 0 && bullet.Length > 0)
                            {
                                Piece look = row.Count > 0 ? row[0].Piece : Dress("•", lastLook);
                                XColor dot = Colour(Part("buClr"), null) ?? look.Colour;
                                XFont font = Font(bullet, look.Font.Size * (Num(Part("buSzPct"), "val", 100000) / 100000), look.Font.Bold, false, null);
                                g.DrawText(bullet, font, new XSolidBrush(dot), new XPoint(indent < 0 ? x + indent : x - g.TextWidth(bullet + " ", font), baseline));
                            }
                            foreach ((Piece piece, double width) in row)
                            {
                                g.DrawText(piece.Text, piece.Font, new XSolidBrush(piece.Colour), new XPoint(x, baseline));
                                if (piece.Under) g.DrawLine(new XPen(piece.Colour, piece.Font.Size * 0.055), x, baseline + piece.Font.Size * 0.12, x + width, baseline + piece.Font.Size * 0.12);
                                x += width;
                            }
                        }
                        y += step;
                    }
                    head = false;
                }
                y += Space("spcAft");
            }
            return y - start;
        }

        List<List<(Piece, double)>> Rows(List<Piece> line, double avail, double hang)
        {
            var rows = new List<List<(Piece, double)>> { new() };
            double used = hang;
            foreach (Piece piece in line)
            {
                var held = new System.Text.StringBuilder();
                double heldWidth = 0;
                void Put() { if (held.Length > 0) rows[^1].Add((piece with { Text = held.ToString() }, heldWidth)); held.Clear(); heldWidth = 0; }
                foreach (string word in Words(piece.Text))
                {
                    string now = word;
                    double w = g.TextWidth(now, piece.Font), ink = g.TextWidth(now.TrimEnd(), piece.Font);
                    if (used + ink > avail && used > 0 && (rows[^1].Count > 0 || held.Length > 0)) { Put(); rows.Add([]); used = 0; }
                    while (ink > avail && now.Length > 1)
                    {
                        int take = Math.Clamp((int)(now.Length * avail / ink), 1, now.Length - 1);
                        while (take > 1 && g.TextWidth(now[..take], piece.Font) > avail) take--;
                        rows[^1].Add((piece with { Text = now[..take] }, g.TextWidth(now[..take], piece.Font)));
                        rows.Add([]);
                        now = now[take..];
                        (w, ink) = (g.TextWidth(now, piece.Font), g.TextWidth(now.TrimEnd(), piece.Font));
                    }
                    held.Append(now); heldWidth += w; used += w;
                }
                Put();
            }
            return rows;
        }

        static IEnumerable<string> Words(string text)
        {
            int from = 0;
            for (int i = 1; i < text.Length; i++) if (text[i] != ' ' && text[i - 1] is ' ' or '-' && text[i] != ' ') { yield return text[from..i]; from = i; }
            if (from < text.Length) yield return text[from..];
        }
    }

    private static string Number(XElement sign, int count)
    {
        int n = count + (int)Num(sign, "startAt", 1) - 1;
        string type = sign.Attribute("type")?.Value ?? "arabicPeriod";
        string letters = ""; for (int k = n; k > 0; k = (k - 1) / 26) letters = (char)('a' + (k - 1) % 26) + letters;
        string roman = ""; int rest = n;
        foreach ((int v, string s) in new[] { (1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"), (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i") }) while (rest >= v) { roman += s; rest -= v; }
        string text = type.StartsWith("alpha", StringComparison.Ordinal) ? letters : type.StartsWith("roman", StringComparison.Ordinal) ? roman : n.ToString(CultureInfo.InvariantCulture);
        if (type.Contains("Uc", StringComparison.Ordinal)) text = text.ToUpperInvariant();
        return type.EndsWith("ParenBoth", StringComparison.Ordinal) ? $"({text})" : type.EndsWith("ParenR", StringComparison.Ordinal) ? text + ")" : type.EndsWith("Plain", StringComparison.Ordinal) ? text : text + ".";
    }
}

internal static class OfficeXml
{
    /// <summary>The first child with this name, whatever its namespace.</summary>
    public static XElement? Child(this XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name);
}
