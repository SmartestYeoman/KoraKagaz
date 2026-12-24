using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KoraKagaz;

public enum ExcelCellKind { Text, DecimalNumber, IntegerNumber, Percentage, Date }
public enum WordTableStyle { MatchOriginalPdf, PlainBlackGrid, SoberGray, CorporateNavy }

public sealed record VisualLine(
    double Left,
    double Right,
    double Bottom,
    double Top,
    List<StyledTextSpan> Runs)
{
    public double Height => Math.Max(6.0, Top - Bottom);
    public string PlainText => JoinRunsText(Runs);

    internal static string JoinRunsText(IReadOnlyList<StyledTextSpan> runs)
    {
        if (runs.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (int i = 0; i < runs.Count; i++)
        {
            if (i > 0)
            {
                double gap = runs[i].Left - runs[i - 1].Right;
                double spThresh = Math.Max(runs[i].FontSizePt * 0.16, 1.4);
                if (gap > spThresh && sb.Length > 0 && sb[^1] != ' ' && !runs[i].Text.StartsWith(' '))
                    sb.Append(' ');
            }
            sb.Append(runs[i].Text);
        }
        return sb.ToString().Trim();
    }
}

public sealed record TableCellData(
    int Row,
    int Col,
    int ColSpan,
    int RowSpan,
    bool IsMergedContinuation,
    List<VisualLine> Lines,
    string? FillHex,
    bool HasTopBorder,
    bool HasBottomBorder,
    bool HasLeftBorder,
    bool HasRightBorder)
{
    public string PlainText => string.Join("\n", Lines.Select(l => l.PlainText).Where(s => s.Length > 0));
    public string SingleLineText => string.Join(" ", Lines.Select(l => l.PlainText).Where(s => s.Length > 0));
}

public sealed record DetectedTable(
    double TopY,
    double BottomY,
    double LeftX,
    double RightX,
    double[] ColXs,
    double[] RowYs,
    TableCellData[,] Cells,
    bool IsVectorBordered,
    string BorderColorHex = "666666",
    double BorderThicknessPt = 0.6)
{
    public int RowCount => Cells.GetLength(0);
    public int ColCount => Cells.GetLength(1);
}

public enum TableSnipExtractionMode { Auto, Borderless, VectorGrid, ForceOcr }

public sealed record TableSnipOptions(
    TableSnipExtractionMode Mode = TableSnipExtractionMode.Auto,
    bool UseOcrForScanned = true,
    bool MergeWrappedRows = true,
    double RowToleranceScale = 1.0,
    int OcrDpi = 220,
    double[]? CustomColumnSplitsVisualX = null);

public sealed record TableSnipResult(
    List<string[]> Rows,
    bool[] NumericColumns,
    bool HasHeaderRow,
    int[,]? ColSpans,
    string Tsv,
    string HtmlFragment,
    string CfHtmlClipboard,
    int RowCount,
    int ColCount,
    bool UsedOcr,
    string DetectionMode,
    double VisualRegionLeft = 0,
    double VisualRegionRight = 0,
    double VisualRegionBottom = 0,
    double VisualRegionTop = 0,
    double[]? DetectedColumnSplitsX = null);

public abstract record PageBlock(double TopY, double BottomY);
public sealed record TablePageBlock(DetectedTable Table) : PageBlock(Table.TopY, Table.BottomY);
public sealed record LinePageBlock(VisualLine Line, string? BannerFillHex) : PageBlock(Line.Top, Line.Bottom);
public sealed record ImagePageBlock(PageEmbeddedImage Image) : PageBlock(Image.Top, Image.Bottom);

public static partial class PdfConverterService
{
    private static readonly string[] DateFormats =
    [
        "dd-MMM-yyyy", "d-MMM-yyyy", "dd MMM yyyy", "d MMM yyyy",
        "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy",
        "yyyy-MM-dd", "dd.MM.yyyy", "MMM dd, yyyy", "dd-MMM-yy", "dd/MM/yy", "dd-MM-yy"
    ];

    [GeneratedRegex(@"^(?:sub[\s\-]?total|grand\s+total|net\s+total|total)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TotalRowRegex();

    [GeneratedRegex(@"^grand\s+total\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GrandTotalRegex();

    [GeneratedRegex(@"^(?:total|net|sum|combined|variance|diff(?:erence)?|amount|value|taxable\s+value)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FormulaColHeaderRegex();

    [GeneratedRegex(@"^(?:\d{1,3}[\.\)]|\([a-zA-Z0-9]{1,3}\)|[a-zA-Z][\.\)]|[•●▪◦\-–—])\s*$", RegexOptions.Compiled)]
    private static partial Regex ListMarkerOnlyRegex();

    [GeneratedRegex(@"\b([A-Z]{1,3})(\d+)(?::([A-Z]{1,3})(\d+))?\b", RegexOptions.Compiled)]
    private static partial Regex CellRefOrRangeRegex();

    // =======================================================================
    // 0. Core Page Structural Analyzer: Vector Grids + Borderless Tables + Styled Lines
    // =======================================================================

    public static async Task<List<PageBlock>> AnalyzePageStructureAsync(
        PdfEngine engine,
        int pageIndex,
        bool useOcrForScanned,
        CancellationToken ct = default)
    {
        PdfPageSize sz = engine.PageSizes[pageIndex];
        PageVectorGraphics vectors;
        List<StyledTextSpan> spans;
        try
        {
            vectors = engine.GetPageVectorGraphics(pageIndex);
            spans = engine.GetStyledTextRuns(pageIndex, vectors);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Convert", $"Digital vector/text parse fallback on page {pageIndex + 1}", ex.Message);
            vectors = new PageVectorGraphics([], [], []);
            spans = [];
        }

        // Evaluate digital text quality before trusting it (catches broken /ToUnicode CMaps, PUA glyph floods & garbled OCR layers)
        bool brokenDigitalLayer = false;
        string? brokenReason = null;
        if (spans.Count > 0)
        {
            var rawJoin = new StringBuilder(spans.Count * 12);
            foreach (StyledTextSpan sp in spans)
            {
                rawJoin.Append(sp.Text);
                rawJoin.Append(' ');
            }
            TextQualityReport tq = TextQualitySanitizer.EvaluateTextQuality(rawJoin.ToString());
            if (tq.NeedsOcrFallback && useOcrForScanned)
            {
                brokenDigitalLayer = true;
                brokenReason = tq.Reason;
            }
            else
            {
                for (int i = 0; i < spans.Count; i++)
                {
                    string cleanTxt = TextQualitySanitizer.SanitizeSpanText(spans[i].Text);
                    if (!string.Equals(cleanTxt, spans[i].Text, StringComparison.Ordinal))
                        spans[i] = spans[i] with { Text = cleanTxt };
                }
                spans.RemoveAll(s => string.IsNullOrEmpty(s.Text));
            }
        }

        if (useOcrForScanned)
        {
            try
            {
                OcrPageResult? ocr = null;
                if (spans.Count == 0 || brokenDigitalLayer)
                {
                    if (DocumentOcrIndexService.TryGetPage(engine.ContentHash, pageIndex, PdfOcrService.DefaultLanguageTag, out IndexedOcrPage? cachedOcr) &&
                        cachedOcr is not null && !cachedOcr.IsDigitalOnly && !cachedOcr.IsHybrid && cachedOcr.Ocr.Words.Count > 0)
                    {
                        ocr = cachedOcr.Ocr;
                    }
                    else
                    {
                        ocr = await PdfOcrService.RecognizePageAsync(engine, pageIndex, languageTag: null, dpi: 300, ct).ConfigureAwait(false);
                    }
                    if (brokenDigitalLayer && ocr is not null && ocr.Words.Count > 0)
                    {
                        spans.Clear();
                        AppLogger.Action("Convert", $"Auto-OCR rescued page {pageIndex + 1} ({brokenReason}) -> {ocr.Words.Count} words");
                    }
                }
                else
                {
                    List<PdfRect> untextedImgs = await Task.Run(() => PdfOcrService.FindUntextedImageRegions(engine, pageIndex), ct).ConfigureAwait(false);
                    if (untextedImgs.Count > 0)
                        ocr = await PdfOcrService.RecognizeImageRegionsAsync(engine, pageIndex, untextedImgs, languageTag: null, dpi: 300, ct).ConfigureAwait(false);
                }

                if (ocr is not null && ocr.Words.Count > 0)
                {
                    PageCoordMap ocrMap = engine.GetPageCoordMap(pageIndex, ocr.ImageWidth, ocr.ImageHeight, 0);
                    spans.AddRange(MapOcrWordsToStyledSpans(ocr, sz, ocrMap));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn("Convert", $"OCR fallback failed on page {pageIndex + 1}", ex.Message);
                if (spans.Count == 0)
                {
                    spans.Add(new StyledTextSpan(36, 540, sz.HeightPt - 64, sz.HeightPt - 48,
                        $"[KoraKagaz Warning: Offline OCR failed on scanned Page {pageIndex + 1} ({ex.Message})]",
                        "Calibri", 10.5, true, true, false, "B91C1C"));
                }
            }
        }

        if (spans.Count == 0) return [];

        // Normalize coordinates to visual reading orientation when the page has intrinsic rotation (90/180/270)
        PageCoordMap pageVisualMap = engine.GetPageCoordMap(pageIndex, Math.Max(1.0, sz.WidthPt), Math.Max(1.0, sz.HeightPt), 0);
        if (pageVisualMap.IsValid && IsRotatedVisualMapping(pageVisualMap, sz))
        {
            spans = TransformSpansToVisualCoords(spans, pageVisualMap, sz.HeightPt);
            vectors = TransformVectorsToVisualCoords(vectors, pageVisualMap, sz.HeightPt);
        }

        var blocks = new List<PageBlock>();
        var consumedSpans = new HashSet<int>();

        // 1. Detect true vector-bordered tables (both H & V ruling lines)
        List<DetectedTable> vectorTables = DetectVectorTables(vectors, spans, consumedSpans);
        foreach (DetectedTable vt in vectorTables)
            blocks.Add(new TablePageBlock(vt));

        // 1b. Detect horizontal-ruled-only & shaded-row tables (bank statements, accounting ledgers, invoices without vertical lines)
        List<DetectedTable> hRuledTables = DetectHorizontalRuledTables(vectors, spans, consumedSpans);
        foreach (DetectedTable ht in hRuledTables)
            blocks.Add(new TablePageBlock(ht));

        // 2. Remaining spans (outside vector/ruled tables)
        var freeSpans = new List<StyledTextSpan>();
        for (int i = 0; i < spans.Count; i++)
        {
            if (!consumedSpans.Contains(i))
                freeSpans.Add(spans[i]);
        }

        // 2b. Multi-column prose reading-order detection (2+ distinct prose columns separated by a clean vertical gutter)
        var colCandidates = freeSpans
            .Where(s => (s.Right - s.Left) <= sz.WidthPt * 0.56)
            .Select(s => (s.Left, s.Right, s.Top, s.Bottom))
            .ToList();
        var detectedCols = DetectHorizontalColumns(colCandidates, sz.WidthPt);

        bool useMultiColumnProse = false;
        if (detectedCols.Count >= 2 && detectedCols.Count <= 3)
        {
            int proseCols = 0;
            foreach (var (cL, cR) in detectedCols)
            {
                var cSpans = freeSpans.Where(s => (s.Right - s.Left) <= sz.WidthPt * 0.56 && ((s.Left + s.Right) * 0.5) >= cL && ((s.Left + s.Right) * 0.5) < cR).ToList();
                var cLines = GroupSpansIntoVisualLines(cSpans);
                int multiWordProse = cLines.Count(ln =>
                {
                    string t = ln.PlainText.Trim();
                    return t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3 && !IsSummableNumeric(t);
                });
                if (multiWordProse >= 3) proseCols++;
            }
            useMultiColumnProse = proseCols >= 2;
        }

        if (useMultiColumnProse)
        {
            var wideSpans = freeSpans.Where(s => (s.Right - s.Left) > sz.WidthPt * 0.56).ToList();
            var colBandSpans = freeSpans.Where(s => (s.Right - s.Left) <= sz.WidthPt * 0.56).ToList();
            double colBandTop = colBandSpans.Max(s => s.Top);

            var topBlocks = new List<PageBlock>();
            var bottomBlocks = new List<PageBlock>();
            foreach (VisualLine wl in GroupSpansIntoVisualLines(wideSpans))
            {
                string? bf = FindCoveringFillHex(vectors.FillRects, wl.Left, wl.Right, wl.Bottom, wl.Top, minCoverage: 0.7);
                if (wl.Bottom >= colBandTop - 4.0) topBlocks.Add(new LinePageBlock(wl, bf));
                else bottomBlocks.Add(new LinePageBlock(wl, bf));
            }
            foreach (PageBlock tb in blocks)
            {
                if (tb.BottomY >= colBandTop - 4.0) topBlocks.Add(tb);
                else bottomBlocks.Add(tb);
            }
            topBlocks.Sort((a, b) => b.TopY.CompareTo(a.TopY));
            bottomBlocks.Sort((a, b) => b.TopY.CompareTo(a.TopY));

            var ordered = new List<PageBlock>(topBlocks);
            foreach (var (cL, cR) in detectedCols)
            {
                var cSpans = colBandSpans.Where(s => ((s.Left + s.Right) * 0.5) >= cL && ((s.Left + s.Right) * 0.5) < cR).ToList();
                foreach (VisualLine cl in GroupSpansIntoVisualLines(cSpans))
                {
                    string? bf = FindCoveringFillHex(vectors.FillRects, cl.Left, cl.Right, cl.Bottom, cl.Top, minCoverage: 0.7);
                    ordered.Add(new LinePageBlock(cl, bf));
                }
            }
            ordered.AddRange(bottomBlocks);
            return ordered;
        }

        List<VisualLine> freeLines = GroupSpansIntoVisualLines(freeSpans);

        // 3. Detect borderless financial tables among contiguous free lines (never misclassifying numbered/bulleted lists!)
        int li = 0;
        while (li < freeLines.Count)
        {
            if (TryConsumeBorderlessTable(freeLines, li, vectors.FillRects, out DetectedTable? bTable, out int consumedLines) && bTable is not null)
            {
                blocks.Add(new TablePageBlock(bTable));
                li += consumedLines;
            }
            else
            {
                VisualLine line = freeLines[li++];
                string? bannerFill = FindCoveringFillHex(vectors.FillRects, line.Left, line.Right, line.Bottom, line.Top, minCoverage: 0.7);
                blocks.Add(new LinePageBlock(line, bannerFill));
            }
        }

        // Order all blocks cleanly top-to-bottom in PDF Y coordinates
        blocks.Sort((a, b) => b.TopY.CompareTo(a.TopY));
        return blocks;
    }

    private static List<DetectedTable> DetectVectorTables(
        PageVectorGraphics vectors,
        List<StyledTextSpan> spans,
        HashSet<int> consumedSpans)
    {
        var tables = new List<DetectedTable>();
        if (vectors.HLines.Count < 2 || vectors.VLines.Count < 2) return tables;

        // Merge collinear segments FIRST so dense 5pt-row per-cell dividers join cleanly before length filtering
        var hSegs = MergeHorizontalSegments(vectors.HLines.ToList()).Where(h => (h.X2 - h.X1) >= 18.0).ToList();
        var vSegs = MergeVerticalSegments(vectors.VLines.ToList()).Where(v => (v.Y2 - v.Y1) >= 4.0).ToList();
        if (hSegs.Count < 2 || vSegs.Count < 2) return tables;

        // Connected components of intersecting H and V segments
        const double tol = 3.5;
        bool Intersects(VectorHLine h, VectorVLine v)
            => v.X >= h.X1 - tol && v.X <= h.X2 + tol && h.Y >= v.Y1 - tol && h.Y <= v.Y2 + tol;

        int hCount = hSegs.Count;
        int vCount = vSegs.Count;
        var visitedH = new bool[hCount];
        var visitedV = new bool[vCount];

        for (int startH = 0; startH < hCount; startH++)
        {
            if (visitedH[startH]) continue;
            var compH = new List<VectorHLine>();
            var compV = new List<VectorVLine>();
            var q = new Queue<(bool IsH, int Idx)>();
            visitedH[startH] = true;
            q.Enqueue((true, startH));

            while (q.Count > 0)
            {
                var (isH, idx) = q.Dequeue();
                if (isH)
                {
                    VectorHLine h = hSegs[idx];
                    compH.Add(h);
                    for (int vi = 0; vi < vCount; vi++)
                    {
                        if (!visitedV[vi] && Intersects(h, vSegs[vi]))
                        {
                            visitedV[vi] = true;
                            q.Enqueue((false, vi));
                        }
                    }
                }
                else
                {
                    VectorVLine v = vSegs[idx];
                    compV.Add(v);
                    for (int hi = 0; hi < hCount; hi++)
                    {
                        if (!visitedH[hi] && Intersects(hSegs[hi], v))
                        {
                            visitedH[hi] = true;
                            q.Enqueue((true, hi));
                        }
                    }
                }
            }

            if (compH.Count < 2 || compV.Count < 2) continue;

            double[] colXs = ClusterCoords(compV.Select(v => v.X).ToList(), tolerance: 2.2, descending: false);
            double[] rowYs = ClusterCoords(compH.Select(h => h.Y).ToList(), tolerance: 1.8, descending: true);
            if (colXs.Length < 3 || rowYs.Length < 3) continue; // At least 2x2 cells

            double tblL = colXs[0], tblR = colXs[^1], tblTop = rowYs[0], tblBot = rowYs[^1];
            if ((tblR - tblL) < 80.0 || (tblTop - tblBot) < 12.0) continue;

            // Collect spans inside table bounds
            var insideIndices = new List<int>();
            for (int si = 0; si < spans.Count; si++)
            {
                if (consumedSpans.Contains(si)) continue;
                StyledTextSpan sp = spans[si];
                double cx = (sp.Left + sp.Right) * 0.5;
                double cy = (sp.Bottom + sp.Top) * 0.5;
                if (cx >= tblL - 2.0 && cx <= tblR + 2.0 && cy >= tblBot - 2.0 && cy <= tblTop + 2.0)
                    insideIndices.Add(si);
            }
            if (insideIndices.Count == 0) continue;

            int rows = rowYs.Length - 1;
            int cols = colXs.Length - 1;

            bool HasVBorder(int colLineIdx, double yTop, double yBot)
            {
                double x = colXs[colLineIdx];
                double need = Math.Max(2.2, (yTop - yBot) * 0.48);
                foreach (VectorVLine v in compV)
                {
                    if (Math.Abs(v.X - x) <= 2.5)
                    {
                        double ov = Math.Min(v.Y2, yTop) - Math.Max(v.Y1, yBot);
                        if (ov >= need) return true;
                    }
                }
                return false;
            }

            bool HasHBorder(int rowLineIdx, double xLeft, double xRight)
            {
                double y = rowYs[rowLineIdx];
                double need = Math.Max(4.0, (xRight - xLeft) * 0.48);
                foreach (VectorHLine h in compH)
                {
                    if (Math.Abs(h.Y - y) <= 2.2)
                    {
                        double ov = Math.Min(h.X2, xRight) - Math.Max(h.X1, xLeft);
                        if (ov >= need) return true;
                    }
                }
                return false;
            }

            // Detect merged cells (colspan & rowspan) where internal grid lines are absent
            var visitedCell = new bool[rows, cols];
            var cellGrid = new TableCellData[rows, cols];

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (visitedCell[r, c]) continue;

                    int colSpan = 1;
                    while (c + colSpan < cols && !visitedCell[r, c + colSpan] &&
                           !HasVBorder(c + colSpan, rowYs[r], rowYs[r + 1]))
                    {
                        colSpan++;
                    }

                    int rowSpan = 1;
                    while (r + rowSpan < rows)
                    {
                        bool canMergeDown = true;
                        for (int cc = c; cc < c + colSpan; cc++)
                        {
                            if (visitedCell[r + rowSpan, cc] || HasHBorder(r + rowSpan, colXs[cc], colXs[cc + 1]))
                            {
                                canMergeDown = false;
                                break;
                            }
                        }
                        if (!canMergeDown) break;
                        rowSpan++;
                    }

                    double cl = colXs[c], cr = colXs[c + colSpan];
                    double ct = rowYs[r], cb = rowYs[r + rowSpan];

                    var cellSpans = new List<StyledTextSpan>();
                    foreach (int si in insideIndices)
                    {
                        StyledTextSpan sp = spans[si];
                        double cx = (sp.Left + sp.Right) * 0.5;
                        double cy = (sp.Bottom + sp.Top) * 0.5;
                        if (cx >= cl - 0.5 && cx <= cr + 0.5 && cy >= cb - 0.5 && cy <= ct + 0.5)
                            cellSpans.Add(sp);
                    }

                    List<VisualLine> cellLines = GroupSpansIntoVisualLines(cellSpans);
                    string? fillHex = FindCoveringFillHex(vectors.FillRects, cl, cr, cb, ct, minCoverage: 0.55);

                    bool topB = HasHBorder(r, cl, cr);
                    bool botB = HasHBorder(r + rowSpan, cl, cr);
                    bool leftB = HasVBorder(c, ct, cb);
                    bool rightB = HasVBorder(c + colSpan, ct, cb);

                    cellGrid[r, c] = new TableCellData(r, c, colSpan, rowSpan, false, cellLines, fillHex, topB, botB, leftB, rightB);
                    for (int rr = r; rr < r + rowSpan; rr++)
                    {
                        for (int cc = c; cc < c + colSpan; cc++)
                        {
                            visitedCell[rr, cc] = true;
                            if (rr != r || cc != c)
                                cellGrid[rr, cc] = new TableCellData(rr, cc, 1, 1, true, [], fillHex, topB, botB, leftB, rightB);
                        }
                    }
                }
            }

            foreach (int si in insideIndices) consumedSpans.Add(si);
            string detectedBorderHex = compH.Concat(compV.Select(v => new VectorHLine(0, 0, 0, v.Thickness, v.ColorHex)))
                .GroupBy(x => x.ColorHex, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? "333333";
            double detectedThick = compH.Count > 0 ? Math.Clamp(compH.Average(h => h.Thickness), 0.4, 2.0) : 0.6;
            tables.Add(new DetectedTable(tblTop, tblBot, tblL, tblR, colXs, rowYs, cellGrid, IsVectorBordered: true, detectedBorderHex, detectedThick));
        }

        return tables;
    }

    /// <summary>Detects horizontal-ruled-only and shaded-band tables (bank statements, accounting ledgers, invoices with no vertical borders) while preserving multi-line wrapped cells inside each row band.</summary>
    private static List<DetectedTable> DetectHorizontalRuledTables(
        PageVectorGraphics vectors,
        List<StyledTextSpan> spans,
        HashSet<int> consumedSpans)
    {
        var tables = new List<DetectedTable>();

        // Harvest horizontal ruling lines + top/bottom edges of wide shaded row/header bands
        var rawH = new List<VectorHLine>(vectors.HLines);
        foreach (VectorFillRect fr in vectors.FillRects)
        {
            double fw = fr.Right - fr.Left;
            double fh = fr.Top - fr.Bottom;
            if (fw >= 140.0 && fh >= 5.0 && fh <= 38.0)
            {
                rawH.Add(new VectorHLine(fr.Left, fr.Right, fr.Top, 0.5, fr.FillHex));
                rawH.Add(new VectorHLine(fr.Left, fr.Right, fr.Bottom, 0.5, fr.FillHex));
            }
        }
        if (rawH.Count < 3) return tables;

        var hSegs = MergeHorizontalSegments(rawH).Where(h => (h.X2 - h.X1) >= 120.0).ToList();
        if (hSegs.Count < 3) return tables;

        // Sort top-to-bottom and group contiguous horizontal rules with overlapping X footprint
        hSegs.Sort((a, b) => b.Y.CompareTo(a.Y));
        var groups = new List<List<VectorHLine>>();
        foreach (VectorHLine h in hSegs)
        {
            bool placed = false;
            for (int gi = groups.Count - 1; gi >= 0; gi--)
            {
                var g = groups[gi];
                VectorHLine last = g[^1];
                double dy = last.Y - h.Y;
                if (dy > 165.0) continue; // too far apart vertically
                double gMinX = g.Min(x => x.X1), gMaxX = g.Max(x => x.X2);
                double ovX = Math.Min(gMaxX, h.X2) - Math.Max(gMinX, h.X1);
                double minW = Math.Min(gMaxX - gMinX, h.X2 - h.X1);
                if (ovX >= minW * 0.65)
                {
                    g.Add(h);
                    placed = true;
                    break;
                }
            }
            if (!placed) groups.Add([h]);
        }

        foreach (var g in groups)
        {
            double[] rowYs = ClusterCoords(g.Select(h => h.Y).ToList(), tolerance: 2.2, descending: true);
            if (rowYs.Length < 3) continue; // need at least 2 row bands

            double tblL = g.Min(h => h.X1);
            double tblR = g.Max(h => h.X2);
            double tblTop = rowYs[0];
            double tblBot = rowYs[^1];
            if ((tblR - tblL) < 120.0 || (tblTop - tblBot) < 20.0) continue;

            // Collect unconsumed spans strictly inside this horizontal-ruled region
            var insideIndices = new List<int>();
            for (int si = 0; si < spans.Count; si++)
            {
                if (consumedSpans.Contains(si)) continue;
                StyledTextSpan sp = spans[si];
                double cx = (sp.Left + sp.Right) * 0.5;
                double cy = (sp.Bottom + sp.Top) * 0.5;
                if (cx >= tblL - 4.0 && cx <= tblR + 4.0 && cy >= tblBot - 1.5 && cy <= tblTop + 1.5)
                    insideIndices.Add(si);
            }
            if (insideIndices.Count < 4) continue;

            // Bucket spans into row bands and split each visual line into horizontal segments for column discovery
            int bandCount = rowYs.Length - 1;
            var bandSpanIndices = new List<int>[bandCount];
            var allLineRowIntervals = new List<List<(double L, double R)>>();
            int multiSegLines = 0;

            for (int r = 0; r < bandCount; r++)
            {
                bandSpanIndices[r] = [];
                double yt = rowYs[r], yb = rowYs[r + 1];
                if (yt - yb < 3.5) continue;

                var bandSpans = new List<StyledTextSpan>();
                foreach (int si in insideIndices)
                {
                    StyledTextSpan sp = spans[si];
                    double cy = (sp.Bottom + sp.Top) * 0.5;
                    if (cy >= yb - 0.8 && cy <= yt + 0.8)
                    {
                        bandSpanIndices[r].Add(si);
                        bandSpans.Add(sp);
                    }
                }
                if (bandSpans.Count == 0) continue;

                foreach (VisualLine vl in GroupSpansIntoVisualLines(bandSpans))
                {
                    var segs = SplitLineIntoColumnSegments(vl);
                    if (segs.Count >= 2)
                    {
                        multiSegLines++;
                        allLineRowIntervals.Add(segs.Select(sg => (sg.Min(s => s.Left), sg.Max(s => s.Right))).ToList());
                    }
                }
            }

            if (multiSegLines < 2 || allLineRowIntervals.Count < 2) continue;

            double minSpanX = Math.Min(tblL, allLineRowIntervals.SelectMany(x => x).Min(iv => iv.L));
            double maxSpanX = Math.Max(tblR, allLineRowIntervals.SelectMany(x => x).Max(iv => iv.R));
            double[] colXs = FindColumnBoundariesByHistogram(allLineRowIntervals, minSpanX, maxSpanX);
            int cols = colXs.Length - 1;
            if (cols < 2) continue;

            // Keep only non-empty row bands
            var activeBands = new List<(double Top, double Bot, List<int> Indices)>();
            for (int r = 0; r < bandCount; r++)
            {
                if (bandSpanIndices[r].Count > 0)
                    activeBands.Add((rowYs[r], rowYs[r + 1], bandSpanIndices[r]));
            }

            // Trim leading & trailing single-column page banners/subtitles/prose bands so they render as native
            // Word headings & paragraphs above/below the table instead of being absorbed into the table grid.
            bool IsMultiColumnBand(List<int> idxs)
            {
                var vlList = GroupSpansIntoVisualLines(idxs.Select(i => spans[i]).ToList());
                return vlList.Any(vl => SplitLineIntoColumnSegments(vl).Count >= 2);
            }
            while (activeBands.Count >= 3 && !IsMultiColumnBand(activeBands[0].Indices))
                activeBands.RemoveAt(0);
            while (activeBands.Count >= 3 && !IsMultiColumnBand(activeBands[^1].Indices))
            {
                string lastTxt = string.Join(" ", activeBands[^1].Indices.Select(i => spans[i].Text)).Trim();
                if (TotalRowRegex().IsMatch(lastTxt)) break;
                activeBands.RemoveAt(activeBands.Count - 1);
            }
            if (activeBands.Count < 2) continue;

            int rows = activeBands.Count;
            var outRowYs = new double[rows + 1];
            var cellGrid = new TableCellData[rows, cols];
            var colHits = new int[cols];

            for (int r = 0; r < rows; r++)
            {
                var (yt, yb, idxs) = activeBands[r];
                outRowYs[r] = yt;
                if (r == rows - 1) outRowYs[rows] = yb;

                var rowSpans = idxs.Select(i => spans[i]).ToList();
                var vLines = GroupSpansIntoVisualLines(rowSpans);
                string? rowFill = FindCoveringFillHex(vectors.FillRects, tblL, tblR, yb, yt, minCoverage: 0.55);

                // Full-width single-segment interior banner/note row (1 or more wrapped lines) -> clean full-row ColSpan
                bool allSingleSeg = vLines.Count >= 1 && vLines.All(vl => SplitLineIntoColumnSegments(vl).Count == 1);
                bool spansAcrossCols = vLines.Any(vl => (vl.Right - vl.Left) > (colXs[1] - colXs[0]) * 1.25);
                if (allSingleSeg && spansAcrossCols)
                {
                    cellGrid[r, 0] = new TableCellData(r, 0, cols, 1, false, vLines, rowFill, true, true, false, false);
                    for (int c = 1; c < cols; c++)
                        cellGrid[r, c] = new TableCellData(r, c, 1, 1, true, [], rowFill, true, true, false, false);
                    continue;
                }

                var colBuckets = new List<StyledTextSpan>[cols];
                for (int c = 0; c < cols; c++) colBuckets[c] = [];

                foreach (VisualLine vl in vLines)
                {
                    foreach (var seg in SplitLineIntoColumnSegments(vl))
                    {
                        double segL = seg.Min(s => s.Left);
                        double segR = seg.Max(s => s.Right);
                        double cx = (segL + segR) * 0.5;
                        int bestC = cols - 1;
                        // Prefer column containing segment center (or max horizontal overlap)
                        double bestOv = -1;
                        for (int c = 0; c < cols; c++)
                        {
                            double ov = Math.Min(segR, colXs[c + 1]) - Math.Max(segL, colXs[c]);
                            if (ov > bestOv) { bestOv = ov; bestC = c; }
                        }
                        if (bestOv <= 0)
                        {
                            for (int c = 0; c < cols; c++)
                                if (cx < colXs[c + 1]) { bestC = c; break; }
                        }
                        colBuckets[bestC].AddRange(seg);
                    }
                }

                for (int c = 0; c < cols; c++)
                {
                    if (colBuckets[c].Count > 0) colHits[c]++;
                    List<VisualLine> cellLines = GroupSpansIntoVisualLines(colBuckets[c]);
                    cellGrid[r, c] = new TableCellData(r, c, 1, 1, false, cellLines, rowFill, true, true, false, false);
                }
            }

            int activeCols = colHits.Count(h => h >= Math.Max(2, (int)Math.Ceiling(rows * 0.35)));
            if (activeCols < 2) continue;

            foreach (var band in activeBands)
                foreach (int si in band.Indices)
                    consumedSpans.Add(si);
            string borderHex = g.GroupBy(x => x.ColorHex, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault() ?? "999999";
            tables.Add(new DetectedTable(outRowYs[0], outRowYs[^1], colXs[0], colXs[^1], colXs, outRowYs, cellGrid, IsVectorBordered: true, borderHex, 0.5));
        }

        return tables;
    }

    private static List<VectorHLine> MergeHorizontalSegments(List<VectorHLine> raw)
    {
        if (raw.Count <= 1) return raw;
        raw.Sort((a, b) =>
        {
            int c = b.Y.CompareTo(a.Y);
            return c != 0 ? c : a.X1.CompareTo(b.X1);
        });
        // Group strictly sorted Y values into 1.2pt bands first, then merge overlapping X spans per band
        var merged = new List<VectorHLine>();
        int i = 0;
        while (i < raw.Count)
        {
            double bandY = raw[i].Y;
            int j = i + 1;
            while (j < raw.Count && Math.Abs(raw[j].Y - bandY) <= 1.2) j++;
            var band = raw.GetRange(i, j - i);
            band.Sort((a, b) => a.X1.CompareTo(b.X1));
            foreach (VectorHLine h in band)
            {
                if (merged.Count > 0 && Math.Abs(merged[^1].Y - h.Y) <= 1.2 && h.X1 <= merged[^1].X2 + 3.0)
                {
                    VectorHLine prev = merged[^1];
                    merged[^1] = new VectorHLine(Math.Min(prev.X1, h.X1), Math.Max(prev.X2, h.X2), (prev.Y + h.Y) * 0.5, Math.Max(prev.Thickness, h.Thickness), prev.ColorHex);
                }
                else
                {
                    merged.Add(h);
                }
            }
            i = j;
        }
        return merged;
    }

    private static List<VectorVLine> MergeVerticalSegments(List<VectorVLine> raw)
    {
        if (raw.Count <= 1) return raw;
        raw.Sort((a, b) =>
        {
            int c = a.X.CompareTo(b.X);
            return c != 0 ? c : a.Y1.CompareTo(b.Y1);
        });
        // Group strictly sorted X values into 1.5pt bands first, then merge contiguous Y spans per column
        var merged = new List<VectorVLine>();
        int i = 0;
        while (i < raw.Count)
        {
            double bandX = raw[i].X;
            int j = i + 1;
            while (j < raw.Count && Math.Abs(raw[j].X - bandX) <= 1.5) j++;
            var band = raw.GetRange(i, j - i);
            band.Sort((a, b) => a.Y1.CompareTo(b.Y1));
            foreach (VectorVLine v in band)
            {
                if (merged.Count > 0 && Math.Abs(merged[^1].X - v.X) <= 1.5 && v.Y1 <= merged[^1].Y2 + 3.0)
                {
                    VectorVLine prev = merged[^1];
                    merged[^1] = new VectorVLine((prev.X + v.X) * 0.5, Math.Min(prev.Y1, v.Y1), Math.Max(prev.Y2, v.Y2), Math.Max(prev.Thickness, v.Thickness), prev.ColorHex);
                }
                else
                {
                    merged.Add(v);
                }
            }
            i = j;
        }
        return merged;
    }

    private static double[] ClusterCoords(List<double> values, double tolerance, bool descending)
    {
        if (values.Count == 0) return [];
        values.Sort();
        var clusters = new List<(double Sum, int Count)>();
        foreach (double v in values)
        {
            if (clusters.Count == 0 || v - (clusters[^1].Sum / clusters[^1].Count) > tolerance)
                clusters.Add((v, 1));
            else
                clusters[^1] = (clusters[^1].Sum + v, clusters[^1].Count + 1);
        }
        double[] means = clusters.Select(c => c.Sum / c.Count).ToArray();
        if (descending) Array.Reverse(means);
        return means;
    }

    private static List<VisualLine> GroupSpansIntoVisualLines(List<StyledTextSpan> spans, double rowTolScale = 1.0)
    {
        if (spans.Count == 0) return [];
        double scale = Math.Clamp(rowTolScale, 0.4, 2.5);
        var sorted = spans.OrderByDescending(s => s.EffectiveBaselineY).ThenBy(s => s.Left).ToList();
        var buckets = new List<(double BaseSum, int Count, List<StyledTextSpan> Spans)>();

        foreach (StyledTextSpan sp in sorted)
        {
            double spBase = sp.EffectiveBaselineY;
            double spH = Math.Max(4.0, sp.Top - sp.Bottom);
            int bestIdx = -1;
            double bestDist = double.MaxValue;

            for (int r = buckets.Count - 1; r >= Math.Max(0, buckets.Count - 6); r--)
            {
                double meanBase = buckets[r].BaseSum / buckets[r].Count;
                StyledTextSpan refSp = buckets[r].Spans[0];
                double refFont = Math.Max(sp.FontSizePt, refSp.FontSizePt);
                double baseDiff = Math.Abs(spBase - meanBase);

                bool baseMatch = baseDiff <= Math.Max(refFont * 0.34, 3.0) * scale;

                double bTop = buckets[r].Spans.Max(x => x.Top);
                double bBot = buckets[r].Spans.Min(x => x.Bottom);
                double overlap = Math.Min(bTop, sp.Top) - Math.Max(bBot, sp.Bottom);
                double minH = Math.Max(1.0, Math.Min(bTop - bBot, spH));
                bool overlapMatch = (overlap / minH >= 0.50) && baseDiff <= Math.Max(refFont * 0.60, 5.2) * scale;

                if ((baseMatch || overlapMatch) && baseDiff < bestDist)
                {
                    bestDist = baseDiff;
                    bestIdx = r;
                }
            }

            if (bestIdx >= 0)
            {
                var b = buckets[bestIdx];
                b.Spans.Add(sp);
                buckets[bestIdx] = (b.BaseSum + spBase, b.Count + 1, b.Spans);
            }
            else
            {
                buckets.Add((spBase, 1, [sp]));
            }
        }

        var lines = new List<VisualLine>(buckets.Count);
        foreach (var (_, _, b) in buckets)
        {
            b.Sort((a, c) => a.Left.CompareTo(c.Left));
            lines.Add(new VisualLine(b.Min(s => s.Left), b.Max(s => s.Right), b.Min(s => s.Bottom), b.Max(s => s.Top), b));
        }
        lines.Sort((a, b) =>
        {
            double aBase = a.Runs.Average(r => r.EffectiveBaselineY);
            double bBase = b.Runs.Average(r => r.EffectiveBaselineY);
            return bBase.CompareTo(aBase);
        });
        return lines;
    }

    /// <summary>Splits a single VisualLine into horizontal column segments separated by wide column gaps (>=14pt), while keeping inline style runs grouped inside each cell!</summary>
    private static List<List<StyledTextSpan>> SplitLineIntoColumnSegments(VisualLine line)
    {
        var segs = new List<List<StyledTextSpan>>();
        if (line.Runs.Count == 0) return segs;

        double minFs = line.Runs.Min(r => r.FontSizePt);
        double colGap = Math.Max(minFs * 1.45, 7.0);
        var cur = new List<StyledTextSpan> { line.Runs[0] };
        double curR = line.Runs[0].Right;

        for (int i = 1; i < line.Runs.Count; i++)
        {
            StyledTextSpan sp = line.Runs[i];
            if (sp.Left - curR > colGap)
            {
                segs.Add(cur);
                cur = [sp];
                curR = sp.Right;
            }
            else
            {
                cur.Add(sp);
                curR = Math.Max(curR, sp.Right);
            }
        }
        segs.Add(cur);
        return segs;
    }

    private static bool LineIsTableCandidate(VisualLine line)
    {
        var segs = SplitLineIntoColumnSegments(line);
        if (segs.Count < 2) return false;

        // Guard: a numbered or bulleted list item ("1.   The assessee...") is a PARAGRAPH, NEVER a 2-column table!
        if (segs.Count == 2)
        {
            string firstSeg = VisualLine.JoinRunsText(segs[0]);
            if (ListMarkerOnlyRegex().IsMatch(firstSeg))
                return false;
        }
        return true;
    }

    private static bool TryConsumeBorderlessTable(
        List<VisualLine> lines,
        int startIndex,
        List<VectorFillRect> fillRects,
        out DetectedTable? table,
        out int consumedLines)
    {
        table = null;
        consumedLines = 0;
        if (!LineIsTableCandidate(lines[startIndex])) return false;

        // Collect contiguous table lines, bridging single-segment wrapped continuation lines (e.g. bank narrations)
        var rawLines = new List<(VisualLine Line, bool IsContinuation)>();
        int idx = startIndex;
        int candidateCount = 0;
        while (idx < lines.Count)
        {
            VisualLine cur = lines[idx];
            if (idx > startIndex)
            {
                double gap = lines[idx - 1].Bottom - cur.Top;
                if (gap > Math.Max(lines[idx - 1].Height * 2.8, 32.0)) break;
            }

            if (LineIsTableCandidate(cur))
            {
                rawLines.Add((cur, false));
                candidateCount++;
                idx++;
                continue;
            }

            // Bridge a wrapped 1-segment continuation line if tight vertically AND followed by another table row
            if (rawLines.Count > 0 && idx + 1 < lines.Count && LineIsTableCandidate(lines[idx + 1]))
            {
                double gap = lines[idx - 1].Bottom - cur.Top;
                double prevWidth = Math.Max(1.0, lines[idx - 1].Right - lines[idx - 1].Left);
                bool tightWrapped = gap <= Math.Max(lines[idx - 1].Height * 1.55, 16.0)
                                 && (cur.Right - cur.Left) <= prevWidth * 0.62;
                if (tightWrapped)
                {
                    rawLines.Add((cur, true));
                    idx++;
                    continue;
                }
            }
            break;
        }

        if (candidateCount < 2) return false;

        var candidateRowIntervals = new List<List<(double L, double R)>>();
        foreach (var (ln, isCont) in rawLines)
        {
            if (isCont) continue;
            var segs = SplitLineIntoColumnSegments(ln);
            candidateRowIntervals.Add(segs.Select(sg => (sg.Min(s => s.Left), sg.Max(s => s.Right))).ToList());
        }

        double minX = rawLines.Min(x => x.Line.Left);
        double maxX = rawLines.Max(x => x.Line.Right);
        double[] colBounds = FindColumnBoundariesByHistogram(candidateRowIntervals, minX, maxX);
        int colCount = colBounds.Length - 1;
        if (colCount < 2) return false;

        // Collapse continuation lines into their preceding logical row!
        var logicalRows = new List<List<VisualLine>>();
        foreach (var (ln, isCont) in rawLines)
        {
            if (isCont && logicalRows.Count > 0)
                logicalRows[^1].Add(ln);
            else
                logicalRows.Add([ln]);
        }

        int rowCount = logicalRows.Count;
        var colHits = new int[colCount];
        var cellGrid = new TableCellData[rowCount, colCount];
        var rowYs = new double[rowCount + 1];

        for (int r = 0; r < rowCount; r++)
        {
            List<VisualLine> rLines = logicalRows[r];
            double rTop = rLines.Max(l => l.Top);
            double rBot = rLines.Min(l => l.Bottom);
            rowYs[r] = rTop + 2.0;
            if (r == rowCount - 1) rowYs[rowCount] = rBot - 2.0;

            var bucketRuns = new List<StyledTextSpan>[colCount];
            for (int c = 0; c < colCount; c++) bucketRuns[c] = [];

            foreach (VisualLine ln in rLines)
            {
                foreach (var seg in SplitLineIntoColumnSegments(ln))
                {
                    double segL = seg.Min(s => s.Left);
                    double segR = seg.Max(s => s.Right);
                    double cx = (segL + segR) * 0.5;
                    int bestC = colCount - 1;
                    double bestOv = -1;
                    for (int c = 0; c < colCount; c++)
                    {
                        double ov = Math.Min(segR, colBounds[c + 1]) - Math.Max(segL, colBounds[c]);
                        if (ov > bestOv) { bestOv = ov; bestC = c; }
                    }
                    if (bestOv <= 0)
                    {
                        for (int c = 0; c < colCount; c++)
                            if (cx < colBounds[c + 1]) { bestC = c; break; }
                    }
                    bucketRuns[bestC].AddRange(seg);
                }
            }

            string? rowFill = FindCoveringFillHex(fillRects, minX, maxX, rBot, rTop, minCoverage: 0.55);

            for (int c = 0; c < colCount; c++)
            {
                if (bucketRuns[c].Count > 0) colHits[c]++;
                List<VisualLine> cellLines = GroupSpansIntoVisualLines(bucketRuns[c]);
                cellGrid[r, c] = new TableCellData(r, c, 1, 1, false, cellLines, rowFill, true, true, true, true);
            }
        }

        int activeCols = colHits.Count(h => h >= Math.Max(2, (int)Math.Ceiling(rowCount * 0.45)));
        if (activeCols < 2) return false;

        table = new DetectedTable(rowYs[0], rowYs[^1], colBounds[0], colBounds[^1], colBounds, rowYs, cellGrid, IsVectorBordered: false);
        consumedLines = idx - startIndex;
        return true;
    }

    /// <summary>1pt-resolution X occupancy histogram column finder: immune to 1-2 overflowing narration/banner rows collapsing adjacent columns.</summary>
    private static double[] FindColumnBoundariesByHistogram(List<List<(double L, double R)>> rowIntervals, double minX, double maxX)
    {
        if (rowIntervals.Count == 0 || maxX <= minX + 10.0) return [minX, maxX];

        int x0 = (int)Math.Floor(minX);
        int width = Math.Clamp((int)Math.Ceiling(maxX) - x0 + 2, 12, 4096);
        var occ = new int[width];

        foreach (var row in rowIntervals)
        {
            var rowMarked = new bool[width];
            foreach (var (l, r) in row)
            {
                int a = Math.Clamp((int)Math.Floor(l) - x0, 0, width - 1);
                int b = Math.Clamp((int)Math.Ceiling(r) - x0, 0, width - 1);
                for (int x = a; x <= b; x++)
                    rowMarked[x] = true;
            }
            for (int x = 0; x < width; x++)
                if (rowMarked[x]) occ[x]++;
        }

        int rowCount = rowIntervals.Count;
        // Allow up to ~12% overflowing rows (at least 1 row when >=8 rows) to cross a valley without merging columns!
        int maxValleyOcc = rowCount >= 8 ? Math.Max(1, (int)Math.Floor(rowCount * 0.12)) : 0;

        int firstInk = 0;
        while (firstInk < width && occ[firstInk] <= maxValleyOcc) firstInk++;
        int lastInk = width - 1;
        while (lastInk > firstInk && occ[lastInk] <= maxValleyOcc) lastInk--;

        var bounds = new List<double> { Math.Max(0, minX - 2.0) };
        int pos = firstInk;
        while (pos < lastInk)
        {
            if (occ[pos] <= maxValleyOcc)
            {
                int vStart = pos;
                int bestX = pos;
                int minO = occ[pos];
                while (pos < lastInk && occ[pos] <= maxValleyOcc)
                {
                    if (occ[pos] < minO) { minO = occ[pos]; bestX = pos; }
                    pos++;
                }
                int vEnd = pos - 1;
                int vWidth = vEnd - vStart + 1;
                if (vWidth >= 2)
                {
                    // Use center of minimum-occupancy core inside the valley
                    int coreStart = vStart, coreEnd = vEnd;
                    while (coreStart < vEnd && occ[coreStart] > minO) coreStart++;
                    while (coreEnd > coreStart && occ[coreEnd] > minO) coreEnd--;
                    double splitX = x0 + (coreStart + coreEnd) * 0.5 + 0.5;
                    if (splitX - bounds[^1] >= 10.0 && (maxX - splitX) >= 8.0)
                        bounds.Add(splitX);
                }
            }
            else
            {
                pos++;
            }
        }
        bounds.Add(maxX + 4.0);
        return [.. bounds];
    }

    private static string? FindCoveringFillHex(List<VectorFillRect> rects, double l, double r, double b, double t, double minCoverage)
    {
        double area = Math.Max(1.0, (r - l) * (t - b));
        foreach (VectorFillRect fr in rects)
        {
            double ovW = Math.Min(r, fr.Right) - Math.Max(l, fr.Left);
            double ovH = Math.Min(t, fr.Top) - Math.Max(b, fr.Bottom);
            if (ovW > 0 && ovH > 0 && (ovW * ovH) / area >= minCoverage)
                return fr.FillHex;
        }
        return null;
    }

    // =======================================================================
    // 1. High-Fidelity PDF to Word (.docx) — Exact Fonts, Inline Runs, Reflowed
    //    Paragraphs, Numbered Lists, Real Vector-Bordered Tables & Merged Cells
    // =======================================================================

    public static async Task ExportToWordAsync(
        byte[] pdfBytes,
        string? password,
        string outputDocxPath,
        IReadOnlyList<int> pageIndices,
        bool useOcrForScanned,
        WordTableStyle tableStyle = WordTableStyle.MatchOriginalPdf,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0)
            throw new InvalidOperationException("No PDF pages provided for Word export.");

        var sw = Stopwatch.StartNew();
        string? outDir = Path.GetDirectoryName(outputDocxPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string tmpDocx = $"{outputDocxPath}.{Guid.NewGuid():N}.tmp";
        try
        {
        using (var engine = PdfEngine.OpenBytes(pdfBytes, "word_src.pdf", "word_src.pdf", password))
        using (WordprocessingDocument doc = WordprocessingDocument.Create(tmpDocx, WordprocessingDocumentType.Document))
        {
        MainDocumentPart mainPart = doc.AddMainDocumentPart();
        var body = new W.Body();
        mainPart.Document = new W.Document(body);

        int firstValidPage = pageIndices.FirstOrDefault(p => p >= 0 && p < engine.PageCount, -1);
        double firstW = firstValidPage >= 0 ? engine.PageSizes[firstValidPage].WidthPt : 595.0;
        double firstH = firstValidPage >= 0 ? engine.PageSizes[firstValidPage].HeightPt : 842.0;
        double measuredMarginL = 54.0, measuredMarginR = 54.0, measuredMarginT = 48.0, measuredMarginB = 48.0;
        uint nextDocPrId = 1;

        for (int idx = 0; idx < pageIndices.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[idx];
            if (p < 0 || p >= engine.PageCount) continue;

            progress?.Report($"Converting page {p + 1} to Word ({idx + 1}/{pageIndices.Count})...");
            PdfPageSize pageSize = engine.PageSizes[p];
            List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);

            // Include real embedded images (logos, charts, signatures, diagrams — skip full-page scan backdrop when text/OCR exists)
            List<PageEmbeddedImage> pageImages = engine.GetPageEmbeddedImages(p, skipFullPageBackdrop: blocks.Count > 0);
            foreach (PageEmbeddedImage img in pageImages.OrderByDescending(i => i.Top))
            {
                int insIdx = blocks.FindIndex(b => b.TopY < img.Top);
                if (insIdx < 0) blocks.Add(new ImagePageBlock(img));
                else blocks.Insert(insIdx, new ImagePageBlock(img));
            }

            if (idx > 0)
                body.Append(new W.Paragraph(new W.Run(new W.Break { Type = W.BreakValues.Page })));

            if (blocks.Count == 0)
            {
                body.Append(CreateSimpleWordParagraph($"[Page {p + 1} — no text detected]", "Calibri", 9.0, false, false, "777777", W.JustificationValues.Left, 60));
                continue;
            }

            // Compute actual page content bounds for accurate margins & indentation!
            double pageMinL = blocks.Min(b => b switch { TablePageBlock tb => tb.Table.LeftX, LinePageBlock lb => lb.Line.Left, ImagePageBlock ib => ib.Image.Left, _ => 54.0 });
            double pageMaxR = blocks.Max(b => b switch { TablePageBlock tb => tb.Table.RightX, LinePageBlock lb => lb.Line.Right, ImagePageBlock ib => ib.Image.Right, _ => pageSize.WidthPt - 54.0 });
            double pageMaxT = blocks.Max(b => b.TopY);
            double pageMinB = blocks.Min(b => b.BottomY);

            if (idx == 0)
            {
                measuredMarginL = Math.Clamp(pageMinL, 28.0, 90.0);
                measuredMarginR = Math.Clamp(pageSize.WidthPt - pageMaxR, 28.0, 90.0);
                measuredMarginT = Math.Clamp(pageSize.HeightPt - pageMaxT, 28.0, 84.0);
                measuredMarginB = Math.Clamp(pageMinB, 28.0, 84.0);
            }

            double printableWidthPt = Math.Max(360.0, pageSize.WidthPt - measuredMarginL - measuredMarginR);
            int printableWidthTwips = (int)Math.Round(printableWidthPt * 20.0);

            double medianLineGap = ComputeMedianBlockGap(blocks);
            double prevBottomY = blocks[0].TopY;

            int bi = 0;
            while (bi < blocks.Count)
            {
                if (blocks[bi] is ImagePageBlock ib)
                {
                    int beforeSpace = bi == 0 ? 0 : ComputeBeforeSpacingTwips(prevBottomY, ib.TopY, medianLineGap);
                    body.Append(BuildWordImageParagraph(mainPart, ib.Image, printableWidthPt, pageMinL, pageMaxR, beforeSpace, nextDocPrId++));
                    prevBottomY = ib.BottomY;
                    bi++;
                    continue;
                }

                if (blocks[bi] is TablePageBlock tb)
                {
                    int beforeSpace = bi == 0 ? 0 : ComputeBeforeSpacingTwips(prevBottomY, tb.TopY, medianLineGap);
                    if (beforeSpace >= 120)
                        body.Append(new W.Paragraph(new W.ParagraphProperties(new W.SpacingBetweenLines { Before = Math.Min(beforeSpace, 360).ToString(CultureInfo.InvariantCulture), After = "0" })));

                    body.Append(BuildHighFidelityWordTable(tb.Table, printableWidthTwips, tableStyle));
                    prevBottomY = tb.BottomY;
                    bi++;
                    continue;
                }

                // Group consecutive free lines that form a single wrapped paragraph (preserves natural Word editing & inline bold/italic/font!)
                var paraLines = new List<LinePageBlock> { (LinePageBlock)blocks[bi++] };
                while (bi < blocks.Count && blocks[bi] is LinePageBlock nextLb && CanReflowIntoParagraph(paraLines[^1], nextLb, pageMinL, pageMaxR, medianLineGap))
                {
                    paraLines.Add(nextLb);
                    bi++;
                }

                int beforeTwips = (bi - paraLines.Count) == 0 ? 0 : ComputeBeforeSpacingTwips(prevBottomY, paraLines[0].TopY, medianLineGap);
                prevBottomY = paraLines[^1].BottomY;

                body.Append(BuildReflowedWordParagraph(paraLines, pageMinL, pageMaxR, beforeTwips));
            }
        }

        // Strict CT_SectPr order: pgSz -> pgMar
        bool isLandscape = firstW > firstH;
        body.Append(new W.SectionProperties(
            new W.PageSize
            {
                Width = (uint)Math.Round(firstW * 20.0),
                Height = (uint)Math.Round(firstH * 20.0),
                Orient = isLandscape ? W.PageOrientationValues.Landscape : W.PageOrientationValues.Portrait
            },
            new W.PageMargin
            {
                Top = (int)Math.Round(measuredMarginT * 20.0),
                Bottom = (int)Math.Round(measuredMarginB * 20.0),
                Left = (uint)Math.Round(measuredMarginL * 20.0),
                Right = (uint)Math.Round(measuredMarginR * 20.0),
                Header = 360U,
                Footer = 360U,
                Gutter = 0U
            }));

        mainPart.Document.Save();
        }
        File.Move(tmpDocx, outputDocxPath, overwrite: true);
        AppLogger.Action("Convert", $"Exported {pageIndices.Count} page(s) to high-fidelity Word '{outputDocxPath}' in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            if (File.Exists(tmpDocx)) { try { File.Delete(tmpDocx); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }

    internal static bool CanReflowIntoParagraph(LinePageBlock prev, LinePageBlock next, double pageMinL, double pageMaxR, double medianLineGap)
    {
        if (prev.BannerFillHex is not null || next.BannerFillHex is not null) return false;
        if (prev.Line.Runs.Count == 0 || next.Line.Runs.Count == 0) return false;

        double lineH = Math.Max(prev.Line.Height, next.Line.Height);
        double gap = prev.Line.Bottom - next.Line.Top;
        // Stop merging across paragraph breaks (typically 1.6x–2.5x normal wrapped line spacing)
        double maxWrapGap = Math.Clamp(Math.Max(medianLineGap * 1.45, lineH * 0.48), 5.0, lineH * 0.95);
        if (gap < -2.0 || gap > maxWrapGap) return false;

        // Don't merge into a new numbered/bulleted item or standalone bold heading/label
        string nextText = next.Line.PlainText.Trim();
        if (nextText.Length > 0 && ListMarkerOnlyRegex().IsMatch(nextText.Split(' ')[0])) return false;
        if (!prev.Line.Runs[^1].IsBold && next.Line.Runs.All(r => r.IsBold)) return false;

        double prevSize = prev.Line.Runs[0].FontSizePt;
        double nextSize = next.Line.Runs[0].FontSizePt;
        if (Math.Abs(prevSize - nextSize) > 1.2) return false;

        // Previous line must extend reasonably across the printable width (not a short title/address line)
        double textSpan = Math.Max(120.0, pageMaxR - pageMinL);
        double prevCoverage = (prev.Line.Right - pageMinL) / textSpan;
        if (prevCoverage < 0.72) return false;

        // Next line left edge should align near the paragraph's left margin (or hanging indent)
        if (Math.Abs(next.Line.Left - prev.Line.Left) > 48.0) return false;
        return true;
    }

    private static W.Paragraph BuildReflowedWordParagraph(List<LinePageBlock> paraLines, double pageMinL, double pageMaxR, int beforeTwips)
    {
        LinePageBlock first = paraLines[0];
        bool isDarkBanner = first.BannerFillHex is not null && IsDarkHex(first.BannerFillHex);
        string? shadeFill = first.BannerFillHex;
        if (shadeFill is null && first.Line.Runs.All(r => IsNearWhiteHex(r.ColorHex)))
        {
            isDarkBanner = true;
            shadeFill = "1F3864";
        }

        W.JustificationValues align;
        if (paraLines.Count >= 2 && IsJustifiedParagraph(paraLines, pageMaxR))
            align = W.JustificationValues.Both;
        else
            align = DetectLineAlignment(first.Line, pageMinL, pageMaxR);

        // Preserve left & hanging indentation for BOTH Left and Justified paragraphs (quantized to 36 twips to kill glyph-box jitter)
        static int SnapIndent(double pt) => Math.Max(0, (int)Math.Round((pt * 20.0) / 36.0) * 36);
        bool keepLeftIndent = align == W.JustificationValues.Left || align == W.JustificationValues.Both;
        int firstLineIndentTwips = keepLeftIndent ? SnapIndent(first.Line.Left - pageMinL) : 0;
        int hangingTwips = 0;
        int bodyLeftTwips = firstLineIndentTwips;
        if (keepLeftIndent && paraLines.Count >= 2)
        {
            double hangPt = paraLines[1].Line.Left - first.Line.Left;
            if (hangPt >= 5.0 && hangPt <= 48.0)
            {
                bodyLeftTwips = SnapIndent(paraLines[1].Line.Left - pageMinL);
                hangingTwips = Math.Max(0, bodyLeftTwips - firstLineIndentTwips);
            }
        }

        // Strict CT_PPr sequence: shd -> spacing -> ind -> jc
        var pPr = new W.ParagraphProperties();
        if (shadeFill is not null)
            pPr.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = shadeFill });

        pPr.Append(new W.SpacingBetweenLines
        {
            Before = Math.Max(0, beforeTwips).ToString(CultureInfo.InvariantCulture),
            After = isDarkBanner ? "100" : "60",
            Line = isDarkBanner ? "260" : "250"
        });

        if (isDarkBanner)
            pPr.Append(new W.Indentation { Left = "120", Right = "120" });
        else if (hangingTwips >= 72)
            pPr.Append(new W.Indentation { Left = bodyLeftTwips.ToString(CultureInfo.InvariantCulture), Hanging = hangingTwips.ToString(CultureInfo.InvariantCulture) });
        else if (firstLineIndentTwips >= 72)
            pPr.Append(new W.Indentation { Left = firstLineIndentTwips.ToString(CultureInfo.InvariantCulture) });

        pPr.Append(new W.Justification { Val = align });

        var para = new W.Paragraph(pPr);
        for (int li = 0; li < paraLines.Count; li++)
        {
            VisualLine line = paraLines[li].Line;
            if (li > 0 && line.Runs.Count > 0)
            {
                // Insert clean space joining wrapped lines inside the paragraph
                StyledTextSpan prevLast = paraLines[li - 1].Line.Runs[^1];
                if (!prevLast.Text.EndsWith('-'))
                    para.Append(CreateWordRun(" ", prevLast, isDarkBanner));
            }
            AppendVisualLineRuns(para, line.Runs, isDarkBanner);
        }
        return para;
    }

    private static void AppendVisualLineRuns(W.Paragraph para, List<StyledTextSpan> runs, bool allowWhiteText)
    {
        for (int i = 0; i < runs.Count; i++)
        {
            StyledTextSpan r = runs[i];
            string prefix = string.Empty;
            if (i > 0)
            {
                double gap = r.Left - runs[i - 1].Right;
                double spThresh = Math.Max(r.FontSizePt * 0.16, 1.4);
                if (gap > spThresh && !runs[i - 1].Text.EndsWith(' ') && !r.Text.StartsWith(' '))
                    prefix = " ";
            }
            para.Append(CreateWordRun(prefix + r.Text, r, allowWhiteText));
        }
    }

    private static W.Run CreateWordRun(string text, StyledTextSpan style, bool allowWhiteText)
    {
        string safeColor = (!allowWhiteText && IsNearWhiteHex(style.ColorHex)) ? "1F1F1F" : style.ColorHex;
        string font = string.IsNullOrWhiteSpace(style.FontName) ? "Calibri" : style.FontName;
        double pt = Math.Clamp(style.FontSizePt, 7.0, 28.0);

        // Strict CT_RPr sequence: rFonts -> b -> i -> color -> sz -> u
        var rPr = new W.RunProperties();
        rPr.Append(new W.RunFonts { Ascii = font, HighAnsi = font, ComplexScript = font });
        if (style.IsBold) rPr.Append(new W.Bold());
        if (style.IsItalic) rPr.Append(new W.Italic());
        rPr.Append(new W.Color { Val = safeColor });
        rPr.Append(new W.FontSize { Val = ((int)Math.Round(pt * 2.0)).ToString(CultureInfo.InvariantCulture) });
        if (style.IsUnderline) rPr.Append(new W.Underline { Val = W.UnderlineValues.Single });

        return new W.Run(rPr, new W.Text(SanitizeXml(text)) { Space = SpaceProcessingModeValues.Preserve });
    }

    private static W.Paragraph CreateSimpleWordParagraph(string text, string font, double pt, bool bold, bool italic, string colorHex, W.JustificationValues align, int beforeTwips)
    {
        var pPr = new W.ParagraphProperties(
            new W.SpacingBetweenLines { Before = beforeTwips.ToString(CultureInfo.InvariantCulture), After = "60", Line = "240" },
            new W.Justification { Val = align });
        var dummy = new StyledTextSpan(0, 10, 0, 10, text, font, pt, bold, italic, false, colorHex);
        return new W.Paragraph(pPr, CreateWordRun(text, dummy, allowWhiteText: false));
    }

    /// <summary>Embeds a native PNG image into Word using strict ECMA-376 DrawingML (0 OpenXmlValidator errors).</summary>
    private static W.Paragraph BuildWordImageParagraph(
        MainDocumentPart mainPart,
        PageEmbeddedImage img,
        double printableWidthPt,
        double pageMinL,
        double pageMaxR,
        int beforeTwips,
        uint docPrId)
    {
        ImagePart imgPart = mainPart.AddImagePart(ImagePartType.Png);
        using (var ms = new MemoryStream(img.PngBytes))
            imgPart.FeedData(ms);
        string relId = mainPart.GetIdOfPart(imgPart);

        double wPt = Math.Max(16.0, img.Right - img.Left);
        double hPt = Math.Max(16.0, img.Top - img.Bottom);
        double maxW = Math.Max(120.0, printableWidthPt);
        double maxH = 480.0; // 6.67 in max so image fits cleanly on a Word page
        double scale = Math.Min(1.0, Math.Min(maxW / wPt, maxH / hPt));
        long cx = (long)Math.Round(wPt * scale * 12700.0); // 1 pt = 12,700 EMUs
        long cy = (long)Math.Round(hPt * scale * 12700.0);

        double centerDist = Math.Abs(((img.Left + img.Right) * 0.5) - ((pageMinL + pageMaxR) * 0.5));
        W.JustificationValues align = centerDist <= 28.0 ? W.JustificationValues.Center
            : (pageMaxR - img.Right) < 18.0 && (img.Left - pageMinL) > 80.0 ? W.JustificationValues.Right
            : W.JustificationValues.Left;

        var drawing = new W.Drawing(
            new DW.Inline(
                new DW.Extent { Cx = cx, Cy = cy },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = docPrId, Name = $"Image_{docPrId}" },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = docPrId, Name = $"img_{docPrId}.png" },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0L, Y = 0L },
                                    new A.Extents { Cx = cx, Cy = cy }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }))
                    ) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })
            ) { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U });

        var pPr = new W.ParagraphProperties(
            new W.SpacingBetweenLines { Before = Math.Clamp(beforeTwips, 0, 480).ToString(CultureInfo.InvariantCulture), After = "80" },
            new W.Justification { Val = align });

        return new W.Paragraph(pPr, new W.Run(drawing));
    }

    private static W.Table BuildHighFidelityWordTable(DetectedTable table, int printableWidthTwips, WordTableStyle tableStyle)
    {
        int rows = table.RowCount;
        int cols = table.ColCount;

        double totalPdfW = Math.Max(100.0, table.ColXs[^1] - table.ColXs[0]);
        int tblWidthTwips = Math.Clamp((int)Math.Round(totalPdfW * 20.0), 2880, printableWidthTwips);
        var colTwips = new int[cols];
        int used = 0;
        for (int c = 0; c < cols; c++)
        {
            double frac = (table.ColXs[c + 1] - table.ColXs[c]) / totalPdfW;
            colTwips[c] = (c == cols - 1) ? Math.Max(480, tblWidthTwips - used) : Math.Max(480, (int)Math.Round(tblWidthTwips * frac));
            used += colTwips[c];
        }

        string outerBorderHex;
        string innerBorderHex;
        uint outerSz;
        uint innerSz;
        bool usePerCellOriginalBorders = false;

        switch (tableStyle)
        {
            case WordTableStyle.PlainBlackGrid:
                outerBorderHex = "000000";
                innerBorderHex = "000000";
                outerSz = 6U;
                innerSz = 4U;
                break;
            case WordTableStyle.SoberGray:
                outerBorderHex = "8C96A4";
                innerBorderHex = "D8DEE6";
                outerSz = 6U;
                innerSz = 4U;
                break;
            case WordTableStyle.CorporateNavy:
                outerBorderHex = "1F3864";
                innerBorderHex = "CBD5E1";
                outerSz = 6U;
                innerSz = 4U;
                break;
            default: // MatchOriginalPdf
                if (table.IsVectorBordered)
                {
                    outerBorderHex = table.BorderColorHex;
                    innerBorderHex = table.BorderColorHex;
                    outerSz = (uint)Math.Clamp(Math.Round(table.BorderThicknessPt * 8.0), 4, 12);
                    innerSz = (uint)Math.Clamp(Math.Round(table.BorderThicknessPt * 6.5), 4, 10);
                    usePerCellOriginalBorders = true;
                }
                else
                {
                    outerBorderHex = "99A3B0";
                    innerBorderHex = "E1E5EA";
                    outerSz = 6U;
                    innerSz = 4U;
                }
                break;
        }

        var tbl = new W.Table();
        tbl.Append(new W.TableProperties(
            new W.TableWidth { Width = tblWidthTwips.ToString(CultureInfo.InvariantCulture), Type = W.TableWidthUnitValues.Dxa },
            new W.TableBorders(
                new W.TopBorder { Val = W.BorderValues.Single, Size = outerSz, Color = outerBorderHex },
                new W.LeftBorder { Val = usePerCellOriginalBorders ? W.BorderValues.None : W.BorderValues.Single, Size = outerSz, Color = outerBorderHex },
                new W.BottomBorder { Val = W.BorderValues.Single, Size = outerSz, Color = outerBorderHex },
                new W.RightBorder { Val = usePerCellOriginalBorders ? W.BorderValues.None : W.BorderValues.Single, Size = outerSz, Color = outerBorderHex },
                new W.InsideHorizontalBorder { Val = usePerCellOriginalBorders ? W.BorderValues.None : W.BorderValues.Single, Size = innerSz, Color = innerBorderHex },
                new W.InsideVerticalBorder { Val = usePerCellOriginalBorders ? W.BorderValues.None : W.BorderValues.Single, Size = innerSz, Color = innerBorderHex }),
            new W.TableLayout { Type = W.TableLayoutValues.Fixed }));

        var grid = new W.TableGrid();
        foreach (int w in colTwips)
            grid.Append(new W.GridColumn { Width = w.ToString(CultureInfo.InvariantCulture) });
        tbl.Append(grid);

        // Pre-compute predominantly numeric columns so every numeric value in a column aligns consistently Right
        var colIsNumeric = new bool[cols];
        for (int c = 0; c < cols; c++)
        {
            int nonEmpty = 0, numeric = 0;
            for (int r = 1; r < rows; r++)
            {
                TableCellData cd = table.Cells[r, c];
                if (cd.IsMergedContinuation || cd.ColSpan > 1 || cd.Lines.Count == 0) continue;
                string txt = cd.SingleLineText.Trim();
                if (txt.Length == 0) continue;
                nonEmpty++;
                var kind = ClassifyCellValue(txt, out _, out _);
                if (kind is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber or ExcelCellKind.Percentage)
                    numeric++;
            }
            colIsNumeric[c] = nonEmpty >= 2 && (double)numeric / nonEmpty >= 0.60;
        }

        for (int r = 0; r < rows; r++)
        {
            var wRow = new W.TableRow();
            bool isHeaderRow = r == 0;
            bool isTotalRow = !isHeaderRow && table.Cells[r, 0] is { IsMergedContinuation: false } c0 && TotalRowRegex().IsMatch(c0.SingleLineText.Trim());

            var trPr = new W.TableRowProperties();
            trPr.Append(new W.CantSplit());
            if (isHeaderRow) trPr.Append(new W.TableHeader());
            wRow.Append(trPr);

            for (int c = 0; c < cols; c++)
            {
                TableCellData cell = table.Cells[r, c];

                if (cell.IsMergedContinuation)
                {
                    int originRow = -1;
                    int up = r - 1;
                    while (up >= 0 && table.Cells[up, c].IsMergedContinuation) up--;
                    if (up >= 0 && up + table.Cells[up, c].RowSpan > r && table.Cells[up, c].Col == c)
                        originRow = up;
                    if (originRow < 0) continue;

                    int origSpan = Math.Max(1, table.Cells[originRow, c].ColSpan);
                    int contSpanW = 0;
                    for (int k = c; k < Math.Min(cols, c + origSpan); k++) contSpanW += colTwips[k];
                    var contPr = new W.TableCellProperties();
                    contPr.Append(new W.TableCellWidth { Width = contSpanW.ToString(CultureInfo.InvariantCulture), Type = W.TableWidthUnitValues.Dxa });
                    if (origSpan > 1) contPr.Append(new W.GridSpan { Val = origSpan });
                    contPr.Append(new W.VerticalMerge());
                    wRow.Append(new W.TableCell(contPr, new W.Paragraph()));
                    continue;
                }

                int spanW = 0;
                for (int k = c; k < Math.Min(cols, c + cell.ColSpan); k++) spanW += colTwips[k];

                var tcPr = new W.TableCellProperties();
                tcPr.Append(new W.TableCellWidth { Width = spanW.ToString(CultureInfo.InvariantCulture), Type = W.TableWidthUnitValues.Dxa });
                if (cell.ColSpan > 1) tcPr.Append(new W.GridSpan { Val = cell.ColSpan });
                if (cell.RowSpan > 1) tcPr.Append(new W.VerticalMerge { Val = W.MergedCellValues.Restart });

                if (usePerCellOriginalBorders)
                {
                    tcPr.Append(new W.TableCellBorders(
                        new W.TopBorder { Val = cell.HasTopBorder ? W.BorderValues.Single : W.BorderValues.None, Size = innerSz, Color = outerBorderHex },
                        new W.LeftBorder { Val = cell.HasLeftBorder ? W.BorderValues.Single : W.BorderValues.None, Size = innerSz, Color = outerBorderHex },
                        new W.BottomBorder { Val = cell.HasBottomBorder ? W.BorderValues.Single : W.BorderValues.None, Size = innerSz, Color = outerBorderHex },
                        new W.RightBorder { Val = cell.HasRightBorder ? W.BorderValues.Single : W.BorderValues.None, Size = innerSz, Color = outerBorderHex }));
                }
                else if (isTotalRow && tableStyle != WordTableStyle.PlainBlackGrid)
                {
                    tcPr.Append(new W.TableCellBorders(
                        new W.TopBorder { Val = W.BorderValues.Single, Size = 6, Color = "4A5568" },
                        new W.BottomBorder { Val = W.BorderValues.Double, Size = 6, Color = "4A5568" }));
                }

                string? fill = tableStyle switch
                {
                    WordTableStyle.PlainBlackGrid => null,
                    WordTableStyle.SoberGray => isHeaderRow ? "EDEDED" : isTotalRow ? "F5F5F5" : null,
                    WordTableStyle.CorporateNavy => isHeaderRow ? "1F3864" : isTotalRow ? "E8EEF5" : (r % 2 == 0 ? "F8FAFC" : null),
                    _ => cell.FillHex ?? (!table.IsVectorBordered && isHeaderRow ? "F2F4F7" : null)
                };
                if (fill is not null)
                    tcPr.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = fill });

                tcPr.Append(new W.TableCellMargin(
                    new W.TopMargin { Width = "55", Type = W.TableWidthUnitValues.Dxa },
                    new W.LeftMargin { Width = "90", Type = W.TableWidthUnitValues.Dxa },
                    new W.BottomMargin { Width = "55", Type = W.TableWidthUnitValues.Dxa },
                    new W.RightMargin { Width = "90", Type = W.TableWidthUnitValues.Dxa }));
                tcPr.Append(new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Center });

                var wCell = new W.TableCell(tcPr);
                bool darkCell = fill is not null && IsDarkHex(fill);
                bool forceWhiteHeader = tableStyle == WordTableStyle.CorporateNavy && isHeaderRow;
                double cellLeft = table.ColXs[c];
                double cellRight = table.ColXs[Math.Min(cols, c + cell.ColSpan)];

                if (cell.Lines.Count == 0)
                {
                    wCell.Append(new W.Paragraph(new W.ParagraphProperties(new W.SpacingBetweenLines { Before = "0", After = "0" })));
                }
                else
                {
                    W.JustificationValues cellAlign = (!isHeaderRow && cell.ColSpan == 1 && colIsNumeric[c] && cell.Lines.Count == 1 &&
                        ClassifyCellValue(cell.Lines[0].PlainText, out _, out _) is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber or ExcelCellKind.Percentage)
                        ? W.JustificationValues.Right
                        : DetectTableCellAlignment(cell.Lines, cellLeft, cellRight);
                    foreach (VisualLine line in cell.Lines)
                    {
                        var pPr = new W.ParagraphProperties(
                            new W.SpacingBetweenLines { Before = "0", After = "20", Line = "230" },
                            new W.Justification { Val = cellAlign });
                        var p = new W.Paragraph(pPr);
                        if (forceWhiteHeader)
                        {
                            var whiteRuns = line.Runs.Select(rn => rn with { ColorHex = "FFFFFF", IsBold = true }).ToList();
                            AppendVisualLineRuns(p, whiteRuns, allowWhiteText: true);
                        }
                        else
                        {
                            AppendVisualLineRuns(p, line.Runs, allowWhiteText: darkCell);
                        }
                        wCell.Append(p);
                    }
                }

                wRow.Append(wCell);
            }
            tbl.Append(wRow);
        }

        return tbl;
    }

    // =======================================================================
    // 2. Smart Formula-Driven PDF to Excel (.xlsx) — Vector-Grid-First, Multi-Line
    //    Cell Wrapping, Verified Formulas (=SUM, Subtotals+Grand Total, Variance, Qty*Rate)
    // =======================================================================

    private const uint StyleText = 0;
    private const uint StyleBanner = 1;
    private const uint StyleHeader = 2;
    private const uint StyleDecimal = 3;
    private const uint StyleInteger = 4;
    private const uint StylePercent = 5;
    private const uint StyleDate = 6;
    private const uint StyleTotalText = 7;
    private const uint StyleTotalNumber = 8;
    private const uint StyleMeta = 9;

    private enum HorizontalOp { Sum, Diff, Product }
    private sealed record HorizontalFormulaSpec(int TargetCol, HorizontalOp Op, int[] OperandCols);

    private static readonly Regex RxNumericTableCell = new(
        @"^(?:[\(\-\+₹$€£¥]|\b(?:rs\.?|inr|usd)\s*)*\d[\d,]*(?:\.\d+)?(?:\s*%|\s*(?:cr|dr)\.?)?\)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool LooksLikeNumericTableCell(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t is "-" or "—" or "–" or "NIL" or "nil" or "N/A") return false;
        return RxNumericTableCell.IsMatch(t);
    }

    /// <summary>Extracts any user-dragged rectangular PDF table region into clean Excel-ready Tab-Separated Values (TSV) for 1-click clipboard paste.</summary>
    public static async Task<(string Tsv, int Rows, int Cols)> ExtractRegionAsTsvAsync(
        PdfEngine engine,
        int pageIndex,
        PdfRect region,
        bool useOcrForScanned = true,
        CancellationToken ct = default)
    {
        TableSnipResult res = await ExtractRegionTableAsync(engine, pageIndex, region, useOcrForScanned, mergeWrappedRows: true, ct).ConfigureAwait(false);
        return (res.Tsv, res.RowCount, res.ColCount);
    }

    /// <summary>
    /// Pro Table Snip Engine (D5): extracts a dragged PDF table region with rotated-page support,
    /// vector/ruled/header-anchored + numeric-cluster column detection, multi-line wrapped cell merging,
    /// merged-header spans, and dual-format TSV + Windows CF_HTML clipboard output for Word and Excel.
    /// </summary>
    public static Task<TableSnipResult> ExtractRegionTableAsync(
        PdfEngine engine,
        int pageIndex,
        PdfRect region,
        bool useOcrForScanned = true,
        bool mergeWrappedRows = true,
        CancellationToken ct = default)
        => ExtractRegionTableAsync(
            engine,
            pageIndex,
            region,
            new TableSnipOptions(TableSnipExtractionMode.Auto, useOcrForScanned, mergeWrappedRows),
            ct);

    public static async Task<TableSnipResult> ExtractRegionTableAsync(
        PdfEngine engine,
        int pageIndex,
        PdfRect region,
        TableSnipOptions options,
        CancellationToken ct = default)
    {
        static TableSnipResult Empty() => new([], [], false, null, string.Empty, string.Empty, string.Empty, 0, 0, false, "Empty");

        if (pageIndex < 0 || pageIndex >= engine.PageCount) return Empty();
        double rL = Math.Min(region.Left, region.Right);
        double rR = Math.Max(region.Left, region.Right);
        double rB = Math.Min(region.Bottom, region.Top);
        double rT = Math.Max(region.Bottom, region.Top);
        if ((rR - rL) < 8.0 || (rT - rB) < 6.0) return Empty();

        bool useOcrForScanned = options.UseOcrForScanned || options.Mode == TableSnipExtractionMode.ForceOcr;
        bool mergeWrappedRows = options.MergeWrappedRows;
        double rowTolScale = Math.Clamp(options.RowToleranceScale, 0.4, 2.5);
        int ocrDpi = Math.Clamp(options.OcrDpi, 150, 360);

        PageVectorGraphics allVec = engine.GetPageVectorGraphics(pageIndex);
        var clippedH = allVec.HLines.Where(h => h.X2 >= rL - 4 && h.X1 <= rR + 4 && h.Y >= rB - 4 && h.Y <= rT + 4).ToList();
        var clippedV = allVec.VLines.Where(v => v.X >= rL - 4 && v.X <= rR + 4 && v.Y2 >= rB - 4 && v.Y1 <= rT + 4).ToList();
        var clippedF = allVec.FillRects.Where(f => f.Right >= rL - 4 && f.Left <= rR + 4 && f.Top >= rB - 4 && f.Bottom <= rT + 4).ToList();
        var subVec = new PageVectorGraphics(clippedH, clippedV, clippedF);

        List<StyledTextSpan> spans = [];
        bool usedOcr = false;
        bool snipBrokenFont = false;

        if (options.Mode != TableSnipExtractionMode.ForceOcr)
        {
            List<StyledTextSpan> allSpans = engine.GetStyledTextRuns(pageIndex, subVec);
            spans = allSpans.Where(s =>
            {
                double cx = (s.Left + s.Right) * 0.5;
                double cy = (s.Bottom + s.Top) * 0.5;
                return cx >= rL - 2.0 && cx <= rR + 2.0 && cy >= rB - 2.0 && cy <= rT + 2.0;
            }).ToList();

            if (spans.Count > 0)
            {
                string joinedSnip = string.Join(" ", spans.Select(s => s.Text));
                if (useOcrForScanned && TextQualitySanitizer.EvaluateTextQuality(joinedSnip, sparseThreshold: 4).NeedsOcrFallback)
                {
                    snipBrokenFont = true;
                }
                else
                {
                    for (int i = 0; i < spans.Count; i++)
                    {
                        string cleanTxt = TextQualitySanitizer.SanitizeSpanText(spans[i].Text);
                        if (!string.Equals(cleanTxt, spans[i].Text, StringComparison.Ordinal))
                            spans[i] = spans[i] with { Text = cleanTxt };
                    }
                    spans.RemoveAll(s => string.IsNullOrEmpty(s.Text));
                }
            }
        }

        if ((spans.Count == 0 || snipBrokenFont || options.Mode == TableSnipExtractionMode.ForceOcr) && useOcrForScanned)
        {
            try
            {
                PdfPageSize sz = engine.PageSizes[pageIndex];
                OcrPageResult ocr = await PdfOcrService.RecognizePageAsync(engine, pageIndex, null, dpi: ocrDpi, ct).ConfigureAwait(false);
                PageCoordMap ocrMap = engine.GetPageCoordMap(pageIndex, ocr.ImageWidth, ocr.ImageHeight, 0);
                List<StyledTextSpan> ocrSpans = MapOcrWordsToStyledSpans(ocr, sz, ocrMap)
                    .Where(s =>
                    {
                        double cx = (s.Left + s.Right) * 0.5;
                        double cy = (s.Bottom + s.Top) * 0.5;
                        return cx >= rL - 2.0 && cx <= rR + 2.0 && cy >= rB - 2.0 && cy <= rT + 2.0;
                    }).ToList();
                if (ocrSpans.Count > 0)
                {
                    spans = ocrSpans;
                    usedOcr = true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLogger.Warn("Convert", "Region OCR snip fallback skipped", ex.Message); }
        }

        if (spans.Count == 0) return Empty();

        // Normalize coordinates to visual reading orientation when the page has intrinsic rotation (90/180/270)
        PdfPageSize pageSize = engine.PageSizes[pageIndex];
        PageCoordMap visualMap = engine.GetPageCoordMap(pageIndex, Math.Max(1.0, pageSize.WidthPt), Math.Max(1.0, pageSize.HeightPt), 0);
        bool needsVisualTransform = visualMap.IsValid && IsRotatedVisualMapping(visualMap, pageSize);

        double visRegL = rL, visRegR = rR, visRegB = rB, visRegT = rT;
        if (visualMap.IsValid)
        {
            var vp1 = visualMap.PdfToDip(rL, rB);
            var vp2 = visualMap.PdfToDip(rR, rT);
            var vp3 = visualMap.PdfToDip(rL, rT);
            var vp4 = visualMap.PdfToDip(rR, rB);
            visRegL = Math.Min(Math.Min(vp1.X, vp2.X), Math.Min(vp3.X, vp4.X));
            visRegR = Math.Max(Math.Max(vp1.X, vp2.X), Math.Max(vp3.X, vp4.X));
            visRegT = pageSize.HeightPt - Math.Min(Math.Min(vp1.Y, vp2.Y), Math.Min(vp3.Y, vp4.Y));
            visRegB = pageSize.HeightPt - Math.Max(Math.Max(vp1.Y, vp2.Y), Math.Max(vp3.Y, vp4.Y));
        }

        if (needsVisualTransform)
        {
            spans = TransformSpansToVisualCoords(spans, visualMap, pageSize.HeightPt);
            subVec = TransformVectorsToVisualCoords(subVec, visualMap, pageSize.HeightPt);
        }

        var consumed = new HashSet<int>();
        var rowsOut = new List<string[]>();
        var rowBoldHints = new List<bool>();
        var rowFillHints = new List<bool>();
        int[,]? colSpans = null;
        double[]? detectedSplitsX = null;
        string detectionMode;

        bool hasCustomSplits = options.CustomColumnSplitsVisualX is { Length: > 0 };

        // 1. Try vector-bordered + horizontal-ruled table detectors unless user requested Borderless / Custom Splits
        var tables = new List<DetectedTable>();
        if (!hasCustomSplits && options.Mode is TableSnipExtractionMode.Auto or TableSnipExtractionMode.VectorGrid)
        {
            tables.AddRange(DetectVectorTables(subVec, spans, consumed));
            if (options.Mode == TableSnipExtractionMode.Auto)
                tables.AddRange(DetectHorizontalRuledTables(subVec, spans, consumed));
            tables.Sort((a, b) => b.TopY.CompareTo(a.TopY));
        }

        if (tables.Count > 0 && consumed.Count >= spans.Count * 0.5)
        {
            detectionMode = tables[0].IsVectorBordered ? "Vector Grid" : "Horizontal Ruled";
            if (tables[0].ColXs.Length > 2)
                detectedSplitsX = tables[0].ColXs[1..^1];
            int maxColsTbl = tables.Max(t => t.ColCount);
            var spanRows = new List<int[]>();
            foreach (DetectedTable tbl in tables)
            {
                for (int r = 0; r < tbl.RowCount; r++)
                {
                    // Detect stacked multi-column data rows inside a single horizontal-ruled band
                    // (e.g., two full data rows sharing one shaded/ruled band with no horizontal line between them).
                    int multiLineCols = 0;
                    for (int c = 0; c < tbl.ColCount; c++)
                    {
                        TableCellData cell = tbl.Cells[r, c];
                        if (!cell.IsMergedContinuation && cell.Lines.Count >= 2)
                            multiLineCols++;
                    }

                    if (multiLineCols >= 2)
                    {
                        var bandSpans = new List<(int Col, StyledTextSpan Span)>();
                        bool bandFill = false;
                        for (int c = 0; c < tbl.ColCount; c++)
                        {
                            TableCellData cell = tbl.Cells[r, c];
                            if (cell.IsMergedContinuation) continue;
                            if (!string.IsNullOrEmpty(cell.FillHex)) bandFill = true;
                            foreach (VisualLine vl in cell.Lines)
                                foreach (StyledTextSpan sp in vl.Runs)
                                    bandSpans.Add((c, sp));
                        }

                        List<VisualLine> subLines = GroupSpansIntoVisualLines(bandSpans.Select(x => x.Span).ToList(), rowTolScale);
                        if (subLines.Count >= 2)
                        {
                            var colBySpan = new Dictionary<StyledTextSpan, int>(ReferenceEqualityComparer.Instance);
                            foreach (var (colIdx, sp) in bandSpans)
                                colBySpan.TryAdd(sp, colIdx);

                            var subRowEntries = new List<(string[] Cells, bool AnyBold, int PopulatedCols)>(subLines.Count);
                            foreach (VisualLine sl in subLines)
                            {
                                var buckets = new List<StyledTextSpan>[maxColsTbl];
                                for (int c = 0; c < maxColsTbl; c++) buckets[c] = [];
                                foreach (StyledTextSpan sp in sl.Runs)
                                {
                                    int colIdx = colBySpan.TryGetValue(sp, out int mapped) ? mapped : 0;
                                    if (colIdx >= 0 && colIdx < maxColsTbl) buckets[colIdx].Add(sp);
                                }
                                var sRow = new string[maxColsTbl];
                                int pop = 0;
                                for (int c = 0; c < maxColsTbl; c++)
                                {
                                    sRow[c] = VisualLine.JoinRunsText(buckets[c]);
                                    if (!string.IsNullOrWhiteSpace(sRow[c])) pop++;
                                }
                                bool sBold = sl.Runs.Any(rn => rn.IsBold);
                                subRowEntries.Add((sRow, sBold, pop));
                            }

                            int multiColSubRows = subRowEntries.Count(e => e.PopulatedCols >= 2);
                            if (multiColSubRows >= 2)
                            {
                                foreach (var entry in subRowEntries)
                                {
                                    if (entry.PopulatedCols == 0) continue;
                                    var spRow = new int[maxColsTbl];
                                    for (int c = 0; c < maxColsTbl; c++) spRow[c] = 1;
                                    rowsOut.Add(entry.Cells);
                                    spanRows.Add(spRow);
                                    rowBoldHints.Add(entry.AnyBold);
                                    rowFillHints.Add(bandFill);
                                }
                                continue;
                            }
                        }
                    }

                    var row = new string[maxColsTbl];
                    var spRowSingle = new int[maxColsTbl];
                    bool anyBold = false;
                    bool anyFill = false;
                    for (int c = 0; c < tbl.ColCount; c++)
                    {
                        TableCellData cell = tbl.Cells[r, c];
                        if (cell.IsMergedContinuation)
                        {
                            row[c] = string.Empty;
                            spRowSingle[c] = 0; // continuation marker
                        }
                        else
                        {
                            row[c] = cell.PlainText;
                            spRowSingle[c] = Math.Max(1, cell.ColSpan);
                            if (!string.IsNullOrEmpty(cell.FillHex)) anyFill = true;
                            if (cell.Lines.Any(l => l.Runs.Any(rn => rn.IsBold))) anyBold = true;
                        }
                    }
                    for (int c = tbl.ColCount; c < maxColsTbl; c++) spRowSingle[c] = 1;
                    if (row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                    {
                        rowsOut.Add(row);
                        spanRows.Add(spRowSingle);
                        rowBoldHints.Add(anyBold);
                        rowFillHints.Add(anyFill);
                    }
                }
            }
            if (rowsOut.Count > 0)
            {
                colSpans = new int[rowsOut.Count, maxColsTbl];
                for (int r = 0; r < rowsOut.Count; r++)
                    for (int c = 0; c < maxColsTbl; c++)
                        colSpans[r, c] = spanRows[r][c];
            }
        }
        else
        {
            detectionMode = hasCustomSplits
                ? (usedOcr ? "Custom Splits (OCR)" : "Custom Splits")
                : (usedOcr ? "OCR Smart Table" : "Smart Borderless");
            ExtractBorderlessRegionRows(
                spans,
                subVec.HLines,
                mergeWrappedRows,
                rowsOut,
                rowBoldHints,
                rowFillHints,
                out colSpans,
                out detectedSplitsX,
                rowTolScale,
                options.CustomColumnSplitsVisualX);
        }

        if (rowsOut.Count == 0) return Empty();
        int maxCols = rowsOut.Max(r => r.Length);
        for (int r = 0; r < rowsOut.Count; r++)
        {
            if (rowsOut[r].Length < maxCols)
            {
                string[] padded = new string[maxCols];
                Array.Copy(rowsOut[r], padded, rowsOut[r].Length);
                for (int c = rowsOut[r].Length; c < maxCols; c++) padded[c] = string.Empty;
                rowsOut[r] = padded;
            }
        }

        bool hasHeaderRow = DetectSnipHeaderRow(rowsOut, rowBoldHints, rowFillHints, maxCols);
        bool[] numericCols = DetectSnipNumericColumns(rowsOut, maxCols, hasHeaderRow ? 1 : 0);

        string tsv = BuildTsvFromRows(rowsOut);
        var (htmlFrag, cfHtml) = BuildTableHtmlAndCfHtml(rowsOut, numericCols, hasHeaderRow, colSpans);
        if (usedOcr && !detectionMode.Contains("OCR", StringComparison.Ordinal))
            detectionMode += " (OCR)";

        return new TableSnipResult(
            rowsOut, numericCols, hasHeaderRow, colSpans, tsv, htmlFrag, cfHtml,
            rowsOut.Count, maxCols, usedOcr, detectionMode,
            visRegL, visRegR, visRegB, visRegT, detectedSplitsX);
    }

    private static bool IsRotatedVisualMapping(PageCoordMap map, PdfPageSize sz)
    {
        // On unrotated standard pages, moving +X in PDF moves +X in DIP and +Y in PDF moves -Y in DIP.
        var o = map.PdfToDip(0, 0);
        var px = map.PdfToDip(Math.Max(10, sz.WidthPt * 0.25), 0);
        var py = map.PdfToDip(0, Math.Max(10, sz.HeightPt * 0.25));
        bool xAligned = (px.X - o.X) > 2.0 && Math.Abs(px.Y - o.Y) < 2.0;
        bool yAligned = (py.Y - o.Y) < -2.0 && Math.Abs(py.X - o.X) < 2.0;
        return !(xAligned && yAligned);
    }

    private static List<StyledTextSpan> TransformSpansToVisualCoords(List<StyledTextSpan> spans, PageCoordMap map, double visualH)
    {
        var result = new List<StyledTextSpan>(spans.Count);
        foreach (StyledTextSpan s in spans)
        {
            var p1 = map.PdfToDip(s.Left, s.Bottom);
            var p2 = map.PdfToDip(s.Right, s.Top);
            var p3 = map.PdfToDip(s.Left, s.Top);
            var p4 = map.PdfToDip(s.Right, s.Bottom);
            double l = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
            double r = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
            double topDip = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
            double botDip = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
            // Flip DIP Y back to PDF-style Y-up so GroupSpansIntoVisualLines / table detectors sort top-down identically
            double topY = visualH - topDip;
            double botY = visualH - botDip;
            double newBaseY = botY;
            double newBaseX = l;
            if (!double.IsNaN(s.BaselineX) && !double.IsNaN(s.BaselineY))
            {
                var bp = map.PdfToDip(s.BaselineX, s.BaselineY);
                newBaseX = bp.X;
                newBaseY = visualH - bp.Y;
            }
            result.Add(s with { Left = l, Right = r, Bottom = botY, Top = topY, BaselineY = newBaseY, BaselineX = newBaseX });
        }
        return result;
    }

    private static PageVectorGraphics TransformVectorsToVisualCoords(PageVectorGraphics vec, PageCoordMap map, double visualH)
    {
        var hOut = new List<VectorHLine>();
        var vOut = new List<VectorVLine>();
        foreach (VectorHLine h in vec.HLines)
        {
            var a = map.PdfToDip(h.X1, h.Y);
            var b = map.PdfToDip(h.X2, h.Y);
            double ay = visualH - a.Y, by = visualH - b.Y;
            if (Math.Abs(ay - by) <= 2.0)
                hOut.Add(new VectorHLine(Math.Min(a.X, b.X), Math.Max(a.X, b.X), (ay + by) * 0.5, h.Thickness, h.ColorHex));
            else if (Math.Abs(a.X - b.X) <= 2.0)
                vOut.Add(new VectorVLine((a.X + b.X) * 0.5, Math.Min(ay, by), Math.Max(ay, by), h.Thickness, h.ColorHex));
        }
        foreach (VectorVLine v in vec.VLines)
        {
            var a = map.PdfToDip(v.X, v.Y1);
            var b = map.PdfToDip(v.X, v.Y2);
            double ay = visualH - a.Y, by = visualH - b.Y;
            if (Math.Abs(a.X - b.X) <= 2.0)
                vOut.Add(new VectorVLine((a.X + b.X) * 0.5, Math.Min(ay, by), Math.Max(ay, by), v.Thickness, v.ColorHex));
            else if (Math.Abs(ay - by) <= 2.0)
                hOut.Add(new VectorHLine(Math.Min(a.X, b.X), Math.Max(a.X, b.X), (ay + by) * 0.5, v.Thickness, v.ColorHex));
        }
        var fOut = new List<VectorFillRect>();
        foreach (VectorFillRect f in vec.FillRects)
        {
            var p1 = map.PdfToDip(f.Left, f.Bottom);
            var p2 = map.PdfToDip(f.Right, f.Top);
            double l = Math.Min(p1.X, p2.X), r = Math.Max(p1.X, p2.X);
            double t = visualH - Math.Min(p1.Y, p2.Y), b = visualH - Math.Max(p1.Y, p2.Y);
            fOut.Add(new VectorFillRect(l, b, r, t, f.FillHex));
        }
        return new PageVectorGraphics(hOut, vOut, fOut);
    }

    private static void ExtractBorderlessRegionRows(
        List<StyledTextSpan> spans,
        List<VectorHLine> hLines,
        bool mergeWrappedRows,
        List<string[]> rowsOut,
        List<bool> rowBoldHints,
        List<bool> rowFillHints,
        out int[,]? colSpans,
        out double[]? detectedSplitsX,
        double rowTolScale = 1.0,
        double[]? customSplitsX = null)
    {
        colSpans = null;
        detectedSplitsX = null;
        List<VisualLine> vLines = GroupSpansIntoVisualLines(spans, rowTolScale);
        if (vLines.Count == 0) return;

        var segRows = vLines.Select(SplitLineIntoColumnSegments).ToList();
        var rowIntervals = segRows.Select(sr => sr.Select(sg => (sg.Min(s => s.Left), sg.Max(s => s.Right))).ToList()).ToList();
        double minX = spans.Min(s => s.Left);
        double maxX = spans.Max(s => s.Right);

        double[] colBounds;
        if (customSplitsX is { Length: > 0 })
        {
            var sortedSplits = customSplitsX.Where(x => !double.IsNaN(x) && !double.IsInfinity(x)).OrderBy(x => x).ToList();
            var bList = new List<double> { Math.Min(minX - 4.0, sortedSplits[0] - 4.0) };
            foreach (double sx in sortedSplits)
            {
                if (sx > bList[^1] + 2.0) bList.Add(sx);
            }
            bList.Add(Math.Max(maxX + 4.0, bList[^1] + 4.0));
            colBounds = [.. bList];
        }
        else
        {
            colBounds = FindRefinedSnipColumnBoundaries(segRows, rowIntervals, minX, maxX);
        }
        if (colBounds.Length > 2)
            detectedSplitsX = colBounds[1..^1];
        int cols = Math.Max(1, colBounds.Length - 1);

        var rawRows = new List<(string[] Cells, VisualLine Line, bool HasBold)>(vLines.Count);
        for (int r = 0; r < vLines.Count; r++)
        {
            var cellBuckets = new List<StyledTextSpan>[cols];
            for (int c = 0; c < cols; c++) cellBuckets[c] = [];

            foreach (var seg in segRows[r])
            {
                // If a wide segment spans across a refined column boundary because individual words sit in distinct columns,
                // split at word/span level when multiple spans fall cleanly into different columns.
                if (seg.Count >= 2 && cols >= 2)
                {
                    int firstC = FindBestColumn(seg[0].Left, seg[0].Right, colBounds);
                    int lastC = FindBestColumn(seg[^1].Left, seg[^1].Right, colBounds);
                    if (firstC != lastC)
                    {
                        foreach (StyledTextSpan sp in seg)
                        {
                            int bc = FindBestColumn(sp.Left, sp.Right, colBounds);
                            cellBuckets[bc].Add(sp);
                        }
                        continue;
                    }
                }
                double segL = seg.Min(s => s.Left), segR = seg.Max(s => s.Right);
                int bestC = FindBestColumn(segL, segR, colBounds);
                cellBuckets[bestC].AddRange(seg);
            }

            string[] row = new string[cols];
            for (int c = 0; c < cols; c++)
                row[c] = VisualLine.JoinRunsText(cellBuckets[c]);
            bool anyBold = vLines[r].Runs.Any(rn => rn.IsBold);
            rawRows.Add((row, vLines[r], anyBold));
        }

        // Merge wrapped multi-line cell continuations (prevents wrapped descriptions from creating phantom rows)
        if (mergeWrappedRows && cols >= 2 && rawRows.Count >= 3)
        {
            MergeWrappedContinuationRows(rawRows, hLines, cols);
        }

        foreach (var item in rawRows)
        {
            if (item.Cells.All(string.IsNullOrWhiteSpace)) continue;
            rowsOut.Add(item.Cells);
            rowBoldHints.Add(item.HasBold);
            rowFillHints.Add(false);
        }

        // Detect merged top header/banner row spanning across empty trailing cells
        if (rowsOut.Count >= 2 && cols >= 2)
        {
            colSpans = new int[rowsOut.Count, cols];
            for (int r = 0; r < rowsOut.Count; r++)
                for (int c = 0; c < cols; c++)
                    colSpans[r, c] = 1;

            // If row 0 has text in col 0 only and all other columns are empty, mark full-row banner colspan
            if (!string.IsNullOrWhiteSpace(rowsOut[0][0]) && rowsOut[0].Skip(1).All(string.IsNullOrWhiteSpace))
            {
                colSpans[0, 0] = cols;
                for (int c = 1; c < cols; c++) colSpans[0, c] = 0;
            }
        }
    }

    private static int FindBestColumn(double segL, double segR, double[] colBounds)
    {
        int cols = Math.Max(1, colBounds.Length - 1);
        int bestC = 0;
        double bestOv = double.NegativeInfinity;
        for (int c = 0; c < cols; c++)
        {
            double ov = Math.Min(segR, colBounds[c + 1]) - Math.Max(segL, colBounds[c]);
            if (ov > bestOv) { bestOv = ov; bestC = c; }
        }
        return bestC;
    }

    /// <summary>
    /// Combines 1pt occupancy histogram with header-anchored &amp; right-aligned numeric clustering
    /// so wide headers or closely spaced numeric columns (e.g. IGST / CGST / SGST / Total) split accurately.
    /// </summary>
    private static double[] FindRefinedSnipColumnBoundaries(
        List<List<List<StyledTextSpan>>> segRows,
        List<List<(double L, double R)>> rowIntervals,
        double minX,
        double maxX)
    {
        double[] baseBounds = FindColumnBoundariesByHistogram(rowIntervals, minX, maxX);
        if (segRows.Count < 2 || maxX <= minX + 20.0) return baseBounds;

        // Also run histogram excluding row 0 (a wide title/merged header on row 0 can bridge valleys!)
        if (rowIntervals.Count >= 3)
        {
            double[] bodyBounds = FindColumnBoundariesByHistogram(rowIntervals.Skip(1).ToList(), minX, maxX);
            if (bodyBounds.Length > baseBounds.Length)
                baseBounds = bodyBounds;
        }

        // Check each existing column slice for tightly spaced right-aligned numeric sub-columns (e.g. Qty | Rate | Amount)
        var refined = new List<double> { baseBounds[0] };
        for (int c = 0; c < baseBounds.Length - 1; c++)
        {
            double colL = baseBounds[c];
            double colR = baseBounds[c + 1];
            if (colR - colL >= 70.0)
            {
                var subIntervals = new List<List<(double L, double R)>>();
                int multiNumRows = 0;
                for (int r = 0; r < segRows.Count; r++)
                {
                    var rowSub = new List<(double L, double R)>();
                    var spansInCol = segRows[r].SelectMany(sg => sg)
                        .Where(sp => sp.Left >= colL - 2.0 && sp.Right <= colR + 2.0)
                        .OrderBy(sp => sp.Left)
                        .ToList();
                    if (spansInCol.Count == 0) continue;

                    // Cluster spans in this slice using tighter 6pt gap (numeric columns often have 7-13pt gaps)
                    var cur = new List<StyledTextSpan> { spansInCol[0] };
                    for (int i = 1; i < spansInCol.Count; i++)
                    {
                        double gap = spansInCol[i].Left - cur[^1].Right;
                        double tightThresh = Math.Max(6.0, spansInCol[i].FontSizePt * 0.72);
                        string prevTxt = VisualLine.JoinRunsText(cur);
                        bool numericBoundary = LooksLikeNumericTableCell(prevTxt) && LooksLikeNumericTableCell(spansInCol[i].Text);
                        if (gap >= (numericBoundary ? Math.Max(4.5, spansInCol[i].FontSizePt * 0.55) : tightThresh))
                        {
                            rowSub.Add((cur.Min(x => x.Left), cur.Max(x => x.Right)));
                            cur = [spansInCol[i]];
                        }
                        else
                        {
                            cur.Add(spansInCol[i]);
                        }
                    }
                    rowSub.Add((cur.Min(x => x.Left), cur.Max(x => x.Right)));
                    if (rowSub.Count >= 2)
                    {
                        // Count rows where at least one sub-segment is numeric
                        bool hasNum = spansInCol.Any(sp => LooksLikeNumericTableCell(sp.Text));
                        if (hasNum) multiNumRows++;
                    }
                    subIntervals.Add(rowSub);
                }

                if (multiNumRows >= Math.Max(2, (int)Math.Ceiling(segRows.Count * 0.35)))
                {
                    double[] subBounds = FindColumnBoundariesByHistogram(subIntervals, colL, colR);
                    for (int k = 1; k < subBounds.Length - 1; k++)
                    {
                        if (subBounds[k] - refined[^1] >= 16.0 && (colR - subBounds[k]) >= 14.0)
                            refined.Add(subBounds[k]);
                    }
                }
            }
            refined.Add(colR);
        }

        // Header-anchored split: if base gave 1 column only, but row 0 has 2+ well-separated segments aligned with body segments
        if (refined.Count <= 2 && segRows[0].Count >= 2)
        {
            var hdrBounds = new List<double> { minX - 2.0 };
            for (int i = 0; i < segRows[0].Count - 1; i++)
            {
                double rEnd = segRows[0][i].Max(s => s.Right);
                double lNext = segRows[0][i + 1].Min(s => s.Left);
                if (lNext - rEnd >= 8.0)
                    hdrBounds.Add((rEnd + lNext) * 0.5);
            }
            hdrBounds.Add(maxX + 4.0);
            if (hdrBounds.Count > refined.Count)
                return [.. hdrBounds];
        }

        return [.. refined];
    }

    private static void MergeWrappedContinuationRows(
        List<(string[] Cells, VisualLine Line, bool HasBold)> rawRows,
        List<VectorHLine> hLines,
        int cols)
    {
        var heights = rawRows.Select(r => r.Line.Height).OrderBy(h => h).ToList();
        double medianH = heights.Count > 0 ? heights[heights.Count / 2] : 10.0;

        // Identify anchor columns: columns populated in >= 45% of rows (usually Date/SrNo on left or Amount on right)
        var anchorCols = new HashSet<int>();
        for (int c = 0; c < cols; c++)
        {
            int filled = rawRows.Count(r => !string.IsNullOrWhiteSpace(r.Cells[c]));
            if (filled >= Math.Max(2, (int)Math.Ceiling(rawRows.Count * 0.45)))
                anchorCols.Add(c);
        }
        if (anchorCols.Count < 2) return;

        for (int i = rawRows.Count - 1; i >= 1; i--)
        {
            var cur = rawRows[i];
            var prev = rawRows[i - 1];

            // Never merge into a bold header row (row 0) when row 0 is a header and row 1 is data
            if (i == 1 && prev.HasBold && !cur.HasBold) continue;

            // Respect horizontal divider lines sitting between prev and cur
            double gapTop = prev.Line.Bottom;
            double gapBot = cur.Line.Top;
            double vGap = gapTop - gapBot;
            if (vGap > Math.Max(medianH * 1.45, 14.0)) continue;
            bool hasDivider = hLines.Any(hl => hl.Y >= gapBot - 1.5 && hl.Y <= gapTop + 1.5 && (hl.X2 - hl.X1) >= 40.0);
            if (hasDivider) continue;

            var populatedCols = new List<int>();
            for (int c = 0; c < cols; c++)
                if (!string.IsNullOrWhiteSpace(cur.Cells[c])) populatedCols.Add(c);

            // A continuation row populates 1 (or at most 2 if >=4 cols) non-numeric text column(s)
            // while leaving key anchor columns (e.g. col 0 date/serial & right-side numeric cols) empty
            int maxContCols = cols >= 4 ? 2 : 1;
            if (populatedCols.Count == 0 || populatedCols.Count > maxContCols) continue;
            if (populatedCols.Any(c => LooksLikeNumericTableCell(cur.Cells[c]))) continue;

            string joinedCur = string.Join(" ", populatedCols.Select(c => cur.Cells[c])).Trim();
            if (TotalRowRegex().IsMatch(joinedCur)) continue;

            // Every populated column in cur must already have non-numeric text in prev, AND at least 1 other anchor column in prev must be filled (empty in cur)
            bool allMatchPrevText = populatedCols.All(c => !string.IsNullOrWhiteSpace(prev.Cells[c]) && !LooksLikeNumericTableCell(prev.Cells[c]));
            bool missingAnchorPresentInPrev = anchorCols.Any(ac => !populatedCols.Contains(ac) && !string.IsNullOrWhiteSpace(prev.Cells[ac]));
            if (!allMatchPrevText || !missingAnchorPresentInPrev) continue;

            // Merge cur into prev!
            foreach (int c in populatedCols)
                prev.Cells[c] = string.IsNullOrWhiteSpace(prev.Cells[c]) ? cur.Cells[c] : prev.Cells[c] + " " + cur.Cells[c];

            // Extend prev line bottom to include merged line for chained 3-line wraps
            var mergedLine = prev.Line with { Bottom = Math.Min(prev.Line.Bottom, cur.Line.Bottom) };
            rawRows[i - 1] = (prev.Cells, mergedLine, prev.HasBold);
            rawRows.RemoveAt(i);
        }
    }

    private static bool DetectSnipHeaderRow(List<string[]> rows, List<bool> boldHints, List<bool> fillHints, int cols)
    {
        if (rows.Count < 2) return false;
        if ((boldHints.Count > 0 && boldHints[0]) || (fillHints.Count > 0 && fillHints[0]))
            return true;
        int row0Nums = rows[0].Count(LooksLikeNumericTableCell);
        int row1Nums = rows[1].Count(LooksLikeNumericTableCell);
        if (row0Nums == 0 && row1Nums >= 1) return true;
        return cols >= 2 && row0Nums == 0 && rows[0].Count(c => !string.IsNullOrWhiteSpace(c)) >= Math.Min(2, cols);
    }

    private static bool[] DetectSnipNumericColumns(List<string[]> rows, int cols, int startRow)
    {
        bool[] isNum = new bool[cols];
        for (int c = 0; c < cols; c++)
        {
            int nonEmpty = 0, numHits = 0;
            for (int r = startRow; r < rows.Count; r++)
            {
                string val = c < rows[r].Length ? rows[r][c] : "";
                if (string.IsNullOrWhiteSpace(val)) continue;
                nonEmpty++;
                if (LooksLikeNumericTableCell(val)) numHits++;
            }
            isNum[c] = nonEmpty > 0 && (double)numHits / nonEmpty >= 0.55;
        }
        return isNum;
    }

    internal static string BuildTsvFromRows(IReadOnlyList<string[]> rows)
    {
        static string EscapeTsvCell(string val)
        {
            if (string.IsNullOrEmpty(val)) return string.Empty;
            if (val.Contains('\t') || val.Contains('\n') || val.Contains('\r') || val.Contains('"'))
                return "\"" + val.Replace("\"", "\"\"") + "\"";
            return val;
        }

        var sb = new StringBuilder();
        for (int r = 0; r < rows.Count; r++)
        {
            if (r > 0) sb.Append("\r\n");
            for (int c = 0; c < rows[r].Length; c++)
            {
                if (c > 0) sb.Append('\t');
                sb.Append(EscapeTsvCell(rows[r][c]));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Builds a clean styled HTML table fragment AND standards-compliant Windows CF_HTML clipboard payload
    /// (exact UTF-8 byte offsets) so Ctrl+V in Microsoft Word pastes a crisp native Word table while Excel
    /// receives properly typed &amp; right-aligned numeric cells.
    /// </summary>
    public static (string HtmlFragment, string CfHtmlClipboard) BuildTableHtmlAndCfHtml(
        IReadOnlyList<string[]> rows,
        bool[] numericCols,
        bool hasHeaderRow,
        int[,]? colSpans = null)
    {
        static string EncodeCellHtml(string val)
        {
            if (string.IsNullOrEmpty(val)) return "&nbsp;";
            string esc = System.Net.WebUtility.HtmlEncode(val);
            return esc.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "<br style=\"mso-data-placement:same-cell;\"/>");
        }

        var frag = new StringBuilder();
        frag.Append("<table border=\"1\" cellspacing=\"0\" cellpadding=\"4\" style=\"border-collapse:collapse;font-family:Calibri,'Segoe UI',Arial,sans-serif;font-size:10.5pt;color:#111827;\">");
        for (int r = 0; r < rows.Count; r++)
        {
            bool isHdr = hasHeaderRow && r == 0;
            bool isTotal = !isHdr && rows[r].Length > 0 && TotalRowRegex().IsMatch(rows[r][0].Trim());
            frag.Append("<tr>");
            int cols = rows[r].Length;
            for (int c = 0; c < cols; c++)
            {
                int span = (colSpans is not null && r < colSpans.GetLength(0) && c < colSpans.GetLength(1)) ? colSpans[r, c] : 1;
                if (span == 0) continue; // merged continuation

                string tag = isHdr ? "th" : "td";
                bool rightAlign = !isHdr && span == 1 && c < numericCols.Length && numericCols[c];
                var style = new StringBuilder("border:1px solid #B8C0CC;padding:4px 8px;vertical-align:top;");
                if (isHdr)
                    style.Append("background-color:#EEF2F6;font-weight:bold;text-align:left;");
                else if (isTotal)
                    style.Append("background-color:#F8FAFC;font-weight:bold;");
                if (rightAlign)
                    style.Append("text-align:right;white-space:nowrap;mso-number-format:\"General\";");

                frag.Append('<').Append(tag);
                if (span > 1) frag.Append(" colspan=\"").Append(span).Append('"');
                frag.Append(" style=\"").Append(style).Append("\">");
                frag.Append(EncodeCellHtml(rows[r][c]));
                frag.Append("</").Append(tag).Append('>');
            }
            frag.Append("</tr>");
        }
        frag.Append("</table>");

        string fragment = frag.ToString();
        const string prefixHtml = "<html><body>\r\n<!--StartFragment-->";
        const string suffixHtml = "<!--EndFragment-->\r\n</body></html>";
        const string headerTemplate =
            "Version:0.9\r\n" +
            "StartHTML:0000000000\r\n" +
            "EndHTML:0000000000\r\n" +
            "StartFragment:0000000000\r\n" +
            "EndFragment:0000000000\r\n";

        int headerBytes = Encoding.UTF8.GetByteCount(headerTemplate);
        int prefixBytes = Encoding.UTF8.GetByteCount(prefixHtml);
        int fragBytes = Encoding.UTF8.GetByteCount(fragment);
        int suffixBytes = Encoding.UTF8.GetByteCount(suffixHtml);

        int startHtml = headerBytes;
        int startFrag = headerBytes + prefixBytes;
        int endFrag = startFrag + fragBytes;
        int endHtml = endFrag + suffixBytes;

        string cfHeader =
            $"Version:0.9\r\n" +
            $"StartHTML:{startHtml:D10}\r\n" +
            $"EndHTML:{endHtml:D10}\r\n" +
            $"StartFragment:{startFrag:D10}\r\n" +
            $"EndFragment:{endFrag:D10}\r\n";

        return (fragment, cfHeader + prefixHtml + fragment + suffixHtml);
    }

    /// <summary>Exports a snipped table directly into a clean, schema-valid Word (.docx) document with borders, header shading, and right-aligned numeric columns.</summary>
    public static void ExportSnippedTableToWord(
        TableSnipResult snip,
        string outputDocxPath,
        bool? hasHeaderOverride = null,
        bool alignNumericRight = true)
    {
        if (snip.RowCount == 0 || snip.ColCount == 0)
            throw new InvalidOperationException("No table rows to export.");

        string? dir = Path.GetDirectoryName(outputDocxPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{outputDocxPath}.{Guid.NewGuid():N}.tmp";

        bool hasHeader = hasHeaderOverride ?? snip.HasHeaderRow;
        int cols = snip.ColCount;
        const int totalTwips = 9360; // 6.5 inches (Letter/A4 standard margins)
        int colW = Math.Max(600, totalTwips / Math.Max(1, cols));

        try
        {
            using (WordprocessingDocument doc = WordprocessingDocument.Create(tmp, WordprocessingDocumentType.Document))
            {
                MainDocumentPart mainPart = doc.AddMainDocumentPart();
                var body = new W.Body();
                mainPart.Document = new W.Document(body);

                var tbl = new W.Table();
                tbl.Append(new W.TableProperties(
                    new W.TableWidth { Width = totalTwips.ToString(CultureInfo.InvariantCulture), Type = W.TableWidthUnitValues.Dxa },
                    new W.TableLayout { Type = W.TableLayoutValues.Fixed },
                    new W.TableBorders(
                        new W.TopBorder { Val = W.BorderValues.Single, Size = 6, Color = "94A3B8" },
                        new W.BottomBorder { Val = W.BorderValues.Single, Size = 6, Color = "94A3B8" },
                        new W.LeftBorder { Val = W.BorderValues.Single, Size = 6, Color = "94A3B8" },
                        new W.RightBorder { Val = W.BorderValues.Single, Size = 6, Color = "94A3B8" },
                        new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4, Color = "CBD5E1" },
                        new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4, Color = "CBD5E1" }),
                    new W.TableCellMarginDefault(
                        new W.TopMargin { Width = "70", Type = W.TableWidthUnitValues.Dxa },
                        new W.BottomMargin { Width = "70", Type = W.TableWidthUnitValues.Dxa },
                        new W.LeftMargin { Width = "110", Type = W.TableWidthUnitValues.Dxa },
                        new W.RightMargin { Width = "110", Type = W.TableWidthUnitValues.Dxa })));

                var grid = new W.TableGrid();
                for (int c = 0; c < cols; c++)
                    grid.Append(new W.GridColumn { Width = colW.ToString(CultureInfo.InvariantCulture) });
                tbl.Append(grid);

                for (int r = 0; r < snip.Rows.Count; r++)
                {
                    bool isHdr = hasHeader && r == 0;
                    bool isTotal = !isHdr && snip.Rows[r].Length > 0 && TotalRowRegex().IsMatch(snip.Rows[r][0].Trim());
                    var tr = new W.TableRow();
                    if (isHdr)
                        tr.Append(new W.TableRowProperties(new W.TableHeader()));

                    for (int c = 0; c < cols; c++)
                    {
                        int span = (snip.ColSpans is not null && r < snip.ColSpans.GetLength(0) && c < snip.ColSpans.GetLength(1)) ? snip.ColSpans[r, c] : 1;
                        if (span == 0) continue;

                        var tc = new W.TableCell();
                        var tcProps = new W.TableCellProperties(
                            new W.TableCellWidth { Width = (colW * span).ToString(CultureInfo.InvariantCulture), Type = W.TableWidthUnitValues.Dxa });
                        if (span > 1)
                            tcProps.Append(new W.GridSpan { Val = span });
                        if (isHdr)
                            tcProps.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = "EEF2F6" });
                        else if (isTotal)
                            tcProps.Append(new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = "F8FAFC" });
                        tc.Append(tcProps);

                        string cellText = c < snip.Rows[r].Length ? snip.Rows[r][c] : "";
                        bool rightAlign = alignNumericRight && !isHdr && span == 1 && c < snip.NumericColumns.Length && snip.NumericColumns[c];
                        var pProps = new W.ParagraphProperties(
                            new W.SpacingBetweenLines { Before = "0", After = "0", Line = "240", LineRule = W.LineSpacingRuleValues.Auto },
                            new W.Justification { Val = rightAlign ? W.JustificationValues.Right : W.JustificationValues.Left });
                        var para = new W.Paragraph(pProps);

                        string[] lines = cellText.Replace("\r\n", "\n").Split('\n');
                        for (int li = 0; li < lines.Length; li++)
                        {
                            var rProps = new W.RunProperties(
                                new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                                new W.FontSize { Val = "21" }); // 10.5 pt
                            if (isHdr || isTotal) rProps.Append(new W.Bold());
                            var run = new W.Run(rProps);
                            if (li > 0) run.Append(new W.Break());
                            run.Append(new W.Text(lines[li]) { Space = SpaceProcessingModeValues.Preserve });
                            para.Append(run);
                        }
                        tc.Append(para);
                        tr.Append(tc);
                    }
                    tbl.Append(tr);
                }

                body.Append(tbl);
                body.Append(new W.Paragraph());
                mainPart.Document.Save();
            }

            File.Move(tmp, outputDocxPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex) { AppLogger.Warn("Convert", "Temp snip docx cleanup failed", ex.Message); }
        }
    }

    /// <summary>Exports a snipped table directly into a clean Excel (.xlsx) workbook with typed numeric cells, header styling, and auto-sized columns.</summary>
    public static void ExportSnippedTableToExcel(
        TableSnipResult snip,
        string outputXlsxPath,
        bool? hasHeaderOverride = null)
    {
        if (snip.RowCount == 0 || snip.ColCount == 0)
            throw new InvalidOperationException("No table rows to export.");

        string? dir = Path.GetDirectoryName(outputXlsxPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{outputXlsxPath}.{Guid.NewGuid():N}.tmp";
        bool hasHeader = hasHeaderOverride ?? snip.HasHeaderRow;
        int cols = snip.ColCount;

        try
        {
            using (SpreadsheetDocument doc = SpreadsheetDocument.Create(tmp, SpreadsheetDocumentType.Workbook))
            {
                WorkbookPart wbPart = doc.AddWorkbookPart();
                var workbook = new S.Workbook();
                var sheets = new S.Sheets();
                workbook.Append(sheets);
                wbPart.Workbook = workbook;

                WorkbookStylesPart stylesPart = wbPart.AddNewPart<WorkbookStylesPart>();
                stylesPart.Stylesheet = BuildCompleteExcelStylesheet();
                stylesPart.Stylesheet.Save();

                WorksheetPart wsPart = wbPart.AddNewPart<WorksheetPart>();
                var sheetData = new S.SheetData();
                var colWidths = new double[cols];
                for (int c = 0; c < cols; c++) colWidths[c] = 10.0;

                for (int r = 0; r < snip.Rows.Count; r++)
                {
                    uint rowIdx = (uint)(r + 1);
                    bool isHdr = hasHeader && r == 0;
                    bool isTotal = !isHdr && snip.Rows[r].Length > 0 && TotalRowRegex().IsMatch(snip.Rows[r][0].Trim());
                    var xlRow = new S.Row { RowIndex = rowIdx };

                    for (int c = 0; c < cols; c++)
                    {
                        string text = c < snip.Rows[r].Length ? (snip.Rows[r][c] ?? string.Empty).Trim() : string.Empty;
                        colWidths[c] = Math.Max(colWidths[c], Math.Min(54.0, text.Length + 4.0));
                        string cellRef = $"{SnipColIndexToExcelName(c + 1)}{rowIdx}";
                        var cell = new S.Cell { CellReference = cellRef };

                        if (!isHdr && TryParseNumericForSnipExcel(text, out double numVal, out bool isPct))
                        {
                            cell.DataType = S.CellValues.Number;
                            cell.CellValue = new S.CellValue(numVal.ToString(CultureInfo.InvariantCulture));
                            cell.StyleIndex = isPct ? 5U : (isTotal ? 6U : 3U);
                        }
                        else
                        {
                            cell.DataType = S.CellValues.InlineString;
                            cell.InlineString = new S.InlineString(new S.Text(SanitizeXml(text)) { Space = SpaceProcessingModeValues.Preserve });
                            cell.StyleIndex = isHdr ? 1U : (isTotal ? 2U : 0U);
                        }
                        xlRow.Append(cell);
                    }
                    sheetData.Append(xlRow);
                }

                var xlCols = new S.Columns();
                for (int c = 0; c < cols; c++)
                    xlCols.Append(new S.Column { Min = (uint)(c + 1), Max = (uint)(c + 1), Width = colWidths[c], CustomWidth = true });

                var ws = new S.Worksheet();
                ws.Append(xlCols);
                ws.Append(sheetData);
                wsPart.Worksheet = ws;
                wsPart.Worksheet.Save();

                sheets.Append(new S.Sheet
                {
                    Id = wbPart.GetIdOfPart(wsPart),
                    SheetId = 1,
                    Name = "Snipped_Table"
                });
                workbook.Save();
            }
            File.Move(tmp, outputXlsxPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex) { AppLogger.Warn("Convert", "Temp snip xlsx cleanup failed", ex.Message); }
        }
    }

    private static string SnipColIndexToExcelName(int col1Based)
    {
        var sb = new StringBuilder();
        int n = Math.Max(1, col1Based);
        while (n > 0)
        {
            int rem = (n - 1) % 26;
            sb.Insert(0, (char)('A' + rem));
            n = (n - 1) / 26;
        }
        return sb.ToString();
    }

    private static bool TryParseNumericForSnipExcel(string raw, out double value, out bool isPercent)
    {
        value = 0;
        isPercent = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.EndsWith('%'))
        {
            isPercent = true;
            s = s[..^1].Trim();
        }
        bool neg = false;
        if (s.StartsWith('(') && s.EndsWith(')') && s.Length > 2)
        {
            neg = true;
            s = s[1..^1].Trim();
        }
        s = s.Replace("$", "").Replace("₹", "").Replace("€", "").Replace("£", "").Replace("Rs.", "", StringComparison.OrdinalIgnoreCase).Replace("INR", "", StringComparison.OrdinalIgnoreCase).Replace("USD", "", StringComparison.OrdinalIgnoreCase).Replace(",", "").Trim();
        if (!double.TryParse(s, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out double parsed))
            return false;
        if (neg) parsed = -Math.Abs(parsed);
        value = isPercent ? parsed / 100.0 : parsed;
        return true;
    }

    /// <summary>Exports a snipped table as UTF-8 BOM CSV (Excel-safe).</summary>
    public static void ExportSnippedTableToCsv(TableSnipResult snip, string outputCsvPath)
    {
        if (snip.RowCount == 0 || snip.ColCount == 0)
            throw new InvalidOperationException("No table rows to export.");

        string? dir = Path.GetDirectoryName(outputCsvPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        foreach (string[] row in snip.Rows)
        {
            for (int c = 0; c < snip.ColCount; c++)
            {
                if (c > 0) sb.Append(',');
                string val = c < row.Length ? (row[c] ?? string.Empty) : string.Empty;
                if (val.IndexOfAny([',', '"', '\r', '\n']) >= 0)
                    sb.Append('"').Append(val.Replace("\"", "\"\"")).Append('"');
                else
                    sb.Append(val);
            }
            sb.AppendLine();
        }
        File.WriteAllText(outputCsvPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static async Task ExportToExcelAsync(
        byte[] pdfBytes,
        string? password,
        string outputXlsxPath,
        IReadOnlyList<int> pageIndices,
        bool singleCombinedSheet,
        bool useOcrForScanned,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0)
            throw new InvalidOperationException("No PDF pages provided for Excel export.");

        var sw = Stopwatch.StartNew();
        string? outDir = Path.GetDirectoryName(outputXlsxPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string tmpXlsx = $"{outputXlsxPath}.{Guid.NewGuid():N}.tmp";
        try
        {
        using (var engine = PdfEngine.OpenBytes(pdfBytes, "excel_src.pdf", "excel_src.pdf", password))
        using (SpreadsheetDocument doc = SpreadsheetDocument.Create(tmpXlsx, SpreadsheetDocumentType.Workbook))
        {
        WorkbookPart wbPart = doc.AddWorkbookPart();

        var workbook = new S.Workbook();
        var sheets = new S.Sheets();
        workbook.Append(sheets);
        wbPart.Workbook = workbook;

        WorkbookStylesPart stylesPart = wbPart.AddNewPart<WorkbookStylesPart>();
        stylesPart.Stylesheet = BuildCompleteExcelStylesheet();
        stylesPart.Stylesheet.Save();

        List<int> validPages = pageIndices.Where(p => p >= 0 && p < engine.PageCount).ToList();
        if (validPages.Count == 0)
            throw new InvalidOperationException("No valid PDF pages selected for Excel export.");

        uint sheetId = 1;
        var usedSheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (singleCombinedSheet)
        {
            var combinedPages = new List<(int PageNumber, List<PageBlock> Blocks)>();
            for (int idx = 0; idx < validPages.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                int p = validPages[idx];
                progress?.Report($"Extracting page {p + 1} for Excel ({idx + 1}/{validPages.Count})...");
                List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
                combinedPages.Add((p + 1, blocks));
            }
            AppendSmartWorksheet(wbPart, sheets, sheetId++, "Extracted_Data", combinedPages, includePageDividers: validPages.Count > 1, isFirstSheet: true);
        }
        else
        {
            for (int idx = 0; idx < validPages.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                int p = validPages[idx];
                progress?.Report($"Extracting page {p + 1} to sheet ({idx + 1}/{validPages.Count})...");
                List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
                string baseSheet = $"Page_{p + 1}";
                string sheetName = baseSheet;
                int dupN = 2;
                while (!usedSheetNames.Add(sheetName)) sheetName = $"{baseSheet}_{dupN++}";
                AppendSmartWorksheet(wbPart, sheets, sheetId++, sheetName, [(p + 1, blocks)], includePageDividers: false, isFirstSheet: idx == 0);
            }
        }

        workbook.Append(new S.CalculationProperties { CalculationId = 191029U, FullCalculationOnLoad = true });
        workbook.Save();
        }
        File.Move(tmpXlsx, outputXlsxPath, overwrite: true);
        AppLogger.Action("Convert", $"Exported {pageIndices.Count} page(s) to Smart Formula Excel '{outputXlsxPath}' (singleSheet={singleCombinedSheet}) in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            if (File.Exists(tmpXlsx)) { try { File.Delete(tmpXlsx); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }

    private static void AppendSmartWorksheet(
        WorkbookPart wbPart,
        S.Sheets sheets,
        uint sheetId,
        string sheetName,
        List<(int PageNumber, List<PageBlock> Blocks)> pageGroups,
        bool includePageDividers,
        bool isFirstSheet)
    {
        WorksheetPart wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sheetData = new S.SheetData();
        var merges = new S.MergeCells();
        var colWidths = new Dictionary<int, double>();

        int sheetColCount = Math.Max(1, pageGroups
            .SelectMany(g => g.Blocks)
            .OfType<TablePageBlock>()
            .Select(tb => tb.Table.ColCount)
            .DefaultIfEmpty(1)
            .Max());

        uint rowNum = 1;
        uint firstTableHeaderRow = 0;
        string? firstHeaderSig = null;
        int firstHeaderCols = 0;

        void TrackWidth(int c, string displayText)
        {
            // Size width from longest single line (handles wrapped multi-line cells gracefully!)
            int maxLineLen = displayText.Split('\n').Max(l => l.Length);
            double w = Math.Clamp(maxLineLen + 4.5, 11.0, 48.0);
            colWidths[c] = Math.Max(colWidths.GetValueOrDefault(c, 11.0), w);
        }

        void AddBannerRow(string text, uint style)
        {
            var xRow = new S.Row { RowIndex = rowNum, Height = style == StyleBanner ? 24.0 : 19.0, CustomHeight = true };
            string safe = SanitizeXml(text);
            xRow.Append(MakeStringCell(0, rowNum, safe, style));
            for (int c = 1; c < sheetColCount; c++)
                xRow.Append(MakeEmptyStyledCell(c, rowNum, style));
            sheetData.Append(xRow);

            if (sheetColCount > 1)
                merges.Append(new S.MergeCell { Reference = $"{ColumnLetter(0)}{rowNum}:{ColumnLetter(sheetColCount - 1)}{rowNum}" });
            rowNum++;
        }

        bool prevEndedWithTable = false;
        foreach ((_, List<PageBlock> blocks) in pageGroups)
        {
            bool startsWithTable = blocks.FirstOrDefault(b => b is not ImagePageBlock) is TablePageBlock;
            if (includePageDividers && pageGroups.Count > 1 && rowNum > 1 && !(prevEndedWithTable && startsWithTable))
                rowNum++;

            foreach (PageBlock blk in blocks)
            {
                if (blk is ImagePageBlock) continue;
                if (blk is LinePageBlock lb)
                {
                    bool isBanner = (lb.BannerFillHex is not null && IsDarkHex(lb.BannerFillHex))
                                 || lb.Line.Runs.All(r => IsNearWhiteHex(r.ColorHex))
                                 || (lb.Line.Runs.Count > 0 && lb.Line.Runs[0].FontSizePt >= 11.0 && lb.Line.Runs[0].IsBold);
                    AddBannerRow(lb.Line.PlainText, isBanner ? StyleBanner : StyleMeta);
                    continue;
                }

                DetectedTable tbl = ((TablePageBlock)blk).Table;
                int cols = tbl.ColCount;
                int rows = tbl.RowCount;

                // Flatten text matrix for formula pattern discovery
                var textGrid = new string[rows, cols];
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                        textGrid[r, c] = tbl.Cells[r, c].IsMergedContinuation ? string.Empty : tbl.Cells[r, c].PlainText;
                }

                HorizontalFormulaSpec? hSpec = DetectHorizontalFormulaColumn(textGrid, rows, cols);

                uint dataStartExcelRow = 0;
                uint dataEndExcelRow = 0;
                var numericColCounts = new Dictionary<int, int>();
                var numericColSums = new Dictionary<int, double>();
                var subtotalRowHistory = new List<(uint RowIdx, Dictionary<int, double> ColVals)>();
                bool blockHadExplicitTotal = false;

                for (int r = 0; r < rows; r++)
                {
                    int nonEmptyCells = 0;
                    for (int cc = 0; cc < cols; cc++) if (!string.IsNullOrWhiteSpace(textGrid[r, cc])) nonEmptyCells++;
                    bool isHeader = (r == 0 && !RowLooksNumeric(textGrid, r, cols) && (nonEmptyCells >= 2 || cols == 1))
                                 || (r > 0 && r <= 5 && firstTableHeaderRow == 0 && nonEmptyCells >= 2 && !RowLooksNumeric(textGrid, r, cols));
                    string col0Text = textGrid[r, 0].Trim();
                    bool isGrandTotal = !isHeader && GrandTotalRegex().IsMatch(col0Text);
                    bool isTotalRow = !isHeader && TotalRowRegex().IsMatch(col0Text);

                    // Compute row height to fit wrapped multi-line cells cleanly!
                    int maxLinesInRow = 1;
                    for (int c = 0; c < cols; c++)
                        maxLinesInRow = Math.Max(maxLinesInRow, Math.Max(1, tbl.Cells[r, c].Lines.Count));

                    var xRow = new S.Row { RowIndex = rowNum };
                    if (isHeader && includePageDividers)
                    {
                        string hdrSig = string.Join("|", Enumerable.Range(0, cols).Select(cc => textGrid[r, cc].Trim().ToUpperInvariant()));
                        if (firstHeaderSig is null && nonEmptyCells >= 2)
                        {
                            firstHeaderSig = hdrSig;
                            firstHeaderCols = cols;
                        }
                        else if (firstHeaderSig is not null && cols == firstHeaderCols && string.Equals(hdrSig, firstHeaderSig, StringComparison.Ordinal))
                        {
                            // Deduplicate identical repeated header rows across pages in single combined worksheet mode
                            continue;
                        }
                    }

                    if (isHeader)
                    {
                        xRow.Height = Math.Max(22.0, maxLinesInRow * 15.0 + 6.0);
                        xRow.CustomHeight = true;
                        if (firstTableHeaderRow == 0) firstTableHeaderRow = rowNum;
                    }
                    else if (maxLinesInRow > 1)
                    {
                        xRow.Height = Math.Min(160.0, maxLinesInRow * 14.5 + 6.0);
                        xRow.CustomHeight = true;
                    }

                    for (int c = 0; c < cols; c++)
                    {
                        TableCellData td = tbl.Cells[r, c];
                        if (!td.IsMergedContinuation && (td.ColSpan > 1 || td.RowSpan > 1))
                        {
                            int endC = Math.Min(cols - 1, c + td.ColSpan - 1);
                            int safeRowSpan = Math.Clamp(td.RowSpan, 1, Math.Max(1, rows - r));
                            uint endR = rowNum + (uint)(safeRowSpan - 1);
                            if (endC > c || endR > rowNum)
                                merges.Append(new S.MergeCell { Reference = $"{ColumnLetter(c)}{rowNum}:{ColumnLetter(endC)}{endR}" });
                        }
                    }

                    // Grand Total over multiple prior subtotals (never double-counts!)
                    if (isGrandTotal && subtotalRowHistory.Count >= 2 && subtotalRowHistory.All(st => st.RowIdx < rowNum))
                    {
                        blockHadExplicitTotal = true;
                        xRow.Height = 22.0;
                        xRow.CustomHeight = true;

                        for (int c = 0; c < cols; c++)
                        {
                            string raw = textGrid[r, c];
                            if (c == 0)
                            {
                                TrackWidth(c, col0Text);
                                xRow.Append(MakeStringCell(c, rowNum, SanitizeXml(col0Text), StyleTotalText));
                            }
                            else if (TryParseCleanNumber(raw, out double printedGrand, out _))
                            {
                                var matchingSubRows = subtotalRowHistory.Where(st => st.ColVals.ContainsKey(c)).ToList();
                                double sumSub = matchingSubRows.Sum(st => st.ColVals[c]);
                                if (matchingSubRows.Count >= 2 && Math.Abs(sumSub - printedGrand) <= Math.Max(0.10, Math.Abs(printedGrand) * 0.0005))
                                {
                                    string col = ColumnLetter(c);
                                    string formula = string.Join("+", matchingSubRows.Select(st => $"{col}{st.RowIdx}"));
                                    TrackWidth(c, raw);
                                    xRow.Append(MakeFormulaCell(c, rowNum, formula, sumSub, StyleTotalNumber));
                                }
                                else
                                {
                                    xRow.Append(BuildTypedExcelCell(c, rowNum, raw, isHeader: false, forceTotalStyle: true, TrackWidth, out _));
                                }
                            }
                            else
                            {
                                xRow.Append(BuildTypedExcelCell(c, rowNum, raw, isHeader: false, forceTotalStyle: true, TrackWidth, out _));
                            }
                        }
                        sheetData.Append(xRow);
                        rowNum++;
                        continue;
                    }

                    // Explicit Sub-Total / Total row (verified against printed value + strict DAG guard dataEndExcelRow < rowNum)
                    if (isTotalRow && dataStartExcelRow > 0 && dataEndExcelRow >= dataStartExcelRow && dataEndExcelRow < rowNum)
                    {
                        blockHadExplicitTotal = true;
                        xRow.Height = 21.0;
                        xRow.CustomHeight = true;
                        var recordedSubCols = new Dictionary<int, double>();

                        for (int c = 0; c < cols; c++)
                        {
                            string raw = textGrid[r, c];
                            if (c == 0)
                            {
                                string lbl = string.IsNullOrWhiteSpace(raw) ? "Total" : raw;
                                TrackWidth(c, lbl);
                                xRow.Append(MakeStringCell(c, rowNum, SanitizeXml(lbl), StyleTotalText));
                            }
                            else if (numericColCounts.GetValueOrDefault(c) >= 2 &&
                                     TryParseCleanNumber(raw, out double printedTotal, out _) &&
                                     Math.Abs(numericColSums.GetValueOrDefault(c) - printedTotal) <= Math.Max(0.10, Math.Abs(printedTotal) * 0.0005))
                            {
                                string col = ColumnLetter(c);
                                string formula = $"SUM({col}{dataStartExcelRow}:{col}{dataEndExcelRow})";
                                TrackWidth(c, raw.Length > 0 ? raw : "999,999,999.00");
                                xRow.Append(MakeFormulaCell(c, rowNum, formula, numericColSums[c], StyleTotalNumber));
                                recordedSubCols[c] = numericColSums[c];
                            }
                            else
                            {
                                xRow.Append(BuildTypedExcelCell(c, rowNum, raw, isHeader: false, forceTotalStyle: true, TrackWidth, out double? val));
                                if (val is double dv) recordedSubCols[c] = dv;
                            }
                        }

                        subtotalRowHistory.Add((rowNum, recordedSubCols));
                        sheetData.Append(xRow);
                        rowNum++;
                        dataStartExcelRow = 0;
                        dataEndExcelRow = 0;
                        numericColCounts.Clear();
                        numericColSums.Clear();
                        continue;
                    }

                    if (!isHeader)
                    {
                        if (dataStartExcelRow == 0) dataStartExcelRow = rowNum;
                        dataEndExcelRow = rowNum;
                    }

                    var rowNumericValues = new Dictionary<int, double>();
                    for (int c = 0; c < cols; c++)
                    {
                        string raw = textGrid[r, c];
                        if (!isHeader && hSpec is not null && c == hSpec.TargetCol &&
                            hSpec.OperandCols.All(opCol => opCol < c && rowNumericValues.ContainsKey(opCol)) &&
                            TryParseCleanNumber(raw, out _, out _))
                        {
                            string formula;
                            double computed;
                            if (hSpec.Op == HorizontalOp.Diff && hSpec.OperandCols.Length == 2)
                            {
                                int cA = hSpec.OperandCols[0], cB = hSpec.OperandCols[1];
                                formula = $"{ColumnLetter(cA)}{rowNum}-{ColumnLetter(cB)}{rowNum}";
                                computed = rowNumericValues[cA] - rowNumericValues[cB];
                            }
                            else if (hSpec.Op == HorizontalOp.Product && hSpec.OperandCols.Length == 2)
                            {
                                int cA = hSpec.OperandCols[0], cB = hSpec.OperandCols[1];
                                formula = $"{ColumnLetter(cA)}{rowNum}*{ColumnLetter(cB)}{rowNum}";
                                computed = rowNumericValues[cA] * rowNumericValues[cB];
                            }
                            else
                            {
                                formula = BuildSafeRowSumFormula(hSpec.OperandCols, rowNum);
                                computed = hSpec.OperandCols.Sum(op => rowNumericValues[op]);
                            }

                            TrackWidth(c, raw);
                            xRow.Append(MakeFormulaCell(c, rowNum, formula, computed, StyleDecimal));
                            numericColCounts[c] = numericColCounts.GetValueOrDefault(c) + 1;
                            numericColSums[c] = numericColSums.GetValueOrDefault(c) + computed;
                            rowNumericValues[c] = computed;
                            continue;
                        }

                        S.Cell cell = BuildTypedExcelCell(c, rowNum, raw, isHeader, forceTotalStyle: false, TrackWidth, out double? summableVal);
                        if (!isHeader && summableVal is double sv)
                        {
                            numericColCounts[c] = numericColCounts.GetValueOrDefault(c) + 1;
                            numericColSums[c] = numericColSums.GetValueOrDefault(c) + sv;
                            rowNumericValues[c] = sv;
                        }
                        xRow.Append(cell);
                    }

                    sheetData.Append(xRow);
                    rowNum++;
                }

                // Auto-append live =SUM(...) Audit Total row when a numeric table has >=3 rows & no explicit total
                if (!blockHadExplicitTotal && dataStartExcelRow > 0 && dataEndExcelRow < rowNum &&
                    (dataEndExcelRow - dataStartExcelRow + 1) >= 3 &&
                    numericColCounts.Values.Any(cnt => cnt >= 3))
                {
                    var totalRow = new S.Row { RowIndex = rowNum, Height = 21.0, CustomHeight = true };
                    totalRow.Append(MakeStringCell(0, rowNum, "Total (Auto-Formula)", StyleTotalText));
                    TrackWidth(0, "Total (Auto-Formula)");

                    for (int c = 1; c < cols; c++)
                    {
                        if (numericColCounts.GetValueOrDefault(c) >= 3)
                        {
                            string col = ColumnLetter(c);
                            string formula = $"SUM({col}{dataStartExcelRow}:{col}{dataEndExcelRow})";
                            totalRow.Append(MakeFormulaCell(c, rowNum, formula, numericColSums.GetValueOrDefault(c), StyleTotalNumber));
                            TrackWidth(c, "99,999,999.00");
                        }
                        else
                        {
                            totalRow.Append(MakeEmptyStyledCell(c, rowNum, StyleTotalText));
                        }
                    }
                    sheetData.Append(totalRow);
                    rowNum++;
                }
            }
            prevEndedWithTable = blocks.LastOrDefault(b => b is not ImagePageBlock) is TablePageBlock;
        }

        // Strict CT_Worksheet order: sheetViews -> cols -> sheetData -> mergeCells -> pageSetup
        var ws = new S.Worksheet();

        var sheetView = new S.SheetView { WorkbookViewId = 0U };
        if (isFirstSheet) sheetView.TabSelected = true;
        if (firstTableHeaderRow > 0 && firstTableHeaderRow <= 10)
        {
            sheetView.Append(new S.Pane
            {
                VerticalSplit = firstTableHeaderRow,
                TopLeftCell = $"A{firstTableHeaderRow + 1}",
                ActivePane = S.PaneValues.BottomLeft,
                State = S.PaneStateValues.Frozen
            });
        }
        ws.Append(new S.SheetViews(sheetView));

        var colsEl = new S.Columns();
        for (int c = 0; c < sheetColCount; c++)
        {
            double width = colWidths.GetValueOrDefault(c, 14.0);
            uint colOne = (uint)(c + 1);
            colsEl.Append(new S.Column { Min = colOne, Max = colOne, Width = width, CustomWidth = true });
        }
        if (colsEl.HasChildren) ws.Append(colsEl);

        ws.Append(sheetData);
        if (merges.HasChildren)
        {
            merges.Count = (uint)merges.ChildElements.Count;
            ws.Append(merges);
        }

        wsPart.Worksheet = ws;
        wsPart.Worksheet.Save();

        sheets.Append(new S.Sheet
        {
            Id = wbPart.GetIdOfPart(wsPart),
            SheetId = sheetId,
            Name = sheetName.Length > 31 ? sheetName[..31] : sheetName
        });
    }

    private static string BuildSafeRowSumFormula(int[] operandCols, uint rowNum)
    {
        bool contiguous = operandCols.Length >= 2;
        for (int i = 1; i < operandCols.Length; i++)
        {
            if (operandCols[i] != operandCols[i - 1] + 1) { contiguous = false; break; }
        }
        if (contiguous)
            return $"SUM({ColumnLetter(operandCols[0])}{rowNum}:{ColumnLetter(operandCols[^1])}{rowNum})";
        return string.Join("+", operandCols.Select(c => $"{ColumnLetter(c)}{rowNum}"));
    }

    private static HorizontalFormulaSpec? DetectHorizontalFormulaColumn(string[,] grid, int rows, int cols)
    {
        if (rows < 4 || cols < 4) return null;
        int lastCol = cols - 1;
        string header = grid[0, lastCol].Trim();
        if (!FormulaColHeaderRegex().IsMatch(header)) return null;

        var colNumericHits = new int[lastCol];
        int dataRowCount = 0;
        for (int r = 1; r < rows; r++)
        {
            if (TotalRowRegex().IsMatch(grid[r, 0].Trim())) continue;
            dataRowCount++;
            for (int c = 1; c < lastCol; c++)
            {
                if (IsSummableNumeric(grid[r, c])) colNumericHits[c]++;
            }
        }
        if (dataRowCount < 2) return null;

        int[] operandCols = Enumerable.Range(1, lastCol - 1)
            .Where(c => colNumericHits[c] >= Math.Max(2, (int)Math.Ceiling(dataRowCount * 0.7)))
            .ToArray();
        if (operandCols.Length < 2) return null;

        int sumMatches = 0, diffMatches = 0, prodMatches = 0, checkedRows = 0;
        int[] lastTwo = [operandCols[^2], operandCols[^1]];

        for (int r = 1; r < rows; r++)
        {
            if (TotalRowRegex().IsMatch(grid[r, 0].Trim())) continue;
            if (!TryParseCleanNumber(grid[r, lastCol], out double target, out _)) continue;

            bool allOk = true;
            double sum = 0, a = 0, b = 0;
            foreach (int c in operandCols)
            {
                if (!TryParseCleanNumber(grid[r, c], out double v, out _)) { allOk = false; break; }
                sum += v;
                if (c == lastTwo[0]) a = v;
                if (c == lastTwo[1]) b = v;
            }
            if (!allOk) continue;
            checkedRows++;

            if (Math.Abs(sum - target) <= 0.05) sumMatches++;
            if (Math.Abs((a - b) - target) <= 0.05) diffMatches++;
            if (Math.Abs((a * b) - target) <= Math.Max(0.05, Math.Abs(target) * 0.0005)) prodMatches++;
        }

        if (checkedRows >= 2 && prodMatches == checkedRows)
            return new HorizontalFormulaSpec(lastCol, HorizontalOp.Product, lastTwo);
        if (checkedRows >= 2 && diffMatches == checkedRows)
            return new HorizontalFormulaSpec(lastCol, HorizontalOp.Diff, lastTwo);
        if (checkedRows >= 2 && sumMatches == checkedRows)
            return new HorizontalFormulaSpec(lastCol, HorizontalOp.Sum, operandCols);
        return null;
    }

    private static S.Cell BuildTypedExcelCell(
        int colIdx,
        uint rowNum,
        string raw,
        bool isHeader,
        bool forceTotalStyle,
        Action<int, string> trackWidth,
        out double? summableNumeric)
    {
        summableNumeric = null;
        string clean = SanitizeXml(raw.Trim());
        if (clean.Length > 0) trackWidth(colIdx, clean);

        if (isHeader)
            return MakeStringCell(colIdx, rowNum, clean, StyleHeader);

        if (clean.Length == 0)
            return MakeEmptyStyledCell(colIdx, rowNum, forceTotalStyle ? StyleTotalText : StyleText);

        ExcelCellKind kind = ClassifyCellValue(clean, out double numVal, out double oaDate);
        if (kind is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber)
            summableNumeric = numVal;

        return kind switch
        {
            ExcelCellKind.DecimalNumber => MakeNumericCell(colIdx, rowNum, numVal, forceTotalStyle ? StyleTotalNumber : StyleDecimal),
            ExcelCellKind.IntegerNumber => MakeNumericCell(colIdx, rowNum, numVal, forceTotalStyle ? StyleTotalNumber : StyleInteger),
            ExcelCellKind.Percentage => MakeNumericCell(colIdx, rowNum, numVal, StylePercent),
            ExcelCellKind.Date => MakeNumericCell(colIdx, rowNum, oaDate, StyleDate),
            _ => MakeStringCell(colIdx, rowNum, clean, forceTotalStyle ? StyleTotalText : StyleText)
        };
    }

    private static S.Cell MakeEmptyStyledCell(int colIdx, uint rowNum, uint style) => new()
    {
        CellReference = ColumnLetter(colIdx) + rowNum.ToString(CultureInfo.InvariantCulture),
        StyleIndex = style
    };

    private static S.Cell MakeStringCell(int colIdx, uint rowNum, string text, uint style) => new()
    {
        CellReference = ColumnLetter(colIdx) + rowNum.ToString(CultureInfo.InvariantCulture),
        DataType = S.CellValues.InlineString,
        StyleIndex = style,
        InlineString = new S.InlineString(new S.Text(text) { Space = SpaceProcessingModeValues.Preserve })
    };

    private static S.Cell MakeNumericCell(int colIdx, uint rowNum, double value, uint style) => new()
    {
        CellReference = ColumnLetter(colIdx) + rowNum.ToString(CultureInfo.InvariantCulture),
        DataType = S.CellValues.Number,
        StyleIndex = style,
        CellValue = new S.CellValue(value.ToString("G15", CultureInfo.InvariantCulture))
    };

    private static S.Cell MakeFormulaCell(int colIdx, uint rowNum, string formula, double cachedValue, uint style) => new()
    {
        CellReference = ColumnLetter(colIdx) + rowNum.ToString(CultureInfo.InvariantCulture),
        StyleIndex = style,
        CellFormula = new S.CellFormula(formula),
        CellValue = new S.CellValue(cachedValue.ToString("G15", CultureInfo.InvariantCulture))
    };

    private static S.Stylesheet BuildCompleteExcelStylesheet()
    {
        const uint numFmtDecimal = 164;
        const uint numFmtInteger = 165;
        const uint numFmtPercent = 166;
        const uint numFmtDate = 167;

        var numFmts = new S.NumberingFormats(
            new S.NumberingFormat { NumberFormatId = numFmtDecimal, FormatCode = "#,##0.00;(#,##0.00);\"-\"" },
            new S.NumberingFormat { NumberFormatId = numFmtInteger, FormatCode = "#,##0;(#,##0);\"-\"" },
            new S.NumberingFormat { NumberFormatId = numFmtPercent, FormatCode = "0.00%" },
            new S.NumberingFormat { NumberFormatId = numFmtDate, FormatCode = "dd-mmm-yyyy" })
        { Count = 4U };

        var fonts = new S.Fonts(
            new S.Font(new S.FontSize { Val = 10 }, new S.FontName { Val = "Calibri" }),
            new S.Font(new S.Bold(), new S.FontSize { Val = 11 }, new S.Color { Rgb = "FFFFFFFF" }, new S.FontName { Val = "Calibri" }),
            new S.Font(new S.Bold(), new S.FontSize { Val = 10 }, new S.Color { Rgb = "FF1F2937" }, new S.FontName { Val = "Calibri" }),
            new S.Font(new S.Italic(), new S.FontSize { Val = 9.5 }, new S.Color { Rgb = "FF4B5563" }, new S.FontName { Val = "Calibri" }))
        { Count = 4U };

        var fills = new S.Fills(
            new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
            new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FF1F3864" }) { PatternType = S.PatternValues.Solid }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFE8EEF5" }) { PatternType = S.PatternValues.Solid }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFF2F4F8" }) { PatternType = S.PatternValues.Solid }))
        { Count = 5U };

        var borders = new S.Borders(
            new S.Border(new S.LeftBorder(), new S.RightBorder(), new S.TopBorder(), new S.BottomBorder(), new S.DiagonalBorder()),
            new S.Border(
                new S.LeftBorder(new S.Color { Rgb = "FFD9DFE6" }) { Style = S.BorderStyleValues.Thin },
                new S.RightBorder(new S.Color { Rgb = "FFD9DFE6" }) { Style = S.BorderStyleValues.Thin },
                new S.TopBorder(new S.Color { Rgb = "FFD9DFE6" }) { Style = S.BorderStyleValues.Thin },
                new S.BottomBorder(new S.Color { Rgb = "FFD9DFE6" }) { Style = S.BorderStyleValues.Thin },
                new S.DiagonalBorder()),
            new S.Border(
                new S.LeftBorder(new S.Color { Rgb = "FFD9DFE6" }) { Style = S.BorderStyleValues.Thin },
                new S.RightBorder(new S.Color { Rgb = "FFD9DFE6" }) { Style = S.BorderStyleValues.Thin },
                new S.TopBorder(new S.Color { Rgb = "FF4A5568" }) { Style = S.BorderStyleValues.Thin },
                new S.BottomBorder(new S.Color { Rgb = "FF4A5568" }) { Style = S.BorderStyleValues.Double },
                new S.DiagonalBorder()))
        { Count = 3U };

        var cellStyleFormats = new S.CellStyleFormats(
            new S.CellFormat { NumberFormatId = 0U, FontId = 0U, FillId = 0U, BorderId = 0U })
        { Count = 1U };

        var cellFormats = new S.CellFormats(
            new S.CellFormat { NumberFormatId = 0U, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center, WrapText = true }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 1U, FillId = 2U, BorderId = 0U, FormatId = 0U, ApplyFont = true, ApplyFill = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 3U, BorderId = 1U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center, WrapText = true }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = numFmtDecimal, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyNumberFormat = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = numFmtInteger, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyNumberFormat = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = numFmtPercent, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyNumberFormat = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = numFmtDate, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyNumberFormat = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Center, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 4U, BorderId = 2U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = numFmtDecimal, FontId = 2U, FillId = 4U, BorderId = 2U, FormatId = 0U, ApplyNumberFormat = true, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 3U, FillId = 0U, BorderId = 0U, FormatId = 0U, ApplyFont = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true })
        { Count = 10U };

        var cellStyles = new S.CellStyles(
            new S.CellStyle { Name = "Normal", FormatId = 0U, BuiltinId = 0U })
        { Count = 1U };

        return new S.Stylesheet(numFmts, fonts, fills, borders, cellStyleFormats, cellFormats, cellStyles);
    }

    // =======================================================================
    // 3. Built-In Strict OOXML Schema & Circular-Reference Audit Validators
    // =======================================================================

    public static List<string> ValidateOpenXmlSchema(OpenXmlPackage package)
    {
        var validator = new OpenXmlValidator(FileFormatVersions.Office2021);
        var errors = new List<string>();
        foreach (ValidationErrorInfo err in validator.Validate(package))
            errors.Add($"{err.Path?.XPath}: {err.Description}");
        return errors;
    }

    public static List<string> FindCircularReferences(SpreadsheetDocument doc)
    {
        var cycles = new List<string>();
        if (doc.WorkbookPart is null) return cycles;

        foreach (WorksheetPart wsPart in doc.WorkbookPart.WorksheetParts)
        {
            var graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (wsPart.Worksheet is null) continue;
            foreach (S.Cell cell in wsPart.Worksheet.Descendants<S.Cell>())
            {
                if (cell.CellFormula is null || string.IsNullOrWhiteSpace(cell.CellReference?.Value)) continue;
                string cellRef = cell.CellReference.Value.ToUpperInvariant();
                string formula = cell.CellFormula.Text ?? string.Empty;

                var deps = new List<string>();
                foreach (Match m in CellRefOrRangeRegex().Matches(formula))
                {
                    string c1 = m.Groups[1].Value.ToUpperInvariant();
                    int r1 = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (m.Groups[3].Success)
                    {
                        string c2 = m.Groups[3].Value.ToUpperInvariant();
                        int r2 = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
                        int colA = ColumnIndexFromLetters(c1);
                        int colB = ColumnIndexFromLetters(c2);
                        long rangeCells = (long)(Math.Abs(colB - colA) + 1) * (Math.Abs(r2 - r1) + 1);
                        if (rangeCells <= 10_000)
                        {
                            for (int col = Math.Min(colA, colB); col <= Math.Max(colA, colB); col++)
                            {
                                for (int row = Math.Min(r1, r2); row <= Math.Max(r1, r2); row++)
                                    deps.Add($"{ColumnLetter(col)}{row}");
                            }
                        }
                    }
                    else
                    {
                        deps.Add($"{c1}{r1}");
                    }
                }
                graph[cellRef] = deps;
            }

            var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool HasCycle(string node, Stack<string> path)
            {
                state[node] = 1;
                path.Push(node);
                if (graph.TryGetValue(node, out var neighbors))
                {
                    foreach (string next in neighbors)
                    {
                        int st = state.GetValueOrDefault(next, 0);
                        if (st == 1)
                        {
                            cycles.Add($"Circular reference: {string.Join(" -> ", path.Reverse())} -> {next}");
                            return true;
                        }
                        if (st == 0 && graph.ContainsKey(next) && HasCycle(next, path))
                            return true;
                    }
                }
                path.Pop();
                state[node] = 2;
                return false;
            }

            foreach (string node in graph.Keys)
            {
                if (state.GetValueOrDefault(node, 0) == 0)
                    HasCycle(node, new Stack<string>());
            }
        }

        return cycles;
    }

    // -----------------------------------------------------------------------
    // Classification & Layout Helpers
    // -----------------------------------------------------------------------

    public static ExcelCellKind ClassifyCellValue(string raw, out double numericValue, out double oaDate)
    {
        numericValue = 0;
        oaDate = 0;
        string s = raw.Trim();
        if (s.Length == 0 || s.Length > 28 || s.Contains('\n')) return ExcelCellKind.Text;

        if ((s.Contains('-') || s.Contains('/') || s.Contains('.') || s.Contains(' ')) &&
            DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt) &&
            dt.Year >= 1950 && dt.Year <= 2100)
        {
            oaDate = dt.ToOADate();
            return ExcelCellKind.Date;
        }

        if (s.EndsWith('%') && s.Length <= 10)
        {
            string core = s[..^1].Trim().Replace(",", "");
            if (double.TryParse(core, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double pct))
            {
                numericValue = pct / 100.0;
                return ExcelCellKind.Percentage;
            }
        }

        if (TryParseCleanNumber(s, out double parsed, out bool hasDecimals))
        {
            numericValue = parsed;
            return hasDecimals ? ExcelCellKind.DecimalNumber : ExcelCellKind.IntegerNumber;
        }

        return ExcelCellKind.Text;
    }

    private static bool IsSummableNumeric(string raw)
    {
        var k = ClassifyCellValue(raw, out _, out _);
        return k is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber;
    }

    private static bool RowLooksNumeric(string[,] grid, int row, int cols)
    {
        int nums = 0;
        for (int c = 1; c < cols; c++)
        {
            if (IsSummableNumeric(grid[row, c])) nums++;
        }
        return nums >= 1;
    }

    private static bool TryParseCleanNumber(string raw, out double value, out bool hasDecimals)
    {
        value = 0;
        hasDecimals = false;
        string s = raw.Trim();
        if (s.Length == 0 || s.Length > 24 || s.Contains('\n')) return false;
        if (s.Length > 1 && s[0] == '0' && s[1] != '.') return false;

        bool negative = false;
        if (s.StartsWith('(') && s.EndsWith(')') && s.Length > 2)
        {
            negative = true;
            s = s[1..^1].Trim();
        }
        s = s.Replace("₹", "").Replace("INR", "").Replace("Rs.", "").Replace("Rs", "").Replace("$", "").Replace(",", "").Trim();
        if (s.Length == 0 || s.Contains(' ')) return false;

        hasDecimals = s.Contains('.');
        if (double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double parsed) &&
            !double.IsNaN(parsed) && !double.IsInfinity(parsed))
        {
            if (!hasDecimals && !raw.Contains(',') && parsed >= 1000000000) return false;
            value = negative ? -Math.Abs(parsed) : parsed;
            return true;
        }
        return false;
    }

    private static double ComputeMedianBlockGap(List<PageBlock> blocks)
    {
        if (blocks.Count < 2) return 12.0;
        var gaps = new List<double>();
        for (int i = 1; i < blocks.Count; i++)
        {
            double g = blocks[i - 1].BottomY - blocks[i].TopY;
            if (g > 0.5 && g < 100.0) gaps.Add(g);
        }
        if (gaps.Count == 0) return 10.0;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }

    private static int ComputeBeforeSpacingTwips(double prevBottomY, double nextTopY, double medianGap)
    {
        double gapPt = Math.Max(0, prevBottomY - nextTopY);
        if (gapPt <= medianGap * 1.25) return 20;
        double extraPt = Math.Min(gapPt - medianGap * 0.55, 36.0);
        return (int)Math.Round(extraPt * 20.0);
    }

    private static bool IsJustifiedParagraph(List<LinePageBlock> lines, double pageMaxR)
    {
        int fullRight = 0;
        for (int i = 0; i < lines.Count - 1; i++)
        {
            if (Math.Abs(pageMaxR - lines[i].Line.Right) <= 6.0) fullRight++;
        }
        return fullRight >= Math.Max(1, lines.Count - 1);
    }

    internal static W.JustificationValues DetectTableCellAlignment(IReadOnlyList<VisualLine> lines, double cellLeft, double cellRight)
    {
        if (lines.Count == 0) return W.JustificationValues.Left;

        // If every line hugs the right border while at least one has noticeable left whitespace -> Right-aligned
        bool allHugRight = lines.All(l => (cellRight - l.Right) <= 10.0);
        bool anyLeftGap = lines.Any(l => (l.Left - cellLeft) > Math.Max(9.0, (cellRight - l.Right) + 4.5));
        if (allHugRight && anyLeftGap) return W.JustificationValues.Right;

        // If every line hugs the left border -> Left-aligned
        if (lines.All(l => (l.Left - cellLeft) <= 10.0))
        {
            if (lines.Count == 1)
            {
                var k = ClassifyCellValue(lines[0].PlainText, out _, out _);
                if (k is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber or ExcelCellKind.Percentage)
                    return W.JustificationValues.Right;
            }
            return W.JustificationValues.Left;
        }

        if (lines.Count == 1)
        {
            var k = ClassifyCellValue(lines[0].PlainText, out _, out _);
            if (k is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber or ExcelCellKind.Percentage)
                return W.JustificationValues.Right;
        }

        // Check consistent horizontal centering across all lines in the cell
        double span = Math.Max(30.0, cellRight - cellLeft);
        if (lines.All(l => Math.Abs((l.Left - cellLeft) - (cellRight - l.Right)) <= Math.Max(6.0, span * 0.14)))
            return W.JustificationValues.Center;

        if (lines.Count == 1 && ClassifyCellValue(lines[0].PlainText, out _, out _) == ExcelCellKind.Date)
            return W.JustificationValues.Center;
        return DetectLineAlignment(lines[0], cellLeft, cellRight);
    }

    private static W.JustificationValues DetectLineAlignment(VisualLine line, double minL, double maxR)
    {
        double span = Math.Max(40.0, maxR - minL);
        double leftOff = line.Left - minL;
        double rightOff = maxR - line.Right;
        if (rightOff <= 9.0 && leftOff > rightOff + 6.0 && leftOff > span * 0.16)
            return W.JustificationValues.Right;
        if (leftOff > span * 0.14 && Math.Abs(leftOff - rightOff) < span * 0.14)
            return W.JustificationValues.Center;
        return W.JustificationValues.Left;
    }

    private static bool IsNearWhiteHex(string hex)
    {
        if (hex.Length != 6) return false;
        if (int.TryParse(hex[..2], NumberStyles.HexNumber, null, out int r) &&
            int.TryParse(hex[2..4], NumberStyles.HexNumber, null, out int g) &&
            int.TryParse(hex[4..6], NumberStyles.HexNumber, null, out int b))
            return r > 225 && g > 225 && b > 225;
        return false;
    }

    private static bool IsDarkHex(string hex)
    {
        if (hex.Length != 6) return false;
        if (int.TryParse(hex[..2], NumberStyles.HexNumber, null, out int r) &&
            int.TryParse(hex[2..4], NumberStyles.HexNumber, null, out int g) &&
            int.TryParse(hex[4..6], NumberStyles.HexNumber, null, out int b))
            return (0.299 * r + 0.587 * g + 0.114 * b) < 120.0;
        return false;
    }

    private static string ColumnLetter(int zeroBased)
    {
        var sb = new StringBuilder();
        int n = zeroBased;
        while (n >= 0)
        {
            sb.Insert(0, (char)('A' + (n % 26)));
            n = (n / 26) - 1;
        }
        return sb.ToString();
    }

    private static int ColumnIndexFromLetters(string letters)
    {
        int col = 0;
        foreach (char c in letters)
            col = col * 26 + (c - 'A' + 1);
        return col - 1;
    }

    private static List<StyledTextSpan> MapOcrWordsToStyledSpans(OcrPageResult ocr, PdfPageSize sz, PageCoordMap coordMap)
    {
        double sx = sz.WidthPt / Math.Max(1, ocr.ImageWidth);
        double sy = sz.HeightPt / Math.Max(1, ocr.ImageHeight);
        var list = new List<StyledTextSpan>(ocr.Words.Count);
        foreach (OcrWordBox w in ocr.Words)
        {
            double l, r, b, t, estH;
            if (coordMap.IsValid)
            {
                System.Windows.Point p1 = coordMap.DipToPdf(new System.Windows.Point(w.X, w.Y));
                System.Windows.Point p2 = coordMap.DipToPdf(new System.Windows.Point(w.X + w.Width, w.Y));
                System.Windows.Point p3 = coordMap.DipToPdf(new System.Windows.Point(w.X, w.Y + w.Height));
                System.Windows.Point p4 = coordMap.DipToPdf(new System.Windows.Point(w.X + w.Width, w.Y + w.Height));
                l = Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X));
                r = Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X));
                b = Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y));
                t = Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y));
                estH = Math.Max(6.0, Math.Min(r - l, t - b) > 0 ? (t - b) : w.Height * sy);
            }
            else
            {
                l = w.X * sx;
                r = (w.X + w.Width) * sx;
                b = sz.HeightPt - (w.Y + w.Height) * sy;
                t = sz.HeightPt - w.Y * sy;
                estH = w.Height * sy;
            }
            list.Add(new StyledTextSpan(l, r, b, t, w.Text, "Calibri", Math.Clamp(estH * 0.85, 7.5, 22.0), false, false, false, "1F1F1F"));
        }
        return list;
    }

    private static string SanitizeXml(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (ch == '\t' || ch == '\n' || ch == '\r' || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Detects distinct multi-column horizontal gutters on a page so multi-column notices/reports
    /// order left-to-right columns cleanly instead of stitching side-by-side columns onto one row.
    /// </summary>
    internal static List<(double Left, double Right)> DetectHorizontalColumns(
        IReadOnlyList<(double Left, double Right, double Top, double Bottom)> boxes,
        double pageWidthPt,
        int minColumns = 2)
    {
        var cols = new List<(double Left, double Right)>();
        if (boxes.Count < 6 || pageWidthPt <= 40) return cols;

        // Build 2pt horizontal occupancy histogram across page width
        int bins = Math.Max(20, (int)Math.Ceiling(pageWidthPt / 2.0));
        var occ = new int[bins];
        foreach (var b in boxes)
        {
            double w = b.Right - b.Left;
            if (w <= 0 || w > pageWidthPt * 0.62) continue;
            int s = Math.Clamp((int)Math.Floor(b.Left / 2.0), 0, bins - 1);
            int e = Math.Clamp((int)Math.Ceiling(b.Right / 2.0) - 1, s, bins - 1);
            for (int i = s; i <= e; i++) occ[i]++;
        }

        // Find vertical whitespace gutters (>14pt wide with near-zero occupancy) in central 75% of page
        int searchStart = (int)(bins * 0.14);
        int searchEnd = (int)(bins * 0.86);
        int gutterStart = -1;
        var cutXs = new List<double>();
        for (int i = searchStart; i <= searchEnd; i++)
        {
            if (occ[i] <= 1)
            {
                if (gutterStart < 0) gutterStart = i;
            }
            else if (gutterStart >= 0)
            {
                double gutterW = (i - gutterStart) * 2.0;
                if (gutterW >= 14.0)
                    cutXs.Add(((gutterStart + i) * 0.5) * 2.0);
                gutterStart = -1;
            }
        }

        if (cutXs.Count == 0) return cols;

        double prevX = 0;
        foreach (double cx in cutXs)
        {
            int cnt = boxes.Count(b => ((b.Left + b.Right) * 0.5) >= prevX && ((b.Left + b.Right) * 0.5) < cx);
            if (cnt >= 3) cols.Add((prevX, cx));
            prevX = cx;
        }
        int tailCnt = boxes.Count(b => ((b.Left + b.Right) * 0.5) >= prevX);
        if (tailCnt >= 3) cols.Add((prevX, pageWidthPt));

        return cols.Count >= minColumns ? cols : [];
    }
}
