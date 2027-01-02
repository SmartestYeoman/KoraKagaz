using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum AnnexurePackMode { QualityBalanced, LosslessOnly }

public enum AnnexureOutputMode
{
    ConsolidatedPack,
    SeparateCleanedFiles,
    PortalCapZipBundles
}

public sealed class AnnexureSourceEntry
{
    public required string DisplayName { get; init; }
    public required string SourcePath { get; init; }
    public required byte[] PdfBytes { get; init; }
    public required int PageCount { get; init; }
    public List<AnnexurePageFingerprint> Pages { get; } = [];
    public int DuplicatePageCount => Pages.Count(p => p.WillRemove);
    public int FlaggedDuplicateCount => Pages.Count(p => p.IsDuplicate);
    public string MetaLine => $"{PageCount} page{(PageCount == 1 ? "" : "s")} • {(PdfBytes.Length >= 1024 * 1024 ? $"{PdfBytes.Length / (1024.0 * 1024.0):0.00} MB" : $"{PdfBytes.Length / 1024.0:0.0} KB")}";
    public string StatusBadge
    {
        get
        {
            int rem = DuplicatePageCount;
            int keptOver = Pages.Count(p => p.IsDuplicate && p.KeepOverride);
            if (rem > 0) return $"{rem} dup{(rem == 1 ? "" : "s")}";
            if (keptOver > 0) return $"{keptOver} kept";
            return "Clean";
        }
    }
    public string SummaryLine
    {
        get
        {
            int rem = DuplicatePageCount;
            int keptOver = Pages.Count(p => p.IsDuplicate && p.KeepOverride);
            if (rem > 0 && keptOver > 0)
                return $"{DisplayName}  ({PageCount} pg • {PdfBytes.Length / 1024.0:0.0} KB • {rem} dup to remove, {keptOver} kept)";
            if (rem > 0)
                return $"{DisplayName}  ({PageCount} pg • {PdfBytes.Length / 1024.0:0.0} KB • {rem} duplicate pg)";
            if (keptOver > 0)
                return $"{DisplayName}  ({PageCount} pg • {PdfBytes.Length / 1024.0:0.0} KB • {keptOver} dup kept)";
            return $"{DisplayName}  ({PageCount} pg • {PdfBytes.Length / 1024.0:0.0} KB)";
        }
    }
    public override string ToString() => SummaryLine;
}

public sealed class AnnexurePageFingerprint
{
    public required int PageIndex { get; init; }
    public required ulong DHash { get; init; }
    public required string TextHash { get; init; }
    public required int CharCount { get; init; }
    public byte[]? VisualGrid { get; init; }
    public double InkRatio { get; init; }
    internal byte[]? Look { get; init; }
    /// <summary>Not only alike, but the same to the eye.</summary>
    public bool LooksTheSame { get; set; }
    public HashSet<string>? WordTokens { get; init; }
    public HashSet<string>? NumericTokens { get; init; }
    public bool IsDuplicate { get; set; }
    public bool KeepOverride { get; set; }
    public bool WillRemove => IsDuplicate && !KeepOverride;
    public string? DuplicateOfLabel { get; set; }
    public string? DuplicateReason { get; set; }
    public double SimilarityScore { get; set; }
    public AnnexureSourceEntry? DuplicateOfEntry { get; set; }
    public int DuplicateOfPageIndex { get; set; } = -1;
}

public sealed record AnnexureCompileOptions(
    double MaxPartSizeMb = 5.0,
    AnnexurePackMode PackMode = AnnexurePackMode.QualityBalanced,
    int MinReadableDpi = 150,
    bool RemoveDuplicates = true,
    bool AddBookmarks = true,
    bool InsertDividerPages = false,
    bool AddBatesNumbers = false,
    string BatesPrefix = "ANNEX-",
    AnnexureOutputMode OutputMode = AnnexureOutputMode.ConsolidatedPack,
    bool AutoNumberSeparateFiles = true,
    bool GenerateMasterIndexPdf = true);

public sealed record AnnexurePlanComparison(
    int TotalInputPages,
    int DuplicatePages,
    int OutputPages,
    long EstimatedLosslessBytes,
    int LosslessPartCount,
    long EstimatedBalancedBytes,
    int BalancedPartCount,
    int BalancedTargetDpi,
    string SummaryText);

public sealed record AnnexureCompileResult(
    List<string> OutputFiles,
    int TotalInputPages,
    int DuplicatesRemoved,
    int FinalOutputPages,
    int AppliedDpi,
    long TotalOutputBytes,
    string StrategySummary);

public static class AnnexureCompilerService
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp" };

    // Volatile header/footer patterns stripped before digital duplicate hashing/tokenizing
    // (page counters, print timestamps, standalone page numbers) so "Page 1 of 5" vs "Page 2 of 5"
    // on otherwise identical pages does NOT cause false negatives.
    private static readonly Regex RxVolatilePageCounter = new(
        @"\b(?:page|pg\.?|p\.?)\s*\d{1,5}(?:\s*(?:of|/)\s*\d{1,5})?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RxVolatilePrintStamp = new(
        @"\b(?:printed|generated|downloaded|exported)\s*(?:on|at|date)?\s*[:\-]?\s*[\d/\-.: ]{6,28}(?:am|pm)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RxTokenSplit = new(
        @"[\p{L}\p{Nd}]+(?:[./\-][\p{L}\p{Nd}]+)*",
        RegexOptions.Compiled);

    private static readonly Regex RxHasDigit = new(@"\d", RegexOptions.Compiled);

    /// <summary>Computes a 64-bit perceptual difference hash (dhash) on a 9x8 grayscale downsample.</summary>
    public static ulong ComputeDHash(BitmapSource bmp)
    {
        var scaled = new TransformedBitmap(bmp, new ScaleTransform(9.0 / Math.Max(1, bmp.PixelWidth), 8.0 / Math.Max(1, bmp.PixelHeight)));
        var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        byte[,] gray = new byte[8, 9];
        for (int y = 0; y < 8; y++)
        {
            int sy = Math.Min(y, h - 1);
            for (int x = 0; x < 9; x++)
            {
                int sx = Math.Min(x, w - 1);
                int o = sy * stride + sx * 4;
                gray[y, x] = (byte)((px[o + 2] * 77 + px[o + 1] * 150 + px[o] * 29) >> 8);
            }
        }

        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                if (gray[y, x] > gray[y, x + 1])
                    hash |= 1UL << bit;
                bit++;
            }
        }
        return hash;
    }

    /// <summary>
    /// Computes a 16x16 grayscale structural grid (256 bytes) + dark-ink coverage ratio.
    /// Catches form-template false positives where two scanned invoices share identical borders/letterhead
    /// (similar 9x8 dhash) but differ in invoice number, date, line items, or total amounts.
    /// </summary>
    public static (byte[] Grid, double InkRatio) ComputeVisualGrid(BitmapSource bmp)
    {
        var scaled = new TransformedBitmap(bmp, new ScaleTransform(16.0 / Math.Max(1, bmp.PixelWidth), 16.0 / Math.Max(1, bmp.PixelHeight)));
        var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        byte[] grid = new byte[256];
        int darkCells = 0;
        for (int y = 0; y < 16; y++)
        {
            int sy = Math.Min(y, h - 1);
            for (int x = 0; x < 16; x++)
            {
                int sx = Math.Min(x, w - 1);
                int o = sy * stride + sx * 4;
                byte lum = (byte)((px[o + 2] * 77 + px[o + 1] * 150 + px[o] * 29) >> 8);
                grid[y * 16 + x] = lum;
                if (lum < 215) darkCells++;
            }
        }
        return (grid, darkCells / 256.0);
    }

    public static int HammingDistance(ulong a, ulong b)
        => System.Numerics.BitOperations.PopCount(a ^ b);

    private static (double MeanAbsDiff, double MaxQuadrantDiff) CompareVisualGrids(byte[] a, byte[] b)
    {
        if (a.Length != 256 || b.Length != 256) return (255.0, 255.0);
        double totalDiff = 0;
        double[] quadDiff = new double[16]; // 4x4 spatial blocks (each 4x4 cells)
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                int d = Math.Abs(a[y * 16 + x] - b[y * 16 + x]);
                totalDiff += d;
                int q = (y / 4) * 4 + (x / 4);
                quadDiff[q] += d;
            }
        }
        double maxQuad = 0;
        for (int q = 0; q < 16; q++)
        {
            double qAvg = quadDiff[q] / 16.0;
            if (qAvg > maxQuad) maxQuad = qAvg;
        }
        return (totalDiff / 256.0, maxQuad);
    }

    private static double Jaccard(HashSet<string>? a, HashSet<string>? b)
    {
        if (a is null || b is null || (a.Count == 0 && b.Count == 0)) return 1.0;
        if (a.Count == 0 || b.Count == 0) return 0.0;
        int inter = 0;
        if (a.Count <= b.Count)
        {
            foreach (string s in a) if (b.Contains(s)) inter++;
        }
        else
        {
            foreach (string s in b) if (a.Contains(s)) inter++;
        }
        int union = a.Count + b.Count - inter;
        return union > 0 ? (double)inter / union : 1.0;
    }

    /// <summary>
    /// High-precision duplicate matcher combining:
    /// 1. Volatile-stripped exact text hash (catches identical pages with different Page X of Y footers)
    /// 2. Word + strict numeric-token Jaccard similarity (protects distinct invoices/vouchers with different numbers)
    /// 3. Two-tier visual comparison (64-bit dhash + 16x16 structural grid MAD &amp; quadrant check) for scans.
    /// </summary>
    private static (bool IsMatch, double Score, string Reason) EvaluateDuplicateMatch(
        AnnexurePageFingerprint fp,
        AnnexurePageFingerprint prev)
    {
        bool fpHasText = fp.CharCount >= 20 && !string.IsNullOrEmpty(fp.TextHash);
        bool prevHasText = prev.CharCount >= 20 && !string.IsNullOrEmpty(prev.TextHash);

        // 1. Both pages have reliable digital/OCR text
        if (fpHasText && prevHasText)
        {
            if (fp.TextHash == prev.TextHash)
                return (true, 1.00, "The same text");

            // Check token similarity while strictly protecting numeric/code tokens (invoice #, amounts, dates)
            if (fp.WordTokens is { Count: >= 6 } && prev.WordTokens is { Count: >= 6 })
            {
                double wordSim = Jaccard(fp.WordTokens, prev.WordTokens);
                double numSim = Jaccard(fp.NumericTokens, prev.NumericTokens);
                bool hasNumbers = (fp.NumericTokens?.Count ?? 0) > 0 || (prev.NumericTokens?.Count ?? 0) > 0;

                // If numbers differ noticeably (e.g. different invoice number or amount), NEVER treat as duplicate!
                if (hasNumbers && numSim < 0.95)
                    return (false, Math.Min(wordSim, numSim), "");

                if (wordSim >= 0.94 && (!hasNumbers || numSim >= 0.96))
                {
                    double score = hasNumbers ? (wordSim * 0.6 + numSim * 0.4) : wordSim;
                    return (true, score, $"{score * 100:0.#}% of the text is the same");
                }
            }

            // Both have substantial text and did NOT match -> definitely different pages
            if (fp.CharCount >= 24 && prev.CharCount >= 24)
                return (false, 0.0, "");
        }

        // 2. Scanned / low-text / image-only pages: require strict structural visual agreement
        int dDist = HammingDistance(fp.DHash, prev.DHash);
        if (fp.VisualGrid is not null && prev.VisualGrid is not null)
        {
            var (mad, maxQuad) = CompareVisualGrids(fp.VisualGrid, prev.VisualGrid);
            double inkDelta = Math.Abs(fp.InkRatio - prev.InkRatio);

            // Exact or near-exact scan match: strict dhash, low whole-page MAD, and tight localized quadrant guard
            // (prevents template-based scanned invoices/receipts with different amounts from false-positiving)
            if (dDist <= 2 && mad <= 3.6 && maxQuad <= 10.5 && inkDelta <= 0.03)
            {
                double visualScore = Math.Clamp(1.0 - (mad / 64.0) - (dDist * 0.012), 0.85, 0.999);
                return (true, visualScore, $"The scans look {visualScore * 100:0.#}% the same");
            }
            return (false, 0.0, "");
        }

        // Fallback when synthetic fingerprints (e.g. unit tests) have no VisualGrid populated
        if (dDist <= 3 && (!fpHasText || !prevHasText))
            return (true, 1.0 - dDist * 0.03, "The pages look the same");

        return (false, 0.0, "");
    }

    /// <summary>
    /// Looks for the page this one repeats. Only a page that looks exactly the same is left out by itself. One that is merely alike
    /// (another page number, a signature, one other amount) is shown to the user and stays until they say otherwise: a page too many is a nuisance, a lost page is a fault.
    /// </summary>
    private static void FindTwin(AnnexurePageFingerprint fp, List<(string Label, AnnexureSourceEntry Entry, AnnexurePageFingerprint Fp)> seen)
    {
        fp.IsDuplicate = fp.LooksTheSame = fp.KeepOverride = false;
        fp.DuplicateOfLabel = fp.DuplicateReason = null;
        fp.DuplicateOfEntry = null;
        fp.DuplicateOfPageIndex = -1;
        fp.SimilarityScore = 0;
        void Take((string Label, AnnexureSourceEntry Entry, AnnexurePageFingerprint Fp) twin, bool same, double score, string reason)
        {
            fp.IsDuplicate = true;
            fp.LooksTheSame = same;
            fp.KeepOverride = !same;
            (fp.DuplicateOfLabel, fp.DuplicateOfEntry, fp.DuplicateOfPageIndex) = (twin.Label, twin.Entry, twin.Fp.PageIndex);
            (fp.SimilarityScore, fp.DuplicateReason) = (score, reason);
        }
        foreach (var twin in seen)
            if (SameLook(fp.Look, twin.Fp.Look)) { Take(twin, true, 1, "The pages look exactly the same"); return; }
        foreach (var twin in seen)
        {
            var (isMatch, score, reason) = EvaluateDuplicateMatch(fp, twin.Fp);
            if (isMatch) { Take(twin, false, Math.Min(score, 0.99), reason + ", but something on the page is different"); return; }
        }
    }

    /// <summary>The page at 100 dpi, as the mean of every 8 by 8 points: small enough to keep, fine enough that one other digit shows.</summary>
    private static byte[] LookOf(PdfEngine engine, int page)
    {
        (double wide, double high) = (engine.PageSizes[page].WidthPt, engine.PageSizes[page].HeightPt);
        int w = Math.Clamp((int)Math.Round(wide * 100 / 72), 8, 2400), h = Math.Clamp((int)Math.Round(high * 100 / 72), 8, 2400);
        var bmp = new FormatConvertedBitmap(engine.RenderPage(page, w, h, 0, dpi: 100, forPrint: false, lcdText: false), PixelFormats.Bgra32, null, 0);
        (w, h) = (bmp.PixelWidth, bmp.PixelHeight);
        var px = new byte[w * 4 * h];
        bmp.CopyPixels(px, w * 4, 0);
        int across = (w + 7) / 8, down = (h + 7) / 8;
        var sum = new int[across * down * 3];
        var count = new int[across * down];
        for (int y = 0, o = 0; y < h; y++)
            for (int x = 0; x < w; x++, o += 4)
            {
                int cell = y / 8 * across + x / 8;
                count[cell]++;
                for (int c = 0; c < 3; c++) sum[cell * 3 + c] += px[o + c];
            }
        var look = new byte[4 + sum.Length];
        BitConverter.TryWriteBytes(look, (short)w);
        BitConverter.TryWriteBytes(look.AsSpan(2), (short)h);
        for (int i = 0; i < sum.Length; i++) look[4 + i] = (byte)(sum[i] / count[i / 3]);
        return look;
    }

    private static bool SameLook(byte[]? a, byte[]? b)
    {
        if (a is null || b is null || a.Length != b.Length || !a.AsSpan(0, 4).SequenceEqual(b.AsSpan(0, 4))) return false;
        for (int i = 4; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 1) return false;
        return true;
    }

    /// <summary>Loads PDFs, Images, Folders, or ZIPs as ordered annexures and fingerprints every page for duplicate detection.</summary>
    public static async Task<List<AnnexureSourceEntry>> LoadAndScanSourcesAsync(
        IReadOnlyList<string> inputPaths,
        bool detectDuplicates = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        var rawFiles = new List<(string Name, string Path, byte[] Bytes)>();
        // A paper that is missing in a filing must be known. What Windows and Office lay beside the files is none
        static void Skipped(string name)
        {
            string file = Path.GetFileName(name);
            if (file.StartsWith("~$", StringComparison.Ordinal) || file.StartsWith('.') || file.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || file.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return;
            LeftOut.Say($"{name}: neither a PDF nor a picture");
        }
        foreach (string p in inputPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(p))
            {
                long folderBytes = 0;
                int folderFiles = 0;
                var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
                foreach (string f in Directory.EnumerateFiles(p, "*", enumOpts).OrderBy(x => x, NameOrder.AsInExplorer))
                {
                    ct.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(f);
                    if (!ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && !ImageExts.Contains(ext)) { Skipped(Path.GetRelativePath(p, f)); continue; }
                    if (++folderFiles > 5000)
                        throw new InvalidOperationException("Folder exceeds 5,000 file safety limit.");
                    folderBytes += new FileInfo(f).Length;
                    if (folderBytes > 250L * 1024 * 1024)
                        throw new InvalidOperationException("Folder exceeds 250 MB safety limit.");
                    rawFiles.Add((Path.GetFileName(f), f, await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false)));
                }
            }
            else if (File.Exists(p))
            {
                string ext = Path.GetExtension(p);
                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    long zipBytes = 0;
                    int zipEntries = 0;
                    using var za = ZipFile.OpenRead(p);
                    foreach (ZipArchiveEntry e in za.Entries.OrderBy(x => x.FullName, NameOrder.AsInExplorer))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(e.Name)) continue;
                        if (e.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || e.Name.StartsWith("._", StringComparison.Ordinal)) continue;
                        if (++zipEntries > 5000)
                            throw new InvalidOperationException("ZIP archive exceeds 5,000 entry safety limit.");
                        string eExt = Path.GetExtension(e.Name);
                        if (!eExt.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && !ImageExts.Contains(eExt)) { Skipped(e.FullName); continue; }
                        using var es = e.Open();
                        byte[] entryData = MultiFormatRedactor.ReadEntryCapped(es, ref zipBytes, 250L * 1024 * 1024);
                        rawFiles.Add((e.Name, MultiFormatRedactor.SanitizeZipRelPath(e.FullName), entryData));
                    }
                }
                else if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || ImageExts.Contains(ext))
                {
                    rawFiles.Add((Path.GetFileName(p), p, await File.ReadAllBytesAsync(p, ct).ConfigureAwait(false)));
                }
                else Skipped(Path.GetFileName(p));
            }
        }

        var entries = new List<AnnexureSourceEntry>();
        var seenPages = new List<(string Label, AnnexureSourceEntry Entry, AnnexurePageFingerprint Fp)>();

        for (int i = 0; i < rawFiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (name, srcPath, bytes) = rawFiles[i];
            progress?.Report($"Analyzing {i + 1}/{rawFiles.Count}: {name}...");

            PdfEngine opened;
            byte[] pdfBytes;
            try
            {
                pdfBytes = Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                ? bytes
                : await Task.Run(() => ImagePdfService.CreatePdfFromImageBytes([bytes], ImagePdfPageMode.A4Fit, 24.0, ct), ct).ConfigureAwait(false);
                opened = PdfEngine.OpenBytes(pdfBytes, srcPath, name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // One bad file does not keep the others out
                LeftOut.Say($"{name}: {ex.Plain()}");
                continue;
            }
            string title = Path.GetFileNameWithoutExtension(name);
            using PdfEngine eng = opened;
            var entry = new AnnexureSourceEntry
            {
                DisplayName = title,
                SourcePath = srcPath,
                PdfBytes = pdfBytes,
                PageCount = eng.PageCount
            };

            for (int p = 0; p < eng.PageCount; p++)
            {
                ct.ThrowIfCancellationRequested();
                ulong dhash = 0;
                byte[]? visualGrid = null, look = null;
                double inkRatio = 0;
                string textHash = "";
                int charCount = 0;
                HashSet<string>? wordTokens = null;
                HashSet<string>? numTokens = null;

                if (detectDuplicates)
                {
                    await Task.Run(() =>
                    {
                        BitmapSource thumb = eng.RenderPage(p, 128, 160, 0, dpi: 72, forPrint: false, lcdText: false);
                        dhash = ComputeDHash(thumb);
                        look = LookOf(eng, p);
                        (visualGrid, inkRatio) = ComputeVisualGrid(thumb);

                        string rawTxt = eng.GetPageText(p);
                        var quality = TextQualitySanitizer.EvaluateTextQuality(rawTxt);
                        if (!quality.NeedsOcrFallback)
                        {
                            string stripped = StripVolatileHeaderFooterText(rawTxt);
                            string norm = NormalizeTextForHash(stripped);
                            charCount = norm.Length;
                            if (charCount >= 16)
                            {
                                textHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)));
                                (wordTokens, numTokens) = ExtractSemanticTokens(stripped);
                            }
                        }
                    }, ct).ConfigureAwait(false);
                }

                var fp = new AnnexurePageFingerprint
                {
                    PageIndex = p,
                    DHash = dhash,
                    VisualGrid = visualGrid,
                    InkRatio = inkRatio,
                    Look = look,
                    TextHash = textHash,
                    CharCount = charCount,
                    WordTokens = wordTokens,
                    NumericTokens = numTokens
                };

                if (detectDuplicates)
                {
                    FindTwin(fp, seenPages);
                    if (!fp.LooksTheSame)
                        seenPages.Add(($"{title} (p.{p + 1})", entry, fp));
                }

                entry.Pages.Add(fp);
            }

            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>Re-evaluates duplicate page flags across the current ordered entry list while preserving valid user KeepOverrides.</summary>
    public static void RecomputeDuplicates(IReadOnlyList<AnnexureSourceEntry> entries)
    {
        var seenPages = new List<(string Label, AnnexureSourceEntry Entry, AnnexurePageFingerprint Fp)>();
        foreach (AnnexureSourceEntry entry in entries)
        {
            foreach (AnnexurePageFingerprint fp in entry.Pages)
            {
                bool chosen = fp.KeepOverride;
                (AnnexureSourceEntry? Entry, int Page) was = (fp.DuplicateOfEntry, fp.DuplicateOfPageIndex);
                bool wasDuplicate = fp.IsDuplicate;
                FindTwin(fp, seenPages);
                // What the user chose stays, as long as it is about the same two pages.
                if (fp.IsDuplicate && wasDuplicate && was == (fp.DuplicateOfEntry, fp.DuplicateOfPageIndex)) fp.KeepOverride = chosen;
                if (!fp.LooksTheSame) seenPages.Add(($"{entry.DisplayName} (p.{fp.PageIndex + 1})", entry, fp));
            }
        }
    }

    public static AnnexurePlanComparison EstimateComparison(IReadOnlyList<AnnexureSourceEntry> entries, AnnexureCompileOptions opts)
    {
        int totalPages = entries.Sum(e => e.PageCount);
        int dupPages = opts.RemoveDuplicates ? entries.Sum(e => e.DuplicatePageCount) : 0;
        int dividers = (opts.OutputMode == AnnexureOutputMode.ConsolidatedPack && opts.InsertDividerPages) ? entries.Count : 0;
        int outPages = Math.Max(0, totalPages - dupPages + dividers);

        long maxBytes = Math.Max(256L * 1024, (long)(opts.MaxPartSizeMb * 1024.0 * 1024.0));
        long rawBytes = entries.Sum(e => (long)e.PdfBytes.Length);
        double keepFrac = totalPages > 0 ? Math.Max(0.1, (double)(totalPages - dupPages) / totalPages) : 1.0;

        long estLossless = (long)(rawBytes * keepFrac * 0.90) + dividers * 4096L;
        int losslessParts = Math.Max(1, (int)Math.Ceiling(estLossless / (maxBytes * 0.92)));

        int minDpi = Math.Clamp(opts.MinReadableDpi, 125, 220);
        long estScanFloor = Math.Max(1, outPages) * (minDpi <= 135 ? 78_000L : minDpi <= 155 ? 105_000L : 145_000L);
        long estBalanced = estLossless <= maxBytes ? estLossless : Math.Min(estLossless, estScanFloor);
        int balancedParts = Math.Max(1, (int)Math.Ceiling(estBalanced / (maxBytes * 0.92)));
        int targetDpi = estLossless <= maxBytes ? 0 : minDpi;

        string dupDesc = dupPages > 0 ? $" • {Words.N(dupPages, "duplicate page")} to remove" : "";
        string modeDesc = opts.OutputMode switch
        {
            AnnexureOutputMode.SeparateCleanedFiles =>
                $"Output: {Words.N(entries.Count, "separate cleaned PDF")}" + (opts.GenerateMasterIndexPdf ? " + Master Index PDF" : "") + $" (each <= {opts.MaxPartSizeMb:0.#} MB)",
            AnnexureOutputMode.PortalCapZipBundles =>
                $"Output: ~{Words.N(balancedParts, "portal-cap ZIP bundle")} (each <= {opts.MaxPartSizeMb:0.#} MB) containing separate cleaned annexures",
            _ => targetDpi == 0
                ? $"Consolidated: 1 file (~{FmtMb(estLossless)}) • 100% lossless vector"
                : $"Consolidated: ~{Words.N(balancedParts, "file")} (~{FmtMb(estBalanced)} total @ {targetDpi} DPI legibility floor)"
        };

        string lossDesc = $"Lossless estimate: ~{FmtMb(estLossless)} across {Words.N(losslessParts, "cap-sized chunk")}";

        return new AnnexurePlanComparison(
            totalPages, dupPages, outPages, estLossless, losslessParts, estBalanced, balancedParts, targetDpi,
            $"{Words.N(outPages, "output page")}{dupDesc}\n{modeDesc}\n{lossDesc}");
    }

    public static async Task<AnnexureCompileResult> CompileAnnexuresAsync(
        IReadOnlyList<AnnexureSourceEntry> entries,
        AnnexureCompileOptions opts,
        string outputFolder,
        string outputBaseName = "Compiled_Annexures",
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        if (entries.Count == 0) throw new InvalidOperationException("Add at least one PDF or image file.");
        Directory.CreateDirectory(outputFolder);

        return opts.OutputMode switch
        {
            AnnexureOutputMode.SeparateCleanedFiles => await CompileSeparateFilesAsync(entries, opts, outputFolder, outputBaseName, progress, ct).ConfigureAwait(false),
            AnnexureOutputMode.PortalCapZipBundles => await CompilePortalZipBundlesAsync(entries, opts, outputFolder, outputBaseName, progress, ct).ConfigureAwait(false),
            _ => await CompileConsolidatedPackAsync(entries, opts, outputFolder, outputBaseName, progress, ct).ConfigureAwait(false)
        };
    }

    private static async Task<(byte[] Pdf, int AppliedDpi, string Strategy)> OptimizeToCapAsync(
        byte[] inputPdf,
        long maxBytes,
        AnnexurePackMode packMode,
        int minReadableDpi,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (packMode == AnnexurePackMode.LosslessOnly)
        {
            progress?.Report("Optimizing PDF structure losslessly (QPDF)...");
            byte[] losslessPdf = await Task.Run(() =>
            {
                CompressResult res = PdfOperations.CompressLossless(inputPdf, null);
                return res.Bytes.Length < inputPdf.Length ? res.Bytes : inputPdf;
            }, ct).ConfigureAwait(false);
            return (losslessPdf, 0, "Tier 1: 100% Lossless Vector (QPDF)");
        }

        // Adaptive single-PDF solver: finds highest visual quality fitting into 1 PDF under maxBytes
        TargetCompressResult solved = await Task.Run(
            () => PdfOperations.CompressToTargetSize(
                inputPdf,
                password: null,
                targetMaxBytes: maxBytes,
                minReadableDpi: minReadableDpi,
                allowRasterFallback: true,
                progress: progress,
                ct: ct),
            ct).ConfigureAwait(false);

        string tierLabel = solved.AppliedDpi == 0
            ? "Tier 1: 100% Lossless Vector (QPDF)"
            : $"Tier 2: {solved.Strategy}";
        return (solved.Bytes, solved.AppliedDpi, tierLabel);
    }

    private static async Task<AnnexureCompileResult> CompileSeparateFilesAsync(
        IReadOnlyList<AnnexureSourceEntry> entries,
        AnnexureCompileOptions opts,
        string outputFolder,
        string outputBaseName,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long maxBytes = Math.Max(256L * 1024, (long)(opts.MaxPartSizeMb * 1024.0 * 1024.0));
        int minReadableDpi = Math.Clamp(opts.MinReadableDpi, 96, 220);

        var outFiles = new List<string>();
        var indexRows = new List<(string Serial, string FileName, int Pages, long Bytes, int DupsRemoved)>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int totalInPages = 0;
        int totalDupsRemoved = 0;
        int totalOutPages = 0;
        int worstDpi = 0;
        long totalOutBytes = 0;
        int runningBates = 1;
        int seqNo = 0;

        foreach (AnnexureSourceEntry src in entries)
        {
            ct.ThrowIfCancellationRequested();
            totalInPages += src.PageCount;

            var keptPages = new List<int>();
            int entryDups = 0;
            for (int p = 0; p < src.PageCount; p++)
            {
                bool removeDup = opts.RemoveDuplicates && p < src.Pages.Count && src.Pages[p].WillRemove;
                if (removeDup) entryDups++;
                else keptPages.Add(p);
            }
            totalDupsRemoved += entryDups;
            if (keptPages.Count == 0) continue;

            seqNo++;
            progress?.Report($"Cleaning separate annexure {seqNo}/{entries.Count}: {src.DisplayName}...");

            byte[] cleaned = keptPages.Count == src.PageCount
                ? src.PdfBytes
                : await Task.Run(() => PdfOperations.ExtractPages(src.PdfBytes, null, keptPages), ct).ConfigureAwait(false);

            if (opts.AddBatesNumbers)
            {
                int batesStart = runningBates;
                var hfOpts = new HeaderFooterOptions(
                    HeaderLeft: "", HeaderCenter: "", HeaderRight: "",
                    FooterLeft: "", FooterCenter: "Page {page} of {total}", FooterRight: "{bates}",
                    PageIndices: Enumerable.Range(0, keptPages.Count).ToList(),
                    StartPageNumber: 1,
                    BatesPrefix: string.IsNullOrWhiteSpace(opts.BatesPrefix) ? "ANNEX-" : opts.BatesPrefix.Trim(),
                    BatesStart: batesStart, BatesDigits: 4, BatesSuffix: "",
                    FontSizePt: 9.0f, MarginPt: 22.0, TextColor: Color.FromRgb(51, 65, 85),
                    SourceFileName: src.DisplayName);
                cleaned = await Task.Run(() => PdfOperations.AddHeadersFootersOrBates(cleaned, null, hfOpts), ct).ConfigureAwait(false);
                runningBates += keptPages.Count;
            }

            var (optPdf, dpi, _) = await OptimizeToCapAsync(cleaned, maxBytes, opts.PackMode, minReadableDpi, progress, ct).ConfigureAwait(false);
            if (dpi > 0 && (worstDpi == 0 || dpi < worstDpi)) worstDpi = dpi;

            string safeBase = SanitizeFileName(src.DisplayName);
            string numberedBase = opts.AutoNumberSeparateFiles ? $"{seqNo:D2}_{safeBase}" : safeBase;
            string uniqueBase = numberedBase;
            int dedupSuffix = 2;
            while (!usedNames.Add(uniqueBase))
                uniqueBase = $"{numberedBase}_{dedupSuffix++}";

            if (optPdf.LongLength <= maxBytes)
            {
                string outPath = SafeFile.FreePath(outputFolder, $"{uniqueBase}.pdf");
                PdfOperations.SaveAtomic(outPath, optPdf);
                outFiles.Add(outPath);
                totalOutBytes += optPdf.LongLength;
                totalOutPages += keptPages.Count;
                indexRows.Add(($"{seqNo:D2}", Path.GetFileName(outPath), keptPages.Count, optPdf.LongLength, entryDups));
            }
            else
            {
                List<SplitPart> parts = await Task.Run(() => SplitBalancedPreferringBoundaries(optPdf, maxBytes, [], ct), ct).ConfigureAwait(false);
                string[] partPaths = SafeFile.FreePaths(outputFolder, [.. parts.Select((_, i) => $"{uniqueBase}_Part{i + 1:D2}_of_{parts.Count:D2}.pdf")]);
                for (int i = 0; i < parts.Count; i++)
                {
                    string outPath = partPaths[i], partName = Path.GetFileName(outPath);
                    PdfOperations.SaveAtomic(outPath, parts[i].Bytes);
                    outFiles.Add(outPath);
                    totalOutBytes += parts[i].Bytes.LongLength;
                    totalOutPages += parts[i].PageCount;
                    indexRows.Add(($"{seqNo:D2}.{i + 1}", partName, parts[i].PageCount, parts[i].Bytes.LongLength, i == 0 ? entryDups : 0));
                }
            }
        }

        if (outFiles.Count == 0)
            throw new InvalidOperationException("All pages were flagged as duplicates — nothing to export.");

        if (opts.GenerateMasterIndexPdf && indexRows.Count > 0)
        {
            progress?.Report("Generating Master Annexure Index PDF...");
            byte[] indexPdf = await Task.Run(() => BuildMasterIndexPdf(outputBaseName, indexRows, totalDupsRemoved), ct).ConfigureAwait(false);
            string idxPath = SafeFile.FreePath(outputFolder, $"00_{SanitizeFileName(outputBaseName)}_Index.pdf");
            PdfOperations.SaveAtomic(idxPath, indexPdf);
            outFiles.Insert(0, idxPath);
            totalOutBytes += indexPdf.LongLength;
        }

        string strategy = $"Separate Cleaned Annexures ({Words.N(outFiles.Count, "file")}, cap <= {opts.MaxPartSizeMb:0.#} MB)"
            + (worstDpi > 0 ? $" @ {worstDpi} DPI floor" : " • 100% Lossless");
        AppLogger.Action("Annexure", $"Exported separate annexures: {outFiles.Count} file(s), {totalOutPages} pg ({totalDupsRemoved} dups removed) in {sw.ElapsedMilliseconds}ms");
        return new AnnexureCompileResult(outFiles, totalInPages, totalDupsRemoved, totalOutPages, worstDpi, totalOutBytes, strategy);
    }

    private static async Task<AnnexureCompileResult> CompilePortalZipBundlesAsync(
        IReadOnlyList<AnnexureSourceEntry> entries,
        AnnexureCompileOptions opts,
        string outputFolder,
        string outputBaseName,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long maxZipBytes = Math.Max(256L * 1024, (long)(opts.MaxPartSizeMb * 1024.0 * 1024.0));
        // Reserve ~6% headroom for ZIP headers/central directory
        long perFileCap = Math.Max(256L * 1024, (long)(maxZipBytes * 0.94));
        string stageDir = Path.Combine(Path.GetTempPath(), "KoraKagaz_AnnexZip_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stageDir);

        try
        {
            var sepOpts = opts with
            {
                OutputMode = AnnexureOutputMode.SeparateCleanedFiles,
                MaxPartSizeMb = perFileCap / (1024.0 * 1024.0)
            };
            AnnexureCompileResult sepRes = await CompileSeparateFilesAsync(entries, sepOpts, stageDir, outputBaseName, progress, ct).ConfigureAwait(false);

            progress?.Report($"Packing {Words.N(sepRes.OutputFiles.Count, "cleaned file")} into ZIP files of at most {opts.MaxPartSizeMb:0.#} MB...");
            var zipFiles = new List<string>();
            long totalZipBytes = 0;

            // Bin-pack files into ZIP bundles preserving order so each ZIP stays <= maxZipBytes
            var bundles = new List<List<string>>();
            var currentBundle = new List<string>();
            long currentEstBytes = 0;
            foreach (string file in sepRes.OutputFiles)
            {
                long len = new FileInfo(file).Length + 512;
                if (currentBundle.Count > 0 && currentEstBytes + len > maxZipBytes)
                {
                    bundles.Add(currentBundle);
                    currentBundle = [];
                    currentEstBytes = 0;
                }
                currentBundle.Add(file);
                currentEstBytes += len;
            }
            if (currentBundle.Count > 0) bundles.Add(currentBundle);

            string[] zipPaths = SafeFile.FreePaths(outputFolder, [.. bundles.Select((_, i) => bundles.Count == 1
                ? $"{SanitizeFileName(outputBaseName)}.zip"
                : $"{SanitizeFileName(outputBaseName)}_Bundle{i + 1:D2}_of_{bundles.Count:D2}.zip")]);
            for (int i = 0; i < bundles.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string zipPath = zipPaths[i];
                SafeFile.WriteViaTemp(zipPath, tmpZip =>
                {
                    using var za = ZipFile.Open(tmpZip, ZipArchiveMode.Create);
                    foreach (string f in bundles[i])
                        za.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
                });

                zipFiles.Add(zipPath);
                totalZipBytes += new FileInfo(zipPath).Length;
            }

            string strategy = $"Portal-Cap ZIP Bundles ({Words.N(zipFiles.Count, "ZIP")} containing {Words.N(sepRes.OutputFiles.Count, "cleaned file")}, <= {opts.MaxPartSizeMb:0.#} MB)";
            AppLogger.Action("Annexure", $"Packed {zipFiles.Count} portal ZIP bundle(s), {sepRes.FinalOutputPages} pg ({sepRes.DuplicatesRemoved} dups removed) in {sw.ElapsedMilliseconds}ms");
            return new AnnexureCompileResult(zipFiles, sepRes.TotalInputPages, sepRes.DuplicatesRemoved, sepRes.FinalOutputPages, sepRes.AppliedDpi, totalZipBytes, strategy);
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch (Exception ex) { AppLogger.Warn("Annexure", "Cleanup stage dir failed", ex.Message); }
        }
    }

    private static byte[] BuildMasterIndexPdf(
        string title,
        List<(string Serial, string FileName, int Pages, long Bytes, int DupsRemoved)> rows,
        int totalDupsRemoved)
    {
        using var doc = new PdfDocument();
        doc.Info.Title = $"{title} — Master Index";
        doc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

        const double pageW = 595.28;
        const double pageH = 841.89;
        const double margin = 44.0;
        const double rowH = 22.0;

        var titleFont = new XFont("Segoe UI", 16, XFontStyleEx.Bold);
        var subFont = new XFont("Segoe UI", 9.5, XFontStyleEx.Regular);
        var hdrFont = new XFont("Segoe UI", 9.5, XFontStyleEx.Bold);
        var cellFont = new XFont("Segoe UI", 9.0, XFontStyleEx.Regular);
        var accentBrush = new XSolidBrush(XColor.FromArgb(220, 38, 56));
        var headerBg = new XSolidBrush(XColor.FromArgb(241, 245, 249));
        var stripeBg = new XSolidBrush(XColor.FromArgb(250, 250, 252));
        var borderPen = new XPen(XColor.FromArgb(215, 220, 228), 0.6);

        PdfPage page = doc.AddPage();
        page.Width = XUnit.FromPoint(pageW);
        page.Height = XUnit.FromPoint(pageH);
        XGraphics gfx = XGraphics.FromPdfPage(page);

        void DrawPageHeader(bool firstPage)
        {
            gfx.DrawRectangle(accentBrush, margin, 36, 4, firstPage ? 38 : 22);
            gfx.DrawText(firstPage ? $"{title} — Master Annexure Index" : $"{title} — Master Index (cont.)",
                firstPage ? titleFont : hdrFont, XBrushes.Black, new XPoint(margin + 12, firstPage ? 52 : 50));
            if (firstPage)
            {
                int totalPg = rows.Sum(r => r.Pages);
                long totalSz = rows.Sum(r => r.Bytes);
                gfx.DrawText(
                    $"Generated {DateTime.Now:dd-MMM-yyyy HH:mm}  •  {Words.N(rows.Count, "file")}  •  {Words.N(totalPg, "page")}  •  {FmtMb(totalSz)}"
                    + (totalDupsRemoved > 0 ? $"  •  {Words.N(totalDupsRemoved, "duplicate page")} removed" : ""),
                    subFont, XBrushes.DimGray, new XPoint(margin + 12, 69));
            }

            double tblTop = firstPage ? 94 : 74;
            gfx.DrawRectangle(headerBg, margin, tblTop, pageW - margin * 2, rowH);
            gfx.DrawLine(borderPen, margin, tblTop + rowH, pageW - margin, tblTop + rowH);
            gfx.DrawText("#", hdrFont, XBrushes.Black, new XPoint(margin + 6, tblTop + 15));
            gfx.DrawText("Annexure File Name", hdrFont, XBrushes.Black, new XPoint(margin + 42, tblTop + 15));
            gfx.DrawText("Pages", hdrFont, XBrushes.Black, new XPoint(pageW - margin - 135, tblTop + 15));
            gfx.DrawText("Size", hdrFont, XBrushes.Black, new XPoint(pageW - margin - 82, tblTop + 15));
            gfx.DrawText("Dups", hdrFont, XBrushes.Black, new XPoint(pageW - margin - 32, tblTop + 15));
        }

        try
        {
            DrawPageHeader(firstPage: true);
            double y = 94 + rowH;

            for (int i = 0; i < rows.Count; i++)
            {
                if (y + rowH > pageH - 48)
                {
                    gfx.Dispose();
                    page = doc.AddPage();
                    page.Width = XUnit.FromPoint(pageW);
                    page.Height = XUnit.FromPoint(pageH);
                    gfx = XGraphics.FromPdfPage(page);
                    DrawPageHeader(firstPage: false);
                    y = 74 + rowH;
                }

                if (i % 2 == 1)
                    gfx.DrawRectangle(stripeBg, margin, y, pageW - margin * 2, rowH);

                var r = rows[i];
                string fname = r.FileName.Length > 58 ? r.FileName[..57] + "…" : r.FileName;
                gfx.DrawText(r.Serial, cellFont, XBrushes.Black, new XPoint(margin + 6, y + 15));
                gfx.DrawText(fname, cellFont, XBrushes.Black, new XPoint(margin + 42, y + 15));
                gfx.DrawText(r.Pages.ToString(CultureInfo.InvariantCulture), cellFont, XBrushes.Black, new XPoint(pageW - margin - 135, y + 15));
                gfx.DrawText(FmtMb(r.Bytes), cellFont, XBrushes.Black, new XPoint(pageW - margin - 82, y + 15));
                gfx.DrawText(r.DupsRemoved > 0 ? $"-{r.DupsRemoved}" : "—", cellFont, XBrushes.DimGray, new XPoint(pageW - margin - 32, y + 15));
                gfx.DrawLine(borderPen, margin, y + rowH, pageW - margin, y + rowH);
                y += rowH;
            }
        }
        finally
        {
            gfx.Dispose();
        }

        using var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
    }

    private static async Task<AnnexureCompileResult> CompileConsolidatedPackAsync(
        IReadOnlyList<AnnexureSourceEntry> entries,
        AnnexureCompileOptions opts,
        string outputFolder,
        string outputBaseName,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        long maxBytes = Math.Max(256L * 1024, (long)(opts.MaxPartSizeMb * 1024.0 * 1024.0));
        int minReadableDpi = Math.Clamp(opts.MinReadableDpi, 96, 220);

        var sectionStarts = new List<(string Title, int ZeroBasedPage)>();
        int totalInPages = 0;
        int dupsRemoved = 0;

        byte[] assembledPdf = await Task.Run(() =>
        {
            using var outDoc = new PdfDocument();
            outDoc.Options.CompressContentStreams = true;
            outDoc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
            outDoc.Options.Layout = PdfWriterLayout.Compact;
            outDoc.Info.Title = outputBaseName;
            outDoc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

            foreach (AnnexureSourceEntry src in entries)
            {
                ct.ThrowIfCancellationRequested();
                totalInPages += src.PageCount;

                var keptPages = new List<int>();
                for (int p = 0; p < src.PageCount; p++)
                {
                    bool isDup = opts.RemoveDuplicates && p < src.Pages.Count && src.Pages[p].WillRemove;
                    if (isDup) dupsRemoved++;
                    else keptPages.Add(p);
                }
                if (keptPages.Count == 0) continue;

                int sectionStartIdx = outDoc.PageCount;
                sectionStarts.Add((src.DisplayName, sectionStartIdx));

                if (opts.InsertDividerPages)
                {
                    PdfPage divPage = outDoc.AddPage();
                    divPage.Width = XUnit.FromPoint(595.28);
                    divPage.Height = XUnit.FromPoint(841.89);
                    using XGraphics gfx = XGraphics.FromPdfPage(divPage);
                    gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(245, 247, 250)), 48, 280, 499, 210);
                    gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(224, 82, 82)), 48, 280, 6, 210);
                    string divFontFamily = PdfOperations.ContainsIndic(src.DisplayName) ? "Nirmala UI" : "Segoe UI";
                    var titleFont = new XFont(divFontFamily, 20, XFontStyleEx.Bold);
                    var subFont = new XFont("Segoe UI", 12, XFontStyleEx.Regular);
                    gfx.DrawText($"ANNEXURE {sectionStarts.Count}", subFont, new XSolidBrush(XColor.FromArgb(224, 82, 82)), new XPoint(74, 330));
                    gfx.DrawText(src.DisplayName.Length > 48 ? src.DisplayName[..47] + "…" : src.DisplayName, titleFont, XBrushes.Black, new XPoint(74, 372));
                    gfx.DrawText($"{Words.N(keptPages.Count, "page")}", subFont, XBrushes.Gray, new XPoint(74, 412));
                }

                byte[] normalizedSrc = PdfOperations.ExtractPages(src.PdfBytes, null, keptPages);
                using var inMs = new MemoryStream(normalizedSrc);
                using var inDoc = PdfReader.Open(inMs, PdfDocumentOpenMode.Import);
                for (int k = 0; k < inDoc.PageCount; k++)
                    outDoc.AddPage(inDoc.Pages[k]);

                if (opts.AddBookmarks && sectionStartIdx < outDoc.PageCount)
                    outDoc.Outlines.Add($"{sectionStarts.Count}. {src.DisplayName}", outDoc.Pages[sectionStartIdx], true);
            }

            if (outDoc.PageCount == 0)
                throw new InvalidOperationException("All pages were flagged as duplicates — nothing to compile.");

            using var ms = new MemoryStream();
            outDoc.Save(ms, false);
            return ms.ToArray();
        }, ct).ConfigureAwait(false);

        int finalPages = 0;
        using (var cEng = PdfEngine.OpenBytes(assembledPdf, "compiled.pdf", "compiled.pdf"))
            finalPages = cEng.PageCount;

        if (opts.AddBatesNumbers)
        {
            progress?.Report("Stamping continuous Bates numbers...");
            var hfOpts = new HeaderFooterOptions(
                HeaderLeft: "", HeaderCenter: "", HeaderRight: "",
                FooterLeft: "", FooterCenter: "Page {page} of {total}", FooterRight: "{bates}",
                PageIndices: Enumerable.Range(0, finalPages).ToList(),
                StartPageNumber: 1,
                BatesPrefix: string.IsNullOrWhiteSpace(opts.BatesPrefix) ? "ANNEX-" : opts.BatesPrefix.Trim(),
                BatesStart: 1, BatesDigits: 4, BatesSuffix: "",
                FontSizePt: 9.0f, MarginPt: 22.0, TextColor: Color.FromRgb(51, 65, 85),
                SourceFileName: outputBaseName);
            assembledPdf = await Task.Run(() => PdfOperations.AddHeadersFootersOrBates(assembledPdf, null, hfOpts), ct).ConfigureAwait(false);
        }

        progress?.Report("Tier 1: Lossless vector optimization...");
        var (workingPdf, appliedDpi, strategy) = await OptimizeToCapAsync(assembledPdf, maxBytes, opts.PackMode, minReadableDpi, progress, ct).ConfigureAwait(false);

        var outFiles = new List<string>();
        long totalOutBytes = 0;

        if (workingPdf.LongLength <= maxBytes)
        {
            byte[] finalSingle = opts.AddBookmarks
                ? await Task.Run(() => AttachSectionBookmarks(workingPdf, sectionStarts, pageOffset: 0, outputBaseName, maxBytes), ct).ConfigureAwait(false)
                : workingPdf;
            string singlePath = Path.Combine(outputFolder, $"{SanitizeFileName(outputBaseName)}.pdf");
            PdfOperations.SaveAtomic(singlePath, finalSingle);
            outFiles.Add(singlePath);
            totalOutBytes = finalSingle.LongLength;
        }
        else
        {
            progress?.Report($"Tier 3: Splitting evenly into balanced <= {opts.MaxPartSizeMb:0.#} MB parts...");
            List<SplitPart> parts = await Task.Run(() =>
                SplitBalancedPreferringBoundaries(workingPdf, maxBytes, sectionStarts.Select(s => s.ZeroBasedPage).ToHashSet(), ct), ct).ConfigureAwait(false);

            string[] partPaths = SafeFile.FreePaths(outputFolder, [.. parts.Select((_, i) => $"{SanitizeFileName(outputBaseName)}_Part{i + 1:D2}_of_{parts.Count:D2}.pdf")]);
            int pageOffset = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                byte[] partBytes = opts.AddBookmarks
                    ? await Task.Run(() => AttachSectionBookmarks(parts[i].Bytes, sectionStarts, pageOffset, $"{outputBaseName} (Part {i + 1}/{parts.Count})", maxBytes), ct).ConfigureAwait(false)
                    : parts[i].Bytes;
                string partPath = partPaths[i];
                PdfOperations.SaveAtomic(partPath, partBytes);
                outFiles.Add(partPath);
                totalOutBytes += partBytes.LongLength;
                pageOffset += parts[i].PageCount;
            }
            strategy += $" + Tier 3: Balanced Split ({parts.Count} parts <= {opts.MaxPartSizeMb:0.#} MB)";
            string[] tooLarge = [.. outFiles.Where(f => new FileInfo(f).Length > maxBytes).Select(f => Path.GetFileName(f))];
            if (tooLarge.Length > 0) LeftOut.Say($"{(tooLarge.Length == 1 ? "One part is" : $"{tooLarge.Length} parts are")} larger than {opts.MaxPartSizeMb:0.#} MB, because a single page is: {string.Join(", ", tooLarge)}");
        }

        AppLogger.Action("Annexure", $"Compiled {entries.Count} annexure(s) -> {outFiles.Count} file(s), {finalPages} pg ({dupsRemoved} dups removed), {strategy} in {sw.ElapsedMilliseconds}ms");
        return new AnnexureCompileResult(outFiles, totalInPages, dupsRemoved, finalPages, appliedDpi, totalOutBytes, strategy);
    }

    private static List<SplitPart> SplitBalancedPreferringBoundaries(byte[] pdfBytes, long maxBytes, HashSet<int> sectionStarts, CancellationToken ct = default)
    {
        int totalPages;
        using (var eng = PdfEngine.OpenBytes(pdfBytes, "bal.pdf", "bal.pdf"))
            totalPages = eng.PageCount;

        List<SplitPart> greedy = PdfOperations.SplitByMaxSize(pdfBytes, null, maxBytes, ct);
        if (greedy.Count <= 1) return greedy;

        int targetParts = greedy.Count;
        long softTargetBytes = Math.Min((long)(maxBytes * 0.94), (long)Math.Ceiling(pdfBytes.LongLength / (double)targetParts * 1.06));
        if (softTargetBytes < maxBytes * 0.55) softTargetBytes = (long)(maxBytes * 0.88);

        var balanced = new List<SplitPart>();
        int start = 0;
        int partNo = 1;
        while (start < totalPages)
        {
            ct.ThrowIfCancellationRequested();
            int remainingParts = Math.Max(1, targetParts - partNo + 1);
            if (remainingParts == 1)
            {
                var tailPages = Enumerable.Range(start, totalPages - start).ToList();
                byte[] tailBytes = PdfOperations.ExtractPages(pdfBytes, null, tailPages);
                if (tailBytes.LongLength <= maxBytes)
                {
                    balanced.Add(new SplitPart($"Part_{partNo:D2}", tailBytes, tailPages.Count));
                    break;
                }
            }

            int lo = start, hi = totalPages - 1, bestEnd = start;
            byte[] bestBytes = PdfOperations.ExtractPages(pdfBytes, null, [start]);

            while (lo <= hi)
            {
                ct.ThrowIfCancellationRequested();
                int mid = (lo + hi) >> 1;
                var candPages = Enumerable.Range(start, mid - start + 1).ToList();
                byte[] candBytes = PdfOperations.ExtractPages(pdfBytes, null, candPages);
                if (candBytes.LongLength <= softTargetBytes)
                {
                    bestEnd = mid;
                    bestBytes = candBytes;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            int chunkLen = bestEnd - start + 1;
            if (chunkLen >= 4 && bestEnd + 1 < totalPages)
            {
                int minSnap = start + Math.Max(1, (int)(chunkLen * 0.78));
                for (int candStart = bestEnd; candStart >= minSnap; candStart--)
                {
                    if (sectionStarts.Contains(candStart))
                    {
                        var snappedPages = Enumerable.Range(start, candStart - start).ToList();
                        byte[] snappedBytes = PdfOperations.ExtractPages(pdfBytes, null, snappedPages);
                        if (snappedBytes.LongLength <= maxBytes)
                        {
                            bestEnd = candStart - 1;
                            bestBytes = snappedBytes;
                        }
                        break;
                    }
                }
            }

            while (bestBytes.LongLength > maxBytes && bestEnd > start)
            {
                bestEnd--;
                bestBytes = PdfOperations.ExtractPages(pdfBytes, null, Enumerable.Range(start, bestEnd - start + 1).ToList());
            }

            balanced.Add(new SplitPart($"Part_{partNo:D2}", bestBytes, bestEnd - start + 1));
            start = bestEnd + 1;
            partNo++;
        }

        return balanced;
    }

    private static byte[] AttachSectionBookmarks(
        byte[] pdfBytes,
        List<(string Title, int ZeroBasedPage)> sectionStarts,
        int pageOffset,
        string docTitle,
        long maxBytesCap = long.MaxValue)
    {
        if (sectionStarts.Count == 0) return pdfBytes;
        try
        {
            using var inDoc = PdfOperations.OpenSharpWithFallback(pdfBytes, null, PdfDocumentOpenMode.Import);
            using var outDoc = new PdfDocument();
            outDoc.Options.CompressContentStreams = true;
            outDoc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
            outDoc.Options.Layout = PdfWriterLayout.Compact;
            outDoc.Info.Title = docTitle;
            outDoc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";
            for (int p = 0; p < inDoc.PageCount; p++)
                outDoc.AddPage(inDoc.Pages[p]);

            int bmAdded = 0;
            for (int i = 0; i < sectionStarts.Count; i++)
            {
                int localIdx = sectionStarts[i].ZeroBasedPage - pageOffset;
                if (localIdx >= 0 && localIdx < outDoc.PageCount)
                {
                    outDoc.Outlines.Add($"{i + 1}. {sectionStarts[i].Title}", outDoc.Pages[localIdx], true);
                    bmAdded++;
                }
            }
            if (bmAdded == 0) return pdfBytes;

            using var outMs = new MemoryStream();
            outDoc.Save(outMs, false);
            byte[] withBm = outMs.ToArray();
            if (pdfBytes.LongLength <= maxBytesCap && withBm.LongLength > maxBytesCap)
                return pdfBytes;
            return withBm;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Annexure", "Could not attach TOC bookmarks to compiled PDF", ex.Message);
            LeftOut.Say("The bookmarks could not be added. The pages are complete.");
            return pdfBytes;
        }
    }

    internal static string StripVolatileHeaderFooterText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string cleaned = TextQualitySanitizer.SanitizeForConsumption(raw, healLineHyphens: true);
        cleaned = RxVolatilePageCounter.Replace(cleaned, " ");
        cleaned = RxVolatilePrintStamp.Replace(cleaned, " ");
        // Drop standalone short numeric-only first/last lines (bare page numbers like "1", "- 2 -")
        string[] lines = cleaned.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length >= 3)
        {
            int start = IsBarePageNumberLine(lines[0]) ? 1 : 0;
            int end = IsBarePageNumberLine(lines[^1]) ? lines.Length - 1 : lines.Length;
            if (end > start)
                cleaned = string.Join('\n', lines[start..end]);
        }
        return cleaned;
    }

    private static bool IsBarePageNumberLine(string line)
    {
        string t = line.Trim().Trim('-', '–', '—', '|', '[', ']', '(', ')').Trim();
        return t.Length is >= 1 and <= 4 && t.All(char.IsDigit);
    }

    private static (HashSet<string> Words, HashSet<string> Numbers) ExtractSemanticTokens(string stripped)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var nums = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in RxTokenSplit.Matches(stripped))
        {
            string tok = m.Value.ToLowerInvariant();
            if (tok.Length < 2) continue;
            if (RxHasDigit.IsMatch(tok))
                nums.Add(tok);
            else if (tok.Length >= 3)
                words.Add(tok);
        }
        return (words, nums);
    }

    private static string NormalizeTextForHash(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private static string SanitizeFileName(string raw)
    {
        string s = string.IsNullOrWhiteSpace(raw) ? "Compiled_Annexures" : raw.Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    private static string FmtMb(long bytes)
        => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):0.00} MB" : $"{bytes / 1024.0:0.0} KB";
}
