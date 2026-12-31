using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace KoraKagaz;

public sealed record DetectedTableGrid(
    int PageIndex,
    PdfRect TableBounds,
    List<double> RowEdgesY,   // Descending PDF Y (top border -> bottom border)
    List<double> ColEdgesX,   // Ascending PDF X (left border -> right border)
    bool IsRasterTable,
    bool HasMergedCellWarning,
    string Summary)
{
    public int RowCount => Math.Max(0, RowEdgesY.Count - 1);
    public int ColCount => Math.Max(0, ColEdgesX.Count - 1);

    public PdfRect GetRowRect(int rowIdx)
    {
        if (rowIdx < 0 || rowIdx >= RowCount) return TableBounds;
        return new PdfRect(TableBounds.Left, RowEdgesY[rowIdx], TableBounds.Right, RowEdgesY[rowIdx + 1]);
    }

    public PdfRect GetColRect(int colIdx)
    {
        if (colIdx < 0 || colIdx >= ColCount) return TableBounds;
        return new PdfRect(ColEdgesX[colIdx], TableBounds.Top, ColEdgesX[colIdx + 1], TableBounds.Bottom);
    }
}

public static partial class PdfOperations
{
    /// <summary>
    /// Detects table row dividers (descending PDF Y) and column dividers (ascending PDF X) inside <paramref name="regionRect"/>.
    /// Uses native PDFium vector segments + text layout clustering for digital PDFs, and 240 DPI line/gutter projection for scanned PDFs.
    /// </summary>
    public static DetectedTableGrid DetectTableGridOnPage(PdfEngine engine, int pageIndex, PdfRect regionRect)
    {
        PdfRect norm = NormalizePdfRect(regionRect);
        double w = norm.Right - norm.Left;
        double h = norm.Top - norm.Bottom;
        if (pageIndex < 0 || pageIndex >= engine.PageCount || w < 18.0 || h < 14.0)
            return new DetectedTableGrid(pageIndex, norm, [norm.Top, norm.Bottom], [norm.Left, norm.Right], false, false, "Region too small");

        PageVectorGraphics vec = engine.GetPageVectorGraphics(pageIndex);
        PageTextLayout textLayout = engine.GetTextLayout(pageIndex);

        // 1. Collect vector horizontal & vertical lines overlapping the selected region
        var rawY = new List<double>();
        var rawX = new List<double>();
        int partialHLines = 0;
        int partialVLines = 0;

        foreach ((double y, double x1, double x2) in Joined(vec.HLines.Select(l => (l.Y, Math.Min(l.X1, l.X2), Math.Max(l.X1, l.X2)))))
        {
            if (y < norm.Bottom - 3.0 || y > norm.Top + 3.0) continue;
            double overlap = Math.Min(x2, norm.Right + 2.0) - Math.Max(x1, norm.Left - 2.0);
            if (overlap >= w * 0.42)
                rawY.Add(y);
            else if (overlap >= w * 0.12 && y > norm.Bottom + 4.0 && y < norm.Top - 4.0)
                partialHLines++;
        }

        foreach ((double x, double y1, double y2) in Joined(vec.VLines.Select(l => (l.X, Math.Min(l.Y1, l.Y2), Math.Max(l.Y1, l.Y2)))))
        {
            if (x < norm.Left - 3.0 || x > norm.Right + 3.0) continue;
            double overlap = Math.Min(y2, norm.Top + 2.0) - Math.Max(y1, norm.Bottom - 2.0);
            if (overlap >= h * 0.42)
                rawX.Add(x);
            else if (overlap >= h * 0.12 && x > norm.Left + 4.0 && x < norm.Right - 4.0)
                partialVLines++;
        }

        List<double> rowEdges = ClusterSortedValues(rawY, tol: 3.0, descending: true);
        List<double> colEdges = ClusterSortedValues(rawX, tol: 3.0, descending: false);

        // Collect text boxes inside region for borderless/hybrid detection
        var textBoxes = new List<PdfRect>();
        for (int ci = 0; ci < textLayout.CharCount; ci++)
        {
            TextCharBox ch = textLayout.Chars[ci];
            if (!ch.HasBox || ch.Right <= ch.Left || ch.Top <= ch.Bottom) continue;
            double cx = ch.MidX;
            double cy = ch.MidY;
            if (cx >= norm.Left - 1.0 && cx <= norm.Right + 1.0 && cy >= norm.Bottom - 1.0 && cy <= norm.Top + 1.0)
                textBoxes.Add(new PdfRect(ch.Left, ch.Top, ch.Right, ch.Bottom));
        }

        bool isRaster = rowEdges.Count < 2 && colEdges.Count < 2 && textBoxes.Count < 4;
        if (isRaster)
        {
            return DetectRasterTableGrid(engine, pageIndex, norm);
        }

        // Tighten outer table bounds to detected outer borders if close to selection
        double tTop = rowEdges.Count >= 2 ? Math.Max(norm.Top - 12.0, rowEdges[0]) : norm.Top;
        double tBot = rowEdges.Count >= 2 ? Math.Min(norm.Bottom + 12.0, rowEdges[^1]) : norm.Bottom;
        double tLeft = colEdges.Count >= 2 ? Math.Max(norm.Left - 12.0, colEdges[0]) : norm.Left;
        double tRight = colEdges.Count >= 2 ? Math.Min(norm.Right + 12.0, colEdges[^1]) : norm.Right;

        if (rowEdges.Count >= 2)
        {
            tTop = rowEdges[0];
            tBot = rowEdges[^1];
        }
        if (colEdges.Count >= 2)
        {
            tLeft = colEdges[0];
            tRight = colEdges[^1];
        }

        // Supplement missing row edges from text baseline clusters (for borderless/horizontal-minimal tables)
        if (rowEdges.Count < 3 && textBoxes.Count >= 4)
        {
            List<double> textRows = InferRowEdgesFromText(textBoxes, tTop, tBot);
            if (textRows.Count > rowEdges.Count)
                rowEdges = textRows;
        }
        EnsureBoundary(rowEdges, tTop, descending: true);
        EnsureBoundary(rowEdges, tBot, descending: true);

        // Supplement missing column edges from vertical whitespace gutters between text spans
        if (colEdges.Count < 3 && textBoxes.Count >= 4)
        {
            List<double> textCols = InferColEdgesFromText(textBoxes, tLeft, tRight);
            if (textCols.Count > colEdges.Count)
                colEdges = textCols;
        }
        EnsureBoundary(colEdges, tLeft, descending: false);
        EnsureBoundary(colEdges, tRight, descending: false);

        var bounds = new PdfRect(colEdges[0], rowEdges[0], colEdges[^1], rowEdges[^1]);
        bool mergedWarn = partialHLines >= 2 || partialVLines >= 2;
        int rCount = Math.Max(0, rowEdges.Count - 1);
        int cCount = Math.Max(0, colEdges.Count - 1);
        string summary = $"Detected {Words.N(rCount, "row")} × {Words.N(cCount, "col")} (vector)" + (mergedWarn ? " · merged cells detected" : "");
        return new DetectedTableGrid(pageIndex, bounds, rowEdges, colEdges, IsRasterTable: false, mergedWarn, summary);
    }

    private static DetectedTableGrid DetectRasterTableGrid(PdfEngine engine, int pageIndex, PdfRect norm)
    {
        var pageSize = engine.PageSizes[pageIndex];
        const double dpi = 200.0;
        // Drawn the way the file stores the page, so that rows and columns are those of the file, also when the page is shown sideways
        int back = Enumerable.Range(0, 4).First(s =>
        {
            PageCoordMap m = engine.GetPageCoordMap(pageIndex, 100, 100, s);
            Point o = m.DipToPdf(new Point(0, 0)), e = m.DipToPdf(new Point(100, 100));
            return s == 3 || (e.X > o.X && e.Y < o.Y);
        });
        (double seenW, double seenH) = back % 2 == 0 ? (pageSize.WidthPt, pageSize.HeightPt) : (pageSize.HeightPt, pageSize.WidthPt);
        int fullW = Math.Max(64, (int)Math.Round(seenW * dpi / 72.0));
        int fullH = Math.Max(64, (int)Math.Round(seenH * dpi / 72.0));
        Rect area = engine.GetPageCoordMap(pageIndex, fullW, fullH, back).PdfRectToDip(norm);

        int cropX = Math.Clamp((int)Math.Floor(area.X), 0, fullW - 2);
        int cropY = Math.Clamp((int)Math.Floor(area.Y), 0, fullH - 2);
        int cropW = Math.Clamp((int)Math.Ceiling(area.Width), 4, fullW - cropX);
        int cropH = Math.Clamp((int)Math.Ceiling(area.Height), 4, fullH - cropY);

        var bmp = engine.RenderPageClipped(pageIndex, fullW, fullH, cropX, cropY, cropW, cropH, back, dpi, forPrint: false, lcdText: false);
        int stride = cropW * 4;
        byte[] pixels = new byte[stride * cropH];
        bmp.CopyPixels(pixels, stride, 0);

        // Dark-pixel projection profiles to locate ruled lines or whitespace gutters
        double[] rowDark = new double[cropH];
        double[] colDark = new double[cropW];
        for (int y = 0; y < cropH; y++)
        {
            int rowOff = y * stride;
            int dark = 0;
            for (int x = 0; x < cropW; x++)
            {
                int i = rowOff + x * 4;
                int lum = (pixels[i] * 114 + pixels[i + 1] * 587 + pixels[i + 2] * 299) / 1000;
                if (lum < 190)
                {
                    dark++;
                    colDark[x]++;
                }
            }
            rowDark[y] = (double)dark / cropW;
        }
        for (int x = 0; x < cropW; x++)
            colDark[x] /= cropH;

        var rawY = new List<double>();
        for (int y = 0; y < cropH; y++)
        {
            if (rowDark[y] >= 0.45)
                rawY.Add(norm.Top - (y * 72.0 / dpi));
        }

        var rawX = new List<double>();
        for (int x = 0; x < cropW; x++)
        {
            if (colDark[x] >= 0.45)
                rawX.Add(norm.Left + (x * 72.0 / dpi));
        }

        List<double> rowEdges = ClusterSortedValues(rawY, tol: 4.5, descending: true);
        List<double> colEdges = ClusterSortedValues(rawX, tol: 4.5, descending: false);

        // Fallback to whitespace band midpoints if scanned table has no drawn rules
        if (rowEdges.Count < 3)
        {
            var bandEdges = FindWhitespaceMidpoints(rowDark, isYAxis: true, norm.Top, norm.Bottom, dpi);
            if (bandEdges.Count > rowEdges.Count) rowEdges = bandEdges;
        }
        if (colEdges.Count < 3)
        {
            var bandEdges = FindWhitespaceMidpoints(colDark, isYAxis: false, norm.Left, norm.Right, dpi);
            if (bandEdges.Count > colEdges.Count) colEdges = bandEdges;
        }

        EnsureBoundary(rowEdges, norm.Top, descending: true);
        EnsureBoundary(rowEdges, norm.Bottom, descending: true);
        EnsureBoundary(colEdges, norm.Left, descending: false);
        EnsureBoundary(colEdges, norm.Right, descending: false);

        var bounds = new PdfRect(colEdges[0], rowEdges[0], colEdges[^1], rowEdges[^1]);
        int rCount = Math.Max(0, rowEdges.Count - 1);
        int cCount = Math.Max(0, colEdges.Count - 1);
        return new DetectedTableGrid(pageIndex, bounds, rowEdges, colEdges, IsRasterTable: true, false, $"Detected {Words.N(rCount, "row")} × {Words.N(cCount, "col")} (scanned)");
    }

    private static List<double> FindWhitespaceMidpoints(double[] darkRatio, bool isYAxis, double startCoord, double endCoord, double dpi)
    {
        var result = new List<double>();
        bool inInk = false;
        int inkStart = 0;
        var bands = new List<(int Start, int End)>();
        for (int i = 0; i < darkRatio.Length; i++)
        {
            bool hasInk = darkRatio[i] > 0.018;
            if (hasInk && !inInk) { inInk = true; inkStart = i; }
            else if (!hasInk && inInk)
            {
                if (i - inkStart >= 5) bands.Add((inkStart, i - 1));
                inInk = false;
            }
        }
        if (inInk && darkRatio.Length - inkStart >= 5) bands.Add((inkStart, darkRatio.Length - 1));
        if (bands.Count < 2) return result;

        result.Add(startCoord);
        for (int b = 0; b < bands.Count - 1; b++)
        {
            double midPx = (bands[b].End + bands[b + 1].Start) * 0.5;
            double pt = isYAxis ? startCoord - (midPx * 72.0 / dpi) : startCoord + (midPx * 72.0 / dpi);
            result.Add(pt);
        }
        result.Add(endCoord);
        return result;
    }

    private static List<double> InferRowEdgesFromText(List<PdfRect> boxes, double tTop, double tBot)
    {
        // Group characters into horizontal text lines by Y center
        var sorted = boxes.OrderByDescending(b => (b.Top + b.Bottom) * 0.5).ToList();
        var lineBands = new List<(double Top, double Bot)>();
        foreach (PdfRect b in sorted)
        {
            double cy = (b.Top + b.Bottom) * 0.5;
            if (lineBands.Count == 0 || cy < lineBands[^1].Bot - 2.5)
            {
                lineBands.Add((b.Top, b.Bottom));
            }
            else
            {
                var last = lineBands[^1];
                lineBands[^1] = (Math.Max(last.Top, b.Top), Math.Min(last.Bot, b.Bottom));
            }
        }
        if (lineBands.Count < 2) return [tTop, tBot];
        var edges = new List<double> { Math.Max(tTop, lineBands[0].Top + 2.0) };
        for (int i = 0; i < lineBands.Count - 1; i++)
            edges.Add((lineBands[i].Bot + lineBands[i + 1].Top) * 0.5);
        edges.Add(Math.Min(tBot, lineBands[^1].Bot - 2.0));
        return edges;
    }

    private static List<double> InferColEdgesFromText(List<PdfRect> boxes, double tLeft, double tRight)
    {
        int bins = Math.Clamp((int)Math.Ceiling(tRight - tLeft), 20, 900);
        bool[] occupied = new bool[bins];
        double scale = bins / Math.Max(1.0, tRight - tLeft);
        foreach (PdfRect b in boxes)
        {
            int x0 = Math.Clamp((int)Math.Floor((b.Left - tLeft) * scale), 0, bins - 1);
            int x1 = Math.Clamp((int)Math.Ceiling((b.Right - tLeft) * scale), 0, bins - 1);
            for (int x = x0; x <= x1; x++) occupied[x] = true;
        }

        var edges = new List<double> { tLeft };
        int gapStart = -1;
        for (int x = 0; x < bins; x++)
        {
            if (!occupied[x])
            {
                if (gapStart < 0) gapStart = x;
            }
            else
            {
                if (gapStart > 0 && x - gapStart >= (int)Math.Ceiling(7.0 * scale))
                {
                    double midPt = tLeft + ((gapStart + x) * 0.5) / scale;
                    if (midPt - edges[^1] >= 16.0 && tRight - midPt >= 16.0)
                        edges.Add(midPt);
                }
                gapStart = -1;
            }
        }
        edges.Add(tRight);
        return edges;
    }

    /// <summary>Lines drawn cell by cell are one line: pieces that lie on each other or touch are put together. (place, from, to)</summary>
    private static List<(double At, double From, double To)> Joined(IEnumerable<(double At, double From, double To)> pieces)
    {
        var lines = new List<(double At, double From, double To)>();
        foreach (var p in pieces.OrderBy(p => p.From))
        {
            int i = lines.FindIndex(l => Math.Abs(l.At - p.At) <= 1.5 && p.From <= l.To + 2.0);
            if (i < 0) lines.Add(p);
            else lines[i] = lines[i] with { To = Math.Max(lines[i].To, p.To) };
        }
        return lines;
    }

    private static List<double> ClusterSortedValues(List<double> values, double tol, bool descending)
    {
        if (values.Count == 0) return [];
        values.Sort();
        if (descending) values.Reverse();
        var merged = new List<double> { values[0] };
        double sum = values[0];
        int count = 1;
        for (int i = 1; i < values.Count; i++)
        {
            if (Math.Abs(values[i] - (sum / count)) <= tol)
            {
                sum += values[i];
                count++;
                merged[^1] = sum / count;
            }
            else
            {
                merged.Add(values[i]);
                sum = values[i];
                count = 1;
            }
        }
        return merged;
    }

    private static void EnsureBoundary(List<double> edges, double bound, bool descending)
    {
        if (edges.Count == 0) { edges.Add(bound); return; }
        if (descending)
        {
            if (bound > edges[0] + 4.0) edges.Insert(0, bound);
            else if (bound < edges[^1] - 4.0) edges.Add(bound);
        }
        else
        {
            if (bound < edges[0] - 4.0) edges.Insert(0, bound);
            else if (bound > edges[^1] + 4.0) edges.Add(bound);
        }
    }

    /// <summary>
    /// Deletes a selected row or column from a detected PDF table and seamlessly reflows remaining rows upward
    /// (or remaining columns leftward) while cleanly trimming borders so the table looks unedited.
    /// Supports both native vector PDFs (zero-blur FPDFPageObj_Transform) and scanned raster PDFs (300 DPI seam stitch).
    /// </summary>
    public static byte[] ReflowDeleteTableRowOrColumn(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        DetectedTableGrid grid,
        int deleteRowIndex = -1,
        int deleteColIndex = -1,
        bool shiftContentBelow = true)
    {
        bool delRow = deleteRowIndex >= 0 && deleteRowIndex < grid.RowCount;
        bool delCol = !delRow && deleteColIndex >= 0 && deleteColIndex < grid.ColCount;
        if (!delRow && !delCol) return pdfBytes;

        var sw = Stopwatch.StartNew();

        if (grid.IsRasterTable)
            return ReflowDeleteRasterTable(pdfBytes, password, pageIndex, grid, delRow ? deleteRowIndex : -1, delCol ? deleteColIndex : -1, sw);

        // Unwrap any Form XObjects so nested table glyphs and lines can be individually removed and translated
        byte[] working = TryUnwrapFormXObjectsOnPage(pdfBytes, password, pageIndex, out byte[] unwrapped)
            ? unwrapped
            : pdfBytes;

        PdfRect tBounds = grid.TableBounds;
        double tL = tBounds.Left, tR = tBounds.Right, tB = tBounds.Bottom, tT = tBounds.Top;
        double tableW = Math.Max(4.0, tR - tL);
        double tableH = Math.Max(4.0, tT - tB);

        // Step 1: Surgically delete all text strictly inside the deleted row or column (zero copyable ghost text)
        PdfRect deleteBand = delRow ? grid.GetRowRect(deleteRowIndex) : grid.GetColRect(deleteColIndex);
        PdfRect textStripBand = delRow
            ? new PdfRect(tL + 0.5, deleteBand.Top - 0.5, tR - 0.5, deleteBand.Bottom + 0.5)
            : new PdfRect(deleteBand.Left + 0.5, tT - 0.5, deleteBand.Right - 0.5, tB + 0.5);

        working = DeleteTextSelectionOnPage(working, password, pageIndex, [textStripBand]);

        // Step 2: Native vector object removal, translation, and border shortening
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(working, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount) return working;

            Color[] sampled = SampleBackgroundColorsBatchLocked(src.Doc, pageIndex, [tBounds], [0]);
            Color paperBg = sampled.Length > 0 ? sampled[0] : Colors.White;

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) return working;

            int removedCount = 0;
            int shiftedCount = 0;
            int trimmedBorders = 0;

            try
            {
                double pageW = PdfiumNative.FPDF_GetPageWidth(page);
                double pageH = PdfiumNative.FPDF_GetPageHeight(page);
                const double tol = 2.4;

                if (delRow)
                {
                    double rowTop = grid.RowEdgesY[deleteRowIndex];
                    double rowBot = grid.RowEdgesY[deleteRowIndex + 1];
                    double deltaH = rowTop - rowBot;
                    if (deltaH < 1.5) return working;

                    int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                    for (int i = objCount - 1; i >= 0; i--)
                    {
                        IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                        if (obj == IntPtr.Zero) continue;
                        if (!PdfiumNative.FPDFPageObj_GetBounds(obj, out float ol, out float ob, out float orr, out float ot))
                            continue;

                        double ow = orr - ol;
                        double oh = ot - ob;
                        // Protect full-page backgrounds, watermarks, or outer page frames
                        if (ow > pageW * 0.90 && oh > pageH * 0.72) continue;

                        bool inTableX = ol >= tL - 6.0 && orr <= tR + 6.0;
                        int type = PdfiumNative.FPDFPageObj_GetType(obj);

                        // A. Object strictly inside the deleted row -> remove cleanly
                        if (inTableX && ob >= rowBot - tol && ot <= rowTop + tol)
                        {
                            // Keep top border of deleted row if it's row 0? No, row below shifts up to become the new top!
                            // Exception: if deleting the LAST row, keep its top border because that becomes the new table bottom border!
                            bool isLastRowTopBorder = (deleteRowIndex == grid.RowCount - 1) && oh <= 3.5 && Math.Abs((ob + ot) * 0.5 - rowTop) <= 2.2;
                            if (!isLastRowTopBorder)
                            {
                                if (PdfiumNative.FPDFPage_RemoveObject(page, obj))
                                {
                                    PdfiumNative.FPDFPageObj_Destroy(obj);
                                    removedCount++;
                                }
                            }
                            continue;
                        }

                        // B. Full/multi-row vertical column rule crossing the deleted row -> shorten cleanly by deltaH from the bottom!
                        if (type == PdfiumNative.FPDF_PAGEOBJ_PATH && inTableX && ow <= 4.5 && oh > deltaH + 2.0 &&
                            ob < rowBot + tol && ot > rowTop - tol)
                        {
                            double sy = Math.Max(0.05, (oh - deltaH) / oh);
                            // Keep top anchor `ot` fixed so bottom moves UP from `ob` to `ob + deltaH`
                            PdfiumNative.FPDFPageObj_Transform(obj, 1.0, 0.0, 0.0, sy, 0.0, ot * (1.0 - sy));
                            trimmedBorders++;
                            continue;
                        }

                        // C. Table object strictly below the deleted row -> shift UP by +deltaH
                        if (inTableX && ot <= rowBot + tol && ob >= tB - 6.0)
                        {
                            PdfiumNative.FPDFPageObj_Transform(obj, 1.0, 0.0, 0.0, 1.0, 0.0, deltaH);
                            shiftedCount++;
                            continue;
                        }

                        // D. Optional: shift normal body content below the table upward (keep bottom page footer >= 48pt safe)
                        if (shiftContentBelow && ot < tB - 2.0 && ob > 48.0 && oh < pageH * 0.65)
                        {
                            PdfiumNative.FPDFPageObj_Transform(obj, 1.0, 0.0, 0.0, 1.0, 0.0, deltaH);
                            shiftedCount++;
                        }
                    }

                    // Clean any residual marks in the vacated strip at the table's old bottom (only when not shifting below-content into it)
                    if (!shiftContentBelow)
                    {
                        var vacated = new PdfRect(tL - 1.5, tB + deltaH - 1.0, tR + 1.5, tB - 1.5);
                        if (vacated.Top - vacated.Bottom >= 1.5)
                            InsertCamouflagePatchLocked(page, vacated, paperBg);
                    }
                }
                else if (delCol)
                {
                    double colL = grid.ColEdgesX[deleteColIndex];
                    double colR = grid.ColEdgesX[deleteColIndex + 1];
                    double deltaW = colR - colL;
                    if (deltaW < 1.5) return working;

                    int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                    for (int i = objCount - 1; i >= 0; i--)
                    {
                        IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                        if (obj == IntPtr.Zero) continue;
                        if (!PdfiumNative.FPDFPageObj_GetBounds(obj, out float ol, out float ob, out float orr, out float ot))
                            continue;

                        double ow = orr - ol;
                        double oh = ot - ob;
                        if (ow > pageW * 0.90 && oh > pageH * 0.72) continue;

                        bool inTableY = ob >= tB - 6.0 && ot <= tT + 6.0;
                        int type = PdfiumNative.FPDFPageObj_GetType(obj);

                        // A. Object strictly inside the deleted column -> remove cleanly
                        if (inTableY && ol >= colL - tol && orr <= colR + tol)
                        {
                            bool isLastColLeftBorder = (deleteColIndex == grid.ColCount - 1) && ow <= 3.5 && Math.Abs((ol + orr) * 0.5 - colL) <= 2.2;
                            if (!isLastColLeftBorder)
                            {
                                if (PdfiumNative.FPDFPage_RemoveObject(page, obj))
                                {
                                    PdfiumNative.FPDFPageObj_Destroy(obj);
                                    removedCount++;
                                }
                            }
                            continue;
                        }

                        // B. Horizontal row border crossing the deleted column -> shorten cleanly from the right by deltaW!
                        if (type == PdfiumNative.FPDF_PAGEOBJ_PATH && inTableY && oh <= 4.5 && ow > deltaW + 2.0 &&
                            ol < colL + tol && orr > colR - tol)
                        {
                            double sx = Math.Max(0.05, (ow - deltaW) / ow);
                            // Keep left anchor `ol` fixed so right end moves LEFT from `orr` to `orr - deltaW`
                            PdfiumNative.FPDFPageObj_Transform(obj, sx, 0.0, 0.0, 1.0, ol * (1.0 - sx), 0.0);
                            trimmedBorders++;
                            continue;
                        }

                        // C. Table object strictly to the right of the deleted column -> shift LEFT by -deltaW
                        if (inTableY && ol >= colR - tol && orr <= tR + 6.0)
                        {
                            PdfiumNative.FPDFPageObj_Transform(obj, 1.0, 0.0, 0.0, 1.0, -deltaW, 0.0);
                            shiftedCount++;
                        }
                    }

                    // Clean vacated right-edge strip
                    var vacated = new PdfRect(tR - deltaW + 1.0, tT + 1.5, tR + 1.5, tB - 1.5);
                    if (vacated.Right - vacated.Left >= 1.5)
                        InsertCamouflagePatchLocked(page, vacated, paperBg);
                }

                PdfiumNative.FPDFPage_GenerateContent(page);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = QpdfGraphicsStates.Keep(working, SavePdfiumDocLocked(src.Doc), password);
            string kind = delRow ? $"row #{deleteRowIndex + 1}" : $"col #{deleteColIndex + 1}";
            AppLogger.Action("TableReflow", $"Reflow-deleted {kind} on page {pageIndex + 1} (removed={removedCount}, shifted={shiftedCount}, trimmedBorders={trimmedBorders}) in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }

    private static byte[] ReflowDeleteRasterTable(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        DetectedTableGrid grid,
        int deleteRowIndex,
        int deleteColIndex,
        Stopwatch sw)
    {
        bool delRow = deleteRowIndex >= 0 && deleteRowIndex < grid.RowCount;
        bool delCol = !delRow && deleteColIndex >= 0 && deleteColIndex < grid.ColCount;
        if (!delRow && !delCol) return pdfBytes;

        PdfRect tBounds = grid.TableBounds;
        PdfRect delBand = delRow ? grid.GetRowRect(deleteRowIndex) : grid.GetColRect(deleteColIndex);

        // Strip any invisible OCR text inside the deleted row/col first
        byte[] working = DeleteTextSelectionOnPage(pdfBytes, password, pageIndex, [delBand]);

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(working, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount) return working;

            Color[] sampled = SampleBackgroundColorsBatchLocked(src.Doc, pageIndex, [tBounds], [0]);
            Color bg = sampled.Length > 0 ? sampled[0] : Colors.White;

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) return working;

            IntPtr renderBmp = IntPtr.Zero;
            IntPtr patchBmp = IntPtr.Zero;
            try
            {
                double pageW = PdfiumNative.FPDF_GetPageWidth(page);
                double pageH = PdfiumNative.FPDF_GetPageHeight(page);
                const double dpi = 300.0;
                int fullW = Math.Max(64, (int)Math.Round(pageW * dpi / 72.0));
                int fullH = Math.Max(64, (int)Math.Round(pageH * dpi / 72.0));

                int cropX = Math.Clamp((int)Math.Floor(tBounds.Left * dpi / 72.0), 0, fullW - 2);
                int cropY = Math.Clamp((int)Math.Floor((pageH - tBounds.Top) * dpi / 72.0), 0, fullH - 2);
                int cropW = Math.Clamp((int)Math.Ceiling((tBounds.Right - tBounds.Left) * dpi / 72.0), 4, fullW - cropX);
                int cropH = Math.Clamp((int)Math.Ceiling((tBounds.Top - tBounds.Bottom) * dpi / 72.0), 4, fullH - cropY);

                renderBmp = PdfiumNative.FPDFBitmap_Create(cropW, cropH, 0);
                if (renderBmp == IntPtr.Zero) return working;
                PdfiumNative.FPDFBitmap_FillRect(renderBmp, 0, 0, cropW, cropH, 0xFFFFFFFF);
                PdfiumNative.FPDF_RenderPageBitmap(renderBmp, page, -cropX, -cropY, fullW, fullH, 0, 0x401);

                int srcStride = PdfiumNative.FPDFBitmap_GetStride(renderBmp);
                IntPtr srcBuf = PdfiumNative.FPDFBitmap_GetBuffer(renderBmp);
                byte[] srcPx = new byte[srcStride * cropH];
                Marshal.Copy(srcBuf, srcPx, 0, srcPx.Length);

                byte[] dstPx = new byte[cropW * 4 * cropH];
                int dstStride = cropW * 4;
                // Pre-fill with sampled paper tone
                for (int p = 0; p < dstPx.Length; p += 4)
                {
                    dstPx[p] = bg.B;
                    dstPx[p + 1] = bg.G;
                    dstPx[p + 2] = bg.R;
                    dstPx[p + 3] = 255;
                }

                if (delRow)
                {
                    int cutTopPx = Math.Clamp((int)Math.Round((tBounds.Top - delBand.Top) * dpi / 72.0), 0, cropH);
                    int cutBotPx = Math.Clamp((int)Math.Round((tBounds.Top - delBand.Bottom) * dpi / 72.0), cutTopPx, cropH);
                    int cutH = cutBotPx - cutTopPx;
                    // Copy rows above cut unchanged
                    for (int y = 0; y < cutTopPx; y++)
                        Buffer.BlockCopy(srcPx, y * srcStride, dstPx, y * dstStride, dstStride);
                    // Copy rows below cut shifted UP by cutH
                    for (int y = cutBotPx; y < cropH; y++)
                        Buffer.BlockCopy(srcPx, y * srcStride, dstPx, (y - cutH) * dstStride, dstStride);
                }
                else
                {
                    int cutLPx = Math.Clamp((int)Math.Round((delBand.Left - tBounds.Left) * dpi / 72.0), 0, cropW);
                    int cutRPx = Math.Clamp((int)Math.Round((delBand.Right - tBounds.Left) * dpi / 72.0), cutLPx, cropW);
                    int cutW = cutRPx - cutLPx;
                    int leftBytes = cutLPx * 4;
                    int rightBytes = Math.Max(0, (cropW - cutRPx) * 4);
                    for (int y = 0; y < cropH; y++)
                    {
                        if (leftBytes > 0)
                            Buffer.BlockCopy(srcPx, y * srcStride, dstPx, y * dstStride, leftBytes);
                        if (rightBytes > 0)
                            Buffer.BlockCopy(srcPx, y * srcStride + cutRPx * 4, dstPx, y * dstStride + (cutRPx - cutW) * 4, rightBytes);
                    }
                }

                patchBmp = PdfiumNative.FPDFBitmap_Create(cropW, cropH, 1);
                if (patchBmp == IntPtr.Zero) return working;
                IntPtr dstBuf = PdfiumNative.FPDFBitmap_GetBuffer(patchBmp);
                int patchStride = PdfiumNative.FPDFBitmap_GetStride(patchBmp);
                for (int y = 0; y < cropH; y++)
                    Marshal.Copy(dstPx, y * dstStride, IntPtr.Add(dstBuf, y * patchStride), dstStride);

                IntPtr imgObj = PdfiumNative.FPDFPageObj_NewImageObj(src.Doc);
                if (imgObj != IntPtr.Zero)
                {
                    if (PdfiumNative.FPDFImageObj_SetBitmap(IntPtr.Zero, 0, imgObj, patchBmp))
                    {
                        double placedL = cropX * 72.0 / dpi;
                        double placedW = cropW * 72.0 / dpi;
                        double placedH = cropH * 72.0 / dpi;
                        double placedB = pageH - ((cropY + cropH) * 72.0 / dpi);
                        PdfiumNative.FPDFImageObj_SetMatrix(imgObj, placedW, 0, 0, placedH, placedL, placedB);
                        PdfiumNative.FPDFPage_InsertObject(page, imgObj);
                        PdfiumNative.FPDFPage_GenerateContent(page);
                    }
                    else
                    {
                        PdfiumNative.FPDFPageObj_Destroy(imgObj);
                    }
                }
            }
            finally
            {
                if (patchBmp != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(patchBmp);
                if (renderBmp != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(renderBmp);
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = QpdfGraphicsStates.Keep(working, SavePdfiumDocLocked(src.Doc), password);
            string kind = delRow ? $"raster row #{deleteRowIndex + 1}" : $"raster col #{deleteColIndex + 1}";
            AppLogger.Action("TableReflow", $"Seamless 300-DPI reflow-deleted {kind} on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
            return result;
        }
    }
}
