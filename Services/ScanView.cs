using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>The picture of a scanned page, laid straight, and what can be told from it: where the letters stand, how thick and in which colour they are printed, what lies behind them.</summary>
internal sealed class ScanView
{
    private const double Dpi = 300;
    private readonly byte[] _px;            // blue, green, red, how solid
    private readonly bool[] _ink;
    private readonly int _w, _h;
    private readonly double _k, _pageHeight;
    private readonly (int B, int G, int R) _paper;

    /// <param name="lean">What <see cref="ScanLineFinder"/> found: how much the page leans.</param>
    public ScanView(PdfEngine engine, int page, double lean)
    {
        PdfPageSize size = engine.PageSizes[page];
        _pageHeight = size.HeightPt;
        _k = Math.Min(Dpi / 72, 4200 / Math.Max(size.WidthPt, size.HeightPt));
        (_w, _h) = (Math.Max(16, (int)(size.WidthPt * _k)), Math.Max(16, (int)(size.HeightPt * _k)));
        var shot = new FormatConvertedBitmap(engine.RenderPage(page, _w, _h, rotationSteps: 0, dpi: 72 * _k, forPrint: true, lcdText: false), PixelFormats.Bgr32, null, 0);
        byte[] px = new byte[_w * _h * 4];
        shot.CopyPixels(px, _w * 4, 0);
        if (Math.Abs(lean) >= 0.001)
        {
            byte[] straight = new byte[px.Length];
            Array.Fill(straight, (byte)255);
            Parallel.For(0, _h, y =>
            {
                for (int x = 0; x < _w; x++)
                {
                    int fx = (int)Math.Round(x - lean * (y - _h / 2.0)), fy = (int)Math.Round(y + lean * (x - _w / 2.0));
                    if (fx >= 0 && fy >= 0 && fx < _w && fy < _h) Buffer.BlockCopy(px, (fy * _w + fx) * 4, straight, (y * _w + x) * 4, 3);
                }
            });
            px = straight;
        }
        byte[] gray = new byte[_w * _h];
        Parallel.For(0, _h, y => { for (int i = y * _w, e = i + _w; i < e; i++) gray[i] = (byte)((px[i * 4] * 29 + px[i * 4 + 1] * 150 + px[i * 4 + 2] * 77) >> 8); });
        _px = px;
        _ink = ScanLineFinder.Ink(gray, _w, _h);
        _paper = Middle(new Int32Rect(0, 0, _w, _h), Math.Max(1, _w / 300), 0.5);
    }

    private Int32Rect Box(double left, double bottom, double right, double top)
    {
        int x0 = Math.Clamp((int)(left * _k), 0, _w - 1), x1 = Math.Clamp((int)Math.Ceiling(right * _k), x0 + 1, _w), y0 = Math.Clamp((int)((_pageHeight - top) * _k), 0, _h - 1), y1 = Math.Clamp((int)Math.Ceiling((_pageHeight - bottom) * _k), y0 + 1, _h);
        return new Int32Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>The colour that has this share of the box below it, each part on its own.</summary>
    private (int B, int G, int R) Middle(Int32Rect box, int step, double share, bool inkOnly = false)
    {
        var counts = new int[3, 256];
        int n = 0;
        for (int y = box.Y; y < box.Y + box.Height; y += step)
            for (int x = box.X; x < box.X + box.Width; x += step)
            {
                int i = y * _w + x;
                if (inkOnly && !_ink[i]) continue;
                n++;
                for (int c = 0; c < 3; c++) counts[c, _px[i * 4 + c]]++;
            }
        int At(int c) { int sum = 0, v = 0; while (v < 255 && (sum += counts[c, v]) <= n * share) v++; return v; }
        return n == 0 ? (255, 255, 255) : (At(0), At(1), At(2));
    }

    private static int Apart((int B, int G, int R) a, (int B, int G, int R) b) => Math.Max(Math.Abs(a.B - b.B), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.R - b.R)));
    private (int B, int G, int R) Of(int i) => (_px[i * 4], _px[i * 4 + 1], _px[i * 4 + 2]);

    /// <summary>What a box is filled with. Even: one colour all over, not a photo or a run of colours.</summary>
    public (string Hex, bool Even, bool IsPaper, bool Dark) Ground(double left, double bottom, double right, double top)
    {
        Int32Rect box = Box(left, bottom, right, top);
        var middle = Middle(box, 1, 0.5);
        int near = 0, all = 0;
        for (int y = box.Y; y < box.Y + box.Height; y++)
            for (int x = box.X; x < box.X + box.Width; x++)
            {
                all++;
                if (Apart(Of(y * _w + x), middle) <= 16) near++;
            }
        return (Hex(Balanced(middle)), near >= all * 0.55, Apart(middle, _paper) < 10, Light(middle) < 125);
    }

    private static int Light((int B, int G, int R) c) => (c.B * 29 + c.G * 150 + c.R * 77) >> 8;
    /// <summary>As it would be on white paper.</summary>
    private (int B, int G, int R) Balanced((int B, int G, int R) c) => (White(c.B, _paper.B), White(c.G, _paper.G), White(c.R, _paper.R));
    private static int White(int v, int paper) => paper < 120 ? v : Math.Min(255, v * 255 / paper);
    private static string Hex((int B, int G, int R) c) => $"{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>The colour of the letters in a box. Nearly black is black.</summary>
    public string InkColour(double left, double bottom, double right, double top, bool onDark)
    {
        Int32Rect box = Box(left, bottom, right, top);
        // The rims of letters are half paper; what counts is their middle
        var c = onDark ? Middle(box, 1, 0.97) : Balanced(Middle(box, 1, 0.2, inkOnly: true));
        int most = Math.Max(c.B, Math.Max(c.G, c.R)), least = Math.Min(c.B, Math.Min(c.G, c.R));
        return onDark && least > 200 ? "FFFFFF" : !onDark && most - least < 40 && most < 120 ? "000000" : Hex(c);
    }

    /// <summary>The box of a word drawn in until it touches the letters. Lines of a table at its sides are no letters.</summary>
    public StyledTextSpan Tight(StyledTextSpan s)
    {
        Int32Rect box = Box(s.Left, s.Bottom, s.Right, s.Top);
        int wide = box.Width, high = box.Height, reach = Math.Max(3, high / 4);
        var rows = new int[high];
        for (int y = 0; y < high; y++)
            for (int x = 0; x < wide; x++) if (_ink[(box.Y + y) * _w + box.X + x]) rows[y]++;
        for (int y = 0; y < high; y++) if (rows[y] > wide * 0.85) rows[y] = 0;
        // The rows of letters that hold most ink; a neighbour's feet at the rim are parted from it by an empty row
        int most = 0, bestFrom = 0, bestTo = high;
        for (int y = 0; y < high;)
        {
            if (rows[y] == 0) { y++; continue; }
            int from = y, sum = 0;
            while (y < high && (rows[y] > 0 || y + 1 < high && rows[y + 1] > 0)) sum += rows[y++];
            if (sum > most) (most, bestFrom, bestTo) = (sum, from, y);
        }
        if (most < 12 || bestTo - bestFrom < 4) return s;
        int Column(int x) { int n = 0; for (int y = bestFrom; y < bestTo; y++) if (_ink[(box.Y + y) * _w + box.X + x]) n++; return n; }
        // A border of the cell runs through the whole height of the box and has nothing next to it
        bool Border(int x) => high > 1.25 * (bestTo - bestFrom) && Enumerable.Range(0, high).Count(y => _ink[(box.Y + y) * _w + box.X + x]) > 0.9 * high;
        int l = 0, r = wide;
        while (l < r - 4 && (Column(l) == 0 || l < reach && Border(l))) l++;
        while (r > l + 4 && (Column(r - 1) == 0 || wide - r < reach && Border(r - 1))) r--;
        return s with { Left = (box.X + l) / _k, Right = (box.X + r) / _k, Top = _pageHeight - (box.Y + bestFrom) / _k, Bottom = _pageHeight - (box.Y + bestTo) / _k };
    }

    /// <summary>The height the letters stand on: most ink above, least below. In points from the bottom of the page; null when it is not clear.</summary>
    public double? BaseOf(IReadOnlyList<(double Left, double Right)> words, double bottom, double top)
    {
        double high = top - bottom;
        Int32Rect all = Box(words.Min(x => x.Left), bottom - high * 0.35, words.Max(x => x.Right), top);
        var rows = new double[all.Height];
        int wide = words.Sum(x => Box(x.Left, bottom, x.Right, top).Width);
        foreach (var (l, r) in words)
        {
            Int32Rect box = Box(l, bottom, r, top);
            for (int y = 0; y < rows.Length; y++)
                for (int x = box.X; x < box.X + box.Width; x++) if (_ink[(all.Y + y) * _w + x]) rows[y]++;
        }
        // A rule under the words is no row of letters
        for (int y = 0; y < rows.Length; y++) if (rows[y] > wide * 0.85) rows[y] = 0;
        double best = 0;
        int at = -1;
        for (int y = (int)(rows.Length * 0.4); y + 2 < rows.Length; y++)
            if (rows[y - 1] + rows[y] - rows[y + 1] - rows[y + 2] is var drop && drop > best) (best, at) = (drop, y);
        return at < 0 || best < rows.Max() * 0.4 ? null : _pageHeight - (all.Y + at + 1) / _k;
    }

    /// <summary>How thick the strokes are, in points: the middle length of ink across the small letters.</summary>
    public double Stroke(double left, double right, double stands, double size)
    {
        Int32Rect box = Box(left, stands, right, stands + size * 0.5);
        int most = Math.Max(3, (int)(size * _k * 0.3)), n = 0;
        double sum = 0;
        for (int y = box.Y; y < box.Y + box.Height; y++)
            for (int x = box.X, run = 0; x <= box.X + box.Width; x++)
                if (x < box.X + box.Width && _ink[y * _w + x]) run++;
                else { if (run > 0 && run <= most) { sum += run; n++; } run = 0; }
        return n < 12 ? 0 : sum / n / _k;
    }

    /// <summary>
    /// Everything on the scan that is neither text that was read nor a table: logos, stamps, signatures, handwriting, lines. Each comes as a picture of its own.
    /// </summary>
    /// <param name="areas">Where the scan is, in points; the whole page or parts of it.</param>
    /// <param name="words">What is written as text: the box, and whether its ground goes too.</param>
    /// <param name="rules">Rules that are drawn by the table.</param>
    /// <param name="fills">Cells with the colour they are filled with.</param>
    /// <param name="unread">So much writing is left over that the words cannot stand in for the page.</param>
    public List<PageEmbeddedImage> Pictures(IEnumerable<PdfRect> areas, IEnumerable<PdfRect> words, IEnumerable<PdfRect> rules, IEnumerable<PdfRect> fills, out bool unread)
    {
        byte[] left = new byte[_px.Length];
        foreach (PdfRect a in areas)
        {
            Int32Rect box = Box(a.Left, a.Bottom, a.Right, a.Top);
            Parallel.For(box.Y, box.Y + box.Height, y =>
            {
                for (int i = y * _w + box.X, e = i + box.Width; i < e; i++)
                {
                    var c = Of(i);
                    if (Apart(c, _paper) <= 40 && !(_ink[i] && Apart(c, _paper) > 25)) continue;
                    c = Balanced(c);
                    (left[i * 4], left[i * 4 + 1], left[i * 4 + 2], left[i * 4 + 3]) = ((byte)Math.Min(c.B, 249), (byte)c.G, (byte)c.R, 255);
                }
            });
        }
        foreach (PdfRect f in fills)
        {
            Int32Rect box = Box(f.Left, f.Bottom, f.Right, f.Top);
            var ground = Middle(box, 1, 0.5);
            Clear(left, box, i => Apart(Of(i), ground) <= 40);
        }
        foreach (PdfRect r in rules) Clear(left, Box(r.Left, r.Bottom, r.Right, r.Top), null);
        foreach (PdfRect r in words)
        {
            Int32Rect box = Box(r.Left, r.Bottom, r.Right, r.Top);
            var ground = Middle(box, 1, 0.5);
            if (Apart(ground, _paper) <= 40) { Clear(left, box, null); continue; }
            ground = Balanced(ground);
            for (int y = box.Y; y < box.Y + box.Height; y++)
                for (int x = box.X; x < box.X + box.Width; x++)
                    if ((y * _w + x) * 4 is var i && left[i + 3] != 0) (left[i], left[i + 1], left[i + 2]) = ((byte)Math.Min(ground.B, 249), (byte)ground.G, (byte)ground.R);
        }

        var found = new List<PageEmbeddedImage>();
        long lost = 0;
        int ink = 0;
        for (int i = 0; i < _ink.Length; i++) if (_ink[i]) ink++;
        PdfRect[] text = [.. words];
        Int32Rect print = text.Length == 0 ? new Int32Rect(0, 0, _w, _h) : Box(text.Min(r => r.Left), text.Min(r => r.Bottom), text.Max(r => r.Right), text.Max(r => r.Top));
        PageEmbeddedImage Cut(Int32Rect box)
        {
            byte[] part = new byte[box.Width * box.Height * 4];
            for (int y = 0; y < box.Height; y++)
                for (int x = 0; x < box.Width; x++)
                {
                    int from = ((box.Y + y) * _w + box.X + x) * 4, to = (y * box.Width + x) * 4;
                    bool on = left[from + 3] != 0;
                    for (int c = 0; c < 3; c++) part[to + c] = on ? left[from + c] : (byte)255;
                    part[to + 3] = 255;
                }
            var image = BitmapSource.Create(box.Width, box.Height, 72 * _k, 72 * _k, PixelFormats.Bgr32, null, part, box.Width * 4);
            return new PageEmbeddedImage(box.X / _k, (box.X + box.Width) / _k, _pageHeight - (box.Y + box.Height) / _k, _pageHeight - box.Y / _k, box.Width, box.Height, PdfiumPicture.Encode(image, null)) { IsScrap = true };
        }
        foreach (Int32Rect box in PdfOperations.PageDrawings.Pieces(left, _w, _h, int.MaxValue))
        {
            double wide = box.Width / _k, high = box.Height / _k;
            int inked = 0;
            for (int y = box.Y; y < box.Y + box.Height; y++)
                for (int x = box.X; x < box.X + box.Width; x++) if (left[(y * _w + x) * 4 + 3] != 0) inked++;
            bool line = Math.Max(wide, high) >= 36 && Math.Min(wide, high) < 10 && inked >= 0.12 * box.Width * box.Height;
            if (!line && (Math.Min(wide, high) < 10 || inked < 0.015 * box.Width * box.Height || inked < 60)) { lost += inked; continue; }
            // The shadow at the rim of the glass. It can be more ink than the whole text; only where it reaches into the text it may hide something.
            bool rim = box.X < 3 * _k || box.Y < 3 * _k || box.X + box.Width > _w - 3 * _k || box.Y + box.Height > _h - 3 * _k;
            if (rim && (Math.Min(wide, high) < 24 || Math.Max(wide, high) > 0.8 * Math.Max(_w, _h) / _k))
            {
                long inside = 0;
                for (int y = Math.Max(box.Y, print.Y); y < Math.Min(box.Y + box.Height, print.Y + print.Height); y++)
                    for (int x = Math.Max(box.X, print.X); x < Math.Min(box.X + box.Width, print.X + print.Width); x++) if (left[(y * _w + x) * 4 + 3] != 0) inside++;
                if (inside > 0.02 * ink) found.Add(Cut(box)); // It stays behind the text
                continue;
            }
            found.Add(Cut(box));
        }
        // Small pieces are dust on a clean page. Where they are many, they are writing that could not be read.
        // In real scans dust was up to 0.03 of the ink; pages with handwriting or a dark ground had 0.06 to 2.
        unread = lost > 0.05 * ink;
        return found;
    }

    private void Clear(byte[] left, Int32Rect box, Func<int, bool>? which)
    {
        for (int y = box.Y; y < box.Y + box.Height; y++)
            for (int x = box.X; x < box.X + box.Width; x++)
                if (y * _w + x is var i && (which is null || which(i))) left[i * 4 + 3] = 0;
    }
}
