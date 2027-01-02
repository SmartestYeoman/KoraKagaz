using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public static partial class PdfOperations
{

    // -----------------------------------------------------------------------
    // Annotations: 100% Native Lossless PDFium (Highlight, Underline, Strikeout,
    // Sticky Note, Typewriter, Ink, Rectangle, Line, Arrow, Movable Stamp + CRUD)
    // -----------------------------------------------------------------------

    public static byte[] AddHighlight(byte[] pdfBytes, string? password, int pageIndex, IReadOnlyList<PdfRect> rects, Color color)
        => AddTextMarkup(pdfBytes, password, pageIndex, rects, PdfAnnotKind.Highlight, color);

    public static byte[] AddTextMarkup(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        IReadOnlyList<PdfRect> rects,
        PdfAnnotKind kind,
        Color color,
        string? selectedText = null)
    {
        var validRects = rects.Where(r => Math.Abs(r.Right - r.Left) > 0.1 && Math.Abs(r.Top - r.Bottom) > 0.1).ToList();
        if (validRects.Count == 0) return pdfBytes;
        rects = validRects;
        int subtype = kind switch
        {
            PdfAnnotKind.Underline => PdfiumNative.FPDF_ANNOT_UNDERLINE,
            PdfAnnotKind.Strikeout => PdfiumNative.FPDF_ANNOT_STRIKEOUT,
            _ => PdfiumNative.FPDF_ANNOT_HIGHLIGHT
        };
        uint alpha = kind == PdfAnnotKind.Highlight ? 115u : 245u;

        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr annot = IntPtr.Zero;
            try
            {
                annot = PdfiumNative.FPDFPage_CreateAnnot(page, subtype);
                if (annot == IntPtr.Zero)
                    throw new InvalidOperationException($"PDFium failed to create {kind} annotation.");

                float minL = float.MaxValue, maxR = float.MinValue, minB = float.MaxValue, maxT = float.MinValue;
                foreach (PdfRect r in rects)
                {
                    float l = (float)Math.Min(r.Left, r.Right);
                    float ri = (float)Math.Max(r.Left, r.Right);
                    float b = (float)Math.Min(r.Bottom, r.Top);
                    float t = (float)Math.Max(r.Bottom, r.Top);
                    if (ri <= l + 0.1f || t <= b + 0.1f) continue;

                    minL = Math.Min(minL, l);
                    maxR = Math.Max(maxR, ri);
                    minB = Math.Min(minB, b);
                    maxT = Math.Max(maxT, t);

                    var quad = new PdfiumNative.FS_QUADPOINTSF
                    {
                        X1 = l, Y1 = t,
                        X2 = ri, Y2 = t,
                        X3 = l, Y3 = b,
                        X4 = ri, Y4 = b
                    };
                    PdfiumNative.FPDFAnnot_AppendAttachmentPoints(annot, ref quad);
                }

                var bounds = new PdfiumNative.FS_RECTF { Left = minL, Top = maxT, Right = maxR, Bottom = minB };
                PdfiumNative.FPDFAnnot_SetRect(annot, ref bounds);
                PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, color.R, color.G, color.B, alpha);
                PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", Environment.UserName);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", kind.ToString());
                if (!string.IsNullOrWhiteSpace(selectedText))
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", selectedText.Trim());
            }
            finally
            {
                if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Added {kind} ({rects.Count} band(s)) on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddStickyNote(byte[] pdfBytes, string? password, int pageIndex, Point pdfPoint, string text, string author, Color color)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr annot = IntPtr.Zero;
            try
            {
                annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_TEXT);
                if (annot == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create sticky note annotation.");

                var rect = new PdfiumNative.FS_RECTF
                {
                    Left = (float)(pdfPoint.X - 10),
                    Bottom = (float)(pdfPoint.Y - 10),
                    Right = (float)(pdfPoint.X + 10),
                    Top = (float)(pdfPoint.Y + 10)
                };
                PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);
                PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, color.R, color.G, color.B, 255);
                PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", "StickyNote");
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", text);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", string.IsNullOrWhiteSpace(author) ? Environment.UserName : author);
            }
            finally
            {
                if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Added StickyNote on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddRectangle(byte[] pdfBytes, string? password, int pageIndex, PdfRect rect, Color strokeColor, float strokeWidth = 2f)
    {
        var sw = Stopwatch.StartNew();
        PdfRect norm = NormalizeRect(rect, minSize: 8.0);
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr annot = IntPtr.Zero;
            try
            {
                annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_SQUARE);
                if (annot == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create rectangle annotation.");

                var fsr = ToFsRect(norm);
                PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                PdfiumNative.FPDFAnnot_SetBorder(annot, 0f, 0f, Math.Clamp(strokeWidth, 0.75f, 8f));
                PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, strokeColor.R, strokeColor.G, strokeColor.B, 245);
                PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", "Rectangle");
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", Environment.UserName);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "KoraKagazMeta", FormatColorMeta(strokeColor, strokeWidth));
            }
            finally
            {
                if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Added Rectangle on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddInk(byte[] pdfBytes, string? password, int pageIndex, IReadOnlyList<Point> pdfPoints, Color color, float strokeWidth = 2.2f)
    {
        if (pdfPoints.Count < 2) return pdfBytes;
        var sw = Stopwatch.StartNew();

        var pts = new List<PdfiumNative.FS_POINTF>(pdfPoints.Count);
        Point last = pdfPoints[0];
        pts.Add(new PdfiumNative.FS_POINTF { X = (float)last.X, Y = (float)last.Y });
        for (int i = 1; i < pdfPoints.Count; i++)
        {
            Point p = pdfPoints[i];
            if (i == pdfPoints.Count - 1 || (p - last).Length >= 1.2)
            {
                pts.Add(new PdfiumNative.FS_POINTF { X = (float)p.X, Y = (float)p.Y });
                last = p;
            }
        }
        if (pts.Count < 2) return pdfBytes;

        float pad = Math.Max(3f, strokeWidth * 1.5f);
        float minX = pts.Min(p => p.X) - pad;
        float maxX = pts.Max(p => p.X) + pad;
        float minY = pts.Min(p => p.Y) - pad;
        float maxY = pts.Max(p => p.Y) + pad;

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr annot = IntPtr.Zero;
            try
            {
                annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_INK);
                if (annot == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create ink annotation.");

                var arr = pts.ToArray();
                PdfiumNative.FPDFAnnot_AddInkStroke(annot, arr, (UIntPtr)arr.Length);
                var fsr = new PdfiumNative.FS_RECTF { Left = minX, Top = maxY, Right = maxX, Bottom = minY };
                PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                PdfiumNative.FPDFAnnot_SetBorder(annot, 0f, 0f, Math.Clamp(strokeWidth, 0.75f, 8f));
                PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, color.R, color.G, color.B, 245);
                PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", "Ink");
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", Environment.UserName);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "KoraKagazMeta", FormatColorMeta(color, strokeWidth));
            }
            finally
            {
                if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Added Ink ({pts.Count} pts) on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddLineOrArrow(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        Point startPdf,
        Point endPdf,
        Color color,
        float strokeWidth = 2.2f,
        bool isArrow = true)
    {
        var sw = Stopwatch.StartNew();
        if ((endPdf - startPdf).Length < 4.0) return pdfBytes;

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                CreateLineOrArrowStampAnnotLocked(page, startPdf, endPdf, color, strokeWidth, isArrow, Environment.UserName);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Added {(isArrow ? "Arrow" : "Line")} on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddTypewriter(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        PdfRect rect,
        string text,
        Color color,
        float fontSize = 11.5f,
        bool drawBox = true,
        Color? camouflageBgColor = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return pdfBytes;
        var sw = Stopwatch.StartNew();
        PdfRect norm = NormalizeRect(rect, minSize: 28.0);

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                CreateTypewriterStampAnnotLocked(src.Doc, page, norm, text.Trim(), color, fontSize, drawBox, Environment.UserName, camouflageBgColor);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Added Typewriter text on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddStamp(byte[] pdfBytes, string? password, int pageIndex, Point pdfCenter, StampConfig stamp, PdfRect? customRect = null)
    {
        var sw = Stopwatch.StartNew();
        string label = string.IsNullOrWhiteSpace(stamp.Text) ? "APPROVED" : stamp.Text.Trim().ToUpperInvariant();

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                CreateVectorStampAnnotLocked(src.Doc, page, pdfCenter, stamp, customRect, Environment.UserName);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Placed Stamp '{label}' on page {pageIndex + 1} (native vector annot) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    /// <summary>
    /// Decodes a custom image file (PNG, JPG, BMP, GIF, TIFF, WebP) and scales down oversized photos
    /// while preserving full 32-bit alpha transparency.
    /// </summary>
    public static BitmapSource LoadImageFromFile(string imagePath, int maxSidePx = 1600)
    {
        BitmapSource src = ImagePdfService.Upright(File.ReadAllBytes(imagePath));
        int maxSide = Math.Max(src.PixelWidth, src.PixelHeight);
        if (maxSide > maxSidePx)
        {
            double scale = (double)maxSidePx / maxSide;
            var scaled = new TransformedBitmap(src, new ScaleTransform(scale, scale));
            scaled.Freeze();
            src = scaled;
        }
        return src;
    }

    /// <summary>
    /// Applies smooth anti-aliased white-background knockout (ideal for scanned signatures/seals)
    /// and opacity scaling in BGRA32 so the live preview matches the embedded PDF pixel-for-pixel.
    /// </summary>
    public static BitmapSource PrepareImageForOverlay(BitmapSource source, bool removeWhiteBg, double opacity)
    {
        double op = Math.Clamp(opacity, 0.1, 1.0);
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        if (removeWhiteBg || op < 0.999)
        {
            for (int i = 0; i < px.Length; i += 4)
            {
                byte b = px[i];
                byte g = px[i + 1];
                byte r = px[i + 2];
                byte a = px[i + 3];
                if (a == 0) continue;

                double effA = a;
                if (removeWhiteBg)
                {
                    int lum = (r * 299 + g * 587 + b * 114) / 1000;
                    int chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    if (lum >= 242 && chroma <= 18)
                        effA = 0;
                    else if (lum >= 214 && chroma <= 30)
                        effA *= (242.0 - lum) / 28.0;
                }

                effA *= op;
                px[i + 3] = (byte)Math.Clamp(Math.Round(effA), 0, 255);
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        result.Freeze();
        return result;
    }

    /// <summary>
    /// Embeds a custom image into the PDF as a native movable/resizable FPDF_ANNOT_STAMP annotation
    /// with full alpha transparency, keeping all existing PDF text 100% lossless vector.
    /// </summary>
    public static byte[] AddImage(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        PdfRect targetRect,
        BitmapSource image,
        bool removeWhiteBg = false,
        double opacity = 1.0,
        string? label = null)
    {
        var sw = Stopwatch.StartNew();
        PdfRect norm = NormalizeRect(targetRect, minSize: 16.0);
        BitmapSource prepared = PrepareImageForOverlay(image, removeWhiteBg, opacity);
        int w = prepared.PixelWidth;
        int h = prepared.PixelHeight;
        int srcStride = w * 4;
        byte[] bgraPixels = new byte[srcStride * h];
        prepared.CopyPixels(bgraPixels, srcStride, 0);

        string displayLabel = string.IsNullOrWhiteSpace(label) ? "Custom Image" : label.Trim();

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr annot = IntPtr.Zero;
            IntPtr fpdfBmp = IntPtr.Zero;
            try
            {
                annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_STAMP);
                if (annot == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create image stamp annotation.");

                var fsr = ToFsRect(norm);
                PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", "Image");
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", displayLabel);
                PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", Environment.UserName);

                fpdfBmp = PdfiumNative.FPDFBitmap_Create(w, h, alpha: 1);
                if (fpdfBmp == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to allocate image bitmap.");

                IntPtr destBuf = PdfiumNative.FPDFBitmap_GetBuffer(fpdfBmp);
                int destStride = PdfiumNative.FPDFBitmap_GetStride(fpdfBmp);
                for (int row = 0; row < h; row++)
                    Marshal.Copy(bgraPixels, row * srcStride, IntPtr.Add(destBuf, row * destStride), srcStride);

                IntPtr imgObj = PdfiumNative.FPDFPageObj_NewImageObj(src.Doc);
                if (imgObj == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create image page object.");

                bool appended = false;
                try
                {
                    if (!PdfiumNative.FPDFImageObj_SetBitmap(IntPtr.Zero, 0, imgObj, fpdfBmp))
                        throw new InvalidOperationException("PDFium failed to assign bitmap to image object.");

                    UprightBox up = UprightLocked(page, norm);
                    PdfiumNative.FPDFImageObj_SetMatrix(imgObj, up.A * up.Width, up.B * up.Width, up.C * up.Height, up.D * up.Height, up.E, up.F);
                    if (!PdfiumNative.FPDFAnnot_AppendObject(annot, imgObj))
                        throw new InvalidOperationException("PDFium failed to append image object to annotation.");
                    appended = true;
                }
                finally
                {
                    if (!appended) PdfiumNative.FPDFPageObj_Destroy(imgObj);
                }
            }
            finally
            {
                if (fpdfBmp != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(fpdfBmp);
                if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Placed Image '{displayLabel}' ({w}x{h}px) on page {pageIndex + 1} (native vector-preserving) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    /// <summary>
    /// Permanently embeds an image directly into the PDF page content stream (FPDFPage_InsertObject + FPDFPage_GenerateContent)
    /// as part of the paper itself rather than an interactive annotation. Cannot be dragged/deleted as an annotation,
    /// prints even when annotations are disabled, and keeps all surrounding PDF text 100% crisp vector.
    /// </summary>
    public static byte[] EmbedImageIntoPageContent(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        PdfRect targetRect,
        BitmapSource image,
        bool removeWhiteBg = false,
        double opacity = 1.0,
        string? label = null)
    {
        var sw = Stopwatch.StartNew();
        PdfRect norm = NormalizeRect(targetRect, minSize: 16.0);
        BitmapSource prepared = PrepareImageForOverlay(image, removeWhiteBg, opacity);
        int w = prepared.PixelWidth;
        int h = prepared.PixelHeight;
        int srcStride = w * 4;
        byte[] bgraPixels = new byte[srcStride * h];
        prepared.CopyPixels(bgraPixels, srcStride, 0);

        string displayLabel = string.IsNullOrWhiteSpace(label) ? "Embedded Image" : label.Trim();

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr fpdfBmp = IntPtr.Zero;
            try
            {
                fpdfBmp = PdfiumNative.FPDFBitmap_Create(w, h, alpha: 1);
                if (fpdfBmp == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to allocate image bitmap.");

                IntPtr destBuf = PdfiumNative.FPDFBitmap_GetBuffer(fpdfBmp);
                int destStride = PdfiumNative.FPDFBitmap_GetStride(fpdfBmp);
                for (int row = 0; row < h; row++)
                    Marshal.Copy(bgraPixels, row * srcStride, IntPtr.Add(destBuf, row * destStride), srcStride);

                IntPtr imgObj = PdfiumNative.FPDFPageObj_NewImageObj(src.Doc);
                if (imgObj == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to create image page object.");

                bool inserted = false;
                try
                {
                    if (!PdfiumNative.FPDFImageObj_SetBitmap(IntPtr.Zero, 0, imgObj, fpdfBmp))
                        throw new InvalidOperationException("PDFium failed to assign bitmap to image object.");

                    UprightBox up = UprightLocked(page, norm);
                    PdfiumNative.FPDFImageObj_SetMatrix(imgObj, up.A * up.Width, up.B * up.Width, up.C * up.Height, up.D * up.Height, up.E, up.F);
                    PdfiumNative.FPDFPage_InsertObject(page, imgObj);
                    inserted = true;
                    PdfiumNative.FPDFPage_GenerateContent(page);
                }
                finally
                {
                    if (!inserted) PdfiumNative.FPDFPageObj_Destroy(imgObj);
                }
            }
            finally
            {
                if (fpdfBmp != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(fpdfBmp);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = QpdfGraphicsStates.Keep(pdfBytes, SavePdfiumDocLocked(src.Doc), password);
            AppLogger.Action("Annotate", $"Permanently embedded image '{displayLabel}' ({w}x{h}px) into page {pageIndex + 1} content stream in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    /// <summary>
    /// Converts an existing interactive image/stamp annotation on a page into a permanent part of the page content stream,
    /// removing the annotation wrapper so it behaves as part of the paper.
    /// </summary>
    public static byte[] EmbedExistingImageAnnotationPermanently(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        int annotIndex,
        PdfRect targetRect,
        string? label = null)
    {
        BitmapSource? extracted = ExtractImageAnnotationBitmap(pdfBytes, password, pageIndex, annotIndex);
        if (extracted is null)
            throw new InvalidOperationException("Could not extract bitmap from the selected image annotation.");

        byte[] withoutAnnot = DeleteAnnotation(pdfBytes, password, pageIndex, annotIndex);
        return EmbedImageIntoPageContent(withoutAnnot, password, pageIndex, targetRect, extracted, removeWhiteBg: false, opacity: 1.0, label: label);
    }

    public static BitmapSource? ExtractImageAnnotationBitmap(byte[] pdfBytes, string? password, int pageIndex, int annotIndex)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount) return null;
            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) return null;
            IntPtr annot = IntPtr.Zero;
            try
            {
                annot = PdfiumNative.FPDFPage_GetAnnot(page, annotIndex);
                if (annot == IntPtr.Zero) return null;
                int objCount = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
                for (int i = 0; i < objCount; i++)
                {
                    IntPtr obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
                    if (obj == IntPtr.Zero || PdfiumNative.FPDFPageObj_GetType(obj) != PdfiumNative.FPDF_PAGEOBJ_IMAGE)
                        continue;

                    IntPtr fpdfBmp = PdfiumNative.FPDFImageObj_GetBitmap(obj);
                    if (fpdfBmp == IntPtr.Zero)
                        fpdfBmp = PdfiumPicture.DrawLocked(src.Doc, page, obj, mostDpi: 0);
                    if (fpdfBmp == IntPtr.Zero) continue;

                    try
                    {
                        int bw = PdfiumNative.FPDFBitmap_GetWidth(fpdfBmp);
                        int bh = PdfiumNative.FPDFBitmap_GetHeight(fpdfBmp);
                        int stride = PdfiumNative.FPDFBitmap_GetStride(fpdfBmp);
                        IntPtr ptr = PdfiumNative.FPDFBitmap_GetBuffer(fpdfBmp);
                        if (bw < 2 || bh < 2 || stride <= 0 || ptr == IntPtr.Zero) continue;

                        int fmtCode = PdfiumNative.FPDFBitmap_GetFormat(fpdfBmp);
                        if (fmtCode is < 1 or > 4) continue;
                        PixelFormat pf = fmtCode switch
                        {
                            1 => PixelFormats.Gray8,
                            2 => PixelFormats.Bgr24,
                            3 => PixelFormats.Bgr32,
                            _ => PixelFormats.Bgra32
                        };
                        long rawBytes = (long)stride * bh;
                        if (rawBytes <= 0 || rawBytes > 128L * 1024L * 1024L) continue;
                        byte[] raw = new byte[(int)rawBytes];
                        Marshal.Copy(ptr, raw, 0, raw.Length);
                        var bmp = BitmapSource.Create(bw, bh, 96, 96, pf, null, raw, stride);
                        BitmapSource bgra = pf == PixelFormats.Bgra32
                            ? bmp
                            : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                        bgra.Freeze();
                        return bgra;
                    }
                    finally
                    {
                        PdfiumNative.FPDFBitmap_Destroy(fpdfBmp);
                    }
                }
                return null;
            }
            finally
            {
                if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    public static byte[] ReplaceImageAnnotation(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        int annotIndex,
        PdfRect targetRect,
        BitmapSource image,
        bool removeWhiteBg = false,
        double opacity = 1.0,
        string? label = null)
    {
        byte[] withoutOld = DeleteAnnotation(pdfBytes, password, pageIndex, annotIndex);
        // DeleteAnnotation saves via PDFium FPDF_SaveAsCopy, which preserves encryption; keep password intact!
        return AddImage(withoutOld, password, pageIndex, targetRect, image, removeWhiteBg, opacity, label);
    }

    public static byte[] UpdateStampAnnotation(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        int annotIndex,
        StampConfig stamp)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, annotIndex);
                if (annot == IntPtr.Zero)
                    throw new ArgumentOutOfRangeException(nameof(annotIndex));

                PdfRect rect;
                string author;
                try
                {
                    PdfiumNative.FPDFAnnot_GetRect(annot, out var r);
                    rect = new PdfRect(r.Left, r.Top, r.Right, r.Bottom);
                    author = ReadAnnotString(annot, "T");
                    if (string.IsNullOrWhiteSpace(author)) author = Environment.UserName;
                }
                finally
                {
                    PdfiumNative.FPDFPage_CloseAnnot(annot);
                }

                var center = new Point((rect.Left + rect.Right) * 0.5, (rect.Bottom + rect.Top) * 0.5);
                PdfiumNative.FPDFPage_RemoveAnnot(page, annotIndex);
                CreateVectorStampAnnotLocked(src.Doc, page, center, stamp, rect, author);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Updated Stamp #{annotIndex} on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    internal static List<PdfAnnotInfo> ReadPageAnnotationsFromPageLocked(IntPtr page, int pageIndex)
    {
        var list = new List<PdfAnnotInfo>();
        int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (int i = 0; i < count; i++)
        {
            IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == IntPtr.Zero) continue;
            try
            {
                int sub = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                if (sub is PdfiumNative.FPDF_ANNOT_LINK or PdfiumNative.FPDF_ANNOT_POPUP or PdfiumNative.FPDF_ANNOT_WIDGET)
                    continue;

                if (!PdfiumNative.FPDFAnnot_GetRect(annot, out var r))
                    continue;

                string subj = ReadAnnotString(annot, "Subj");
                string author = ReadAnnotString(annot, "T");
                string contents = ReadAnnotString(annot, "Contents");
                string meta = ReadKoraKagazMeta(annot);

                PdfAnnotKind kind = ClassifyAnnot(sub, subj);
                Color col = ReadAnnotColor(annot, kind, meta);
                double strokeW = 2.0;
                if (PdfiumNative.FPDFAnnot_GetBorder(annot, out _, out _, out float bw) && bw > 0.1f)
                    strokeW = bw;

                var rect = new PdfRect(
                    Math.Min(r.Left, r.Right),
                    Math.Max(r.Top, r.Bottom),
                    Math.Max(r.Left, r.Right),
                    Math.Min(r.Top, r.Bottom));
                list.Add(new PdfAnnotInfo(pageIndex, i, kind, rect, col, author, contents, strokeW, string.IsNullOrEmpty(meta) ? null : meta));
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }
        return list;
    }

    public static List<PdfAnnotInfo> ReadAllAnnotations(byte[] pdfBytes, string? password)
    {
        var list = new List<PdfAnnotInfo>();
        try
        {
            lock (PdfiumNative.SyncRoot)
            {
                using var src = new PdfiumDocHandle(pdfBytes, password);
                for (int p = 0; p < src.PageCount; p++)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, p);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        list.AddRange(ReadPageAnnotationsFromPageLocked(page, p));
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Annotate", "Annotation scan error", ex.Message);
        }
        return list;
    }

    public static List<StickyNoteInfo> ReadStickyNotes(byte[] pdfBytes, string? password)
        => ReadAllAnnotations(pdfBytes, password)
            .Where(a => a.Kind == PdfAnnotKind.StickyNote)
            .Select(a => new StickyNoteInfo(a.PageIndex, a.AnnotIndex, a.Rect, a.Author, a.Contents))
            .ToList();

    public static int FindHighlightAnnotAt(byte[] pdfBytes, string? password, int pageIndex, Point pdfPoint)
    {
        const double pad = 4.0;
        var hit = ReadAllAnnotations(pdfBytes, password)
            .Where(a => a.PageIndex == pageIndex && a.Kind is PdfAnnotKind.Highlight or PdfAnnotKind.Underline or PdfAnnotKind.Strikeout)
            .LastOrDefault(a => pdfPoint.X >= a.Rect.Left - pad && pdfPoint.X <= a.Rect.Right + pad &&
                                pdfPoint.Y >= a.Rect.Bottom - pad && pdfPoint.Y <= a.Rect.Top + pad);
        return hit?.AnnotIndex ?? -1;
    }

    public static byte[] MoveOrResizeAnnotation(byte[] pdfBytes, string? password, int pageIndex, int annotIndex, PdfRect newRect)
    {
        var sw = Stopwatch.StartNew();
        PdfRect norm = NormalizeRect(newRect, minSize: 8.0);
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
                if (annotIndex < 0 || annotIndex >= count)
                    return pdfBytes;

                IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, annotIndex);
                if (annot == IntPtr.Zero) return pdfBytes;

                PdfAnnotKind kind;
                PdfRect oldRect;
                Color col;
                string author, contents, meta;

                try
                {
                    int sub = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                    string subj = ReadAnnotString(annot, "Subj");
                    kind = ClassifyAnnot(sub, subj);
                    author = ReadAnnotString(annot, "T");
                    contents = ReadAnnotString(annot, "Contents");
                    meta = ReadKoraKagazMeta(annot);
                    col = ReadAnnotColor(annot, kind, meta);

                    PdfiumNative.FPDFAnnot_GetRect(annot, out var oldFs);
                    oldRect = new PdfRect(
                        Math.Min(oldFs.Left, oldFs.Right),
                        Math.Max(oldFs.Top, oldFs.Bottom),
                        Math.Max(oldFs.Left, oldFs.Right),
                        Math.Min(oldFs.Top, oldFs.Bottom));

                    if (meta.Length == 0 && kind is not (PdfAnnotKind.Image or PdfAnnotKind.StickyNote or PdfAnnotKind.Other))
                        return MoveAsItIs(pdfBytes, password, pageIndex, annotIndex, oldRect, newRect);

                    if (kind is PdfAnnotKind.Typewriter or PdfAnnotKind.Line or PdfAnnotKind.Arrow)
                    {
                        // Rebuild clean unstretched vector appearance below after closing handle
                    }
                    else if (kind == PdfAnnotKind.Ink)
                    {
                        TransformInkPathsLocked(annot, oldRect, norm);
                        var fsr = ToFsRect(norm);
                        PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                        PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumNative.FPDF_ANNOT_APPEARANCEMODE_NORMAL, null);
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                        annot = IntPtr.Zero;
                    }
                    else if (kind is PdfAnnotKind.Highlight or PdfAnnotKind.Underline or PdfAnnotKind.Strikeout)
                    {
                        TransformQuadsLocked(annot, oldRect, norm);
                        var fsr = ToFsRect(norm);
                        PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                        PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumNative.FPDF_ANNOT_APPEARANCEMODE_NORMAL, null);
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                        annot = IntPtr.Zero;
                    }
                    else if (kind == PdfAnnotKind.StickyNote)
                    {
                        double cx = (norm.Left + norm.Right) * 0.5;
                        double cy = (norm.Bottom + norm.Top) * 0.5;
                        var fsr = new PdfiumNative.FS_RECTF
                        {
                            Left = (float)(cx - 10),
                            Bottom = (float)(cy - 10),
                            Right = (float)(cx + 10),
                            Top = (float)(cy + 10)
                        };
                        PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                        annot = IntPtr.Zero;
                    }
                    else
                    {
                        var fsr = ToFsRect(norm);
                        PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
                        if (kind == PdfAnnotKind.Rectangle)
                            PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumNative.FPDF_ANNOT_APPEARANCEMODE_NORMAL, null);
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                        annot = IntPtr.Zero;
                    }
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                }

                if (kind == PdfAnnotKind.Typewriter)
                {
                    ParseTypewriterMeta(meta, out float fs, out bool boxed, out Color? camBg);
                    PdfiumNative.FPDFPage_RemoveAnnot(page, annotIndex);
                    CreateTypewriterStampAnnotLocked(src.Doc, page, norm, contents, col, fs, boxed, author, camBg);
                }
                else if (kind is PdfAnnotKind.Line or PdfAnnotKind.Arrow)
                {
                    ParseLineMeta(meta, oldRect, out Point sOld, out Point eOld, out float lsw, out bool isArrow);
                    Point sNew = MapPoint(sOld, oldRect, norm);
                    Point eNew = MapPoint(eOld, oldRect, norm);
                    PdfiumNative.FPDFPage_RemoveAnnot(page, annotIndex);
                    CreateLineOrArrowStampAnnotLocked(page, sNew, eNew, col, lsw, isArrow, author);
                }
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Moved/resized annotation #{annotIndex} on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    /// <summary>Moves the mark of another program with everything that says where it is; its picture goes along, for it is always drawn into /Rect.</summary>
    private static byte[] MoveAsItIs(byte[] pdfBytes, string? password, int pageIndex, int annotIndex, PdfRect from, PdfRect to)
    {
        to = NormalizeRect(to, minSize: 1.0);
        using var doc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
        if (ResolveSharpItem(doc.Pages[pageIndex].Elements["/Annots"]) is not PdfArray annots || annotIndex >= annots.Elements.Count || ResolveSharpItem(annots.Elements[annotIndex]) is not PdfDictionary mark)
            return pdfBytes;
        void Shift(PdfArray points)
        {
            for (int i = 0; i < points.Elements.Count; i++)
                if (ResolveSharpItem(points.Elements[i]) is PdfArray more) Shift(more);
                else if (i % 2 == 1)
                {
                    Point at = MapPoint(new Point(points.Elements.GetReal(i - 1), points.Elements.GetReal(i)), from, to);
                    points.Elements[i - 1] = new PdfReal(at.X);
                    points.Elements[i] = new PdfReal(at.Y);
                }
        }
        foreach (string key in new[] { "/L", "/Vertices", "/CL", "/InkList", "/QuadPoints" })
            if (ResolveSharpItem(mark.Elements[key]) is PdfArray points) Shift(points);
        mark.Elements["/Rect"] = new PdfArray(doc, new PdfReal(to.Left), new PdfReal(to.Bottom), new PdfReal(to.Right), new PdfReal(to.Top));
        return SaveSharpToBytes(doc);
    }

    public static byte[] UpdateAnnotation(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        int annotIndex,
        Color? newColor = null,
        string? newContents = null)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
                if (annotIndex < 0 || annotIndex >= count) return pdfBytes;

                IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, annotIndex);
                if (annot == IntPtr.Zero) return pdfBytes;

                PdfAnnotKind kind;
                PdfRect rect;
                Color curColor;
                string author, contents, meta;
                float strokeW = 2f;

                try
                {
                    int sub = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                    string subj = ReadAnnotString(annot, "Subj");
                    kind = ClassifyAnnot(sub, subj);
                    author = ReadAnnotString(annot, "T");
                    contents = ReadAnnotString(annot, "Contents");
                    meta = ReadKoraKagazMeta(annot);
                    curColor = ReadAnnotColor(annot, kind, meta);
                    if (PdfiumNative.FPDFAnnot_GetBorder(annot, out _, out _, out float bw) && bw > 0.1f)
                        strokeW = bw;

                    PdfiumNative.FPDFAnnot_GetRect(annot, out var fsr);
                    rect = new PdfRect(
                        Math.Min(fsr.Left, fsr.Right),
                        Math.Max(fsr.Top, fsr.Bottom),
                        Math.Max(fsr.Left, fsr.Right),
                        Math.Min(fsr.Top, fsr.Bottom));

                    if (meta.Length == 0 && kind is (PdfAnnotKind.Stamp or PdfAnnotKind.Line or PdfAnnotKind.Arrow))
                        return pdfBytes; // drawn by another program: making it anew would make another one of it
                    if (meta.Length == 0 && kind == PdfAnnotKind.Typewriter)
                        meta = LookOfTextBox(ReadAnnotString(annot, "DA"), ref curColor);
                    Color targetColor = newColor ?? curColor;
                    string targetContents = newContents ?? contents;

                    if (kind is not (PdfAnnotKind.Typewriter or PdfAnnotKind.Line or PdfAnnotKind.Arrow or PdfAnnotKind.Stamp))
                    {
                        if (newColor is Color c)
                        {
                            uint alpha = kind == PdfAnnotKind.Highlight ? 115u : 245u;
                            // PDFium gives no colour to a mark that still has its picture; without one it draws it anew
                            PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumNative.FPDF_ANNOT_APPEARANCEMODE_NORMAL, null);
                            PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, c.R, c.G, c.B, alpha);
                            if (kind is PdfAnnotKind.Rectangle or PdfAnnotKind.Ink)
                                PdfiumNative.FPDFAnnot_SetStringValue(annot, "KoraKagazMeta", FormatColorMeta(c, strokeW));
                        }
                        if (newContents is not null)
                            PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", newContents);

                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                        annot = IntPtr.Zero;
                    }
                    else
                    {
                        curColor = targetColor;
                        contents = targetContents;
                    }
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                }

                if (kind == PdfAnnotKind.Typewriter)
                {
                    ParseTypewriterMeta(meta, out float fs, out bool boxed, out Color? camBg);
                    PdfiumNative.FPDFPage_RemoveAnnot(page, annotIndex);
                    CreateTypewriterStampAnnotLocked(src.Doc, page, rect, contents, curColor, fs, boxed, author, camBg);
                }
                else if (kind is PdfAnnotKind.Line or PdfAnnotKind.Arrow)
                {
                    ParseLineMeta(meta, rect, out Point sPt, out Point ePt, out float lsw, out bool isArrow);
                    PdfiumNative.FPDFPage_RemoveAnnot(page, annotIndex);
                    CreateLineOrArrowStampAnnotLocked(page, sPt, ePt, curColor, lsw, isArrow, author);
                }
                else if (kind == PdfAnnotKind.Stamp)
                {
                    ParseStampMeta(meta, contents, out string label, out bool includeDate);
                    var center = new Point((rect.Left + rect.Right) * 0.5, (rect.Bottom + rect.Top) * 0.5);
                    PdfiumNative.FPDFPage_RemoveAnnot(page, annotIndex);
                    CreateVectorStampAnnotLocked(src.Doc, page, center, new StampConfig(label, curColor, includeDate), rect, author);
                }
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Updated annotation #{annotIndex} on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    /// <summary>Size and colour of the text from how another program wrote them down: "0 0 1 rg /Helv 24 Tf".</summary>
    private static string LookOfTextBox(string da, ref Color color)
    {
        string[] w = da.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        double Number(int i) => i >= 0 && double.TryParse(w[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
        static byte Part(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        double size = 0;
        color = Colors.Black;
        for (int i = 0; i < w.Length; i++)
            switch (w[i])
            {
                case "Tf": size = Number(i - 1); break;
                case "g": color = Color.FromRgb(Part(Number(i - 1)), Part(Number(i - 1)), Part(Number(i - 1))); break;
                case "rg": color = Color.FromRgb(Part(Number(i - 3)), Part(Number(i - 2)), Part(Number(i - 1))); break;
            }
        return string.Create(CultureInfo.InvariantCulture, $"T|{(size > 0 ? size : 12):0.##}|0");
    }

    public static byte[] DeleteAnnotation(byte[] pdfBytes, string? password, int pageIndex, int annotArrayIndex)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            try
            {
                int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
                if (annotArrayIndex < 0 || annotArrayIndex >= count)
                    return pdfBytes;
                PdfiumNative.FPDFPage_RemoveAnnot(page, annotArrayIndex);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Annotate", $"Deleted annotation #{annotArrayIndex} on page {pageIndex + 1} (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    // --- Internal Annotation Geometry Helpers (PDFium SyncRoot held by caller) ---

    private static void CreateLineOrArrowStampAnnotLocked(
        IntPtr page,
        Point startPdf,
        Point endPdf,
        Color color,
        float strokeWidth,
        bool isArrow,
        string author)
    {
        float sw = Math.Clamp(strokeWidth, 1f, 8f);
        double dx = endPdf.X - startPdf.X;
        double dy = endPdf.Y - startPdf.Y;
        double len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
        double ux = dx / len;
        double uy = dy / len;
        double headLen = isArrow ? Math.Clamp(8.0 + sw * 2.4, 10.0, 22.0) : 0.0;
        double headHalfW = headLen * 0.42;

        float pad = (float)Math.Max(sw * 2.0 + 3.0, headHalfW + 3.0);
        var fsr = new PdfiumNative.FS_RECTF
        {
            Left = (float)(Math.Min(startPdf.X, endPdf.X) - pad),
            Right = (float)(Math.Max(startPdf.X, endPdf.X) + pad),
            Bottom = (float)(Math.Min(startPdf.Y, endPdf.Y) - pad),
            Top = (float)(Math.Max(startPdf.Y, endPdf.Y) + pad)
        };

        IntPtr annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_STAMP);
        if (annot == IntPtr.Zero)
            throw new InvalidOperationException("PDFium failed to create line/arrow annotation.");

        try
        {
            PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
            PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, color.R, color.G, color.B, 255);
            PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", isArrow ? "Arrow" : "Line");
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", string.IsNullOrWhiteSpace(author) ? Environment.UserName : author);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "KoraKagazMeta",
                string.Create(CultureInfo.InvariantCulture, $"L|{startPdf.X:0.##}|{startPdf.Y:0.##}|{endPdf.X:0.##}|{endPdf.Y:0.##}|{sw:0.##}|{(isArrow ? 1 : 0)}|{color.R},{color.G},{color.B}"));

            double shaftEndX = isArrow ? endPdf.X - ux * (headLen * 0.72) : endPdf.X;
            double shaftEndY = isArrow ? endPdf.Y - uy * (headLen * 0.72) : endPdf.Y;
            IntPtr shaft = PdfiumNative.FPDFPageObj_CreateNewPath((float)startPdf.X, (float)startPdf.Y);
            PdfiumNative.FPDFPath_LineTo(shaft, (float)shaftEndX, (float)shaftEndY);
            PdfiumNative.FPDFPageObj_SetStrokeColor(shaft, color.R, color.G, color.B, 245);
            PdfiumNative.FPDFPageObj_SetStrokeWidth(shaft, sw);
            PdfiumNative.FPDFPath_SetDrawMode(shaft, 0, true);
            PdfiumNative.FPDFAnnot_AppendObject(annot, shaft);

            if (isArrow)
            {
                double baseX = endPdf.X - ux * headLen;
                double baseY = endPdf.Y - uy * headLen;
                double px = -uy * headHalfW;
                double py = ux * headHalfW;

                IntPtr head = PdfiumNative.FPDFPageObj_CreateNewPath((float)endPdf.X, (float)endPdf.Y);
                PdfiumNative.FPDFPath_LineTo(head, (float)(baseX + px), (float)(baseY + py));
                PdfiumNative.FPDFPath_LineTo(head, (float)(baseX - px), (float)(baseY - py));
                PdfiumNative.FPDFPath_Close(head);
                PdfiumNative.FPDFPageObj_SetFillColor(head, color.R, color.G, color.B, 250);
                PdfiumNative.FPDFPath_SetDrawMode(head, PdfiumNative.FPDF_FILLMODE_ALTERNATE, false);
                PdfiumNative.FPDFAnnot_AppendObject(annot, head);
            }
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    /// <summary>A box as the reader sees it: its size, and the matrix that puts things drawn upright from its lower left corner onto the page, also when the page is stored sideways.</summary>
    private readonly record struct UprightBox(double Width, double Height, double A, double B, double C, double D, double E, double F)
    {
        internal PdfRect OnPage(double left, double bottom, double right, double top)
        {
            (double x0, double y0, double x1, double y1) = (A * left + C * bottom + E, B * left + D * bottom + F, A * right + C * top + E, B * right + D * top + F);
            return new PdfRect(Math.Min(x0, x1), Math.Max(y0, y1), Math.Max(x0, x1), Math.Min(y0, y1));
        }
    }

    private static UprightBox UprightLocked(IntPtr page, PdfRect r)
    {
        double w = r.Right - r.Left, h = r.Top - r.Bottom;
        return (((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4) switch
        {
            1 => new(h, w, 0, 1, -1, 0, r.Right, r.Bottom),
            2 => new(w, h, -1, 0, 0, -1, r.Right, r.Top),
            3 => new(h, w, 0, -1, 1, 0, r.Left, r.Top),
            _ => new(w, h, 1, 0, 0, 1, r.Left, r.Bottom),
        };
    }

    private static void CreateTypewriterStampAnnotLocked(
        IntPtr doc,
        IntPtr page,
        PdfRect rect,
        string text,
        Color color,
        float fontSize,
        bool drawBox,
        string author,
        Color? camouflageBgColor = null)
    {
        float fs = Math.Clamp(fontSize, 8f, 28f);
        UprightBox up = UprightLocked(page, rect);
        double boxW = Math.Max(48.0, up.Width);
        var wrappedLines = WrapTextForPdfWidth(text, boxW - 12.0, fs);
        double lineStep = fs * 1.30;
        double neededH = Math.Max(up.Height, wrappedLines.Count * lineStep + 12.0);
        // Longer text grows downwards from the upper edge
        double top = up.Height;
        double bottom = top - neededH;
        var fsr = ToFsRect(up.OnPage(0, bottom, boxW, top));

        IntPtr annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_STAMP);
        if (annot == IntPtr.Zero)
            throw new InvalidOperationException("PDFium failed to create typewriter annotation.");

        IntPtr font = IntPtr.Zero;
        try
        {
            PdfiumNative.FPDFAnnot_SetRect(annot, ref fsr);
            PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, color.R, color.G, color.B, 255);
            PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", "Typewriter");
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", text);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", string.IsNullOrWhiteSpace(author) ? Environment.UserName : author);
            string camToken = camouflageBgColor is Color cb ? $"{cb.R},{cb.G},{cb.B}" : "";
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "KoraKagazMeta",
                string.Create(CultureInfo.InvariantCulture, $"T|{fs:0.#}|{(drawBox ? 1 : 0)}|{camToken}|{color.R},{color.G},{color.B}"));

            if (camouflageBgColor is Color camBg)
            {
                IntPtr bg = PdfiumNative.FPDFPageObj_CreateNewRect(fsr.Left, fsr.Bottom, fsr.Right - fsr.Left, fsr.Top - fsr.Bottom);
                PdfiumNative.FPDFPageObj_SetFillColor(bg, camBg.R, camBg.G, camBg.B, 255);
                PdfiumNative.FPDFPath_SetDrawMode(bg, PdfiumNative.FPDF_FILLMODE_ALTERNATE, false);
                PdfiumNative.FPDFAnnot_AppendObject(annot, bg);
            }
            else if (drawBox)
            {
                IntPtr bg = PdfiumNative.FPDFPageObj_CreateNewRect(fsr.Left + 0.5f, fsr.Bottom + 0.5f, (fsr.Right - fsr.Left) - 1f, (fsr.Top - fsr.Bottom) - 1f);
                PdfiumNative.FPDFPageObj_SetFillColor(bg, 255, 255, 255, 225);
                PdfiumNative.FPDFPageObj_SetStrokeColor(bg, color.R, color.G, color.B, 210);
                PdfiumNative.FPDFPageObj_SetStrokeWidth(bg, 1.0f);
                PdfiumNative.FPDFPath_SetDrawMode(bg, PdfiumNative.FPDF_FILLMODE_ALTERNATE, true);
                PdfiumNative.FPDFAnnot_AppendObject(annot, bg);
            }

            font = LoadBestFontLocked(doc, text, "Helvetica", bold: false);
            if (font != IntPtr.Zero)
            {
                double curY = top - 6.0 - fs * 0.85;
                foreach (string line in wrappedLines)
                {
                    if (curY < bottom + 2.0) break;
                    if (!string.IsNullOrEmpty(line))
                    {
                        var typed = new ShapedText.Placed(doc, font, fs, line, bold: false, color, 255);
                        typed.Transform(1, 0, 0, 1, 6.0, curY);
                        typed.Transform(up.A, up.B, up.C, up.D, up.E, up.F);
                        typed.AppendTo(annot);
                    }
                    curY -= lineStep;
                }
            }
        }
        finally
        {
            if (font != IntPtr.Zero) PdfiumNative.FPDFFont_Close(font);
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private static void CreateVectorStampAnnotLocked(
        IntPtr doc,
        IntPtr page,
        Point pdfCenter,
        StampConfig stamp,
        PdfRect? customRect,
        string author)
    {
        string label = string.IsNullOrWhiteSpace(stamp.Text) ? "APPROVED" : stamp.Text.Trim().ToUpperInvariant();
        string? subtitle = stamp.IncludeDate ? WindowsDateTime.FormatDate(DateTime.Now) : null;

        IntPtr boldFont = LoadBestFontLocked(doc, label, "Helvetica-Bold", bold: true);
        IntPtr regFont = LoadBestFontLocked(doc, subtitle, "Helvetica", bold: false);
        if (boldFont == IntPtr.Zero || regFont == IntPtr.Zero)
        {
            if (boldFont != IntPtr.Zero) PdfiumNative.FPDFFont_Close(boldFont);
            if (regFont != IntPtr.Zero) PdfiumNative.FPDFFont_Close(regFont);
            throw new InvalidOperationException("PDFium failed to load font for stamp.");
        }

        IntPtr annot = IntPtr.Zero;
        ShapedText.Placed? mainTxt = null, subTxt = null;
        try
        {
            mainTxt = new ShapedText.Placed(doc, boldFont, 15f, label, bold: true, stamp.Color, 235);
            mainTxt.Bounds(out float ml, out float mb, out float mr, out float mt);
            float mainW = Math.Max(20f, mr - ml);
            float mainH = Math.Max(11f, mt - mb);

            float subW = 0f, subH = 0f, sl = 0f, sb = 0f;
            if (subtitle is not null)
            {
                subTxt = new ShapedText.Placed(doc, regFont, 8.5f, subtitle, bold: false, stamp.Color, 225);
                subTxt.Bounds(out sl, out sb, out float sr, out float st);
                subW = Math.Max(12f, sr - sl);
                subH = Math.Max(7f, st - sb);
            }

            float boxW = Math.Max(108f, Math.Max(mainW, subW) + 26f);
            float boxH = subtitle is not null ? (mainH + subH + 18f) : (mainH + 16f);

            int pageRot = PdfiumNative.FPDFPage_GetRotation(page);
            double angleDeg = 8.0 + (pageRot >= 0 ? (pageRot % 4) * 90.0 : 0.0);
            double rad = angleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);

            double halfRotW = Math.Abs(boxW * 0.5 * cos) + Math.Abs(boxH * 0.5 * sin) + 4.0;
            double halfRotH = Math.Abs(boxW * 0.5 * sin) + Math.Abs(boxH * 0.5 * cos) + 4.0;

            double cx = customRect is PdfRect cr ? (cr.Left + cr.Right) * 0.5 : pdfCenter.X;
            double cy = customRect is PdfRect cr2 ? (cr2.Bottom + cr2.Top) * 0.5 : pdfCenter.Y;

            var naturalFsr = new PdfiumNative.FS_RECTF
            {
                Left = (float)(cx - halfRotW),
                Right = (float)(cx + halfRotW),
                Bottom = (float)(cy - halfRotH),
                Top = (float)(cy + halfRotH)
            };

            annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_STAMP);
            if (annot == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to create stamp annotation.");

            PdfiumNative.FPDFAnnot_SetRect(annot, ref naturalFsr);
            PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, stamp.Color.R, stamp.Color.G, stamp.Color.B, 240);
            PdfiumNative.FPDFAnnot_SetFlags(annot, 4);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", "Stamp");
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", subtitle is not null ? $"{label} ({subtitle})" : label);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "T", string.IsNullOrWhiteSpace(author) ? Environment.UserName : author);
            PdfiumNative.FPDFAnnot_SetStringValue(annot, "KoraKagazMeta",
                $"S|{label}|{(stamp.IncludeDate ? 1 : 0)}|{stamp.Color.R},{stamp.Color.G},{stamp.Color.B}");

            void PlaceObj(IntPtr obj, double localOffsetX, double localOffsetY)
            {
                PdfiumNative.FPDFPageObj_Transform(obj, 1, 0, 0, 1, localOffsetX, localOffsetY);
                PdfiumNative.FPDFPageObj_Transform(obj, cos, sin, -sin, cos, cx, cy);
                PdfiumNative.FPDFAnnot_AppendObject(annot, obj);
            }
            void PlaceText(ShapedText.Placed t, double localOffsetX, double localOffsetY)
            {
                t.Transform(1, 0, 0, 1, localOffsetX, localOffsetY);
                t.Transform(cos, sin, -sin, cos, cx, cy);
                t.AppendTo(annot);
            }

            IntPtr outer = PdfiumNative.FPDFPageObj_CreateNewRect(-boxW / 2f, -boxH / 2f, boxW, boxH);
            PdfiumNative.FPDFPageObj_SetFillColor(outer, stamp.Color.R, stamp.Color.G, stamp.Color.B, 28);
            PdfiumNative.FPDFPageObj_SetStrokeColor(outer, stamp.Color.R, stamp.Color.G, stamp.Color.B, 235);
            PdfiumNative.FPDFPageObj_SetStrokeWidth(outer, 2.2f);
            PdfiumNative.FPDFPath_SetDrawMode(outer, PdfiumNative.FPDF_FILLMODE_ALTERNATE, true);
            PlaceObj(outer, 0, 0);

            IntPtr inner = PdfiumNative.FPDFPageObj_CreateNewRect(-boxW / 2f + 3f, -boxH / 2f + 3f, boxW - 6f, boxH - 6f);
            PdfiumNative.FPDFPageObj_SetStrokeColor(inner, stamp.Color.R, stamp.Color.G, stamp.Color.B, 210);
            PdfiumNative.FPDFPageObj_SetStrokeWidth(inner, 0.8f);
            PdfiumNative.FPDFPath_SetDrawMode(inner, 0, true);
            PlaceObj(inner, 0, 0);

            if (subTxt is not null)
            {
                double mainY = (boxH / 2.0) - 6.0 - mainH - mb;
                double subY = (-boxH / 2.0) + 6.0 - sb;
                PlaceText(mainTxt, -ml - mainW / 2.0, mainY);
                PlaceText(subTxt, -sl - subW / 2.0, subY);
            }
            else
            {
                PlaceText(mainTxt, -ml - mainW / 2.0, -mb - mainH / 2.0);
            }

            if (customRect is PdfRect targetR && (targetR.Right - targetR.Left) >= 36.0 && (targetR.Top - targetR.Bottom) >= 18.0)
            {
                var targetFsr = ToFsRect(NormalizeRect(targetR, 36.0));
                PdfiumNative.FPDFAnnot_SetRect(annot, ref targetFsr);
            }
        }
        finally
        {
            mainTxt?.Discard();
            subTxt?.Discard();
            if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
            PdfiumNative.FPDFFont_Close(boldFont);
            PdfiumNative.FPDFFont_Close(regFont);
        }
    }

    private static void TransformInkPathsLocked(IntPtr annot, PdfRect oldR, PdfRect newR)
    {
        uint strokeCount = PdfiumNative.FPDFAnnot_GetInkListCount(annot);
        if (strokeCount == 0) return;

        var rebuilt = new List<PdfiumNative.FS_POINTF[]>();
        for (uint s = 0; s < strokeCount; s++)
        {
            uint len = PdfiumNative.FPDFAnnot_GetInkListPath(annot, s, null, 0u);
            if (len < 2) continue;
            var buf = new PdfiumNative.FS_POINTF[len];
            PdfiumNative.FPDFAnnot_GetInkListPath(annot, s, buf, len);
            for (int k = 0; k < buf.Length; k++)
            {
                Point mapped = MapPoint(new Point(buf[k].X, buf[k].Y), oldR, newR);
                buf[k] = new PdfiumNative.FS_POINTF { X = (float)mapped.X, Y = (float)mapped.Y };
            }
            rebuilt.Add(buf);
        }

        PdfiumNative.FPDFAnnot_RemoveInkList(annot);
        foreach (var arr in rebuilt)
            PdfiumNative.FPDFAnnot_AddInkStroke(annot, arr, (UIntPtr)arr.Length);
    }

    private static void TransformQuadsLocked(IntPtr annot, PdfRect oldR, PdfRect newR)
    {
        ulong qCount = PdfiumNative.FPDFAnnot_CountAttachmentPoints(annot).ToUInt64();
        for (ulong q = 0; q < qCount; q++)
        {
            if (!PdfiumNative.FPDFAnnot_GetAttachmentPoints(annot, (UIntPtr)q, out var quad)) continue;
            Point p1 = MapPoint(new Point(quad.X1, quad.Y1), oldR, newR);
            Point p2 = MapPoint(new Point(quad.X2, quad.Y2), oldR, newR);
            Point p3 = MapPoint(new Point(quad.X3, quad.Y3), oldR, newR);
            Point p4 = MapPoint(new Point(quad.X4, quad.Y4), oldR, newR);
            var nq = new PdfiumNative.FS_QUADPOINTSF
            {
                X1 = (float)p1.X, Y1 = (float)p1.Y,
                X2 = (float)p2.X, Y2 = (float)p2.Y,
                X3 = (float)p3.X, Y3 = (float)p3.Y,
                X4 = (float)p4.X, Y4 = (float)p4.Y
            };
            PdfiumNative.FPDFAnnot_SetAttachmentPoints(annot, (UIntPtr)q, ref nq);
        }
    }

    private static Point MapPoint(Point pt, PdfRect oldR, PdfRect newR)
    {
        double ow = Math.Max(1.0, oldR.Right - oldR.Left);
        double oh = Math.Max(1.0, oldR.Top - oldR.Bottom);
        double nx = newR.Left + ((pt.X - oldR.Left) / ow) * (newR.Right - newR.Left);
        double ny = newR.Bottom + ((pt.Y - oldR.Bottom) / oh) * (newR.Top - newR.Bottom);
        return new Point(nx, ny);
    }

    private static PdfRect NormalizeRect(PdfRect r, double minSize)
    {
        double l = Math.Min(r.Left, r.Right);
        double ri = Math.Max(r.Left, r.Right);
        double b = Math.Min(r.Bottom, r.Top);
        double t = Math.Max(r.Bottom, r.Top);
        if (ri - l < minSize) ri = l + minSize;
        if (t - b < minSize) b = t - minSize;
        return new PdfRect(l, t, ri, b);
    }

    private static PdfiumNative.FS_RECTF ToFsRect(PdfRect r)
        => new() { Left = (float)r.Left, Top = (float)r.Top, Right = (float)r.Right, Bottom = (float)r.Bottom };

    private static PdfAnnotKind ClassifyAnnot(int subtype, string subj)
    {
        if (subtype == PdfiumNative.FPDF_ANNOT_HIGHLIGHT) return PdfAnnotKind.Highlight;
        if (subtype == PdfiumNative.FPDF_ANNOT_UNDERLINE) return PdfAnnotKind.Underline;
        if (subtype == PdfiumNative.FPDF_ANNOT_STRIKEOUT) return PdfAnnotKind.Strikeout;
        if (subtype == PdfiumNative.FPDF_ANNOT_TEXT) return PdfAnnotKind.StickyNote;
        if (subtype == PdfiumNative.FPDF_ANNOT_FREETEXT) return PdfAnnotKind.Typewriter;
        if (subtype == PdfiumNative.FPDF_ANNOT_INK) return PdfAnnotKind.Ink;
        if (subtype == PdfiumNative.FPDF_ANNOT_SQUARE) return PdfAnnotKind.Rectangle;
        if (subtype == PdfiumNative.FPDF_ANNOT_LINE) return subj.Equals("Arrow", StringComparison.OrdinalIgnoreCase) ? PdfAnnotKind.Arrow : PdfAnnotKind.Line;
        if (subtype == PdfiumNative.FPDF_ANNOT_STAMP)
        {
            if (subj.Equals("Typewriter", StringComparison.OrdinalIgnoreCase)) return PdfAnnotKind.Typewriter;
            if (subj.Equals("Arrow", StringComparison.OrdinalIgnoreCase)) return PdfAnnotKind.Arrow;
            if (subj.Equals("Line", StringComparison.OrdinalIgnoreCase)) return PdfAnnotKind.Line;
            if (subj.Equals("Image", StringComparison.OrdinalIgnoreCase)) return PdfAnnotKind.Image;
            return PdfAnnotKind.Stamp;
        }
        return PdfAnnotKind.Other;
    }

    private static Color ReadAnnotColor(IntPtr annot, PdfAnnotKind kind, string meta)
    {
        if (PdfiumNative.FPDFAnnot_GetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, out uint r, out uint g, out uint b, out _))
            return Color.FromRgb((byte)Math.Min(r, 255), (byte)Math.Min(g, 255), (byte)Math.Min(b, 255));

        if (!string.IsNullOrEmpty(meta))
        {
            string last = meta.Split('|')[^1];
            string[] rgb = last.Split(',');
            if (rgb.Length == 3 && byte.TryParse(rgb[0], out byte cr) && byte.TryParse(rgb[1], out byte cg) && byte.TryParse(rgb[2], out byte cb))
                return Color.FromRgb(cr, cg, cb);
        }

        return kind switch
        {
            PdfAnnotKind.Highlight or PdfAnnotKind.StickyNote => Color.FromRgb(255, 224, 66),
            PdfAnnotKind.Stamp => Color.FromRgb(22, 140, 68),
            _ => Color.FromRgb(229, 57, 53)
        };
    }

    private static string FormatColorMeta(Color c, float sw)
        => string.Create(CultureInfo.InvariantCulture, $"C|{sw:0.##}|{c.R},{c.G},{c.B}");

    private static void ParseTypewriterMeta(string meta, out float fontSize, out bool drawBox, out Color? camouflageBgColor)
    {
        fontSize = 11.5f;
        drawBox = true;
        camouflageBgColor = null;
        string[] p = meta.Split('|');
        if (p.Length >= 3 && p[0] == "T")
        {
            if (float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float fs)) fontSize = fs;
            drawBox = p[2] != "0";
            if (p.Length >= 5 && !string.IsNullOrEmpty(p[3]))
            {
                string[] rgb = p[3].Split(',');
                if (rgb.Length == 3 && byte.TryParse(rgb[0], out byte r) && byte.TryParse(rgb[1], out byte g) && byte.TryParse(rgb[2], out byte b))
                    camouflageBgColor = Color.FromRgb(r, g, b);
            }
        }
    }

    private static void ParseLineMeta(string meta, PdfRect fallbackRect, out Point sPt, out Point ePt, out float strokeW, out bool isArrow)
    {
        sPt = new Point(fallbackRect.Left + 8, fallbackRect.Bottom + 8);
        ePt = new Point(fallbackRect.Right - 8, fallbackRect.Top - 8);
        strokeW = 2.2f;
        isArrow = true;
        string[] p = meta.Split('|');
        if (p.Length >= 7 && p[0] == "L" &&
            double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x1) &&
            double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y1) &&
            double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double x2) &&
            double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double y2))
        {
            sPt = new Point(x1, y1);
            ePt = new Point(x2, y2);
            if (float.TryParse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture, out float sw)) strokeW = sw;
            isArrow = p[6] != "0";
        }
    }

    private static void ParseStampMeta(string meta, string fallbackContents, out string label, out bool includeDate)
    {
        label = string.IsNullOrWhiteSpace(fallbackContents) ? "APPROVED" : fallbackContents;
        includeDate = false;
        string[] p = meta.Split('|');
        if (p.Length >= 4 && p[0] == "S")
        {
            label = string.Join("|", p[1..^2]);
            includeDate = p[^2] != "0";
        }
        else if (p.Length == 3 && p[0] == "S")
        {
            label = p[1];
            includeDate = p[2] != "0";
        }
    }

    private static List<string> WrapTextForPdfWidth(string text, double maxWidthPt, float fontSize)
    {
        int maxChars = Math.Max(8, (int)Math.Floor(maxWidthPt / Math.Max(3.5, fontSize * 0.54)));
        var lines = new List<string>();
        foreach (string rawPara in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawPara.Length <= maxChars)
            {
                lines.Add(rawPara);
                continue;
            }
            var cur = new StringBuilder();
            foreach (string word in rawPara.Split(' '))
            {
                if (word.Length > maxChars)
                {
                    if (cur.Length > 0) { lines.Add(cur.ToString()); cur.Clear(); }
                    for (int pos = 0; pos < word.Length; pos += maxChars)
                        lines.Add(word.Substring(pos, Math.Min(maxChars, word.Length - pos)));
                    continue;
                }
                if (cur.Length > 0 && cur.Length + 1 + word.Length > maxChars)
                {
                    lines.Add(cur.ToString());
                    cur.Clear();
                }
                if (cur.Length > 0) cur.Append(' ');
                cur.Append(word);
            }
            if (cur.Length > 0) lines.Add(cur.ToString());
        }
        return lines.Count > 0 ? lines : [text];
    }

    private static string ReadKoraKagazMeta(IntPtr annot)
    {
        string meta = ReadAnnotString(annot, "KoraKagazMeta");
        return string.IsNullOrEmpty(meta) ? ReadAnnotString(annot, "LumenMeta") : meta;
    }

    private static string ReadAnnotString(IntPtr annot, string key)
    {
        uint len = PdfiumNative.FPDFAnnot_GetStringValue(annot, key, null, 0);
        if (len <= 2) return string.Empty;
        var buf = new byte[len];
        uint written = PdfiumNative.FPDFAnnot_GetStringValue(annot, key, buf, len);
        if (written <= 2) return string.Empty;
        return Encoding.Unicode.GetString(buf, 0, (int)written - 2);
    }

    public static void SaveAtomic(string filePath, byte[] bytes, bool createBackup = false, string? password = null, int? expectedPageCount = null)
    {
        if (bytes is null || bytes.Length == 0)
            throw new ArgumentException("Refusing to overwrite a file with empty content.", nameof(bytes));
        if (SafeFile.LooksLikePdf(filePath, bytes))
        {
            // A damaged file can open and still leave a tool with a result that no other program would accept. It is put right here, for every tool
            if (QpdfNativeOptimizer.TryValidateStructure(bytes, password, out _, out string? error, out bool locked) && !locked && error is not null
                && QpdfNativeOptimizer.TryRepair(bytes, password, out int pages) is { } sound && pages > 0 && (expectedPageCount ?? pages) == pages)
            {
                AppLogger.Info("File", "The result of a damaged file was put right before saving", error);
                bytes = sound;
            }
            SafeFile.WritePdfBytes(filePath, bytes, createBackup: createBackup, password: password, expectedPageCount: expectedPageCount);
        }
        else
            SafeFile.WriteBytes(filePath, bytes, createBackup: createBackup, allowEmpty: false);
        AppLogger.Action("File", $"Saved '{filePath}' ({bytes.Length / 1024} KB)");
    }
}
