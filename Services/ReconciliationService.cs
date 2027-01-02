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
    OnlyInB,
    /// <summary>Two equally good partners, or everything agrees except the document number. A person must look.</summary>
    NeedsReview
}

public sealed record ReconcileRecord(
    int RecordIndex,
    string ReferenceKey,
    DateTime? Date,
    string Description,
    decimal? Amount,
    string SourceLocator,
    int? PdfPageIndex = null,
    PdfRect? PdfBounds = null)
{
    /// <summary>Every further amount column of the row (IGST, TDS, invoice value...), by normalised heading.</summary>
    public IReadOnlyDictionary<string, decimal>? OtherAmounts { get; init; }
    /// <summary>What <see cref="Amount"/> is, by normalised heading ("Total", "Taxable value"); empty when unknown.</summary>
    public string AmountLabel { get; init; } = "";
    /// <summary>GSTIN, PAN or TAN of the other party. It says who, never which document.</summary>
    public string PartyId { get; init; } = "";
}

/// <summary>A source row that was not compared, with the reason. Nothing is left out silently.</summary>
public sealed record ReconcileExcludedRow(string Locator, string Text, string Reason);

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
        ReconcileMatchStatus.ExactMatch => "Matched",
        ReconcileMatchStatus.ToleranceMatch => "Small difference",
        ReconcileMatchStatus.ValueMismatch => "Different amount",
        ReconcileMatchStatus.OnlyInA => "Only in A",
        ReconcileMatchStatus.NeedsReview => "To review",
        _ => "Only in B"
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
    public bool IsException => Status is ReconcileMatchStatus.ValueMismatch or ReconcileMatchStatus.NeedsReview or ReconcileMatchStatus.OnlyInA or ReconcileMatchStatus.OnlyInB;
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
    public IReadOnlyList<ReconcileExcludedRow> ExcludedA { get; init; } = [];
    public IReadOnlyList<ReconcileExcludedRow> ExcludedB { get; init; } = [];
    public int NeedsReviewCount { get; init; }
    public int ExceptionCount => MismatchCount + NeedsReviewCount + OnlyInACount + OnlyInBCount;
    public int MatchedCount => ExactCount + ToleranceCount;
    public string Summary =>
        $"{MatchedCount} matched ({ExactCount} exact, {ToleranceCount} tolerance) • {MismatchCount} mismatch • {NeedsReviewCount} to review • {OnlyInACount} only in A • {OnlyInBCount} only in B • Net Diff: {NetVariance:+#,##0.00;-#,##0.00;0.00}";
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
        "MMM dd, yyyy", "dd-MMM-yy", "dd/MM/yy", "dd-MM-yy"
    ];

    private static readonly string[] MonthFirstDateFormats = ["MM/dd/yyyy", "M/d/yyyy", "MM-dd-yyyy", "M-d-yyyy", "MM/dd/yy", "MM-dd-yy"];

    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "pvt", "ltd", "private", "limited", "llp", "inc", "co", "company", "corp", "m/s", "ms",
        "the", "and", "of", "for", "to", "by", "from", "in", "on", "a", "an", "no", "nos", "rs", "inr"
    };

    [GeneratedRegex(@"(?i)\b(?:grand\s+total|sub[\s\-]?total|total\b|closing\s+balance|opening\s+balance|balance\s+c/?f|balance\s+b/?f|carried\s+forward|brought\s+forward|page\s+\d+\s+of\s+\d+)\b")]
    private static partial Regex SummaryRowRegex();

    [GeneratedRegex(@"(?i)\b(?:grand\s+total|sub[\s\-]?total|closing\s+balance|opening\s+balance|balance\s+c/?f|balance\s+b/?f|carried\s+forward|brought\s+forward|page\s+\d+\s+of\s+\d+)\b")]
    private static partial Regex CertainSummaryRegex();

    /// <summary>
    /// A total or balance line, as opposed to an entry whose party is called "Total Lubricants". An entry has its own
    /// document number, or at least a date.
    /// </summary>
    private static bool IsSummaryRow(string rowText, string refKey, bool hasDate)
    {
        if (!SummaryRowRegex().IsMatch(rowText)) return false;
        if (refKey.Any(char.IsDigit) && !SummaryRowRegex().IsMatch(refKey)) return false;
        return CertainSummaryRegex().IsMatch(rowText) || !hasDate;
    }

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
        CancellationToken ct = default,
        ICollection<ReconcileExcludedRow>? excluded = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Reconciliation source file not found.", filePath);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => await ExtractRecordsFromPdfBytesAsync(await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false), password, useOcrForScanned, progress, ct, excluded).ConfigureAwait(false),
            ".xlsx" => await Task.Run(() => ExtractRecordsFromExcelBytes(File.ReadAllBytes(filePath), excluded), ct).ConfigureAwait(false),
            ".csv" or ".tsv" or ".txt" => await Task.Run(() => ExtractRecordsFromCsvText(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(filePath), out _), excluded), ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"Unsupported reconciliation format '{ext}'. Supported: .pdf, .xlsx, .csv, .tsv, .txt")
        };
    }

    public static async Task<List<ReconcileRecord>> ExtractRecordsFromPdfBytesAsync(
        byte[] pdfBytes,
        string? password = null,
        bool useOcrForScanned = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        ICollection<ReconcileExcludedRow>? excluded = null)
    {
        using var engine = PdfEngine.OpenBytes(pdfBytes, "reconcile_src.pdf", "reconcile_src.pdf", password);
        return await ExtractRecordsFromPdfEngineAsync(engine, useOcrForScanned, progress, ct, excluded).ConfigureAwait(false);
    }

    public static async Task<List<ReconcileRecord>> ExtractRecordsFromPdfEngineAsync(
        PdfEngine engine,
        bool useOcrForScanned = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        ICollection<ReconcileExcludedRow>? excluded = null)
    {
        var records = new List<ReconcileRecord>();
        int nextIdx = 1;
        using PdfEngine? filled = await Task.Run(() => PdfConverterService.WithTypedValues(engine), ct).ConfigureAwait(false);

        for (int p = 0; p < engine.PageCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            if (engine.PageCount > 3)
                progress?.Report($"Extracting records from {engine.FileName} (page {p + 1}/{engine.PageCount})...");

            List<PageBlock> blocks = await PdfConverterService.AnalyzePageStructureAsync(filled ?? engine, p, useOcrForScanned, ct).ConfigureAwait(false);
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
                ExtractRecordsFromTableMatrix(matrix, $"p.{p + 1}", p, rowRects, records, ref nextIdx, excluded: excluded);
            }

            // If a page had no structured table records, parse freeform lines (statements, vouchers, clauses, schedules)
            if (records.Count == beforePage)
            {
                foreach (LinePageBlock lb in blocks.OfType<LinePageBlock>())
                {
                    string line = lb.Line.PlainText.Trim();
                    if (line.Length < 4) continue;
                    ReconcileRecord? parsed = TryParseFreeformLine(line, $"p.{p + 1}", p, new PdfRect(lb.Line.Left, lb.Line.Top, lb.Line.Right, lb.Line.Bottom), nextIdx);
                    if (IsSummaryRow(line, parsed?.ReferenceKey ?? string.Empty, parsed?.Date is not null))
                    {
                        excluded?.Add(new ReconcileExcludedRow($"p.{p + 1}", line, "Total or balance line"));
                        continue;
                    }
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

    public static List<ReconcileRecord> ExtractRecordsFromExcelBytes(byte[] xlsxBytes, ICollection<ReconcileExcludedRow>? excluded = null)
    {
        var records = new List<ReconcileRecord>();
        int nextIdx = 1;

        using var ms = new MemoryStream(xlsxBytes, writable: false);
        using SpreadsheetDocument doc = SpreadsheetDocument.Open(ms, false);
        WorkbookPart? wbPart = doc.WorkbookPart;
        if (wbPart?.Workbook?.Sheets is null) return records;

        S.SharedStringTable? sst = wbPart.SharedStringTablePart?.SharedStringTable;
        (HashSet<uint> dateStyleIndices, Dictionary<uint, string> sideOfStyle) = ReadExcelStyles(wbPart.WorkbookStylesPart?.Stylesheet);
        bool date1904 = wbPart.Workbook.WorkbookProperties?.Date1904?.Value == true;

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
                    rowVals.Add(TextQualitySanitizer.SanitizeForConsumption(ReadExcelCellDisplay(cell, sst, dateStyleIndices, sideOfStyle, date1904), healLineHyphens: false));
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

            ExtractRecordsFromTableMatrix(matrix, sheetName, pdfPageIndex: null, rowRects: null, records, ref nextIdx, excelRowNumbers: rowNumbers, excluded: excluded);
        }

        return records;
    }

    public static List<ReconcileRecord> ExtractRecordsFromCsvText(string csvText, ICollection<ReconcileExcludedRow>? excluded = null)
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

        ExtractRecordsFromTableMatrix(matrix, "Row", pdfPageIndex: null, rowRects: null, records, ref nextIdx, excluded: excluded);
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
        List<uint>? excelRowNumbers = null,
        ICollection<ReconcileExcludedRow>? excluded = null)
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
                else if (!string.IsNullOrWhiteSpace(cell) && !TryParseAmount(cell, out _) && !IsDateInAnyOrder(cell))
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

        int refCol = -1, dateCol = -1, descCol = -1, amtCol = -1, debitCol = -1, creditCol = -1, partyCol = -1;
        if (hasHeader)
        {
            string[] heads = [.. matrix[headerRow].Select(h => h.Trim())];
            int Best(Func<string, int> rank)
            {
                int best = Enumerable.Range(0, colCount).Where(c => c != refCol && c != partyCol).OrderByDescending(c => rank(heads[c])).FirstOrDefault(-1);
                return best >= 0 && rank(heads[best]) > 0 ? best : -1;
            }
            partyCol = Array.FindIndex(heads, h => PartyIdHeaderRegex().IsMatch(h));
            refCol = Best(ReferenceHeaderRank);
            dateCol = Best(h => !IsDateHeader(h) ? 0 : DocumentWordRegex().IsMatch(h) ? 2 : 1);
            for (int c = 0; c < colCount; c++)
            {
                string h = heads[c];
                if (h.Length == 0 || c == refCol || c == dateCol || c == partyCol || IsDateHeader(h) || ReferenceHeaderRank(h) > 2) continue;
                if (debitCol < 0 && IsDebitHeader(h)) debitCol = c;
                else if (creditCol < 0 && IsCreditHeader(h)) creditCol = c;
                else if (amtCol < 0 && IsAmountHeader(h) && !NotAnAmountRegex().IsMatch(h)) amtCol = c;
                else if (descCol < 0 && IsDescHeader(h)) descCol = c;
            }
            // A list with one line for each GSTIN or PAN and no document numbers: there the ID is the number.
            if (refCol < 0 && partyCol >= 0)
            {
                List<string> ids = [.. matrix.Skip(startRow).Select(x => x[partyCol].Trim()).Where(x => x.Length > 0)];
                if (ids.Count > 0 && ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() >= ids.Count * 0.95) (refCol, partyCol) = (partyCol, -1);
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
                    if (IsDateInAnyOrder(v)) colDateHits[c]++;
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
                // Of two columns full of dates the first one counts, also when a scan spoiled one of its dates.
                int most = colDateHits.Max(), best = Array.FindIndex(colDateHits, n => n >= most * 0.75);
                if (most >= Math.Max(1, sampleRows / 3)) dateCol = best;
            }
            if (amtCol < 0 && debitCol < 0 && creditCol < 0)
            {
                // Prefer rightmost predominantly numeric column (standard accounting schedules put primary amount on the right)
                int best = -1;
                for (int c = colCount - 1; c >= 0; c--)
                {
                    if (c == dateCol || c == refCol || c == partyCol) continue;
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
                    .Where(c => c != dateCol && c != partyCol && c != amtCol && c != debitCol && c != creditCol)
                    .OrderByDescending(c => colCodeHits[c])
                    .FirstOrDefault(-1);
                if (best >= 0 && colCodeHits[best] >= Math.Max(1, sampleRows / 2)) refCol = best;
            }
            if (descCol < 0)
            {
                int best = Enumerable.Range(0, colCount)
                    .Where(c => c != dateCol && c != partyCol && c != amtCol && c != debitCol && c != creditCol && c != refCol)
                    .OrderByDescending(c => colTextScore[c])
                    .FirstOrDefault(-1);
                if (best >= 0 && colTextScore[best] > 0) descCol = best;
            }
        }

        // Day-first unless the column itself proves otherwise: some value only works month-first and none only day-first.
        bool monthFirst = false;
        if (dateCol >= 0)
        {
            var dateTexts = matrix.Skip(startRow).Where(x => dateCol < x.Count).Select(x => x[dateCol].Trim()).ToList();
            monthFirst = dateTexts.Any(d => !TryParseDate(d, out _) && TryParseDate(d, out _, monthFirst: true))
                      && !dateTexts.Any(d => TryParseDate(d, out _) && !TryParseDate(d, out _, monthFirst: true));
        }

        // Further amount columns, so that a wrong tax figure beside a correct taxable value is seen.
        var otherAmountCols = new List<(int Col, string Label)>();
        if (hasHeader)
        {
            for (int c = 0; c < colCount; c++)
            {
                if (c == partyCol || c == refCol || c == dateCol || c == descCol || c == amtCol || c == debitCol || c == creditCol) continue;
                string label = NormalizeAmountHeading(matrix[headerRow][c]);
                if (label.Length > 0 && otherAmountCols.All(o => o.Label != label)) otherAmountCols.Add((c, label));
            }
        }

        string amountLabel = hasHeader && amtCol >= 0 && debitCol < 0 && creditCol < 0 ? NormalizeAmountHeading(matrix[headerRow][amtCol]) : "";

        for (int r = startRow; r < matrix.Count; r++)
        {
            List<string> row = matrix[r];
            string joined = string.Join(" ", row.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
            if (joined.Length < 2) continue;
            string loc = pdfPageIndex.HasValue
                ? $"{sourcePrefix} R{r + 1}"
                : (excelRowNumbers is not null && r < excelRowNumbers.Count ? $"{sourcePrefix}!R{excelRowNumbers[r]}" : $"{sourcePrefix} {r + 1}");

            // Skip repeated table headers on multi-page PDFs
            if (hasHeader && r > headerRow && row.SequenceEqual(matrix[headerRow])) continue;

            string refKey = refCol >= 0 && refCol < row.Count ? row[refCol].Trim() : string.Empty;
            DateTime? dt = (dateCol >= 0 && dateCol < row.Count && TryParseDate(row[dateCol], out DateTime parsedDt, monthFirst)) ? parsedDt : null;
            if (IsSummaryRow(joined, refKey, dt is not null))
            {
                excluded?.Add(new ReconcileExcludedRow(loc, joined, "Total or balance line"));
                continue;
            }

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
                    if (c == dateCol || c == amtCol || c == debitCol || c == creditCol || c == refCol || c == partyCol) continue;
                    if (row[c].Any(char.IsLetterOrDigit)) otherParts.Add(row[c].Trim()); // "—" is an empty cell
                }
                desc = string.Join(" — ", otherParts);
            }
            if (string.IsNullOrWhiteSpace(refKey) && !string.IsNullOrWhiteSpace(desc))
            {
                Match rm = InlineRefCodeRegex().Match(desc);
                if (rm.Success) refKey = rm.Value.Trim();
            }

            if (string.IsNullOrWhiteSpace(refKey) && string.IsNullOrWhiteSpace(desc) && amt is null)
            {
                excluded?.Add(new ReconcileExcludedRow(loc, joined, "No reference, description or amount"));
                continue;
            }

            PdfRect? rect = rowRects is not null && r < rowRects.Count ? rowRects[r] : null;

            Dictionary<string, decimal>? others = null;
            foreach (var (c, label) in otherAmountCols)
                if (c < row.Count && TryParseAmount(row[c], out decimal ov)) (others ??= new(StringComparer.Ordinal))[label] = Math.Round(ov, 2);

            output.Add(new ReconcileRecord(nextIdx++, refKey, dt, desc, amt, loc, pdfPageIndex, rect) { OtherAmounts = others, AmountLabel = amountLabel, PartyId = partyCol >= 0 && partyCol < row.Count ? Regex.Replace(row[partyCol], @"\s", "").ToUpperInvariant() : "" });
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
                if (result.ExcludedA.Count + result.ExcludedB.Count > 0) BuildExcludedSheet(wbPart, sheets, 4U, result);

                workbook.Append(new S.CalculationProperties { CalculationId = 191029U, FullCalculationOnLoad = true });
                workbook.Save();
            }

            SafeFile.CommitTempFile(tmp, outputXlsxPath);
            AppLogger.Action("Reconcile", $"Exported Excel reconciliation report '{outputXlsxPath}' ({result.Rows.Count} rows) in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            SafeFile.TryDelete(tmp, "Reconcile");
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
        sd.Append(MakeRow(r++, [MakeStrCell(0, 2, "Source A", 2), MakeStrCell(1, 2, res.SourceALabel, 0), MakeStrCell(2, 2, $"{Words.N(res.RecordsA.Count, "record")}", 0)]));
        sd.Append(MakeRow(r++, [MakeStrCell(0, 3, "Source B", 2), MakeStrCell(1, 3, res.SourceBLabel, 0), MakeStrCell(2, 3, $"{Words.N(res.RecordsB.Count, "record")}", 0)]));
        r++; // blank row 4

        sd.Append(MakeRow(r++, [MakeStrCell(0, 5, "Reconciliation Status", 2), MakeStrCell(1, 5, "Row Count", 2), MakeStrCell(2, 5, "Notes", 2)]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 6, "Matched", 7),
            hasRows ? MakeFormulaCell(1, 6, $"COUNTIF({statusRange},\"Matched\")", res.ExactCount, 4) : MakeNumCell(1, 6, 0, 4),
            MakeStrCell(2, 6, "Matched on reference/amount/date", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 7, "Small difference", 8),
            hasRows ? MakeFormulaCell(1, 7, $"COUNTIF({statusRange},\"Small difference\")", res.ToleranceCount, 4) : MakeNumCell(1, 7, 0, 4),
            MakeStrCell(2, 7, "Matched within configured rounding / date / fuzzy tolerances", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 8, "Different amount", 9),
            hasRows ? MakeFormulaCell(1, 8, $"COUNTIF({statusRange},\"Different amount\")", res.MismatchCount, 4) : MakeNumCell(1, 8, 0, 4),
            MakeStrCell(2, 8, "Same reference/description with amount or date discrepancy", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 9, "To review", 9),
            hasRows ? MakeFormulaCell(1, 9, $"COUNTIF({statusRange},\"To review\")", res.NeedsReviewCount, 4) : MakeNumCell(1, 9, 0, 4),
            MakeStrCell(2, 9, "Two equally good partners, or only the document number differs", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 10, "Only in A", 10),
            hasRows ? MakeFormulaCell(1, 10, $"COUNTIF({statusRange},\"Only in A\")", res.OnlyInACount, 4) : MakeNumCell(1, 10, 0, 4),
            MakeStrCell(2, 10, $"Missing in {res.SourceBLabel}", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 11, "Only in B", 10),
            hasRows ? MakeFormulaCell(1, 11, $"COUNTIF({statusRange},\"Only in B\")", res.OnlyInBCount, 4) : MakeNumCell(1, 11, 0, 4),
            MakeStrCell(2, 11, $"Missing in {res.SourceALabel}", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 12, "Total Reconciled Rows", 5),
            MakeFormulaCell(1, 12, "SUM(B6:B11)", res.Rows.Count, 4),
            MakeStrCell(2, 12, $"{Words.N(res.ExceptionCount, "exception")} require review", 5)
        ]));

        r++; // blank row 13
        sd.Append(MakeRow(r++, [MakeStrCell(0, 14, "Financial Control Totals", 2), MakeStrCell(1, 14, "Amount", 2), MakeStrCell(2, 14, "Formula Basis", 2)]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 15, $"Total Value — {res.SourceALabel}", 0),
            hasRows ? MakeFormulaCell(1, 15, $"SUM({amtARange})", (double)res.TotalAmountA, 3) : MakeNumCell(1, 15, 0, 3),
            MakeStrCell(2, 15, "Sum of Source A amounts", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 16, $"Total Value — {res.SourceBLabel}", 0),
            hasRows ? MakeFormulaCell(1, 16, $"SUM({amtBRange})", (double)res.TotalAmountB, 3) : MakeNumCell(1, 16, 0, 3),
            MakeStrCell(2, 16, "Sum of Source B amounts", 0)
        ]));
        sd.Append(MakeRow(r++, [
            MakeStrCell(0, 17, "Net Variance (Source A − Source B)", 5),
            MakeFormulaCell(1, 17, "B15-B16", (double)res.NetVariance, 6),
            MakeStrCell(2, 17, "Live formula check against Reconciliation sheet", 5)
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
                ReconcileMatchStatus.ValueMismatch or ReconcileMatchStatus.NeedsReview => 9U,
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
                MakeStrCell(2, r, $"{Words.N(rows.Count, "row")}", 5),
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

    private static void BuildExcludedSheet(WorkbookPart wbPart, S.Sheets sheets, uint sheetId, ReconciliationResult result)
    {
        WorksheetPart wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sd = new S.SheetData();
        string[] headers = ["Source", "Location", "Row text", "Why it was not compared"];
        sd.Append(MakeRow(1, headers.Select((h, c) => MakeStrCell(c, 1, h, 2))));
        uint r = 2;
        foreach (var (label, row) in result.ExcludedA.Select(x => (result.SourceALabel, x)).Concat(result.ExcludedB.Select(x => (result.SourceBLabel, x))))
        {
            sd.Append(MakeRow(r, [MakeStrCell(0, r, label, 0), MakeStrCell(1, r, row.Locator, 0), MakeStrCell(2, r, row.Text, 0), MakeStrCell(3, r, row.Reason, 0)]));
            r++;
        }
        var ws = new S.Worksheet();
        ws.Append(new S.Columns(
            new S.Column { Min = 1U, Max = 2U, Width = 24, CustomWidth = true },
            new S.Column { Min = 3U, Max = 3U, Width = 70, CustomWidth = true },
            new S.Column { Min = 4U, Max = 4U, Width = 36, CustomWidth = true }));
        ws.Append(sd);
        wsPart.Worksheet = ws;
        wsPart.Worksheet.Save();
        sheets.Append(new S.Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = sheetId, Name = "Rows_Not_Compared" });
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
        var set = new HashSet<string>(StringComparer.Ordinal); // the words are in lower case
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+"))
        {
            string tok = m.Value;
            if (tok.Length >= 2 && !NoiseTokens.Contains(tok))
                set.Add(tok);
        }
        return set;
    }

    /// <summary>Lower case, without punctuation and double spaces.</summary>
    private static string PlainText(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();

    /// <summary>The same letters, with spaces in other places, as scans often have it. Between digits a space counts: 12 3 is not 1 23.</summary>
    internal static bool SameButForSpaces(string a, string b)
    {
        int i = 0, j = 0;
        while (true)
        {
            bool gapA = i < a.Length && a[i] == ' ', gapB = j < b.Length && b[j] == ' ';
            if (gapA) i++;
            if (gapB) j++;
            if (i >= a.Length || j >= b.Length) return i >= a.Length && j >= b.Length && a.Length > 0 && b.Length > 0;
            if (a[i] != b[j] || gapA != gapB && i > 0 && j > 0 && char.IsDigit(a[i]) && char.IsDigit(a[i - (gapA ? 2 : 1)])) return false;
            i++; j++;
        }
    }

    /// <summary>0 to 1 for two texts prepared by <see cref="PlainText"/>. A result below <paramref name="floor"/> may be too high, but never above the floor.</summary>
    private static double ComputeTextSimilarity(string na, string nb, HashSet<string> tokA, HashSet<string> tokB, double floor)
    {
        if (na == nb || SameButForSpaces(na, nb)) return 1.0;
        if (na.Length == 0 || nb.Length == 0) return 0.0;

        double jaccard = 0.0;
        if (tokA.Count > 0 && tokB.Count > 0)
        {
            int inter = 0;
            foreach (string t in tokA)
            {
                if (tokB.Contains(t)) { inter++; continue; }
                if (t.Length < 4) continue;
                foreach (string o in tokB)
                    if (o.Length >= 4 && (o.StartsWith(t, StringComparison.Ordinal) || t.StartsWith(o, StringComparison.Ordinal))) { inter++; break; }
            }
            jaccard = Math.Min(1.0, (double)inter / Math.Max(1, tokA.Count + tokB.Count - inter));
        }

        // Letter by letter, but only as far as the result can still reach the floor.
        int maxLen = Math.Max(na.Length, nb.Length);
        int cap = floor <= 0 ? maxLen : (int)Math.Floor((1.0 - (floor - jaccard * 0.58) / 0.42) * maxLen + 1e-9) + 1;
        if (cap <= 0 || maxLen - Math.Min(na.Length, nb.Length) >= cap && cap < maxLen)
            return maxLen >= 40 && IsSameLongText(na, nb) ? ScannedAlike : Math.Min(floor * 0.999, jaccard * 0.58 + 0.42);
        cap = Math.Min(cap, maxLen);
        double levSim = 1.0 - (double)LevenshteinDistance(na, nb, cap) / maxLen, result = Math.Clamp(jaccard * 0.58 + levSim * 0.42, 0.0, 1.0);
        return result < ScannedAlike && maxLen >= 40 && IsSameLongText(na, nb) ? ScannedAlike : result;
    }

    private const double ScannedAlike = 0.91; // enough to be the same row, not enough to be called exact

    /// <summary>A long text as a scan gives it: a few wrong letters and lost spaces, but every digit the same.</summary>
    private static bool IsSameLongText(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > a.Length / 5) return false;
        string x = a.Replace(" ", ""), y = b.Replace(" ", "");
        int most = Math.Max(x.Length, y.Length) / 25;
        return Math.Abs(x.Length - y.Length) <= most && x.Where(char.IsDigit).SequenceEqual(y.Where(char.IsDigit))
            && LevenshteinDistance(x, y, Math.Min(most, 4) + 1) <= Math.Min(most, 4);
    }

    /// <summary>Number of changed letters among the first 120, or <paramref name="cap"/> as soon as it is at least that.</summary>
    private static int LevenshteinDistance(string s, string t, int cap)
    {
        ReadOnlySpan<char> a = s.AsSpan(0, Math.Min(s.Length, 120)), b = t.AsSpan(0, Math.Min(t.Length, 120));
        int same = a.CommonPrefixLength(b);
        a = a[same..]; b = b[same..];
        while (a.Length > 0 && b.Length > 0 && a[^1] == b[^1]) { a = a[..^1]; b = b[..^1]; }
        int n = a.Length, m = b.Length;
        if (n == 0 || m == 0 || Math.Abs(n - m) >= cap) return Math.Min(cap, Math.Max(n, m));
        Span<int> prev = stackalloc int[m + 1], curr = stackalloc int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            int from = Math.Max(1, i - cap), to = Math.Min(m, i + cap), least = curr[0] = i;
            if (from > 1) curr[from - 1] = cap;
            for (int j = from; j <= to; j++)
            {
                int v = Math.Min(Math.Min(curr[j - 1], prev[j]) + 1, prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                curr[j] = v;
                if (v < least) least = v;
            }
            if (to < m) curr[to + 1] = cap;
            if (least >= cap) return cap;
            Span<int> swap = prev; prev = curr; curr = swap;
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
            s = Regex.Replace(s, @"\s*Cr\.?$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        }
        else if (s.EndsWith("Dr", StringComparison.OrdinalIgnoreCase) || s.EndsWith("Dr.", StringComparison.OrdinalIgnoreCase))
        {
            s = Regex.Replace(s, @"\s*Dr\.?$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        }

        s = Regex.Replace(s, @"^(?:INR|Rs\.?|₹|\$|€|£)\s*", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        s = s.Replace(",", "").Replace(" ", "");
        if (s.Length == 0 || !decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal parsed))
            return false;

        value = negative && parsed > 0m ? -parsed : parsed;
        return true;
    }

    private static bool IsDateInAnyOrder(string raw) => TryParseDate(raw, out _) || TryParseDate(raw, out _, monthFirst: true);

    /// <summary>One spelling per kind of amount column; empty when the column is not an amount worth comparing.</summary>
    private static string NormalizeAmountHeading(string heading)
    {
        string h = Regex.Replace(heading.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        if (h.Length == 0 || Regex.IsMatch(h, @"\b(?:rate|qty|quantity|balance|period|month|year|date|no|number|type|code|pos|gstin|pan)\b")) return string.Empty;
        if (Regex.IsMatch(h, @"\b(?:igst|integrated)\b")) return "IGST";
        if (Regex.IsMatch(h, @"\b(?:cgst|central)\b")) return "CGST";
        if (Regex.IsMatch(h, @"\b(?:sgst|utgst|state)\b")) return "SGST";
        if (Regex.IsMatch(h, @"\bcess\b")) return "Cess";
        if (Regex.IsMatch(h, @"\btds\b|\btax deducted\b")) return "TDS";
        if (Regex.IsMatch(h, @"\btcs\b")) return "TCS";
        if (Regex.IsMatch(h, @"\btaxable\b")) return "Taxable value";
        if (Regex.IsMatch(h, @"^(?:total|(?:gross|grand) total|(?:total )?(?:invoice|bill|document|total) (?:value|amount|amt|total))(?: rs| inr)?$")) return "Total";
        return IsAmountHeader(h) || Regex.IsMatch(h, @"\b(?:tax|gst)\b") ? h : string.Empty;
    }

    private static List<string> OtherAmountDifferences(ReconcileRecord a, ReconcileRecord b, decimal tolerance)
    {
        var found = new List<string>();
        if (a.OtherAmounts is null || b.OtherAmounts is null) return found;
        foreach (var (label, valueA) in a.OtherAmounts)
            if (b.OtherAmounts.TryGetValue(label, out decimal valueB) && Math.Abs(valueA - valueB) > tolerance)
                found.Add($"{label} differs by {valueA - valueB:+#,##0.00;-#,##0.00}");
        if (found.Count > 1)
        {
            decimal Tax(ReconcileRecord r) => new[] { "IGST", "CGST", "SGST" }.Sum(k => r.OtherAmounts!.GetValueOrDefault(k));
            if (Math.Abs(Tax(a) - Tax(b)) <= tolerance) found.Add("same tax in total, IGST against CGST and SGST");
        }
        return found;
    }

    internal static bool TryParseDate(string? raw, out DateTime date, bool monthFirst = false)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = OcrRedactionBridge.NormalizeUnicodeDigits(raw.Trim());
        if (s.Length < 6 || s.Length > 24) return false;
        if (DateTime.TryParseExact(s, monthFirst ? [.. MonthFirstDateFormats, .. SupportedDateFormats.Where(f => !f.StartsWith("dd/MM", StringComparison.Ordinal) && !f.StartsWith("d/M", StringComparison.Ordinal) && !f.StartsWith("dd-MM-", StringComparison.Ordinal) && !f.StartsWith("d-M-", StringComparison.Ordinal))] : SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt) && dt.Year is >= 1950 and <= 2100)
        {
            date = dt.Date;
            return true;
        }
        return false;
    }

    private static bool IsRefHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:inv|invoice|voucher|vch|ref|reference|bill\s*no|doc\s*no|po\s*no|utr|chq|cheque|ack|id|code|clause|item\s*no)\b", RegexOptions.CultureInvariant);
    [GeneratedRegex(@"\b(?:gstin|gst\s*(?:no|number|in)|uin|pan|tan)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartyIdHeaderRegex();

    [GeneratedRegex(@"\b(?:inv|invoice|bill|doc|document|challan)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentWordRegex();

    [GeneratedRegex(@"\b(?:date|dt|dated|type|name|period|rate|place|status|no|number|count|qty|quantity)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotAnAmountRegex();

    /// <summary>How surely a heading names the document's number. The supplier's invoice number comes before our own voucher number.</summary>
    private static int ReferenceHeaderRank(string h)
    {
        if (h.Length == 0 || IsDateHeader(h) || PartyIdHeaderRegex().IsMatch(h) || Regex.IsMatch(h, @"(?i)\b(?:type|name|value|amount|amt|total|rate|status|period)\b")) return 0;
        bool number = Regex.IsMatch(h, @"(?i)\b(?:no|nos|num|number|id)\b|#");
        if (DocumentWordRegex().IsMatch(h)) return number ? 5 : 3;
        return !IsRefHeader(h) ? 0 : number || Regex.IsMatch(h, @"(?i)\b(?:ref|reference|utr|chq|cheque|voucher|vch)\b") ? 4 : 2;
    }

    private static bool IsDateHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:date|dt|dated|posting|txn\s*date|value\s*date)\b", RegexOptions.CultureInvariant);
    private static bool IsDescHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:particular|desc|description|narration|party|vendor|supplier|customer|client|ledger|account|head|name|detail|remarks)\b", RegexOptions.CultureInvariant);
    private static bool IsDebitHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:debit|dr|withdrawal|outflow|paid)\b", RegexOptions.CultureInvariant);
    private static bool IsCreditHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:credit|cr|deposit|inflow|received)\b", RegexOptions.CultureInvariant);
    private static bool IsAmountHeader(string h) => Regex.IsMatch(h, @"(?i)\b(?:amount|amt|total|value|net|gross|taxable|balance|inr|rs|fy\s*\d{2,4})\b", RegexOptions.CultureInvariant);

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

    /// <summary>The styles that show a date, and those that write Dr or Cr behind the number (Tally does): that word is part of the amount.</summary>
    private static (HashSet<uint> Dates, Dictionary<uint, string> Sides) ReadExcelStyles(S.Stylesheet? styles)
    {
        var set = new HashSet<uint>(); var sides = new Dictionary<uint, string>();
        if (styles?.CellFormats is null) return (set, sides);
        var customDateIds = new HashSet<uint>(); var customSides = new Dictionary<uint, string>();
        if (styles.NumberingFormats is not null)
        {
            foreach (S.NumberingFormat nf in styles.NumberingFormats.Elements<S.NumberingFormat>())
            {
                string code = nf.FormatCode?.Value ?? string.Empty;
                if (nf.NumberFormatId?.Value is not uint nid) continue;
                // Words and colours are no dates: 0.00" Dr", [Red]0.00
                string bare = Regex.Replace(code, @"""[^""]*""|\\.|_.|\*.|\[[^\]]*\]|(?<=s)\.0+", "", RegexOptions.IgnoreCase);
                if (Regex.IsMatch(bare, "(?i)[dmy]", RegexOptions.CultureInvariant) && !Regex.IsMatch(bare, "[0#]")) customDateIds.Add(nid);
                else if (Regex.IsMatch(code, @"(?i)\b(Dr|Cr)\b")) customSides[nid] = code;
            }
        }
        uint idx = 0;
        foreach (S.CellFormat cf in styles.CellFormats.Elements<S.CellFormat>())
        {
            uint nid = cf.NumberFormatId?.Value ?? 0U;
            if ((nid >= 14 && nid <= 22) || (nid >= 45 && nid <= 47) || customDateIds.Contains(nid))
                set.Add(idx);
            if (customSides.TryGetValue(nid, out string? side)) sides[idx] = side;
            idx++;
        }
        return (set, sides);
    }

    private static string ReadExcelCellDisplay(S.Cell cell, S.SharedStringTable? sst, HashSet<uint> dateStyles, Dictionary<uint, string> sides, bool date1904)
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
            try { return DateTime.FromOADate(oa + (date1904 ? 1462 : 0)).ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture); }
            catch (ArgumentException) { /* Non-OADate numeric value; fall through to raw text */ }
        }
        if (cell.StyleIndex?.Value is uint styled && sides.TryGetValue(styled, out string? format) && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal amount) && amount != 0)
        {
            string[] parts = format.Split(';');
            bool ownPart = amount < 0 && parts.Length > 1; // the second part is for negative numbers and shows them without a sign
            Match word = Regex.Match(parts[ownPart ? 1 : 0], @"(?i)\b(Dr|Cr)\b");
            if (word.Success && (amount > 0 || ownPart)) return $"{Math.Abs(amount).ToString(CultureInfo.InvariantCulture)} {(word.Value.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr")}";
        }
        return raw.Trim();
    }
}
