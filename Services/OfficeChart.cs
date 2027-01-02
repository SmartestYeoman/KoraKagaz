using System.Globalization;
using System.Xml.Linq;
using PdfSharp.Drawing;

namespace KoraKagaz;

/// <summary>Draws the charts of Word, Excel and PowerPoint as lines, areas and text, from the numbers that the file keeps with the chart.</summary>
internal sealed class OfficeChart
{
    private sealed class Axis
    {
        public double Min, Max, Step = 1;
        public bool Turned, Hidden, Grid, Percent, Opposite;
        /// <summary>Above 1: each step of the axis is that many times the one before.</summary>
        public double Log;
        public string Format = "General", Title = "";
        public XElement? Xml;
        public double At(double v) { double k = Max <= Min ? 0 : Log > 1 ? Math.Log(Math.Max(v, Min) / Min) / Math.Log(Max / Min) : (v - Min) / (Max - Min); return Turned ? 1 - k : k; }
        public IEnumerable<double> Marks() { if (Log > 1) { for (double v = Min; v <= Max * 1.0001; v *= Log) yield return v; yield break; } for (int i = 0; Min + i * Step <= Max + Step * 1e-6 && i < 200; i++) yield return Min + i * Step; }
    }

    private sealed record Series(XElement Xml, int Index, string Name, string[] Cats, double?[] X, double?[] Y, double?[] Size, string Format, XColor Colour);
    private sealed record Plot(string Kind, XElement Xml, List<Series> All, string Grouping, string[] Axes)
    {
        public bool Stacked => Grouping is "stacked" or "percentStacked";
        public bool Full => Grouping == "percentStacked";
        public int Count => All.Count == 0 ? 0 : All.Max(s => Math.Max(s.Y.Length, s.Cats.Length));
    }

    private readonly OfficeArt _art;
    private readonly XElement _root, _area;
    private readonly List<Plot> _plots = [];
    private readonly Func<string, List<string?>>? _cells;

    /// <param name="cells">Reads the cells of a range where the file has no numbers with the chart.</param>
    /// <returns>Null for a kind that cannot be drawn.</returns>
    public static OfficeChart? Read(OfficeArt art, XElement? root, Func<string, List<string?>>? cells = null)
    {
        if (root?.Child("chart")?.Child("plotArea") is not { } area) return null;
        var chart = new OfficeChart(art, root, area, cells);
        return chart._plots.Count > 0 && chart._plots.Exists(p => p.All.Exists(s => s.Y.Any(y => y is not null))) ? chart : null;
    }

    private OfficeChart(OfficeArt art, XElement root, XElement area, Func<string, List<string?>>? cells)
    {
        (_art, _root, _area, _cells) = (art, root, area, cells);
        foreach (XElement e in area.Elements().Where(e => e.Name.LocalName.EndsWith("Chart", StringComparison.Ordinal)))
        {
            string kind = e.Name.LocalName[..^5].Replace("3D", "", StringComparison.Ordinal) switch { "ofPie" => "pie", "stock" => "line", { } k => k };
            if (kind is not ("bar" or "line" or "area" or "pie" or "doughnut" or "scatter" or "bubble" or "radar")) { _plots.Clear(); return; }
            if (kind == "bar" && Val(e, "barDir") == "bar") kind = "lying";
            var all = new List<Series>();
            foreach (XElement ser in e.Elements().Where(s => s.Name.LocalName == "ser"))
            {
                int index = (int)OfficeArt.Num(ser.Child("idx"), "val", all.Count);
                (string?[] cats, string catFormat) = Values(ser.Child("cat") ?? ser.Child("xVal"));
                (string?[] ys, string format) = Values(ser.Child("val") ?? ser.Child("yVal"));
                (string?[] name, _) = Values(ser.Child("tx"));
                string[] shown = [.. cats.Select(c => Number(c) is { } v && ser.Child("cat") is { } cat && (cat.Child("numRef") ?? cat.Child("numLit")) is not null ? Shown(v, catFormat) : c ?? "")];
                XColor colour = art.Colour(ser.Child("spPr")?.Child(kind is "line" or "scatter" or "radar" && ser.Child("spPr")?.Child("solidFill") is null ? "ln" : "solidFill") is { } f && f.Name.LocalName == "ln" ? f.Child("solidFill") : ser.Child("spPr")?.Child("solidFill"), null)
                    ?? art.Colour(ser.Child("marker")?.Child("spPr")?.Child("solidFill"), null) ?? art.Accent(index);
                all.Add(new Series(ser, index, name.Length > 0 ? name[0] ?? "" : $"Series{index + 1}", shown, ser.Child("xVal") is { } across && across.Child("numRef") is null && across.Child("numLit") is null ? [] : [.. cats.Select(Number)], [.. ys.Select(Number)], [.. Values(ser.Child("bubbleSize")).Item1.Select(Number)], format, colour));
            }
            _plots.Add(new Plot(kind, e, all, Val(e, "grouping") ?? "standard", [.. e.Elements().Where(a => a.Name.LocalName == "axId").Select(a => a.Attribute("val")?.Value ?? "")]));
        }
    }

    private static string? Val(XElement? e, string child) => e?.Child(child)?.Attribute("val")?.Value;
    private static bool On(XElement? e, string child) => e?.Child(child) is { } c && c.Attribute("val")?.Value is null or "1" or "true" && e.Child(child) is not null;
    private static double? Number(string? s) => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

    private (string?[], string) Values(XElement? holder)
    {
        if (holder is null) return ([], "General");
        if (holder.Child("v")?.Value is { } single) return ([single], "General");
        XElement? source = holder.Elements().FirstOrDefault(e => e.Name.LocalName is "strRef" or "numRef" or "multiLvlStrRef" or "strLit" or "numLit");
        XElement? cache = source?.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Cache", StringComparison.Ordinal)) ?? (source?.Name.LocalName.EndsWith("Lit", StringComparison.Ordinal) == true ? source : null);
        string format = cache?.Child("formatCode")?.Value ?? "General";
        XElement? points = cache?.Child("lvl") ?? cache;
        int count = (int)Math.Min(20000, OfficeArt.Num(cache?.Child("ptCount"), "val", 0));
        if (count == 0 && source?.Child("f")?.Value is { Length: > 0 } range && _cells is not null) return ([.. _cells(range)], format);
        var found = new string?[count];
        foreach (XElement pt in points?.Elements().Where(e => e.Name.LocalName == "pt") ?? [])
            if (OfficeArt.Num(pt, "idx", -1) is >= 0 and var i && i < count) found[(int)i] = pt.Child("v")?.Value;
        return (found, format);
    }

    // "m/d/yyyy" is how a file names the short date of Windows, whatever that looks like
    private static string Shown(double v, string format) => OfficeToPdfService.FormatExcelNumber(v, format is "m/d/yyyy" or "m/d/yy" ? OfficeToPdfService.ShortDate : format) ?? Math.Round(v, 9).ToString("0.#########", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- drawing

    public void Draw(XGraphics g, XRect box, double scale)
    {
        XGraphicsState before = g.Save();
        XElement? frame = _root.Child("spPr");
        if (_art.Fill(frame, null, box) is { } paper) g.DrawRectangle(paper.Brush, box);
        if (_art.Line(frame?.Child("ln"), null, scale) is { } border) g.DrawRectangle(border, box);
        double pad = 7 * scale;
        XRect rest = new(box.X + pad, box.Y + pad, Math.Max(10, box.Width - 2 * pad), Math.Max(10, box.Height - 2 * pad));

        XElement chart = _root.Child("chart")!;
        if (chart.Child("title") is { } title && TitleText(title) is { Length: > 0 } words)
        {
            (XFont font, XBrush brush) = Look(title, 14, words, scale);
            foreach (string line in OfficeToPdfService.Wrap(g, words, font, rest.Width))
            {
                g.DrawText(line, font, brush, new XPoint(rest.Center.X - g.TextWidth(line, font) / 2, rest.Y + font.Size));
                rest = Less(rest, top: font.Size * 1.25);
            }
            rest = Less(rest, top: 5 * scale);
        }
        if (chart.Child("legend") is { } legend) rest = Legend(g, legend, rest, scale);
        if (_plots[0].Kind is "pie" or "doughnut") Round(g, rest, scale);
        else if (_plots[0].Kind == "radar") Radar(g, rest, scale);
        else Straight(g, rest, scale);
        g.Restore(before);
    }

    private static XRect Less(XRect r, double left = 0, double top = 0, double right = 0, double bottom = 0) => new(r.X + left, r.Y + top, Math.Max(4, r.Width - left - right), Math.Max(4, r.Height - top - bottom));

    private string TitleText(XElement title)
    {
        string typed = string.Join("\n", title.Child("tx")?.Child("rich")?.Elements().Where(p => p.Name.LocalName == "p").Select(p => string.Concat(p.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value))) ?? []);
        if (typed.Trim().Length > 0) return typed;
        (string?[] linked, _) = Values(title.Child("tx"));
        return linked.Length > 0 ? linked[0] ?? "" : _plots.Sum(p => p.All.Count) == 1 ? _plots[0].All[0].Name : "";
    }

    /// <summary>Font and colour of a text of the chart: its own, else that of the whole chart.</summary>
    private (XFont, XBrush) Look(XElement? holder, double normal, string text, double scale)
    {
        XElement? own = holder?.Child("tx")?.Child("rich")?.Descendants().FirstOrDefault(e => e.Name.LocalName == "rPr" && e.Attribute("sz") is not null);
        XElement? list = (holder?.Child("tx")?.Child("rich") ?? holder?.Child("txPr"))?.Descendants().FirstOrDefault(e => e.Name.LocalName == "defRPr") ?? holder?.Child("txPr")?.Descendants().FirstOrDefault(e => e.Name.LocalName == "defRPr");
        XElement? whole = _root.Child("txPr")?.Descendants().FirstOrDefault(e => e.Name.LocalName == "defRPr");
        double size = OfficeArt.Num(own, "sz", OfficeArt.Num(list, "sz", OfficeArt.Num(whole, "sz", normal * 100))) / 100;
        XColor colour = _art.Colour(own?.Child("solidFill"), null) ?? _art.Colour(list?.Child("solidFill"), null) ?? _art.Colour(whole?.Child("solidFill"), null) ?? XColor.FromArgb(64, 64, 64);
        string? face = (own ?? list ?? whole)?.Child("latin")?.Attribute("typeface")?.Value;
        return (_art.Font(text, size * scale, (own ?? list ?? whole)?.Attribute("b")?.Value == "1", (own ?? list ?? whole)?.Attribute("i")?.Value == "1", face), new XSolidBrush(colour));
    }

    private XRect Legend(XGraphics g, XElement legend, XRect rest, double scale)
    {
        bool round = _plots[0].Kind is "pie" or "doughnut";
        var gone = legend.Elements().Where(e => e.Name.LocalName == "legendEntry" && On(e, "delete")).Select(e => (int)OfficeArt.Num(e.Child("idx"), "val", -1)).ToHashSet();
        List<(string Name, XColor Colour, bool Line, bool Dot)> all = round && _plots[0].All.Count > 0
            ? [.. Enumerable.Range(0, _plots[0].Count).Select(i => (i < _plots[0].All[0].Cats.Length ? _plots[0].All[0].Cats[i] : (i + 1).ToString(CultureInfo.InvariantCulture), Slice(_plots[0].All[0], i), false, false))]
            : [.. _plots.SelectMany(p => p.All.Select(s => (s.Name, s.Colour, p.Kind is "line" or "radar" || p.Kind == "scatter" && HasLine(p, s), MarkerOf(p, s) != "none")))];
        all = [.. all.Where((_, i) => !gone.Contains(i))];
        if (all.Count == 0) return rest;
        if (_plots is [{ Kind: "lying", Stacked: false }]) all.Reverse();
        (XFont font, XBrush brush) = Look(legend, 9, string.Concat(all.Select(a => a.Name)), scale);
        double size = font.Size;
        double Key(bool line) => line ? size * 2.2 : size * 0.55;
        double Wide((string Name, XColor, bool Line, bool) a) => Key(a.Line) + size * 0.35 + g.TextWidth(a.Name, font);
        string where = Val(legend, "legendPos") ?? "r";
        void Put((string Name, XColor Colour, bool Line, bool Dot) a, double x, double mid)
        {
            if (a.Line) { g.DrawLine(new XPen(a.Colour, 1.6 * scale), x, mid, x + Key(true), mid); if (a.Dot) g.DrawEllipse(new XSolidBrush(a.Colour), x + Key(true) / 2 - size * 0.18, mid - size * 0.18, size * 0.36, size * 0.36); }
            else if (a.Dot) g.DrawEllipse(new XSolidBrush(a.Colour), x, mid - size * 0.27, size * 0.55, size * 0.55);
            else g.DrawRectangle(new XSolidBrush(a.Colour), x, mid - size * 0.27, size * 0.55, size * 0.55);
            g.DrawText(a.Name, font, brush, new XPoint(x + Key(a.Line) + size * 0.35, mid + size * 0.35));
        }
        if (where is "l" or "r" or "tr")
        {
            double wide = Math.Min(rest.Width * 0.4, all.Max(Wide) + size * 0.5), step = Math.Min(size * 1.7, rest.Height / all.Count);
            double x = where == "l" ? rest.X : rest.Right - wide, y = where == "tr" ? rest.Y : rest.Center.Y - step * all.Count / 2;
            XGraphicsState cut = g.Save();
            g.IntersectClip(new XRect(x, rest.Y, wide, rest.Height));
            foreach (var a in all) { Put(a, x, y + step / 2); y += step; }
            g.Restore(cut);
            return where == "l" ? Less(rest, left: wide + size) : Less(rest, right: wide + size);
        }
        var rows = new List<List<(string, XColor, bool, bool)>> { new() };
        double used = 0;
        foreach (var a in all)
        {
            double w = Wide(a) + size * 1.1;
            if (used + w > rest.Width && rows[^1].Count > 0) { rows.Add([]); used = 0; }
            rows[^1].Add(a); used += w;
        }
        while (rows.Count > 1 && rows.Count * size * 1.6 > rest.Height / 2) rows.RemoveAt(rows.Count - 1);
        double high = rows.Count * size * 1.6, line = where == "t" ? rest.Y : rest.Bottom - high;
        foreach (var row in rows)
        {
            double x = rest.Center.X - (row.Sum(Wide) + size * 1.1 * (row.Count - 1)) / 2;
            foreach (var a in row) { Put(a, x, line + size * 0.8); x += Wide(a) + size * 1.1; }
            line += size * 1.6;
        }
        return where == "t" ? Less(rest, top: high + size * 0.6) : Less(rest, bottom: high + size * 0.6);
    }

    private XColor Slice(Series s, int i) =>
        _art.Colour(Point(s, i)?.Child("spPr")?.Child("solidFill"), null) ?? _art.Accent(i);

    private static XElement? Point(Series s, int i) => s.Xml.Elements().FirstOrDefault(e => e.Name.LocalName == "dPt" && OfficeArt.Num(e.Child("idx"), "val", -1) == i);

    private bool HasLine(Plot p, Series s) => s.Xml.Child("spPr")?.Child("ln")?.Child("noFill") is null && Val(p.Xml, "scatterStyle") is not ("marker" or null) ;

    /// <summary>What stands beside a point, or null for nothing.</summary>
    private (string Text, string Place)? Label(Plot p, Series s, int i, double value, double share)
    {
        XElement? of = s.Xml.Child("dLbls") ?? p.Xml.Child("dLbls");
        if (of is null || On(of, "delete")) return null;
        XElement? one = of.Elements().FirstOrDefault(e => e.Name.LocalName == "dLbl" && OfficeArt.Num(e.Child("idx"), "val", -1) == i);
        if (one is not null && On(one, "delete")) return null;
        string typed = string.Concat(one?.Child("tx")?.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value) ?? []);
        XElement show = one?.Child("showVal") is not null ? one : of;
        string format = (one?.Child("numFmt") ?? of.Child("numFmt"))?.Attribute("formatCode")?.Value ?? s.Format;
        var parts = new List<string>();
        if (typed.Length > 0) parts.Add(typed);
        else
        {
            if (On(show, "showSerName")) parts.Add(s.Name);
            if (On(show, "showCatName") && i < s.Cats.Length) parts.Add(s.Cats[i]);
            if (On(show, "showVal")) parts.Add(Shown(value, format));
            if (On(show, "showPercent")) parts.Add(Shown(share, format.Contains('%') ? format : "0%"));
        }
        return parts.Count == 0 ? null : (string.Join(show.Child("separator")?.Value ?? "; ", parts), (one?.Child("dLblPos") ?? of.Child("dLblPos"))?.Attribute("val")?.Value ?? "");
    }

    private void Write(XGraphics g, Plot p, Series s, string text, double x, double y, double scale)
    {
        (XFont font, XBrush brush) = Look(s.Xml.Child("dLbls") ?? p.Xml.Child("dLbls"), 9, text, scale);
        g.DrawText(text, font, brush, new XPoint(x - g.TextWidth(text, font) / 2, y + font.Size * 0.35));
    }

    // ---------------------------------------------------------------- charts with two axes

    private Axis MakeAxis(string id, double low, double high, double length, double scale, bool full, string format)
    {
        XElement? xml = _area.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Ax", StringComparison.Ordinal) && Val(e, "axId") == id);
        XElement? scaling = xml?.Child("scaling");
        XElement? number = xml?.Child("numFmt");
        var a = new Axis
        {
            Xml = xml, Turned = Val(scaling, "orientation") == "maxMin", Hidden = On(xml, "delete"), Grid = xml?.Child("majorGridlines") is not null, Percent = full, Opposite = Val(xml, "axPos") is "r" or "t",
            Format = number is not null && number.Attribute("sourceLinked")?.Value is not ("1" or "true") || full && number is not null ? number!.Attribute("formatCode")?.Value ?? format : format,
            Title = xml?.Child("title") is { } t ? TitleText(t) : ""
        };
        if (full) (low, high, a.Format) = (low < 0 ? -1 : 0, high > 0 ? 1 : 0, a.Format == "General" ? "0%" : a.Format);
        double? fixedMin = Number(Val(scaling, "min")), fixedMax = Number(Val(scaling, "max")), fixedStep = Number(Val(xml, "majorUnit"));
        if (Number(Val(scaling, "logBase")) is > 1 and var times && high > 0)
        {
            a.Log = times;
            a.Min = fixedMin is > 0 ? fixedMin.Value : Math.Pow(times, Math.Min(0, Math.Floor(Math.Log(low > 0 ? low : 1, times) + 1e-9)));
            a.Max = fixedMax > a.Min ? fixedMax.Value : Math.Max(a.Min * times, Math.Pow(times, Math.Ceiling(Math.Log(high, times) - 1e-9)));
            return a;
        }
        if (high <= low) (low, high) = (Math.Min(0, low), Math.Max(high, low == 0 ? 1 : 0));
        double range = high - low;
        // Far from nothing and close together: the axis starts near the numbers
        double from = fixedMin ?? (low >= 0 ? range > high / 6 ? 0 : low - range / 2 : low - range * 0.05), to = fixedMax ?? (full ? high : high <= 0 ? range > -low / 6 ? 0 : high + range / 2 : high + (high - Math.Min(low, 0)) * 0.05);
        if (low < 0 && full) from = low;
        if (to <= from) to = from + 1;
        double most = Math.Clamp(Math.Floor(length / (12.5 * scale)), 2, 10), step = fixedStep is > 0 ? fixedStep.Value : 0;
        if (step == 0)
        {
            double ten = Math.Pow(10, Math.Floor(Math.Log10(to - from)) - 2);
            foreach (double k in new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000.0 })
            {
                step = k * ten;
                if (Math.Ceiling(to / step - 1e-9) - Math.Floor(from / step + 1e-9) <= most) break;
            }
        }
        (a.Step, a.Min, a.Max) = (step, fixedMin ?? Math.Floor(from / step + 1e-9) * step, fixedMax ?? Math.Ceiling(to / step - 1e-9) * step);
        return a;
    }

    private void Straight(XGraphics g, XRect rest, double scale)
    {
        bool lying = _plots.Exists(p => p.Kind == "lying"), points = _plots.TrueForAll(p => p.Kind is "scatter" or "bubble");
        XElement? AxisXml(string id) => _area.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Ax", StringComparison.Ordinal) && Val(e, "axId") == id);
        string ValueId(Plot p) => p.Kind is "scatter" or "bubble" ? p.Axes.ElementAtOrDefault(1) ?? "" : p.Axes.FirstOrDefault(a => AxisXml(a)?.Name.LocalName == "valAx") ?? "";
        string OtherId(Plot p) => p.Axes.FirstOrDefault(a => a != ValueId(p)) ?? "";

        // The values that an axis has to show
        (double, double) Reach(IEnumerable<Plot> on)
        {
            double low = double.MaxValue, high = double.MinValue;
            void See(double v) { low = Math.Min(low, v); high = Math.Max(high, v); }
            foreach (Plot p in on)
                if (p.Full) { foreach (double y in p.All.SelectMany(s => s.Y).OfType<double>()) See(Math.Sign(y)); See(0); }
                else if (p.Stacked)
                    for (int i = 0; i < p.Count; i++) { var at = p.All.Select(s => i < s.Y.Length ? s.Y[i] ?? 0 : 0).ToList(); See(at.Where(v => v > 0).Sum()); See(at.Where(v => v < 0).Sum()); }
                else foreach (double y in p.All.SelectMany(s => s.Y).OfType<double>()) See(y);
            return low > high ? (0, 1) : (low, high);
        }

        double long1 = lying ? rest.Width : rest.Height;
        var values = new Dictionary<string, Axis>();
        foreach (var group in _plots.GroupBy(ValueId))
        {
            (double low, double high) = Reach(group);
            values[group.Key] = MakeAxis(group.Key, low, high, long1 * 0.85, scale, group.Any(p => p.Full), group.First().All.FirstOrDefault()?.Format ?? "General");
        }
        Axis main = values.Values.First();
        XElement? across = AxisXml(OtherId(_plots[0]));
        string[] cats = [.. Enumerable.Range(0, Math.Max(1, _plots.Max(p => p.Count))).Select(i => _plots.SelectMany(p => p.All).Select(s => i < s.Cats.Length ? s.Cats[i] : "").FirstOrDefault(c => c.Length > 0) ?? (i + 1).ToString(CultureInfo.InvariantCulture))];
        Axis? xs = null;
        if (points)
        {
            var all = _plots.SelectMany(p => p.All).SelectMany(s => s.X.Any(x => x is not null) ? s.X.OfType<double>() : s.Y.Select((_, i) => i + 1.0)).ToList();
            xs = MakeAxis(OtherId(_plots[0]), all.DefaultIfEmpty(0).Min(), all.DefaultIfEmpty(1).Max(), rest.Width * 0.85 / 2.5, scale, false, "General");
        }

        // Room for the words beside the axes
        (XFont vFont, XBrush vBrush) = Look(main.Xml, 9, "0", scale);
        (XFont cFont, XBrush cBrush) = Look(across, 9, string.Concat(cats), scale);
        bool catsShown = across is not null && !On(across, "delete") && Val(across, "tickLblPos") != "none", valuesShown = !main.Hidden && Val(main.Xml, "tickLblPos") != "none";
        string Mark(Axis a, double v) => Shown(Math.Abs(v) < a.Step * 1e-9 ? 0 : v, a.Format);
        double gap = 4 * scale, valueWide = values.Values.Max(a => a.Marks().Max(v => g.TextWidth(Mark(a, v), vFont))), titleHigh = 13 * scale;
        XRect plot = rest;
        foreach ((string Title, bool Side, Axis? Of, XElement? Xml) t in new[] { (main.Title, !lying, main, main.Xml), (across?.Child("title") is { } x ? TitleText(x) : "", lying, null, across) }.Select(t => ((string, bool, Axis?, XElement?))t))
        {
            if (t.Title.Length == 0) continue;
            (XFont font, XBrush brush) = Look(t.Xml?.Child("title"), 10, t.Title, scale);
            if (t.Side)
            {
                XGraphicsState turned = g.Save();
                g.RotateAtTransform(-90, new XPoint(plot.X + font.Size * 0.9, plot.Center.Y));
                g.DrawText(t.Title, font, brush, new XPoint(plot.X + font.Size * 0.9 - g.TextWidth(t.Title, font) / 2, plot.Center.Y));
                g.Restore(turned);
                plot = Less(plot, left: titleHigh);
            }
            else { g.DrawText(t.Title, font, brush, new XPoint(plot.Center.X - g.TextWidth(t.Title, font) / 2, plot.Bottom - font.Size * 0.2)); plot = Less(plot, bottom: titleHigh); }
        }
        double sideWide = lying ? catsShown ? Math.Min(rest.Width * 0.35, cats.Max(c => g.TextWidth(c, cFont))) + gap : 0 : valuesShown ? valueWide + gap : 0;
        plot = Less(plot, left: sideWide, right: values.Count > 1 && !lying ? valueWide + gap : lying || points ? valueWide / 2 : gap, top: vFont.Size * 0.5);
        // Names that do not fit side by side are turned, or some are left out
        bool tilt = false; int every = 1;
        double foot = (lying ? valuesShown : catsShown) ? cFont.Size * 1.7 : 0;
        if (!lying && !points && catsShown)
        {
            double each = plot.Width / cats.Length, widest = cats.Max(c => g.TextWidth(c, cFont));
            if (widest > each * 0.95 && (Wrapped(each).Max(l => l.Count) > 3 || cats.SelectMany(c => c.Split(' ')).Max(w => g.TextWidth(w, cFont)) > each * 0.95)) { tilt = true; foot = Math.Min(rest.Height * 0.4, widest * 0.71 + cFont.Size); every = (int)Math.Max(1, Math.Ceiling(cFont.Size * 1.3 / each)); }
            else foot = cFont.Size * (0.5 + 1.2 * Wrapped(each).Max(l => l.Count));
        }
        List<List<string>> Wrapped(double each) => [.. cats.Select(c => g.TextWidth(c, cFont) <= each * 0.95 ? [c] : OfficeToPdfService.Wrap(g, c, cFont, Math.Max(cFont.Size, each * 0.95)))];
        plot = Less(plot, bottom: foot);

        double VX(Axis a, double v) => plot.X + a.At(v) * plot.Width;
        double VY(Axis a, double v) => plot.Bottom - a.At(v) * plot.Height;
        XPen? Pen(XElement? of, XColor otherwise) => _art.Line(of?.Child("spPr")?.Child("ln"), null, scale, otherwise, 0.75);

        if (_art.Fill(_area.Child("spPr"), null, plot) is { } ground) g.DrawRectangle(ground.Brush, plot);
        foreach ((string id, Axis a) in values)
        {
            XPen? grid = a.Grid ? Pen(a.Xml?.Child("majorGridlines"), XColor.FromArgb(217, 217, 217)) : null;
            bool second = id != values.Keys.First();
            foreach (double v in a.Marks())
            {
                string text = Mark(a, v);
                if (lying)
                {
                    double x = VX(a, v);
                    if (grid is not null) g.DrawLine(grid, x, plot.Y, x, plot.Bottom);
                    if (!a.Hidden && valuesShown) g.DrawText(text, vFont, vBrush, new XPoint(x - g.TextWidth(text, vFont) / 2, plot.Bottom + gap + vFont.Size * 0.9));
                }
                else
                {
                    double y = VY(a, v);
                    if (grid is not null) g.DrawLine(grid, plot.X, y, plot.Right, y);
                    if (!a.Hidden && valuesShown) g.DrawText(text, vFont, vBrush, new XPoint(second || a.Opposite && values.Count > 1 ? plot.Right + gap : plot.X - gap - g.TextWidth(text, vFont), y + vFont.Size * 0.35));
                }
            }
        }
        if (xs is not null)
        {
            XPen? grid = xs.Grid ? Pen(xs.Xml?.Child("majorGridlines"), XColor.FromArgb(217, 217, 217)) : null;
            foreach (double v in xs.Marks())
            {
                double x = VX(xs, v); string text = Mark(xs, v);
                if (grid is not null) g.DrawLine(grid, x, plot.Y, x, plot.Bottom);
                if (!xs.Hidden) g.DrawText(text, cFont, cBrush, new XPoint(x - g.TextWidth(text, cFont) / 2, plot.Bottom + gap + cFont.Size * 0.9));
            }
        }

        bool turnedCats = Val(across?.Child("scaling"), "orientation") == "maxMin";
        bool edge = _plots.TrueForAll(p => p.Kind == "area") && (Val(main.Xml, "crossBetween") ?? "midCat") == "midCat";
        // The middle of a group along the axis of the names
        double Mid(int i)
        {
            double k = edge ? cats.Length > 1 ? (double)i / (cats.Length - 1) : 0.5 : (i + 0.5) / cats.Length;
            if (turnedCats) k = 1 - k;
            return lying ? plot.Bottom - k * plot.Height : plot.X + k * plot.Width;
        }

        XGraphicsState whole = g.Save();
        foreach (Plot p in _plots.OrderBy(p => p.Kind switch { "area" => 0, "bar" or "lying" => 1, _ => 2 }))
        {
            Axis a = values[ValueId(p)];
            double floor = Math.Clamp(0, a.Min, a.Max);
            var up = new double[cats.Length]; var down = new double[cats.Length];
            double[] sum = [.. Enumerable.Range(0, cats.Length).Select(i => p.All.Sum(s => i < s.Y.Length ? Math.Abs(s.Y[i] ?? 0) : 0))];
            double Part(Series s, int i) => i < s.Y.Length && s.Y[i] is { } y ? p.Full ? sum[i] == 0 ? 0 : y / sum[i] : y : 0;
            for (int n = 0; n < p.All.Count; n++)
            {
                Series s = p.All[n];
                XElement? look = s.Xml.Child("spPr");
                if (p.Kind is "bar" or "lying")
                {
                    double group = (lying ? plot.Height : plot.Width) / cats.Length, space = OfficeArt.Num(p.Xml.Child("gapWidth"), "val", 150) / 100, lap = p.Stacked ? 1 : OfficeArt.Num(p.Xml.Child("overlap"), "val", 0) / 100;
                    double units = 1 + (p.All.Count - 1) * (1 - lap), wide = group / (units + space);
                    for (int i = 0; i < s.Y.Length && i < cats.Length; i++)
                    {
                        if (s.Y[i] is null) continue;
                        double v = Part(s, i), from = p.Stacked ? v >= 0 ? up[i] : down[i] : floor, to = p.Stacked ? from + v : v;
                        if (p.Stacked) { if (v >= 0) up[i] = to; else down[i] = to; }
                        double along = (n * (1 - lap) - units / 2) * wide * (turnedCats ? -1 : 1) - (turnedCats ? wide : 0);
                        (double one, double two) = (Math.Clamp(from, a.Min, a.Max), Math.Clamp(to, a.Min, a.Max));
                        XRect bar = lying ? new XRect(new XPoint(VX(a, one), Mid(i) - along - wide), new XPoint(VX(a, two), Mid(i) - along)) : new XRect(new XPoint(Mid(i) + along, VY(a, one)), new XPoint(Mid(i) + along + wide, VY(a, two)));
                        XElement? own = Point(s, i)?.Child("spPr") ?? look;
                        bool many = On(p.Xml, "varyColors") && p.All.Count == 1 && own?.Child("solidFill") is null;
                        if (own?.Child("noFill") is null) g.DrawRectangle(many ? new XSolidBrush(_art.Accent(i)) : _art.Fill(own, null, bar)?.Brush ?? new XSolidBrush(s.Colour), bar);
                        if (_art.Line(own?.Child("ln"), null, scale) is { } rim) g.DrawRectangle(rim, bar);
                        if (Label(p, s, i, s.Y[i]!.Value, sum[i] == 0 ? 0 : s.Y[i]!.Value / sum[i]) is { } label)
                        {
                            double size = 9 * scale, off = (v >= 0 ? 1 : -1) * size * 0.8, half = lying ? g.TextWidth(label.Text, vFont) / 2 + 2 * scale : 0;
                            string place = label.Place.Length > 0 ? label.Place : p.Stacked ? "ctr" : "outEnd";
                            (double lx, double ly) = place switch
                            {
                                "ctr" => (bar.Center.X, bar.Center.Y),
                                "inEnd" => lying ? (VX(a, two) - Math.Sign(off) * half, bar.Center.Y) : (bar.Center.X, VY(a, two) + off),
                                "inBase" => lying ? (VX(a, one) + Math.Sign(off) * half, bar.Center.Y) : (bar.Center.X, VY(a, one) - off),
                                _ => lying ? (VX(a, two) + Math.Sign(off) * half, bar.Center.Y) : (bar.Center.X, VY(a, two) - off)
                            };
                            Write(g, p, s, label.Text, lx, ly, scale);
                        }
                    }
                    continue;
                }
                // Lines, areas and points: runs of points without a gap
                var runs = new List<List<(XPoint At, int I, double Base)>> { new() };
                int count = Math.Max(s.Y.Length, 0);
                for (int i = 0; i < count; i++)
                {
                    if (s.Y[i] is null && p.Kind != "area") { if (runs[^1].Count > 0) runs.Add([]); continue; }
                    double v = Part(s, i);
                    if (xs is not null)
                    {
                        double x = i < s.X.Length && s.X[i] is { } given ? given : i + 1;
                        if (x < xs.Min || x > xs.Max || v < a.Min || v > a.Max) { if (runs[^1].Count > 0) runs.Add([]); continue; }
                        runs[^1].Add((new XPoint(VX(xs, x), VY(a, v)), i, 0));
                        continue;
                    }
                    if (i >= cats.Length) break;
                    double under = p.Stacked ? up[i] : floor;
                    if (p.Stacked) v = up[i] += v;
                    runs[^1].Add((new XPoint(Mid(i), VY(a, Math.Clamp(v, a.Min, a.Max))), i, VY(a, Math.Clamp(under, a.Min, a.Max))));
                }
                if (p.Kind == "area")
                {
                    foreach (var run in runs.Where(r => r.Count > 1))
                    {
                        XPoint[] shape = [.. run.Select(r => r.At), .. run.AsEnumerable().Reverse().Select(r => new XPoint(r.At.X, r.Base))];
                        g.DrawPolygon(_art.Fill(look, null, plot)?.Brush ?? new XSolidBrush(s.Colour), shape, XFillMode.Winding);
                    }
                }
                else if (p.Kind == "bubble")
                {
                    double most = p.All.SelectMany(q => q.Size).OfType<double>().DefaultIfEmpty(1).Max(Math.Abs), largest = Math.Min(plot.Width, plot.Height) * 0.125 * OfficeArt.Num(p.Xml.Child("bubbleScale"), "val", 100) / 100;
                    foreach (var (at, i, _) in runs.SelectMany(r => r))
                    {
                        double r = largest * Math.Sqrt(Math.Abs(i < s.Size.Length ? s.Size[i] ?? 0 : most) / Math.Max(most, 1e-9));
                        g.DrawEllipse(_art.Fill(look, null, plot)?.Brush ?? new XSolidBrush(s.Colour), at.X - r, at.Y - r, 2 * r, 2 * r);
                    }
                }
                else
                {
                    XPen? pen = p.Kind == "scatter" && !HasLine(p, s) ? null : _art.Line(look?.Child("ln"), null, scale, s.Colour, 2.25);
                    if (pen is not null)
                        foreach (var run in runs.Where(r => r.Count > 1))
                            if (On(s.Xml, "smooth") && run.Count > 2) g.DrawCurve(pen, run.Select(r => r.At).ToArray(), 0.5); else g.DrawLines(pen, run.Select(r => r.At).ToArray());
                    Markers(g, p, s, runs.SelectMany(r => r.Select(q => q.At)), scale);
                }
                foreach (var (at, i, under) in runs.SelectMany(r => r))
                    if (i < s.Y.Length && s.Y[i] is { } value && Label(p, s, i, value, 0) is { } label)
                        Write(g, p, s, label.Text, label.Place switch { "r" or "" when p.Kind is "scatter" or "line" => at.X + g.TextWidth(label.Text, vFont) / 2 + 5 * scale, "l" => at.X - g.TextWidth(label.Text, vFont) / 2 - 5 * scale, _ => at.X }, p.Kind == "area" ? (at.Y + under) / 2 : label.Place switch { "t" => at.Y - 9 * scale, "b" => at.Y + 9 * scale, _ => at.Y }, scale);
            }
            if (p.Xml.Child("hiLowLines") is { } high && p.Kind == "line")
                for (int i = 0; i < cats.Length; i++)
                {
                    var at = p.All.Select(s => i < s.Y.Length ? s.Y[i] : null).OfType<double>().ToList();
                    if (at.Count > 1) g.DrawLine(Pen(high, XColors.DimGray) ?? XPens.DimGray, Mid(i), VY(a, at.Min()), Mid(i), VY(a, at.Max()));
                }
        }
        g.Restore(whole);

        // The line that the bars stand on, and the names below it
        double zero = Math.Clamp(0, main.Min, main.Max);
        if (across is not null && !On(across, "delete") && (points ? _art.Line(across.Child("spPr")?.Child("ln"), null, scale) : Pen(across, XColor.FromArgb(217, 217, 217))) is { } axis)
            if (lying) g.DrawLine(axis, VX(main, zero), plot.Y, VX(main, zero), plot.Bottom); else g.DrawLine(axis, plot.X, VY(main, zero), plot.Right, VY(main, zero));
        if (points || !catsShown) return;
        List<List<string>>? set = lying ? null : Wrapped(plot.Width / cats.Length);
        for (int i = 0; i < cats.Length; i++)
        {
            if (lying)
            {
                if (i % Math.Max(1, (int)Math.Ceiling(cFont.Size * 1.1 / (plot.Height / cats.Length))) != 0) continue;
                string name = cats[i];
                while (name.Length > 1 && g.TextWidth(name, cFont) > sideWide - gap + 0.5) name = name.TrimEnd('…')[..^1].TrimEnd() + "…";
                g.DrawText(name, cFont, cBrush, new XPoint(plot.X - gap - g.TextWidth(name, cFont), Mid(i) + cFont.Size * 0.35));
            }
            else if (tilt)
            {
                if (i % every != 0) continue;
                string name = cats[i];
                while (name.Length > 1 && g.TextWidth(name, cFont) * 0.71 > foot - cFont.Size * 0.8) name = name.TrimEnd('…')[..^1].TrimEnd() + "…";
                XGraphicsState turned = g.Save();
                XPoint end = new(Mid(i) + cFont.Size * 0.3, plot.Bottom + gap + cFont.Size * 0.6);
                g.RotateAtTransform(-45, end);
                g.DrawText(name, cFont, cBrush, new XPoint(end.X - g.TextWidth(name, cFont), end.Y));
                g.Restore(turned);
            }
            else
                for (int k = 0; k < set![i].Count; k++) g.DrawText(set[i][k], cFont, cBrush, new XPoint(Mid(i) - g.TextWidth(set[i][k], cFont) / 2, plot.Bottom + gap + cFont.Size * (0.9 + 1.2 * k)));
        }
    }

    private static string MarkerOf(Plot p, Series s)
    {
        if (p.Kind is not ("line" or "scatter" or "radar")) return p.Kind == "bubble" ? "circle" : "none";
        XElement? marker = s.Xml.Child("marker");
        return Val(marker, "symbol") ?? (p.Kind == "line" && !On(p.Xml, "marker") || p.Kind == "radar" && Val(p.Xml, "radarStyle") != "marker" || marker is null && p.Kind != "scatter" ? "none" : "circle");
    }

    private void Markers(XGraphics g, Plot p, Series s, IEnumerable<XPoint> at, double scale)
    {
        string kind = MarkerOf(p, s);
        XElement? marker = s.Xml.Child("marker");
        if (kind == "none") return;
        double r = OfficeArt.Num(marker?.Child("size"), "val", 5) / 2 * scale;
        XBrush brush = _art.Fill(marker?.Child("spPr"), null, new XRect(0, 0, 10, 10))?.Brush ?? new XSolidBrush(s.Colour);
        foreach (XPoint c in at)
            switch (kind)
            {
                case "square": g.DrawRectangle(brush, c.X - r, c.Y - r, 2 * r, 2 * r); break;
                case "diamond": g.DrawPolygon(brush, [new XPoint(c.X, c.Y - r), new XPoint(c.X + r, c.Y), new XPoint(c.X, c.Y + r), new XPoint(c.X - r, c.Y)], XFillMode.Winding); break;
                case "triangle": g.DrawPolygon(brush, [new XPoint(c.X, c.Y - r), new XPoint(c.X + r, c.Y + r), new XPoint(c.X - r, c.Y + r)], XFillMode.Winding); break;
                case "x" or "plus" or "star": g.DrawLine(new XPen(s.Colour, scale), c.X - r, c.Y - r, c.X + r, c.Y + r); g.DrawLine(new XPen(s.Colour, scale), c.X - r, c.Y + r, c.X + r, c.Y - r); break;
                case "dash": g.DrawLine(new XPen(s.Colour, 1.5 * scale), c.X - r, c.Y, c.X + r, c.Y); break;
                default: g.DrawEllipse(brush, c.X - r, c.Y - r, 2 * r, 2 * r); break;
            }
    }

    // ---------------------------------------------------------------- round charts

    private void Round(XGraphics g, XRect rest, double scale)
    {
        Plot p = _plots[0];
        double radius = Math.Max(4, Math.Min(rest.Width, rest.Height) / 2 - 2 * scale);
        bool outside = p.All.Exists(s => Enumerable.Range(0, s.Y.Length).Any(i => Label(p, s, i, 1, 0) is { Place: "outEnd" }));
        if (outside) radius *= 0.85;
        XPoint mid = rest.Center;
        List<Series> rings = p.Kind == "pie" ? [.. p.All.Take(1)] : p.All;
        double hole = p.Kind == "pie" ? 0 : radius * Math.Clamp(OfficeArt.Num(p.Xml.Child("holeSize"), "val", 50), 10, 90) / 100, thick = (radius - hole) / Math.Max(1, rings.Count);
        for (int n = 0; n < rings.Count; n++)
        {
            Series s = rings[n];
            double sum = s.Y.Sum(y => Math.Abs(y ?? 0)), at = OfficeArt.Num(p.Xml.Child("firstSliceAng"), "val", 0) - 90, inner = hole + n * thick, outer = inner + thick;
            if (sum <= 0) continue;
            for (int i = 0; i < s.Y.Length; i++)
            {
                double share = Math.Abs(s.Y[i] ?? 0) / sum, sweep = share * 360;
                if (sweep <= 0) continue;
                double way = (at + sweep / 2) * Math.PI / 180, apart = OfficeArt.Num(Point(s, i)?.Child("explosion") ?? s.Xml.Child("explosion"), "val", 0) / 100 * outer * 0.5;
                XPoint c = new(mid.X + Math.Cos(way) * apart, mid.Y + Math.Sin(way) * apart);
                var path = new XGraphicsPath();
                if (sweep > 359.9) { path.FillMode = XFillMode.Alternate; path.AddEllipse(c.X - outer, c.Y - outer, 2 * outer, 2 * outer); if (inner > 0) path.AddEllipse(c.X - inner, c.Y - inner, 2 * inner, 2 * inner); }
                else if (inner > 0) { path.AddArc(c.X - outer, c.Y - outer, 2 * outer, 2 * outer, at, sweep); path.AddArc(c.X - inner, c.Y - inner, 2 * inner, 2 * inner, at + sweep, -sweep); path.CloseFigure(); }
                else { path.AddArc(c.X - outer, c.Y - outer, 2 * outer, 2 * outer, at, sweep); path.AddLine(new XPoint(c.X + Math.Cos((at + sweep) * Math.PI / 180) * outer, c.Y + Math.Sin((at + sweep) * Math.PI / 180) * outer), c); path.CloseFigure(); }
                XElement? own = Point(s, i)?.Child("spPr") ?? s.Xml.Child("spPr");
                g.DrawPath(new XSolidBrush(Slice(s, i)), path);
                if (_art.Line(own?.Child("ln"), null, scale) is { } rim) g.DrawPath(rim, path);
                if (Label(p, s, i, s.Y[i]!.Value, share) is { } label)
                {
                    double far = label.Place == "outEnd" ? outer + 9 * scale : p.Kind == "pie" && label.Place == "inEnd" ? outer * 0.82 : p.Kind == "pie" ? outer * 0.72 : (inner + outer) / 2;
                    Write(g, p, s, label.Text, c.X + Math.Cos(way) * (far + (label.Place == "outEnd" ? label.Text.Length * 2 * scale : 0)), c.Y + Math.Sin(way) * far, scale);
                }
                at += sweep;
            }
        }
    }

    private void Radar(XGraphics g, XRect rest, double scale)
    {
        Plot p = _plots[0];
        int count = Math.Max(3, p.Count);
        var all = p.All.SelectMany(s => s.Y).OfType<double>().ToList();
        XElement? names = _area.Child("catAx") ?? _area.Child("dateAx");
        (XFont font, XBrush brush) = Look(names, 9, string.Concat(p.All.SelectMany(s => s.Cats)), scale);
        double radius = Math.Max(4, Math.Min(rest.Width / 2 - font.Size * 4, rest.Height / 2 - font.Size * 1.3));
        Axis a = MakeAxis(Val(_area.Child("valAx"), "axId") ?? "", Math.Min(0, all.Min()), all.Max(), radius, scale * 0.8, false, p.All[0].Format);
        XPoint mid = rest.Center;
        XPoint At(int i, double v) { double way = -Math.PI / 2 + 2 * Math.PI * i / count, r = Math.Clamp(a.At(v), 0, 1) * radius; return new XPoint(mid.X + Math.Cos(way) * r, mid.Y + Math.Sin(way) * r); }
        XPen grid = _art.Line(_area.Child("valAx")?.Child("majorGridlines")?.Child("spPr")?.Child("ln"), null, scale) ?? new XPen(XColor.FromArgb(217, 217, 217), 0.75 * scale);
        foreach (double v in a.Marks()) g.DrawPolygon(grid, Enumerable.Range(0, count).Select(i => At(i, v)).ToArray());
        bool filled = Val(p.Xml, "radarStyle") == "filled";
        foreach (Series s in p.All)
        {
            XPoint[] at = [.. Enumerable.Range(0, count).Select(i => At(i, i < s.Y.Length ? s.Y[i] ?? a.Min : a.Min))];
            if (filled) g.DrawPolygon(_art.Fill(s.Xml.Child("spPr"), null, rest)?.Brush ?? new XSolidBrush(s.Colour), at, XFillMode.Winding);
            else if (_art.Line(s.Xml.Child("spPr")?.Child("ln"), null, scale, s.Colour, 2.25) is { } pen) g.DrawPolygon(pen, at);
            Markers(g, p, s, at, scale);
        }
        (XFont small, XBrush grey) = Look(_area.Child("valAx"), 9, "0", scale);
        if (!a.Hidden) foreach (double v in a.Marks()) { string t = Shown(v, a.Format); XPoint q = At(0, v); g.DrawText(t, small, grey, new XPoint(q.X - 4 * scale - g.TextWidth(t, small), q.Y + small.Size * 0.35)); }
        for (int i = 0; i < count && p.All.Count > 0 && i < p.All[0].Cats.Length; i++)
        {
            double way = -Math.PI / 2 + 2 * Math.PI * i / count, w = g.TextWidth(p.All[0].Cats[i], font);
            double x = mid.X + Math.Cos(way) * (radius + font.Size * 0.5), y = mid.Y + Math.Sin(way) * (radius + font.Size * 0.8);
            g.DrawText(p.All[0].Cats[i], font, brush, new XPoint(Math.Abs(Math.Cos(way)) < 0.1 ? x - w / 2 : Math.Cos(way) < 0 ? x - w : x, y + font.Size * 0.35));
        }
    }
}
