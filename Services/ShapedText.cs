using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace KoraKagaz;

/// <summary>
/// Draws Hindi and the other Indian scripts correctly on PDFsharp pages. PDFsharp puts letters side by side in typing order, but in these scripts
/// vowel signs move before their consonant and letters join. Windows works out the right shapes and places; each shape is stored once per document
/// and reused. The typed text lies invisibly on top, so that searching and copying work.
/// </summary>
internal static class ShapedText
{
    private const double Em = 1000, Box = 4000, Left = 1500, Base = 2500;
    private static readonly ConditionalWeakTable<PdfDocument, Dictionary<(Uri Font, int Face, ushort Glyph, uint Colour), XForm?>> s_shapes = [];

    public static void DrawText(this XGraphics gfx, string text, XFont font, XBrush brush, XPoint baseline)
    {
        if (!PdfOperations.ContainsIndic(text) || gfx.PdfPage?.Owner is not { } doc)
        {
            gfx.DrawString(text, font, brush, baseline);
            return;
        }
        XColor colour = brush is XSolidBrush solid ? solid.Color : XColors.Black;
        FormattedText shaped = Shape(text, font);
        var shapes = s_shapes.GetValue(doc, _ => []);
        var drawing = new DrawingGroup();
        using (DrawingContext dc = drawing.Open()) dc.DrawText(shaped, new Point(0, -shaped.Baseline));
        foreach (GlyphRun run in Runs(drawing))
        {
            double x = baseline.X + run.BaselineOrigin.X, y = baseline.Y + run.BaselineOrigin.Y, size = run.FontRenderingEmSize;
            for (int i = 0; i < run.GlyphIndices.Count; i++)
            {
                Point offset = run.GlyphOffsets is { Count: > 0 } o ? o[i] : default;
                if (ShapeOf(doc, shapes, run.GlyphTypeface, run.GlyphIndices[i], colour) is { } form)
                    gfx.DrawImage(form, x + offset.X - Left / Em * size, y - offset.Y - Base / Em * size, Box / Em * size, Box / Em * size);
                x += run.AdvanceWidths[i];
            }
        }

        // Word by word, stretched to the drawn width, so that a selection covers what it should.
        var unseen = new XSolidBrush(XColor.FromArgb(0, 0, 0, 0));
        XFontStyleEx style = (font.Bold ? XFontStyleEx.Bold : 0) | (font.Italic ? XFontStyleEx.Italic : 0);
        var typed = new XFont("Nirmala UI", font.Size, style); // the caller's font may lack these letters
        for (int at = 0; at < text.Length;)
        {
            if (char.IsWhiteSpace(text[at])) { at++; continue; }
            int end = at;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++; // the space goes along, or readers join the words
            string word = text[at..end];
            Rect place = shaped.BuildHighlightGeometry(new Point(0, 0), at, end - at)?.Bounds ?? Rect.Empty;
            double plain = gfx.MeasureString(word, typed).Width;
            if (!place.IsEmpty && plain > 0)
            {
                XGraphicsState state = gfx.Save();
                gfx.TranslateTransform(baseline.X + place.X, baseline.Y);
                gfx.ScaleTransform(Math.Max(0.05, place.Width / plain), 1);
                gfx.DrawString(word, typed, unseen, new XPoint(0, 0));
                gfx.Restore(state);
            }
            at = end;
        }
    }

    /// <summary>The width as drawn by <see cref="DrawText"/>.</summary>
    public static double TextWidth(this XGraphics gfx, string text, XFont font) =>
        PdfOperations.ContainsIndic(text) ? Shape(text, font).WidthIncludingTrailingWhitespace : gfx.MeasureString(text, font).Width;

    /// <summary>The width of <see cref="Placed"/> text.</summary>
    public static double Width(string text, double size, bool bold, string family = "Nirmala UI, Segoe UI") => Shape(text, family, size, bold, italic: false).WidthIncludingTrailingWhitespace;

    private static FormattedText Shape(string text, XFont font) => Shape(text, "Nirmala UI, Segoe UI", font.Size, font.Bold, font.Italic);

    private static FormattedText Shape(string text, string family, double size, bool bold, bool italic) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily(family), italic ? FontStyles.Italic : FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
        size, Brushes.Black, 1.0);

    private static IEnumerable<GlyphRun> Runs(DrawingGroup group)
    {
        foreach (Drawing d in group.Children)
            if (d is GlyphRunDrawing { GlyphRun: { } run }) yield return run;
            else if (d is DrawingGroup inner) foreach (GlyphRun r in Runs(inner)) yield return r;
    }

    private static XForm? ShapeOf(PdfDocument doc, Dictionary<(Uri, int, ushort, uint), XForm?> shapes, GlyphTypeface face, ushort glyph, XColor colour)
    {
        uint argb = ((uint)(colour.A * 255) << 24) | ((uint)colour.R << 16) | ((uint)colour.G << 8) | colour.B;
        var key = (face.FontUri, HashCode.Combine(face.Weight, face.Style, face.StyleSimulations), glyph, argb);
        if (shapes.TryGetValue(key, out XForm? known)) return known;
        var outline = PathGeometry.CreateFromGeometry(face.GetGlyphOutline(glyph, Em, Em));
        if (outline.Figures.Count == 0) return shapes[key] = null; // a space
        var path = new XGraphicsPath { FillMode = XFillMode.Winding };
        XPoint from = default;
        Walk(outline, p => { path.StartFigure(); from = At(p); }, p => { path.AddLine(from, At(p)); from = At(p); },
            (a, b, p) => { path.AddBezier(from, At(a), At(b), At(p)); from = At(p); }, path.CloseFigure);
        var form = new XForm(doc, XUnit.FromPoint(Box), XUnit.FromPoint(Box));
        using (XGraphics g = XGraphics.FromForm(form)) g.DrawPath(new XSolidBrush(colour), path);
        return shapes[key] = form;
    }

    private static XPoint At(Point p) => new(Left + p.X, Base + p.Y);

    /// <summary>Goes along an outline; every curve arrives as a cubic one.</summary>
    private static void Walk(PathGeometry outline, Action<Point> move, Action<Point> line, Action<Point, Point, Point> curve, Action close)
    {
        foreach (PathFigure f in outline.Figures)
        {
            Point p = f.StartPoint;
            move(p);
            void Line(Point to) { line(to); p = to; }
            void Curve(Point a, Point b, Point to) { curve(a, b, to); p = to; }
            // A quadratic curve is a cubic one with its handles two thirds of the way.
            void Quadratic(Point c, Point to) => Curve(p + (c - p) * 2 / 3, to + (c - to) * 2 / 3, to);
            foreach (PathSegment s in f.Segments)
                switch (s)
                {
                    case LineSegment l: Line(l.Point); break;
                    case PolyLineSegment pl: foreach (Point q in pl.Points) Line(q); break;
                    case BezierSegment b: Curve(b.Point1, b.Point2, b.Point3); break;
                    case PolyBezierSegment pb: for (int i = 0; i + 2 < pb.Points.Count; i += 3) Curve(pb.Points[i], pb.Points[i + 1], pb.Points[i + 2]); break;
                    case QuadraticBezierSegment q: Quadratic(q.Point1, q.Point2); break;
                    case PolyQuadraticBezierSegment pq: for (int i = 0; i + 1 < pq.Points.Count; i += 2) Quadratic(pq.Points[i], pq.Points[i + 1]); break;
                    default: throw new InvalidOperationException($"Unknown outline part {s.GetType().Name}.");
                }
            close();
        }
    }

    /// <summary>A drawing that many pages share. Close it before the file is closed.</summary>
    internal sealed class Shared : IDisposable
    {
        private IntPtr _drawing;
        private float _left, _bottom;

        /// <summary>Gives the shared drawing at the same place in exchange for the shapes.</summary>
        public IntPtr Take(IntPtr doc, IntPtr shapes)
        {
            if (_drawing == IntPtr.Zero && PdfiumNative.FPDFPageObj_GetBounds(shapes, out float l, out float b, out float r, out float t))
            {
                (_left, _bottom) = (l - 4, b - 4);
                IntPtr sheet = PdfiumNative.FPDF_CreateNewDocument(), page = IntPtr.Zero;
                try
                {
                    page = PdfiumNative.FPDFPage_New(sheet, 0, r - l + 8, t - b + 8);
                    PdfiumNative.FPDFPageObj_Transform(shapes, 1, 0, 0, 1, -_left, -_bottom);
                    PdfiumNative.FPDFPage_InsertObject(page, shapes);
                    PdfiumNative.FPDFPage_GenerateContent(page);
                    _drawing = PdfiumNative.FPDF_NewXObjectFromPage(doc, sheet, 0);
                }
                finally
                {
                    if (page != IntPtr.Zero) PdfiumNative.FPDF_ClosePage(page);
                    PdfiumNative.FPDF_CloseDocument(sheet);
                }
                if (_drawing == IntPtr.Zero) throw new InvalidOperationException("PDFium could not share the drawing.");
            }
            else PdfiumNative.FPDFPageObj_Destroy(shapes);
            IntPtr copy = PdfiumNative.FPDF_NewFormObjectFromXObject(_drawing);
            if (copy == IntPtr.Zero) throw new InvalidOperationException("PDFium could not share the drawing.");
            PdfiumNative.FPDFPageObj_Transform(copy, 1, 0, 0, 1, _left, _bottom);
            return copy;
        }

        public void Dispose()
        {
            if (_drawing != IntPtr.Zero) PdfiumNative.FPDF_CloseXObject(_drawing);
            _drawing = IntPtr.Zero;
        }
    }

    /// <summary>
    /// A line of text for a PDFium page or annotation, starting at the origin. Text in Indian scripts consists of two objects, the drawn shapes and
    /// the invisible typed text; both are always moved together. Call with the PDFium lock held.
    /// </summary>
    internal sealed class Placed
    {
        private IntPtr _text, _shapes;

        /// <param name="once">For the same text on many pages: the shapes are stored once in the file and every page points to them.</param>
        public Placed(IntPtr doc, IntPtr font, float size, string text, bool bold, Color colour, uint alpha, Shared? once = null)
        {
            _text = PdfiumNative.FPDFPageObj_CreateTextObj(doc, font, size);
            if (_text == IntPtr.Zero) throw new InvalidOperationException("PDFium could not create the text.");
            PdfiumNative.FPDFText_SetText(_text, text);
            bool indic = PdfOperations.ContainsIndic(text);
            PdfiumNative.FPDFPageObj_SetFillColor(_text, colour.R, colour.G, colour.B, indic ? 0 : alpha);
            if (!indic) return;

            FormattedText shaped = Shape(text, "Nirmala UI, Segoe UI", size, bold, italic: false);
            var outline = PathGeometry.CreateFromGeometry(shaped.BuildGeometry(new Point(0, -shaped.Baseline)));
            _shapes = PdfiumNative.FPDFPageObj_CreateNewPath(0, 0);
            Walk(outline, p => PdfiumNative.FPDFPath_MoveTo(_shapes, (float)p.X, (float)-p.Y), p => PdfiumNative.FPDFPath_LineTo(_shapes, (float)p.X, (float)-p.Y),
                (a, b, p) => PdfiumNative.FPDFPath_BezierTo(_shapes, (float)a.X, (float)-a.Y, (float)b.X, (float)-b.Y, (float)p.X, (float)-p.Y), () => PdfiumNative.FPDFPath_Close(_shapes));
            PdfiumNative.FPDFPageObj_SetFillColor(_shapes, colour.R, colour.G, colour.B, alpha);
            PdfiumNative.FPDFPath_SetDrawMode(_shapes, 2, false); // non-zero winding, as fonts are filled
            PdfiumNative.FPDFPageObj_Transform(_shapes, 1, 0, 0, 1, 0, 0); // only this makes PDFium measure them; the size stays zero otherwise
            if (once is not null) _shapes = once.Take(doc, _shapes);
            if (PdfiumNative.FPDFPageObj_GetBounds(_text, out float l, out _, out float r, out _) && r - l > 0.1)
                PdfiumNative.FPDFPageObj_Transform(_text, shaped.Width / (r - l), 0, 0, 1, 0, 0);
        }

        public void Bounds(out float left, out float bottom, out float right, out float top) =>
            PdfiumNative.FPDFPageObj_GetBounds(_shapes != IntPtr.Zero ? _shapes : _text, out left, out bottom, out right, out top);

        public void Transform(double a, double b, double c, double d, double e, double f)
        {
            PdfiumNative.FPDFPageObj_Transform(_text, a, b, c, d, e, f);
            if (_shapes != IntPtr.Zero) PdfiumNative.FPDFPageObj_Transform(_shapes, a, b, c, d, e, f);
        }

        public void InsertInto(IntPtr page) => Hand(o => PdfiumNative.FPDFPage_InsertObject(page, o));
        public void AppendTo(IntPtr annotation) => Hand(o => PdfiumNative.FPDFAnnot_AppendObject(annotation, o));

        /// <summary>For text that was not used after all. Does nothing once the page or annotation owns it.</summary>
        public void Discard() => Hand(PdfiumNative.FPDFPageObj_Destroy);

        private void Hand(Action<IntPtr> to)
        {
            if (_shapes != IntPtr.Zero) to(_shapes);
            if (_text != IntPtr.Zero) to(_text);
            _shapes = _text = IntPtr.Zero;
        }
    }
}
