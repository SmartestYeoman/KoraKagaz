using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace KoraKagaz;

public sealed record QuickSumResult(
    int Count,
    decimal Sum,
    decimal Average,
    decimal Min,
    decimal Max,
    IReadOnlyList<decimal> Values,
    bool UsedOcr);

/// <summary>
/// Instant financial / audit Quick-Sum Snip engine (Ctrl+Alt+S).
/// Extracts numeric values from any dragged PDF region (digital text or scanned pages via offline OCR),
/// handles Indian (1,23,456.78) and international (1,234,567.89) grouping, currency prefixes (₹/Rs./$/€),
/// accounting parenthetical negatives (12,500.00), and filters out dates and alphanumeric IDs (PAN/GSTIN/Invoice Nos).
/// </summary>
public static partial class QuickSumService
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    [GeneratedRegex(@"(?<!\d)\d{1,2}[/\-\.]\d{1,2}[/\-\.]\d{2,4}(?!\d)", RegexOptions.Compiled)]
    private static partial Regex DatePatternRegex();

    [GeneratedRegex(@"(?<!\d)\d{4}[/\-]\d{2,4}(?!\d)", RegexOptions.Compiled)]
    private static partial Regex FyDatePatternRegex();

    // Matches standalone currency / numeric tokens while rejecting alphanumeric IDs like INV-2026-001 or ABCPE1234F
    [GeneratedRegex(
        @"(?<![A-Za-z0-9/\\\-_])(?<paren>\()?\s*(?:(?:Rs\.?|INR|USD|EUR|GBP)\s*|[₹$€£]\s*)?(?<sign>[+\-\u2212])?\s*(?<num>\d{1,3}(?:,\d{2,3})+(?:\.\d+)?|\d+(?:\.\d+)?)(?<pct>%)?\s*(?<close>\))?(?![A-Za-z0-9/\-_])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex NumericTokenRegex();

    public static List<decimal> ParseNumbersFromText(string? rawText)
    {
        var values = new List<decimal>();
        if (string.IsNullOrWhiteSpace(rawText)) return values;

        // Normalize Devanagari / full-width digits & strip zero-width chars
        string clean = TextQualitySanitizer.SanitizeForConsumption(rawText);
        // Strip dates & financial years (e.g., 14/04/2026, 2025-26) so day/month/year numbers are never summed
        clean = DatePatternRegex().Replace(clean, " ");
        clean = FyDatePatternRegex().Replace(clean, " ");

        foreach (Match m in NumericTokenRegex().Matches(clean))
        {
            // Skip percentages (e.g., 18%, 10.5%) so GST/TDS rate columns don't pollute amount totals
            if (m.Groups["pct"].Success) continue;

            string rawNum = m.Groups["num"].Value.Replace(",", string.Empty, StringComparison.Ordinal);
            if (!decimal.TryParse(rawNum, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal val))
                continue;

            bool isNeg = (m.Groups["paren"].Success && m.Groups["close"].Success)
                || m.Groups["sign"].Value is "-" or "\u2212";
            if (isNeg && val > 0) val = -val;

            values.Add(val);
        }

        return values;
    }

    public static QuickSumResult Compute(IReadOnlyList<decimal> values, bool usedOcr = false)
    {
        if (values.Count == 0)
            return new QuickSumResult(0, 0m, 0m, 0m, 0m, [], usedOcr);

        decimal sum = 0m;
        decimal min = values[0];
        decimal max = values[0];
        for (int i = 0; i < values.Count; i++)
        {
            decimal v = values[i];
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
        }
        decimal avg = sum / values.Count;
        return new QuickSumResult(values.Count, sum, avg, min, max, values, usedOcr);
    }

    public static async Task<QuickSumResult> ExtractRegionSumAsync(
        PdfEngine engine,
        int pageIndex,
        PdfRect pdfRect,
        bool useOcrForScanned = true,
        CancellationToken ct = default)
    {
        using PdfEngine? upright = await Task.Run(() => engine.Upright(pageIndex, pdfRect), ct).ConfigureAwait(false);
        TableSnipResult snip = await PdfConverterService.ExtractRegionTableAsync(
            upright ?? engine,
            upright is null ? pageIndex : 0,
            pdfRect,
            useOcrForScanned: useOcrForScanned,
            mergeWrappedRows: false,
            ct: ct).ConfigureAwait(false);

        var values = new List<decimal>();
        foreach (string[] row in snip.Rows)
        {
            foreach (string cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell)) continue;
                values.AddRange(ParseNumbersFromText(cell));
            }
        }

        bool usedOcr = snip.DetectionMode.Contains("OCR", StringComparison.OrdinalIgnoreCase);
        return Compute(values, usedOcr);
    }

    public static string FormatNumber(decimal value)
    {
        bool hasFraction = value != decimal.Truncate(value);
        return value.ToString(hasFraction ? "#,##0.00" : "#,##0", IndianCulture);
    }

    public static string FormatPlainNumber(decimal value)
    {
        bool hasFraction = value != decimal.Truncate(value);
        return value.ToString(hasFraction ? "0.00" : "0", CultureInfo.InvariantCulture);
    }

    public static string FormatClipboardSummary(QuickSumResult res)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Count:\t{res.Count}");
        sb.AppendLine($"Sum:\t{FormatPlainNumber(res.Sum)}");
        sb.AppendLine($"Average:\t{FormatPlainNumber(res.Average)}");
        sb.AppendLine($"Min:\t{FormatPlainNumber(res.Min)}");
        sb.Append($"Max:\t{FormatPlainNumber(res.Max)}");
        return sb.ToString();
    }
}
