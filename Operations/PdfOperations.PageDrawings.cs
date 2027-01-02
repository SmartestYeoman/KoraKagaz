using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public static partial class PdfOperations
{
    /// <summary>
    /// What is drawn on a page besides its letters and pictures: bar codes, boxes, charts, rules, signatures. An export that takes over text,
    /// tables and pictures would lose it. Works on a copy of the document of its own.
    /// </summary>
    internal sealed class PageDrawings(byte[] pdfBytes, string? password) : IDisposable
    {
        private const double Dpi = 200, Scale = Dpi / 72;
        private const int Cell = 8, MostPieces = 40;
        private PdfiumDocHandle? _doc;

        /// <summary>Pictures with places in points from the lower left corner of the page as it is seen. Nothing is taken from the areas in <paramref name="skip"/>.</summary>
        /// <param name="fills">The cells of those tables that have a colour.</param>
        /// <param name="tables">Tables that are drawn anew, on the page as it is seen: straight lines and boxes inside them are left out, everything else there stays, such as a seal behind the table.</param>
        /// <param name="seen">From a place in the PDF to the page as it is seen.</param>
        /// <param name="rules">The lines of those tables. Cleared where one drawing holds the lines of a table together with more.</param>
        public List<PageEmbeddedImage> Get(int pageIndex, IReadOnlyList<Rect> skip, IReadOnlyList<Rect> tables, IReadOnlyList<Rect> rules, IReadOnlyList<Rect> fills, Func<PdfRect, Rect> seen)
        {
            int w, h;
            var mixed = new List<Rect>();
            byte[] px;
            double pageH;
            lock (PdfiumNative.SyncRoot)
            {
                _doc ??= new PdfiumDocHandle(pdfBytes, password);
                IntPtr page = PdfiumNative.FPDF_LoadPage(_doc.Doc, pageIndex);
                if (page == IntPtr.Zero) return [];
                IntPtr bmp = IntPtr.Zero;
                try
                {
                    int left = 0;
                    for (int i = PdfiumNative.FPDFPage_CountObjects(page) - 1; i >= 0; i--)
                    {
                        IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                        if (IsTakenElsewhere(obj, PdfiumNative.FS_MATRIX.Identity) || OfTable(obj, PdfiumNative.FS_MATRIX.Identity)) { if (PdfiumNative.FPDFPage_RemoveObject(page, obj)) PdfiumNative.FPDFPageObj_Destroy(obj); }
                        else left += KeepDrawings(obj, PdfiumNative.FS_MATRIX.Identity, 0, OfTable);
                    }
                    if (left == 0) return [];

                    pageH = PdfiumNative.FPDF_GetPageHeight(page);
                    double scale = Math.Min(Scale, 5000 / Math.Max(1.0, Math.Max(pageH, PdfiumNative.FPDF_GetPageWidth(page))));
                    w = Math.Max(1, (int)(PdfiumNative.FPDF_GetPageWidth(page) * scale));
                    h = Math.Max(1, (int)(pageH * scale));
                    bmp = PdfiumNative.FPDFBitmap_Create(w, h, 1);
                    if (bmp == IntPtr.Zero) return [];
                    PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0);
                    PdfiumNative.FPDF_RenderPageBitmap(bmp, page, 0, 0, w, h, 0, 0);
                    int stride = PdfiumNative.FPDFBitmap_GetStride(bmp);
                    px = new byte[w * 4 * h];
                    IntPtr from = PdfiumNative.FPDFBitmap_GetBuffer(bmp);
                    for (int y = 0; y < h; y++) Marshal.Copy(from + y * stride, px, y * w * 4, w * 4);
                }
                finally
                {
                    if (bmp != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(bmp);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            // Only what the table draws again itself is left out. A seal, a box in a cell or a pattern behind the table stays.
            bool OfTable(IntPtr obj, PdfiumNative.FS_MATRIX at)
            {
                if (tables.Count == 0 || PdfiumNative.FPDFPageObj_GetType(obj) != PdfiumNative.FPDF_PAGEOBJ_PATH || !PdfiumNative.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t)) return false;
                if (PdfiumNative.FPDFPageObj_GetMatrix(obj, out var own)) at = PdfiumNative.FS_MATRIX.Multiply(own, at);
                Point Seen(double x, double y) { (double px, double py) = at.Transform(x, y); return seen(new PdfRect(px, py, px, py)).TopLeft; }
                var corners = new List<Point>();
                int parts = PdfiumNative.FPDFPath_CountSegments(obj), on = 0, off = 0;
                Point last = default, start = default;
                void Side(Point a, Point z)
                {
                    if ((a - z).Length < 0.5) return;
                    bool again = Math.Min(Math.Abs(a.X - z.X), Math.Abs(a.Y - z.Y)) < 0.4;
                    for (int n = 1; again && n <= 7; n += 2) { Point m = a + (z - a) * (n / 8.0); again = rules.Any(q => q.Contains(m)); }
                    if (again) on++; else off++;
                }
                for (int i = 0; i < parts; i++)
                {
                    IntPtr seg = PdfiumNative.FPDFPath_GetPathSegment(obj, i);
                    if (!PdfiumNative.FPDFPathSegment_GetPoint(seg, out float x, out float y)) return false;
                    Point here = Seen(x, y);
                    corners.Add(here);
                    int kind = PdfiumNative.FPDFPathSegment_GetType(seg);
                    if (kind == PdfiumNative.FPDF_SEGMENT_MOVETO) start = here;
                    else if (kind == PdfiumNative.FPDF_SEGMENT_LINETO) Side(last, here);
                    else off++;
                    last = here;
                    if (PdfiumNative.FPDFPathSegment_GetClose(seg)) Side(last, start);
                }
                if (corners.Count == 0 || on == 0) return false;
                var box = new Rect(new Point(corners.Min(q => q.X), corners.Min(q => q.Y)), new Point(corners.Max(q => q.X), corners.Max(q => q.Y)));
                // A filled area counts only when the cells below it get a colour of their own
                if (off == 0 && box.Width > 3 && box.Height > 3 && PdfiumNative.FPDFPath_GetDrawMode(obj, out int fill, out _) && fill != 0)
                {
                    double coloured = 0;
                    foreach (Rect f in fills) { Rect both = Rect.Intersect(f, box); if (!both.IsEmpty) coloured += both.Width * both.Height; }
                    return coloured >= 0.85 * box.Width * box.Height;
                }
                if (off > 0 && parts > 12) mixed.Add(Rect.Inflate(box, 2, 2));
                return off == 0;
            }

            double k = h / pageH;
            foreach (Rect r in skip.Concat(mixed.SelectMany(m => rules.Concat(fills).Select(q => Rect.Intersect(m, q)))).Where(q => !q.IsEmpty))
            {
                int x0 = Math.Clamp((int)(r.Left * k), 0, w), x1 = Math.Clamp((int)Math.Ceiling(r.Right * k), 0, w);
                for (int y = Math.Clamp((int)(r.Top * k), 0, h); y < Math.Clamp((int)Math.Ceiling(r.Bottom * k), 0, h); y++) Array.Clear(px, (y * w + x0) * 4, (x1 - x0) * 4);
            }
            var found = new List<PageEmbeddedImage>();
            foreach (Int32Rect box in Pieces(px, w, h))
            {
                byte[] part = new byte[box.Width * box.Height * 4];
                for (int y = 0; y < box.Height; y++) Array.Copy(px, ((box.Y + y) * w + box.X) * 4, part, y * box.Width * 4, box.Width * 4);
                var image = BitmapSource.Create(box.Width, box.Height, Dpi, Dpi, PixelFormats.Bgra32, null, part, box.Width * 4);
                var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(image) } };
                using var ms = new MemoryStream();
                png.Save(ms);
                found.Add(new PageEmbeddedImage(box.X / k, (box.X + box.Width) / k, pageH - (box.Y + box.Height) / k, pageH - box.Y / k, box.Width, box.Height, ms.ToArray()) { IsDrawing = true });
            }
            return found;
        }

        /// <summary>Letters, and pictures large enough to be taken over as pictures.</summary>
        private static bool IsTakenElsewhere(IntPtr obj, PdfiumNative.FS_MATRIX at)
        {
            int type = PdfiumNative.FPDFPageObj_GetType(obj);
            if (type == PdfiumNative.FPDF_PAGEOBJ_TEXT) return !PdfEngine.BarCodeFont().IsMatch(FontName(obj));
            if (type != PdfiumNative.FPDF_PAGEOBJ_IMAGE || !PdfiumNative.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t)) return false;
            (double x1, double y1) = at.Transform(l, b);
            (double x2, double y2) = at.Transform(r, t);
            return Math.Abs(x2 - x1) >= 16 && Math.Abs(y2 - y1) >= 16;
        }

        private static string FontName(IntPtr text)
        {
            byte[] name = new byte[128];
            IntPtr font = PdfiumNative.FPDFTextObj_GetFont(text);
            int length = font == IntPtr.Zero ? 0 : (int)PdfiumNative.FPDFFont_GetBaseFontName(font, name, (UIntPtr)name.Length);
            return length is > 1 and <= 128 ? System.Text.Encoding.UTF8.GetString(name, 0, length - 1) : "";
        }

        /// <summary>Takes letters and pictures out of a group too. Returns how many drawings are left.</summary>
        private static int KeepDrawings(IntPtr obj, PdfiumNative.FS_MATRIX parent, int depth, Func<IntPtr, PdfiumNative.FS_MATRIX, bool> ofTable)
        {
            if (PdfiumNative.FPDFPageObj_GetType(obj) != PdfiumNative.FPDF_PAGEOBJ_FORM) return 1;
            if (depth > 6) return 0;
            PdfiumNative.FS_MATRIX at = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var m) ? PdfiumNative.FS_MATRIX.Multiply(m, parent) : parent;
            int left = 0;
            for (int i = PdfiumNative.FPDFFormObj_CountObjects(obj) - 1; i >= 0; i--)
            {
                IntPtr inner = PdfiumNative.FPDFFormObj_GetObject(obj, i);
                if (IsTakenElsewhere(inner, at) || ofTable(inner, at)) { if (PdfiumNative.FPDFFormObj_RemoveObject(obj, inner)) PdfiumNative.FPDFPageObj_Destroy(inner); }
                else left += KeepDrawings(inner, at, depth + 1, ofTable);
            }
            return left;
        }

        /// <summary>Boxes around drawings that hang together. White alone does not count.</summary>
        internal static List<Int32Rect> Pieces(byte[] px, int w, int h, int most = MostPieces)
        {
            int cw = (w + Cell - 1) / Cell, ch = (h + Cell - 1) / Cell;
            var ink = new bool[cw * ch];
            for (int y = 0; y < h; y++)
                for (int x = 0, i = y * w * 4; x < w; x++, i += 4)
                    if (px[i + 3] > 12 && (px[i] < 250 || px[i + 1] < 250 || px[i + 2] < 250)) ink[y / Cell * cw + x / Cell] = true;
            var boxes = new List<Int32Rect>();
            var todo = new Stack<int>();
            for (int start = 0; start < ink.Length; start++)
            {
                if (!ink[start]) continue;
                int x0 = cw, x1 = 0, y0 = ch, y1 = 0;
                ink[start] = false;
                todo.Push(start);
                while (todo.TryPop(out int at))
                {
                    int cx = at % cw, cy = at / cw;
                    (x0, x1, y0, y1) = (Math.Min(x0, cx), Math.Max(x1, cx), Math.Min(y0, cy), Math.Max(y1, cy));
                    for (int ny = Math.Max(0, cy - 1); ny <= Math.Min(ch - 1, cy + 1); ny++)
                        for (int nx = Math.Max(0, cx - 1); nx <= Math.Min(cw - 1, cx + 1); nx++)
                            if (ink[ny * cw + nx]) { ink[ny * cw + nx] = false; todo.Push(ny * cw + nx); }
                }
                int px0 = x0 * Cell, py0 = y0 * Cell;
                boxes.Add(new Int32Rect(px0, py0, Math.Min(w, (x1 + 1) * Cell) - px0, Math.Min(h, (y1 + 1) * Cell) - py0));
            }
            if (boxes.Count <= most) return boxes;
            int l = boxes.Min(b => b.X), t = boxes.Min(b => b.Y);
            return [new Int32Rect(l, t, boxes.Max(b => b.X + b.Width) - l, boxes.Max(b => b.Y + b.Height) - t)];
        }

        public void Dispose() { lock (PdfiumNative.SyncRoot) _doc?.Dispose(); }
    }
}
