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

public sealed record MergeSource(string DisplayName, byte[] Bytes, string? Password = null, string? PageRange = null);

public sealed record MergePageSpec(int SourceIndex, int PageIndex, int RotationDeltaDegrees = 0);

public sealed record SplitPart(string Label, byte[] Bytes, int PageCount);

public sealed record SplitChunkPreview(int PartNumber, string Label, int StartPage1Based, int EndPage1Based, int PageCount, long EstimatedBytes, bool IsExactSize);

public sealed record EditableTextBlock(
    int PageIndex,
    int[] ObjectIndices,
    PdfRect Bounds,
    string Text,
    float FontSizePt,
    Color FillColor,
    bool IsScannedFallback = false,
    Color? SampledBackgroundColor = null,
    string? SelectedSubtext = null,
    string DetectedFontFamily = "Helvetica",
    bool DetectedBold = false,
    bool DetectedItalic = false,
    double BaselineY = double.NaN,
    double OriginX = double.NaN,
    double TextAngleDeg = 0.0,
    bool IsInFormXObject = false,
    IReadOnlyList<PdfRect>? SelectionLineRects = null,
    double LineStepPt = double.NaN,
    IReadOnlyList<PdfRect>? RecognisedRects = null,
    IReadOnlyList<System.Windows.Point>? RecognisedStarts = null,
    PdfRect? Window = null); // on a scan: where the unseen recognised text lies, while the other boxes are around the printed letters. Window: the cell that cuts this text off

/// <param name="PageIndex">-1: it does not lead to a page, but to a web address for example.</param>
/// <param name="From">Its place among the bookmarks of the document, in reading order; -1 for a new one.</param>
/// <param name="NewTarget">It is to lead to the top of <paramref name="PageIndex"/>, not to where it led before.</param>
public sealed record EditableBookmark(string Title, int PageIndex, int Level = 0, int From = -1, bool NewTarget = false);

public sealed record PdfPageLinkInfo(
    int Index,
    int PageIndex,
    PdfRect Rect,
    bool IsExternalUrl,
    string TargetLabel,
    string? Url = null,
    int TargetPageIndex = -1,
    double TargetY = double.NaN);

public enum PdfAnnotKind
{
    Highlight,
    Underline,
    Strikeout,
    StickyNote,
    Typewriter,
    Ink,
    Rectangle,
    Line,
    Arrow,
    Stamp,
    Image,
    Other
}

public sealed record PdfAnnotInfo(
    int PageIndex,
    int AnnotIndex,
    PdfAnnotKind Kind,
    PdfRect Rect,
    Color Color,
    string Author,
    string Contents,
    double StrokeWidth = 2.0,
    string? Meta = null)
{
    /// <summary>The line or stamp of another program is a drawing: it can be moved, but a new colour would make a different one of it.</summary>
    public bool CanTakeColour => Kind != PdfAnnotKind.Image && (Meta is not null || Kind is not (PdfAnnotKind.Stamp or PdfAnnotKind.Line or PdfAnnotKind.Arrow));
    public bool CanBeEdited => Kind is PdfAnnotKind.StickyNote or PdfAnnotKind.Typewriter or PdfAnnotKind.Image || (Kind == PdfAnnotKind.Stamp && Meta is not null);
}

public sealed record StickyNoteInfo(int PageIndex, int AnnotIndex, PdfRect Rect, string Author, string Contents);

public sealed record StampConfig(string Text, Color Color, bool IncludeDate);

public sealed record CompressResult(byte[] Bytes, long OriginalBytes, long CompressedBytes);

public sealed record TargetCompressResult(
    byte[] Bytes,
    long OriginalBytes,
    long CompressedBytes,
    bool MetTarget,
    int AppliedDpi,
    int AppliedQuality,
    string Strategy);

public sealed record CompressionPreview(
    BitmapSource OriginalFull,
    BitmapSource CompressedFull,
    BitmapSource OriginalLoupe,
    BitmapSource CompressedLoupe,
    long EstimatedTotalBytes,
    string Summary,
    string OriginalCaption,
    string CompressedCaption,
    byte[]? CompressedPdfBytes = null,
    bool IsExactResult = true);

public sealed record HeaderFooterOptions(
    string HeaderLeft,
    string HeaderCenter,
    string HeaderRight,
    string FooterLeft,
    string FooterCenter,
    string FooterRight,
    IReadOnlyList<int> PageIndices,
    int StartPageNumber = 1,
    string BatesPrefix = "ANNEX-",
    int BatesStart = 1,
    int BatesDigits = 4,
    string BatesSuffix = "",
    float FontSizePt = 9.5f,
    double MarginPt = 24.0,
    Color? TextColor = null,
    string SourceFileName = "",
    int TotalPages = 0)
{
    /// <summary>The same options for a PDF that has only this page of the document, for a preview. Null when the page is not chosen.</summary>
    public HeaderFooterOptions? ForPageAlone(int page, int totalPages)
    {
        List<int> chosen = [.. PageIndices.Distinct().Order()];
        int at = chosen.IndexOf(page);
        return at < 0 ? null : this with { PageIndices = [0], StartPageNumber = StartPageNumber + at, BatesStart = BatesStart + at, TotalPages = totalPages };
    }
}

public sealed record WatermarkOptions(
    string Text,
    IReadOnlyList<int> PageIndices,
    float FontSizePt = 52f,
    double AngleDegrees = 45.0,
    double Opacity = 0.24,
    Color? TextColor = null);

public static partial class PdfOperations
{
    /// <summary>Parses a 1-based range string like "1-3, 5, 8-end" into ordered 0-based page indices.</summary>
    public static List<int> ParsePageRanges(string? expression, int totalPages)
    {
        if (totalPages <= 0) return [];
        if (string.IsNullOrWhiteSpace(expression) ||
            expression.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return Enumerable.Range(0, totalPages).ToList();
        }

        // As typed on an Indian keyboard, or copied from a text: Hindi and other digits, long dashes
        expression = string.Concat(expression.Select(c => char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c is '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' ? '-' : c));
        var indices = new List<int>();
        foreach (string rawPart in expression.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            string part = rawPart.Trim();
            if (part.Length == 0) continue;

            int dash = part.IndexOf('-');
            if (dash < 0)
            {
                int p = ParseSinglePageToken(part, totalPages);
                indices.Add(p - 1);
            }
            else
            {
                string leftStr = part[..dash].Trim();
                string rightStr = part[(dash + 1)..].Trim();
                if (leftStr.Length == 0 && rightStr.Length == 0)
                    throw new FormatException("Invalid page range '-'. Use 'All' or e.g. '1-5'.");
                int start = leftStr.Length == 0 ? 1 : ParseSinglePageToken(leftStr, totalPages);
                int end = rightStr.Length == 0 ? totalPages : ParseSinglePageToken(rightStr, totalPages);

                if (start <= end)
                {
                    for (int p = start; p <= end; p++) indices.Add(p - 1);
                }
                else
                {
                    for (int p = start; p >= end; p--) indices.Add(p - 1);
                }
            }
        }

        if (indices.Count == 0)
            throw new FormatException("Write the pages like 1-3, 5.");
        return indices;
    }

    /// <summary>The same for a box somebody is typing in: null while it makes no sense, with the reason.</summary>
    public static List<int>? TryParsePageRanges(string? expression, int totalPages, out string reason)
    {
        try { reason = ""; return ParsePageRanges(expression, totalPages); }
        catch (FormatException ex) { reason = ex.Message; return null; }
    }

    public static List<(string Label, List<int> Pages)> ParseRangeGroups(string expression, int totalPages)
    {
        if (totalPages <= 0) return [];
        var groups = new List<(string, List<int>)>();
        // "1-3, 5; 6-8" makes two files, "1-3, 5" without a semicolon also two
        foreach (string raw in expression.Split(expression.Contains(';') ? ';' : ',', StringSplitOptions.RemoveEmptyEntries))
        {
            string token = raw.Trim();
            if (token.Length == 0) continue;
            List<int> pages = ParsePageRanges(token, totalPages);
            string safeLabel = $"p{token.Replace(" ", "")}";
            groups.Add((safeLabel, pages));
        }
        if (groups.Count == 0)
            throw new FormatException("Enter at least one page range (e.g. 1-3, 4-6).");
        return groups;
    }

    private static int ParseSinglePageToken(string token, int totalPages)
    {
        if (token.Equals("end", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("last", StringComparison.OrdinalIgnoreCase))
            return totalPages;

        if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int page) ||
            page < 1 || page > totalPages)
        {
            throw new FormatException(int.TryParse(token, out _) ? $"There is no page {token}. The file has {(totalPages == 1 ? "1 page" : $"{totalPages} pages")}." : $"'{token}' is not a page number. Write it like 1-3, 5.");
        }
        return page;
    }

    // -----------------------------------------------------------------------
    // Native Lossless PDFium Document Session Helper
    // -----------------------------------------------------------------------

    private sealed class PdfiumDocHandle : IDisposable
    {
        public IntPtr Doc { get; private set; }
        private SafeHGlobalBuffer? _mem;
        public int PageCount { get; }

        public PdfiumDocHandle(byte[] data, string? password)
        {
            if (data.Length == 0)
                throw new InvalidDataException("PDF file is empty.");

            Load(QpdfPageTree.ForEditing(data, password), password);
            PageCount = PdfiumNative.FPDF_GetPageCount(Doc);
        }

        private void Load(byte[] data, string? password)
        {
            _mem = SafeHGlobalBuffer.FromBytes(data);
            try
            {
                Doc = PdfiumNative.FPDF_LoadMemDocument(_mem.Pointer, data.Length, password);
                if (Doc == IntPtr.Zero)
                {
                    uint err = PdfiumNative.FPDF_GetLastError();
                    if (err == 4) throw new PdfPasswordRequiredException();
                    throw new InvalidDataException($"PDFium could not load PDF (error {err}).");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        ~PdfiumDocHandle()
        {
            if (Doc != IntPtr.Zero && PdfiumLifetime.IsInitialized)
                lock (PdfiumNative.SyncRoot) { if (Doc != IntPtr.Zero) { PdfiumNative.FPDF_CloseDocument(Doc); Doc = IntPtr.Zero; } }
            _mem?.Dispose(); _mem = null;
        }

        public void Dispose()
        {
            if (Doc != IntPtr.Zero) { PdfiumNative.FPDF_CloseDocument(Doc); Doc = IntPtr.Zero; }
            if (_mem is not null) { _mem.Dispose(); _mem = null; }
            GC.SuppressFinalize(this);
        }
    }

    private static byte[] SavePdfiumDocLocked(IntPtr doc)
    {
        using var ms = new MemoryStream(65536);
        byte[]? scratch = null;
        PdfiumNative.WriteBlockCallback writer = (_, pData, size) =>
        {
            if (size == 0) return 1;
            int len = checked((int)size);
            if (scratch is null || scratch.Length < len)
                scratch = new byte[Math.Max(len, 65536)];
            Marshal.Copy(pData, scratch, 0, len);
            ms.Write(scratch, 0, len);
            return 1;
        };

        var fw = new PdfiumNative.FPDF_FILEWRITE { Version = 1, WriteBlock = writer };
        bool ok = PdfiumNative.FPDF_SaveAsCopy(doc, ref fw, PdfiumNative.FPDF_NO_INCREMENTAL);
        GC.KeepAlive(writer);
        if (!ok)
            throw new InvalidOperationException("PDFium failed to save the modified PDF.");
        return ms.ToArray();
    }

    /// <summary>The chosen pages with everything that belongs to them. PDFium's plain page copy is only the way out for damaged structures.</summary>
    private static byte[] ComposePages(byte[] pdfBytes, string? password, IReadOnlyList<int> pages, bool keepAttachments, byte[]? prepared = null, CancellationToken ct = default)
    {
        try
        {
            byte[] result = PdfComposer.Compose([prepared ?? PdfComposer.Prepare(pdfBytes, password)], [.. pages.Select(p => new PagePick(0, p))], keepAttachments, ct);
            VerifyComposed(result, pages.Count);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("Organize", "The document structure is unusual", ex.Message);
            LeftOut.Say(OnlyPages);
            lock (PdfiumNative.SyncRoot)
            {
                using var src = new PdfiumDocHandle(pdfBytes, password);
                return ImportPagesToCleanPdfLocked(src.Doc, [.. pages]);
            }
        }
    }

    internal const string OnlyPages = "The structure of a PDF is damaged or unusual, so only its pages were taken over. Bookmarks, links and form fields are not in the result.";

    private static byte[]? TryPrepare(byte[] pdfBytes, string? password)
    {
        try { return PdfComposer.Prepare(pdfBytes, password); }
        catch (InvalidDataException) { return null; /* ComposePages reports it and takes the plain copy */ }
    }

    private static void VerifyComposed(byte[] pdf, int pages)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var check = new PdfiumDocHandle(pdf, null);
            if (check.PageCount != pages) throw new InvalidDataException($"Expected {pages} pages, got {check.PageCount}.");
            IntPtr first = PdfiumNative.FPDF_LoadPage(check.Doc, 0);
            if (first == IntPtr.Zero) throw new InvalidDataException("The first page does not load.");
            PdfiumNative.FPDF_ClosePage(first);
        }
    }

    private static byte[] ImportPagesToCleanPdfLocked(IntPtr srcDoc, int[] pageIndices)
    {
        IntPtr dest = PdfiumNative.FPDF_CreateNewDocument();
        if (dest == IntPtr.Zero)
            throw new InvalidOperationException("PDFium failed to create output document.");
        try
        {
            if (!PdfiumNative.FPDF_ImportPagesByIndex(dest, srcDoc, pageIndices, (uint)pageIndices.Length, 0))
                throw new InvalidOperationException("PDFium failed to import pages.");
            PdfiumNative.FPDF_CopyViewerPreferences(dest, srcDoc);
            return SavePdfiumDocLocked(dest);
        }
        finally
        {
            PdfiumNative.FPDF_CloseDocument(dest);
        }
    }

    // -----------------------------------------------------------------------
    // Organize Pages (100% Native Lossless Vector via PDFium)
    // -----------------------------------------------------------------------

    public static byte[] ReorderPages(byte[] pdfBytes, string? password, int fromIndex, int toIndex) => MovePages(pdfBytes, password, [fromIndex], fromIndex, toIndex);

    /// <summary>Moves pages together to the place of another one: before it, or after it when they come from the front. <paramref name="fromIndex"/> is the page that was pulled.</summary>
    public static byte[] MovePages(byte[] pdfBytes, string? password, IReadOnlyCollection<int> pages, int fromIndex, int toIndex)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int count = src.PageCount;
            if (fromIndex < 0 || fromIndex >= count || toIndex < 0 || toIndex >= count || pages.Contains(toIndex) || pages.Any(p => p < 0 || p >= count))
                return pdfBytes;

            List<int> moved = [.. pages.Distinct().Order()], order = [.. Enumerable.Range(0, count).Except(moved)];
            order.InsertRange(order.IndexOf(toIndex) + (fromIndex < toIndex ? 1 : 0), moved);

            byte[] result = ComposePages(pdfBytes, password, order, keepAttachments: true);
            AppLogger.Action("Organize", $"Moved {moved.Count} page(s) from {fromIndex + 1} -> {toIndex + 1} (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] RotatePage(byte[] pdfBytes, string? password, int pageIndex, int deltaDegrees)
    {
        var sw = Stopwatch.StartNew();
        int stepDelta = ((deltaDegrees / 90) % 4 + 4) % 4;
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
                int curRot = PdfiumNative.FPDFPage_GetRotation(page);
                if (curRot < 0) curRot = 0;
                PdfiumNative.FPDFPage_SetRotation(page, (curRot + stepDelta) % 4);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Organize", $"Rotated page {pageIndex + 1} by {deltaDegrees}° (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] DeletePage(byte[] pdfBytes, string? password, int pageIndex)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (src.PageCount <= 1)
                throw new InvalidOperationException("Cannot delete the last remaining page in a PDF.");
            if (pageIndex < 0 || pageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            int[] keep = Enumerable.Range(0, src.PageCount).Where(i => i != pageIndex).ToArray();
            byte[] result = ComposePages(pdfBytes, password, keep, keepAttachments: true);
            AppLogger.Action("Organize", $"Deleted page {pageIndex + 1} (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] RotatePages(byte[] pdfBytes, string? password, IReadOnlyCollection<int> pageIndices, int deltaDegrees)
    {
        if (pageIndices.Count == 0) return pdfBytes;
        var sw = Stopwatch.StartNew();
        int stepDelta = ((deltaDegrees / 90) % 4 + 4) % 4;
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int rotated = 0;
            foreach (int idx in pageIndices.Distinct())
            {
                if (idx < 0 || idx >= src.PageCount) continue;
                IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, idx);
                if (page == IntPtr.Zero) continue;
                try
                {
                    int curRot = PdfiumNative.FPDFPage_GetRotation(page);
                    if (curRot < 0) curRot = 0;
                    PdfiumNative.FPDFPage_SetRotation(page, (curRot + stepDelta) % 4);
                    rotated++;
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }
            if (rotated == 0) return pdfBytes;
            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Organize", $"Rotated {rotated} page(s) by {deltaDegrees}° (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] DeletePages(byte[] pdfBytes, string? password, IReadOnlyCollection<int> pageIndices)
    {
        if (pageIndices.Count == 0) return pdfBytes;
        var sw = Stopwatch.StartNew();
        var toDelete = new HashSet<int>(pageIndices);
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int[] keep = Enumerable.Range(0, src.PageCount).Where(i => !toDelete.Contains(i)).ToArray();
            if (keep.Length == 0)
                throw new InvalidOperationException("Cannot delete all pages in a PDF. Keep at least 1 page.");
            if (keep.Length == src.PageCount) return pdfBytes;
            byte[] result = ComposePages(pdfBytes, password, keep, keepAttachments: true);
            AppLogger.Action("Organize", $"Deleted {src.PageCount - keep.Length} page(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] DuplicatePages(byte[] pdfBytes, string? password, IReadOnlyCollection<int> pageIndices)
    {
        if (pageIndices.Count == 0) return pdfBytes;
        var sw = Stopwatch.StartNew();
        var toDup = new HashSet<int>(pageIndices);
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            var order = new List<int>(src.PageCount + toDup.Count);
            int added = 0;
            for (int i = 0; i < src.PageCount; i++)
            {
                order.Add(i);
                if (toDup.Contains(i)) { order.Add(i); added++; }
            }
            if (added == 0) return pdfBytes;
            byte[] result = ComposePages(pdfBytes, password, order, keepAttachments: true);
            AppLogger.Action("Organize", $"Duplicated {added} page(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] InsertBlankPage(byte[] pdfBytes, string? password, int insertAtZeroBasedIndex, double? widthPt = null, double? heightPt = null)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int clampedIdx = Math.Clamp(insertAtZeroBasedIndex, 0, src.PageCount);
            double w = widthPt ?? 595.28;
            double h = heightPt ?? 841.89;
            if ((widthPt is null || heightPt is null) && src.PageCount > 0)
            {
                int refIdx = Math.Clamp(clampedIdx > 0 ? clampedIdx - 1 : 0, 0, src.PageCount - 1);
                IntPtr refPage = PdfiumNative.FPDF_LoadPage(src.Doc, refIdx);
                if (refPage != IntPtr.Zero)
                {
                    try
                    {
                        double rw = PdfiumNative.FPDF_GetPageWidth(refPage);
                        double rh = PdfiumNative.FPDF_GetPageHeight(refPage);
                        if (rw > 36 && rh > 36) { w = rw; h = rh; }
                    }
                    finally { PdfiumNative.FPDF_ClosePage(refPage); }
                }
            }

            IntPtr blankPage = PdfiumNative.FPDFPage_New(src.Doc, clampedIdx, w, h);
            if (blankPage == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to create a blank page.");
            try { PdfiumNative.FPDFPage_GenerateContent(blankPage); }
            finally { PdfiumNative.FPDF_ClosePage(blankPage); }

            byte[] result = SavePdfiumDocLocked(src.Doc);
            AppLogger.Action("Organize", $"Inserted blank page at index {clampedIdx} ({w:0.#}x{h:0.#} pt, vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] ReversePages(byte[] pdfBytes, string? password)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (src.PageCount < 2) return pdfBytes;
            int[] rev = Enumerable.Range(0, src.PageCount).Reverse().ToArray();
            byte[] result = ComposePages(pdfBytes, password, rev, keepAttachments: true);
            AppLogger.Action("Organize", $"Reversed {src.PageCount} pages (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] InsertPages(byte[] targetPdf, string? targetPwd, byte[] insertPdf, string? insertPwd, int insertAtIndex)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var target = new PdfiumDocHandle(targetPdf, targetPwd);
            using var addition = new PdfiumDocHandle(insertPdf, insertPwd);
            int pos = Math.Clamp(insertAtIndex, 0, target.PageCount);

            IntPtr dest = PdfiumNative.FPDF_CreateNewDocument();
            if (dest == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to create output document.");
            try
            {
                int cursor = 0;
                if (pos > 0)
                {
                    int[] before = Enumerable.Range(0, pos).ToArray();
                    if (!PdfiumNative.FPDF_ImportPagesByIndex(dest, target.Doc, before, (uint)before.Length, cursor))
                        throw new InvalidOperationException("Failed to import leading pages.");
                    cursor += before.Length;
                }

                int[] addAll = Enumerable.Range(0, addition.PageCount).ToArray();
                if (addAll.Length > 0)
                {
                    if (!PdfiumNative.FPDF_ImportPagesByIndex(dest, addition.Doc, addAll, (uint)addAll.Length, cursor))
                        throw new InvalidOperationException("Failed to import inserted pages.");
                    cursor += addAll.Length;
                }

                if (pos < target.PageCount)
                {
                    int[] after = Enumerable.Range(pos, target.PageCount - pos).ToArray();
                    if (!PdfiumNative.FPDF_ImportPagesByIndex(dest, target.Doc, after, (uint)after.Length, cursor))
                        throw new InvalidOperationException("Failed to import trailing pages.");
                }

                PdfiumNative.FPDF_CopyViewerPreferences(dest, target.Doc);
                byte[] result = SavePdfiumDocLocked(dest);
                AppLogger.Action("Organize", $"Inserted {addition.PageCount} page(s) at index {pos} (vector) in {sw.ElapsedMilliseconds}ms");
                return result;
            }
            finally
            {
                PdfiumNative.FPDF_CloseDocument(dest);
            }
        }
    }

    public static byte[] ExtractPages(byte[] pdfBytes, string? password, IReadOnlyList<int> zeroBasedPages)
    {
        var sw = Stopwatch.StartNew();
        if (zeroBasedPages.Count == 0)
            throw new ArgumentException("No pages selected to extract.");

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int[] valid = zeroBasedPages.Where(i => i >= 0 && i < src.PageCount).ToArray();
            if (valid.Length == 0)
                throw new InvalidOperationException("No valid pages were extracted.");

            byte[] result = ComposePages(pdfBytes, password, valid, keepAttachments: false);
            AppLogger.Action("Organize", $"Extracted {valid.Length} page(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    // -----------------------------------------------------------------------
    // Merge & Split (100% Native Lossless Vector via PDFium)
    // -----------------------------------------------------------------------

    public static byte[] Merge(IReadOnlyList<MergeSource> sources, CancellationToken ct = default)
    {
        if (sources.Count == 0)
            throw new ArgumentException("Add at least one PDF to merge.");
        var plan = new List<MergePageSpec>();
        for (int i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            lock (PdfiumNative.SyncRoot)
            {
                using var src = new PdfiumDocHandle(sources[i].Bytes, sources[i].Password);
                foreach (int p in ParsePageRanges(sources[i].PageRange, src.PageCount)) plan.Add(new MergePageSpec(i, p));
            }
        }
        if (plan.Count == 0) throw new InvalidOperationException("Merged document has no pages.");
        return MergePages(sources, plan, null, ct);
    }

    /// <summary>Merges an explicit per-page plan (cross-file page order + optional 90° rotations) 100% vector via PDFium.</summary>
    public static byte[] MergePages(
        IReadOnlyList<MergeSource> sources,
        IReadOnlyList<MergePageSpec> pagePlan,
        IProgress<(int Done, int Total, string Label)>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (sources.Count == 0 || pagePlan.Count == 0)
            throw new ArgumentException("Select at least one page to merge.");

        try
        {
            progress?.Report((0, pagePlan.Count, $"Reading {Words.N(sources.Count, "file")}..."));
            var prepared = new byte[sources.Count][];
            foreach (int s in pagePlan.Select(p => p.SourceIndex).Where(s => s >= 0 && s < sources.Count).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                prepared[s] = PdfComposer.Prepare(sources[s].Bytes, sources[s].Password);
            }
            progress?.Report((pagePlan.Count / 2, pagePlan.Count, $"Merging {pagePlan.Count} pages..."));
            byte[] composed = PdfComposer.Compose(prepared, [.. pagePlan.Select(p => new PagePick(p.SourceIndex, p.PageIndex, p.RotationDeltaDegrees))], keepAttachments: true, ct);
            VerifyComposed(composed, pagePlan.Count);
            progress?.Report((pagePlan.Count, pagePlan.Count, "Merged"));
            AppLogger.Action("Merge", $"Merged {pagePlan.Count} pages from {sources.Count} file(s) ({composed.Length / 1024} KB) in {sw.ElapsedMilliseconds}ms");
            return composed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("Merge", "A document structure is unusual", ex.Message);
            LeftOut.Say(OnlyPages);
        }

        lock (PdfiumNative.SyncRoot)
        {
            var opened = new Dictionary<int, PdfiumDocHandle>();
            IntPtr dest = PdfiumNative.FPDF_CreateNewDocument();
            if (dest == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to create merged document.");
            try
            {
                int cursor = 0;
                int total = pagePlan.Count;
                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    MergePageSpec spec = pagePlan[i];
                    if (spec.SourceIndex < 0 || spec.SourceIndex >= sources.Count) continue;
                    if (!opened.TryGetValue(spec.SourceIndex, out PdfiumDocHandle? src))
                    {
                        MergeSource ms = sources[spec.SourceIndex];
                        src = new PdfiumDocHandle(ms.Bytes, ms.Password);
                        opened[spec.SourceIndex] = src;
                    }
                    if (spec.PageIndex < 0 || spec.PageIndex >= src.PageCount) continue;

                    int[] one = [spec.PageIndex];
                    if (!PdfiumNative.FPDF_ImportPagesByIndex(dest, src.Doc, one, 1, cursor))
                        throw new InvalidOperationException($"Failed to import page {spec.PageIndex + 1} from '{sources[spec.SourceIndex].DisplayName}'.");

                    int rotSteps = ((spec.RotationDeltaDegrees / 90) % 4 + 4) % 4;
                    if (rotSteps != 0)
                    {
                        IntPtr page = PdfiumNative.FPDF_LoadPage(dest, cursor);
                        if (page != IntPtr.Zero)
                        {
                            try
                            {
                                int curRot = Math.Max(0, PdfiumNative.FPDFPage_GetRotation(page));
                                PdfiumNative.FPDFPage_SetRotation(page, (curRot + rotSteps) % 4);
                            }
                            finally { PdfiumNative.FPDF_ClosePage(page); }
                        }
                    }
                    cursor++;
                    if (i % 4 == 0 || i == total - 1)
                        progress?.Report((i + 1, total, $"Merging page {i + 1}/{total}..."));
                }

                if (cursor == 0)
                    throw new InvalidOperationException("Merged document has no pages.");

                byte[] result = SavePdfiumDocLocked(dest);
                AppLogger.Action("Merge", $"Merged custom page plan ({cursor} pages from {sources.Count} file(s), {result.Length / 1024} KB) in {sw.ElapsedMilliseconds}ms");
                return result;
            }
            finally
            {
                foreach (var h in opened.Values) h.Dispose();
                PdfiumNative.FPDF_CloseDocument(dest);
            }
        }
    }

    public static List<SplitPart> SplitByRanges(byte[] pdfBytes, string? password, string rangeExpression, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            var groups = ParseRangeGroups(rangeExpression, src.PageCount);
            var parts = new List<SplitPart>(groups.Count);
            byte[]? prepared = TryPrepare(pdfBytes, password);

            foreach ((string label, List<int> pages) in groups)
            {
                ct.ThrowIfCancellationRequested();
                byte[] chunk = ComposePages(pdfBytes, password, pages, keepAttachments: false, prepared, ct);
                parts.Add(new SplitPart(label, chunk, pages.Count));
            }
            AppLogger.Action("Split", $"SplitByRanges('{rangeExpression}') -> {parts.Count} part(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return parts;
        }
    }

    public static List<SplitPart> SplitEveryNPages(byte[] pdfBytes, string? password, int pagesPerChunk, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (pagesPerChunk < 1)
            throw new ArgumentOutOfRangeException(nameof(pagesPerChunk), "Pages per split must be at least 1.");

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            var parts = new List<SplitPart>();
            byte[]? prepared = TryPrepare(pdfBytes, password);
            for (int start = 0; start < src.PageCount; start += pagesPerChunk)
            {
                ct.ThrowIfCancellationRequested();
                int end = Math.Min(src.PageCount - 1, start + pagesPerChunk - 1);
                int count = end - start + 1;
                int[] slice = Enumerable.Range(start, count).ToArray();
                parts.Add(new SplitPart($"p{start + 1}-{end + 1}", ComposePages(pdfBytes, password, slice, keepAttachments: false, prepared, ct), count));
            }
            AppLogger.Action("Split", $"SplitEveryNPages({pagesPerChunk}) -> {parts.Count} part(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return parts;
        }
    }

    public static List<SplitPart> SplitByMaxSize(byte[] pdfBytes, string? password, long maxBytes, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (maxBytes < 16 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Target max size must be at least 16 KB.");

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int total = src.PageCount;
            var parts = new List<SplitPart>();
            int cursor = 0;

            byte[]? prepared = TryPrepare(pdfBytes, password);
            byte[] BuildSlice(int from, int toInclusive)
                => ComposePages(pdfBytes, password, [.. Enumerable.Range(from, toInclusive - from + 1)], keepAttachments: false, prepared, ct);

            while (cursor < total)
            {
                ct.ThrowIfCancellationRequested();
                byte[] allRest = BuildSlice(cursor, total - 1);
                if (allRest.LongLength <= maxBytes)
                {
                    parts.Add(new SplitPart($"p{cursor + 1}-{total}", allRest, total - cursor));
                    break;
                }

                int lo = cursor;
                int hi = total - 2;
                int bestEnd = cursor;
                byte[]? bestBytes = null;

                while (lo <= hi)
                {
                    ct.ThrowIfCancellationRequested();
                    int mid = lo + ((hi - lo) >> 1);
                    byte[] probe = BuildSlice(cursor, mid);
                    if (probe.LongLength <= maxBytes)
                    {
                        bestEnd = mid;
                        bestBytes = probe;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }

                bestBytes ??= BuildSlice(cursor, cursor);
                parts.Add(new SplitPart($"p{cursor + 1}-{bestEnd + 1}", bestBytes, bestEnd - cursor + 1));
                cursor = bestEnd + 1;
            }

            AppLogger.Action("Split", $"SplitByMaxSize({maxBytes / 1024} KB) -> {parts.Count} part(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return parts;
        }
    }

    // -----------------------------------------------------------------------
    // Smart Hybrid Never-Bloat Compression Engine
    // (1) Vector-safe BestCompression Flate & thumbnail stripping
    // (2) In-place embedded /XObject /Image stream downsampling (preserves 100% vector text & forms!)
    // (3) Scan-only hybrid raster fallback ONLY when pages are actual scans AND result is strictly smaller
    // (4) Strict Never-Bloat Guarantee: output is NEVER larger than input!
    // -----------------------------------------------------------------------

    internal static (bool IsEncrypted, uint Permissions) InspectPdfSecurity(byte[] pdfBytes, string? password)
    {
        try
        {
            lock (PdfiumNative.SyncRoot)
            {
                using var doc = new PdfiumDocHandle(pdfBytes, password);
                bool enc = PdfiumNative.FPDF_GetSecurityHandlerRevision(doc.Doc) >= 0;
                uint perms = PdfiumNative.FPDF_GetDocPermissions(doc.Doc);
                return (enc, perms);
            }
        }
        catch (Exception ex)
        {
            // Not readable here, but perhaps with another reader: then what is protected must not come out without protection
            bool marked = pdfBytes.AsSpan().IndexOf("/Encrypt"u8) >= 0;
            AppLogger.Warn("Security", $"The protection could not be read, taken as {(marked ? "protected" : "not protected")}", ex.Message);
            return (marked, marked ? 0u : 0xFFFFFFFFu);
        }
    }

    private static byte[] ReapplyEncryptionWithPermissions(byte[] unprotectedBytes, string password, uint permissions)
    {
        bool allowPrint = (permissions & 0x0004u) != 0;
        bool allowCopy = (permissions & 0x0010u) != 0;
        bool allowModify = (permissions & 0x0008u) != 0;
        return Protect(unprotectedBytes, null, password, password, allowPrint, allowCopy, allowModify);
    }

    public static CompressResult CompressLossless(byte[] pdfBytes, string? password, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        byte[] best = pdfBytes;
        string winner = "Original";
        var (inputEncrypted, _) = InspectPdfSecurity(pdfBytes, password);

        // Pass 0: complete fonts are cut down to the letters in use, proven page by page. Often the largest part of a typed file.
        if (!inputEncrypted && PdfFontReducer.TryReduce(best, ct) is { } reduced && reduced.LongLength < best.LongLength)
        {
            best = reduced;
            winner = "Fonts reduced";
        }
        ct.ThrowIfCancellationRequested();
        if (!inputEncrypted && PdfInlinePictures.TryLift(best, ct) is { } lifted && lifted.LongLength < best.LongLength * 1.1 + 4096) best = lifted; // packed further down
        ct.ThrowIfCancellationRequested();

        // Pass 1: Native QPDF 11.9 structural compaction (PDF 1.5+ Object Streams, XRef Streams,
        // Flate stream compression, and unreferenced object GC — preserves AcroForms, bookmarks, links, XFA & encryption).
        byte[]? qpdfBest = QpdfNativeOptimizer.TryOptimizeLossless(best, password);
        if (qpdfBest is { Length: > 100 } && qpdfBest.LongLength < best.LongLength)
        {
            best = qpdfBest;
            winner = "QPDF ObjStm";
        }
        ct.ThrowIfCancellationRequested();

        // Pass 2: Universal Lossless Resource Stream Deduplication (collapses duplicate per-page watermarks,
        // /SMask alpha masks, embedded fonts, /ICCBased profiles & read-only Form XObjects across pages,
        // then compacts via QPDF). Skipped for encrypted PDFs so lossless compression never strips passwords/permissions.
        if (!inputEncrypted)
        {
            PdfStreamDeduplicator.DeduplicationResult? dedup = PdfStreamDeduplicator.TryDeduplicateAndRecompressLossless(best, password, ct);
            if (dedup is { Bytes.Length: > 100 } && dedup.Bytes.LongLength < best.LongLength)
            {
                best = dedup.Bytes;
                winner = $"Dedup+MaxFlate+QPDF ({dedup.DuplicatesMerged} merged, {dedup.StreamsRecompressed} streams)";
            }
            ct.ThrowIfCancellationRequested();
        }

        best = WithAllPages(best, pdfBytes, password);
        AppLogger.Action("Compress", $"Lossless [{winner}]: {pdfBytes.LongLength / 1024} KB -> {best.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
        return new CompressResult(best, pdfBytes.LongLength, best.LongLength);
    }

    /// <summary>A smaller file is worthless when pages are gone. That can happen when a damaged file is written anew.</summary>
    private static byte[] WithAllPages(byte[] smaller, byte[] original, string? password)
    {
        if (ReferenceEquals(smaller, original)) return original;
        try
        {
            using PdfEngine now = PdfEngine.OpenBytes(smaller, "c.pdf", "c.pdf", password), before = PdfEngine.OpenBytes(original, "o.pdf", "o.pdf", password);
            if (now.PageCount == before.PageCount) return smaller;
        }
        catch (InvalidDataException) { /* The smaller file cannot be opened */ }
        AppLogger.Warn("Compress", "The original was kept", "the smaller file did not have all pages");
        return original;
    }

    /// <summary>
    /// Smart Hybrid Compressor (Lossless Stream Dedup + Direct XObject Image Optimizer + PDFium Exotic Fallback + QPDF):
    /// preserves vector text, tables, bookmarks, links, and AcroForms 100% sharp while deduplicating repeated
    /// watermarks/resources and optimizing embedded images across all PDF color spaces.
    /// Strictly guarantees CompressedBytes &lt;= OriginalBytes.
    /// </summary>
    public static CompressResult CompressSmart(byte[] pdfBytes, string? password, int targetDpi, int jpegQuality, CancellationToken ct = default, IProgress<string>? progress = null)
        => CompressSmartCore(pdfBytes, password, targetDpi, jpegQuality, skipLosslessPrepass: false, progress, ct);

    private static CompressResult CompressSmartCore(
        byte[] pdfBytes,
        string? password,
        int targetDpi,
        int jpegQuality,
        bool skipLosslessPrepass,
        IProgress<string>? progress,
        CancellationToken ct,
        bool pagesAsPictures = true)
    {
        var sw = Stopwatch.StartNew();
        int dpi = Math.Clamp(targetDpi, 72, 600);
        int quality = Math.Clamp(jpegQuality, 35, 95);

        byte[] best = pdfBytes;
        string winner = "Original (already optimal)";
        var (inputEncrypted, inputPerms) = InspectPdfSecurity(pdfBytes, password);

        if (!skipLosslessPrepass)
        {
            progress?.Report("Deduplicating shared streams & compacting structure...");
            CompressResult lossless = CompressLossless(pdfBytes, password, ct);
            if (lossless.Bytes.LongLength < best.LongLength)
            {
                best = lossless.Bytes;
                winner = "Lossless Dedup+QPDF";
            }
            ct.ThrowIfCancellationRequested();
        }

        // Primary image optimizer: direct indirect XObject replacement (handles full-page scans AND
        // shared/Form-XObject images in place with zero dangling streams & smooth per-image progress).
        long beforeImgBytes = best.LongLength;
        bool needPdfiumExoticPass = true;
        bool alreadyShrankImages = false;

        if (!inputEncrypted || !string.IsNullOrEmpty(password))
        {
            PdfStreamDeduplicator.DirectImageOptResult? directImg =
                PdfStreamDeduplicator.TryOptimizeImagesInPlace(best, password, dpi, quality, progress, ct);
            if (directImg is not null)
            {
                if (directImg.Bytes.LongLength > 100 && directImg.Bytes.LongLength < best.LongLength)
                {
                    byte[] cand = directImg.Bytes;
                    if (inputEncrypted && !string.IsNullOrEmpty(password))
                        cand = ReapplyEncryptionWithPermissions(cand, password, inputPerms);
                    if (cand.LongLength < best.LongLength)
                    {
                        best = cand;
                        winner = $"DirectXObj+QPDF ({dpi} DPI Q{quality}, {directImg.ImagesOptimized} imgs)";
                        alreadyShrankImages = directImg.ImagesOptimized > 0 && best.LongLength <= (long)(beforeImgBytes * 0.90);
                    }
                }
                needPdfiumExoticPass = directImg.SkippedExoticCount > 0;
            }
        }
        ct.ThrowIfCancellationRequested();

        // Secondary image optimizer: PDFium placed-DPI-aware pass for exotic color spaces (/ICCBased, /Indexed, CMYK, /JPXDecode)
        if (needPdfiumExoticPass)
        {
            PdfiumImageOptimizer.OptimizationStats? pdfiumImg =
                PdfiumImageOptimizer.TryOptimizeImagesInPlace(best, password, dpi, quality, ct, progress);
            if (pdfiumImg is { Bytes.Length: > 100 } && pdfiumImg.Bytes.LongLength < best.LongLength)
            {
                best = pdfiumImg.Bytes;
                winner = $"PDFium+QPDF ({dpi} DPI Q{quality}, {pdfiumImg.ImagesOptimized} imgs)";
                alreadyShrankImages = alreadyShrankImages || (pdfiumImg.ImagesOptimized > 0 && best.LongLength <= (long)(beforeImgBytes * 0.90));
            }
            ct.ThrowIfCancellationRequested();
        }

        // Skip redundant full-page rasterization if in-place image optimization already shrank the embedded images,
        // or if the PDF is owner-restricted without a known open password (never strip encryption silently).
        bool canRasterizeSafely = !inputEncrypted || !string.IsNullOrEmpty(password);
        bool mostlyScanned = false;
        if (pagesAsPictures && dpi <= 300 && !alreadyShrankImages && canRasterizeSafely)
        {
            try
            {
                using var probeEng = PdfEngine.OpenBytes(pdfBytes, "probe.pdf", "probe.pdf", password);
                int total = probeEng.PageCount;
                // Never rasterize interactive AcroForm/XFA PDFs (e.g. ITR / Form 15G / 1042-S) even if static text is sparse
                if (total > 0 && !probeEng.HasInteractiveForm && !probeEng.HasXfaForm)
                {
                    // A page becomes a picture only when nothing in the file can be read or searched: one typed line would be lost.
                    mostlyScanned = HasNoText(probeEng, ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Warn("Compress", "Scan-ratio probe skipped", ex.Message); }
        }

        if (mostlyScanned)
        {
            try
            {
                CompressResult raster = CompressRasterized(pdfBytes, password, dpi, quality, ct);
                byte[] rasterBytes = raster.Bytes;
                byte[]? qRaster = QpdfNativeOptimizer.TryOptimizeLossless(rasterBytes, null);
                if (qRaster is { Length: > 100 } && qRaster.LongLength < rasterBytes.LongLength)
                    rasterBytes = qRaster;
                if (inputEncrypted && !string.IsNullOrEmpty(password))
                    rasterBytes = ReapplyEncryptionWithPermissions(rasterBytes, password, inputPerms);
                // A picture of the page is softer than the scan itself. For a few percent nobody wants that; to reach a size limit every bit counts
                if (rasterBytes.LongLength < (long)(best.LongLength * (skipLosslessPrepass ? 0.94 : 0.75)))
                {
                    best = rasterBytes;
                    winner = $"Scan Raster+QPDF ({dpi} DPI Q{quality})";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Warn("Compress", "Scan raster candidate skipped", ex.Message); }
        }

        AppLogger.Action("Compress", $"Smart [{winner}]: {pdfBytes.LongLength / 1024} KB -> {best.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
        best = WithAllPages(best, pdfBytes, password);
        return new CompressResult(best, pdfBytes.LongLength, best.LongLength);
    }

    private static bool HasNoText(PdfEngine engine, CancellationToken ct)
    {
        for (int p = 0; p < engine.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(engine.GetPageText(p))) return false;
        }
        return true;
    }

    /// <summary>
    /// Adaptive Single-PDF Target-Size Solver: searches for the highest-quality compression profile
    /// (preserving vector text, tables, bookmarks, and AcroForms) that fits the entire PDF under
    /// targetMaxBytes without splitting. Uses smart ratio-guided binary search over (DPI, Quality) tiers.
    /// </summary>
    public static TargetCompressResult CompressToTargetSize(
        byte[] pdfBytes,
        string? password,
        long targetMaxBytes,
        int minReadableDpi = 100,
        bool allowRasterFallback = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        long origLen = pdfBytes.LongLength;
        long cap = Math.Max(64L * 1024, targetMaxBytes);
        int floorDpi = Math.Clamp(minReadableDpi, 72, 220);

        // Step 1: Lossless QPDF + stream deduplication + PDFium structural pass
        progress?.Report("Deduplicating streams & optimizing structure losslessly...");
        CompressResult lossless = CompressLossless(pdfBytes, password, ct);
        byte[] bestOverall = lossless.Bytes.LongLength < origLen ? lossless.Bytes : pdfBytes;
        int bestDpi = 0;
        int bestQuality = 100;
        string bestStrategy = "Lossless Structural Compaction";

        if (bestOverall.LongLength <= cap)
        {
            AppLogger.Action("CompressTarget", $"Met {FormatSizeShort(cap)} cap losslessly: {FormatSizeShort(origLen)} -> {FormatSizeShort(bestOverall.LongLength)} in {sw.ElapsedMilliseconds}ms");
            return new TargetCompressResult(bestOverall, origLen, bestOverall.LongLength, true, 0, 100, bestStrategy);
        }

        // Step 2: Ordered quality-to-size ladder (index 0 = highest quality, last = smallest readable)
        var rawLadder = new (int Dpi, int Q)[]
        {
            (600, 92),
            (400, 90),
            (300, 90),
            (300, 82),
            (260, 84),
            (220, 86),
            (180, 82),
            (150, 78),
            (140, 70),
            (125, 64),
            (110, 56),
            (100, 48),
            (96, 42),
            (85, 38)
        };
        var ladder = rawLadder
            .Where(t => t.Dpi >= floorDpi)
            .ToList();
        if (ladder.Count == 0 || ladder[^1].Dpi > floorDpi)
            ladder.Add((floorDpi, Math.Clamp(floorDpi >= 130 ? 64 : 46, 38, 72)));

        // Binary search for the HIGHEST-quality tier (lowest index) whose output fits <= cap.
        // We always pass lossless/original (never re-compressing an already-lossy pass!) to avoid generational JPEG artifacts.
        byte[] cleanBase = bestOverall;
        byte[]? bestFitBytes = null;
        int bestFitIdx = -1;

        // Start probe intelligently based on required compression ratio to finish in 2-3 passes
        double reqRatio = (double)cap / Math.Max(1, cleanBase.LongLength);
        int lo = 0;
        int hi = ladder.Count - 1;
        int firstProbe = reqRatio >= 0.65 ? Math.Min(4, hi)
                       : reqRatio >= 0.35 ? Math.Min(6, hi)
                       : reqRatio >= 0.18 ? Math.Min(8, hi)
                       : Math.Min(10, hi);

        // First only the pictures inside the pages. Whole pages as pictures are softer, so that comes only when nothing else fits.
        bool pagesAsPictures = false;
        var evaluated = new Dictionary<int, byte[]>();
        byte[] EvalTier(int idx)
        {
            if (evaluated.TryGetValue(idx, out byte[]? cached)) return cached;
            var (dpi, q) = ladder[idx];
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Fitting under {FormatSizeShort(cap)} — testing {dpi} DPI (Q{q})...");
            CompressResult r = CompressSmartCore(cleanBase, password, dpi, q, skipLosslessPrepass: true, progress: null, ct, pagesAsPictures);
            evaluated[idx] = r.Bytes;
            if (r.Bytes.LongLength < bestOverall.LongLength)
            {
                bestOverall = r.Bytes;
                bestDpi = dpi;
                bestQuality = q;
                bestStrategy = $"Smart Hybrid ({dpi} DPI, Q{q})";
            }
            return r.Bytes;
        }

    Search:
        int mid = firstProbe;
        int maxIterations = 5;
        for (int iter = 0; iter < maxIterations && lo <= hi; iter++)
        {
            if (iter > 0) mid = (lo + hi) / 2;
            byte[] cand = EvalTier(mid);
            if (cand.LongLength <= cap)
            {
                bestFitBytes = cand;
                bestFitIdx = mid;
                hi = mid - 1; // Fits! Try higher quality (smaller index)
            }
            else
            {
                lo = mid + 1; // Too big — step down in DPI/quality
            }
        }

        // If binary search stopped early without checking the smallest readable floor, test it once
        if (bestFitBytes is null && !evaluated.ContainsKey(ladder.Count - 1))
        {
            byte[] floorCand = EvalTier(ladder.Count - 1);
            if (floorCand.LongLength <= cap)
            {
                bestFitBytes = floorCand;
                bestFitIdx = ladder.Count - 1;
            }
        }

        if (bestFitBytes is null && !pagesAsPictures && MayBecomePictures())
        {
            pagesAsPictures = true;
            evaluated.Clear();
            (lo, hi) = (0, ladder.Count - 1);
            goto Search;
        }

        bool MayBecomePictures()
        {
            using var eng = PdfEngine.OpenBytes(cleanBase, "chk.pdf", "chk.pdf", password);
            return !eng.HasInteractiveForm && !eng.HasXfaForm && HasNoText(eng, ct);
        }

        if (bestFitBytes is not null && bestFitIdx >= 0)
        {
            var (winDpi, winQ) = ladder[bestFitIdx];
            // Far below the limit: quality was given away. Go halfway to the next better step, twice at most.
            if (bestFitIdx > 0 && ladder[bestFitIdx - 1].Dpi >= winDpi)
            {
                (int hiDpi, int hiQ) = ladder[bestFitIdx - 1];
                (int loDpi, int loQ) = (winDpi, winQ);
                for (int i = 0; i < 2 && bestFitBytes.LongLength < cap * 0.88; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int midDpi = (loDpi + hiDpi) / 2, midQ = (loQ + hiQ + 1) / 2;
                    progress?.Report($"Using the space left — testing {midDpi} DPI (Q{midQ})...");
                    byte[] finer = CompressSmartCore(cleanBase, password, midDpi, midQ, skipLosslessPrepass: true, progress: null, ct, pagesAsPictures).Bytes;
                    if (finer.LongLength <= cap)
                    {
                        if (finer.LongLength > bestFitBytes.LongLength) (bestFitBytes, winDpi, winQ) = (finer, midDpi, midQ);
                        (loDpi, loQ) = (midDpi, midQ);
                    }
                    else (hiDpi, hiQ) = (midDpi, midQ);
                }
            }
            string strat = $"Smart Hybrid ({winDpi} DPI, Q{winQ})";
            AppLogger.Action("CompressTarget", $"Met {FormatSizeShort(cap)} cap [{strat}]: {FormatSizeShort(origLen)} -> {FormatSizeShort(bestFitBytes.LongLength)} in {sw.ElapsedMilliseconds}ms");
            return new TargetCompressResult(bestFitBytes, origLen, bestFitBytes.LongLength, true, winDpi, winQ, strat);
        }

        // Step 3: Optional full-page raster fallback ONLY when non-form PDF still exceeds cap
        // (and never strip owner-only encryption when password is unknown)
        var (targetInputEncrypted, targetInputPerms) = InspectPdfSecurity(pdfBytes, password);
        if (allowRasterFallback && (!targetInputEncrypted || !string.IsNullOrEmpty(password)))
        {
            bool hasForms = false;
            try
            {
                using var eng = PdfEngine.OpenBytes(cleanBase, "chk.pdf", "chk.pdf", password);
                hasForms = eng.HasInteractiveForm || eng.HasXfaForm || !HasNoText(eng, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn("CompressTarget", "Could not see whether the document has text or fields, so its pages stay as they are", ex.Message);
                hasForms = true;
            }

            if (!hasForms)
            {
                ct.ThrowIfCancellationRequested();
                int rDpi = floorDpi;
                int rQ = Math.Clamp(floorDpi >= 130 ? 60 : 45, 38, 68);
                progress?.Report($"Applying deep scan optimization ({rDpi} DPI, Q{rQ})...");
                try
                {
                    CompressResult r = CompressRasterized(cleanBase, password, rDpi, rQ, ct);
                    byte[] rb = r.Bytes;
                    byte[]? qr = QpdfNativeOptimizer.TryOptimizeLossless(rb, null);
                    if (qr is { Length: > 100 } && qr.LongLength < rb.LongLength)
                        rb = qr;
                    if (targetInputEncrypted && !string.IsNullOrEmpty(password))
                        rb = ReapplyEncryptionWithPermissions(rb, password, targetInputPerms);
                    if (rb.LongLength < bestOverall.LongLength)
                    {
                        bestOverall = rb;
                        bestDpi = rDpi;
                        bestQuality = rQ;
                        bestStrategy = $"Deep Scan Compact ({rDpi} DPI, Q{rQ})";
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppLogger.Warn("CompressTarget", "Raster fallback skipped", ex.Message); }
            }
        }

        bool met = bestOverall.LongLength <= cap;
        AppLogger.Action("CompressTarget", $"Target {FormatSizeShort(cap)} (met={met}) [{bestStrategy}]: {FormatSizeShort(origLen)} -> {FormatSizeShort(bestOverall.LongLength)} in {sw.ElapsedMilliseconds}ms");
        return new TargetCompressResult(bestOverall, origLen, bestOverall.LongLength, met, bestDpi, bestQuality, bestStrategy);
    }

    public static CompressResult CompressRasterized(byte[] pdfBytes, string? password, int targetDpi, int jpegQuality, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        int dpi = Math.Clamp(targetDpi, 72, 300);
        int quality = Math.Clamp(jpegQuality, 35, 95);

        using var engine = PdfEngine.OpenBytes(pdfBytes, "compress.pdf", "compress.pdf", password);
        using var output = CreateCompactSharpDocument();

        for (int i = 0; i < engine.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            PdfPageSize sz = engine.PageSizes[i];
            (int pxW, int pxH) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, dpi, minPx: 64, maxPx: 3400);

            BitmapSource bmp = engine.RenderPage(i, pxW, pxH, rotationSteps: 0, dpi: dpi, forPrint: true, lcdText: false);
            byte[] jpegBytes = EncodeJpeg(bmp, quality);

            PdfPage page = output.AddPage();
            page.Width = XUnit.FromPoint(sz.WidthPt);
            page.Height = XUnit.FromPoint(sz.HeightPt);

            using var imgStream = new MemoryStream(jpegBytes, 0, jpegBytes.Length, writable: false, publiclyVisible: true);
            using XImage ximg = XImage.FromStream(imgStream);
            using XGraphics gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(ximg, 0, 0, sz.WidthPt, sz.HeightPt);
        }

        byte[] result = SaveSharpToBytes(output);
        AppLogger.Action("Compress", $"Rasterized ({dpi} DPI, Q{quality}): {pdfBytes.LongLength / 1024} KB -> {result.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
        return new CompressResult(result, pdfBytes.LongLength, result.LongLength);
    }

    private static byte[] EncodeJpeg(BitmapSource bmp, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static CompressionPreview RenderCompressionPreviewFromCachedBytes(
        PdfEngine engine,
        int pageIndex,
        byte[]? compressedPdfBytes,
        long estimatedTotalBytes,
        string summary,
        string compressedCaption,
        bool isExactResult = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int pIdx = Math.Clamp(pageIndex, 0, Math.Max(0, engine.PageCount - 1));
        PdfPageSize sz = engine.PageSizes[pIdx];
        (int origW, int origH) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, 240.0, minPx: 240, maxPx: 2600);
        BitmapSource origFull = engine.RenderPage(pIdx, origW, origH, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false);
        BitmapSource origLoupe = CropLoupeDetail(origFull);
        long origTotal = engine.FileLength;
        string origCap = $"Now, about {FormatSizeShort(origTotal / Math.Max(1, engine.PageCount))} per page";

        BitmapSource compFull = origFull;
        BitmapSource compLoupe = origLoupe;
        if (compressedPdfBytes is { Length: > 64 } && !ReferenceEquals(compressedPdfBytes, engine.RawBytes))
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var compEng = PdfEngine.OpenBytes(compressedPdfBytes, "preview_cached.pdf", "preview_cached.pdf", engine.OpenedPassword);
                if (pIdx < compEng.PageCount)
                {
                    compFull = compEng.RenderPage(pIdx, origW, origH, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false);
                    compLoupe = CropLoupeDetail(compFull);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Warn("Compress", "Cached preview page render fallback", ex.Message); }
        }

        return new CompressionPreview(origFull, compFull, origLoupe, compLoupe, estimatedTotalBytes, summary, origCap, compressedCaption, compressedPdfBytes, isExactResult);
    }

    public static CompressionPreview EstimateCompressionPreview(PdfEngine engine, int pageIndex, CompressPreset preset, double targetSizeMb = 5.0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int pIdx = Math.Clamp(pageIndex, 0, Math.Max(0, engine.PageCount - 1));
        PdfPageSize sz = engine.PageSizes[pIdx];

        (int origW, int origH) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, 240.0, minPx: 240, maxPx: 2600);
        BitmapSource origFull = engine.RenderPage(pIdx, origW, origH, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false);
        BitmapSource origLoupe = CropLoupeDetail(origFull);

        long origTotal = engine.FileLength;
        long avgOrigPerPg = origTotal / Math.Max(1, engine.PageCount);
        string origCap = $"Now, about {FormatSizeShort(avgOrigPerPg)} per page";
        const long ExactPreviewByteCap = 25_000_000;

        if (preset == CompressPreset.Lossless)
        {
            PdfCompressionProfile profile = PdfStreamDeduplicator.AnalyzeProfile(engine);
            long estBytes;
            byte[]? losslessBytes = null;
            bool exact = false;
            if (origTotal <= ExactPreviewByteCap)
            {
                CompressResult lossless = CompressLossless(engine.RawBytes, engine.OpenedPassword, ct);
                estBytes = lossless.CompressedBytes;
                losslessBytes = lossless.Bytes;
                exact = true;
            }
            else
            {
                estBytes = Math.Max(64 * 1024, origTotal - profile.DuplicateWasteBytes);
            }
            double pct = origTotal > 0 ? Math.Max(0, (1.0 - (double)estBytes / origTotal) * 100.0) : 0;
            long avgCompPerPg = estBytes / Math.Max(1, engine.PageCount);
            string sum = pct < 0.5
                ? $"Already as small as it gets without loss: {FormatSizeShort(origTotal)}"
                : $"{(exact ? "" : "About ")}{FormatSizeShort(estBytes)}, {pct:0.#}% smaller, and nothing looks different";
            return new CompressionPreview(origFull, origFull, origLoupe, origLoupe, estBytes, sum, origCap, $"After, about {FormatSizeShort(avgCompPerPg)} per page", losslessBytes, exact);
        }

        if (preset == CompressPreset.TargetSizeMb)
        {
            long targetBytes = Math.Max(64L * 1024, (long)Math.Round(Math.Max(0.1, targetSizeMb) * 1024.0 * 1024.0));
            if (origTotal <= targetBytes)
            {
                long estUnder = origTotal;
                byte[]? underBytes = null;
                if (origTotal <= ExactPreviewByteCap)
                {
                    CompressResult lossless = CompressLossless(engine.RawBytes, engine.OpenedPassword, ct);
                    estUnder = lossless.CompressedBytes;
                    underBytes = lossless.Bytes;
                }
                string alreadyFit = $"Already below {FormatSizeShort(targetBytes)}. Without any loss it becomes {FormatSizeShort(estUnder)}";
                return new CompressionPreview(origFull, origFull, origLoupe, origLoupe, estUnder, alreadyFit, origCap, $"After, {FormatSizeShort(estUnder)} in total", underBytes, origTotal <= ExactPreviewByteCap);
            }

            if (origTotal <= ExactPreviewByteCap)
            {
                ct.ThrowIfCancellationRequested();
                TargetCompressResult tr = CompressToTargetSize(engine.RawBytes, engine.OpenedPassword, targetBytes, minReadableDpi: 96, allowRasterFallback: true, progress: null, ct: ct);
                BitmapSource compFullT = origFull;
                BitmapSource compLoupeT = origLoupe;
                try
                {
                    if (!ReferenceEquals(tr.Bytes, engine.RawBytes))
                    {
                        using var compEng = PdfEngine.OpenBytes(tr.Bytes, "preview_target.pdf", "preview_target.pdf", engine.OpenedPassword);
                        if (pIdx < compEng.PageCount)
                        {
                            compFullT = compEng.RenderPage(pIdx, origW, origH, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false);
                            compLoupeT = CropLoupeDetail(compFullT);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppLogger.Warn("Compress", "Target preview re-render fallback", ex.Message); }

                double savedPctT = origTotal > 0 ? Math.Max(0, (1.0 - (double)tr.CompressedBytes / origTotal) * 100.0) : 0;
                long avgTargetPerPg = tr.CompressedBytes / Math.Max(1, engine.PageCount);
                string sumT = tr.MetTarget
                    ? $"Fits: {FormatSizeShort(tr.CompressedBytes)}, {savedPctT:0.#}% smaller"
                    : $"{FormatSizeShort(targetBytes)} is not possible with readable pages. The smallest is {FormatSizeShort(tr.CompressedBytes)}, {savedPctT:0.#}% smaller";
                string capT = tr.AppliedDpi > 0
                    ? $"After, {tr.AppliedDpi} DPI, about {FormatSizeShort(avgTargetPerPg)} per page"
                    : $"After, about {FormatSizeShort(avgTargetPerPg)} per page";
                return new CompressionPreview(origFull, compFullT, origLoupe, compLoupeT, tr.CompressedBytes, sumT, origCap, capT, tr.Bytes, IsExactResult: true);
            }

            double ratio = (double)targetBytes / Math.Max(1, origTotal);
            int estDpi = ratio >= 0.55 ? 180 : ratio >= 0.30 ? 150 : ratio >= 0.16 ? 125 : 100;
            int estQ = ratio >= 0.55 ? 80 : ratio >= 0.30 ? 72 : ratio >= 0.16 ? 60 : 48;
            CompressedSample tried = CompressSample(engine, pIdx, estDpi, estQ, origW, origH, ct);
            CompressedSample least = tried.Ratio * origTotal <= targetBytes ? tried : CompressSample(engine, pIdx, 96, 38, origW, origH, ct);
            long smallest = (long)(least.Ratio * origTotal);
            return smallest <= targetBytes
                ? new CompressionPreview(origFull, least.Page, origLoupe, CropLoupeDetail(least.Page), targetBytes, $"Should fit below {FormatSizeShort(targetBytes)}. Exact once it is saved", origCap, "After, about like this", CompressedPdfBytes: null, IsExactResult: false)
                : new CompressionPreview(origFull, least.Page, origLoupe, CropLoupeDetail(least.Page), smallest, $"{FormatSizeShort(targetBytes)} is probably not possible with readable pages. The smallest is about {FormatSizeShort(smallest)}", origCap, "After, about like this", CompressedPdfBytes: null, IsExactResult: false);
        }

        int dpi = preset == CompressPreset.Smallest110Dpi ? 110 : 150;
        int quality = preset == CompressPreset.Smallest110Dpi ? 60 : 72;

        if (origTotal <= ExactPreviewByteCap)
        {
            ct.ThrowIfCancellationRequested();
            CompressResult smartPreview = CompressSmart(engine.RawBytes, engine.OpenedPassword, dpi, quality, ct);
            long estTotal = smartPreview.CompressedBytes;
            double savedPct = origTotal > 0 ? Math.Max(0, (1.0 - (double)estTotal / origTotal) * 100.0) : 0;
            BitmapSource compFull = origFull;
            BitmapSource compLoupe = origLoupe;
            try
            {
                if (!ReferenceEquals(smartPreview.Bytes, engine.RawBytes))
                {
                    using var compEng = PdfEngine.OpenBytes(smartPreview.Bytes, "preview_comp.pdf", "preview_comp.pdf", engine.OpenedPassword);
                    if (pIdx < compEng.PageCount)
                    {
                        compFull = compEng.RenderPage(pIdx, origW, origH, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false);
                        compLoupe = CropLoupeDetail(compFull);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Warn("Compress", "Smart preview re-render fallback", ex.Message); }

            long avgCompPerPg = estTotal / Math.Max(1, engine.PageCount);
            string summary = savedPct < 0.5
                ? $"Already small: it stays at {FormatSizeShort(estTotal)}"
                : $"{FormatSizeShort(estTotal)}, {savedPct:0.#}% smaller";
            string compCap = $"After, {dpi} DPI, about {FormatSizeShort(avgCompPerPg)} per page";
            return new CompressionPreview(origFull, compFull, origLoupe, compLoupe, estTotal, summary, origCap, compCap, smartPreview.Bytes, IsExactResult: true);
        }

        CompressedSample sample = CompressSample(engine, pIdx, dpi, quality, origW, origH, ct);
        long estLarge = Math.Min(origTotal, (long)(sample.Ratio * origTotal));
        double savedLargePct = origTotal > 0 ? Math.Max(0, (1.0 - (double)estLarge / origTotal) * 100.0) : 0;
        string summaryLarge = savedLargePct < 1
            ? "Already small: hardly anything can be saved. Exact once it is saved"
            : $"About {FormatSizeShort(estLarge)}, {savedLargePct:0}% smaller. Exact once it is saved";
        return new CompressionPreview(origFull, sample.Page, origLoupe, CropLoupeDetail(sample.Page), estLarge, summaryLarge, origCap, $"After, {dpi} DPI, about {FormatSizeShort(estLarge / Math.Max(1, engine.PageCount))} per page", CompressedPdfBytes: null, IsExactResult: false);
    }

    private sealed record CompressedSample(BitmapSource Page, double Ratio);

    /// <summary>A large document is not compressed as a whole for the preview, but a few of its pages really are. The shown page is the first of them.</summary>
    private static CompressedSample CompressSample(PdfEngine engine, int shown, int dpi, int quality, int width, int height, CancellationToken ct)
    {
        int n = engine.PageCount;
        int[] pages = [.. new[] { shown, 0, n / 4, n / 2, n * 3 / 4, n - 1 }.Distinct()];
        byte[] before = ExtractPages(engine.RawBytes, engine.OpenedPassword, pages);
        ct.ThrowIfCancellationRequested();
        byte[] after = CompressSmart(before, null, dpi, quality, ct).Bytes;
        using var e = PdfEngine.OpenBytes(after, "sample.pdf", "sample.pdf");
        return new(e.RenderPage(0, width, height, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false), Math.Min(1.0, (double)after.Length / before.Length));
    }

    public static List<SplitChunkPreview> BuildSplitPreview(int totalPages, long totalFileBytes, SplitMode mode, string rangeExpr, int everyN, double maxSizeMb, PdfEngine? engine = null)
    {
        var chunks = new List<SplitChunkPreview>();
        if (totalPages <= 0) return chunks;
        double bytesPerPage = (double)Math.Max(1024, totalFileBytes) / totalPages;

        if (mode == SplitMode.ByRanges)
        {
            var groups = ParseRangeGroups(rangeExpr, totalPages);
            for (int i = 0; i < groups.Count; i++)
            {
                var (label, pages) = groups[i];
                int start1 = pages.Min() + 1;
                int end1 = pages.Max() + 1;
                long est = (long)Math.Round(pages.Count * bytesPerPage);
                chunks.Add(new SplitChunkPreview(i + 1, label, start1, end1, pages.Count, est, IsExactSize: false));
            }
            return chunks;
        }

        if (mode == SplitMode.EveryNPages)
        {
            int n = Math.Max(1, everyN);
            int part = 1;
            for (int i = 0; i < totalPages; i += n)
            {
                int count = Math.Min(n, totalPages - i);
                int start1 = i + 1;
                int end1 = i + count;
                string lbl = start1 == end1 ? $"p{start1}" : $"p{start1}-{end1}";
                long est = (long)Math.Round(count * bytesPerPage);
                chunks.Add(new SplitChunkPreview(part++, lbl, start1, end1, count, est, IsExactSize: false));
            }
            return chunks;
        }

        // SplitMode.ByMaxSizeMb: run exact binary-search split when engine is available & file is reasonable, else fast size estimate
        long maxBytes = Math.Max(50 * 1024L, (long)Math.Round(maxSizeMb * 1024.0 * 1024.0));
        if (engine is not null && engine.FileLength <= 20_000_000)
        {
            List<SplitPart> exact = SplitByMaxSize(engine.RawBytes, engine.OpenedPassword, maxBytes);
            int cursor = 1;
            for (int i = 0; i < exact.Count; i++)
            {
                int start1 = cursor;
                int end1 = Math.Min(totalPages, cursor + exact[i].PageCount - 1);
                chunks.Add(new SplitChunkPreview(i + 1, exact[i].Label, start1, end1, exact[i].PageCount, exact[i].Bytes.LongLength, IsExactSize: true));
                cursor = end1 + 1;
            }
            return chunks;
        }

        int estPagesPerChunk = Math.Max(1, (int)Math.Floor(maxBytes / Math.Max(1024.0, bytesPerPage)));
        int pNum = 1;
        for (int i = 0; i < totalPages; i += estPagesPerChunk)
        {
            int count = Math.Min(estPagesPerChunk, totalPages - i);
            int start1 = i + 1;
            int end1 = i + count;
            string lbl = start1 == end1 ? $"p{start1}" : $"p{start1}-{end1}";
            chunks.Add(new SplitChunkPreview(pNum++, lbl, start1, end1, count, (long)Math.Round(count * bytesPerPage), IsExactSize: false));
        }
        return chunks;
    }

    private static BitmapSource CropLoupeDetail(BitmapSource src)
    {
        int cw = Math.Max(1, (int)Math.Round(src.PixelWidth * 0.36));
        int ch = Math.Max(1, (int)Math.Round(src.PixelHeight * 0.26));
        int x = Math.Clamp((int)Math.Round(src.PixelWidth * 0.14), 0, Math.Max(0, src.PixelWidth - cw));
        int y = Math.Clamp((int)Math.Round(src.PixelHeight * 0.22), 0, Math.Max(0, src.PixelHeight - ch));
        cw = Math.Min(cw, src.PixelWidth - x);
        ch = Math.Min(ch, src.PixelHeight - y);
        var crop = new CroppedBitmap(src, new Int32Rect(x, y, Math.Max(1, cw), Math.Max(1, ch)));
        crop.Freeze();
        return crop;
    }

    internal static (int WidthPx, int HeightPx) ComputeUniformPixelSize(double widthPt, double heightPt, double dpi, int minPx, int maxPx)
    {
        double rawW = Math.Max(1.0, widthPt / 72.0 * dpi);
        double rawH = Math.Max(1.0, heightPt / 72.0 * dpi);
        double longSide = Math.Max(rawW, rawH);
        if (longSide > maxPx)
        {
            double s = maxPx / longSide;
            rawW *= s; rawH *= s;
        }
        double shortSide = Math.Min(rawW, rawH);
        if (shortSide < minPx && longSide * (minPx / shortSide) <= maxPx)
        {
            double s = minPx / shortSide;
            rawW *= s; rawH *= s;
        }
        return (Math.Clamp((int)Math.Round(rawW), 16, maxPx), Math.Clamp((int)Math.Round(rawH), 16, maxPx));
    }

    internal static string FormatSizeShort(long bytes)
        => bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):0.00} MB"
            : $"{Math.Max(1, bytes / 1024.0):0.0} KB";

    // -----------------------------------------------------------------------
    // Security: Unlock (Native PDFium) & Protect AES-256 (PDFsharp w/ Vector PDFium Pre-clean)
    // -----------------------------------------------------------------------

    public static byte[] Unlock(byte[] pdfBytes, string? currentPassword)
    {
        // Primary path: QPDF structure-preserving decryption keeps 100% of /Names /Dests (named destinations),
        // internal /GoTo links, PushButtons, /Outlines bookmarks, and AcroForms intact.
        byte[]? qpdfDecrypted = QpdfNativeOptimizer.TryDecryptPreservingStructure(pdfBytes, currentPassword);
        if (qpdfDecrypted is not null && qpdfDecrypted.Length >= 64)
            return qpdfDecrypted;

        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, currentPassword);
            int[] all = Enumerable.Range(0, src.PageCount).ToArray();
            byte[] result = ComposePages(pdfBytes, currentPassword, all, keepAttachments: true);
            AppLogger.Action("Security", $"Unlocked PDF (vector fallback) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    public static byte[] Protect(
        byte[] pdfBytes,
        string? currentPassword,
        string? userPassword,
        string? ownerPassword,
        bool allowPrint,
        bool allowCopy,
        bool allowModify)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrEmpty(userPassword) && string.IsNullOrEmpty(ownerPassword))
            throw new ArgumentException("Enter at least an Open password or a Permissions (Owner) password.");

        // Whoever has the owner's password has all rights. If it were the same as the open password, no limit would hold for anybody.
        if (string.IsNullOrEmpty(ownerPassword)) ownerPassword = userPassword;
        if (ownerPassword == userPassword && !(allowPrint && allowCopy && allowModify))
            ownerPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

        void ApplySecuritySettings(PdfDocument targetDoc)
        {
            targetDoc.SecurityHandler.SetEncryptionToV5();
            if (!string.IsNullOrEmpty(userPassword))
                targetDoc.SecuritySettings.UserPassword = userPassword;
            targetDoc.SecuritySettings.OwnerPassword = ownerPassword!;
            targetDoc.SecuritySettings.PermitPrint = allowPrint;
            targetDoc.SecuritySettings.PermitFullQualityPrint = allowPrint;
            targetDoc.SecuritySettings.PermitExtractContent = allowCopy;
            targetDoc.SecuritySettings.PermitModifyDocument = allowModify;
            targetDoc.SecuritySettings.PermitAnnotations = allowModify;
            targetDoc.SecuritySettings.PermitFormsFill = allowModify;
            targetDoc.SecuritySettings.PermitAssembleDocument = allowModify;
        }

        byte[] cleanBytes = pdfBytes;
        PdfDocument? modDoc = TryOpenSharpModify(cleanBytes, currentPassword);
        if (modDoc is null)
        {
            AppLogger.Info("Security", "Normalizing PDF structure losslessly via PDFium before AES-256 encryption");
            cleanBytes = Unlock(pdfBytes, currentPassword);
            modDoc = TryOpenSharpModify(cleanBytes, null);
        }
        if (modDoc is not null)
        {
            using (modDoc)
            {
                modDoc.Options.CompressContentStreams = true;
                modDoc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
                ApplySecuritySettings(modDoc);
                byte[] result = SaveSharpToBytes(modDoc);
                AppLogger.Action("Security", $"Encrypted PDF (AES-256, structure-preserving) in {sw.ElapsedMilliseconds}ms");
                return result;
            }
        }

        PdfDocument input = TryOpenSharpImport(cleanBytes, null)
            ?? throw new InvalidOperationException("Could not prepare PDF for AES-256 encryption.");
        LeftOut.Say(OnlyPages);
        using (input)
        using (var output = CreateCompactSharpDocument())
        {
            for (int i = 0; i < input.PageCount; i++)
                output.AddPage(input.Pages[i]);
            ApplySecuritySettings(output);
            byte[] result = SaveSharpToBytes(output);
            AppLogger.Action("Security", $"Encrypted PDF (AES-256, vector fallback) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }
}
