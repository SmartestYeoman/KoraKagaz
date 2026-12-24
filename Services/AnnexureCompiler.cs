using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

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
    public bool HasActiveDuplicates => DuplicatePageCount > 0;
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
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxVolatilePrintStamp = new(
        @"\b(?:printed|generated|downloaded|exported)\s*(?:on|at|date)?\s*[:\-]?\s*[\d/\-.: ]{6,28}(?:am|pm)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
                return (true, 1.00, "Exact normalized text match");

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
                    return (true, score, $"{score * 100:0.#}% text match (header/footer delta ignored)");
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

            // Exact or near-exact scan match: low dhash, very low whole-page MAD, and no localized quadrant jump
            if (dDist <= 3 && mad <= 4.5 && maxQuad <= 14.0 && inkDelta <= 0.04)
            {
                double visualScore = Math.Clamp(1.0 - (mad / 64.0) - (dDist * 0.012), 0.85, 0.999);
                return (true, visualScore, $"Visual scan match ({visualScore * 100:0.#}%, dHash={dDist}, MAD={mad:0.1})");
            }
            return (false, 0.0, "");
        }

        // Fallback when synthetic fingerprints (e.g. unit tests) have no VisualGrid populated
        if (dDist <= 3 && (!fpHasText || !prevHasText))
            return (true, 1.0 - dDist * 0.03, $"Perceptual hash match (dHash={dDist})");

        return (false, 0.0, "");
    }

    /// <summary>Loads PDFs, Images, Folders, or ZIPs as ordered annexures and fingerprints every page for duplicate detection.</summary>
    public static async Task<List<AnnexureSourceEntry>> LoadAndScanSourcesAsync(
        IReadOnlyList<string> inputPaths,
        bool detectDuplicates = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var rawFiles = new List<(string Name, string Path, byte[] Bytes)>();
        foreach (string p in inputPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(p))
            {
                long folderBytes = 0;
                int folderFiles = 0;
                var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
                foreach (string f in Directory.EnumerateFiles(p, "*", enumOpts).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(f);
                    if (!ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && !ImageExts.Contains(ext)) continue;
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
                    foreach (ZipArchiveEntry e in za.Entries.OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(e.Name)) continue;
                        if (e.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || e.Name.StartsWith("._", StringComparison.Ordinal)) continue;
                        if (++zipEntries > 5000)
                            throw new InvalidOperationException("ZIP archive exceeds 5,000 entry safety limit.");
                        string eExt = Path.GetExtension(e.Name);
                        if (!eExt.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && !ImageExts.Contains(eExt)) continue;
                        using var es = e.Open();
                        byte[] entryData = MultiFormatRedactor.ReadEntryCapped(es, ref zipBytes, 250L * 1024 * 1024);
                        rawFiles.Add((e.Name, MultiFormatRedactor.SanitizeZipRelPath(e.FullName), entryData));
                    }
                }
                else if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || ImageExts.Contains(ext))
                {
                    rawFiles.Add((Path.GetFileName(p), p, await File.ReadAllBytesAsync(p, ct).ConfigureAwait(false)));
                }
            }
        }

        var entries = new List<AnnexureSourceEntry>();
        var seenPages = new List<(string Label, AnnexureSourceEntry Entry, AnnexurePageFingerprint Fp)>();

        for (int i = 0; i < rawFiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (name, srcPath, bytes) = rawFiles[i];
            progress?.Report($"Analyzing {i + 1}/{rawFiles.Count}: {name}...");

            byte[] pdfBytes = Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                ? bytes
                : await Task.Run(() => ImagePdfService.CreatePdfFromImageBytes([bytes], ImagePdfPageMode.A4Fit, 24.0, ct), ct).ConfigureAwait(false);

            string title = Path.GetFileNameWithoutExtension(name);
            using var eng = PdfEngine.OpenBytes(pdfBytes, srcPath, name);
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
                byte[]? visualGrid = null;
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
                    TextHash = textHash,
                    CharCount = charCount,
                    WordTokens = wordTokens,
                    NumericTokens = numTokens
                };

                if (detectDuplicates)
                {
                    foreach (var (prevLabel, prevEntry, prevFp) in seenPages)
                    {
                        var (isMatch, score, reason) = EvaluateDuplicateMatch(fp, prevFp);
                        if (isMatch)
                        {
                            fp.IsDuplicate = true;
                            fp.DuplicateOfLabel = prevLabel;
                            fp.DuplicateOfEntry = prevEntry;
                            fp.DuplicateOfPageIndex = prevFp.PageIndex;
                            fp.SimilarityScore = score;
                            fp.DuplicateReason = reason;
                            break;
                        }
                    }
                    if (!fp.IsDuplicate)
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
                bool prevKeepOverride = fp.KeepOverride;
                fp.IsDuplicate = false;
                fp.DuplicateOfLabel = null;
                fp.DuplicateOfEntry = null;
                fp.DuplicateOfPageIndex = -1;
                fp.DuplicateReason = null;
                fp.SimilarityScore = 0;

                foreach (var (prevLabel, prevEntry, prevFp) in seenPages)
                {
                    var (isMatch, score, reason) = EvaluateDuplicateMatch(fp, prevFp);
                    if (isMatch)
                    {
                        fp.IsDuplicate = true;
                        fp.DuplicateOfLabel = prevLabel;
                        fp.DuplicateOfEntry = prevEntry;
                        fp.DuplicateOfPageIndex = prevFp.PageIndex;
                        fp.SimilarityScore = score;
                        fp.DuplicateReason = reason;
                        fp.KeepOverride = prevKeepOverride;
                        break;
                    }
                }
                if (!fp.IsDuplicate)
                {
                    fp.KeepOverride = false;
                    seenPages.Add(($"{entry.DisplayName} (p.{fp.PageIndex + 1})", entry, fp));
                }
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

        string dupDesc = dupPages > 0 ? $" • {dupPages} duplicate page(s) to remove" : "";
        string modeDesc = opts.OutputMode switch
        {
            AnnexureOutputMode.SeparateCleanedFiles =>
                $"Output: {entries.Count} separate cleaned PDF(s)" + (opts.GenerateMasterIndexPdf ? " + Master Index PDF" : "") + $" (each <= {opts.MaxPartSizeMb:0.#} MB)",
            AnnexureOutputMode.PortalCapZipBundles =>
                $"Output: ~{balancedParts} portal-cap ZIP bundle(s) (each <= {opts.MaxPartSizeMb:0.#} MB) containing separate cleaned annexures",
            _ => targetDpi == 0
                ? $"Consolidated: 1 file (~{FmtMb(estLossless)}) • 100% lossless vector"
                : $"Consolidated: ~{balancedParts} file(s) (~{FmtMb(estBalanced)} total @ {targetDpi} DPI legibility floor)"
        };

        string lossDesc = $"Lossless estimate: ~{FmtMb(estLossless)} across {losslessParts} cap-sized chunk(s)";

        return new AnnexurePlanComparison(
            totalPages, dupPages, outPages, estLossless, losslessParts, estBalanced, balancedParts, targetDpi,
            $"{outPages} output page(s){dupDesc}\n{modeDesc}\n{lossDesc}");
    }

    public static async Task<AnnexureCompileResult> CompileAnnexuresAsync(
        IReadOnlyList<AnnexureSourceEntry> entries,
        AnnexureCompileOptions opts,
        string outputFolder,
        string outputBaseName = "Compiled_Annexures",
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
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
                string outPath = Path.Combine(outputFolder, $"{uniqueBase}.pdf");
                PdfOperations.SaveAtomic(outPath, optPdf);
                outFiles.Add(outPath);
                totalOutBytes += optPdf.LongLength;
                totalOutPages += keptPages.Count;
                indexRows.Add(($"{seqNo:D2}", Path.GetFileName(outPath), keptPages.Count, optPdf.LongLength, entryDups));
            }
            else
            {
                List<SplitPart> parts = await Task.Run(() => SplitBalancedPreferringBoundaries(optPdf, maxBytes, [], ct), ct).ConfigureAwait(false);
                for (int i = 0; i < parts.Count; i++)
                {
                    string partName = $"{uniqueBase}_Part{i + 1:D2}_of_{parts.Count:D2}.pdf";
                    string outPath = Path.Combine(outputFolder, partName);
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
            string idxPath = Path.Combine(outputFolder, $"00_{SanitizeFileName(outputBaseName)}_Index.pdf");
            PdfOperations.SaveAtomic(idxPath, indexPdf);
            outFiles.Insert(0, idxPath);
            totalOutBytes += indexPdf.LongLength;
        }

        string strategy = $"Separate Cleaned Annexures ({outFiles.Count} file(s), cap <= {opts.MaxPartSizeMb:0.#} MB)"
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

            progress?.Report($"Packing {sepRes.OutputFiles.Count} cleaned file(s) into <= {opts.MaxPartSizeMb:0.#} MB ZIP bundle(s)...");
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

            for (int i = 0; i < bundles.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string zipName = bundles.Count == 1
                    ? $"{SanitizeFileName(outputBaseName)}.zip"
                    : $"{SanitizeFileName(outputBaseName)}_Bundle{i + 1:D2}_of_{bundles.Count:D2}.zip";
                string zipPath = Path.Combine(outputFolder, zipName);
                if (File.Exists(zipPath)) File.Delete(zipPath);

                using (var za = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    foreach (string f in bundles[i])
                        za.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
                }

                zipFiles.Add(zipPath);
                totalZipBytes += new FileInfo(zipPath).Length;
            }

            string strategy = $"Portal-Cap ZIP Bundles ({zipFiles.Count} ZIP(s) containing {sepRes.OutputFiles.Count} cleaned file(s), <= {opts.MaxPartSizeMb:0.#} MB)";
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
            gfx.DrawString(firstPage ? $"{title} — Master Annexure Index" : $"{title} — Master Index (cont.)",
                firstPage ? titleFont : hdrFont, XBrushes.Black, new XPoint(margin + 12, firstPage ? 52 : 50));
            if (firstPage)
            {
                int totalPg = rows.Sum(r => r.Pages);
                long totalSz = rows.Sum(r => r.Bytes);
                gfx.DrawString(
                    $"Generated {DateTime.Now:dd-MMM-yyyy HH:mm}  •  {rows.Count} file(s)  •  {totalPg} page(s)  •  {FmtMb(totalSz)}"
                    + (totalDupsRemoved > 0 ? $"  •  {totalDupsRemoved} duplicate page(s) removed" : ""),
                    subFont, XBrushes.DimGray, new XPoint(margin + 12, 69));
            }

            double tblTop = firstPage ? 94 : 74;
            gfx.DrawRectangle(headerBg, margin, tblTop, pageW - margin * 2, rowH);
            gfx.DrawLine(borderPen, margin, tblTop + rowH, pageW - margin, tblTop + rowH);
            gfx.DrawString("#", hdrFont, XBrushes.Black, new XPoint(margin + 6, tblTop + 15));
            gfx.DrawString("Annexure File Name", hdrFont, XBrushes.Black, new XPoint(margin + 42, tblTop + 15));
            gfx.DrawString("Pages", hdrFont, XBrushes.Black, new XPoint(pageW - margin - 135, tblTop + 15));
            gfx.DrawString("Size", hdrFont, XBrushes.Black, new XPoint(pageW - margin - 82, tblTop + 15));
            gfx.DrawString("Dups", hdrFont, XBrushes.Black, new XPoint(pageW - margin - 32, tblTop + 15));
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
                gfx.DrawString(r.Serial, cellFont, XBrushes.Black, new XPoint(margin + 6, y + 15));
                gfx.DrawString(fname, cellFont, XBrushes.Black, new XPoint(margin + 42, y + 15));
                gfx.DrawString(r.Pages.ToString(CultureInfo.InvariantCulture), cellFont, XBrushes.Black, new XPoint(pageW - margin - 135, y + 15));
                gfx.DrawString(FmtMb(r.Bytes), cellFont, XBrushes.Black, new XPoint(pageW - margin - 82, y + 15));
                gfx.DrawString(r.DupsRemoved > 0 ? $"-{r.DupsRemoved}" : "—", cellFont, XBrushes.DimGray, new XPoint(pageW - margin - 32, y + 15));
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
                    gfx.DrawString($"ANNEXURE {sectionStarts.Count}", subFont, new XSolidBrush(XColor.FromArgb(224, 82, 82)), new XPoint(74, 330));
                    gfx.DrawString(src.DisplayName.Length > 48 ? src.DisplayName[..47] + "…" : src.DisplayName, titleFont, XBrushes.Black, new XPoint(74, 372));
                    gfx.DrawString($"{keptPages.Count} page(s)", subFont, XBrushes.Gray, new XPoint(74, 412));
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

            int pageOffset = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                byte[] partBytes = opts.AddBookmarks
                    ? await Task.Run(() => AttachSectionBookmarks(parts[i].Bytes, sectionStarts, pageOffset, $"{outputBaseName} (Part {i + 1}/{parts.Count})", maxBytes), ct).ConfigureAwait(false)
                    : parts[i].Bytes;
                string partPath = Path.Combine(outputFolder, $"{SanitizeFileName(outputBaseName)}_Part{i + 1:D2}_of_{parts.Count:D2}.pdf");
                PdfOperations.SaveAtomic(partPath, partBytes);
                outFiles.Add(partPath);
                totalOutBytes += partBytes.LongLength;
                pageOffset += parts[i].PageCount;
            }
            strategy += $" + Tier 3: Balanced Split ({parts.Count} parts <= {opts.MaxPartSizeMb:0.#} MB)";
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

// ===========================================================================
// Interactive Duplicate Review Dialog (D6) — Side-by-Side Visual Comparison
// ===========================================================================
public sealed class DuplicateReviewDialog : FluentWindow
{
    private sealed class DupPairItem
    {
        public required AnnexureSourceEntry Entry { get; init; }
        public required AnnexurePageFingerprint Fingerprint { get; init; }
        public string Title => $"{Entry.DisplayName} (p.{Fingerprint.PageIndex + 1})";
        public string OriginalLabel => Fingerprint.DuplicateOfLabel ?? "Earlier page";
        public string Badge => Fingerprint.KeepOverride ? "KEEP" : "REMOVE";
        public bool IsKept => Fingerprint.KeepOverride;
        public string MatchSubline => $"Matches {OriginalLabel} • {Fingerprint.SimilarityScore * 100:0.#}%";
        public string DisplayLine => $"[{Badge}]  {Title}  ≈  {OriginalLabel}  ({Fingerprint.SimilarityScore * 100:0.#}%)";
        public override string ToString() => DisplayLine;
    }

    private readonly ObservableCollection<DupPairItem> _items = [];
    private readonly ListBox _listBox;
    private readonly Image _origImg;
    private readonly Image _dupImg;
    private readonly TextBlock _origTitle;
    private readonly TextBlock _dupTitle;
    private readonly TextBlock _reasonText;
    private readonly CheckBox _chkKeepThis;
    private readonly TextBlock _summaryText;
    private bool _suppressCheck;

    public DuplicateReviewDialog(IReadOnlyList<AnnexureSourceEntry> entries)
    {
        Grid body = DialogChrome.CreateShell(this, "Review Flagged Duplicate Pages", 880, 620, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        foreach (AnnexureSourceEntry e in entries)
        {
            foreach (AnnexurePageFingerprint fp in e.Pages)
            {
                if (fp.IsDuplicate)
                    _items.Add(new DupPairItem { Entry = e, Fingerprint = fp });
            }
        }

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left card: flagged pairs list
        var leftStack = new Grid();
        leftStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bulkRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var remAllBtn = new Button { Content = "Remove All", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 0), FontSize = 11.5 };
        var keepAllBtn = new Button { Content = "Keep All", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5 };
        remAllBtn.Click += (_, _) => SetAllKeep(false);
        keepAllBtn.Click += (_, _) => SetAllKeep(true);
        bulkRow.Children.Add(remAllBtn);
        bulkRow.Children.Add(keepAllBtn);
        Grid.SetRow(bulkRow, 0);
        leftStack.Children.Add(bulkRow);

        _listBox = new ListBox
        {
            ItemsSource = _items,
            Tag = "No duplicate pages flagged",
            ItemTemplate = BuildDupPairTemplate()
        };
        _listBox.SelectionChanged += (_, _) => RenderSelectedPair();
        Grid.SetRow(_listBox, 1);
        leftStack.Children.Add(_listBox);

        Border leftCard = DialogChrome.SectionCard("Flagged Pairs", "Select a pair to compare side-by-side", leftStack, margin: new Thickness(0));
        Grid.SetColumn(leftCard, 0);
        split.Children.Add(leftCard);

        // Right card: side-by-side thumbnails + Keep toggle
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _reasonText = new TextBlock { Text = "Select a flagged page to inspect.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        _reasonText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        Grid.SetRow(_reasonText, 0);
        rightGrid.Children.Add(_reasonText);

        var thumbGrid = new Grid();
        thumbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        thumbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        thumbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (_origTitle, _origImg) = BuildPreviewWell("Original (Kept)", out Border origBox);
        (_dupTitle, _dupImg) = BuildPreviewWell("Flagged Duplicate", out Border dupBox);
        Grid.SetColumn(origBox, 0);
        Grid.SetColumn(dupBox, 2);
        thumbGrid.Children.Add(origBox);
        thumbGrid.Children.Add(dupBox);
        Grid.SetRow(thumbGrid, 1);
        rightGrid.Children.Add(thumbGrid);

        _chkKeepThis = new CheckBox
        {
            Content = "Keep this page (do not remove as duplicate)",
            FontSize = 12.2,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 0)
        };
        _chkKeepThis.Click += (_, _) =>
        {
            if (_suppressCheck || _listBox.SelectedItem is not DupPairItem item) return;
            item.Fingerprint.KeepOverride = _chkKeepThis.IsChecked == true;
            _listBox.Items.Refresh();
            UpdateSummary();
        };
        Grid.SetRow(_chkKeepThis, 2);
        rightGrid.Children.Add(_chkKeepThis);

        Border rightCard = DialogChrome.SectionCard("Visual Comparison", "Verify before removing — zero genuine pages lost", rightGrid, margin: new Thickness(0));
        Grid.SetColumn(rightCard, 2);
        split.Children.Add(rightCard);

        Grid.SetRow(split, 0);
        body.Children.Add(split);

        _summaryText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        var doneBtn = new Button { Content = "Done", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        doneBtn.Click += (_, _) => Close();
        Border actionBar = DialogChrome.CreateActionBar([_summaryText], [doneBtn]);
        Grid.SetRow(actionBar, 1);
        body.Children.Add(actionBar);

        UpdateSummary();
        if (_items.Count > 0) _listBox.SelectedIndex = 0;
    }

    private static DataTemplate BuildDupPairTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        grid.AppendChild(c0);
        grid.AppendChild(c1);

        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        pill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        pill.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
        pill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        pill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        pill.SetValue(Grid.ColumnProperty, 0);

        var pillStyle = new Style(typeof(Border));
        pillStyle.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("KoraKagazDangerSoftBgBrush")));
        pillStyle.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("KoraKagazDangerSoftBorderBrush")));
        var keepTrig = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(DupPairItem.IsKept)), Value = true };
        keepTrig.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("KoraKagazSuccessSoftBgBrush")));
        keepTrig.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("KoraKagazSuccessSoftBorderBrush")));
        pillStyle.Triggers.Add(keepTrig);
        pill.SetValue(FrameworkElement.StyleProperty, pillStyle);

        var badgeTxt = new FrameworkElementFactory(typeof(TextBlock));
        badgeTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DupPairItem.Badge)));
        badgeTxt.SetValue(TextBlock.FontSizeProperty, 9.8);
        badgeTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        var txtStyle = new Style(typeof(TextBlock));
        txtStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("KoraKagazDangerFgBrush")));
        var keepTxtTrig = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(DupPairItem.IsKept)), Value = true };
        keepTxtTrig.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("KoraKagazSuccessBrush")));
        txtStyle.Triggers.Add(keepTxtTrig);
        badgeTxt.SetValue(FrameworkElement.StyleProperty, txtStyle);
        pill.AppendChild(badgeTxt);
        grid.AppendChild(pill);

        var textStack = new FrameworkElementFactory(typeof(StackPanel));
        textStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        textStack.SetValue(Grid.ColumnProperty, 1);

        var t1 = new FrameworkElementFactory(typeof(TextBlock));
        t1.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DupPairItem.Title)));
        t1.SetValue(TextBlock.FontSizeProperty, 11.8);
        t1.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        t1.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        textStack.AppendChild(t1);

        var t2 = new FrameworkElementFactory(typeof(TextBlock));
        t2.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(DupPairItem.MatchSubline)));
        t2.SetValue(TextBlock.FontSizeProperty, 10.4);
        t2.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        t2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        textStack.AppendChild(t2);

        grid.AppendChild(textStack);
        return new DataTemplate { VisualTree = grid };
    }

    private static (TextBlock Title, Image Img) BuildPreviewWell(string header, out Border container)
    {
        var g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var title = new TextBlock
        {
            Text = header,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 6)
        };
        Grid.SetRow(title, 0);
        g.Children.Add(title);

        var img = new Image { Stretch = Stretch.Uniform };
        var well = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Child = img
        };
        well.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        well.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetRow(well, 1);
        g.Children.Add(well);

        container = new Border { Child = g };
        return (title, img);
    }

    private void SetAllKeep(bool keep)
    {
        foreach (DupPairItem it in _items) it.Fingerprint.KeepOverride = keep;
        _listBox.Items.Refresh();
        if (_listBox.SelectedItem is DupPairItem sel)
        {
            _suppressCheck = true;
            _chkKeepThis.IsChecked = sel.Fingerprint.KeepOverride;
            _suppressCheck = false;
        }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int rem = _items.Count(i => !i.Fingerprint.KeepOverride);
        int kept = _items.Count - rem;
        _summaryText.Text = $"{_items.Count} flagged pair(s)  •  {rem} to remove  •  {kept} kept";
    }

    private void RenderSelectedPair()
    {
        if (_listBox.SelectedItem is not DupPairItem item) return;
        _suppressCheck = true;
        _chkKeepThis.IsChecked = item.Fingerprint.KeepOverride;
        _suppressCheck = false;

        _origTitle.Text = $"Original: {item.OriginalLabel}";
        _dupTitle.Text = $"Flagged: {item.Title}";
        _reasonText.Text = $"Match: {item.Fingerprint.DuplicateReason ?? "Duplicate"} ({item.Fingerprint.SimilarityScore * 100:0.#}% similarity)";

        _dupImg.Source = RenderThumb(item.Entry.PdfBytes, item.Fingerprint.PageIndex);
        _origImg.Source = item.Fingerprint.DuplicateOfEntry is not null && item.Fingerprint.DuplicateOfPageIndex >= 0
            ? RenderThumb(item.Fingerprint.DuplicateOfEntry.PdfBytes, item.Fingerprint.DuplicateOfPageIndex)
            : null;
    }

    private static BitmapSource? RenderThumb(byte[] pdfBytes, int pageIndex)
    {
        try
        {
            using var eng = PdfEngine.OpenBytes(pdfBytes, "preview.pdf", "preview.pdf");
            if (pageIndex < 0 || pageIndex >= eng.PageCount) return null;
            return eng.RenderPage(pageIndex, 320, 420, 0, dpi: 96, forPrint: false, lcdText: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Annexure", $"Could not render duplicate preview page {pageIndex + 1}", ex.Message);
            return null;
        }
    }
}

public sealed class AnnexureCompilerDialog : FluentWindow
{
    private readonly ObservableCollection<AnnexureSourceEntry> _entries = [];
    private readonly ListBox _listBox;
    private readonly TextBox _maxMbBox;
    private readonly RadioButton _rbOutConsolidated;
    private readonly RadioButton _rbOutSeparate;
    private readonly RadioButton _rbOutZip;
    private readonly RadioButton _rbBalanced;
    private readonly RadioButton _rbLossless;
    private readonly ComboBox _dpiFloorCombo;
    private readonly CheckBox _chkDedup;
    private readonly CheckBox _chkBookmarks;
    private readonly CheckBox _chkDividers;
    private readonly CheckBox _chkAutoNumber;
    private readonly CheckBox _chkMasterIndex;
    private readonly CheckBox _chkBates;
    private readonly TextBox _batesPrefixBox;
    private readonly Button _reviewDupsBtn;
    private readonly TextBlock _previewBox;
    private readonly TextBlock _statusText;
    private readonly Button _compileBtn;
    private readonly CancellationTokenSource _dlgCts = new();
    private bool _isClosed;

    public List<string> CompiledOutputFiles { get; } = [];

    public AnnexureCompilerDialog(IReadOnlyList<string>? initialPaths = null)
    {
        Grid body = DialogChrome.CreateShell(this, "Annexure Compiler", 940, 680, resizable: true);
        MinWidth = 760;
        MinHeight = 560;
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Card 1: Source Annexures
        var srcGrid = new Grid();
        srcGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        srcGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _reviewDupsBtn = new Button
        {
            Content = "Review Duplicates (0)...",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(6, 0, 0, 0),
            IsEnabled = false,
            ToolTip = "Inspect side-by-side thumbnails of flagged duplicates before removing"
        };
        _reviewDupsBtn.Click += (_, _) => OpenDuplicateReview();
        DockPanel.SetDock(_reviewDupsBtn, Dock.Right);
        topBar.Children.Add(_reviewDupsBtn);

        var addFilesBtn = new Button { Content = "+ Add PDFs / Images...", Padding = new Thickness(11, 5, 11, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
        var addFolderBtn = new Button { Content = "+ Folder / ZIP...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
        var upBtn = new Button { Content = "Up", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 4, 0) };
        var downBtn = new Button { Content = "Down", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 4, 0) };
        var remBtn = new Button { Content = "Remove", Padding = new Thickness(8, 5, 8, 5) };
        addFilesBtn.Click += async (_, _) => await AddFilesAsync();
        addFolderBtn.Click += async (_, _) => await AddFolderOrZipAsync();
        upBtn.Click += (_, _) => MoveSelected(-1);
        downBtn.Click += (_, _) => MoveSelected(1);
        remBtn.Click += (_, _) => RemoveSelected();

        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (Button b in new[] { addFilesBtn, addFolderBtn, upBtn, downBtn, remBtn }) leftBtns.Children.Add(b);
        topBar.Children.Add(leftBtns);
        Grid.SetRow(topBar, 0);
        srcGrid.Children.Add(topBar);

        _listBox = new ListBox
        {
            ItemsSource = _entries,
            MinHeight = 185,
            Tag = "Drop PDFs, images, folders, or ZIPs here • Drag rows up/down to arrange filing order",
            ItemTemplate = BuildAnnexureEntryTemplate()
        };
        ListBoxDragReorderBehavior.Attach(
            _listBox,
            _entries,
            onReordered: () =>
            {
                AnnexureCompilerService.RecomputeDuplicates(_entries);
                _listBox.Items.Refresh();
                RefreshPreview();
            },
            onExternalFilesDropped: files => _ = LoadPathsAsync(files));
        _listBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; RemoveSelected(); } };
        Grid.SetRow(_listBox, 1);
        srcGrid.Children.Add(_listBox);

        Border srcCard = DialogChrome.SectionCard(
            "Source Files (Drag to Reorder)",
            "Drop files or folders directly below, or drag any row up/down to set the exact order",
            srcGrid);
        Grid.SetRow(srcCard, 0);
        body.Children.Add(srcCard);

        // Card 2: Output Mode & Portal Cap
        var optsStack = new StackPanel();

        var outModeWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _rbOutConsolidated = new RadioButton { GroupName = "AnnexOutMode", Content = new TextBlock { Text = "Single Compiled PDF (Auto-fit to cap)", FontSize = 12.1 }, IsChecked = true, Margin = new Thickness(0, 0, 14, 4) };
        _rbOutSeparate = new RadioButton { GroupName = "AnnexOutMode", Content = new TextBlock { Text = "Separate Cleaned Files", FontSize = 12.1 }, Margin = new Thickness(0, 0, 14, 4) };
        _rbOutZip = new RadioButton { GroupName = "AnnexOutMode", Content = new TextBlock { Text = "Portal-Cap ZIP Bundles", FontSize = 12.1 }, Margin = new Thickness(0, 0, 8, 4) };
        _rbOutConsolidated.Checked += (_, _) => { SyncModeControls(); RefreshPreview(); };
        _rbOutSeparate.Checked += (_, _) => { SyncModeControls(); RefreshPreview(); };
        _rbOutZip.Checked += (_, _) => { SyncModeControls(); RefreshPreview(); };
        outModeWrap.Children.Add(_rbOutConsolidated);
        outModeWrap.Children.Add(_rbOutSeparate);
        outModeWrap.Children.Add(_rbOutZip);
        optsStack.Children.Add(outModeWrap);

        var capRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        capRow.Children.Add(new TextBlock { Text = "Portal Cap (MB):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 12 });
        _maxMbBox = new TextBox { Text = "5.0", Width = 60, Margin = new Thickness(0, 0, 8, 0) };
        _maxMbBox.TextChanged += (_, _) => RefreshPreview();
        capRow.Children.Add(_maxMbBox);

        foreach (string preset in new[] { "2", "5", "10", "20" })
        {
            string val = preset;
            var pb = new Button { Content = $"{val} MB", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 5, 0), FontSize = 11.4 };
            pb.Click += (_, _) => { _maxMbBox.Text = val + ".0"; RefreshPreview(); };
            capRow.Children.Add(pb);
        }

        capRow.Children.Add(new TextBlock { Text = "Legibility Floor:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0), FontSize = 12 });
        _dpiFloorCombo = new ComboBox { Width = 192 };
        _dpiFloorCombo.Items.Add("150 DPI (Balanced)");
        _dpiFloorCombo.Items.Add("115 DPI (Max Single PDF)");
        _dpiFloorCombo.Items.Add("180 DPI (High Crisp)");
        _dpiFloorCombo.SelectedIndex = 0;
        _dpiFloorCombo.SelectionChanged += (_, _) => RefreshPreview();
        capRow.Children.Add(_dpiFloorCombo);
        optsStack.Children.Add(capRow);

        var modeWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        _rbBalanced = new RadioButton { GroupName = "AnnexPackMode", Content = new TextBlock { Text = "Smart Quality-Balanced (Legibility floor + balanced split)", FontSize = 12 }, IsChecked = true, Margin = new Thickness(0, 0, 14, 4) };
        _rbLossless = new RadioButton { GroupName = "AnnexPackMode", Content = new TextBlock { Text = "Lossless Only (100% vector, split if needed)", FontSize = 12 }, Margin = new Thickness(0, 0, 8, 4) };
        _rbBalanced.Checked += (_, _) => RefreshPreview();
        _rbLossless.Checked += (_, _) => RefreshPreview();
        modeWrap.Children.Add(_rbBalanced);
        modeWrap.Children.Add(_rbLossless);
        var chkWrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        _chkDedup = new CheckBox { Content = "Smart duplicate removal", IsChecked = true, Margin = new Thickness(0, 0, 12, 4), FontSize = 11.8 };
        _chkBookmarks = new CheckBox { Content = "TOC Bookmarks", IsChecked = true, Margin = new Thickness(0, 0, 12, 4), FontSize = 11.8 };
        _chkDividers = new CheckBox { Content = "Section Dividers", IsChecked = false, Margin = new Thickness(0, 0, 12, 4), FontSize = 11.8 };
        _chkAutoNumber = new CheckBox { Content = "Auto-number (01_...)", IsChecked = true, Margin = new Thickness(0, 0, 12, 4), FontSize = 11.8, Visibility = Visibility.Collapsed };
        _chkMasterIndex = new CheckBox { Content = "Master Index PDF", IsChecked = true, Margin = new Thickness(0, 0, 12, 4), FontSize = 11.8, Visibility = Visibility.Collapsed };
        _chkBates = new CheckBox { Content = "Bates:", IsChecked = false, Margin = new Thickness(0, 0, 6, 4), FontSize = 11.8 };
        _batesPrefixBox = new TextBox { Text = "ANNEX-", Width = 84, FontSize = 11.8 };
        _chkDedup.Click += (_, _) => RefreshPreview();
        _chkDividers.Click += (_, _) => RefreshPreview();
        _chkMasterIndex.Click += (_, _) => RefreshPreview();
        chkWrap.Children.Add(_chkDedup);
        chkWrap.Children.Add(_chkBookmarks);
        chkWrap.Children.Add(_chkDividers);
        chkWrap.Children.Add(_chkAutoNumber);
        chkWrap.Children.Add(_chkMasterIndex);
        chkWrap.Children.Add(_chkBates);
        chkWrap.Children.Add(_batesPrefixBox);

        var advStack = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        advStack.Children.Add(modeWrap);
        advStack.Children.Add(chkWrap);
        var moreExpander = new Expander
        {
            Header = "More Options (Compression mode, bookmarks, dividers & Bates numbering)",
            FontSize = 11.8,
            IsExpanded = false,
            Content = advStack
        };
        optsStack.Children.Add(moreExpander);

        Border optsCard = DialogChrome.SectionCard("Output Mode & Size Target", null, optsStack);
        Grid.SetRow(optsCard, 1);
        body.Children.Add(optsCard);

        // Card 3: Live Estimate
        _previewBox = new TextBlock
        {
            Text = "Add PDFs, scanned images, a folder, or a ZIP to see output file estimates and duplicate checks.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        _previewBox.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        Border prevCard = DialogChrome.SectionCard("Live Output Plan", null, _previewBox, padding: new Thickness(14, 9, 14, 10), margin: new Thickness(0, 0, 0, 2));
        Grid.SetRow(prevCard, 2);
        body.Children.Add(prevCard);

        // Sticky Action Bar
        _statusText = new TextBlock { Text = "Ready", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        var cancelBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        _compileBtn = new Button { Content = "Compile & Export...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _compileBtn.Click += async (_, _) => await RunCompileAsync();
        Border actionBar = DialogChrome.CreateActionBar([_statusText], [cancelBtn, _compileBtn]);
        Grid.SetRow(actionBar, 3);
        body.Children.Add(actionBar);

        Closed += (_, _) => { _isClosed = true; _dlgCts.Cancel(); _dlgCts.Dispose(); };
        if (initialPaths is { Count: > 0 })
        {
            List<string> valid = initialPaths.Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p))).ToList();
            if (valid.Count > 0)
                Loaded += async (_, _) => await LoadPathsAsync(valid);
        }
    }

    private static DataTemplate BuildAnnexureEntryTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        var cGrip = new FrameworkElementFactory(typeof(ColumnDefinition));
        cGrip.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        grid.AppendChild(cGrip);
        grid.AppendChild(c0);
        grid.AppendChild(c1);

        var grip = ListBoxDragReorderBehavior.BuildDragGripFactory();
        grip.SetValue(Grid.ColumnProperty, 0);
        grid.AppendChild(grip);

        var st = new FrameworkElementFactory(typeof(StackPanel));
        st.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        st.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 10, 2));
        st.SetValue(Grid.ColumnProperty, 1);

        var nameTxt = new FrameworkElementFactory(typeof(TextBlock));
        nameTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(AnnexureSourceEntry.DisplayName)));
        nameTxt.SetValue(TextBlock.FontSizeProperty, 12.1);
        nameTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        nameTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        st.AppendChild(nameTxt);

        var metaTxt = new FrameworkElementFactory(typeof(TextBlock));
        metaTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(AnnexureSourceEntry.MetaLine)));
        metaTxt.SetValue(TextBlock.FontSizeProperty, 10.6);
        metaTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        metaTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        st.AppendChild(metaTxt);
        grid.AppendChild(st);

        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        pill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        pill.SetValue(Border.PaddingProperty, new Thickness(7, 2, 7, 2));
        pill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        pill.SetValue(Grid.ColumnProperty, 2);

        var pillStyle = new Style(typeof(Border));
        pillStyle.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("KoraKagazSuccessSoftBgBrush")));
        pillStyle.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("KoraKagazSuccessSoftBorderBrush")));
        var dupTrig = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(AnnexureSourceEntry.HasActiveDuplicates)), Value = true };
        dupTrig.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("KoraKagazWarningSoftBgBrush")));
        dupTrig.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("KoraKagazWarningSoftBorderBrush")));
        pillStyle.Triggers.Add(dupTrig);
        pill.SetValue(FrameworkElement.StyleProperty, pillStyle);

        var badgeTxt = new FrameworkElementFactory(typeof(TextBlock));
        badgeTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(AnnexureSourceEntry.StatusBadge)));
        badgeTxt.SetValue(TextBlock.FontSizeProperty, 10.4);
        badgeTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        var txtStyle = new Style(typeof(TextBlock));
        txtStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("KoraKagazSuccessBrush")));
        var dupTxtTrig = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(AnnexureSourceEntry.HasActiveDuplicates)), Value = true };
        dupTxtTrig.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("KoraKagazWarningFgBrush")));
        txtStyle.Triggers.Add(dupTxtTrig);
        badgeTxt.SetValue(FrameworkElement.StyleProperty, txtStyle);
        pill.AppendChild(badgeTxt);
        grid.AppendChild(pill);

        return new DataTemplate { VisualTree = grid };
    }

    private void SyncModeControls()
    {
        bool isConsolidated = _rbOutConsolidated.IsChecked == true;
        _chkBookmarks.Visibility = isConsolidated ? Visibility.Visible : Visibility.Collapsed;
        _chkDividers.Visibility = isConsolidated ? Visibility.Visible : Visibility.Collapsed;
        _chkAutoNumber.Visibility = isConsolidated ? Visibility.Collapsed : Visibility.Visible;
        _chkMasterIndex.Visibility = isConsolidated ? Visibility.Collapsed : Visibility.Visible;
    }

    private AnnexureCompileOptions BuildOptions()
    {
        double cap = double.TryParse(_maxMbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0.2 ? v : 5.0;
        int minDpi = _dpiFloorCombo.SelectedIndex switch { 1 => 115, 2 => 180, _ => 150 };
        AnnexureOutputMode outMode = _rbOutSeparate.IsChecked == true
            ? AnnexureOutputMode.SeparateCleanedFiles
            : _rbOutZip.IsChecked == true
                ? AnnexureOutputMode.PortalCapZipBundles
                : AnnexureOutputMode.ConsolidatedPack;

        return new AnnexureCompileOptions(
            MaxPartSizeMb: cap,
            PackMode: _rbLossless.IsChecked == true ? AnnexurePackMode.LosslessOnly : AnnexurePackMode.QualityBalanced,
            MinReadableDpi: minDpi,
            RemoveDuplicates: _chkDedup.IsChecked == true,
            AddBookmarks: _chkBookmarks.IsChecked == true,
            InsertDividerPages: _chkDividers.IsChecked == true,
            AddBatesNumbers: _chkBates.IsChecked == true,
            BatesPrefix: _batesPrefixBox.Text.Trim(),
            OutputMode: outMode,
            AutoNumberSeparateFiles: _chkAutoNumber.IsChecked == true,
            GenerateMasterIndexPdf: _chkMasterIndex.IsChecked == true);
    }

    private void RefreshPreview()
    {
        int flagged = _entries.Sum(e => e.FlaggedDuplicateCount);
        _reviewDupsBtn.Content = $"Review Duplicates ({flagged})...";
        _reviewDupsBtn.IsEnabled = flagged > 0;

        if (_entries.Count == 0)
        {
            _previewBox.Text = "Add PDFs, scanned images, a folder, or a ZIP to see output file estimates and duplicate checks.";
            _compileBtn.IsEnabled = false;
            return;
        }
        AnnexurePlanComparison cmp = AnnexureCompilerService.EstimateComparison(_entries, BuildOptions());
        _previewBox.Text = cmp.SummaryText;
        _compileBtn.IsEnabled = true;
    }

    private void OpenDuplicateReview()
    {
        if (_entries.Sum(e => e.FlaggedDuplicateCount) == 0) return;
        var rev = new DuplicateReviewDialog([.. _entries]) { Owner = this };
        rev.ShowDialog();
        _listBox.Items.Refresh();
        RefreshPreview();
    }

    private async Task AddFilesAsync()
    {
        var d = new OpenFileDialog
        {
            Title = "Select Annexure PDFs, Images, or ZIP Archives",
            Multiselect = true,
            Filter = "Supported (*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.zip)|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.zip|All Files (*.*)|*.*"
        };
        DialogPathMemory.ApplyOpenDirectory(d);
        if (d.ShowDialog(this) != true) return;
        if (d.FileNames.Length > 0) DialogPathMemory.RememberOpenPath(d.FileNames[0]);
        await LoadPathsAsync(d.FileNames);
    }

    private async Task AddFolderOrZipAsync()
    {
        var d = new OpenFolderDialog { Title = "Select Folder of Annexures" };
        DialogPathMemory.ApplyOutputFolder(d);
        if (d.ShowDialog(this) != true) return;
        DialogPathMemory.RememberOpenPath(d.FolderName);
        await LoadPathsAsync([d.FolderName]);
    }

    private async Task LoadPathsAsync(IReadOnlyList<string> paths)
    {
        _compileBtn.IsEnabled = false;
        var prog = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });
        try
        {
            List<AnnexureSourceEntry> loaded = await AnnexureCompilerService.LoadAndScanSourcesAsync(paths, detectDuplicates: true, prog, _dlgCts.Token);
            if (_isClosed) return;
            foreach (AnnexureSourceEntry e in loaded) _entries.Add(e);
            AnnexureCompilerService.RecomputeDuplicates(_entries);
            _listBox.Items.Refresh();
            _statusText.Text = $"Loaded {_entries.Count} annexure(s).";
            RefreshPreview();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                _statusText.Text = $"Load failed: {ex.Message}";
                MessageBox.Show(this, $"Could not load annexures: {ex.Message}", "Annexure Compiler", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            if (!_isClosed) _compileBtn.IsEnabled = _entries.Count > 0;
        }
    }

    private void MoveSelected(int delta)
    {
        int idx = _listBox.SelectedIndex;
        int next = idx + delta;
        if (idx < 0 || next < 0 || next >= _entries.Count) return;
        _entries.Move(idx, next);
        AnnexureCompilerService.RecomputeDuplicates(_entries);
        _listBox.Items.Refresh();
        _listBox.SelectedIndex = next;
        RefreshPreview();
    }

    private void RemoveSelected()
    {
        int idx = _listBox.SelectedIndex;
        if (idx < 0 || idx >= _entries.Count) return;
        _entries.RemoveAt(idx);
        AnnexureCompilerService.RecomputeDuplicates(_entries);
        _listBox.Items.Refresh();
        RefreshPreview();
    }

    private async Task RunCompileAsync()
    {
        if (_entries.Count == 0) return;
        var folderDlg = new OpenFolderDialog { Title = "Choose Output Folder for Compiled Annexures" };
        DialogPathMemory.ApplyOutputFolder(folderDlg);
        if (folderDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberOutputFolder(folderDlg.FolderName);

        _compileBtn.IsEnabled = false;
        var prog = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });
        try
        {
            AnnexureCompileResult res = await AnnexureCompilerService.CompileAnnexuresAsync([.. _entries], BuildOptions(), folderDlg.FolderName, "Compiled_Annexures", prog, _dlgCts.Token);
            if (_isClosed) return;
            CompiledOutputFiles.Clear();
            CompiledOutputFiles.AddRange(res.OutputFiles);
            _statusText.Text = $"Done: {res.OutputFiles.Count} file(s), {res.FinalOutputPages} pages ({res.StrategySummary})";
            MessageBox.Show(this,
                $"Exported {res.FinalOutputPages} page(s) into {res.OutputFiles.Count} file(s):\n{string.Join("\n", res.OutputFiles.Select(Path.GetFileName))}\n\nDuplicates removed: {res.DuplicatesRemoved}\nStrategy: {res.StrategySummary}",
                "Annexure Compilation Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            if (!_isClosed) DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed) MessageBox.Show(this, $"Compilation failed: {ex.Message}", "Annexure Compiler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!_isClosed) _compileBtn.IsEnabled = _entries.Count > 0;
        }
    }
}
