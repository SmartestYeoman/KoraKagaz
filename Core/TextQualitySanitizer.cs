using System.Text;
using System.Text.RegularExpressions;

namespace KoraKagaz;

public sealed record TextQualityReport(
    bool NeedsOcrFallback,
    string Reason,
    int NonWhitespaceCount,
    int ReplacementCharCount,
    int PrivateUseCount,
    int ControlCharCount);

public sealed record MappedTextStream(
    string CleanText,
    int[] OrigStart,
    int[] OrigEnd);

/// <summary>
/// Shared core text-quality diagnostics, broken-font / ToUnicode CMap detection, Unicode &amp; ligature sanitization,
/// obfuscation-resistant PII stream mapping, and cross-page boilerplate de-duplication.
/// Used uniformly across Auto-Redactor, Bulk Redactor, Offline OCR, Office/Markdown/HTML Converters,
/// Copy Table Snip, Reconciliation, Background OCR Indexer, Scanned Banner detection, AI Privacy Firewall, and Local MCP Server.
/// </summary>
public static partial class TextQualitySanitizer
{
    [GeneratedRegex(@"([a-z]{2,})-\r?\n([a-z]{2,})", RegexOptions.Compiled)]
    private static partial Regex LowercaseHyphenWrapRegex();

    [GeneratedRegex(@"^\s*(?:page|pg\.?|p\.?)\s*\d+(?:\s*(?:of|/)\s*\d+)?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PageFooterBoilerplateRegex();

    private static bool IsHarmlessBulletPua(char c)
        => c is '\uF0B7' or '\uF0A7' or '\uF076' or '\uF0D8' or '\uF0FC' or '\uF020' or '\uF0A8' or '\uF06E' or '\uF0B0';

    private static bool IsIndicChar(char c)
        => c is (>= '\u0900' and <= '\u0D7F');

    /// <summary>
    /// Expands common PDF typographic ligatures and full-width ASCII into clean ASCII characters.
    /// Returns null if the character needs no special expansion.
    /// </summary>
    public static string? ExpandLigatureOrFullWidth(uint cp)
    {
        return cp switch
        {
            0xFB00 => "ff",
            0xFB01 => "fi",
            0xFB02 => "fl",
            0xFB03 => "ffi",
            0xFB04 => "ffl",
            0xFB05 => "st",
            0xFB06 => "st",
            >= 0xFF01 and <= 0xFF5E => ((char)(cp - 0xFEE0)).ToString(),
            _ => null
        };
    }

    public static bool IsZeroWidthOrInvisibleJunk(uint cp)
        => cp is 0x0000 or 0x00AD or 0x200B or 0x200E or 0x200F or 0x202A or 0x202B or 0x202C or 0x202D or 0x202E or 0x2060 or 0xFEFF;

    /// <summary>
    /// Evaluates whether an extracted digital PDF text layer is healthy or corrupted
    /// (sparse/image-only, broken /ToUnicode CMap, Private Use Area glyph flood, illegal control chars,
    /// garbled English-OCR-over-Hindi layer, or symbol-encoded gibberish) and requires local OCR fallback.
    /// Safe against false positives on clean English, CamelCase, Hindi/Devanagari, Form 1042-S box codes, and tables.
    /// </summary>
    public static TextQualityReport EvaluateTextQuality(string? text, int sparseThreshold = 15)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new TextQualityReport(true, "Empty or image-only page", 0, 0, 0, 0);

        int nonWs = 0;
        int replCount = 0;
        int badPuaCount = 0;
        int ctrlCount = 0;
        int alnumCount = 0;
        int devCount = 0;
        int weirdSymCount = 0;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || IsZeroWidthOrInvisibleJunk(c))
                continue;
            nonWs++;

            if (c == '\uFFFD')
            {
                replCount++;
                continue;
            }
            if (c is >= '\uE000' and <= '\uF8FF')
            {
                if (!IsHarmlessBulletPua(c))
                    badPuaCount++;
                continue;
            }
            if (c < 0x20 && c is not ('\r' or '\n' or '\t'))
            {
                ctrlCount++;
                continue;
            }
            if (c is >= '\u0900' and <= '\u097F')
            {
                devCount++;
                alnumCount++;
                continue;
            }
            if (char.IsLetterOrDigit(c))
            {
                alnumCount++;
                continue;
            }
            bool normalPunct = c is '.' or ',' or ';' or ':' or '-' or '–' or '—' or '/' or '\\'
                or '(' or ')' or '[' or ']' or '{' or '}' or '\'' or '"' or '`' or '‘' or '’' or '“' or '”'
                or '₹' or '$' or '€' or '£' or '%' or '@' or '#' or '&' or '+' or '*' or '=' or '_' or '|'
                or '!' or '?' or '<' or '>' or '•' or '▪' or '·' or '°' or '§' or '©' or '®' or '™';
            if (!normalPunct)
                weirdSymCount++;
        }

        if (nonWs < sparseThreshold)
            return new TextQualityReport(true, "Sparse or image-only page", nonWs, replCount, badPuaCount, ctrlCount);

        int corruptTotal = replCount + badPuaCount + ctrlCount;
        if (corruptTotal >= 10 || (corruptTotal >= 3 && corruptTotal * 100 >= nonWs * 6))
            return new TextQualityReport(true, "Broken font encoding / ToUnicode CMap", nonWs, replCount, badPuaCount, ctrlCount);

        if (devCount == 0 && nonWs >= 25 && alnumCount * 100 < nonWs * 22 && weirdSymCount * 100 >= nonWs * 45)
            return new TextQualityReport(true, "Unreadable symbol-encoded font layer", nonWs, replCount, badPuaCount, ctrlCount);

        if (PdfOcrService.IsLikelyGarbledInvisibleOcr(text))
            return new TextQualityReport(true, "Garbled font or mis-encoded OCR layer", nonWs, replCount, badPuaCount, ctrlCount);

        return new TextQualityReport(false, "Healthy digital text", nonWs, replCount, badPuaCount, ctrlCount);
    }

    [GeneratedRegex(@"^[(\[""'“‘]*(?:\p{Lu}?\p{Ll}+(?:[-'’/]\p{L}+)*|\p{Lu}+(?:[-'’/&.]\p{Lu}+)*|(?:\p{L}\.)+|[₹$]?\d[\d,./:%-]*(?:st|nd|rd|th|Cr|Dr)?|[\u0900-\u097F]+)[)\]""'”’.,;:!?%*]*$", RegexOptions.None, 200)]
    private static partial Regex PlainWordRegex();

    /// <summary>
    /// The share of words that look like words or numbers. In 160 real pages it was 0.80 and more for proper text, and 0.24 to 0.72
    /// where a scanner had read Hindi with an English reader. Only meant for scans: forms with many signs can be low too.
    /// </summary>
    public static double PlainWordShare(string text, int fewest = 15)
    {
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        try { return words.Length < fewest ? 1 : words.Count(w => PlainWordRegex().IsMatch(w)) / (double)words.Length; }
        catch (RegexMatchTimeoutException) { return 1; }
    }

    /// <summary>
    /// Cleans a single extracted PDF text span (expands ligatures, normalizes spaces/bullets, strips invalid control/PUA junk)
    /// while preserving Devanagari ZWJ/ZWNJ conjuncts and valid currency/punctuation.
    /// </summary>
    public static string SanitizeSpanText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\uFFFD') continue;
            if (IsZeroWidthOrInvisibleJunk(c)) continue;
            if (c is '\u200C' or '\u200D')
            {
                bool prevIndic = i > 0 && IsIndicChar(raw[i - 1]);
                bool nextIndic = i + 1 < raw.Length && IsIndicChar(raw[i + 1]);
                if (prevIndic || nextIndic) sb.Append(c);
                continue;
            }
            if (c < 0x20 && c is not ('\r' or '\n' or '\t')) continue;
            if (c is >= '\uE000' and <= '\uF8FF')
            {
                if (IsHarmlessBulletPua(c)) sb.Append('•');
                continue;
            }
            if (c is '\u00A0' or (>= '\u2000' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000')
            {
                sb.Append(' ');
                continue;
            }
            string? expanded = ExpandLigatureOrFullWidth(c);
            if (expanded is not null)
                sb.Append(expanded);
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Cleans full page or document text for AI/MCP prompts, Markdown, reconciliation, and text exports:
    /// removes invalid control/PUA/replacement glyphs, expands ligatures, optionally heals lowercase line-wrap
    /// hyphenation, normalizes line breaks, and collapses noisy blank runs without losing any data.
    /// </summary>
    public static string SanitizeForConsumption(string? raw, bool healLineHyphens = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string cleaned = SanitizeSpanText(raw).Replace("\r\n", "\n").Replace('\r', '\n');

        if (healLineHyphens && cleaned.Contains("-\n", StringComparison.Ordinal))
            cleaned = LowercaseHyphenWrapRegex().Replace(cleaned, "$1$2");

        var sb = new StringBuilder(cleaned.Length);
        int blankRun = 0;
        foreach (string line in cleaned.Split('\n'))
        {
            string trimmedEnd = line.TrimEnd(' ', '\t');
            if (trimmedEnd.Length == 0)
            {
                blankRun++;
                if (blankRun <= 1 && sb.Length > 0)
                    sb.AppendLine();
                continue;
            }
            blankRun = 0;
            sb.AppendLine(trimmedEnd);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// Builds an obfuscation-resistant normalized stream for plain-text PII scanning (Word/Excel/CSV/TXT/AI Firewall)
    /// while preserving exact inclusive start/end character indices back into <paramref name="rawText"/>.
    /// Defeats zero-width spaces, soft hyphens, NBSPs, PDF ligatures, full-width ASCII, and Indic/Arabic digits.
    /// </summary>
    public static MappedTextStream BuildPiiMatchStream(string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
            return new MappedTextStream(string.Empty, [], []);

        var sb = new StringBuilder(rawText.Length);
        var starts = new List<int>(rawText.Length);
        var ends = new List<int>(rawText.Length);

        for (int i = 0; i < rawText.Length; i++)
        {
            char c = rawText[i];
            if (IsZeroWidthOrInvisibleJunk(c))
                continue;
            if (c is '\u200C' or '\u200D')
            {
                bool prevIndic = i > 0 && IsIndicChar(rawText[i - 1]);
                bool nextIndic = i + 1 < rawText.Length && IsIndicChar(rawText[i + 1]);
                if (!prevIndic && !nextIndic) continue;
            }

            if (c is '\u00A0' or (>= '\u2000' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000')
            {
                sb.Append(' ');
                starts.Add(i);
                ends.Add(i);
                continue;
            }

            string? expanded = ExpandLigatureOrFullWidth(c);
            if (expanded is not null)
            {
                foreach (char ec in expanded)
                {
                    sb.Append(OcrRedactionBridge.NormalizeUnicodeDigit(ec));
                    starts.Add(i);
                    ends.Add(i);
                }
                continue;
            }

            sb.Append(OcrRedactionBridge.NormalizeUnicodeDigit(c));
            starts.Add(i);
            ends.Add(i);
        }

        return new MappedTextStream(sb.ToString(), [.. starts], [.. ends]);
    }

    /// <summary>
    /// Strips repeated running headers/footers and "Page X of Y" lines on pages 2..N of a multi-page context.
    /// Page 1 stays intact, and a line that page 1 lacks (a cover, for example) stays where it first appears, so nothing is lost.
    /// </summary>
    public static (List<string> CleanedPages, int StrippedLineCount) StripRepeatedHeaderFooterLines(IReadOnlyList<string> pageContents)
    {
        var result = pageContents.ToList();
        if (result.Count < 3)
            return (result, 0);

        static string NormalizeEdgeLine(string s)
            => Regex.Replace(s.Trim(), @"\s+", " ").ToLowerInvariant();

        var firstCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lastCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var splitPages = new List<List<string>>(result.Count);

        foreach (string pg in result)
        {
            var lines = pg.Replace("\r\n", "\n").Split('\n').ToList();
            splitPages.Add(lines);
            string? first = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
            string? last = lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
            if (first is not null && first.Trim().Length <= 140 && !first.TrimStart().StartsWith('|'))
            {
                string k = NormalizeEdgeLine(first);
                firstCounts[k] = firstCounts.GetValueOrDefault(k, 0) + 1;
            }
            if (last is not null && last.Trim().Length <= 140 && !last.TrimStart().StartsWith('|'))
            {
                string k = NormalizeEdgeLine(last);
                lastCounts[k] = lastCounts.GetValueOrDefault(k, 0) + 1;
            }
        }

        int threshold = Math.Max(2, (int)Math.Ceiling(result.Count * 0.60));
        var repeatedHeaders = firstCounts.Where(kv => kv.Value >= threshold).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        var repeatedFooters = lastCounts.Where(kv => kv.Value >= threshold).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);

        int stripped = 0;
        var kept = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < splitPages.Count; i++)
        {
            List<string> lines = splitPages[i];
            if (i == 0) // Always keep Page 1 verbatim
            {
                kept.UnionWith(lines.Select(NormalizeEdgeLine));
                continue;
            }
            int firstIdx = lines.FindIndex(l => !string.IsNullOrWhiteSpace(l));
            if (firstIdx >= 0 && repeatedHeaders.Contains(NormalizeEdgeLine(lines[firstIdx])) && !kept.Add(NormalizeEdgeLine(lines[firstIdx])))
            {
                lines.RemoveAt(firstIdx);
                stripped++;
            }

            int lastIdx = lines.FindLastIndex(l => !string.IsNullOrWhiteSpace(l));
            if (lastIdx >= 0 && ((repeatedFooters.Contains(NormalizeEdgeLine(lines[lastIdx])) && !kept.Add(NormalizeEdgeLine(lines[lastIdx])))
                || PageFooterBoilerplateRegex().IsMatch(lines[lastIdx])))
            {
                lines.RemoveAt(lastIdx);
                stripped++;
            }

            result[i] = string.Join("\n", lines).Trim();
        }

        return (result, stripped);
    }

    public static int EstimateTokenCount(int charCount)
        => charCount <= 0 ? 0 : Math.Max(1, (charCount + 3) / 4);
}
