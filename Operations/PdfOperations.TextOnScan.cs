using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace KoraKagaz;

public static partial class PdfOperations
{
    /// <summary>One line of printed letters as found in the picture of a page.</summary>
    /// <param name="Boxes">Exactly around the letters, in page coordinates; several when the line runs askew.</param>
    private sealed record PrintedLine(List<PdfRect> Boxes, double Size, double OriginX, double BaselineY, double Tilt, Color Ink, Color Paper);

    /// <summary>
    /// Finds the printed letters that belong to recognised text. On a scan that text lies unseen on the picture, and its box is often lower and
    /// higher than the letters: painting over that box took parts of the next line away, and new text came out too large.
    /// Null when no line stands out there; then the box has to do.
    /// </summary>
    private static PrintedLine? PrintedLineLocked(IntPtr doc, int pageIndex, PdfRect where, double angleDeg, string text)
    {
        if (IsSlanted(angleDeg)) return null;
        IntPtr page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero) return null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            (int w, int h) = ComputeUniformPixelSize(Math.Max(1.0, PdfiumNative.FPDF_GetPageWidth(page)), Math.Max(1.0, PdfiumNative.FPDF_GetPageHeight(page)), 220.0, minPx: 200, maxPx: 2800);
            bitmap = PdfiumNative.FPDFBitmap_Create(w, h, 0);
            if (bitmap == IntPtr.Zero) return null;
            PdfiumNative.FPDFBitmap_FillRect(bitmap, 0, 0, w, h, 0xFFFFFFFF);
            PdfiumNative.FPDF_RenderPageBitmap(bitmap, page, 0, 0, w, h, 0, 0x01);
            IntPtr buf = PdfiumNative.FPDFBitmap_GetBuffer(bitmap);
            int stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
            if (buf == IntPtr.Zero || stride <= 0) return null;
            byte[] px = new byte[stride * h];
            Marshal.Copy(buf, px, 0, px.Length);
            PdfiumNative.FPDF_DeviceToPage(page, 0, 0, w, h, 0, 0, 0, out double ox, out double oy);
            PdfiumNative.FPDF_DeviceToPage(page, 0, 0, w, h, 0, w, 0, out double xx, out double xy);
            PdfiumNative.FPDF_DeviceToPage(page, 0, 0, w, h, 0, 0, h, out double yx, out double yy);
            var map = new PageCoordMap(w, h, new Point(ox, oy), new Point(xx, xy), new Point(yx, yy));
            if (!map.IsValid) return null;

            // From here on as if the text ran from left to right; u goes along the line and v upwards, from the middle of the box
            PdfRect box = Along(where, angleDeg);
            double height = box.Top - box.Bottom, width = box.Right - box.Left, midX = (box.Left + box.Right) / 2, midY = (box.Top + box.Bottom) / 2, step = 0.3;
            if (height < 2 || width < 2 || height > 300) return null;
            int At(double u, double v, double cos, double sin)
            {
                double x = midX + u * cos - v * sin, y = midY + u * sin + v * cos;
                PdfRect p = Along(new PdfRect(x, y, x, y), -angleDeg);
                Point d = map.PdfToDip(p.Left, p.Bottom);
                return Math.Clamp((int)d.Y, 0, h - 1) * stride + Math.Clamp((int)d.X, 0, w - 1) * 4;
            }
            int Light(int o) => (px[o + 2] * 30 + px[o + 1] * 59 + px[o] * 11) / 100;

            int rows = (int)(height * 2.4 / step) + 1, cols = Math.Clamp((int)(width / 0.35), 12, 1500);
            double low = -height * 1.2;
            var light = new int[rows * cols];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++) light[r * cols + c] = Light(At(width * ((c + 0.5) / cols - 0.5), low + r * step, 1, 0));
            int[] sorted = [.. light];
            Array.Sort(sorted);
            int paper = sorted[sorted.Length / 2];
            int differs = Math.Max(36, Math.Max(paper - sorted[sorted.Length / 100], sorted[^(sorted.Length / 100 + 1)] - paper) * 2 / 5);

            // Pages are often scanned a little askew: the direction in which rows of ink and empty rows differ most is that of the lines
            double reach = Math.Max(width / 2, Math.Min(110, height * 9));
            double Sharp(double degrees)
            {
                double cos = Math.Cos(degrees * Math.PI / 180), sin = Math.Sin(degrees * Math.PI / 180), sum = 0;
                int before = 0;
                for (double v = -height * 1.2; v <= height * 1.2; v += 0.5)
                {
                    int n = 0;
                    for (double u = -reach; u <= reach; u += reach / 140) if (Math.Abs(Light(At(u, v, cos, sin)) - paper) > differs) n++;
                    if (n > 238) n = before; // a drawn line
                    sum += (double)(n - before) * (n - before);
                    before = n;
                }
                return sum;
            }
            double tilt = 0, sharpest = Sharp(0) * 1.06;
            for (double a = -8; a <= 8; a += 0.5) if (Sharp(a) is var one && one > sharpest) (tilt, sharpest) = (a, one);
            if (tilt != 0) for (double a = tilt - 0.4, middle = tilt; a <= middle + 0.41; a += 0.1) if (Sharp(a) is var one && one > sharpest) (tilt, sharpest) = (a, one);
            if (Math.Abs(tilt) < 0.25) tilt = 0;
            double tc = Math.Cos(tilt * Math.PI / 180), ts = Math.Sin(tilt * Math.PI / 180);

            var at = new int[rows * cols];
            var ink = new double[rows];
            for (int r = 0; r < rows; r++)
            {
                int n = 0;
                for (int c = 0; c < cols; c++)
                {
                    int o = at[r * cols + c] = At(width * ((c + 0.5) / cols - 0.5), low + r * step, tc, ts);
                    if (Math.Abs((light[r * cols + c] = Light(o)) - paper) > differs) n++;
                }
                ink[r] = n > cols * 0.85 ? 0 : (double)n / cols; // a drawn line goes from side to side and is no text
            }
            double most = ink.Max(), least = Math.Max(1.5 / cols, most * 0.07);
            if (most < 0.02) return null;

            // The box of a line that runs askew is higher than the line
            double lineHeight = Math.Max(2, height - Math.Abs(ts) * width);
            (int From, int To, double Weight) best = default;
            for (int r = 0; r < rows; r++)
            {
                if (ink[r] <= least) continue;
                int from = r;
                double weight = 0;
                for (; r < rows && ink[r] > least; r++)
                    if (Math.Abs(low + r * step) <= lineHeight * 0.5) weight += ink[r];
                if (weight > best.Weight) best = (from, r - 1, weight);
            }
            if (best.Weight <= 0) return null;
            if ((best.To - best.From + 1) * step > lineHeight * 1.25 || best.From == 0 || best.To == rows - 1)
            {
                // Lines that touch, or a stamp behind them: the emptiest row on each side is where one ends and the next begins
                int Row(double v) => Math.Clamp((int)((v - low) / step), 0, rows - 1);
                int heart = Enumerable.Range(Row(-lineHeight * 0.3), Math.Max(1, Row(lineHeight * 0.3) - Row(-lineHeight * 0.3))).MaxBy(r => ink[r]);
                double heartAt = low + heart * step;
                int Emptiest(double from, double to) => Enumerable.Range(Row(from), Math.Max(1, Row(to) - Row(from))).MinBy(r => ink[r] + Math.Abs(r - heart) * 1e-6);
                best = (Emptiest(heartAt - lineHeight * 0.8, heartAt - lineHeight * 0.2) + 1, Emptiest(heartAt + lineHeight * 0.2, heartAt + lineHeight * 0.95) - 1, 1);
                if (best.To <= best.From || ink[best.From - 1] > ink[heart] * 0.45 || ink[Math.Min(rows - 1, best.To + 1)] > ink[heart] * 0.45) return null;
            }
            double bottom = low + best.From * step, top = low + (best.To + 1) * step, tall = top - bottom;
            if (tall < lineHeight * 0.25 || tall < 2) return null; // only a speck

            bool indic = ContainsIndic(text);
            double up = indic ? 0.86 : text.Any(ch => char.IsUpper(ch) || char.IsDigit(ch) || "bdfhklt()[]/|₹$&%\"'".Contains(ch)) ? 0.72 : 0.53;
            double down = indic ? 0.18 : text.Any("gjpqy()[]|Q".Contains) ? 0.21 : text.Any(",;".Contains) ? 0.13 : 0;
            double size = tall / (up + down);
            if (text.Trim().Length > 3)
            {
                double one = ShapedText.Width(text.Trim(), 100, false, indic ? "Nirmala UI" : "Arial") / 100;
                if (one > 0) size = Math.Clamp(width / one, size * 0.8, size * 1.2);
            }

            // The colour of the letters is that of their darkest parts; the edges are mixed with the paper
            var letters = new List<(int Far, int At)>();
            for (int i = best.From * cols; i < (best.To + 1) * cols; i++)
                if (Math.Abs(light[i] - paper) is var far && far > differs) letters.Add((far, at[i]));
            letters.Sort((a, b) => b.Far.CompareTo(a.Far));
            var dark = letters.Take(Math.Max(1, letters.Count / 4)).ToList();
            byte Mean(int part) => (byte)Math.Round(dark.Average(d => px[d.At + part]));

            var blank = Enumerable.Range(0, light.Length).Where(i => Math.Abs(light[i] - paper) <= 6).Select(i => at[i]).ToList();
            byte Middle(int part) { var all = blank.Select(o => px[o + part]).Order().ToList(); return all.Count > 0 ? all[all.Count / 2] : (byte)paper; }

            PdfRect Back(double l, double t, double rr, double b2) => Along(new PdfRect(l, t, rr, b2), -angleDeg);
            // A line askew is covered by a row of small boxes that follow it
            var boxes = new List<PdfRect>();
            int parts = Math.Clamp((int)Math.Ceiling(Math.Abs(ts) * width / 0.5), 1, 200);
            for (int i = 0; i < parts; i++)
            {
                double u1 = width * ((double)i / parts - 0.5), u2 = width * ((i + 1.0) / parts - 0.5), y = midY + (u1 + u2) / 2 * ts;
                boxes.Add(Back(midX + u1 * tc, y + top * tc + 0.4, midX + u2 * tc, y + bottom * tc - 0.4));
            }
            double baseline = bottom + down * size;
            PdfRect start = Back(midX - width / 2 * tc - baseline * ts, midY - width / 2 * ts + baseline * tc, midX - width / 2 * tc - baseline * ts, midY - width / 2 * ts + baseline * tc);
            return new PrintedLine(boxes, size, start.Left, start.Bottom, tilt, Color.FromRgb(Mean(2), Mean(1), Mean(0)), Color.FromRgb(Middle(2), Middle(1), Middle(0)));
        }
        finally
        {
            if (bitmap != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(bitmap);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    /// <summary>The recognised words that were marked. Those of the lines above and below can reach into the marked place, but only with a part.</summary>
    private static List<CollectedTextRun> RecognisedIn(IEnumerable<CollectedTextRun> runs, IReadOnlyList<PdfRect> marked) => [.. runs.Where(r => r.IsInvisible
        && marked.Any(b => (r.Box.Left + r.Box.Right) / 2 >= b.Left - 1 && (r.Box.Left + r.Box.Right) / 2 <= b.Right + 1 || Math.Min(r.Box.Right, b.Right) - Math.Max(r.Box.Left, b.Left) > (b.Right - b.Left) * 0.6
            ? Math.Min(r.Box.Top, b.Top) - Math.Max(r.Box.Bottom, b.Bottom) >= Math.Min(r.Box.Top - r.Box.Bottom, b.Top - b.Bottom) * 0.75 : false))];

    /// <summary>Text on a scan gets the place, size and colour of the printed letters.</summary>
    private static EditableTextBlock AsPrintedLocked(IntPtr doc, EditableTextBlock block, IEnumerable<CollectedTextRun> recognised)
    {
        List<Point> starts = [.. recognised.Select(r => new Point(r.MatX, r.MatY))];
        if (starts.Count > 0) block = block with { RecognisedRects = block.SelectionLineRects ?? [block.Bounds], RecognisedStarts = starts };
        IReadOnlyList<PdfRect> places = block.SelectionLineRects is { Count: > 0 } many ? many : [block.Bounds];
        string[] lines = block.Text.Replace("\r", "").Split('\n');
        var found = places.Select((p, i) => PrintedLineLocked(doc, block.PageIndex, p, block.TextAngleDeg, lines.Length == places.Count ? lines[i] : block.Text)).ToList();
        if (found.TrueForAll(f => f is null))
        {
            // Nothing stands out, such as letters on a drawing: then at least as wide as before
            double one = lines.Max(l => ShapedText.Width(l.Trim(), 100, false, ContainsIndic(l) ? "Nirmala UI" : "Arial")) / 100, wide = places.Max(p => Along(p, block.TextAngleDeg) is var q ? q.Right - q.Left : 0);
            return one > 0 && !IsSlanted(block.TextAngleDeg) ? block with { FontSizePt = (float)Math.Clamp(Math.Min(block.FontSizePt, wide / one), 4, MaxTextSize) } : block;
        }
        List<PdfRect> boxes = [.. places.SelectMany((p, i) => found[i]?.Boxes ?? [p])];
        var sizes = found.OfType<PrintedLine>().Select(f => f.Size).Order().ToList();
        PrintedLine first = found.OfType<PrintedLine>().First();
        return block with
        {
            Bounds = new PdfRect(boxes.Min(b => b.Left), boxes.Max(b => b.Top), boxes.Max(b => b.Right), boxes.Min(b => b.Bottom)),
            SelectionLineRects = boxes,
            FontSizePt = (float)Math.Clamp(Math.Round(sizes[sizes.Count / 2] * 2) / 2, 4, MaxTextSize),
            FillColor = first.Ink,
            SampledBackgroundColor = first.Paper,
            TextAngleDeg = block.TextAngleDeg + (Math.Abs(first.Tilt) >= 0.75 ? first.Tilt : 0),
            OriginX = found[0] is null ? block.OriginX : first.OriginX,
            BaselineY = found[0] is null ? block.BaselineY : first.BaselineY,
        };
    }
}
