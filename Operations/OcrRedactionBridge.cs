using System.Text;

namespace KoraKagaz;

/// <summary>
/// Single normalized OCR token linking source-language OCR text and its canonical redactor-ready
/// representation back to exact pixel coordinates on the source page.
/// </summary>
public sealed record BridgeToken(
    int SourceWordIndex,
    string OriginalText,
    string CanonicalText,
    double PixelX,
    double PixelY,
    double PixelWidth,
    double PixelHeight,
    bool WasTranslatedOrRepaired);

/// <summary>
/// Canonicalized OCR-to-Redactor bridge document providing both translated/repaired detection streams
/// and raw Unicode streams with exact character-to-pixel sub-box coordinate projection.
/// </summary>
public sealed class OcrBridgeDocument
{
    public OcrPageResult SourceOcr { get; }
    public PdfPageSize PageSize { get; }
    public PageCoordMap? CoordMap { get; }
    public List<BridgeToken> Tokens { get; }

    public string SpaceText { get; }
    public int[] SpaceTokenIndices { get; }
    public int[] SpaceCharOffsets { get; }

    public string BridgeText { get; }
    public int[] BridgeTokenIndices { get; }
    public int[] BridgeCharOffsets { get; }

    public string RawSpaceText { get; }
    public int[] RawSpaceTokenIndices { get; }
    public int[] RawSpaceCharOffsets { get; }

    public int TranslatedTokenCount { get; }

    internal OcrBridgeDocument(
        OcrPageResult sourceOcr,
        PdfPageSize pageSize,
        PageCoordMap? coordMap,
        List<BridgeToken> tokens,
        string spaceText, int[] spaceTokenIdx, int[] spaceCharOff,
        string bridgeText, int[] bridgeTokenIdx, int[] bridgeCharOff,
        string rawSpaceText, int[] rawTokenIdx, int[] rawCharOff,
        int translatedCount)
    {
        SourceOcr = sourceOcr;
        PageSize = pageSize;
        CoordMap = coordMap;
        Tokens = tokens;
        SpaceText = spaceText;
        SpaceTokenIndices = spaceTokenIdx;
        SpaceCharOffsets = spaceCharOff;
        BridgeText = bridgeText;
        BridgeTokenIndices = bridgeTokenIdx;
        BridgeCharOffsets = bridgeCharOff;
        RawSpaceText = rawSpaceText;
        RawSpaceTokenIndices = rawTokenIdx;
        RawSpaceCharOffsets = rawCharOff;
        TranslatedTokenCount = translatedCount;
    }

    /// <summary>
    /// Projects a character match span [charStart..charEndInclusive] from any bridge stream back to
    /// exact PDF page coordinates — slicing sub-word pixel spans proportionally when a match covers
    /// only part of a token so redaction boxes NEVER bleed into adjacent labels or words.
    /// </summary>
    public List<PdfRect> ProjectRangeToPdfRects(int[] tokenIndices, int[] charOffsets, int charStart, int charEndInclusive, bool useOriginalLength = false)
    {
        if (Tokens.Count == 0 || tokenIndices.Length == 0 || charStart < 0 || charEndInclusive < charStart)
            return [];

        int s = Math.Clamp(charStart, 0, tokenIndices.Length - 1);
        int e = Math.Clamp(charEndInclusive, s, tokenIndices.Length - 1);

        var spans = new Dictionary<int, (int MinOff, int MaxOff)>();
        var order = new List<int>();
        for (int i = s; i <= e; i++)
        {
            int ti = tokenIndices[i];
            if (ti < 0 || ti >= Tokens.Count) continue;
            int co = charOffsets[i];
            if (co < 0) continue;
            if (spans.TryGetValue(ti, out var cur))
                spans[ti] = (Math.Min(cur.MinOff, co), Math.Max(cur.MaxOff, co));
            else
            {
                spans[ti] = (co, co);
                order.Add(ti);
            }
        }

        if (order.Count == 0)
        {
            int t0 = Math.Clamp(tokenIndices[s], 0, Tokens.Count - 1);
            int t1 = Math.Clamp(tokenIndices[e], 0, Tokens.Count - 1);
            for (int ti = Math.Min(t0, t1); ti <= Math.Max(t0, t1); ti++)
            {
                BridgeToken tok = Tokens[ti];
                int len = Math.Max(1, (useOriginalLength ? tok.OriginalText : tok.CanonicalText).Length);
                spans[ti] = (0, len - 1);
                order.Add(ti);
            }
        }

        var rawRects = new List<PdfRect>(order.Count);
        foreach (int ti in order)
        {
            BridgeToken tok = Tokens[ti];
            var (minOff, maxOff) = spans[ti];
            string refTxt = useOriginalLength ? tok.OriginalText : tok.CanonicalText;
            int totalLen = Math.Max(1, refTxt.Length);

            double x0, x1;
            if (minOff <= 0 && maxOff >= totalLen - 1)
            {
                x0 = tok.PixelX;
                x1 = tok.PixelX + tok.PixelWidth;
            }
            else
            {
                double startFrac = Math.Clamp(minOff / (double)totalLen, 0.0, 0.96);
                double endFrac = Math.Clamp((maxOff + 1.0) / totalLen, startFrac + 0.04, 1.0);
                x0 = tok.PixelX + tok.PixelWidth * startFrac;
                x1 = tok.PixelX + tok.PixelWidth * endFrac;
                if (x1 - x0 < 3.0)
                {
                    double mid = (x0 + x1) * 0.5;
                    x0 = Math.Max(tok.PixelX, mid - 1.5);
                    x1 = Math.Min(tok.PixelX + tok.PixelWidth, mid + 1.5);
                }
            }

            rawRects.Add(PdfRedaction.MapImageBoxToPdfRect(
                x0, tok.PixelY, x1, tok.PixelY + tok.PixelHeight,
                PageSize, SourceOcr.ImageWidth, SourceOcr.ImageHeight, CoordMap));
        }

        return PdfRedaction.MergeAdjacentLineRects(rawRects);
    }
}

/// <summary>
/// Dedicated Normalization &amp; Multilingual Translation Bridge sitting between OCR and PdfRedaction.
/// Translates regional/Hindi/garbled PII labels into canonical English triggers, normalizes all Unicode
/// digit scripts to ASCII, repairs checksum-verifiable OCR homoglyphs (PAN/GSTIN/Verhoeff IDs),
/// and preserves exact 1:1 sub-word source coordinates for zero-bleed permanent burn-in.
/// </summary>
public static class OcrRedactionBridge
{
    private static readonly Dictionary<string, string> SingleWordLabelMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["पैन"] = "PAN",
        ["पेन"] = "PAN",
        ["आधार"] = "Aadhaar",
        ["यूआईडी"] = "Aadhaar",
        ["टैन"] = "TAN",
        ["जीएसटी"] = "GSTIN",
        ["जीएसटीआईएन"] = "GSTIN",
        ["मोबाइल"] = "Mobile",
        ["मोबाईल"] = "Mobile",
        ["दूरभाष"] = "Phone",
        ["फोन"] = "Phone",
        ["संपर्क"] = "Mobile",
        ["ईमेल"] = "Email",
        ["ई-मेल"] = "Email",
        ["आईएफएससी"] = "IFSC",
        ["खाता"] = "Account",
        ["नाम"] = "Name",
        ["श्री"] = "Shri",
        ["श्रीमती"] = "Smt.",
        ["सुश्री"] = "Ms.",
        ["पता"] = "Address",
        ["निवास"] = "Address",
        ["पासपोर्ट"] = "Passport",
        ["डीआईएन"] = "DIN",
        ["डिन"] = "DIN",
        ["जन्मतिथि"] = "DOB",
        ["करदाता"] = "Assessee",
        ["आवेदक"] = "Applicant",
        ["प्रार्थी"] = "Applicant",
        ["નામ"] = "Name",
        ["સરનામું"] = "Address",
        ["મોબાઇલ"] = "Mobile",
        ["নাম"] = "Name",
        ["ঠিকানা"] = "Address",
        ["মোবাইল"] = "Mobile",
        ["P.A.N"] = "PAN",
        ["P.A.N."] = "PAN",
        ["P4N"] = "PAN",
        ["T.A.N"] = "TAN",
        ["T.A.N."] = "TAN",
        ["M0bile"] = "Mobile",
        ["Mob."] = "Mobile",
        ["Em@il"] = "Email",
        ["A/c"] = "Account",
        ["A/C"] = "Account",
        ["G.S.T.I.N"] = "GSTIN",
        ["G.S.T.I.N."] = "GSTIN",
    };

    private static readonly (string[] Phrase, string Canonical)[] MultiWordLabelPhrases =
    [
        (["स्थायी", "खाता", "संख्या"], "PAN"),
        (["पैन", "संख्या"], "PAN"),
        (["पैन", "नंबर"], "PAN"),
        (["आधार", "संख्या"], "Aadhaar"),
        (["आधार", "नंबर"], "Aadhaar"),
        (["बैंक", "खाता", "संख्या"], "Bank Account No."),
        (["खाता", "संख्या"], "Bank Account No."),
        (["खाता", "नंबर"], "Bank Account No."),
        (["करदाता", "का", "नाम"], "Assessee Name"),
        (["आवेदक", "का", "नाम"], "Applicant Name"),
        (["प्रार्थी", "का", "नाम"], "Applicant Name"),
        (["पूरा", "नाम"], "Full Name"),
        (["जन्म", "तिथि"], "DOB"),
        (["मोबाइल", "संख्या"], "Mobile"),
        (["मोबाइल", "नंबर"], "Mobile"),
        (["दूरभाष", "संख्या"], "Phone"),
        (["जीएसटी", "संख्या"], "GSTIN"),
        (["टैन", "संख्या"], "TAN"),
    ];

    /// <summary>Normalizes all major Unicode / Indic / Arabic / Fullwidth digit scripts into ASCII '0'..'9'.</summary>
    public static char NormalizeUnicodeDigit(char c) => c switch
    {
        >= '\u0966' and <= '\u096F' => (char)('0' + (c - '\u0966')),
        >= '\u09E6' and <= '\u09EF' => (char)('0' + (c - '\u09E6')),
        >= '\u0A66' and <= '\u0A6F' => (char)('0' + (c - '\u0A66')),
        >= '\u0AE6' and <= '\u0AEF' => (char)('0' + (c - '\u0AE6')),
        >= '\u0B66' and <= '\u0B6F' => (char)('0' + (c - '\u0B66')),
        >= '\u0BE6' and <= '\u0BEF' => (char)('0' + (c - '\u0BE6')),
        >= '\u0C66' and <= '\u0C6F' => (char)('0' + (c - '\u0C66')),
        >= '\u0CE6' and <= '\u0CEF' => (char)('0' + (c - '\u0CE6')),
        >= '\u0D66' and <= '\u0D6F' => (char)('0' + (c - '\u0D66')),
        >= '\u0660' and <= '\u0669' => (char)('0' + (c - '\u0660')),
        >= '\u06F0' and <= '\u06F9' => (char)('0' + (c - '\u06F0')),
        >= '\uFF10' and <= '\uFF19' => (char)('0' + (c - '\uFF10')),
        _ => c
    };

    public static string NormalizeUnicodeDigits(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        char[]? buf = null;
        for (int i = 0; i < input.Length; i++)
        {
            char mapped = NormalizeUnicodeDigit(input[i]);
            if (mapped != input[i])
            {
                buf ??= input.ToCharArray();
                buf[i] = mapped;
            }
        }
        return buf is null ? input : new string(buf);
    }

    public static OcrBridgeDocument Build(OcrPageResult ocr, PdfPageSize pageSize, PageCoordMap? coordMap = null)
    {
        var tokens = new List<BridgeToken>(ocr.Words.Count + 4);
        int translatedCount = 0;

        var flatWords = new List<(int SrcIdx, OcrWordBox Box)>(ocr.Words.Count + 4);
        for (int wi = 0; wi < ocr.Words.Count; wi++)
        {
            var tmp = new List<OcrWordBox>(2);
            PdfOcrService.SplitGluedWordBoxInto(ocr.Words[wi], null, 0, 0, hasImg: false, tmp);
            foreach (OcrWordBox sub in tmp)
                flatWords.Add((wi, sub));
        }

        string[] stripped = new string[flatWords.Count];
        for (int i = 0; i < flatWords.Count; i++)
            stripped[i] = StripEdgePunct(NormalizeUnicodeDigits(flatWords[i].Box.Text));

        int idx = 0;
        string prevCanonical = string.Empty;
        while (idx < flatWords.Count)
        {
            bool matchedPhrase = false;
            foreach (var (phrase, canonical) in MultiWordLabelPhrases)
            {
                if (idx + phrase.Length > flatWords.Count) continue;
                bool allMatch = true;
                for (int k = 0; k < phrase.Length; k++)
                {
                    if (!string.Equals(stripped[idx + k], phrase[k], StringComparison.OrdinalIgnoreCase))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (!allMatch) continue;

                OcrWordBox first = flatWords[idx].Box;
                OcrWordBox last = flatWords[idx + phrase.Length - 1].Box;
                double minX = first.X, minY = first.Y, maxX = first.X + first.Width, maxY = first.Y + first.Height;
                var origSb = new StringBuilder();
                for (int k = 0; k < phrase.Length; k++)
                {
                    OcrWordBox b = flatWords[idx + k].Box;
                    if (k > 0) origSb.Append(' ');
                    origSb.Append(b.Text);
                    minX = Math.Min(minX, b.X);
                    minY = Math.Min(minY, b.Y);
                    maxX = Math.Max(maxX, b.X + b.Width);
                    maxY = Math.Max(maxY, b.Y + b.Height);
                }
                string trailing = ExtractTrailingPunct(last.Text);
                string canon = canonical + trailing;
                tokens.Add(new BridgeToken(flatWords[idx].SrcIdx, origSb.ToString(), canon, minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY), WasTranslatedOrRepaired: true));
                prevCanonical = canonical;
                translatedCount++;
                idx += phrase.Length;
                matchedPhrase = true;
                break;
            }
            if (matchedPhrase) continue;

            var (srcIdx, wb) = flatWords[idx];
            string digitNorm = NormalizeUnicodeDigits(wb.Text);
            string leadPunct = ExtractLeadingPunct(digitNorm);
            string trailPunct = ExtractTrailingPunct(digitNorm);
            string core = digitNorm.Length > leadPunct.Length + trailPunct.Length
                ? digitNorm.Substring(leadPunct.Length, digitNorm.Length - leadPunct.Length - trailPunct.Length)
                : digitNorm;

            string canonCore = core;
            bool changed = !string.Equals(digitNorm, wb.Text, StringComparison.Ordinal);

            if (SingleWordLabelMap.TryGetValue(core, out string? mappedLabel))
            {
                canonCore = mappedLabel;
                changed = true;
            }
            else if (TryRepairOcrIdToken(core, prevCanonical, out string repaired))
            {
                canonCore = repaired;
                changed = true;
            }

            string finalCanon = leadPunct + canonCore + trailPunct;
            if (changed) translatedCount++;
            tokens.Add(new BridgeToken(srcIdx, wb.Text, finalCanon, wb.X, wb.Y, wb.Width, wb.Height, changed));
            prevCanonical = canonCore;
            idx++;
        }

        var sbSpace = new StringBuilder();
        var spTok = new List<int>();
        var spOff = new List<int>();

        var sbBridge = new StringBuilder();
        var brTok = new List<int>();
        var brOff = new List<int>();

        var sbRaw = new StringBuilder();
        var rawTok = new List<int>();
        var rawOff = new List<int>();

        for (int ti = 0; ti < tokens.Count; ti++)
        {
            BridgeToken t = tokens[ti];
            if (ti > 0)
            {
                BridgeToken prev = tokens[ti - 1];
                bool newLine = t.PixelY > prev.PixelY + Math.Max(4.0, prev.PixelHeight * 0.55) || t.PixelX + 4.0 < prev.PixelX;
                bool closeLine = newLine && (t.PixelY - (prev.PixelY + prev.PixelHeight)) <= Math.Max(8.0, prev.PixelHeight * 1.5);
                bool bridgeLine = closeLine && PdfRedaction.EndsWithIdChar(prev.CanonicalText) && PdfRedaction.StartsWithIdChar(t.CanonicalText);

                sbSpace.Append(' '); spTok.Add(ti - 1); spOff.Add(-1);
                if (!bridgeLine) { sbBridge.Append(' '); brTok.Add(ti - 1); brOff.Add(-1); }
                sbRaw.Append(' '); rawTok.Add(ti - 1); rawOff.Add(-1);
            }

            for (int ci = 0; ci < t.CanonicalText.Length; ci++)
            {
                char ch = t.CanonicalText[ci];
                sbSpace.Append(ch); spTok.Add(ti); spOff.Add(ci);
                sbBridge.Append(ch); brTok.Add(ti); brOff.Add(ci);
            }
            string rawNorm = NormalizeUnicodeDigits(t.OriginalText);
            for (int ci = 0; ci < rawNorm.Length; ci++)
            {
                sbRaw.Append(rawNorm[ci]); rawTok.Add(ti); rawOff.Add(ci);
            }
        }

        return new OcrBridgeDocument(
            ocr, pageSize, coordMap, tokens,
            sbSpace.ToString(), spTok.ToArray(), spOff.ToArray(),
            sbBridge.ToString(), brTok.ToArray(), brOff.ToArray(),
            sbRaw.ToString(), rawTok.ToArray(), rawOff.ToArray(),
            translatedCount);
    }

    /// <summary>
    /// Repairs single/double OCR homoglyph slips inside structured ID shapes (PAN, Mod-36 GSTIN, Verhoeff 12-digit ID)
    /// and ONLY accepts a repair when it passes the strict entity/checksum validator (zero false-positive inflation).
    /// </summary>
    internal static bool TryRepairOcrIdToken(string token, string prevCanonicalLabel, out string repaired)
    {
        repaired = token;
        if (string.IsNullOrWhiteSpace(token) || token.Length < 10 || token.Length > 15)
            return false;

        if (token.Length == 10 && !PdfRedaction.IsValidPan(token))
        {
            char[] c = token.ToUpperInvariant().ToCharArray();
            int fixes = 0;
            bool ok = true;
            for (int i = 0; i < 10; i++)
            {
                bool expectDigit = i is >= 5 and <= 8;
                if (expectDigit)
                {
                    if (char.IsDigit(c[i])) continue;
                    char d = ToDigitHomoglyph(c[i]);
                    if (d != '\0') { c[i] = d; fixes++; }
                    else { ok = false; break; }
                }
                else
                {
                    if (c[i] is >= 'A' and <= 'Z') continue;
                    char l = ToLetterHomoglyph(c[i]);
                    if (l != '\0') { c[i] = l; fixes++; }
                    else { ok = false; break; }
                }
            }
            if (ok && fixes is >= 1 and <= 2)
            {
                string cand = new(c);
                bool hasPanContext = prevCanonicalLabel.Equals("PAN", StringComparison.OrdinalIgnoreCase);
                if (PdfRedaction.IsValidPan(cand) && (hasPanContext || (fixes == 1 && token.Count(char.IsDigit) >= 3)))
                {
                    repaired = cand;
                    return true;
                }
            }
        }

        if (token.Length == 15 && !PdfRedaction.IsValidGstin(token))
        {
            char[] c = token.ToUpperInvariant().ToCharArray();
            int fixes = 0;
            bool ok = true;
            for (int i = 0; i < 15; i++)
            {
                if (i is 0 or 1 or 7 or 8 or 9 or 10)
                {
                    if (char.IsDigit(c[i])) continue;
                    char d = ToDigitHomoglyph(c[i]);
                    if (d != '\0') { c[i] = d; fixes++; }
                    else { ok = false; break; }
                }
                else if (i is >= 2 and <= 6 or 11)
                {
                    if (c[i] is >= 'A' and <= 'Z') continue;
                    char l = ToLetterHomoglyph(c[i]);
                    if (l != '\0') { c[i] = l; fixes++; }
                    else { ok = false; break; }
                }
                else if (i == 13 && c[i] != 'Z')
                {
                    if (c[i] == '2') { c[i] = 'Z'; fixes++; }
                }
            }
            if (ok && fixes is >= 1 and <= 2)
            {
                string cand = new(c);
                if (PdfRedaction.IsValidGstin(cand))
                {
                    repaired = cand;
                    return true;
                }
            }
        }

        if (token.Length == 12 && !token.All(char.IsDigit))
        {
            char[] c = token.ToCharArray();
            int fixes = 0;
            bool ok = true;
            for (int i = 0; i < 12; i++)
            {
                if (char.IsDigit(c[i])) continue;
                char d = ToDigitHomoglyph(c[i]);
                if (d != '\0') { c[i] = d; fixes++; }
                else { ok = false; break; }
            }
            if (ok && fixes is >= 1 and <= 2)
            {
                string cand = new(c);
                if (PdfRedaction.IsValidAadhaar(cand))
                {
                    repaired = cand;
                    return true;
                }
            }
        }

        return false;
    }

    private static char ToDigitHomoglyph(char c) => c switch
    {
        'O' or 'o' or 'D' or 'Q' => '0',
        'I' or 'i' or 'l' or 'L' or '|' or '।' => '1',
        'Z' or 'z' => '2',
        'S' or 's' => '5',
        'G' => '6',
        'B' => '8',
        'g' or 'q' => '9',
        _ => '\0'
    };

    private static char ToLetterHomoglyph(char c) => c switch
    {
        '0' => 'O',
        '1' or '|' or '।' => 'I',
        '2' => 'Z',
        '5' => 'S',
        '6' => 'G',
        '8' => 'B',
        _ => '\0'
    };

    private static string StripEdgePunct(string s)
    {
        int a = 0, b = s.Length - 1;
        while (a <= b && IsTrimPunct(s[a])) a++;
        while (b >= a && IsTrimPunct(s[b])) b--;
        return a <= b ? s.Substring(a, b - a + 1) : string.Empty;
    }

    private static string ExtractLeadingPunct(string s)
    {
        int a = 0;
        while (a < s.Length && IsTrimPunct(s[a])) a++;
        return a > 0 ? s[..a] : string.Empty;
    }

    private static string ExtractTrailingPunct(string s)
    {
        int b = s.Length - 1;
        while (b >= 0 && IsTrimPunct(s[b])) b--;
        return b < s.Length - 1 ? s[(b + 1)..] : string.Empty;
    }

    private static bool IsTrimPunct(char c) => c is ':' or ';' or ',' or '(' or ')' or '[' or ']' or '{' or '}' or '"' or '\'' or '-';
}
