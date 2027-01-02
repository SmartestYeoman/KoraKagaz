using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>
/// Finds the drawn lines of tables in the picture of a scanned page. A digital page tells where its lines are, a scan does not, and without
/// them rows and columns can only be guessed from the gaps between words.
/// </summary>
internal static class ScanLineFinder
{
    /// <param name="Horizontal">Left end, right end, height and thickness, in points of the picture, straightened.</param>
    /// <param name="Slope">How much the page leans: points down for each point to the right.</param>
    internal sealed record Found(List<(double A, double B, double At, double Thick)> Horizontal, List<(double A, double B, double At, double Thick)> Vertical, double Slope);

    private readonly record struct Piece(int From, int To, double AtFrom, double AtTo, int Thick)
    {
        public int Length => To - From + 1;
    }

    /// <summary>The lines of a page in PDF coordinates, and the words moved the same way if the page leans.</summary>
    public static (PageVectorGraphics Lines, OcrPageResult Words, double Lean) Straighten(PdfEngine engine, int pageIndex, OcrPageResult ocr)
    {
        PdfPageSize size = engine.PageSizes[pageIndex];
        double zoom = Math.Min(200.0 / 72, 3600 / Math.Max(size.WidthPt, size.HeightPt));
        int w = Math.Max(16, (int)(size.WidthPt * zoom)), h = Math.Max(16, (int)(size.HeightPt * zoom));
        var none = new PageVectorGraphics([], [], []);
        PageCoordMap map = engine.GetPageCoordMap(pageIndex, w, h, 0);
        if (!map.IsValid || ocr.ImageWidth <= 0 || ocr.ImageHeight <= 0) return (none, ocr, 0);

        var gray = new FormatConvertedBitmap(engine.RenderPage(pageIndex, w, h, rotationSteps: 0, dpi: 72 * zoom, forPrint: true, lcdText: false), PixelFormats.Gray8, null, 0);
        byte[] px = new byte[w * h];
        gray.CopyPixels(px, w, 0);
        Found found = Find(px, w, h);

        var lines = new PageVectorGraphics([], [], []);
        void Put(double x1, double y1, double x2, double y2, double thick)
        {
            Point a = map.DipToPdf(new Point(x1, y1)), b = map.DipToPdf(new Point(x2, y2));
            if (Math.Abs(a.X - b.X) >= Math.Abs(a.Y - b.Y)) lines.HLines.Add(new VectorHLine(Math.Min(a.X, b.X), Math.Max(a.X, b.X), (a.Y + b.Y) / 2, thick / zoom, "333333"));
            else lines.VLines.Add(new VectorVLine((a.X + b.X) / 2, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y), thick / zoom, "333333"));
        }
        foreach (var l in found.Horizontal) Put(l.A, l.At, l.B, l.At, l.Thick);
        foreach (var l in found.Vertical) Put(l.At, l.A, l.At, l.B, l.Thick);
        double kx = (double)w / ocr.ImageWidth, ky = (double)h / ocr.ImageHeight;
        double slope = found.Horizontal.Count > 0 ? found.Slope : LeanOf([.. ocr.Words.Select(o => new Rect(o.X * kx, o.Y * ky, o.Width * kx, o.Height * ky))]);
        if (Math.Abs(slope) < 0.001) return (lines, ocr, 0);

        List<OcrWordBox> words = [.. ocr.Words.Select(o =>
        {
            double cx = (o.X + o.Width / 2) * kx, cy = (o.Y + o.Height / 2) * ky;
            return o with { X = o.X + slope * (cy - h / 2.0) / kx, Y = o.Y - slope * (cx - w / 2.0) / ky };
        })];
        return (lines, ocr with { Words = words }, slope);
    }

    /// <summary>The same for the text that a scanned page already carries.</summary>
    public static (PageVectorGraphics Lines, List<StyledTextSpan> Spans) Straighten(PdfEngine engine, int pageIndex, List<StyledTextSpan> spans)
    {
        PdfPageSize size = engine.PageSizes[pageIndex];
        const double Fine = 4;
        int w = (int)(size.WidthPt * Fine), h = (int)(size.HeightPt * Fine);
        PageCoordMap map = engine.GetPageCoordMap(pageIndex, w, h, 0);
        if (!map.IsValid) return (new PageVectorGraphics([], [], []), [.. spans.Select(s => s with { Lean = 0 })]);
        List<OcrWordBox> boxes = [.. spans.Select(s => map.PdfRectToDip(new PdfRect(s.Left, s.Top, s.Right, s.Bottom)) is var r ? new OcrWordBox(s.Text, r.X, r.Y, r.Width, r.Height) : null!)];
        var (lines, moved, lean) = Straighten(engine, pageIndex, new OcrPageResult(pageIndex, "", boxes, w, h));
        if (ReferenceEquals(moved.Words, boxes)) return (lines, [.. spans.Select(s => s with { Lean = 0 })]);
        return (lines, [.. spans.Select((s, i) =>
        {
            Point from = map.DipToPdf(new Point(boxes[i].X, boxes[i].Y)), to = map.DipToPdf(new Point(moved.Words[i].X, moved.Words[i].Y));
            double dx = to.X - from.X, dy = to.Y - from.Y;
            return s with { Left = s.Left + dx, Right = s.Right + dx, Bottom = s.Bottom + dy, Top = s.Top + dy, BaselineX = s.BaselineX + dx, BaselineY = double.NaN, Lean = lean };
        })]);
    }

    /// <summary>How much the lines of words lean, for a page without any drawn line. 0 when they do not agree.</summary>
    internal static double LeanOf(IReadOnlyList<Rect> words)
    {
        var rows = new List<List<Rect>>();
        foreach (Rect word in words.OrderBy(x => x.X))
        {
            double Off(List<Rect> row) => Math.Abs(row[^1].Y + row[^1].Height / 2 - word.Y - word.Height / 2);
            List<Rect>? row = rows.Where(x => word.X - x[^1].Right is var gap && gap > -word.Height && gap < 2.5 * word.Height && Off(x) < 0.5 * Math.Min(word.Height, x[^1].Height)).MinBy(Off);
            if (row is null) rows.Add([word]); else row.Add(word);
        }
        var leans = new List<(double S, double Long)>();
        foreach (List<Rect> row in rows)
        {
            double length = row[^1].Right - row[0].X;
            if (row.Count < 4 || length < 10 * row.Average(x => x.Height)) continue;
            double mx = row.Average(x => x.X + x.Width / 2), my = row.Average(x => x.Y + x.Height / 2);
            leans.Add((row.Sum(x => (x.X + x.Width / 2 - mx) * (x.Y + x.Height / 2 - my)) / row.Sum(x => Math.Pow(x.X + x.Width / 2 - mx, 2)), length));
        }
        if (leans.Count < 3) return 0;
        double middle = leans.Select(x => x.S).Order().ElementAt(leans.Count / 2), all = leans.Sum(x => x.Long);
        return Math.Abs(middle) is < 0.003 or > 0.1 || leans.Where(x => Math.Abs(x.S - middle) < 0.008).Sum(x => x.Long) < 0.6 * all ? 0 : middle;
    }

    /// <param name="gray">One byte for each point, row by row, 0 is black. About 200 points to the inch.</param>
    internal static Found Find(byte[] gray, int w, int h)
    {
        bool[] ink = Ink(gray, w, h);
        List<Piece> across = Pieces(ink, w, h, 1, w, minRun: 26, minLength: 90);
        // The way down is the same work on the page turned on its side.
        List<Piece> down = Pieces(ink, h, w, w, 1, minRun: 22, minLength: 34);

        double slope = 0;
        List<Piece> judges = [.. across.Where(p => p.Length >= 200)];
        if (judges.Count > 0)
        {
            var leaning = judges.Select(p => (S: (p.AtTo - p.AtFrom) / p.Length, p.Length)).OrderBy(x => x.S).ToList();
            long half = leaning.Sum(x => (long)x.Length) / 2, so = 0;
            foreach (var (s, n) in leaning) { so += n; if (so >= half) { slope = s; break; } }
            if (Math.Abs(slope) > 0.06) slope = 0;
        }
        var flat = Join([.. across.Select(p => Upright(p, slope, w, h)).Where(l => l.Lean < 0.012).Select(l => l.Line)]);
        var tall = Join([.. down.Select(p => Upright(p, -slope, h, w)).Where(l => l.Lean < 0.03).Select(l => l.Line)]);
        // A letter also has upright strokes. A line of a table meets at least two lines that go across.
        tall.RemoveAll(v => flat.Count(l => l.At >= v.A - 9 && l.At <= v.B + 9 && v.At >= l.A - 9 && v.At <= l.B + 9) < 2);
        return new Found(flat, tall, slope);
    }

    private static ((double A, double B, double At, double Thick) Line, double Lean) Upright(Piece p, double slope, int along, int across)
    {
        double mid = (p.From + p.To) / 2.0, at = (p.AtFrom + p.AtTo) / 2, shift = slope * (at - across / 2.0);
        return ((p.From + shift, p.To + 1 + shift, at - slope * (mid - along / 2.0), p.Thick), Math.Abs((p.AtTo - p.AtFrom) / p.Length - slope));
    }

    /// <summary>One line that a scan broke into parts becomes one line again.</summary>
    private static List<(double A, double B, double At, double Thick)> Join(List<(double A, double B, double At, double Thick)> parts)
    {
        var done = new List<(double A, double B, double At, double Thick)>();
        foreach (var p in parts.OrderBy(p => p.A))
        {
            int i = done.FindIndex(d => Math.Abs(d.At - p.At) <= 4 && p.A <= d.B + 30);
            if (i < 0) { done.Add(p); continue; }
            var d = done[i];
            double n = d.B - d.A, m = p.B - p.A;
            done[i] = (d.A, Math.Max(d.B, p.B), (d.At * n + p.At * m) / (n + m), Math.Max(d.Thick, p.Thick));
        }
        return done;
    }

    /// <summary>What is clearly darker than its surroundings. Shaded cells and grey paper are surroundings.</summary>
    internal static bool[] Ink(byte[] g, int w, int h)
    {
        const int r = 14;
        var sum = new long[(w + 1) * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            long line = 0;
            for (int x = 0; x < w; x++) { line += g[y * w + x]; sum[(y + 1) * (w + 1) + x + 1] = sum[y * (w + 1) + x + 1] + line; }
        }
        var ink = new bool[w * h];
        Parallel.For(0, h, y =>
        {
            int y0 = Math.Max(0, y - r), y1 = Math.Min(h, y + r + 1);
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(0, x - r), x1 = Math.Min(w, x + r + 1);
                long mean = (sum[y1 * (w + 1) + x1] - sum[y0 * (w + 1) + x1] - sum[y1 * (w + 1) + x0] + sum[y0 * (w + 1) + x0]) / ((y1 - y0) * (x1 - x0));
                ink[y * w + x] = g[y * w + x] < mean * 0.86 - 6;
            }
        });
        return ink;
    }

    /// <summary>Long thin strokes along one direction. <paramref name="step"/> leads to the next point along it, <paramref name="side"/> to the next row.</summary>
    private static List<Piece> Pieces(bool[] ink, int along, int rows, int step, int side, int minRun, int minLength)
    {
        bool At(int i, int row) => row >= 0 && row < rows && i >= 0 && i < along && ink[i * step + row * side];
        var runs = new List<(int From, int To, int Row)>();
        for (int row = 0; row < rows; row++)
            for (int i = 0; i < along; i++)
            {
                if (!ink[i * step + row * side]) continue;
                int start = i, last = i;
                while (i < along && i - last <= 2) { if (ink[i * step + row * side]) last = i; i++; }
                if (last - start + 1 >= minRun) runs.Add((start, last, row));
            }

        // Runs that lie on each other or go on beside each other belong to one stroke.
        runs.Sort((a, b) => a.From.CompareTo(b.From));
        int[] parent = [.. Enumerable.Range(0, runs.Count)];
        int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        var byRow = new List<int>?[rows];
        for (int i = 0; i < runs.Count; i++)
        {
            var (from, _, row) = runs[i];
            for (int near = Math.Max(0, row - 2); near <= Math.Min(rows - 1, row + 2); near++)
                if (byRow[near] is { } before)
                    for (int k = before.Count - 1; k >= 0 && k >= before.Count - 6; k--)
                        if (runs[before[k]].To >= from - 10) parent[Root(i)] = Root(before[k]);
            (byRow[row] ??= []).Add(i);
        }

        var pieces = new List<Piece>();
        foreach (var group in Enumerable.Range(0, runs.Count).GroupBy(Root))
        {
            var part = group.Select(i => runs[i]).ToList();
            int from = part.Min(p => p.From), to = part.Max(p => p.To);
            if (to - from + 1 < minLength) continue;
            // Where the stroke runs, looked at in steps
            int probes = Math.Clamp((to - from) / 6, 8, 400), thin = 0, free = 0, seen = 0;
            var ends = new List<(double I, double Row)>();
            var thick = new List<int>();
            for (int n = 0; n <= probes; n++)
            {
                int i = from + (int)((long)(to - from) * n / probes);
                var here = part.Where(p => p.From <= i && p.To >= i).Select(p => p.Row).ToList();
                if (here.Count == 0) continue;
                seen++;
                int top = here.Min(), bottom = here.Max();
                if (bottom - top < 10) thin++;
                thick.Add(bottom - top + 1);
                ends.Add((i, (top + bottom) / 2.0));
                bool above = At(i, top - 2) && At(i, top - 4), below = At(i, bottom + 2) && At(i, bottom + 4);
                if (!above && !below) free++;
            }
            // The headline of Hindi words and the edge of a picture are long as well, but letters hang on them. Text that only stands close does not touch.
            if (seen < probes * 0.7 || thin < seen * 0.9 || free < seen * 0.86) continue;
            double mi = ends.Average(e => e.I), mr = ends.Average(e => e.Row), sxx = ends.Sum(e => (e.I - mi) * (e.I - mi)), sxy = ends.Sum(e => (e.I - mi) * (e.Row - mr));
            double lean = sxx > 0 ? sxy / sxx : 0;
            thick.Sort();
            pieces.Add(new Piece(from, to, mr + lean * (from - mi), mr + lean * (to - mi), thick[thick.Count / 2]));
        }
        return pieces;
    }
}
