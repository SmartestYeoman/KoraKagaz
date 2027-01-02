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
using PdfSharp.Pdf.Advanced;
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

    public static byte[] AddHeadersFootersOrBates(byte[] pdfBytes, string? password, HeaderFooterOptions opts, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        Color col = opts.TextColor ?? Color.FromRgb(45, 48, 54);
        float fontSize = Math.Clamp(opts.FontSizePt, 6f, 36f);
        double margin = Math.Clamp(opts.MarginPt, 8.0, 144.0);
        int batesDigits = Math.Clamp(opts.BatesDigits, 1, 10);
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
                    ct.ThrowIfCancellationRequested();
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
                            string resolved = FormatHeaderFooterTemplate(raw, pageNum, opts.TotalPages > 0 ? opts.TotalPages : src.PageCount, bates, opts.SourceFileName, dateStr);
                            if (string.IsNullOrEmpty(resolved)) return;

                            var tObj = new ShapedText.Placed(src.Doc, font, fontSize, resolved, bold: false, col, 255);
                            tObj.Bounds(out float tl, out float tb, out float tr, out float tt);
                            double tw = Math.Max(4.0, tr - tl);
                            double th = Math.Max(fontSize, tt - tb);

                            double vx = align switch
                            {
                                1 => (visW - tw) * 0.5,
                                2 => visW - margin - tw,
                                _ => margin
                            };
                            double vy = isHeader ? (visH - margin - th) : margin;
                            tObj.Transform(1, 0, 0, 1, -tl, -tb);
                            switch (pageRot)
                            {
                                case 1:
                                    tObj.Transform(0, 1, -1, 0, bR - vy, bB + vx);
                                    break;
                                case 2:
                                    tObj.Transform(-1, 0, 0, -1, bR - vx, bT - vy);
                                    break;
                                case 3:
                                    tObj.Transform(0, -1, 1, 0, bL + vy, bT - vx);
                                    break;
                                default:
                                    tObj.Transform(1, 0, 0, 1, bL + vx, bB + vy);
                                    break;
                            }
                            tObj.InsertInto(page);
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

            byte[] result = QpdfGraphicsStates.Keep(pdfBytes, SavePdfiumDocLocked(src.Doc), password);
            AppLogger.Action("PagePrep", $"Added headers/footers/Bates on {seq} page(s) (native vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] AddWatermark(byte[] pdfBytes, string? password, WatermarkOptions opts, CancellationToken ct = default)
    {
        string text = (opts.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
            throw new ArgumentException("Watermark text cannot be empty.");

        var sw = Stopwatch.StartNew();
        Color col = opts.TextColor ?? Color.FromRgb(180, 40, 40);
        float fontSize = Math.Clamp(opts.FontSizePt, 12f, 144f);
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
                using var once = new ShapedText.Shared();
                foreach (int pIdx in targetPages)
                {
                    ct.ThrowIfCancellationRequested();
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pIdx);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        GetVisiblePageBoxLocked(page, out double bL, out double bB, out double bR, out double bT);
                        double cx = (bL + bR) * 0.5;
                        double cy = (bB + bT) * 0.5;
                        double diagMax = Math.Min(bR - bL, bT - bB) * 0.92;

                        var tObj = new ShapedText.Placed(src.Doc, font, fontSize, text, bold: true, col, alpha, targetPages.Count > 1 ? once : null);
                        tObj.Bounds(out float tl, out float tb, out float tr, out float tt);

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

                        tObj.Transform(a, b, c, d, e, f);
                        tObj.InsertInto(page);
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

            byte[] result = QpdfGraphicsStates.Keep(pdfBytes, SavePdfiumDocLocked(src.Doc), password);
            AppLogger.Action("PagePrep", $"Applied a watermark to {targetPages.Count} page(s) (native vector, alpha={alpha}) in {sw.ElapsedMilliseconds}ms");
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
                        // The sides are meant as the page is seen; a page stored sideways has them elsewhere
                        (double cutL, double cutT, double cutR, double cutB) = (((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4) switch
                        {
                            1 => (trimTopPt, trimRightPt, trimBottomPt, trimLeftPt),
                            2 => (trimRightPt, trimBottomPt, trimLeftPt, trimTopPt),
                            3 => (trimBottomPt, trimLeftPt, trimTopPt, trimRightPt),
                            _ => (trimLeftPt, trimTopPt, trimRightPt, trimBottomPt),
                        };
                        double nl = curL + Math.Max(0, cutL);
                        double nr = curR - Math.Max(0, cutR);
                        double nb = curB + Math.Max(0, cutB);
                        double nt = curT - Math.Max(0, cutT);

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

    /// <summary>Turned pages with a note that readers show upright all the same.</summary>
    private static List<int> PagesWithUprightNotes(byte[] pdfBytes, string? password, IReadOnlyList<int>? pageIndices)
    {
        const int noRotate = 16;
        var found = new List<int>();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            for (int p = 0; p < src.PageCount; p++)
            {
                if (pageIndices is { Count: > 0 } && !pageIndices.Contains(p)) continue;
                IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, p);
                if (page == IntPtr.Zero) continue;
                try
                {
                    if (PdfiumNative.FPDFPage_GetRotation(page) == 0) continue;
                    for (int i = PdfiumNative.FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--)
                    {
                        IntPtr note = PdfiumNative.FPDFPage_GetAnnot(page, i);
                        if (note == IntPtr.Zero) continue;
                        bool upright = (PdfiumNative.FPDFAnnot_GetFlags(note) & noRotate) != 0;
                        PdfiumNative.FPDFPage_CloseAnnot(note);
                        if (upright) { found.Add(p); break; }
                    }
                }
                finally { PdfiumNative.FPDF_ClosePage(page); }
            }
        }
        return found;
    }

    /// <summary>Takes the visible stamps of digital signatures off the page and notes where they stood.</summary>
    private static void TakeSealsLocked(IntPtr page, int pageIndex, IntPtr form, List<(int Page, PdfRect Area)> seals)
    {
        for (int i = PdfiumNative.FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--)
        {
            IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == IntPtr.Zero) continue;
            bool seal = PdfiumNative.FPDFAnnot_GetFormFieldType(form, annot) == PdfiumNative.FPDF_FORMFIELD_SIGNATURE;
            bool placed = PdfiumNative.FPDFAnnot_GetRect(annot, out var r);
            PdfiumNative.FPDFPage_CloseAnnot(annot);
            if (!seal || !placed || Math.Abs(r.Right - r.Left) < 4 || Math.Abs(r.Top - r.Bottom) < 4) continue;
            if (PdfiumNative.FPDFPage_RemoveAnnot(page, i)) seals.Add((pageIndex, new PdfRect(Math.Min(r.Left, r.Right), Math.Max(r.Top, r.Bottom), Math.Max(r.Left, r.Right), Math.Min(r.Top, r.Bottom))));
        }
    }

    /// <param name="withoutSeals">When given, the stamps of digital signatures are left out and their places are put in here.</param>
    private const string NoBookmarks = "The bookmarks of this PDF could not be taken over. The result has none.";

    public static byte[] FlattenAnnotations(byte[] pdfBytes, string? password, IReadOnlyList<int>? pageIndices = null, CancellationToken ct = default, List<(int Page, PdfRect Area)>? withoutSeals = null)
    {
        var sw = Stopwatch.StartNew();
        if (PagesWithUprightNotes(pdfBytes, password, pageIndices) is { Count: > 0 } turned)
        {
            try { if (PdfComposer.StandNotesUp(PdfComposer.Prepare(pdfBytes, password), turned) is { } stood) (pdfBytes, password) = (stood, null); }
            catch (InvalidDataException ex) { AppLogger.Warn("PagePrep", "Note icons on turned pages are flattened as they lie", ex.Message); }
        }
        bool links = false;
        if (HasLinks(pdfBytes, password))
        {
            try { if (PdfComposer.Links(PdfComposer.Prepare(pdfBytes, password), setAside: true) is { } without) (pdfBytes, password, links) = (without, null, true); }
            catch (InvalidDataException ex)
            {
                AppLogger.Warn("PagePrep", "The links of the document cannot be kept", ex.Message);
                LeftOut.Say("The structure of this PDF is damaged or unusual. Its links can no longer be clicked in the result.");
            }
        }
        byte[] flat = FlattenPages(pdfBytes, password, pageIndices, withoutSeals, sw, ct);
        return links ? PdfComposer.Links(PdfComposer.Prepare(flat, null), setAside: false) ?? flat : flat;
    }

    /// <summary>The document with a drawing for each note on these pages that came without one: PDFium makes them when a page is shown.</summary>
    internal static byte[] WithDrawnNotes(byte[] pdfBytes, IReadOnlyList<int> pages)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, null);
            IntPtr dot = PdfiumNative.FPDFBitmap_Create(8, 8, 1);
            try
            {
                foreach (int p in pages)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, p);
                    if (page == IntPtr.Zero) continue;
                    PdfiumNative.FPDF_RenderPageBitmap(dot, page, 0, 0, 8, 8, 0, 1); // 1 = FPDF_ANNOT
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }
            finally { PdfiumNative.FPDFBitmap_Destroy(dot); }
            return SavePdfiumDocLocked(src.Doc);
        }
    }

    private static bool HasLinks(byte[] pdfBytes, string? password)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            for (int p = 0; p < src.PageCount; p++)
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, p);
                if (page == IntPtr.Zero) continue;
                int at = 0;
                bool has = PdfiumNative.FPDFLink_Enumerate(page, ref at, out _);
                PdfiumNative.FPDF_ClosePage(page);
                if (has) return true;
            }
        }
        return false;
    }

    private static byte[] FlattenPages(byte[] pdfBytes, string? password, IReadOnlyList<int>? pageIndices, List<(int Page, PdfRect Area)>? withoutSeals, Stopwatch sw, CancellationToken ct)
    {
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
                    ct.ThrowIfCancellationRequested();
                    IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pIdx);
                    if (page == IntPtr.Zero) continue;
                    if (hForm != IntPtr.Zero)
                        PdfiumNative.FORM_OnAfterLoadPage(page, hForm);
                    try
                    {
                        if (withoutSeals is not null && hForm != IntPtr.Zero) TakeSealsLocked(page, pIdx, hForm, withoutSeals);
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

    public static byte[] SanitizeDocument(
        byte[] pdfBytes,
        string? password,
        bool stripMetadata = true,
        bool removeBookmarks = false,
        bool flattenAnnotations = false,
        bool removeAttachments = true,
        bool removeScripts = true)
    {
        var sw = Stopwatch.StartNew();
        byte[] working = flattenAnnotations ? FlattenAnnotations(pdfBytes, password) : pdfBytes;
        // FlattenAnnotations saves via PDFium FPDF_SaveAsCopy, which preserves encryption on password-protected PDFs.
        string? workPwd = password;

        if (!stripMetadata && !removeBookmarks && !removeAttachments && !removeScripts)
            return working;

        try
        {
            // Comes back without encryption; saving the document protects it again with its own passwords.
            byte[] done = PdfComposer.Clean(PdfComposer.Prepare(working, workPwd), stripMetadata, removeBookmarks, removeAttachments, removeScripts);
            AppLogger.Action("PagePrep", $"Sanitized PDF (hidden data={stripMetadata}, attachments={removeAttachments}, scripts={removeScripts}, bookmarks={removeBookmarks}, flatten={flattenAnnotations}) in {sw.ElapsedMilliseconds}ms");
            return done;
        }
        catch (InvalidDataException ex)
        {
            AppLogger.Warn("PagePrep", "Unusual document structure, sanitizing by copying the pages", ex.Message);
            // Copying the pages leaves everything else behind. That must not happen silently to somebody who wants to keep it.
            if (!removeAttachments || !removeScripts)
                throw new InvalidOperationException("This PDF has an unusual structure, so it can only be cleaned together with its attached files and scripts. Choose to remove both, or keep the file as it is. Nothing was changed.");
        }

        List<EditableBookmark>? preservedBms = null;
        if (!removeBookmarks)
        {
            try
            {
                using var bmEng = PdfEngine.OpenBytes(working, "san.pdf", "san.pdf", workPwd);
                var existingBms = bmEng.GetBookmarks();
                if (existingBms.Count > 0)
                    preservedBms = [.. ListBookmarks(existingBms).Select(b => b with { From = -1 })];
            }
            catch (Exception ex)
            {
                AppLogger.Warn("PagePrep", "The bookmarks could not be read", ex.Message);
                LeftOut.Say(NoBookmarks);
            }
        }

        byte[] cleaned;
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(working, workPwd);
            int[] all = Enumerable.Range(0, src.PageCount).ToArray();
            cleaned = ImportPagesToCleanPdfLocked(src.Doc, all);
        }
        LeftOut.Say("The structure of this PDF is damaged or unusual, so it was made again from its pages. Links and form fields can no longer be used in the result.");
        if (preservedBms is { Count: > 0 })
        {
            try { cleaned = SaveBookmarks(cleaned, null, preservedBms); }
            catch (Exception ex)
            {
                AppLogger.Warn("PagePrep", "The bookmarks could not be put back", ex.Message);
                LeftOut.Say(NoBookmarks);
            }
        }
        AppLogger.Action("PagePrep", $"Sanitized PDF (meta={stripMetadata}, bookmarks={removeBookmarks}, flatten={flattenAnnotations}) in {sw.ElapsedMilliseconds}ms");
        return cleaned;
    }

    /// <summary>Turns pages on which at least two thirds of the letters run in another direction than left to right. Returns the same bytes when there are none.</summary>
    internal static byte[] TurnTextUpright(byte[] pdfBytes, string? password, IReadOnlyList<int> pages)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int turned = 0;
            foreach (int p in pages.Distinct().Where(p => p >= 0 && p < src.PageCount))
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, p);
                if (page == IntPtr.Zero) continue;
                try
                {
                    int now = ((PdfiumNative.FPDFPage_GetRotation(page) % 4) + 4) % 4;
                    if (MainTextQuarterLocked(page) is int upright && upright != now)
                    {
                        PdfiumNative.FPDFPage_SetRotation(page, upright);
                        turned++;
                    }
                }
                finally { PdfiumNative.FPDF_ClosePage(page); }
            }
            return turned == 0 ? pdfBytes : SavePdfiumDocLocked(src.Doc);
        }
    }

    /// <summary>The page rotation (in quarter turns) that makes most letters read upright; null when there is too little text or no clear direction.</summary>
    private static int? MainTextQuarterLocked(IntPtr page)
    {
        IntPtr text = PdfiumNative.FPDFText_LoadPage(page);
        if (text == IntPtr.Zero) return null;
        try
        {
            var quarters = new int[4];
            int letters = 0, count = PdfiumNative.FPDFText_CountChars(text);
            // A few thousand letters show the direction of any page.
            for (int i = 0, step = Math.Max(1, count / 4000); i < count; i += step)
            {
                uint c = PdfiumNative.FPDFText_GetUnicode(text, i);
                if (c <= 32) continue;
                letters++;
                double turn = PdfiumNative.FPDFText_GetCharAngle(text, i) / (Math.PI / 2), near = Math.Round(turn);
                if (Math.Abs(turn - near) < 0.12) quarters[((-(int)near % 4) + 4) % 4]++; // PDFium counts clockwise
            }
            int best = Array.IndexOf(quarters, quarters.Max());
            return letters >= 12 && quarters[best] * 3 >= letters * 2 ? best : null;
        }
        finally { PdfiumNative.FPDFText_ClosePage(text); }
    }

    /// <summary>Quarter turns to the right with which the page is shown.</summary>
    internal static int PageTurn(byte[] pdf, string? password, int page)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var doc = new PdfiumDocHandle(pdf, password);
            IntPtr p = PdfiumNative.FPDF_LoadPage(doc.Doc, page);
            if (p == IntPtr.Zero) return 0;
            try { return ((PdfiumNative.FPDFPage_GetRotation(p) % 4) + 4) % 4; }
            finally { PdfiumNative.FPDF_ClosePage(p); }
        }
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
        pdfBytes = QpdfPageTree.ForEditing(pdfBytes, password);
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
        pdfBytes = QpdfPageTree.ForEditing(pdfBytes, password);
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

    /// <summary>A tree of bookmarks as a list, each with its depth and its place in the document.</summary>
    internal static List<EditableBookmark> ListBookmarks(IReadOnlyList<BookmarkItem> tree)
    {
        var list = new List<EditableBookmark>();
        void Add(IReadOnlyList<BookmarkItem> items, int level)
        {
            foreach (BookmarkItem b in items) { list.Add(new EditableBookmark(b.Title, b.PageIndex, level, list.Count)); Add(b.Children, level + 1); }
        }
        Add(tree, 0);
        return list;
    }

    /// <summary>Writes the list of bookmarks. One that was there before (<see cref="EditableBookmark.From"/>) keeps the exact place it leads to, its colour and whether it is folded.</summary>
    public static byte[] SaveBookmarks(byte[] pdfBytes, string? password, IReadOnlyList<EditableBookmark> bookmarks)
    {
        var sw = Stopwatch.StartNew();
        bookmarks = [.. bookmarks.Where(b => !string.IsNullOrWhiteSpace(b.Title))];
        // Prefer Modify in-place so /AcroForm, /Metadata (XMP), PDF/A /OutputIntents, and /ViewerPreferences stay 100% intact.
        try
        {
            using var modDoc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
            WriteOutline(modDoc, bookmarks);
            byte[] modOut = SaveSharpToBytes(modDoc);
            AppLogger.Action("Bookmarks", $"Saved {bookmarks.Count} bookmark(s) (in-place structure-preserving) in {sw.ElapsedMilliseconds}ms");
            return modOut;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Bookmarks", "In-place Modify bookmark save skipped (falling back to Import rebuild)", ex.Message);
            LeftOut.Say("The structure of this PDF is damaged or unusual, so it was made again from its pages. Form fields can no longer be filled in the result.");
        }

        using var inDoc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Import);
        using var outDoc = CreateCompactSharpDocument();
        outDoc.Info.Title = inDoc.Info.Title;
        outDoc.Info.Author = inDoc.Info.Author;
        outDoc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

        for (int p = 0; p < inDoc.PageCount; p++)
            outDoc.AddPage(inDoc.Pages[p]);
        WriteOutline(outDoc, [.. bookmarks.Select(b => b with { From = -1 })]);

        byte[] output = SaveSharpToBytes(outDoc);
        AppLogger.Action("Bookmarks", $"Saved {bookmarks.Count} bookmark(s) in {sw.ElapsedMilliseconds}ms");
        return output;
    }

    private static void WriteOutline(PdfDocument doc, IReadOnlyList<EditableBookmark> bookmarks)
    {
        // What is there, in the order PdfEngine.GetBookmarks reads it
        var old = new List<PdfDictionary>();
        var seen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        void Read(PdfDictionary parent, int depth)
        {
            if (depth > 16) return;
            for (var b = ResolveSharpItem(parent.Elements["/First"]) as PdfDictionary; b is not null && seen.Add(b); b = ResolveSharpItem(b.Elements["/Next"]) as PdfDictionary) { old.Add(b); Read(b, depth + 1); }
        }
        PdfDictionary catalog = doc.Internals.Catalog;
        if (ResolveSharpItem(catalog.Elements["/Outlines"]) is PdfDictionary was) Read(was, 0);
        catalog.Elements.Remove("/Outlines");
        if (bookmarks.Count == 0) return;

        PdfDictionary Made() { var d = new PdfDictionary(doc); doc.Internals.AddObject(d); return d; }
        PdfDictionary root = Made();
        root.Elements.SetName("/Type", "/Outlines");
        catalog.Elements["/Outlines"] = root.Reference;
        var path = new List<PdfDictionary> { root };
        var open = new Dictionary<PdfDictionary, bool>(ReferenceEqualityComparer.Instance) { [root] = true };
        var made = new List<PdfDictionary>();
        foreach (EditableBookmark bm in bookmarks)
        {
            int level = Math.Clamp(bm.Level, 0, path.Count - 1);
            path.RemoveRange(level + 1, path.Count - level - 1);
            PdfDictionary parent = path[level], item = Made();
            PdfDictionary? from = bm.From >= 0 && bm.From < old.Count ? old[bm.From] : null;
            item.Elements["/Title"] = new PdfString(bm.Title.Trim(), PdfStringEncoding.Unicode);
            item.Elements["/Parent"] = parent.Reference;
            if (parent.Elements["/Last"] is PdfReference before)
            {
                item.Elements["/Prev"] = before;
                ((PdfDictionary)before.Value).Elements["/Next"] = item.Reference;
            }
            else parent.Elements["/First"] = item.Reference;
            parent.Elements["/Last"] = item.Reference;
            foreach (string kept in bm.NewTarget ? new[] { "/C", "/F" } : ["/C", "/F", "/Dest", "/A"])
                if (from?.Elements[kept] is { } value) item.Elements[kept] = value is PdfReference ? value : value.Clone();
            if ((from is null || bm.NewTarget) && bm.PageIndex >= 0)
                item.Elements["/Dest"] = new PdfArray(doc, doc.Pages[Math.Clamp(bm.PageIndex, 0, Math.Max(0, doc.PageCount - 1))].Reference!, new PdfName("/XYZ"), new PdfLiteral("null"), new PdfLiteral("null"), new PdfLiteral("null"));
            open[item] = from is null || from.Elements.GetInteger("/Count") >= 0;
            made.Add(item);
            path.Add(item);
        }
        // How many lines a bookmark shows below it; a folded one says so with a minus
        var lines = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance);
        foreach (PdfDictionary item in Enumerable.Reverse(made).Append(root))
        {
            int shown = lines.GetValueOrDefault(item);
            if (shown > 0) item.Elements.SetInteger("/Count", open[item] ? shown : -shown);
            if (item.Elements["/Parent"] is PdfReference up) lines[(PdfDictionary)up.Value] = lines.GetValueOrDefault((PdfDictionary)up.Value) + 1 + (open[item] ? shown : 0);
        }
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
        const double A4Short = 595.28, A4Long = 841.89;
        int straightened = 0;
        var fits = new Dictionary<int, PageFit>();
        using (var eng = PdfEngine.OpenBytes(pdfBytes, "norm.pdf", "norm.pdf", password))
        {
            foreach (int p in targetPageIndices is { Count: > 0 } ? targetPageIndices.Where(i => i >= 0 && i < eng.PageCount).Distinct() : Enumerable.Range(0, eng.PageCount))
            {
                ct.ThrowIfCancellationRequested();
                PdfPageSize sz = eng.PageSizes[p];
                bool wide = sz.WidthPt > sz.HeightPt;
                (double w, double h) = wide ? (A4Long, A4Short) : (A4Short, A4Long);
                bool resize = normalizeToA4 && (Math.Abs(sz.WidthPt - w) > 0.5 || Math.Abs(sz.HeightPt - h) > 0.5);

                int letters = eng.GetPageText(p).Trim().Length;
                var pictures = eng.ReadPictures(p);
                bool scan = letters < 25 || pictures.Covered >= 0.8; // also a scan whose text was recognised before
                double tilt = autoDeskewScans && scan ? DetectPageSkewDegrees(eng, p) : 0.0;
                if (Math.Abs(tilt) < 0.5) tilt = 0; else straightened++;
                (byte[] Data, int W, int H, bool Grey)? cleaned = null;
                // A pure black and white scan has no paper colour to take away; a drawing is no scan
                if (enhanceScanContrast && scan && pictures is { Covered: >= 0.4, BlackAndWhite: false })
                {
                    double sharp = Math.Clamp(pictures.Dpi, 120, 300);
                    (int rW, int rH) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, sharp, minPx: 400, maxPx: 3600);
                    // Notes and form fields are not part of the scan: they stay on top of it
                    BitmapSource clean = EnhanceScannedBitmapContrast(eng.RenderPage(p, rW, rH, dpi: sharp, forPrint: true, lcdText: false, renderAnnotations: false));
                    bool grey = IsGrey(clean);
                    cleaned = (ToJpegBytes(clean, sharp > 180 ? 75 : 85, grey), rW, rH, grey);
                }
                if (resize || tilt != 0 || cleaned is not null)
                    fits[p] = new PageFit(resize ? w : null, resize ? h : null, tilt, cleaned?.Data, cleaned?.W ?? 0, cleaned?.H ?? 0, cleaned?.Grey ?? false, KeepWords: letters > 0);
            }
        }
        if (fits.Count == 0) return pdfBytes;
        byte[] result = PdfComposer.Fit(PdfComposer.Prepare(pdfBytes, password), fits, ct);
        AppLogger.Action("PagePrep", $"Fitted {fits.Count} page(s), straightened {straightened}, in {sw.ElapsedMilliseconds}ms");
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
        if (bestScore < zeroScore * 1.06) return 0.0;
        for (double a = bestAngle - 0.4, middle = bestAngle; a <= middle + 0.41; a += 0.1)
            if (ScoreAngle(a) is double sc && sc > bestScore) { bestScore = sc; bestAngle = Math.Round(a, 1); }
        return bestAngle;
    }

    private static bool IsGrey(BitmapSource bgra)
    {
        byte[] px = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(px, bgra.PixelWidth * 4, 0);
        int coloured = 0;
        for (int i = 0; i < px.Length; i += 4)
            if (Math.Max(px[i], Math.Max(px[i + 1], px[i + 2])) - Math.Min(px[i], Math.Min(px[i + 1], px[i + 2])) > 24) coloured++;
        return coloured < px.Length / 4 / 20_000; // a few specks are no colour, a small stamp is
    }

    private static byte[] ToJpegBytes(BitmapSource picture, int quality, bool grey)
    {
        using var ms = new MemoryStream();
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(picture, grey ? PixelFormats.Gray8 : PixelFormats.Bgr24, null, 0)));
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

    /// <summary>
    /// Extended statutory PDF link &amp; PushButton action resolver (handles ITD 143(1) "Click here for English version"
    /// and similar government/form PDFs): resolves /Link annotations AND /Widget PushButtons carrying /GoTo,
    /// Named /Dest, /Named (NextPage/PrevPage/FirstPage/LastPage), /URI, or safe page-jump /JavaScript
    /// (this.pageNum = N, gotoNamedDest('...')) without executing arbitrary JS or materializing RawBytes on streamed PDFs.
    /// </summary>
    internal static List<PdfPageLinkInfo> ResolveExtendedPageLinks(PdfEngine engine, int pageIndex)
    {
        var list = new List<PdfPageLinkInfo>();
        if (engine is null || pageIndex < 0 || pageIndex >= engine.PageCount) return list;

        PdfDocument? doc = null;
        Stream? stream = null;
        try
        {
            if (engine.HasMaterializedRawBytes)
            {
                doc = OpenSharpWithFallback(engine.RawBytes, engine.OpenedPassword, PdfDocumentOpenMode.Import);
            }
            else if (!string.IsNullOrWhiteSpace(engine.FilePath) && File.Exists(engine.FilePath))
            {
                stream = new FileStream(engine.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.RandomAccess);
                doc = string.IsNullOrEmpty(engine.OpenedPassword)
                    ? PdfReader.Open(stream, PdfDocumentOpenMode.Import)
                    : PdfReader.Open(stream, engine.OpenedPassword, PdfDocumentOpenMode.Import);
            }
            else
            {
                return list;
            }

            if (doc is null || pageIndex >= doc.PageCount) return list;
            PdfPage page = doc.Pages[pageIndex];
            PdfArray? annots = page.Elements.GetArray("/Annots");
            if (annots is null || annots.Elements.Count == 0) return list;

            Dictionary<string, PdfArray>? namedDestsCache = null;

            Dictionary<string, PdfArray> GetNamedDests()
            {
                if (namedDestsCache is not null) return namedDestsCache;
                namedDestsCache = new Dictionary<string, PdfArray>(StringComparer.Ordinal);
                try
                {
                    PdfDictionary catalog = doc.Internals.Catalog;
                    // 1. Legacy PDF 1.1 /Dests dictionary on Catalog
                    if (ResolveSharpItem(catalog.Elements["/Dests"]) is PdfDictionary legacyDests)
                    {
                        foreach (string key in legacyDests.Elements.Keys)
                        {
                            string cleanKey = key.StartsWith('/') ? key[1..] : key;
                            if (ExtractDestArray(ResolveSharpItem(legacyDests.Elements[key])) is PdfArray da)
                                namedDestsCache[cleanKey] = da;
                        }
                    }
                    // 2. Standard PDF 1.2+ /Names -> /Dests name tree
                    if (ResolveSharpItem(catalog.Elements["/Names"]) is PdfDictionary namesDict &&
                        ResolveSharpItem(namesDict.Elements["/Dests"]) is PdfDictionary destsTree)
                    {
                        CollectNameTreeDests(destsTree, namedDestsCache, depth: 0);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Links", "Named destinations table parse partial", ex.Message);
                }
                return namedDestsCache;
            }

            for (int i = 0; i < annots.Elements.Count; i++)
            {
                if (annots.Elements.GetObject(i) is not PdfDictionary dict) continue;
                string subtype = dict.Elements.GetName("/Subtype");
                bool isLink = string.Equals(subtype, "/Link", StringComparison.Ordinal);
                bool isPushButton = false;
                if (!isLink && string.Equals(subtype, "/Widget", StringComparison.Ordinal))
                {
                    string ft = dict.Elements.GetName("/FT");
                    if (string.IsNullOrEmpty(ft) && ResolveSharpItem(dict.Elements["/Parent"]) is PdfDictionary parentDict)
                        ft = parentDict.Elements.GetName("/FT");
                    if (string.Equals(ft, "/Btn", StringComparison.Ordinal))
                    {
                        int ff = dict.Elements.GetInteger("/Ff");
                        if (ff == 0 && ResolveSharpItem(dict.Elements["/Parent"]) is PdfDictionary p2)
                            ff = p2.Elements.GetInteger("/Ff");
                        // Bit 17 (0x10000) = Pushbutton, or has /A or /AA action
                        isPushButton = (ff & 0x10000) != 0 || dict.Elements.ContainsKey("/A") || dict.Elements.ContainsKey("/AA");
                    }
                }
                if (!isLink && !isPushButton) continue;

                if (dict.Elements.GetArray("/Rect") is not PdfArray rArr || rArr.Elements.Count < 4) continue;
                double x1 = rArr.Elements.GetReal(0), y1 = rArr.Elements.GetReal(1);
                double x2 = rArr.Elements.GetReal(2), y2 = rArr.Elements.GetReal(3);
                double l = Math.Min(x1, x2), r = Math.Max(x1, x2), b = Math.Min(y1, y2), t = Math.Max(y1, y2);
                if (r - l < 2.0 || t - b < 2.0) continue;
                var rect = new PdfRect(l, t, r, b);

                string? uri = null;
                int targetPg = -1;
                double targetY = double.NaN;
                string? customLabel = null;

                // Collect candidate action dictionaries: /A, /AA /U (MouseUp), /AA /D (MouseDown)
                var actions = new List<PdfDictionary>(3);
                if (ResolveSharpItem(dict.Elements["/A"]) is PdfDictionary aDict) actions.Add(aDict);
                if (ResolveSharpItem(dict.Elements["/AA"]) is PdfDictionary aaDict)
                {
                    if (ResolveSharpItem(aaDict.Elements["/U"]) is PdfDictionary uDict) actions.Add(uDict);
                    if (ResolveSharpItem(aaDict.Elements["/D"]) is PdfDictionary dDict) actions.Add(dDict);
                }

                foreach (PdfDictionary act in actions)
                {
                    string sType = act.Elements.GetName("/S");
                    if (string.Equals(sType, "/URI", StringComparison.Ordinal))
                    {
                        string u = act.Elements.GetString("/URI").Trim();
                        if (!string.IsNullOrWhiteSpace(u)) { uri = u; break; }
                    }
                    else if (string.Equals(sType, "/GoTo", StringComparison.Ordinal))
                    {
                        if (TryResolveDestItem(doc, engine, act.Elements["/D"], GetNamedDests, out targetPg, out targetY))
                            break;
                    }
                    else if (string.Equals(sType, "/Named", StringComparison.Ordinal))
                    {
                        string n = act.Elements.GetName("/N");
                        targetPg = n switch
                        {
                            "/NextPage" => Math.Min(doc.PageCount - 1, pageIndex + 1),
                            "/PrevPage" => Math.Max(0, pageIndex - 1),
                            "/FirstPage" => 0,
                            "/LastPage" => doc.PageCount - 1,
                            _ => -1
                        };
                        if (targetPg >= 0) { customLabel = $"Go to Page {targetPg + 1}"; break; }
                    }
                    else if (string.Equals(sType, "/JavaScript", StringComparison.Ordinal))
                    {
                        string js = ExtractPdfStringOrStreamText(ResolveSharpItem(act.Elements["/JS"]));
                        if (!string.IsNullOrWhiteSpace(js))
                        {
                            if (TryParseSafeJsNavigation(js, doc.PageCount, pageIndex, engine, GetNamedDests, out targetPg, out targetY, out uri))
                                break;
                        }
                    }
                }

                // Direct /Dest on the annotation itself (array or named string/name)
                if (uri is null && targetPg < 0 && dict.Elements.ContainsKey("/Dest"))
                {
                    TryResolveDestItem(doc, engine, dict.Elements["/Dest"], GetNamedDests, out targetPg, out targetY);
                }

                if (!string.IsNullOrWhiteSpace(uri))
                {
                    list.Add(new PdfPageLinkInfo(i, pageIndex, rect, true, uri, uri, -1));
                }
                else if (targetPg >= 0 && targetPg < engine.PageCount)
                {
                    string lbl = customLabel ?? $"Go to Page {targetPg + 1}";
                    list.Add(new PdfPageLinkInfo(i, pageIndex, rect, false, lbl, null, targetPg, targetY));
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Links", $"Extended link resolver skipped on page {pageIndex + 1}", ex.Message);
        }
        finally
        {
            try { doc?.Dispose(); } catch (Exception) { /* Best-effort PDFsharp teardown */ }
            try { stream?.Dispose(); } catch (Exception) { /* Best-effort stream teardown */ }
        }
        return list;
    }

    private static PdfItem? ResolveSharpItem(PdfItem? item)
        => item is PdfSharp.Pdf.Advanced.PdfReference pref ? pref.Value : item;

    private static PdfArray? ExtractDestArray(PdfItem? item)
    {
        if (item is PdfArray arr) return arr;
        if (item is PdfDictionary d && ResolveSharpItem(d.Elements["/D"]) is PdfArray arr2) return arr2;
        return null;
    }

    private static void CollectNameTreeDests(PdfDictionary node, Dictionary<string, PdfArray> dests, int depth)
    {
        if (depth > 16) return;
        if (ResolveSharpItem(node.Elements["/Names"]) is PdfArray namesArr)
        {
            for (int i = 0; i + 1 < namesArr.Elements.Count; i += 2)
            {
                string? key = namesArr.Elements[i] is PdfString ps ? ps.Value : (namesArr.Elements[i] is PdfName pn ? pn.Value.TrimStart('/') : null);
                if (string.IsNullOrEmpty(key)) continue;
                if (ExtractDestArray(ResolveSharpItem(namesArr.Elements[i + 1])) is PdfArray da)
                    dests[key] = da;
            }
        }
        if (ResolveSharpItem(node.Elements["/Kids"]) is PdfArray kidsArr)
        {
            for (int i = 0; i < kidsArr.Elements.Count; i++)
            {
                if (ResolveSharpItem(kidsArr.Elements[i]) is PdfDictionary kid)
                    CollectNameTreeDests(kid, dests, depth + 1);
            }
        }
    }

    private static bool TryResolveDestItem(
        PdfDocument doc,
        PdfEngine engine,
        PdfItem? rawDest,
        Func<Dictionary<string, PdfArray>> getNamedDests,
        out int pageIndex,
        out double targetY)
    {
        pageIndex = -1;
        targetY = double.NaN;
        PdfItem? item = ResolveSharpItem(rawDest);
        if (item is null) return false;

        if (item is PdfString ps || item is PdfName pn)
        {
            string name = item is PdfString s ? s.Value : ((PdfName)item).Value.TrimStart('/');
            if (string.IsNullOrWhiteSpace(name)) return false;

            // Fast native PDFium lookup first
            (int pNative, double yNative) = engine.TryResolveNamedDestViaPdfium(name);
            if (pNative >= 0 && pNative < doc.PageCount)
            {
                pageIndex = pNative;
                targetY = yNative;
                return true;
            }

            Dictionary<string, PdfArray> map = getNamedDests();
            if (map.TryGetValue(name, out PdfArray? mappedArr))
                return TryParseDestArray(doc, mappedArr, out pageIndex, out targetY);
            return false;
        }

        if (ExtractDestArray(item) is PdfArray arr)
            return TryParseDestArray(doc, arr, out pageIndex, out targetY);
        return false;
    }

    private static bool TryParseDestArray(PdfDocument doc, PdfArray destArr, out int pageIndex, out double targetY)
    {
        pageIndex = -1;
        targetY = double.NaN;
        if (destArr.Elements.Count == 0) return false;

        PdfItem first = destArr.Elements[0];
        if (first is PdfSharp.Pdf.Advanced.PdfReference pref)
        {
            for (int p = 0; p < doc.PageCount; p++)
            {
                if (ReferenceEquals(doc.Pages[p], pref.Value) || (doc.Pages[p].Reference is { } pageRef && pref.ObjectID == pageRef.ObjectID))
                {
                    pageIndex = p;
                    break;
                }
            }
        }
        else if (first is PdfInteger pi)
        {
            pageIndex = Math.Clamp(pi.Value, 0, Math.Max(0, doc.PageCount - 1));
        }

        if (pageIndex < 0) return false;

        // Parse optional Y coordinate from /XYZ [page /XYZ left top zoom], /FitH [page /FitH top], /FitBH [page /FitBH top]
        if (destArr.Elements.Count >= 2 && destArr.Elements[1] is PdfName modeName)
        {
            string m = modeName.Value;
            if (string.Equals(m, "/XYZ", StringComparison.Ordinal) && destArr.Elements.Count >= 4)
            {
                if (destArr.Elements[3] is PdfReal pr) targetY = pr.Value;
                else if (destArr.Elements[3] is PdfInteger py) targetY = py.Value;
            }
            else if ((string.Equals(m, "/FitH", StringComparison.Ordinal) || string.Equals(m, "/FitBH", StringComparison.Ordinal)) && destArr.Elements.Count >= 3)
            {
                if (destArr.Elements[2] is PdfReal pr) targetY = pr.Value;
                else if (destArr.Elements[2] is PdfInteger py) targetY = py.Value;
            }
        }
        return true;
    }

    private static string ExtractPdfStringOrStreamText(PdfItem? item)
    {
        if (item is PdfString ps) return ps.Value ?? string.Empty;
        if (item is PdfDictionary d && d.Stream?.Value is byte[] raw && raw.Length > 0)
        {
            try
            {
                byte[] unzipped = d.Stream.TryUncompress() ? (d.Stream.Value ?? raw) : raw;
                return unzipped.Length >= 2 && unzipped[0] == 0xFE && unzipped[1] == 0xFF
                    ? Encoding.BigEndianUnicode.GetString(unzipped, 2, unzipped.Length - 2)
                    : Encoding.UTF8.GetString(unzipped);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Links", "Could not decode /JS stream text", ex.Message);
            }
        }
        return string.Empty;
    }

    private static bool TryParseSafeJsNavigation(
        string js,
        int pageCount,
        int currentPageIndex,
        PdfEngine engine,
        Func<Dictionary<string, PdfArray>> getNamedDests,
        out int targetPage,
        out double targetY,
        out string? url)
    {
        targetPage = -1;
        targetY = double.NaN;
        url = null;

        // 1. this.pageNum = N (0-based in Acrobat JS)
        var mPage = System.Text.RegularExpressions.Regex.Match(js, @"\bpageNum\s*=\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));
        if (mPage.Success && int.TryParse(mPage.Groups[1].Value, out int p0) && p0 >= 0 && p0 < pageCount)
        {
            targetPage = p0;
            return true;
        }
        // 2. this.pageNum++ / this.pageNum--
        if (System.Text.RegularExpressions.Regex.IsMatch(js, @"\bpageNum\s*\+\+", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150)))
        {
            targetPage = Math.Min(pageCount - 1, currentPageIndex + 1);
            return true;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(js, @"\bpageNum\s*--", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150)))
        {
            targetPage = Math.Max(0, currentPageIndex - 1);
            return true;
        }
        // 3. gotoNamedDest("DestName")
        var mDest = System.Text.RegularExpressions.Regex.Match(js, @"gotoNamedDest\s*\(\s*['""]([^'""]+)['""]\s*\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));
        if (mDest.Success)
        {
            string dn = mDest.Groups[1].Value;
            (int pNative, double yNative) = engine.TryResolveNamedDestViaPdfium(dn);
            if (pNative >= 0 && pNative < pageCount)
            {
                targetPage = pNative;
                targetY = yNative;
                return true;
            }
            if (getNamedDests().TryGetValue(dn, out PdfArray? da) && da.Elements.Count > 0 && da.Elements[0] is PdfInteger pi)
            {
                targetPage = Math.Clamp(pi.Value, 0, pageCount - 1);
                return true;
            }
        }
        // 4. app.launchURL("https://...")
        var mUrl = System.Text.RegularExpressions.Regex.Match(js, @"launchURL\s*\(\s*['""](https?://[^'""]+)['""]", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));
        if (mUrl.Success)
        {
            url = mUrl.Groups[1].Value.Trim();
            return true;
        }
        return false;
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

    internal static byte[] SaveSharpToBytes(PdfDocument doc)
    {
        using var ms = new MemoryStream();
        doc.Save(ms, closeStream: false);
        return ms.ToArray();
    }
}
