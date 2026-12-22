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
    double LineStepPt = double.NaN);

public sealed record EditableBookmark(string Title, int PageIndex);

public sealed record PdfPageLinkInfo(
    int Index,
    int PageIndex,
    PdfRect Rect,
    bool IsExternalUrl,
    string TargetLabel,
    string? Url = null,
    int TargetPageIndex = -1);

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
    string? Meta = null);

public sealed record StickyNoteInfo(int PageIndex, int AnnotIndex, PdfRect Rect, string Author, string Contents);

public sealed record StampConfig(string Text, Color Color, bool IncludeDate);

public sealed record CompressResult(byte[] Bytes, long OriginalBytes, long CompressedBytes);

public sealed record CompressionPreview(
    BitmapSource OriginalFull,
    BitmapSource CompressedFull,
    BitmapSource OriginalLoupe,
    BitmapSource CompressedLoupe,
    long EstimatedTotalBytes,
    string Summary,
    string OriginalCaption,
    string CompressedCaption);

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
    string SourceFileName = "");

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
            throw new FormatException("No valid page numbers found in range.");
        return indices;
    }

    public static List<(string Label, List<int> Pages)> ParseRangeGroups(string expression, int totalPages)
    {
        if (totalPages <= 0) return [];
        var groups = new List<(string, List<int>)>();
        foreach (string raw in expression.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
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
            throw new FormatException($"Invalid page number '{token}' (document has {totalPages} pages).");
        }
        return page;
    }

    // -----------------------------------------------------------------------
    // Native Lossless PDFium Document Session Helper
    // -----------------------------------------------------------------------

    private sealed class PdfiumDocHandle : IDisposable
    {
        public IntPtr Doc { get; private set; }
        private IntPtr _mem;
        public int PageCount { get; }

        public PdfiumDocHandle(byte[] data, string? password)
        {
            if (data.Length == 0)
                throw new InvalidDataException("PDF file is empty.");

            _mem = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.Copy(data, 0, _mem, data.Length);
                Doc = PdfiumNative.FPDF_LoadMemDocument(_mem, data.Length, password);
                if (Doc == IntPtr.Zero)
                {
                    uint err = PdfiumNative.FPDF_GetLastError();
                    if (err == 4) throw new PdfPasswordRequiredException();
                    throw new InvalidDataException($"PDFium could not load PDF (error {err}).");
                }
                PageCount = PdfiumNative.FPDF_GetPageCount(Doc);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (Doc != IntPtr.Zero)
            {
                PdfiumNative.FPDF_CloseDocument(Doc);
                Doc = IntPtr.Zero;
            }
            if (_mem != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_mem);
                _mem = IntPtr.Zero;
            }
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

    public static byte[] ReorderPages(byte[] pdfBytes, string? password, int fromIndex, int toIndex)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            int count = src.PageCount;
            if (fromIndex < 0 || fromIndex >= count || toIndex < 0 || toIndex >= count || fromIndex == toIndex)
                return pdfBytes;

            var order = Enumerable.Range(0, count).ToList();
            int moved = order[fromIndex];
            order.RemoveAt(fromIndex);
            order.Insert(toIndex, moved);

            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, [.. order]);
            AppLogger.Action("Organize", $"Reordered page {fromIndex + 1} -> {toIndex + 1} (vector) in {sw.ElapsedMilliseconds}ms");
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
            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, keep);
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
            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, keep);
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
            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, [.. order]);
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
            PdfiumNative.FPDFPage_GenerateContent(blankPage);
            PdfiumNative.FPDF_ClosePage(blankPage);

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
            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, rev);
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

            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, valid);
            AppLogger.Action("Organize", $"Extracted {valid.Length} page(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    // -----------------------------------------------------------------------
    // Merge & Split (100% Native Lossless Vector via PDFium)
    // -----------------------------------------------------------------------

    public static byte[] Merge(IReadOnlyList<MergeSource> sources, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (sources.Count == 0)
            throw new ArgumentException("Add at least one PDF to merge.");

        lock (PdfiumNative.SyncRoot)
        {
            IntPtr dest = PdfiumNative.FPDF_CreateNewDocument();
            if (dest == IntPtr.Zero)
                throw new InvalidOperationException("PDFium failed to create merged document.");
            try
            {
                int cursor = 0;
                foreach (MergeSource item in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    using var src = new PdfiumDocHandle(item.Bytes, item.Password);
                    int[] indices = [.. ParsePageRanges(item.PageRange, src.PageCount)];
                    if (indices.Length == 0) continue;
                    if (!PdfiumNative.FPDF_ImportPagesByIndex(dest, src.Doc, indices, (uint)indices.Length, cursor))
                        throw new InvalidOperationException($"Failed to import pages from '{item.DisplayName}'.");
                    cursor += indices.Length;
                }

                if (cursor == 0)
                    throw new InvalidOperationException("Merged document has no pages.");

                byte[] result = SavePdfiumDocLocked(dest);
                AppLogger.Action("Merge", $"Merged {sources.Count} file(s) -> {cursor} pages ({result.Length / 1024} KB, vector) in {sw.ElapsedMilliseconds}ms");
                return result;
            }
            finally
            {
                PdfiumNative.FPDF_CloseDocument(dest);
            }
        }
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

    public static List<SplitPart> SplitByRanges(byte[] pdfBytes, string? password, string rangeExpression)
    {
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            var groups = ParseRangeGroups(rangeExpression, src.PageCount);
            var parts = new List<SplitPart>(groups.Count);

            foreach ((string label, List<int> pages) in groups)
            {
                byte[] chunk = ImportPagesToCleanPdfLocked(src.Doc, [.. pages]);
                parts.Add(new SplitPart(label, chunk, pages.Count));
            }
            AppLogger.Action("Split", $"SplitByRanges('{rangeExpression}') -> {parts.Count} part(s) (vector) in {sw.ElapsedMilliseconds}ms");
            return parts;
        }
    }

    public static List<SplitPart> SplitEveryNPages(byte[] pdfBytes, string? password, int pagesPerChunk)
    {
        var sw = Stopwatch.StartNew();
        if (pagesPerChunk < 1)
            throw new ArgumentOutOfRangeException(nameof(pagesPerChunk), "Pages per split must be at least 1.");

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            var parts = new List<SplitPart>();
            for (int start = 0; start < src.PageCount; start += pagesPerChunk)
            {
                int end = Math.Min(src.PageCount - 1, start + pagesPerChunk - 1);
                int count = end - start + 1;
                int[] slice = Enumerable.Range(start, count).ToArray();
                parts.Add(new SplitPart($"p{start + 1}-{end + 1}", ImportPagesToCleanPdfLocked(src.Doc, slice), count));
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

            byte[] BuildSlice(int from, int toInclusive)
                => ImportPagesToCleanPdfLocked(src.Doc, Enumerable.Range(from, toInclusive - from + 1).ToArray());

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

    public static CompressResult CompressLossless(byte[] pdfBytes, string? password)
    {
        var sw = Stopwatch.StartNew();
        byte[] best = pdfBytes;

        byte[]? sharpCompact = TryOptimizePdfSharpStructure(pdfBytes, password, downsampleImages: false, targetDpi: 300, jpegQuality: 90, CancellationToken.None);
        if (sharpCompact is { Length: > 100 } && sharpCompact.LongLength < best.LongLength)
            best = sharpCompact;

        try
        {
            bool hasForms = false;
            bool hasBookmarks = false;
            byte[]? pdfiumCompact = null;
            lock (PdfiumNative.SyncRoot)
            {
                using var src = new PdfiumDocHandle(pdfBytes, password);
                hasForms = PdfiumNative.FPDF_GetFormType(src.Doc) > 0;
                hasBookmarks = PdfiumNative.FPDFBookmark_GetFirstChild(src.Doc, IntPtr.Zero) != IntPtr.Zero;
                // FPDF_ImportPagesByIndex strips /AcroForm fields, so skip it when interactive forms exist;
                // for bookmarked non-form PDFs, compact cleanly and re-attach the original bookmark tree below!
                if (!hasForms)
                {
                    int[] all = Enumerable.Range(0, src.PageCount).ToArray();
                    pdfiumCompact = ImportPagesToCleanPdfLocked(src.Doc, all);
                }
            }
            if (pdfiumCompact is { Length: > 100 })
            {
                if (hasBookmarks)
                {
                    using var bmEng = PdfEngine.OpenBytes(pdfBytes, "bm_src.pdf", "bm_src.pdf", password);
                    List<BookmarkItem> origBms = bmEng.GetBookmarks();
                    if (origBms.Count > 0)
                    {
                        using var modCompact = OpenSharpWithFallback(pdfiumCompact, null, PdfDocumentOpenMode.Modify);
                        modCompact.Outlines.Clear();
                        CopyBookmarkTree(modCompact.Outlines, origBms, modCompact);
                        pdfiumCompact = SaveSharpToBytes(modCompact);
                    }
                }
                if (pdfiumCompact.Length > 100 && pdfiumCompact.LongLength < best.LongLength)
                    best = pdfiumCompact;
            }
        }
        catch (Exception ex) { AppLogger.Warn("Compress", "PDFium lossless import fallback", ex.Message); }

        AppLogger.Action("Compress", $"Lossless (vector): {pdfBytes.LongLength / 1024} KB -> {best.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
        return new CompressResult(best, pdfBytes.LongLength, best.LongLength);
    }

    /// <summary>
    /// Smart Hybrid Compressor: preserves vector text, tables, and AcroForms (e.g. ITR filings) 100% sharp
    /// by downsampling only oversized embedded raster images in-place. Falls back to per-page rasterization
    /// ONLY on genuinely image-only scanned PDFs AND strictly guarantees CompressedBytes &lt;= OriginalBytes.
    /// </summary>
    public static CompressResult CompressSmart(byte[] pdfBytes, string? password, int targetDpi, int jpegQuality, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        int dpi = Math.Clamp(targetDpi, 72, 300);
        int quality = Math.Clamp(jpegQuality, 35, 95);

        byte[] best = pdfBytes;
        string winner = "Original (already optimal)";

        CompressResult lossless = CompressLossless(pdfBytes, password);
        if (lossless.Bytes.LongLength < best.LongLength)
        {
            best = lossless.Bytes;
            winner = "Lossless vector";
        }
        ct.ThrowIfCancellationRequested();

        byte[]? inPlace = TryOptimizePdfSharpStructure(pdfBytes, password, downsampleImages: true, targetDpi: dpi, jpegQuality: quality, ct);
        if (inPlace is { Length: > 100 } && inPlace.LongLength < best.LongLength)
        {
            best = inPlace;
            winner = $"Smart Vector+Image ({dpi} DPI Q{quality})";
        }
        ct.ThrowIfCancellationRequested();

        bool mostlyScanned = false;
        try
        {
            using var probeEng = PdfEngine.OpenBytes(pdfBytes, "probe.pdf", "probe.pdf", password);
            int total = probeEng.PageCount;
            // Never rasterize interactive AcroForm/XFA PDFs (e.g. ITR / Form 15G / 1042-S) even if static text is sparse
            if (total > 0 && !probeEng.HasInteractiveForm && !probeEng.HasXfaForm)
            {
                int scanPages = 0;
                int sampleStep = total > 24 ? Math.Max(1, total / 16) : 1;
                int sampled = 0;
                for (int p = 0; p < total; p += sampleStep)
                {
                    ct.ThrowIfCancellationRequested();
                    sampled++;
                    if (probeEng.GetPageText(p).Trim().Length < 35) scanPages++;
                }
                mostlyScanned = sampled > 0 && (double)scanPages / sampled >= 0.55;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLogger.Warn("Compress", "Scan-ratio probe skipped", ex.Message); }

        if (mostlyScanned)
        {
            try
            {
                CompressResult raster = CompressRasterized(pdfBytes, password, dpi, quality, ct);
                if (raster.Bytes.LongLength < best.LongLength)
                {
                    best = raster.Bytes;
                    winner = $"Scan Raster ({dpi} DPI Q{quality})";
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Warn("Compress", "Scan raster candidate skipped", ex.Message); }
        }

        AppLogger.Action("Compress", $"Smart [{winner}]: {pdfBytes.LongLength / 1024} KB -> {best.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");
        return new CompressResult(best, pdfBytes.LongLength, best.LongLength);
    }

    private static byte[]? TryOptimizePdfSharpStructure(
        byte[] pdfBytes,
        string? password,
        bool downsampleImages,
        int targetDpi,
        int jpegQuality,
        CancellationToken ct)
    {
        try
        {
            // Try opening directly in Modify mode first (preserves AcroForms, XFA, bookmarks & encryption metadata)
            PdfDocument? doc = TryOpenSharpModify(pdfBytes, password);
            if (doc is null)
            {
                byte[] unlocked = Unlock(pdfBytes, password);
                doc = TryOpenSharpModify(unlocked, null);
            }
            if (doc is null) return null;

            using (doc)
            {
                doc.Options.CompressContentStreams = true;
                doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
                doc.Options.Layout = PdfWriterLayout.Compact;

                var visitedObjects = new HashSet<PdfObject>();
                int maxLongPx = Math.Clamp((int)Math.Round(11.7 * targetDpi), 800, 3200);

                for (int i = 0; i < doc.PageCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    PdfPage page = doc.Pages[i];
                    page.Elements.Remove("/Thumb");

                    if (downsampleImages)
                    {
                        PdfDictionary? res = page.Elements.GetDictionary("/Resources");
                        if (res is not null)
                            OptimizeResourceImagesRecursive(res, visitedObjects, maxLongPx, jpegQuality, depth: 0, ct);
                    }
                }

                byte[] result = SaveSharpToBytes(doc);
                return result.Length > 100 ? result : null;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "In-place PDFsharp optimization fallback", ex.Message);
            return null;
        }
    }

    private static void OptimizeResourceImagesRecursive(
        PdfDictionary resources,
        HashSet<PdfObject> visited,
        int maxLongPx,
        int jpegQuality,
        int depth,
        CancellationToken ct)
    {
        if (depth > 4) return;
        PdfDictionary? xobjs = resources.Elements.GetDictionary("/XObject");
        if (xobjs is null) return;

        foreach (string key in xobjs.Elements.Keys.ToList())
        {
            ct.ThrowIfCancellationRequested();
            PdfDictionary? obj = xobjs.Elements.GetDictionary(key);
            if (obj is null || !visited.Add(obj)) continue;

            string sub = obj.Elements.GetName("/Subtype");
            if (string.Equals(sub, "/Form", StringComparison.Ordinal))
            {
                PdfDictionary? formRes = obj.Elements.GetDictionary("/Resources");
                if (formRes is not null)
                    OptimizeResourceImagesRecursive(formRes, visited, maxLongPx, jpegQuality, depth + 1, ct);
                continue;
            }

            if (!string.Equals(sub, "/Image", StringComparison.Ordinal)) continue;
            if (obj.Stream?.Value is not { Length: >= 16_384 } origBytes) continue;
            if (obj.Elements.ContainsKey("/SMask") || obj.Elements.ContainsKey("/Mask")) continue;
            if (obj.Elements.GetBoolean("/ImageMask")) continue;

            int w = obj.Elements.GetInteger("/Width");
            int h = obj.Elements.GetInteger("/Height");
            if (w <= 128 && h <= 128) continue;
            if (w <= 0 || h <= 0 || w > 16000 || h > 16000) continue;

            BitmapSource? decoded = TryDecodePdfImageDictionary(obj, w, h, out bool isGrayscale);
            if (decoded is null) continue;

            BitmapSource toEncode = decoded;
            int longEdge = Math.Max(decoded.PixelWidth, decoded.PixelHeight);
            if (longEdge > maxLongPx)
            {
                double scale = (double)maxLongPx / longEdge;
                if (decoded.PixelWidth * scale >= 1.0 && decoded.PixelHeight * scale >= 1.0)
                {
                    var scaled = new TransformedBitmap(decoded, new ScaleTransform(scale, scale));
                    scaled.Freeze();
                    toEncode = scaled;
                }
            }

            if (isGrayscale && toEncode.Format != PixelFormats.Gray8)
            {
                var g8 = new FormatConvertedBitmap(toEncode, PixelFormats.Gray8, null, 0);
                g8.Freeze();
                toEncode = g8;
            }
            else if (!isGrayscale && toEncode.Format != PixelFormats.Bgr24 && toEncode.Format != PixelFormats.Bgra32 && toEncode.Format != PixelFormats.Bgr32)
            {
                var bgr = new FormatConvertedBitmap(toEncode, PixelFormats.Bgr24, null, 0);
                bgr.Freeze();
                toEncode = bgr;
            }

            byte[] reencoded = EncodeJpeg(toEncode, jpegQuality);
            if (reencoded.Length > 0 && reencoded.LongLength < (long)(origBytes.LongLength * 0.88))
            {
                obj.Stream.Value = reencoded;
                obj.Elements["/Width"] = new PdfInteger(toEncode.PixelWidth);
                obj.Elements["/Height"] = new PdfInteger(toEncode.PixelHeight);
                obj.Elements["/BitsPerComponent"] = new PdfInteger(8);
                obj.Elements["/ColorSpace"] = new PdfName(isGrayscale ? "/DeviceGray" : "/DeviceRGB");
                obj.Elements["/Filter"] = new PdfName("/DCTDecode");
                obj.Elements["/Length"] = new PdfInteger(reencoded.Length);
                obj.Elements.Remove("/DecodeParms");
            }
        }
    }

    private static string ResolveSinglePdfName(PdfDictionary dict, string key)
    {
        string direct = dict.Elements.GetName(key);
        if (!string.IsNullOrEmpty(direct)) return direct;
        if (dict.Elements.GetArray(key) is PdfArray arr && arr.Elements.Count == 1 && arr.Elements[0] is PdfName nm)
            return nm.Value;
        return string.Empty;
    }

    private static BitmapSource? TryDecodePdfImageDictionary(PdfDictionary imgDict, int w, int h, out bool isGrayscale)
    {
        isGrayscale = false;
        try
        {
            string filter = ResolveSinglePdfName(imgDict, "/Filter");
            string cs = ResolveSinglePdfName(imgDict, "/ColorSpace");
            isGrayscale = string.Equals(cs, "/DeviceGray", StringComparison.Ordinal);

            if (string.Equals(filter, "/DCTDecode", StringComparison.Ordinal))
            {
                byte[]? rawJpg = imgDict.Stream?.Value;
                if (rawJpg is null || rawJpg.Length < 16) return null;
                using var ms = new MemoryStream(rawJpg, writable: false);
                var dec = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (dec.Frames.Count == 0) return null;
                BitmapFrame frame = dec.Frames[0];
                if (frame.Format == PixelFormats.Cmyk32) return null;
                isGrayscale = frame.Format == PixelFormats.Gray8;
                frame.Freeze();
                return frame;
            }

            if (imgDict.Elements.ContainsKey("/Decode")) return null;
            int bpc = imgDict.Elements.GetInteger("/BitsPerComponent");
            if (bpc != 8) return null;
            if (!string.Equals(cs, "/DeviceRGB", StringComparison.Ordinal) && !string.Equals(cs, "/DeviceGray", StringComparison.Ordinal))
                return null;
            if (imgDict.Elements.ContainsKey("/Filter") && !string.Equals(filter, "/FlateDecode", StringComparison.Ordinal))
                return null;

            byte[]? rawPixels = imgDict.Stream?.UnfilteredValue;
            if (rawPixels is null) return null;
            int channels = isGrayscale ? 1 : 3;
            long expected = (long)w * h * channels;
            if (rawPixels.LongLength < expected) return null;

            var bmp = BitmapSource.Create(w, h, 96, 96, isGrayscale ? PixelFormats.Gray8 : PixelFormats.Rgb24, null, rawPixels, w * channels);
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "Skipped non-standard embedded image stream", ex.Message);
            return null;
        }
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

    public static CompressionPreview EstimateCompressionPreview(PdfEngine engine, int pageIndex, CompressPreset preset)
    {
        int pIdx = Math.Clamp(pageIndex, 0, Math.Max(0, engine.PageCount - 1));
        PdfPageSize sz = engine.PageSizes[pIdx];

        (int origW, int origH) = ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, 240.0, minPx: 240, maxPx: 2600);
        BitmapSource origFull = engine.RenderPage(pIdx, origW, origH, rotationSteps: 0, dpi: 240, forPrint: true, lcdText: false);
        BitmapSource origLoupe = CropLoupeDetail(origFull);

        long origTotal = engine.FileLength;
        long avgOrigPerPg = origTotal / Math.Max(1, engine.PageCount);
        string origCap = $"Original (~{FormatSizeShort(avgOrigPerPg)}/pg)";

        if (preset == CompressPreset.Lossless)
        {
            long estBytes;
            if (origTotal <= 12_000_000)
            {
                CompressResult lossless = CompressLossless(engine.RawBytes, engine.OpenedPassword);
                estBytes = lossless.CompressedBytes;
            }
            else
            {
                estBytes = (long)(origTotal * 0.90);
            }
            double pct = origTotal > 0 ? Math.Max(0, (1.0 - (double)estBytes / origTotal) * 100.0) : 0;
            long avgCompPerPg = estBytes / Math.Max(1, engine.PageCount);
            string sum = pct < 0.5
                ? $"Already well-optimized ({FormatSizeShort(origTotal)}) • 100% lossless vector sharp"
                : $"Estimated: ~{FormatSizeShort(estBytes)} ({pct:0.#}% smaller) • 100% lossless vector sharp";
            return new CompressionPreview(origFull, origFull, origLoupe, origLoupe, estBytes, sum, origCap, $"Lossless (~{FormatSizeShort(avgCompPerPg)}/pg)");
        }

        int dpi = preset == CompressPreset.Smallest110Dpi ? 110 : 150;
        int quality = preset == CompressPreset.Smallest110Dpi ? 65 : 78;

        bool pageHasVectorText = engine.GetPageText(pIdx).Trim().Length >= 35;
        if (origTotal <= 10_000_000)
        {
            CompressResult smartPreview = CompressSmart(engine.RawBytes, engine.OpenedPassword, dpi, quality);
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
            catch (Exception ex) { AppLogger.Warn("Compress", "Smart preview re-render fallback", ex.Message); }

            long avgCompPerPg = estTotal / Math.Max(1, engine.PageCount);
            string modeNote = pageHasVectorText ? "Vector text preserved • Oversized images optimized" : $"{dpi} DPI Smart Q{quality}";
            string summary = savedPct < 0.5
                ? $"Already optimal: {FormatSizeShort(estTotal)} (never bloated) • {modeNote}"
                : $"Exact result: {FormatSizeShort(estTotal)} ({savedPct:0.#}% smaller) • {modeNote}";
            string compCap = $"Smart ({FormatSizeShort(avgCompPerPg)}/pg)";
            return new CompressionPreview(origFull, compFull, origLoupe, compLoupe, estTotal, summary, origCap, compCap);
        }

        if (pageHasVectorText)
        {
            long estTotal = (long)(origTotal * (preset == CompressPreset.Smallest110Dpi ? 0.65 : 0.78));
            double savedPct = origTotal > 0 ? Math.Max(0, (1.0 - (double)estTotal / origTotal) * 100.0) : 0;
            string summary = $"Estimated: ~{FormatSizeShort(estTotal)} ({savedPct:0.#}% smaller) • Vector text preserved, images downsampled to {dpi} DPI";
            return new CompressionPreview(origFull, origFull, origLoupe, origLoupe, estTotal, summary, origCap, $"Smart Vector ({dpi} DPI images)");
        }

        var sampleIndices = new List<int> { pIdx };
        if (engine.PageCount >= 3)
        {
            int mid = engine.PageCount / 2;
            int last = engine.PageCount - 1;
            if (!sampleIndices.Contains(mid)) sampleIndices.Add(mid);
            if (!sampleIndices.Contains(last)) sampleIndices.Add(last);
        }
        else if (engine.PageCount == 2)
        {
            sampleIndices.Add(pIdx == 0 ? 1 : 0);
        }

        BitmapSource? compFullLarge = null;
        BitmapSource? compLoupeLarge = null;
        long pageCompBytes = 0;
        long totalSampleJpegBytes = 0;
        foreach (int sIdx in sampleIndices)
        {
            PdfPageSize ssz = engine.PageSizes[sIdx];
            (int pxW, int pxH) = ComputeUniformPixelSize(ssz.WidthPt, ssz.HeightPt, dpi, minPx: 64, maxPx: 3400);
            BitmapSource targetFull = engine.RenderPage(sIdx, pxW, pxH, rotationSteps: 0, dpi: dpi, forPrint: true, lcdText: false);
            byte[] jpegBytes = EncodeJpeg(targetFull, quality);
            totalSampleJpegBytes += jpegBytes.LongLength;

            if (sIdx == pIdx)
            {
                pageCompBytes = jpegBytes.LongLength;
                using var ms = new MemoryStream(jpegBytes);
                var decoded = new BitmapImage();
                decoded.BeginInit();
                decoded.CacheOption = BitmapCacheOption.OnLoad;
                decoded.StreamSource = ms;
                decoded.EndInit();
                decoded.Freeze();
                compFullLarge = decoded;
                compLoupeLarge = CropLoupeDetail(decoded);
            }
        }

        double avgPageBytes = (double)totalSampleJpegBytes / sampleIndices.Count;
        long estLarge = Math.Min(origTotal, (long)Math.Round(avgPageBytes * Math.Max(1, engine.PageCount)) + 1200L * Math.Max(1, engine.PageCount) + 4096L);
        double savedLargePct = origTotal > 0 ? Math.Max(0, (1.0 - (double)estLarge / origTotal) * 100.0) : 0;
        string sampleNote = sampleIndices.Count > 1 ? $" ({sampleIndices.Count}-pg sample)" : "";
        string summaryLarge = $"Estimated: ~{FormatSizeShort(estLarge)} ({savedLargePct:0.#}% smaller) • {dpi} DPI Smart Q{quality}{sampleNote}";
        string compCapLarge = $"Compressed ({dpi} DPI, ~{FormatSizeShort(pageCompBytes)} this pg)";
        return new CompressionPreview(origFull, compFullLarge ?? origFull, origLoupe, compLoupeLarge ?? origLoupe, estLarge, summaryLarge, origCap, compCapLarge);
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
        var sw = Stopwatch.StartNew();
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, currentPassword);
            int[] all = Enumerable.Range(0, src.PageCount).ToArray();
            byte[] result = ImportPagesToCleanPdfLocked(src.Doc, all);
            AppLogger.Action("Security", $"Unlocked PDF (vector) in {sw.ElapsedMilliseconds}ms");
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

        void ApplySecuritySettings(PdfDocument targetDoc)
        {
            targetDoc.SecurityHandler.SetEncryptionToV5();
            if (!string.IsNullOrEmpty(userPassword))
                targetDoc.SecuritySettings.UserPassword = userPassword;
            targetDoc.SecuritySettings.OwnerPassword = string.IsNullOrEmpty(ownerPassword) ? userPassword! : ownerPassword;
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
