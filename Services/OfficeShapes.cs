using System.Globalization;
using System.Xml.Linq;
using PdfSharp.Drawing;

namespace KoraKagaz;

/// <summary>The outlines of the shapes that Office knows by name, and of those that a file draws itself.</summary>
internal static class OfficeShapes
{
    /// <returns>The outline, and the part of it that holds the text.</returns>
    public static (List<XGraphicsPath>, XRect) Outline(XElement? props, XRect b, double scale)
    {
        if (props?.Child("custGeom") is { } custom) return (Custom(custom, b), b);
        XElement? geometry = props?.Child("prstGeom");
        string name = geometry?.Attribute("prst")?.Value ?? "rect";
        var given = (geometry?.Child("avLst")?.Elements() ?? []).Where(e => e.Name.LocalName == "gd")
            .ToDictionary(e => e.Attribute("name")?.Value ?? "", e => double.TryParse(e.Attribute("fmla")?.Value.Replace("val ", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : 0);
        double Adj(string which, double normal) => given.TryGetValue(which, out double v) ? v : given.TryGetValue(which == "adj1" ? "adj" : which, out v) ? v : normal;
        double l = b.Left, t = b.Top, r = b.Right, m = b.Bottom, w = b.Width, h = b.Height, small = Math.Min(w, h), cx = b.Center.X, cy = b.Center.Y;
        var path = new XGraphicsPath();
        XRect inside = b;
        void Poly(params (double X, double Y)[] p) { path.AddPolygon(p.Select(q => new XPoint(q.X, q.Y)).ToArray()); }
        XRect Within(double x, double y) => new(l + w * x, t + h * y, Math.Max(1, w * (1 - 2 * x)), Math.Max(1, h * (1 - 2 * y)));
        switch (name)
        {
            case "line" or "straightConnector1": path.AddLine(l, t, r, m); break;
            case { } c when c.StartsWith("bentConnector", StringComparison.Ordinal) || c.StartsWith("curvedConnector", StringComparison.Ordinal):
                double at = l + w * Adj("adj1", 50000) / 100000;
                if (c.EndsWith('2')) path.AddLines([new XPoint(l, t), new XPoint(r, t), new XPoint(r, m)]);
                else if (c[0] == 'c') path.AddBezier(l, t, at, t, at, m, r, m);
                else path.AddLines([new XPoint(l, t), new XPoint(at, t), new XPoint(at, m), new XPoint(r, m)]);
                break;
            case "roundRect" or "flowChartAlternateProcess" or "flowChartTerminator" or "round2SameRect" or "wedgeRoundRectCallout":
                double round = name == "flowChartTerminator" ? small / 2 : small * Math.Clamp(Adj("adj1", 16667), 0, 50000) / 100000;
                if (name == "wedgeRoundRectCallout") round = small * 0.16667;
                if (round < 0.1) { path.AddRectangle(b); break; }
                path.AddRoundedRectangle(l, t, w, h, 2 * round, 2 * round);
                if (name.StartsWith("wedge", StringComparison.Ordinal)) Tip();
                inside = new XRect(l + round * 0.29, t + round * 0.29, Math.Max(1, w - round * 0.58), Math.Max(1, h - round * 0.58));
                break;
            case "ellipse" or "flowChartConnector" or "wedgeEllipseCallout" or "flowChartOr" or "flowChartSummingJunction" or "cloud" or "cloudCallout":
                path.AddEllipse(b);
                if (name.EndsWith("Callout", StringComparison.Ordinal)) Tip();
                inside = Within(0.146, 0.146);
                break;
            case "donut":
                double ring = small * Adj("adj1", 25000) / 100000;
                path.FillMode = XFillMode.Alternate;
                path.AddEllipse(b); path.AddEllipse(l + ring, t + ring, Math.Max(1, w - 2 * ring), Math.Max(1, h - 2 * ring));
                break;
            case "triangle" or "flowChartExtract": double top = l + w * Adj("adj1", 50000) / 100000; Poly((l, m), (top, t), (r, m)); inside = new XRect(l + w / 4, cy, w / 2, h / 2); break;
            case "flowChartMerge": Poly((l, t), (r, t), (cx, m)); inside = new XRect(l + w / 4, t, w / 2, h / 2); break;
            case "rtTriangle": Poly((l, t), (r, m), (l, m)); inside = new XRect(l + w / 12, t + h * 7 / 12, w / 2, h / 3); break;
            case "diamond" or "flowChartDecision": Poly((cx, t), (r, cy), (cx, m), (l, cy)); inside = Within(0.25, 0.25); break;
            case "parallelogram" or "flowChartInputOutput": double slant = name[0] == 'f' ? w / 5 : small * Adj("adj1", 25000) / 100000; Poly((l + slant, t), (r, t), (r - slant, m), (l, m)); inside = Within(0.12, 0.08); break;
            case "trapezoid": double side = small * Adj("adj1", 25000) / 100000; Poly((l, m), (l + side, t), (r - side, t), (r, m)); inside = Within(0.12, 0.1); break;
            case "flowChartManualOperation": Poly((l, t), (r, t), (r - w / 5, m), (l + w / 5, m)); inside = Within(0.2, 0); break;
            case "hexagon" or "flowChartPreparation": double cut = name[0] == 'f' ? w / 5 : small * Adj("adj1", 25000) / 100000; Poly((l, cy), (l + cut, t), (r - cut, t), (r, cy), (r - cut, m), (l + cut, m)); inside = Within(0.13, 0.1); break;
            case "octagon": double corner = small * Adj("adj1", 29289) / 100000; Poly((l, t + corner), (l + corner, t), (r - corner, t), (r, t + corner), (r, m - corner), (r - corner, m), (l + corner, m), (l, m - corner)); inside = Within(0.1, 0.1); break;
            case "snip1Rect": double one = small * Adj("adj1", 16667) / 100000; Poly((l, t), (r - one, t), (r, t + one), (r, m), (l, m)); break;
            case "snip2SameRect": double two = small * Adj("adj1", 16667) / 100000; Poly((l, t + two), (l + two, t), (r - two, t), (r, t + two), (r, m), (l, m)); break;
            case "plus": double arm = small * Adj("adj1", 25000) / 100000; Poly((l + arm, t), (r - arm, t), (r - arm, t + arm), (r, t + arm), (r, m - arm), (r - arm, m - arm), (r - arm, m), (l + arm, m), (l + arm, m - arm), (l, m - arm), (l, t + arm), (l + arm, t + arm)); break;
            case "homePlate" or "flowChartOffpageConnector":
                if (name[0] == 'f') { Poly((l, t), (r, t), (r, t + h * 0.8), (cx, m), (l, t + h * 0.8)); break; }
                double nose = small * Adj("adj1", 50000) / 100000; Poly((l, t), (r - nose, t), (r, cy), (r - nose, m), (l, m)); inside = new XRect(l, t, w - nose / 2, h); break;
            case "chevron": double deep = small * Adj("adj1", 50000) / 100000; Poly((l, t), (r - deep, t), (r, cy), (r - deep, m), (l, m), (l + deep, cy)); inside = new XRect(l + deep, t, Math.Max(1, w - 2 * deep), h); break;
            case "rightArrow" or "leftArrow" or "upArrow" or "downArrow" or "leftRightArrow" or "upDownArrow":
                bool flat = name is "rightArrow" or "leftArrow" or "leftRightArrow";
                double length = flat ? w : h, across = flat ? h : w, tip = Math.Min(length, small * Adj("adj2", 50000) / 100000), half = across * Math.Clamp(Adj("adj1", 50000), 0, 100000) / 200000;
                bool start = name is "leftArrow" or "upArrow" or "leftRightArrow" or "upDownArrow", end = name is not ("leftArrow" or "upArrow");
                var arrow = new List<(double Along, double Side)>();
                if (start) arrow.AddRange([(tip, -half), (tip, -across / 2), (0, 0), (tip, across / 2), (tip, half)]); else arrow.AddRange([(0, -half), (0, half)]);
                if (end) arrow.AddRange([(length - tip, half), (length - tip, across / 2), (length, 0), (length - tip, -across / 2), (length - tip, -half)]); else arrow.AddRange([(length, half), (length, -half)]);
                Poly([.. arrow.Select(a => flat ? (l + a.Along, cy + a.Side) : (cx + a.Side, t + a.Along))]);
                inside = flat ? new XRect(l + (start ? tip / 2 : 0), cy - half, Math.Max(1, w - tip / 2 * ((start ? 1 : 0) + (end ? 1 : 0))), 2 * half) : new XRect(cx - half, t + (start ? tip / 2 : 0), 2 * half, Math.Max(1, h - tip / 2 * ((start ? 1 : 0) + (end ? 1 : 0))));
                break;
            case "star4" or "star5" or "star6" or "star7" or "star8" or "star10" or "star12" or "star16" or "star24" or "star32" or "pentagon" or "heptagon" or "decagon" or "dodecagon":
                bool star = name.StartsWith("star", StringComparison.Ordinal);
                int n = star ? int.Parse(name[4..], CultureInfo.InvariantCulture) : name switch { "pentagon" => 5, "heptagon" => 7, "decagon" => 10, _ => 12 };
                double inner = star ? 2 * Adj("adj1", n switch { 4 => 12500, 5 => 19098, 6 => 28868, 7 => 34601, 10 => 42533, _ => 37500 }) / 100000 : 1;
                Poly([.. Enumerable.Range(0, star ? 2 * n : n).Select(i => { double a = -Math.PI / 2 + 2 * Math.PI * i / (star ? 2 * n : n), k = star && i % 2 == 1 ? inner : 1; return (cx + Math.Cos(a) * w / 2 * k, cy + Math.Sin(a) * h / 2 * k); })]);
                inside = Within(0.22, 0.25);
                break;
            case "can" or "flowChartMagneticDisk":
                double lid = Math.Min(h / 2, small * Adj("adj1", 25000) / 200000 * 2) / 2;
                path.AddArc(l, t, w, 2 * lid, 180, 180); path.AddLine(r, t + lid, r, m - lid); path.AddArc(l, m - 2 * lid, w, 2 * lid, 0, 180); path.CloseFigure();
                path.StartFigure(); path.AddArc(l, t, w, 2 * lid, 180, -180);
                inside = new XRect(l, t + 2 * lid, w, Math.Max(1, h - 3 * lid));
                break;
            case "leftBracket" or "rightBracket" or "leftBrace" or "rightBrace":
                bool open = name.StartsWith("left", StringComparison.Ordinal); double near = open ? r : l, far = open ? l : r;
                if (name.EndsWith("Bracket", StringComparison.Ordinal)) path.AddLines([new XPoint(near, t), new XPoint(far, t), new XPoint(far, m), new XPoint(near, m)]);
                else { path.AddBezier(near, t, cx, t, cx, t, cx, t + h * 0.25); path.AddBezier(cx, t + h * 0.25, cx, cy, cx, cy, far, cy); path.AddBezier(far, cy, cx, cy, cx, cy, cx, t + h * 0.75); path.AddBezier(cx, t + h * 0.75, cx, m, cx, m, near, m); }
                break;
            case "wedgeRectCallout": path.AddRectangle(b); Tip(); break;
            case "flowChartDocument": path.AddLine(l, m - h * 0.1, l, t); path.AddLine(l, t, r, t); path.AddLine(r, t, r, m - h * 0.18); path.AddBezier(r, m - h * 0.18, cx + w * 0.1, m - h * 0.18, cx - w * 0.1, m + h * 0.08, l, m - h * 0.06); path.CloseFigure(); break;
            default: path.AddRectangle(b); break; // a rectangle, and what is not known by name: its text and colour still stand where they belong
        }
        return ([path], inside);

        // The pointed part of a speech bubble
        void Tip()
        {
            double x = cx + w * Adj("adj1", -20833) / 100000, y = cy + h * Adj("adj2", 62500) / 100000;
            bool sideways = Math.Abs(x - cx) / Math.Max(1, w) > Math.Abs(y - cy) / Math.Max(1, h);
            path.FillMode = XFillMode.Winding;
            if (sideways) { double edge = x < cx ? l + w * 0.1 : r - w * 0.1; Poly((edge, cy - h * 0.1), (x, y), (edge, cy + h * 0.1)); }
            else { double edge = y < cy ? t + h * 0.1 : m - h * 0.1, mid = x < cx ? l + w * 0.3 : r - w * 0.3; Poly((mid - w * 0.08, edge), (x, y), (mid + w * 0.08, edge)); }
        }
    }

    private static List<XGraphicsPath> Custom(XElement custom, XRect b)
    {
        var all = new List<XGraphicsPath>();
        foreach (XElement p in custom.Child("pathLst")?.Elements() ?? [])
        {
            double pw = OfficeArt.Num(p, "w", 0), ph = OfficeArt.Num(p, "h", 0);
            double wide = pw > 0 ? pw : b.Width * 12700, tall = ph > 0 ? ph : b.Height * 12700;
            Dictionary<string, double> names = Names(custom, wide, tall);
            double Value(string? s) => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : names.GetValueOrDefault(s ?? "");
            XPoint At(XElement pt) => new(b.X + Value(pt.Attribute("x")?.Value) / wide * b.Width, b.Y + Value(pt.Attribute("y")?.Value) / tall * b.Height);
            var path = new XGraphicsPath { FillMode = XFillMode.Alternate };
            XPoint now = b.TopLeft, begun = now;
            foreach (XElement step in p.Elements())
            {
                XPoint[] pts = [.. step.Elements().Where(e => e.Name.LocalName == "pt").Select(At)];
                switch (step.Name.LocalName)
                {
                    case "moveTo" when pts.Length > 0: path.StartFigure(); now = begun = pts[0]; break;
                    case "lnTo" when pts.Length > 0: path.AddLine(now, pts[0]); now = pts[0]; break;
                    case "cubicBezTo" when pts.Length > 2: path.AddBezier(now, pts[0], pts[1], pts[2]); now = pts[2]; break;
                    case "quadBezTo" when pts.Length > 1:
                        path.AddBezier(now, new XPoint(now.X + (pts[0].X - now.X) * 2 / 3, now.Y + (pts[0].Y - now.Y) * 2 / 3), new XPoint(pts[1].X + (pts[0].X - pts[1].X) * 2 / 3, pts[1].Y + (pts[0].Y - pts[1].Y) * 2 / 3), pts[1]);
                        now = pts[1]; break;
                    case "arcTo":
                        double rx = Value(step.Attribute("wR")?.Value) / wide * b.Width, ry = Value(step.Attribute("hR")?.Value) / tall * b.Height, from = Value(step.Attribute("stAng")?.Value) / 60000, sweep = Value(step.Attribute("swAng")?.Value) / 60000;
                        if (rx < 0.01 || ry < 0.01) break;
                        double mx = now.X - Math.Cos(from * Math.PI / 180) * rx, my = now.Y - Math.Sin(from * Math.PI / 180) * ry, to = (from + sweep) * Math.PI / 180;
                        path.AddArc(mx - rx, my - ry, 2 * rx, 2 * ry, from, sweep);
                        now = new XPoint(mx + Math.Cos(to) * rx, my + Math.Sin(to) * ry); break;
                    case "close": path.CloseFigure(); now = begun; break;
                }
            }
            all.Add(path);
        }
        if (all.Count == 0) { var plain = new XGraphicsPath(); plain.AddRectangle(b); all.Add(plain); }
        return all;
    }

    /// <summary>The names a drawing of its own gives to lengths, worked out one after the other.</summary>
    private static Dictionary<string, double> Names(XElement custom, double w, double h)
    {
        var n = new Dictionary<string, double>(StringComparer.Ordinal) { ["w"] = w, ["h"] = h, ["l"] = 0, ["t"] = 0, ["r"] = w, ["b"] = h, ["hc"] = w / 2, ["vc"] = h / 2, ["wd2"] = w / 2, ["hd2"] = h / 2, ["wd4"] = w / 4, ["hd4"] = h / 4, ["ss"] = Math.Min(w, h), ["ls"] = Math.Max(w, h), ["cd4"] = 5400000, ["cd2"] = 10800000, ["3cd4"] = 16200000 };
        foreach (XElement gd in (custom.Child("avLst")?.Elements() ?? []).Concat(custom.Child("gdLst")?.Elements() ?? []))
        {
            string[] f = (gd.Attribute("fmla")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2) continue;
            double V(int i) => i >= f.Length ? 0 : double.TryParse(f[i], NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : n.GetValueOrDefault(f[i]);
            double way = V(2) / 60000 * Math.PI / 180;
            n[gd.Attribute("name")?.Value ?? ""] = f[0] switch
            {
                "val" => V(1), "*/" => V(3) == 0 ? 0 : V(1) * V(2) / V(3), "+-" => V(1) + V(2) - V(3), "+/" => V(3) == 0 ? 0 : (V(1) + V(2)) / V(3), "?:" => V(1) > 0 ? V(2) : V(3),
                "abs" => Math.Abs(V(1)), "sqrt" => Math.Sqrt(Math.Max(0, V(1))), "min" => Math.Min(V(1), V(2)), "max" => Math.Max(V(1), V(2)), "pin" => Math.Max(V(1), Math.Min(V(2), V(3))),
                "mod" => Math.Sqrt(V(1) * V(1) + V(2) * V(2) + V(3) * V(3)), "sin" => V(1) * Math.Sin(way), "cos" => V(1) * Math.Cos(way), "tan" => V(1) * Math.Tan(way), "at2" => Math.Atan2(V(2), V(1)) * 180 / Math.PI * 60000, _ => 0
            };
        }
        return n;
    }
}
