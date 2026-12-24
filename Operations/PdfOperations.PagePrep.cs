using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public static partial class PdfOperations
{

    // -----------------------------------------------------------------------
    // Page Prep (Headers, Footers, Bates, Watermarks, Crop,
    // Flatten Annotations, Metadata Inspection & Sanitizer — 100% Vector)
    // -----------------------------------------------------------------------

    public static string FormatHeaderFooterTemplate(
        string template,
        int pageNum,
        int totalPages,
        string batesText,
        string fileName,
        string dateText)
    {
        if (string.IsNullOrWhiteSpace(template)) return string.Empty;
        return template
            .Replace("{page}", pageNum.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{total}", totalPages.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{bates}", batesText, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", dateText, StringComparison.OrdinalIgnoreCase)
            .Replace("{file}", fileName, StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    public static byte[] AddHeadersFootersOrBates(byte[] pdfBytes, string? password, HeaderFooterOptions opts)
    {
        var sw = Stopwatch.StartNew();
        Color col = opts.TextColor ?? Color.FromRgb(45, 48, 54);
        float fontSize = Math.Clamp(opts.FontSizePt, 6f, 20f);
        double margin = Math.Clamp(opts.MarginPt, 10.0, 96.0);
        int batesDigits = Math.Clamp(opts.BatesDigits, 2, 10);
        string dateStr = WindowsDateTime.FormatDate(DateTime.Now);

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (src.PageCount == 0) return pdfBytes;

            var targetPages = (opts.PageIndices.Count == 0
                ? Enumerable.Range(0, src.PageCount)
                : opts.PageIndices.Where(p => p >= 0 && p < src.PageCount).Distinct().OrderBy(p => p)).ToList();
            if (targetPages.Count == 0) return pdfBytes;

            IntPtr font = LoadBestFontLocked(src.Doc, $"{opts.HeaderLeft}{opts.HeaderCenter}{opts.HeaderRight}{opts.FooterLeft}{opts.FooterCenter}{opts.FooterRight}{opts.BatesPrefix}{opts.BatesSuffix}{opts.SourceFileName}{dateStr}", "Helvetica", bold: false);
            if (font == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to load standard Helvetica font.");

            int seq = 0;
            try
            {
                foreach (int pIdx in targetPages)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pIdx);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        GetVisiblePageBoxLocked(page, out double bL, out double bB, out double bR, out double bT);
                        int pageRot = ((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4;
                        double visW = Math.Max(72.0, (pageRot % 2 == 1) ? (bT - bB) : (bR - bL));
                        double visH = Math.Max(72.0, (pageRot % 2 == 1) ? (bR - bL) : (bT - bB));
                        int pageNum = opts.StartPageNumber + seq;
                        string bates = $"{opts.BatesPrefix}{(opts.BatesStart + seq).ToString(CultureInfo.InvariantCulture).PadLeft(batesDigits, '0')}{opts.BatesSuffix}";

                        void PlaceSlot(string raw, bool isHeader, int align)
                        {
                            string resolved = FormatHeaderFooterTemplate(raw, pageNum, src.PageCount, bates, opts.SourceFileName, dateStr);
                            if (string.IsNullOrEmpty(resolved)) return;

                            IntPtr tObj = PdfiumNative.FPDFPageObj_CreateTextObj(src.Doc, font, fontSize);
                            if (tObj == IntPtr.Zero) return;
                            PdfiumNative.FPDFText_SetText(tObj, resolved);
                            PdfiumNative.FPDFPageObj_SetFillColor(tObj, col.R, col.G, col.B, 255);
                            PdfiumNative.FPDFPageObj_GetBounds(tObj, out float tl, out float tb, out float tr, out float tt);
                            double tw = Math.Max(4.0, tr - tl);
                            double th = Math.Max(fontSize, tt - tb);

                            double vx = align switch
                            {
                                1 => (visW - tw) * 0.5,
                                2 => visW - margin - tw,
                                _ => margin
                            };
                            double vy = isHeader ? (visH - margin - th) : margin;
                            PdfiumNative.FPDFPageObj_Transform(tObj, 1, 0, 0, 1, -tl, -tb);
                            switch (pageRot)
                            {
                                case 1:
                                    PdfiumNative.FPDFPageObj_Transform(tObj, 0, 1, -1, 0, bR - vy, bB + vx);
                                    break;
                                case 2:
                                    PdfiumNative.FPDFPageObj_Transform(tObj, -1, 0, 0, -1, bR - vx, bT - vy);
                                    break;
                                case 3:
                                    PdfiumNative.FPDFPageObj_Transform(tObj, 0, -1, 1, 0, bL + vy, bT - vx);
                                    break;
                                default:
                                    PdfiumNative.FPDFPageObj_Transform(tObj, 1, 0, 0, 1, bL + vx, bB + vy);
                                    break;
                            }
                            PdfiumNative.FPDFPage_InsertObject(page, tObj);
                        }

                        PlaceSlot(opts.HeaderLeft, isHeader: true, align: 0);
                        PlaceSlot(opts.HeaderCenter, isHeader: true, align: 1);
                        PlaceSlot(opts.HeaderRight, isHeader: true, align: 2);
                        PlaceSlot(opts.FooterLeft, isHeader: false, align: 0);
                        PlaceSlot(opts.FooterCenter, isHeader: false, align: 1);
                        PlaceSlot(opts.FooterRight, isHeader: false, align: 2);

                        PdfiumNative.FPDFPage_GenerateContent(page);
                        seq++;
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }
            finally
            {
                PdfiumNative.FPDFFont_Close(font);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("PagePrep", $"Added headers/footers/Bates on {seq} page(s) (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddWatermark(byte[] pdfBytes, string? password, WatermarkOptions opts)
    {
        string text = (opts.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
            throw new ArgumentException("Watermark text cannot be empty.");

        var sw = Stopwatch.StartNew();
        Color col = opts.TextColor ?? Color.FromRgb(180, 40, 40);
        float fontSize = Math.Clamp(opts.FontSizePt, 14f, 144f);
        uint alpha = (uint)Math.Clamp(Math.Round(Math.Clamp(opts.Opacity, 0.06, 0.95) * 255.0), 15, 245);
        double rad = opts.AngleDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (src.PageCount == 0) return pdfBytes;

            var targetPages = (opts.PageIndices.Count == 0
                ? Enumerable.Range(0, src.PageCount)
                : opts.PageIndices.Where(p => p >= 0 && p < src.PageCount).Distinct().OrderBy(p => p)).ToList();
            if (targetPages.Count == 0) return pdfBytes;

            IntPtr font = LoadBestFontLocked(src.Doc, opts.Text, "Helvetica-Bold", bold: true);
            if (font == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to load standard Helvetica-Bold font.");

            try
            {
                foreach (int pIdx in targetPages)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pIdx);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        GetVisiblePageBoxLocked(page, out double bL, out double bB, out double bR, out double bT);
                        double cx = (bL + bR) * 0.5;
                        double cy = (bB + bT) * 0.5;
                        double diagMax = Math.Min(bR - bL, bT - bB) * 0.92;

                        IntPtr tObj = PdfiumNative.FPDFPageObj_CreateTextObj(src.Doc, font, fontSize);
                        if (tObj == IntPtr.Zero) continue;
                        PdfiumNative.FPDFText_SetText(tObj, text);
                        PdfiumNative.FPDFPageObj_SetFillColor(tObj, col.R, col.G, col.B, alpha);
                        PdfiumNative.FPDFPageObj_GetBounds(tObj, out float tl, out float tb, out float tr, out float tt);

                        double tw = Math.Max(8.0, tr - tl);
                        double fitScale = tw > diagMax ? (diagMax / tw) : 1.0;

                        int pageRot = ((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4;
                        double effRad = (opts.AngleDegrees + pageRot * 90.0) * Math.PI / 180.0;
                        double effCos = pageRot == 0 ? cos : Math.Cos(effRad);
                        double effSin = pageRot == 0 ? sin : Math.Sin(effRad);
                        double midX = (tl + tr) * 0.5;
                        double midY = (tb + tt) * 0.5;
                        double a = effCos * fitScale;
                        double b = effSin * fitScale;
                        double c = -effSin * fitScale;
                        double d = effCos * fitScale;
                        double e = cx - (a * midX + c * midY);
                        double f = cy - (b * midX + d * midY);

                        PdfiumNative.FPDFPageObj_Transform(tObj, a, b, c, d, e, f);
                        PdfiumNative.FPDFPage_InsertObject(page, tObj);
                        PdfiumNative.FPDFPage_GenerateContent(page);
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }
            finally
            {
                PdfiumNative.FPDFFont_Close(font);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("PagePrep", $"Applied watermark '{text}' to {targetPages.Count} page(s) (native vector, alpha={alpha}) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] CropPages(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<int> pageIndices,
        double trimLeftPt,
        double trimTopPt,
        double trimRightPt,
        double trimBottomPt,
        bool resetToMediaBox = false)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (src.PageCount == 0) return pdfBytes;

            var targets = (pageIndices.Count == 0
                ? Enumerable.Range(0, src.PageCount)
                : pageIndices.Where(p => p >= 0 && p < src.PageCount).Distinct().OrderBy(p => p)).ToList();
            if (targets.Count == 0) return pdfBytes;

            foreach (int pIdx in targets)
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pIdx);
                if (page == IntPtr.Zero) continue;
                try
                {
                    if (!PdfiumNative.FPDFPage_GetMediaBox(page, out float ml, out float mb, out float mr, out float mt))
                    {
                        ml = 0; mb = 0;
                        mr = (float)PdfiumNative.FPDF_GetPageWidth(page);
                        mt = (float)PdfiumNative.FPDF_GetPageHeight(page);
                    }

                    if (resetToMediaBox)
                    {
                        PdfiumNative.FPDFPage_SetCropBox(page, ml, mb, mr, mt);
                    }
                    else
                    {
                        GetVisiblePageBoxLocked(page, out double curL, out double curB, out double curR, out double curT);
                        double nl = curL + Math.Max(0, trimLeftPt);
                        double nr = curR - Math.Max(0, trimRightPt);
                        double nb = curB + Math.Max(0, trimBottomPt);
                        double nt = curT - Math.Max(0, trimTopPt);

                        if (nr - nl < 72.0 || nt - nb < 72.0)
                            throw new ArgumentOutOfRangeException(nameof(trimLeftPt), $"Crop margins on page {pIdx + 1} leave less than 1 inch (72 pt) of content.");

                        PdfiumNative.FPDFPage_SetCropBox(page, (float)nl, (float)nb, (float)nr, (float)nt);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("PagePrep", $"{(resetToMediaBox ? "Reset crop" : "Cropped")} {targets.Count} page(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] FlattenAnnotations(byte[] pdfBytes, string? password, IReadOnlyList<int>? pageIndices = null)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (src.PageCount == 0) return pdfBytes;

            var targets = (pageIndices is null || pageIndices.Count == 0
                ? Enumerable.Range(0, src.PageCount)
                : pageIndices.Where(p => p >= 0 && p < src.PageCount).Distinct().OrderBy(p => p)).ToList();

            // Initialize FormFillEnvironment when forms exist so PDFium synthesizes /NeedAppearances widget streams before flattening.
            IntPtr hForm = IntPtr.Zero;
            GCHandle ffiPin = default;
            int flattenedPages = 0;
            try
            {
                if (PdfiumNative.FPDF_GetFormType(src.Doc) > 0)
                {
                    var ffi = new PdfiumNative.FPDF_FORMFILLINFO { version = 1 };
                    ffiPin = GCHandle.Alloc(ffi, GCHandleType.Pinned);
                    hForm = PdfiumNative.FPDFDOC_InitFormFillEnvironment(src.Doc, ffiPin.AddrOfPinnedObject());
                }
                foreach (int pIdx in targets)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pIdx);
                    if (page == IntPtr.Zero) continue;
                    if (hForm != IntPtr.Zero)
                        PdfiumNative.FORM_OnAfterLoadPage(page, hForm);
                    try
                    {
                        int rc = PdfiumNative.FPDFPage_Flatten(page, PdfiumNative.FLAT_NORMALDISPLAY);
                        if (rc == PdfiumNative.FLATTEN_SUCCESS) flattenedPages++;
                    }
                    finally
                    {
                        if (hForm != IntPtr.Zero)
                            PdfiumNative.FORM_OnBeforeClosePage(page, hForm);
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
            }
            finally
            {
                if (hForm != IntPtr.Zero)
                    PdfiumNative.FPDFDOC_ExitFormFillEnvironment(hForm);
                if (ffiPin.IsAllocated)
                    ffiPin.Free();
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("PagePrep", $"Flattened annotations on {flattenedPages}/{targets.Count} page(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static PdfMetadataInfo ReadMetadata(byte[] pdfBytes, string? password)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            return new PdfMetadataInfo(
                PdfEngine.ReadMetaTagLocked(src.Doc, "Title"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "Author"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "Subject"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "Keywords"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "Creator"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "Producer"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "CreationDate"),
                PdfEngine.ReadMetaTagLocked(src.Doc, "ModDate"));
        }
    }

    public static byte[] SanitizeDocument(
        byte[] pdfBytes,
        string? password,
        bool stripMetadata = true,
        bool removeBookmarks = false,
        bool flattenAnnotations = false)
    {
        var sw = Stopwatch.StartNew();
        byte[] working = flattenAnnotations ? FlattenAnnotations(pdfBytes, password) : pdfBytes;
        // FlattenAnnotations saves via PDFium FPDF_SaveAsCopy, which preserves encryption on password-protected PDFs.
        string? workPwd = password;

        if (!stripMetadata && !removeBookmarks)
            return working;

        if (!removeBookmarks)
        {
            PdfDocument? modDoc = TryOpenSharpModify(working, workPwd);
            if (modDoc is not null)
            {
                using (modDoc)
                {
                    if (stripMetadata)
                    {
                        modDoc.Info.Elements.Clear();
                        modDoc.Info.Title = string.Empty;
                        modDoc.Info.Author = string.Empty;
                        modDoc.Info.Subject = string.Empty;
                        modDoc.Info.Keywords = string.Empty;
                        modDoc.Info.Creator = string.Empty;
                        modDoc.Internals.Catalog.Elements.Remove("/Metadata");
                        for (int pi = 0; pi < modDoc.PageCount; pi++)
                            modDoc.Pages[pi].Elements.Remove("/Thumb");
                    }
                    byte[] modOut = SaveSharpToBytes(modDoc);
                    AppLogger.Action("PagePrep", $"Sanitized PDF in-place (meta={stripMetadata}, bookmarksKept=True, flatten={flattenAnnotations}) in {sw.ElapsedMilliseconds}ms");
                    return modOut;
                }
            }
        }

        List<EditableBookmark>? preservedBms = null;
        if (!removeBookmarks)
        {
            try
            {
                using var bmEng = PdfEngine.OpenBytes(working, "san.pdf", "san.pdf", workPwd);
                var existingBms = bmEng.GetBookmarks();
                if (existingBms.Count > 0)
                    preservedBms = existingBms.Select(b => new EditableBookmark(b.Title, Math.Max(0, b.PageIndex))).ToList();
            }
            catch (Exception ex) { AppLogger.Warn("PagePrep", "Bookmark preservation read skipped", ex.Message); }
        }

        byte[] cleaned;
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(working, workPwd);
            int[] all = Enumerable.Range(0, src.PageCount).ToArray();
            cleaned = ImportPagesToCleanPdfLocked(src.Doc, all);
        }
        if (preservedBms is { Count: > 0 })
        {
            try { cleaned = SaveBookmarks(cleaned, null, preservedBms); }
            catch (Exception ex) { AppLogger.Warn("PagePrep", "Bookmark restore after sanitize skipped", ex.Message); }
        }
        AppLogger.Action("PagePrep", $"Sanitized PDF (meta={stripMetadata}, bookmarks={removeBookmarks}, flatten={flattenAnnotations}) in {sw.ElapsedMilliseconds}ms");
        return cleaned;
    }

    private static void GetVisiblePageBoxLocked(IntPtr page, out double left, out double bottom, out double right, out double top)
    {
        if (PdfiumNative.FPDFPage_GetCropBox(page, out float cl, out float cb, out float cr, out float ct) && cr > cl + 1f && ct > cb + 1f)
        {
            left = cl; bottom = cb; right = cr; top = ct;
            return;
        }
        if (PdfiumNative.FPDFPage_GetMediaBox(page, out float ml, out float mb, out float mr, out float mt) && mr > ml + 1f && mt > mb + 1f)
        {
            left = ml; bottom = mb; right = mr; top = mt;
            return;
        }
        left = 0; bottom = 0;
        right = PdfiumNative.FPDF_GetPageWidth(page);
        top = PdfiumNative.FPDF_GetPageHeight(page);
    }

    private static PdfDocument CreateCompactSharpDocument()
    {
        var doc = new PdfDocument();
        doc.Options.CompressContentStreams = true;
        doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        doc.Options.Layout = PdfWriterLayout.Compact;
        return doc;
    }

    private static PdfDocument? TryOpenSharpModify(byte[] pdfBytes, string? password)
    {
        try
        {
            var ms = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
            return string.IsNullOrEmpty(password)
                ? PdfReader.Open(ms, PdfDocumentOpenMode.Modify)
                : PdfReader.Open(ms, password, PdfDocumentOpenMode.Modify);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("PdfOps", "PDFsharp Modify open fallback", ex.Message);
            return null;
        }
    }

    private static PdfDocument? TryOpenSharpImport(byte[] pdfBytes, string? password)
    {
        try
        {
            var ms = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
            return string.IsNullOrEmpty(password)
                ? PdfReader.Open(ms, PdfDocumentOpenMode.Import)
                : PdfReader.Open(ms, password, PdfDocumentOpenMode.Import);
        }
        catch
        {
            if (password is null)
            {
                try
                {
                    var ms2 = new MemoryStream(pdfBytes, 0, pdfBytes.Length, writable: false, publiclyVisible: true);
                    return PdfReader.Open(ms2, string.Empty, PdfDocumentOpenMode.Import);
                }
                catch (Exception ex) { AppLogger.Warn("PdfOps", "PDFsharp empty-password fallback failed", ex.Message); }
            }
            return null;
        }
    }



    // -----------------------------------------------------------------------
    // Bookmark Editor (Vector-Preserving)
    // -----------------------------------------------------------------------
    internal static PdfDocument OpenSharpWithFallback(byte[] pdfBytes, string? password, PdfDocumentOpenMode mode)
    {
        byte[] working = string.IsNullOrEmpty(password) ? pdfBytes : Unlock(pdfBytes, password);
        PdfDocument? doc = mode == PdfDocumentOpenMode.Modify
            ? TryOpenSharpModify(working, null)
            : TryOpenSharpImport(working, null);
        if (doc is null && string.IsNullOrEmpty(password))
        {
            working = Unlock(pdfBytes, null);
            doc = mode == PdfDocumentOpenMode.Modify
                ? TryOpenSharpModify(working, null)
                : TryOpenSharpImport(working, null);
        }
        return doc ?? throw new InvalidOperationException("Could not open PDF for structural editing.");
    }

    private static void CopyBookmarkTree(PdfOutlineCollection target, IReadOnlyList<BookmarkItem> items, PdfDocument outDoc)
    {
        foreach (BookmarkItem bm in items)
        {
            if (string.IsNullOrWhiteSpace(bm.Title)) continue;
            int idx = Math.Clamp(bm.PageIndex, 0, Math.Max(0, outDoc.PageCount - 1));
            PdfOutline added = target.Add(bm.Title.Trim(), outDoc.Pages[idx], true);
            if (bm.Children.Count > 0)
                CopyBookmarkTree(added.Outlines, bm.Children, outDoc);
        }
    }

    public static byte[] SaveBookmarks(byte[] pdfBytes, string? password, IReadOnlyList<EditableBookmark> bookmarks)
    {
        var sw = Stopwatch.StartNew();
        // Prefer Modify in-place so /AcroForm, /Metadata (XMP), PDF/A /OutputIntents, and /ViewerPreferences stay 100% intact.
        try
        {
            using var modDoc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
            modDoc.Outlines.Clear();
            int added = 0;
            foreach (EditableBookmark bm in bookmarks)
            {
                if (string.IsNullOrWhiteSpace(bm.Title)) continue;
                int idx = Math.Clamp(bm.PageIndex, 0, Math.Max(0, modDoc.PageCount - 1));
                modDoc.Outlines.Add(bm.Title.Trim(), modDoc.Pages[idx], true);
                added++;
            }
            if (added == 0)
                modDoc.Internals.Catalog.Elements.Remove("/Outlines");

            byte[] modOut = SaveSharpToBytes(modDoc);
            AppLogger.Action("Bookmarks", $"Saved {added} bookmark(s) (in-place structure-preserving) in {sw.ElapsedMilliseconds}ms");
            return modOut;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Bookmarks", "In-place Modify bookmark save skipped (falling back to Import rebuild)", ex.Message);
        }

        using var inDoc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Import);
        using var outDoc = CreateCompactSharpDocument();
        outDoc.Info.Title = inDoc.Info.Title;
        outDoc.Info.Author = inDoc.Info.Author;
        outDoc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

        for (int p = 0; p < inDoc.PageCount; p++)
            outDoc.AddPage(inDoc.Pages[p]);

        foreach (EditableBookmark bm in bookmarks)
        {
            if (string.IsNullOrWhiteSpace(bm.Title)) continue;
            int idx = Math.Clamp(bm.PageIndex, 0, Math.Max(0, outDoc.PageCount - 1));
            outDoc.Outlines.Add(bm.Title.Trim(), outDoc.Pages[idx], true);
        }

        byte[] output = SaveSharpToBytes(outDoc);
        AppLogger.Action("Bookmarks", $"Saved {bookmarks.Count} bookmark(s) in {sw.ElapsedMilliseconds}ms");
        return output;
    }

    // -----------------------------------------------------------------------
    // Normalize Pages to Uniform A4 & Auto-Deskew Scans
    // -----------------------------------------------------------------------
    public static byte[] NormalizeAndDeskewPdf(
        byte[] pdfBytes,
        string? password,
        bool normalizeToA4,
        bool autoDeskewScans,
        IReadOnlyList<int>? targetPageIndices = null,
        bool enhanceScanContrast = false,
        CancellationToken ct = default)
    {
        if (!normalizeToA4 && !autoDeskewScans && !enhanceScanContrast) return pdfBytes;
        var sw = Stopwatch.StartNew();

        using var eng = PdfEngine.OpenBytes(pdfBytes, "norm.pdf", "norm.pdf", password);
        HashSet<int> targets = targetPageIndices is { Count: > 0 }
            ? targetPageIndices.Where(i => i >= 0 && i < eng.PageCount).ToHashSet()
            : Enumerable.Range(0, eng.PageCount).ToHashSet();

        List<BookmarkItem> origBookmarks = eng.GetBookmarks();

        byte[] cleanFormBytes = string.IsNullOrEmpty(password) ? pdfBytes : Unlock(pdfBytes, password);
        MemoryStream formMs = new(cleanFormBytes, writable: false);
        XPdfForm xpForm;
        try
        {
            xpForm = XPdfForm.FromStream(formMs);
        }
        catch
        {
            formMs.Dispose();
            cleanFormBytes = Unlock(pdfBytes, password);
            formMs = new MemoryStream(cleanFormBytes, writable: false);
            xpForm = XPdfForm.FromStream(formMs);
        }
        using var _disposeFormMs = formMs;
        using var _disposeXpForm = xpForm;
        using var outDoc = CreateCompactSharpDocument();
        outDoc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

        int deskewedCount = 0;
        const double A4Short = 595.28;
        const double A4Long = 841.89;

        for (int p = 0; p < eng.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            PdfPageSize sz = eng.PageSizes[p];
            bool isLandscape = sz.WidthPt > sz.HeightPt;
            double destW = normalizeToA4 && targets.Contains(p) ? (isLandscape ? A4Long : A4Short) : sz.WidthPt;
            double destH = normalizeToA4 && targets.Contains(p) ? (isLandscape ? A4Short : A4Long) : sz.HeightPt;

            PdfPage dstPage = outDoc.AddPage();
            dstPage.Width = XUnit.FromPoint(destW);
            dstPage.Height = XUnit.FromPoint(destH);

            bool isLikelyScan = targets.Contains(p) && eng.GetPageText(p).Trim().Length < 25;
            double detectedSkewDeg = 0.0;
            if (autoDeskewScans && isLikelyScan)
                detectedSkewDeg = DetectPageSkewDegrees(eng, p);

            bool applyScanRasterClean = Math.Abs(detectedSkewDeg) >= 0.5 || (enhanceScanContrast && isLikelyScan);
            using XGraphics gfx = XGraphics.FromPdfPage(dstPage);
            if (applyScanRasterClean)
            {
                if (Math.Abs(detectedSkewDeg) >= 0.5) deskewedCount++;
                (int rW, int rH) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, 200.0, minPx: 400, maxPx: 2600);
                BitmapSource bmp = eng.RenderPage(p, rW, rH, rotationSteps: 0, dpi: 200, forPrint: true, lcdText: false);
                if (enhanceScanContrast) bmp = EnhanceScannedBitmapContrast(bmp);
                byte[] jpegBytes = RotateBitmapToJpegBytes(bmp, -detectedSkewDeg, quality: 88);
                using var imgMs = new MemoryStream(jpegBytes, writable: false);
                using var xImg = XImage.FromStream(imgMs);
                double scale = Math.Min(destW / Math.Max(1.0, sz.WidthPt), destH / Math.Max(1.0, sz.HeightPt));
                double drawW = sz.WidthPt * scale;
                double drawH = sz.HeightPt * scale;
                gfx.DrawImage(xImg, (destW - drawW) * 0.5, (destH - drawH) * 0.5, drawW, drawH);
            }
            else
            {
                xpForm.PageNumber = p + 1;
                double scale = Math.Min(destW / Math.Max(1.0, sz.WidthPt), destH / Math.Max(1.0, sz.HeightPt));
                double drawW = sz.WidthPt * scale;
                double drawH = sz.HeightPt * scale;
                gfx.DrawImage(xpForm, (destW - drawW) * 0.5, (destH - drawH) * 0.5, drawW, drawH);
            }
        }

        CopyBookmarkTree(outDoc.Outlines, origBookmarks, outDoc);

        byte[] result = SaveSharpToBytes(outDoc);
        AppLogger.Action("PagePrep", $"NormalizeA4={normalizeToA4}, Deskewed={deskewedCount}/{eng.PageCount} page(s) in {sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>Estimates scan tilt angle (-6°..+6° in 0.5° steps) via horizontal ink-row projection variance.</summary>
    internal static double DetectPageSkewDegrees(PdfEngine eng, int pageIndex)
    {
        PdfPageSize sz = eng.PageSizes[pageIndex];
        (int w, int h) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, 72.0, minPx: 200, maxPx: 640);
        BitmapSource bmp = eng.RenderPage(pageIndex, w, h, rotationSteps: 0, dpi: 72, forPrint: true, lcdText: false);

        int stride = w * 4;
        byte[] px = new byte[stride * h];
        bmp.CopyPixels(px, stride, 0);

        var inkPts = new List<(float Dx, float Dy)>(4096);
        float cx = w * 0.5f, cy = h * 0.5f;
        for (int y = 8; y < h - 8; y += 2)
        {
            int row = y * stride;
            for (int x = 8; x < w - 8; x += 2)
            {
                int o = row + x * 4;
                int lum = (px[o] * 11 + px[o + 1] * 59 + px[o + 2] * 30) / 100;
                if (lum < 185) inkPts.Add((x - cx, y - cy));
            }
        }
        if (inkPts.Count < 80) return 0.0;

        int bins = h + 80;
        int[] hist = new int[bins];
        double ScoreAngle(double deg)
        {
            Array.Clear(hist);
            double rad = deg * (Math.PI / 180.0);
            float sinA = (float)Math.Sin(rad);
            float cosA = (float)Math.Cos(rad);
            int halfBins = bins / 2;
            foreach (var (dx, dy) in inkPts)
            {
                int ry = (int)Math.Round(-dx * sinA + dy * cosA) + halfBins;
                if ((uint)ry < (uint)bins) hist[ry]++;
            }
            double sumSq = 0.0;
            for (int i = 0; i < bins; i++) sumSq += (double)hist[i] * hist[i];
            return sumSq;
        }

        double zeroScore = ScoreAngle(0.0);
        double bestAngle = 0.0;
        double bestScore = zeroScore;
        for (double a = -6.0; a <= 6.001; a += 0.5)
        {
            if (Math.Abs(a) < 0.2) continue;
            double sc = ScoreAngle(a);
            if (sc > bestScore)
            {
                bestScore = sc;
                bestAngle = a;
            }
        }
        return bestScore >= zeroScore * 1.06 ? bestAngle : 0.0;
    }

    private static byte[] RotateBitmapToJpegBytes(BitmapSource src, double angleDeg, int quality)
    {
        int w = src.PixelWidth, h = src.PixelHeight;
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            dc.PushTransform(new RotateTransform(angleDeg, w * 0.5, h * 0.5));
            dc.DrawImage(src, new Rect(0, 0, w, h));
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        using var ms = new MemoryStream();
        var enc = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 60, 95) };
        enc.Frames.Add(BitmapFrame.Create(rtb));
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>Whitens dull gray paper backgrounds (lum > 205 -> 255) and boosts dark ink crispness on mobile-camera scans.</summary>
    internal static BitmapSource EnhanceScannedBitmapContrast(BitmapSource src)
    {
        var bgra = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        for (int i = 0; i < px.Length; i += 4)
        {
            byte b = px[i], g = px[i + 1], r = px[i + 2];
            int lum = (b * 11 + g * 59 + r * 30) / 100;
            if (lum >= 205)
            {
                px[i] = 255; px[i + 1] = 255; px[i + 2] = 255;
            }
            else if (lum < 145)
            {
                // Deepen ink strokes gently while preserving color hue
                px[i] = (byte)Math.Clamp((int)(b * 0.80), 0, 255);
                px[i + 1] = (byte)Math.Clamp((int)(g * 0.80), 0, 255);
                px[i + 2] = (byte)Math.Clamp((int)(r * 0.80), 0, 255);
            }
            else
            {
                // Linear stretch 145..205 -> 130..255 for clean crisp margins
                double t = (lum - 145.0) / 60.0;
                double gain = (130.0 + t * 125.0) / Math.Max(1.0, lum);
                px[i] = (byte)Math.Clamp((int)(b * gain), 0, 255);
                px[i + 1] = (byte)Math.Clamp((int)(g * gain), 0, 255);
                px[i + 2] = (byte)Math.Clamp((int)(r * gain), 0, 255);
            }
        }

        var clean = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        clean.Freeze();
        return clean;
    }

    // -----------------------------------------------------------------------
    // Clickable Hyperlink Editor (/Subtype /Link)
    // -----------------------------------------------------------------------
    public static List<PdfPageLinkInfo> ListPageLinks(byte[] pdfBytes, string? password, int pageIndex)
    {
        var list = new List<PdfPageLinkInfo>();
        using var doc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Import);
        if (pageIndex < 0 || pageIndex >= doc.PageCount) return list;

        PdfPage page = doc.Pages[pageIndex];
        PdfArray? annots = page.Elements.GetArray("/Annots");
        if (annots is null) return list;

        for (int i = 0; i < annots.Elements.Count; i++)
        {
            if (annots.Elements.GetObject(i) is not PdfDictionary dict) continue;
            if (!string.Equals(dict.Elements.GetName("/Subtype"), "/Link", StringComparison.Ordinal)) continue;

            PdfRect rect = new(0, 0, 0, 0);
            if (dict.Elements.GetArray("/Rect") is PdfArray rArr && rArr.Elements.Count >= 4)
            {
                double x1 = rArr.Elements.GetReal(0), y1 = rArr.Elements.GetReal(1);
                double x2 = rArr.Elements.GetReal(2), y2 = rArr.Elements.GetReal(3);
                rect = new PdfRect(Math.Min(x1, x2), Math.Max(y1, y2), Math.Max(x1, x2), Math.Min(y1, y2));
            }

            string? uri = null;
            int targetPg = -1;
            PdfArray? destArr = dict.Elements.GetArray("/Dest");
            if (dict.Elements.GetDictionary("/A") is PdfDictionary act)
            {
                string actType = act.Elements.GetName("/S");
                if (string.Equals(actType, "/URI", StringComparison.Ordinal))
                    uri = act.Elements.GetString("/URI");
                else if (string.Equals(actType, "/GoTo", StringComparison.Ordinal))
                    destArr ??= act.Elements.GetArray("/D");
            }
            if (uri is null && destArr is not null && destArr.Elements.Count > 0)
            {
                PdfItem first = destArr.Elements[0];
                if (first is PdfSharp.Pdf.Advanced.PdfReference pref)
                {
                    for (int p = 0; p < doc.PageCount; p++)
                    {
                        if (ReferenceEquals(doc.Pages[p], pref.Value) || (doc.Pages[p].Reference is { } pageRef && pref.ObjectID == pageRef.ObjectID)) { targetPg = p; break; }
                    }
                }
                else if (first is PdfInteger pi)
                {
                    targetPg = Math.Clamp(pi.Value, 0, Math.Max(0, doc.PageCount - 1));
                }
            }

            bool isUrl = !string.IsNullOrWhiteSpace(uri);
            string label = isUrl ? uri! : (targetPg >= 0 ? $"Go to Page {targetPg + 1}" : "Internal Link");
            list.Add(new PdfPageLinkInfo(i, pageIndex, rect, isUrl, label, uri, targetPg));
        }
        return list;
    }

    public static byte[] AddPageLink(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        PdfRect rect,
        string? externalUrl,
        int targetPageIndex = -1,
        bool showBlueBorder = true)
    {
        var sw = Stopwatch.StartNew();
        using var doc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
        if (pageIndex < 0 || pageIndex >= doc.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        PdfPage page = doc.Pages[pageIndex];
        PdfRect norm = NormalizeRect(rect, minSize: 16.0);
        var pdfRect = new PdfRectangle(new XRect(norm.Left, norm.Bottom, norm.Right - norm.Left, norm.Top - norm.Bottom));

        if (!string.IsNullOrWhiteSpace(externalUrl))
        {
            string url = externalUrl.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }
            var link = page.AddWebLink(pdfRect, url);
            link.Elements["/Border"] = new PdfArray(doc, new PdfInteger(0), new PdfInteger(0), new PdfInteger(showBlueBorder ? 1 : 0));
            if (showBlueBorder)
                link.Elements["/C"] = new PdfArray(doc, new PdfReal(0.14), new PdfReal(0.39), new PdfReal(0.92));
        }
        else if (targetPageIndex >= 0 && targetPageIndex < doc.PageCount)
        {
            var link = page.AddDocumentLink(pdfRect, targetPageIndex + 1);
            link.Elements["/Border"] = new PdfArray(doc, new PdfInteger(0), new PdfInteger(0), new PdfInteger(showBlueBorder ? 1 : 0));
            if (showBlueBorder)
                link.Elements["/C"] = new PdfArray(doc, new PdfReal(0.14), new PdfReal(0.39), new PdfReal(0.92));
        }
        else
        {
            throw new ArgumentException("Provide either a valid URL or a valid target page number.");
        }

        byte[] output = SaveSharpToBytes(doc);
        AppLogger.Action("Links", $"Added clickable link on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
        return output;
    }

    public static byte[] UpdatePageLink(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        int annotArrayIndex,
        string? externalUrl,
        int targetPageIndex = -1,
        bool showBlueBorder = true)
    {
        var sw = Stopwatch.StartNew();
        using var doc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
        if (pageIndex < 0 || pageIndex >= doc.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        PdfPage page = doc.Pages[pageIndex];
        PdfArray? annots = page.Elements.GetArray("/Annots");
        if (annots is null || annotArrayIndex < 0 || annotArrayIndex >= annots.Elements.Count)
            throw new ArgumentOutOfRangeException(nameof(annotArrayIndex));
        if (annots.Elements.GetObject(annotArrayIndex) is not PdfDictionary targetDict ||
            !string.Equals(targetDict.Elements.GetName("/Subtype"), "/Link", StringComparison.Ordinal))
            throw new InvalidOperationException("Selected annotation is not a clickable link.");

        PdfRect origRect = new(48, 56, 220, 30);
        if (targetDict.Elements.GetArray("/Rect") is PdfArray rArr && rArr.Elements.Count >= 4)
        {
            double x1 = rArr.Elements.GetReal(0), y1 = rArr.Elements.GetReal(1);
            double x2 = rArr.Elements.GetReal(2), y2 = rArr.Elements.GetReal(3);
            origRect = new PdfRect(Math.Min(x1, x2), Math.Max(y1, y2), Math.Max(x1, x2), Math.Min(y1, y2));
        }

        annots.Elements.RemoveAt(annotArrayIndex);
        PdfRect norm = NormalizeRect(origRect, minSize: 8.0);
        var pdfRect = new PdfRectangle(new XRect(norm.Left, norm.Bottom, norm.Right - norm.Left, norm.Top - norm.Bottom));

        if (!string.IsNullOrWhiteSpace(externalUrl))
        {
            string url = externalUrl.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url;
            var link = page.AddWebLink(pdfRect, url);
            link.Elements["/Border"] = new PdfArray(doc, new PdfInteger(0), new PdfInteger(0), new PdfInteger(showBlueBorder ? 1 : 0));
            if (showBlueBorder)
                link.Elements["/C"] = new PdfArray(doc, new PdfReal(0.14), new PdfReal(0.39), new PdfReal(0.92));
        }
        else if (targetPageIndex >= 0 && targetPageIndex < doc.PageCount)
        {
            var link = page.AddDocumentLink(pdfRect, targetPageIndex + 1);
            link.Elements["/Border"] = new PdfArray(doc, new PdfInteger(0), new PdfInteger(0), new PdfInteger(showBlueBorder ? 1 : 0));
            if (showBlueBorder)
                link.Elements["/C"] = new PdfArray(doc, new PdfReal(0.14), new PdfReal(0.39), new PdfReal(0.92));
        }
        else
        {
            throw new ArgumentException("Provide either a valid URL or a valid target page number.");
        }

        byte[] output = SaveSharpToBytes(doc);
        AppLogger.Action("Links", $"Updated clickable link #{annotArrayIndex} on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
        return output;
    }

    public static byte[] DeletePageLink(byte[] pdfBytes, string? password, int pageIndex, int annotArrayIndex)
    {
        using var doc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
        if (pageIndex < 0 || pageIndex >= doc.PageCount) return pdfBytes;

        PdfArray? annots = doc.Pages[pageIndex].Elements.GetArray("/Annots");
        if (annots is null || annotArrayIndex < 0 || annotArrayIndex >= annots.Elements.Count) return pdfBytes;
        if (annots.Elements.GetObject(annotArrayIndex) is not PdfDictionary targetDict ||
            !string.Equals(targetDict.Elements.GetName("/Subtype"), "/Link", StringComparison.Ordinal))
            return pdfBytes;

        annots.Elements.RemoveAt(annotArrayIndex);
        byte[] output = SaveSharpToBytes(doc);
        AppLogger.Action("Links", $"Removed link annotation #{annotArrayIndex} on page {pageIndex + 1}");
        return output;
    }

    private static byte[] SaveSharpToBytes(PdfDocument doc)
    {
        using var ms = new MemoryStream();
        doc.Save(ms, closeStream: false);
        return ms.ToArray();
    }
}
