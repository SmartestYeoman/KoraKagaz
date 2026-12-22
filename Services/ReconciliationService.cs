using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace KoraKagaz;

public enum ReconcileMatchStatus
{
    ExactMatch,
    ToleranceMatch,
    ValueMismatch,
    OnlyInA,
    OnlyInB
}

public sealed record ReconcileRecord(
    int RecordIndex,
    string ReferenceKey,
    DateTime? Date,
    string Description,
    decimal? Amount,
    string SourceLocator,
    int? PdfPageIndex = null,
    PdfRect? PdfBounds = null);

public sealed record ReconcileOptions(
    decimal AmountTolerance = 1.00m,
    int DateToleranceDays = 3,
    double MinTextSimilarity = 0.60,
    bool MatchByReference = true,
    bool MatchByAmount = true,
    bool MatchByDate = true,
    bool MatchByDescription = true,
    bool UseOcrForScanned = true,
    bool IgnoreSignOnMatch = false);

public sealed record ReconcileMatchRow(
    ReconcileMatchStatus Status,
    double Confidence,
    string MatchedKey,
    ReconcileRecord? ItemA,
    ReconcileRecord? ItemB,
    decimal Variance,
    string Reason)
{
    public string StatusLabel => Status switch
    {
        ReconcileMatchStatus.ExactMatch => "Exact Match",
        ReconcileMatchStatus.ToleranceMatch => "Tolerance Match",
        ReconcileMatchStatus.ValueMismatch => "Value Mismatch",
        ReconcileMatchStatus.OnlyInA => "Only in Source A",
        _ => "Only in Source B"
    };

    public string ConfidenceText => Confidence > 0 ? $"{Math.Round(Confidence * 100):0}%" : "-";
    public string DateAText => ItemA?.Date?.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture) ?? "";
    public string DescA => ItemA?.Description ?? "";
    public string AmountAText => ItemA?.Amount is decimal a ? a.ToString("#,##0.00", CultureInfo.InvariantCulture) : "";
    public string LocA => ItemA?.SourceLocator ?? "";
    public string DateBText => ItemB?.Date?.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture) ?? "";
    public string DescB => ItemB?.Description ?? "";
    public string AmountBText => ItemB?.Amount is decimal b ? b.ToString("#,##0.00", CultureInfo.InvariantCulture) : "";
    public string LocB => ItemB?.SourceLocator ?? "";
    public string VarianceText => Variance == 0m ? "0.00" : Variance.ToString("+#,##0.00;-#,##0.00;0.00", CultureInfo.InvariantCulture);
    public bool IsException => Status is ReconcileMatchStatus.ValueMismatch or ReconcileMatchStatus.OnlyInA or ReconcileMatchStatus.OnlyInB;
}

public sealed record ReconciliationResult(
    string SourceALabel,
    string SourceBLabel,
    List<ReconcileRecord> RecordsA,
    List<ReconcileRecord> RecordsB,
    List<ReconcileMatchRow> Rows,
    int ExactCount,
    int ToleranceCount,
    int MismatchCount,
    int OnlyInACount,
    int OnlyInBCount,
    decimal TotalAmountA,
    decimal TotalAmountB,
    decimal NetVariance,
    long ElapsedMs)
{
    public int ExceptionCount => MismatchCount + OnlyInACount + OnlyInBCount;
    public int MatchedCount => ExactCount + ToleranceCount;
    public string Summary =>
        $"{MatchedCount} matched ({ExactCount} exact, {ToleranceCount} tolerance) • {MismatchCount} mismatch • {OnlyInACount} only in A • {OnlyInBCount} only in B • Net Diff: {NetVariance:+#,##0.00;-#,##0.00;0.00}";
}

/// <summary>
/// Universal offline Document Reconciliation Engine supporting any combination of PDF (native or scanned OCR),
/// Excel (.xlsx), and CSV/TSV files. Performs deterministic + fuzzy multi-key matching and exports
/// OpenXML-validated Excel reconciliation workbooks with live variance and summary formulas.
/// </summary>
public static partial class ReconciliationService
{
    private static readonly string[] SupportedDateFormats =
    [
        "dd-MMM-yyyy", "d-MMM-yyyy", "dd MMM yyyy", "d MMM yyyy",
        "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy",
        "yyyy-MM-dd", "yyyy/MM/dd", "dd.MM.yyyy", "d.M.yyyy",
        "MMM dd, yyyy", "dd-MMM-yy", "dd/MM/yy", "dd-MM-yy",
        "MM/dd/yyyy", "M/d/yyyy"
    ];

    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "pvt", "ltd", "private", "limited", "llp", "inc", "co", "company", "corp", "m/s", "ms",
        "the", "and", "of", "for", "to", "by", "from", "in", "on", "a", "an", "no", "nos", "rs", "inr"
    };

    [GeneratedRegex(@"(?i)\b(?:grand\s+total|sub[\s\-]?total|total\b|closing\s+balance|opening\s+balance|balance\s+c/?f|balance\s+b/?f|carried\s+forward|brought\s+forward|page\s+\d+\s+of\s+\d+)\b")]
    private static partial Regex SummaryRowRegex();

    [GeneratedRegex(@"\b(?:\d{1,2}[-/\.]\d{1,2}[-/\.]\d{2,4}|\d{4}[-/\.]\d{1,2}[-/\.]\d{1,2}|\d{1,2}[-\s](?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*[-\s]\d{2,4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex InlineDateRegex();

    [GeneratedRegex(@"\b(?:INV|BILL|VCH|REF|DOC|PO|SO|CN|DN|UTR|CHQ|TXN|GST|CIN|REC|CL)[-/#:\s]*[A-Z0-9][A-Z0-9\-/]{2,22}\b", RegexOptions.IgnoreCase)]
    private static partial Regex InlineRefCodeRegex();

    [GeneratedRegex(@"(?:^|\s)(?:(?:INR|Rs\.?|₹|\$|€|£)\s*)?(\(?\s*[\-+]?\d{1,3}(?:,\d{2,3})+(?:\.\d{1,2})?\s*\)?|\(?\s*[\-+]?\d+(?:\.\d{1,2})\s*\)?|\(?\s*[\-+]?\d{4,12}\s*\)?)(?:\s*(?:Dr|Cr)\.?)?(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineAmountRegex();

    // =======================================================================
    // 1. Multi-Format Record Extraction (PDF, Excel .xlsx, CSV / TSV)
    // =======================================================================

    public static async Task<List<ReconcileRecord>> ExtractRecordsFromFileAsync(
        string filePath,
        string? password = null,
        bool useOcrForScanned = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Reconciliation source file not found.", filePath);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => await ExtractRecordsFromPdfBytesAsync(await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false), password, useOcrForScanned, progress, ct).ConfigureAwait(false),
            ".xlsx" => await Task.Run(() => ExtractRecordsFromExcelBytes(File.ReadAllBytes(filePath)), ct).ConfigureAwait(false),
            ".csv" or ".tsv" or ".txt" => await Task.Run(() => ExtractRecordsFromCsvText(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(filePath), out _)), ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"Unsupported reconciliation format '{ext}'. Supported: .pdf, .xlsx, .csv, .tsv, .txt")
        };
    }

    public static async Task<List<ReconcileRecord>> ExtractRecordsFromPdfBytesAsync(
        byte[] pdfBytes,
        string? password = null,
        bool useOcrForScanned = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        using var engine = PdfEngine.OpenBytes(pdfBytes, "reconcile_src.pdf", "reconcile_src.pdf", password);
        return await ExtractRecordsFromPdfEngineAsync(engine, useOcrForScanned, progress, ct).ConfigureAwait(false);
    }

    public static async Task<List<ReconcileRecord>> ExtractRecordsFromPdfEngineAsync(
        PdfEngine engine,
        bool useOcrForScanned = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var records = new List<ReconcileRecord>();
        int nextIdx = 1;

        for (int p = 0; p < engine.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            if (engine.PageCount > 3)
                progress?.Report($"Extracting records from {engine.FileName} (page {p + 1}/{engine.PageCount})...");

            List<PageBlock> blocks = await PdfConverterService.AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
            int beforePage = records.Count;

            foreach (TablePageBlock tb in blocks.OfType<TablePageBlock>())
            {
                DetectedTable tbl = tb.Table;
                var matrix = new List<List<string>>(tbl.RowCount);
                var rowRects = new List<PdfRect>(tbl.RowCount);
                for (int r = 0; r < tbl.RowCount; r++)
                {
                    var rowCells = new List<string>(tbl.ColCount);
                    for (int c = 0; c < tbl.ColCount; c++)
                        rowCells.Add(tbl.Cells[r, c].IsMergedContinuation ? string.Empty : tbl.Cells[r, c].SingleLineText.Trim());
                    matrix.Add(rowCells);
                    double topY = r < tbl.RowYs.Length ? tbl.RowYs[r] : tbl.TopY;
                    double botY = r + 1 < tbl.RowYs.Length ? tbl.RowYs[r + 1] : tbl.BottomY;
                    rowRects.Add(new PdfRect(tbl.LeftX, topY, tbl.RightX, botY));
                }
                ExtractRecordsFromTableMatrix(matrix, $"p.{p + 1}", p, rowRects, records, ref nextIdx);
            }

            // If a page had no structured table records, parse freeform lines (statements, vouchers, clauses, schedules)
            if (records.Count == beforePage)
            {
                foreach (LinePageBlock lb in blocks.OfType<LinePageBlock>())
                {
                    string line = lb.Line.PlainText.Trim();
                    if (line.Length < 4 || SummaryRowRegex().IsMatch(line)) continue;
                    ReconcileRecord? parsed = TryParseFreeformLine(line, $"p.{p + 1}", p, new PdfRect(lb.Line.Left, lb.Line.Top, lb.Line.Right, lb.Line.Bottom), nextIdx);
                    if (parsed is not null)
                    {
                        records.Add(parsed);
                        nextIdx++;
                    }
                }
            }
        }

        return records;
    }

    public static List<ReconcileRecord> ExtractRecordsFromExcelBytes(byte[] xlsxBytes)
    {
        var records = new List<ReconcileRecord>();
        int nextIdx = 1;

        using var ms = new MemoryStream(xlsxBytes, writable: false);
        using SpreadsheetDocument doc = SpreadsheetDocument.Open(ms, false);
        WorkbookPart? wbPart = doc.WorkbookPart;
        if (wbPart?.Workbook?.Sheets is null) return records;

        S.SharedStringTable? sst = wbPart.SharedStringTablePart?.SharedStringTable;
        HashSet<uint> dateStyleIndices = BuildExcelDateStyleIndexSet(wbPart.WorkbookStylesPart?.Stylesheet);

        foreach (S.Sheet sheet in wbPart.Workbook.Sheets.Elements<S.Sheet>())
        {
            string? relId = sheet.Id?.Value;
            string sheetName = sheet.Name?.Value ?? "Sheet";
            if (string.IsNullOrEmpty(relId) || wbPart.GetPartById(relId) is not WorksheetPart wsPart) continue;
            S.SheetData? sd = wsPart.Worksheet?.GetFirstChild<S.SheetData>();
            if (sd is null) continue;

            var matrix = new List<List<string>>();
            var rowNumbers = new List<uint>();
            int maxCol = 0;

            foreach (S.Row row in sd.Elements<S.Row>())
            {
                var rowVals = new List<string>();
                int curCol = 0;
                foreach (S.Cell cell in row.Elements<S.Cell>())
                {
                    int colIdx = ParseExcelColumnIndex(cell.CellReference?.Value);
                    if (colIdx < 0) colIdx = curCol;
                    while (rowVals.Count < colIdx) rowVals.Add(string.Empty);
                    rowVals.Add(TextQualitySanitizer.SanitizeForConsumption(ReadExcelCellDisplay(cell, sst, dateStyleIndices), healLineHyphens: false));
                    curCol = colIdx + 1;
                }
                if (rowVals.Any(v => !string.IsNullOrWhiteSpace(v)))
                {
                    maxCol = Math.Max(maxCol, rowVals.Count);
                    matrix.Add(rowVals);
                    rowNumbers.Add(row.RowIndex?.Value ?? (uint)(matrix.Count));
                }
            }

            foreach (var r in matrix)
                while (r.Count < maxCol) r.Add(string.Empty);

            ExtractRecordsFromTableMatrix(matrix, sheetName, pdfPageIndex: null, rowRects: null, records, ref nextIdx, excelRowNumbers: rowNumbers);
        }

        return records;
    }

    public static List<ReconcileRecord> ExtractRecordsFromCsvText(string csvText)
    {
        var records = new List<ReconcileRecord>();
        int nextIdx = 1;
        string normalized = TextQualitySanitizer.SanitizeForConsumption(csvText, healLineHyphens: false).Replace("\r\n", "\n").Replace('\r', '\n');
        // Support TSV seamlessly if first non-empty line has tabs and fewer commas
        string firstLine = normalized.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty;
        List<List<string>> matrix;
        if (firstLine.Contains('\t') && firstLine.Count(c => c == '\t') > firstLine.Count(c => c == ','))
        {
            matrix = normalized.Split('\n')
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.Split('\t').Select(s => s.Trim()).ToList())
                .ToList();
        }
        else
        {
            matrix = OfficeToPdfService.ParseCsvRows(normalized);
        }

        int maxCol = matrix.Count > 0 ? matrix.Max(r => r.Count) : 0;
        foreach (var r in matrix)
            while (r.Count < maxCol) r.Add(string.Empty);

        ExtractRecordsFromTableMatrix(matrix, "Row", pdfPageIndex: null, rowRects: null, records, ref nextIdx);
        return records;
    }

    // =======================================================================
    // 2. Smart Table Column Role Detection & Freeform Line Parser
    // =======================================================================

    private static void ExtractRecordsFromTableMatrix(
        List<List<string>> matrix,
        string sourcePrefix,
        int? pdfPageIndex,
        List<PdfRect>? rowRects,
        List<ReconcileRecord> output,
        ref int nextIdx,
        List<uint>? excelRowNumbers = null)
    {
        if (matrix.Count == 0) return;
        int colCount = matrix[0].Count;
        if (colCount == 0) return;

        // Detect header row within first 5 rows (skip decorative title banners with only 1 non-empty cell)
        int headerRow = -1;
        int bestHeaderScore = 0;
        for (int r = 0; r < Math.Min(5, matrix.Count); r++)
        {
            int nonEmpty = matrix[r].Count(v => !string.IsNullOrWhiteSpace(v));
            if (nonEmpty < 2) continue;
            int score = 0;
            foreach (string cell in matrix[r])
            {
                if (IsRefHeader(cell) || IsDateHeader(cell) || IsDescHeader(cell) || IsAmountHeader(cell) || IsDebitHeader(cell) || IsCreditHeader(cell))
                    score += 3;
                else if (!string.IsNullOrWhiteSpace(cell) && !TryParseAmount(cell, out _) && !TryParseDate(cell, out _))
                    score += 1;
            }
            if (score > bestHeaderScore)
            {
                bestHeaderScore = score;
                headerRow = r;
            }
        }

        // Only treat row 0 as header if it looks textual (not data row with dates/amounts)
        bool hasHeader = headerRow >= 0 && bestHeaderScore >= 3;
        int startRow = hasHeader ? headerRow + 1 : 0;

        int refCol = -1, dateCol = -1, descCol = -1, amtCol = -1, debitCol = -1, creditCol = -1;
        if (hasHeader)
        {
            for (int c = 0; c < colCount; c++)
            {
                string h = matrix[headerRow][c].Trim();
                if (string.IsNullOrEmpty(h)) continue;
                if (refCol < 0 && IsRefHeader(h)) refCol = c;
                else if (dateCol < 0 && IsDateHeader(h)) dateCol = c;
                else if (debitCol < 0 && IsDebitHeader(h)) debitCol = c;
                else if (creditCol < 0 && IsCreditHeader(h)) creditCol = c;
                else if (amtCol < 0 && IsAmountHeader(h)) amtCol = c;
                else if (descCol < 0 && IsDescHeader(h)) descCol = c;
            }
        }

        // Value-based fallback column inference if headers were missing or ambiguous
        int sampleEnd = Math.Min(matrix.Count, startRow + 25);
        int sampleRows = Math.Max(1, sampleEnd - startRow);
        if (dateCol < 0 || amtCol < 0 || descCol < 0)
        {
            var colDateHits = new int[colCount];
            var colAmtHits = new int[colCount];
            var colTextScore = new int[colCount];
            var colCodeHits = new int[colCount];

            for (int r = startRow; r < sampleEnd; r++)
            {
                for (int c = 0; c < colCount; c++)
                {
                    string v = matrix[r][c].Trim();
                    if (v.Length == 0) continue;
                    if (TryParseDate(v, out _)) colDateHits[c]++;
                    else if (TryParseAmount(v, out _)) colAmtHits[c]++;
                    else
                    {
                        if (InlineRefCodeRegex().IsMatch(v) || (v.Length <= 22 && v.Any(char.IsDigit) && !v.Contains(' ')))
                            colCodeHits[c]++;
                        if (v.Any(char.IsLetter))
                            colTextScore[c] += Math.Min(v.Length, 40);
                    }
                }
            }

            if (dateCol < 0)
            {
                int best = Enumerable.Range(0, colCount).OrderByDescending(c => colDateHits[c]).First();
                if (colDateHits[best] >= Math.Max(1, sampleRows / 3)) dateCol = best;
            }
            if (amtCol < 0 && debitCol < 0 && creditCol < 0)
            {
                // Prefer rightmost predominantly numeric column (standard accounting schedules put primary amount on the right)
                int best = -1;
                for (int c = colCount - 1; c >= 0; c--)
                {
                    if (c == dateCol || c == refCol) continue;
                    if (colAmtHits[c] >= Math.Max(1, sampleRows / 3))
                    {
                        if (best < 0 || colAmtHits[c] > colAmtHits[best]) best = c;
                    }
                }
                amtCol = best;
            }
            if (refCol < 0)
            {
                int best = Enumerable.Range(0, colCount)
                    .Where(c => c != dateCol && c != amtCol && c != debitCol && c != creditCol)
                    .OrderByDescending(c => colCodeHits[c])
                    .FirstOrDefault(-1);
                if (best >= 0 && colCodeHits[best] >= Math.Max(1, sampleRows / 2)) refCol = best;
            }
            if (descCol < 0)
            {
                int best = Enumerable.Range(0, colCount)
                    .Where(c => c != dateCol && c != amtCol && c != debitCol && c != creditCol && c != refCol)
                    .OrderByDescending(c => colTextScore[c])
                    .FirstOrDefault(-1);
                if (best >= 0 && colTextScore[best] > 0) descCol = best;
            }
        }

        for (int r = startRow; r < matrix.Count; r++)
        {
            List<string> row = matrix[r];
            string joined = string.Join(" ", row.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
            if (joined.Length < 2 || SummaryRowRegex().IsMatch(joined)) continue;

            // Skip repeated table headers on multi-page PDFs
            if (hasHeader && r > headerRow && row.SequenceEqual(matrix[headerRow])) continue;

            string refKey = refCol >= 0 && refCol < row.Count ? row[refCol].Trim() : string.Empty;
            DateTime? dt = (dateCol >= 0 && dateCol < row.Count && TryParseDate(row[dateCol], out DateTime parsedDt)) ? parsedDt : null;

            decimal? amt = null;
            if (debitCol >= 0 || creditCol >= 0)
            {
                bool hasDr = debitCol >= 0 && debitCol < row.Count && TryParseAmount(row[debitCol], out decimal dr) && dr != 0m;
                bool hasCr = creditCol >= 0 && creditCol < row.Count && TryParseAmount(row[creditCol], out decimal cr) && cr != 0m;
                decimal drVal = (debitCol >= 0 && debitCol < row.Count && TryParseAmount(row[debitCol], out decimal dv)) ? dv : 0m;
                decimal crVal = (creditCol >= 0 && creditCol < row.Count && TryParseAmount(row[creditCol], out decimal cv)) ? cv : 0m;
                if (hasDr || hasCr) amt = Math.Round(drVal - crVal, 2);
            }
            if (amt is null && amtCol >= 0 && amtCol < row.Count && TryParseAmount(row[amtCol], out decimal av))
                amt = Math.Round(av, 2);

            string desc = descCol >= 0 && descCol < row.Count ? row[descCol].Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(desc))
            {
                var otherParts = new List<string>();
                for (int c = 0; c < row.Count; c++)
                {
                    if (c == dateCol || c == amtCol || c == debitCol || c == creditCol || c == refCol) continue;
                    if (!string.IsNullOrWhiteSpace(row[c])) otherParts.Add(row[c].Trim());
                }
                desc = string.Join(" — ", otherParts);
            }
            if (string.IsNullOrWhiteSpace(refKey) && !string.IsNullOrWhiteSpace(desc))
            {
                Match rm = InlineRefCodeRegex().Match(desc);
                if (rm.Success) refKey = rm.Value.Trim();
            }

            if (string.IsNullOrWhiteSpace(refKey) && string.IsNullOrWhiteSpace(desc) && amt is null)
                continue;

            string loc = pdfPageIndex.HasValue
                ? $"{sourcePrefix} R{r + 1}"
                : (excelRowNumbers is not null && r < excelRowNumbers.Count ? $"{sourcePrefix}!R{excelRowNumbers[r]}" : $"{sourcePrefix} {r + 1}");
            PdfRect? rect = rowRects is not null && r < rowRects.Count ? rowRects[r] : null;

            output.Add(new ReconcileRecord(nextIdx++, refKey, dt, desc, amt, loc, pdfPageIndex, rect));
        }
    }

    private static ReconcileRecord? TryParseFreeformLine(string line, string loc, int pdfPageIndex, PdfRect bounds, int idx)
    {
        DateTime? dt = null;
        string working = line;

        Match dm = InlineDateRegex().Match(working);
        if (dm.Success && TryParseDate(dm.Value, out DateTime parsedDt))
        {
            dt = parsedDt;
            working = (working[..dm.Index] + " " + working[(dm.Index + dm.Length)..]).Trim();
        }

        string refKey = string.Empty;
        Match rm = InlineRefCodeRegex().Match(working);
        if (rm.Success)
        {
            refKey = rm.Value.Trim();
            working = (working[..rm.Index] + " " + working[(rm.Index + rm.Length)..]).Trim();
        }

        decimal? amt = null;
        MatchCollection ams = InlineAmountRegex().Matches(working);
        if (ams.Count > 0)
        {
            Match lastAmt = ams[^1];
            if (TryParseAmount(lastAmt.Value, out decimal av))
            {
                amt = Math.Round(av, 2);
                working = (working[..lastAmt.Index] + " " + working[(lastAmt.Index + lastAmt.Length)..]).Trim();
            }
        }

        string desc = Regex.Replace(working, @"\s+", " ").Trim(' ', '-', ':', '|', ',');
        if (string.IsNullOrEmpty(refKey) && amt is null && dt is null && desc.Length < 10)
            return null;

        return new ReconcileRecord(idx, refKey, dt, desc, amt, loc, pdfPageIndex, bounds);
    }

    // =======================================================================
    // 3. Deterministic + Fuzzy Bipartite Reconciliation Engine
    // =======================================================================

    public static ReconciliationResult Reconcile(
        string sourceALabel,
        IReadOnlyList<ReconcileRecord> recordsA,
        string sourceBLabel,
        IReadOnlyList<ReconcileRecord> recordsB,
        ReconcileOptions? options = null)
    {
        var sw = Stopwatch.StartNew();
        ReconcileOptions opt = options ?? new ReconcileOptions();
        var listA = recordsA.ToList();
        var listB = recordsB.ToList();

        string[] normRefA = listA.Select(r => NormalizeReferenceKey(r.ReferenceKey)).ToArray();
        string[] normRefB = listB.Select(r => NormalizeReferenceKey(r.ReferenceKey)).ToArray();
        HashSet<string>[] tokA = listA.Select(r => TokenizeForFuzzy(r.Description)).ToArray();
        HashSet<string>[] tokB = listB.Select(r => TokenizeForFuzzy(r.Description)).ToArray();

        // Build all plausible candidate pairs (aIdx, bIdx) with deterministic priority score
        var candidates = new List<(int A, int B, double Score, ReconcileMatchStatus Status, string Key, decimal Variance, string Reason)>();

        // Index B by normalized reference key for O(1) lookup on large ledgers
        var refIndexB = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int j = 0; j < listB.Count; j++)
        {
            if (normRefB[j].Length >= 2)
            {
                if (!refIndexB.TryGetValue(normRefB[j], out var bucket))
                    refIndexB[normRefB[j]] = bucket = [];
                bucket.Add(j);
            }
        }

        var scoredPairs = new HashSet<long>();
        void ConsiderPair(int i, int j)
        {
            long pairKey = ((long)i << 32) | (uint)j;
            if (!scoredPairs.Add(pairKey)) return;

            ReconcileRecord a = listA[i];
            ReconcileRecord b = listB[j];

            bool refMatch = opt.MatchByReference && normRefA[i].Length >= 2 && normRefA[i] == normRefB[j];

            decimal amtA = a.Amount ?? 0m;
            decimal amtB = b.Amount ?? 0m;
            bool bothHaveAmt = a.Amount.HasValue && b.Amount.HasValue;
            decimal effB = (opt.IgnoreSignOnMatch && bothHaveAmt && Math.Sign(amtA) != Math.Sign(amtB) && Math.Abs(Math.Abs(amtA) - Math.Abs(amtB)) <= opt.AmountTolerance)
                ? -amtB : amtB;
            decimal variance = bothHaveAmt ? Math.Round(amtA - effB, 2) : (a.Amount ?? 0m) - (b.Amount ?? 0m);
            decimal absDiff = Math.Abs(variance);
            bool amtExact = bothHaveAmt && absDiff <= 0.005m;
            bool amtWithinTol = bothHaveAmt && absDiff <= opt.AmountTolerance;

            int? dateDiffDays = (a.Date.HasValue && b.Date.HasValue)
                ? Math.Abs((a.Date.Value.Date - b.Date.Value.Date).Days)
                : null;
            bool dateExact = !dateDiffDays.HasValue || dateDiffDays.Value == 0;
            bool dateWithinTol = !dateDiffDays.HasValue || dateDiffDays.Value <= opt.DateToleranceDays;

            double textSim = ComputeTextSimilarity(a.Description, b.Description, tokA[i], tokB[j]);

            // 1. Exact Reference Key Match (highest priority)
            if (refMatch)
            {
                string keyLabel = !string.IsNullOrWhiteSpace(a.ReferenceKey) ? a.ReferenceKey : b.ReferenceKey;
                if (bothHaveAmt)
                {
                    if (amtExact && (!opt.MatchByDate || dateExact))
                        candidates.Add((i, j, 1.00, ReconcileMatchStatus.ExactMatch, keyLabel, 0m, "Exact reference, amount & date match"));
                    else if (amtWithinTol && (!opt.MatchByDate || dateWithinTol))
                    {
                        var reasons = new List<string>();
                        if (!amtExact) reasons.Add($"amount diff {variance:+#,##0.00;-#,##0.00}");
                        if (dateDiffDays is > 0) reasons.Add($"date drift {dateDiffDays}d");
                        if (reasons.Count == 0) reasons.Add("matched within tolerance");
                        candidates.Add((i, j, 0.94 - Math.Min(0.06, (double)absDiff * 0.005), ReconcileMatchStatus.ToleranceMatch, keyLabel, variance, $"Ref match ({string.Join(", ", reasons)})"));
                    }
                    else
                    {
                        var reasons = new List<string>();
                        if (!amtWithinTol) reasons.Add($"amount variance {variance:+#,##0.00;-#,##0.00}");
                        if (opt.MatchByDate && !dateWithinTol) reasons.Add($"date drift {dateDiffDays}d");
                        candidates.Add((i, j, 0.85, ReconcileMatchStatus.ValueMismatch, keyLabel, variance, $"Same ref, {string.Join(" & ", reasons)}"));
                    }
                }
                else
                {
                    ReconcileMatchStatus st = textSim >= 0.92 && dateExact ? ReconcileMatchStatus.ExactMatch : ReconcileMatchStatus.ToleranceMatch;
                    candidates.Add((i, j, st == ReconcileMatchStatus.ExactMatch ? 0.98 : 0.90, st, keyLabel, variance, st == ReconcileMatchStatus.ExactMatch ? "Exact reference & text match" : $"Ref match ({Math.Round(textSim * 100)}% text sim)"));
                }
                return;
            }

            // 2. Non-Ref Matching (Amount + Date + Fuzzy Description)
            if (bothHaveAmt && opt.MatchByAmount && amtWithinTol)
            {
                if (opt.MatchByDate && dateDiffDays.HasValue && dateDiffDays.Value > opt.DateToleranceDays * 2 + 7)
                    return;

                bool descPass = !opt.MatchByDescription || textSim >= opt.MinTextSimilarity || (string.IsNullOrWhiteSpace(a.Description) && string.IsNullOrWhiteSpace(b.Description));
                if (descPass && (!opt.MatchByDate || dateWithinTol))
                {
                    string keyLabel = FirstNonEmpty(a.ReferenceKey, b.ReferenceKey, ShortDescKey(a.Description));
                    if (amtExact && dateExact && textSim >= 0.92)
                    {
                        candidates.Add((i, j, 0.96, ReconcileMatchStatus.ExactMatch, keyLabel, 0m, "Exact amount, date & description match"));
                    }
                    else
                    {
                        double score = 0.72 + (amtExact ? 0.10 : 0.04) + (dateExact ? 0.06 : 0.02) + textSim * 0.08;
                        var reasons = new List<string>();
                        if (!amtExact) reasons.Add($"amt diff {variance:+#,##0.00;-#,##0.00}");
                        if (dateDiffDays is > 0) reasons.Add($"date drift {dateDiffDays}d");
                        if (textSim < 0.95) reasons.Add($"text {Math.Round(textSim * 100)}%");
                        candidates.Add((i, j, Math.Min(0.93, score), ReconcileMatchStatus.ToleranceMatch, keyLabel, variance, $"Fuzzy match ({string.Join(", ", reasons)})"));
                    }
                    return;
                }
            }

            // 3. Strong Description Match with Amount Mismatch (catches changed figures on named line items!)
            if (opt.MatchByDescription && textSim >= Math.Max(0.76, opt.MinTextSimilarity) && (!opt.MatchByDate || dateWithinTol))
            {
                string keyLabel = FirstNonEmpty(a.ReferenceKey, b.ReferenceKey, ShortDescKey(a.Description));
                if (!bothHaveAmt)
                {
                    ReconcileMatchStatus st = textSim >= 0.96 && dateExact ? ReconcileMatchStatus.ExactMatch : ReconcileMatchStatus.ToleranceMatch;
                    candidates.Add((i, j, 0.70 + textSim * 0.22, st, keyLabel, variance, st == ReconcileMatchStatus.ExactMatch ? "Exact text match" : $"Fuzzy text match ({Math.Round(textSim * 100)}%)"));
                }
                else if (!amtWithinTol)
                {
                    candidates.Add((i, j, 0.62 + textSim * 0.18, ReconcileMatchStatus.ValueMismatch, keyLabel, variance, $"Description matched ({Math.Round(textSim * 100)}%), amount variance {variance:+#,##0.00;-#,##0.00}"));
                }
            }
        }

        // First score all exact-reference pairs cleanly
        for (int i = 0; i < listA.Count; i++)
        {
            if (normRefA[i].Length >= 2 && refIndexB.TryGetValue(normRefA[i], out var hits))
                foreach (int j in hits) ConsiderPair(i, j);
        }

        // Guard O(N*M) scan for very large ledgers (>2500 rows): bucket by rounded amount + ref when large
        if ((long)listA.Count * listB.Count <= 400_000)
        {
            for (int i = 0; i < listA.Count; i++)
                for (int j = 0; j < listB.Count; j++)
                    ConsiderPair(i, j);
        }
        else
        {
            decimal bucketStep = Math.Max(1m, opt.AmountTolerance);
            var amtBucketsB = new Dictionary<long, List<int>>();
            for (int j = 0; j < listB.Count; j++)
            {
                if (!listB[j].Amount.HasValue) continue;
                long bk = (long)Math.Round(Math.Abs(listB[j].Amount!.Value) / bucketStep);
                if (!amtBucketsB.TryGetValue(bk, out var bl)) amtBucketsB[bk] = bl = [];
                bl.Add(j);
            }
            for (int i = 0; i < listA.Count; i++)
            {
                if (!listA[i].Amount.HasValue) continue;
                long bk = (long)Math.Round(Math.Abs(listA[i].Amount!.Value) / bucketStep);
                for (long d = -1; d <= 1; d++)
                    if (amtBucketsB.TryGetValue(bk + d, out var bl))
                        foreach (int j in bl) ConsiderPair(i, j);
            }
        }

        // Greedy 1-to-1 assignment by descending score
        candidates.Sort((x, y) => y.Score.CompareTo(x.Score));
        var usedA = new bool[listA.Count];
        var usedB = new bool[listB.Count];
        var rows = new List<ReconcileMatchRow>(Math.Max(listA.Count, listB.Count));

        foreach (var c in candidates)
        {
            if (usedA[c.A] || usedB[c.B]) continue;
            usedA[c.A] = true;
            usedB[c.B] = true;
            rows.Add(new ReconcileMatchRow(c.Status, c.Score, c.Key, listA[c.A], listB[c.B], c.Variance, c.Reason));
        }

        for (int i = 0; i < listA.Count; i++)
        {
            if (usedA[i]) continue;
            ReconcileRecord a = listA[i];
            decimal v = a.Amount ?? 0m;
            rows.Add(new ReconcileMatchRow(ReconcileMatchStatus.OnlyInA, 0.0, FirstNonEmpty(a.ReferenceKey, ShortDescKey(a.Description)), a, null, v, $"Present in {sourceALabel}, missing in {sourceBLabel}"));
        }
        for (int j = 0; j < listB.Count; j++)
        {
            if (usedB[j]) continue;
            ReconcileRecord b = listB[j];
            decimal v = -(b.Amount ?? 0m);
            rows.Add(new ReconcileMatchRow(ReconcileMatchStatus.OnlyInB, 0.0, FirstNonEmpty(b.ReferenceKey, ShortDescKey(b.Description)), null, b, v, $"Present in {sourceBLabel}, missing in {sourceALabel}"));
        }

        // Sort exceptions first (ValueMismatch -> OnlyInA -> OnlyInB -> ToleranceMatch -> ExactMatch)
        static int StatusOrder(ReconcileMatchStatus s) => s switch
        {
            ReconcileMatchStatus.ValueMismatch => 0,
            ReconcileMatchStatus.OnlyInA => 1,
            ReconcileMatchStatus.OnlyInB => 2,
            ReconcileMatchStatus.ToleranceMatch => 3,
            _ => 4
        };
        rows.Sort((x, y) =>
        {
            int cmp = StatusOrder(x.Status).CompareTo(StatusOrder(y.Status));
            if (cmp != 0) return cmp;
            int varCmp = Math.Abs(y.Variance).CompareTo(Math.Abs(x.Variance));
            if (varCmp != 0) return varCmp;
            return (x.ItemA?.RecordIndex ?? int.MaxValue).CompareTo(y.ItemA?.RecordIndex ?? int.MaxValue);
        });

        int exact = rows.Count(r => r.Status == ReconcileMatchStatus.ExactMatch);
        int tol = rows.Count(r => r.Status == ReconcileMatchStatus.ToleranceMatch);
        int mis = rows.Count(r => r.Status == ReconcileMatchStatus.ValueMismatch);
        int onlyA = rows.Count(r => r.Status == ReconcileMatchStatus.OnlyInA);
        int onlyB = rows.Count(r => r.Status == ReconcileMatchStatus.OnlyInB);
        decimal totA = listA.Sum(r => r.Amount ?? 0m);
        decimal totB = listB.Sum(r => r.Amount ?? 0m);
        decimal netVar = Math.Round(totA - totB, 2);

        sw.Stop();
        AppLogger.Action("Reconcile", $"Reconciled '{sourceALabel}' ({listA.Count}) vs '{sourceBLabel}' ({listB.Count}): {exact} exact, {tol} tol, {mis} mismatch, {onlyA} only-A, {onlyB} only-B in {sw.ElapsedMilliseconds}ms");
        return new ReconciliationResult(sourceALabel, sourceBLabel, listA, listB, rows, exact, tol, mis, onlyA, onlyB, totA, totB, netVar, sw.ElapsedMilliseconds);
    }

    // =======================================================================
    // 4. OpenXML-Validated Excel Reconciliation Workbook Export (.xlsx)
    // =======================================================================

    public static void ExportToExcel(ReconciliationResult result, string outputXlsxPath)
    {
        var sw = Stopwatch.StartNew();
        string? outDir = Path.GetDirectoryName(outputXlsxPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string tmp = $"{outputXlsxPath}.{Guid.NewGuid():N}.tmp";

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
                stylesPart.Stylesheet = BuildReconcileStylesheet();
                stylesPart.Stylesheet.Save();

                int dataCount = result.Rows.Count;
                uint lastDataRow = (uint)(dataCount + 1);

                BuildSummarySheet(wbPart, sheets, 1U, result, lastDataRow);
                BuildDetailSheet(wbPart, sheets, 2U, "Reconciliation", result.Rows, result.SourceALabel, result.SourceBLabel);
                var exceptions = result.Rows.Where(r => r.IsException).ToList();
                BuildDetailSheet(wbPart, sheets, 3U, "Exceptions_Only", exceptions, result.SourceALabel, result.SourceBLabel);

                workbook.Append(new S.CalculationProperties { CalculationId = 191029U, FullCalculationOnLoad = true });
                workbook.Save();
            }

            File.Move(tmp, outputXlsxPath, overwrite: true);
            AppLogger.Action("Reconcile", $"Exported Excel reconciliation report '{outputXlsxPath}' ({result.Rows.Count} rows) in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ }
        }
    }

    // Styles: 0=Normal, 1=TitleNavy, 2=HeaderGray, 3=Decimal, 4=Integer, 5=TotalText, 6=TotalDec, 7=ExactFill, 8=TolFill, 9=MismatchFill, 10=MissingFill
    private static S.Stylesheet BuildReconcileStylesheet()
    {
        const uint fmtDec = 164;
        const uint fmtInt = 165;
        var numFmts = new S.NumberingFormats(
            new S.NumberingFormat { NumberFormatId = fmtDec, FormatCode = "#,##0.00;(#,##0.00);\"-\"" },
            new S.NumberingFormat { NumberFormatId = fmtInt, FormatCode = "#,##0;(#,##0);\"0\"" })
        { Count = 2U };

        var fonts = new S.Fonts(
            new S.Font(new S.FontSize { Val = 10 }, new S.FontName { Val = "Calibri" }),
            new S.Font(new S.Bold(), new S.FontSize { Val = 11 }, new S.Color { Rgb = "FFFFFFFF" }, new S.FontName { Val = "Calibri" }),
            new S.Font(new S.Bold(), new S.FontSize { Val = 10 }, new S.Color { Rgb = "FF1F2937" }, new S.FontName { Val = "Calibri" }))
        { Count = 3U };

        var fills = new S.Fills(
            new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
            new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FF1F3864" }) { PatternType = S.PatternValues.Solid }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFE8EEF5" }) { PatternType = S.PatternValues.Solid }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFF2F4F8" }) { PatternType = S.PatternValues.Solid }),
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFE6F4EA" }) { PatternType = S.PatternValues.Solid }), // Exact green
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFE8F0FE" }) { PatternType = S.PatternValues.Solid }), // Tolerance blue
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFFEF3C7" }) { PatternType = S.PatternValues.Solid }), // Mismatch amber
            new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFFEE2E2" }) { PatternType = S.PatternValues.Solid })) // Missing red
        { Count = 9U };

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
            new S.CellFormat { NumberFormatId = fmtDec, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyNumberFormat = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = fmtInt, FontId = 0U, FillId = 0U, BorderId = 1U, FormatId = 0U, ApplyNumberFormat = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 4U, BorderId = 2U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = fmtDec, FontId = 2U, FillId = 4U, BorderId = 2U, FormatId = 0U, ApplyNumberFormat = true, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Horizontal = S.HorizontalAlignmentValues.Right, Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 5U, BorderId = 1U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 6U, BorderId = 1U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 7U, BorderId = 1U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true },
            new S.CellFormat { NumberFormatId = 0U, FontId = 2U, FillId = 8U, BorderId = 1U, FormatId = 0U, ApplyFont = true, ApplyFill = true, ApplyBorder = true, Alignment = new S.Alignment { Vertical = S.VerticalAlignmentValues.Center }, ApplyAlignment = true })
        { Count = 11U };

        var cellStyles = new S.CellStyles(
            new S.CellStyle { Name = "Normal", FormatId = 0U, BuiltinId = 0U })
        { Count = 1U };

        return new S.Stylesheet(numFmts, fonts, fills, borders, cellStyleFormats, cellFormats, cellStyles);
    }

    private static void BuildSummarySheet(WorkbookPart wbPart, S.Sheets sheets, uint sheetId, ReconciliationResult res, uint lastRecRow)
    {
        WorksheetPart wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sd = new S.SheetData();
        bool hasRows = lastRecRow >= 2;
        string statusRange = $"Reconciliation!$A$2:$A${lastRecRow}";
        string amtARange = $"Reconciliation!$F$2:$F${lastRecRow}";
        string amtBRange = $"Reconciliation!$J$2:$J${lastRecRow}";

        uint r = 1;
        sd.Append(MakeRow(r++, [MakeStrCell(0, 1, "KoraKagaz — Document Reconciliation Summary", 1), MakeStrCell(1, 1, "", 1), MakeStrCell(2, 1, "", 1)]));
        sd.Append(MakeRow(r++, [MakeStrCell(0, 2, "Source A", 2), MakeStrCell(1, 2, res.SourceALabel, 0), MakeStrCell(2, 2, $"{res.RecordsA.Count} record(s)", 0)]));
        sd.Append(MakeRow(r++, [MakeStrCell(0, 3, "Source B", 2), MakeStrCell(1, 3, res.SourceBLabel, 0), MakeStrCell(2, 3, $"{res.RecordsB.Count} record(s)", 0)]));
        r++; // blank row 4

        sd.Append(MakeRow(r++, [MakeStrCell(0, 5, "Reconciliation Status", 2), MakeStrCell(1, 5, "Row Count", 2), MakeStrCell(2, 5, "Notes", 2)]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 6, "Exact Match", 7),
            hasRows ? MakeFormulaCell(1, 6, $"COUNTIF({statusRange},\"Exact Match\")", res.ExactCount, 4) : MakeNumCell(1, 6, 0, 4),
            MakeStrCell(2, 6, "Matched on reference/amount/date", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 7, "Tolerance Match", 8),
            hasRows ? MakeFormulaCell(1, 7, $"COUNTIF({statusRange},\"Tolerance Match\")", res.ToleranceCount, 4) : MakeNumCell(1, 7, 0, 4),
            MakeStrCell(2, 7, "Matched within configured rounding / date / fuzzy tolerances", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 8, "Value Mismatch", 9),
            hasRows ? MakeFormulaCell(1, 8, $"COUNTIF({statusRange},\"Value Mismatch\")", res.MismatchCount, 4) : MakeNumCell(1, 8, 0, 4),
            MakeStrCell(2, 8, "Same reference/description with amount or date discrepancy", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 9, "Only in Source A", 10),
            hasRows ? MakeFormulaCell(1, 9, $"COUNTIF({statusRange},\"Only in Source A\")", res.OnlyInACount, 4) : MakeNumCell(1, 9, 0, 4),
            MakeStrCell(2, 9, $"Missing in {res.SourceBLabel}", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 10, "Only in Source B", 10),
            hasRows ? MakeFormulaCell(1, 10, $"COUNTIF({statusRange},\"Only in Source B\")", res.OnlyInBCount, 4) : MakeNumCell(1, 10, 0, 4),
            MakeStrCell(2, 10, $"Missing in {res.SourceALabel}", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 11, "Total Reconciled Rows", 5),
            MakeFormulaCell(1, 11, "SUM(B6:B10)", res.Rows.Count, 4),
            MakeStrCell(2, 11, $"{res.ExceptionCount} exception(s) require review", 5)
        ]));

        r++; // blank row 12
        sd.Append(MakeRow(r++, [MakeStrCell(0, 13, "Financial Control Totals", 2), MakeStrCell(1, 13, "Amount", 2), MakeStrCell(2, 13, "Formula Basis", 2)]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 14, $"Total Value — {res.SourceALabel}", 0),
            hasRows ? MakeFormulaCell(1, 14, $"SUM({amtARange})", (double)res.TotalAmountA, 3) : MakeNumCell(1, 14, 0, 3),
            MakeStrCell(2, 14, "Sum of Source A amounts", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 15, $"Total Value — {res.SourceBLabel}", 0),
            hasRows ? MakeFormulaCell(1, 15, $"SUM({amtBRange})", (double)res.TotalAmountB, 3) : MakeNumCell(1, 15, 0, 3),
            MakeStrCell(2, 15, "Sum of Source B amounts", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 16, "Net Variance (Source A − Source B)", 5),
            MakeFormulaCell(1, 16, "B14-B15", (double)res.NetVariance, 6),
            MakeStrCell(2, 16, "Live formula check against Reconciliation sheet", 5)
        ]));

        var ws = new S.Worksheet();
        ws.Append(new S.SheetViews(new S.SheetView { WorkbookViewId = 0U, TabSelected = true }));
        ws.Append(new S.Columns(
            new S.Column { Min = 1U, Max = 1U, Width = 34, CustomWidth = true },
            new S.Column { Min = 2U, Max = 2U, Width = 28, CustomWidth = true },
            new S.Column { Min = 3U, Max = 3U, Width = 48, CustomWidth = true }));
        ws.Append(sd);
        ws.Append(new S.MergeCells(new S.MergeCell { Reference = "A1:C1" }) { Count = 1U });

        wsPart.Worksheet = ws;
        wsPart.Worksheet.Save();
        sheets.Append(new S.Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = sheetId, Name = "Summary" });
    }

    private static void BuildDetailSheet(WorkbookPart wbPart, S.Sheets sheets, uint sheetId, string name, List<ReconcileMatchRow> rows, string labelA, string labelB)
    {
        WorksheetPart wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sd = new S.SheetData();

        string[] headers =
        [
            "Status", "Confidence", "Key / Ref",
            $"Date ({labelA})", $"Particulars ({labelA})", $"Amount ({labelA})", "Loc A",
            $"Date ({labelB})", $"Particulars ({labelB})", $"Amount ({labelB})", "Loc B",
            "Variance (A - B)", "Reconciliation Notes"
        ];
        sd.Append(MakeRow(1, headers.Select((h, c) => MakeStrCell(c, 1, h, 2))));

        uint r = 2;
        foreach (ReconcileMatchRow row in rows)
        {
            uint statusStyle = row.Status switch
            {
                ReconcileMatchStatus.ExactMatch => 7U,
                ReconcileMatchStatus.ToleranceMatch => 8U,
                ReconcileMatchStatus.ValueMismatch => 9U,
                _ => 10U
            };
            double valA = (double)(row.ItemA?.Amount ?? 0m);
            double valB = (double)(row.ItemB?.Amount ?? 0m);
            sd.Append(MakeRow(r,
            [
                MakeStrCell(0, r, row.StatusLabel, statusStyle),
                MakeStrCell(1, r, row.ConfidenceText, 0),
                MakeStrCell(2, r, row.MatchedKey, 0),
                MakeStrCell(3, r, row.DateAText, 0),
                MakeStrCell(4, r, row.DescA, 0),
                row.ItemA?.Amount is decimal a ? MakeNumCell(5, r, (double)a, 3) : MakeNumCell(5, r, 0, 3),
                MakeStrCell(6, r, row.LocA, 0),
                MakeStrCell(7, r, row.DateBText, 0),
                MakeStrCell(8, r, row.DescB, 0),
                row.ItemB?.Amount is decimal b ? MakeNumCell(9, r, (double)b, 3) : MakeNumCell(9, r, 0, 3),
                MakeStrCell(10, r, row.LocB, 0),
                MakeFormulaCell(11, r, $"F{r}-J{r}", valA - valB, 3),
                MakeStrCell(12, r, row.Reason, 0)
            ]));
            r++;
        }

        if (rows.Count > 0)
        {
            uint lastR = r - 1;
            double sumA = (double)rows.Sum(x => x.ItemA?.Amount ?? 0m);
            double sumB = (double)rows.Sum(x => x.ItemB?.Amount ?? 0m);
            sd.Append(MakeRow(r,
            [
                MakeStrCell(0, r, "TOTAL", 5),
                MakeStrCell(1, r, "", 5),
                MakeStrCell(2, r, $"{rows.Count} row(s)", 5),
                MakeStrCell(3, r, "", 5),
                MakeStrCell(4, r, "", 5),
                MakeFormulaCell(5, r, $"SUM(F2:F{lastR})", sumA, 6),
                MakeStrCell(6, r, "", 5),
                MakeStrCell(7, r, "", 5),
                MakeStrCell(8, r, "", 5),
                MakeFormulaCell(9, r, $"SUM(J2:J{lastR})", sumB, 6),
                MakeStrCell(10, r, "", 5),
                MakeFormulaCell(11, r, $"SUM(L2:L{lastR})", sumA - sumB, 6),
                MakeStrCell(12, r, "", 5)
            ]));
        }

        double[] widths = [17, 11, 18, 13, 30, 15, 11, 13, 30, 15, 11, 15, 34];
        var cols = new S.Columns();
        for (int i = 0; i < widths.Length; i++)
            cols.Append(new S.Column { Min = (uint)(i + 1), Max = (uint)(i + 1), Width = widths[i], CustomWidth = true });

        var sv = new S.SheetView { WorkbookViewId = 0U };
        sv.Append(new S.Pane { VerticalSplit = 1D, TopLeftCell = "A2", ActivePane = S.PaneValues.BottomLeft, State = S.PaneStateValues.Frozen });

        var ws = new S.Worksheet();
        ws.Append(new S.SheetViews(sv));
        ws.Append(cols);
        ws.Append(sd);

        wsPart.Worksheet = ws;
        wsPart.Worksheet.Save();
        sheets.Append(new S.Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = sheetId, Name = name });
    }

    private static S.Row MakeRow(uint rowIndex, IEnumerable<S.Cell> cells)
    {
        var row = new S.Row { RowIndex = rowIndex };
        foreach (S.Cell c in cells) row.Append(c);
        return row;
    }

    private static string ColRef(int colZeroBased, uint rowNum) => $"{(char)('A' + colZeroBased)}{rowNum}";

    private static S.Cell MakeStrCell(int col, uint row, string text, uint style) => new()
    {
        CellReference = ColRef(col, row),
        DataType = S.CellValues.InlineString,
        StyleIndex = style,
        InlineString = new S.InlineString(new S.Text(SanitizeXml(text ?? string.Empty)) { Space = SpaceProcessingModeValues.Preserve })
    };

    private static S.Cell MakeNumCell(int col, uint row, double val, uint style) => new()
    {
        CellReference = ColRef(col, row),
        StyleIndex = style,
        CellValue = new S.CellValue(val.ToString("G17", CultureInfo.InvariantCulture))
    };

    private static S.Cell MakeFormulaCell(int col, uint row, string formula, double cached, uint style) => new()
    {
        CellReference = ColRef(col, row),
        StyleIndex = style,
        CellFormula = new S.CellFormula(formula),
        CellValue = new S.CellValue(cached.ToString("G17", CultureInfo.InvariantCulture))
    };

    private static string SanitizeXml(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD))
                sb.Append(c);
        return sb.ToString();
    }

    // =======================================================================
    // 5. Normalization, Fuzzy Similarity & Excel/Header Parsing Helpers
    // =======================================================================

    internal static string NormalizeReferenceKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string digits = OcrRedactionBridge.NormalizeUnicodeDigits(raw.Trim()).ToUpperInvariant();
        string cleaned = Regex.Replace(digits, @"[\s\-_/\\:;\.#]+", "");
        if (cleaned.Length < 2) return string.Empty;
        // Strip leading zeros on purely numeric references (e.g. "001045" == "1045")
        if (cleaned.All(char.IsDigit))
            cleaned = cleaned.TrimStart('0');
        return cleaned;
    }

    private static HashSet<string> TokenizeForFuzzy(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+"))
        {
            string tok = m.Value;
            if (tok.Length >= 2 && !NoiseTokens.Contains(tok))
                set.Add(tok);
        }
        return set;
    }

    internal static double ComputeTextSimilarity(string a, string b, HashSet<string> tokA, HashSet<string> tokB)
    {
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) return 1.0;
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return 0.0;

        string na = Regex.Replace(a.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}\s]+", " ");
        string nb = Regex.Replace(b.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}\s]+", " ");
        na = Regex.Replace(na, @"\s+", " ").Trim();
        nb = Regex.Replace(nb, @"\s+", " ").Trim();
        if (na == nb) return 1.0;

        double jaccard = 0.0;
        if (tokA.Count > 0 && tokB.Count > 0)
        {
            int inter = 0;
            foreach (string t in tokA)
            {
                if (tokB.Contains(t)) inter++;
                else if (t.Length >= 4 && tokB.Any(tb => tb.Length >= 4 && (tb.StartsWith(t, StringComparison.Ordinal) || t.StartsWith(tb, StringComparison.Ordinal))))
                    inter++;
            }
            int union = Math.Max(1, tokA.Count + tokB.Count - inter);
            jaccard = Math.Min(1.0, (double)inter / union);
        }

        int maxLen = Math.Max(na.Length, nb.Length);
        double levSim = maxLen == 0 ? 1.0 : 1.0 - (double)LevenshteinDistance(na, nb, maxLen) / maxLen;
        return Math.Clamp(jaccard * 0.58 + levSim * 0.42, 0.0, 1.0);
    }

    private static int LevenshteinDistance(string s, string t, int cap)
    {
        int n = Math.Min(s.Length, 120);
        int m = Math.Min(t.Length, 120);
        if (n == 0) return m;
        if (m == 0) return n;
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return Math.Min(cap, prev[m]);
    }

    internal static bool TryParseAmount(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = OcrRedactionBridge.NormalizeUnicodeDigits(raw.Trim());
        if (s.Length > 32 || s.EndsWith('%')) return false;
        // Reject dates or phone-like IDs
        if (s.Contains('/') || s.Contains(':')) return false;

        bool negative = false;
        if (s.StartsWith('(') && s.EndsWith(')'))
        {
            negative = true;
            s = s[1..^1].Trim();
        }
        if (s.EndsWith("Cr", StringComparison.OrdinalIgnoreCase) || s.EndsWith("Cr.", StringComparison.OrdinalIgnoreCase))
        {
            negative = true;
            s = Regex.Replace(s, @"\s*Cr\.?$", "", RegexOptions.IgnoreCase).Trim();
        }
        else if (s.EndsWith("Dr", StringComparison.OrdinalIgnoreCase) || s.EndsWith("Dr.", StringComparison.OrdinalIgnoreCase))
        {
            s = Regex.Replace(s, @"\s*Dr\.?$", "", RegexOptions.IgnoreCase).Trim();
        }

        s = Regex.Replace(s, @"^(?:INR|Rs\.?|₹|\$|€|£)\s*", "", RegexOptions.IgnoreCase).Trim();
        s = s.Replace(",", "").Replace(" ", "");
        if (s.Length == 0 || !decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal parsed))
            return false;

        value = negative && parsed > 0m ? -parsed : parsed;
        return true;
    }

    internal static bool TryParseDate(string? raw, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = OcrRedactionBridge.NormalizeUnicodeDigits(raw.Trim());
        if (s.Length < 6 || s.Length > 24) return false;
        if (DateTime.TryParseExact(s, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt) && dt.Year is >= 1950 and <= 2100)
        {
            date = dt.Date;
            return true;
        }
        return false;
    }

    private static bool IsRefHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:inv|invoice|voucher|vch|ref|reference|bill\s*no|doc\s*no|po\s*no|utr|chq|cheque|gstin|pan|ack|id|code|clause|item\s*no)\b");
    private static bool IsDateHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:date|dt|dated|posting|txn\s*date|value\s*date)\b");
    private static bool IsDescHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:particular|desc|description|narration|party|vendor|supplier|customer|client|ledger|account|head|name|detail|remarks)\b");
    private static bool IsDebitHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:debit|dr|withdrawal|outflow|paid)\b");
    private static bool IsCreditHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:credit|cr|deposit|inflow|received)\b");
    private static bool IsAmountHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:amount|amt|total|value|net|gross|taxable|balance|inr|rs|fy\s*\d{2,4})\b");

    private static string FirstNonEmpty(params string?[] vals) => vals.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;
    private static string ShortDescKey(string? d) => string.IsNullOrWhiteSpace(d) ? "" : (d.Length <= 24 ? d : d[..24] + "…");

    private static int ParseExcelColumnIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return -1;
        int col = 0;
        bool any = false;
        foreach (char c in cellRef)
        {
            if (c is >= 'A' and <= 'Z') { col = col * 26 + (c - 'A' + 1); any = true; }
            else if (c is >= 'a' and <= 'z') { col = col * 26 + (c - 'a' + 1); any = true; }
            else break;
        }
        return any ? col - 1 : -1;
    }

    private static HashSet<uint> BuildExcelDateStyleIndexSet(S.Stylesheet? styles)
    {
        var set = new HashSet<uint>();
        if (styles?.CellFormats is null) return set;
        var customDateIds = new HashSet<uint>();
        if (styles.NumberingFormats is not null)
        {
            foreach (S.NumberingFormat nf in styles.NumberingFormats.Elements<S.NumberingFormat>())
            {
                string code = nf.FormatCode?.Value ?? string.Empty;
                if (nf.NumberFormatId?.Value is uint nid && Regex.IsMatch(code, @"(?i)[dmy]"))
                    customDateIds.Add(nid);
            }
        }
        uint idx = 0;
        foreach (S.CellFormat cf in styles.CellFormats.Elements<S.CellFormat>())
        {
            uint nid = cf.NumberFormatId?.Value ?? 0U;
            if ((nid >= 14 && nid <= 22) || (nid >= 45 && nid <= 47) || customDateIds.Contains(nid))
                set.Add(idx);
            idx++;
        }
        return set;
    }

    private static string ReadExcelCellDisplay(S.Cell cell, S.SharedStringTable? sst, HashSet<uint> dateStyles)
    {
        if (cell.DataType?.Value == S.CellValues.InlineString)
            return cell.InlineString?.InnerText?.Trim() ?? string.Empty;
        string raw = cell.CellValue?.Text ?? string.Empty;
        if (cell.DataType?.Value == S.CellValues.SharedString && int.TryParse(raw, out int sstIdx) && sst is not null)
            return sst.Elements<S.SharedStringItem>().ElementAtOrDefault(sstIdx)?.InnerText?.Trim() ?? string.Empty;
        if (cell.DataType?.Value == S.CellValues.Boolean)
            return raw == "1" ? "TRUE" : "FALSE";
        if (cell.StyleIndex?.Value is uint si && dateStyles.Contains(si) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double oa) && oa is >= 1000 and <= 90000)
        {
            try { return DateTime.FromOADate(oa).ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture); }
            catch (ArgumentException) { /* Non-OADate numeric value; fall through to raw text */ }
        }
        return raw.Trim();
    }
}
