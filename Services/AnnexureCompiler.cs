using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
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
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public enum AnnexurePackMode { QualityBalanced, LosslessOnly }

public sealed class AnnexureSourceEntry
{
    public required string DisplayName { get; init; }
    public required string SourcePath { get; init; }
    public required byte[] PdfBytes { get; init; }
    public required int PageCount { get; init; }
    public List<AnnexurePageFingerprint> Pages { get; } = [];
    public int DuplicatePageCount => Pages.Count(p => p.IsDuplicate);
    public string SummaryLine => DuplicatePageCount > 0
        ? $"{DisplayName}  ({PageCount} pg • {PdfBytes.Length / 1024.0:0.0} KB • {DuplicatePageCount} duplicate pg)"
        : $"{DisplayName}  ({PageCount} pg • {PdfBytes.Length / 1024.0:0.0} KB)";
    public override string ToString() => SummaryLine;
}

public sealed class AnnexurePageFingerprint
{
    public required int PageIndex { get; init; }
    public required ulong DHash { get; init; }
    public required string TextHash { get; init; }
    public required int CharCount { get; init; }
    public bool IsDuplicate { get; set; }
    public string? DuplicateOfLabel { get; set; }
}

public sealed record AnnexureCompileOptions(
    double MaxPartSizeMb = 5.0,
    AnnexurePackMode PackMode = AnnexurePackMode.QualityBalanced,
    int MinReadableDpi = 150,
    bool RemoveDuplicates = true,
    bool AddBookmarks = true,
    bool InsertDividerPages = false,
    bool AddBatesNumbers = false,
    string BatesPrefix = "ANNEX-");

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

    /// <summary>Computes a 64-bit perceptual difference hash (dhash) on a 9x8 grayscale downsample for duplicate voucher/page detection.</summary>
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

    public static int HammingDistance(ulong a, ulong b)
        => System.Numerics.BitOperations.PopCount(a ^ b);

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
        var seenPages = new List<(string Label, AnnexurePageFingerprint Fp)>();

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
                string textHash = "";
                int charCount = 0;

                if (detectDuplicates)
                {
                    await Task.Run(() =>
                    {
                        BitmapSource thumb = eng.RenderPage(p, 72, 96, 0, dpi: 72, forPrint: false, lcdText: false);
                        dhash = ComputeDHash(thumb);
                        string rawTxt = eng.GetPageText(p);
                        string norm = NormalizeTextForHash(rawTxt);
                        charCount = norm.Length;
                        if (charCount >= 16)
                            textHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)));
                    }, ct).ConfigureAwait(false);
                }

                var fp = new AnnexurePageFingerprint
                {
                    PageIndex = p,
                    DHash = dhash,
                    TextHash = textHash,
                    CharCount = charCount
                };

                if (detectDuplicates)
                {
                    foreach (var (prevLabel, prevFp) in seenPages)
                    {
                        bool hashMatch = HammingDistance(fp.DHash, prevFp.DHash) <= 5;
                        bool textMatch = fp.CharCount >= 20 && prevFp.CharCount >= 20 && fp.TextHash == prevFp.TextHash;
                        bool bothTextDifferent = fp.CharCount >= 24 && prevFp.CharCount >= 24 && fp.TextHash != prevFp.TextHash;

                        if (textMatch || (hashMatch && !bothTextDifferent))
                        {
                            fp.IsDuplicate = true;
                            fp.DuplicateOfLabel = prevLabel;
                            break;
                        }
                    }
                    if (!fp.IsDuplicate)
                        seenPages.Add(($"{title} (p.{p + 1})", fp));
                }

                entry.Pages.Add(fp);
            }

            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>Re-evaluates duplicate page flags across the current ordered entry list (call after multi-batch Add, Move, or Remove so removing an earlier file never leaves the sole remaining copy flagged as duplicate).</summary>
    public static void RecomputeDuplicates(IReadOnlyList<AnnexureSourceEntry> entries)
    {
        var seenPages = new List<(string Label, AnnexurePageFingerprint Fp)>();
        foreach (AnnexureSourceEntry entry in entries)
        {
            foreach (AnnexurePageFingerprint fp in entry.Pages)
            {
                fp.IsDuplicate = false;
                fp.DuplicateOfLabel = null;
                foreach (var (prevLabel, prevFp) in seenPages)
                {
                    bool hashMatch = HammingDistance(fp.DHash, prevFp.DHash) <= 5;
                    bool textMatch = fp.CharCount >= 20 && prevFp.CharCount >= 20 && fp.TextHash == prevFp.TextHash;
                    bool bothTextDifferent = fp.CharCount >= 24 && prevFp.CharCount >= 24 && fp.TextHash != prevFp.TextHash;
                    if (textMatch || (hashMatch && !bothTextDifferent))
                    {
                        fp.IsDuplicate = true;
                        fp.DuplicateOfLabel = prevLabel;
                        break;
                    }
                }
                if (!fp.IsDuplicate)
                    seenPages.Add(($"{entry.DisplayName} (p.{fp.PageIndex + 1})", fp));
            }
        }
    }

    public static AnnexurePlanComparison EstimateComparison(IReadOnlyList<AnnexureSourceEntry> entries, AnnexureCompileOptions opts)
    {
        int totalPages = entries.Sum(e => e.PageCount);
        int dupPages = opts.RemoveDuplicates ? entries.Sum(e => e.DuplicatePageCount) : 0;
        int dividers = opts.InsertDividerPages ? entries.Count : 0;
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

        string balDesc = targetDpi == 0
            ? $"Balanced: 1 file (~{FmtMb(estLossless)}) • 100% lossless vector"
            : $"Balanced: ~{balancedParts} file(s) (~{FmtMb(estBalanced)} total @ {targetDpi} DPI legibility floor)";
        string lossDesc = $"Lossless Only: ~{losslessParts} file(s) (~{FmtMb(estLossless)} total)";
        string dupDesc = dupPages > 0 ? $" • {dupPages} duplicate page(s) removed" : "";

        return new AnnexurePlanComparison(
            totalPages, dupPages, outPages, estLossless, losslessParts, estBalanced, balancedParts, targetDpi,
            $"{outPages} page(s){dupDesc}\n{balDesc}\n{lossDesc}");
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
        var sw = Stopwatch.StartNew();

        long maxBytes = Math.Max(256L * 1024, (long)(opts.MaxPartSizeMb * 1024.0 * 1024.0));
        int minReadableDpi = Math.Clamp(opts.MinReadableDpi, 125, 220);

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
            outDoc.Info.Creator = "KoraKagaz v2.1.0";

            foreach (AnnexureSourceEntry src in entries)
            {
                ct.ThrowIfCancellationRequested();
                totalInPages += src.PageCount;

                var keptPages = new List<int>();
                for (int p = 0; p < src.PageCount; p++)
                {
                    bool isDup = opts.RemoveDuplicates && p < src.Pages.Count && src.Pages[p].IsDuplicate;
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

        // Tier 1: Lossless optimization FIRST (0% quality loss)
        progress?.Report("Tier 1: Lossless vector optimization...");
        byte[] workingPdf = await Task.Run(() =>
        {
            CompressResult res = PdfOperations.CompressLossless(assembledPdf, null);
            return res.Bytes.Length < assembledPdf.Length ? res.Bytes : assembledPdf;
        }, ct).ConfigureAwait(false);

        int appliedDpi = 0;
        string strategy = "Tier 1: 100% Lossless Vector";

        // Tier 2: Legibility-Locked Quality-Balanced Optimization (never drops below opts.MinReadableDpi!)
        if (workingPdf.LongLength > maxBytes && opts.PackMode == AnnexurePackMode.QualityBalanced)
        {
            int[] dpiLadder = [.. new[] { 180, 150, minReadableDpi }.Where(d => d >= minReadableDpi).Distinct().OrderByDescending(d => d)];
            foreach (int dpi in dpiLadder)
            {
                ct.ThrowIfCancellationRequested();
                int q = dpi >= 175 ? 80 : dpi >= 150 ? 75 : 70;
                progress?.Report($"Tier 2: Legibility-locked optimization ({dpi} DPI, Q{q})...");
                CompressResult comp = await Task.Run(() => PdfOperations.CompressSmart(workingPdf, null, dpi, q, ct), ct).ConfigureAwait(false);
                if (comp.Bytes.LongLength < workingPdf.LongLength)
                {
                    workingPdf = comp.Bytes;
                    appliedDpi = dpi;
                    strategy = $"Tier 2: Legibility-Locked ({dpi} DPI, Q{q})";
                }
                if (workingPdf.LongLength <= maxBytes) break;
            }
        }

        // Tier 3: Balanced Minimal Split (only if readable output still exceeds cap)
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
            outDoc.Info.Creator = "KoraKagaz v2.1.0";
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

public sealed class AnnexureCompilerDialog : FluentWindow
{
    private readonly ObservableCollection<AnnexureSourceEntry> _entries = [];
    private readonly ListBox _listBox;
    private readonly TextBox _maxMbBox;
    private readonly RadioButton _rbBalanced;
    private readonly RadioButton _rbLossless;
    private readonly ComboBox _dpiFloorCombo;
    private readonly CheckBox _chkDedup;
    private readonly CheckBox _chkBookmarks;
    private readonly CheckBox _chkDividers;
    private readonly CheckBox _chkBates;
    private readonly TextBox _batesPrefixBox;
    private readonly TextBlock _previewBox;
    private readonly TextBlock _statusText;
    private readonly Button _compileBtn;
    private readonly CancellationTokenSource _dlgCts = new();
    private bool _isClosed;

    public List<string> CompiledOutputFiles { get; } = [];

    public AnnexureCompilerDialog(IReadOnlyList<string>? initialPaths = null)
    {
        Grid body = DialogChrome.CreateShell(this, "Annexure Compiler", 760, 610, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        Border annexBeta = DialogChrome.CreateBetaBadge(compact: false, margin: new Thickness(8, 0, 0, 0));
        DockPanel.SetDock(annexBeta, Dock.Right);
        topBar.Children.Add(annexBeta);
        var addFilesBtn = new Button { Content = "+ Add PDFs / Images...", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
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
        body.Children.Add(topBar);

        _listBox = new ListBox { ItemsSource = _entries, Margin = new Thickness(0, 0, 0, 10) };
        _listBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; RemoveSelected(); } };
        Grid.SetRow(_listBox, 1);
        body.Children.Add(_listBox);

        var optsStack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var capRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        capRow.Children.Add(new TextBlock { Text = "Portal Cap (MB):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 12.2 });
        _maxMbBox = new TextBox { Text = "5.0", Width = 62, Margin = new Thickness(0, 0, 8, 0) };
        _maxMbBox.TextChanged += (_, _) => RefreshPreview();
        capRow.Children.Add(_maxMbBox);

        foreach (string preset in new[] { "2", "5", "10", "20" })
        {
            string val = preset;
            var pb = new Button { Content = $"{val} MB", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 5, 0), FontSize = 11.5 };
            pb.Click += (_, _) => { _maxMbBox.Text = val + ".0"; RefreshPreview(); };
            capRow.Children.Add(pb);
        }

        capRow.Children.Add(new TextBlock { Text = "Legibility Floor:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0), FontSize = 12.2 });
        _dpiFloorCombo = new ComboBox { Width = 176 };
        _dpiFloorCombo.Items.Add("150 DPI (Balanced)");
        _dpiFloorCombo.Items.Add("135 DPI (Compact)");
        _dpiFloorCombo.Items.Add("180 DPI (High Crisp)");
        _dpiFloorCombo.SelectedIndex = 0;
        _dpiFloorCombo.SelectionChanged += (_, _) => RefreshPreview();
        capRow.Children.Add(_dpiFloorCombo);
        optsStack.Children.Add(capRow);

        var modeWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _rbBalanced = new RadioButton { Content = new TextBlock { Text = "Smart Quality-Balanced (Legibility floor + balanced split)", FontSize = 12.2 }, IsChecked = true, Margin = new Thickness(0, 0, 16, 4) };
        _rbLossless = new RadioButton { Content = new TextBlock { Text = "Lossless Only (100% vector, split more files if needed)", FontSize = 12.2 }, Margin = new Thickness(0, 0, 8, 4) };
        _rbBalanced.Checked += (_, _) => RefreshPreview();
        _rbLossless.Checked += (_, _) => RefreshPreview();
        modeWrap.Children.Add(_rbBalanced);
        modeWrap.Children.Add(_rbLossless);
        optsStack.Children.Add(modeWrap);

        var chkWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        _chkDedup = new CheckBox { Content = "Auto-remove duplicate pages (dhash)", IsChecked = true, Margin = new Thickness(0, 0, 14, 4), FontSize = 12 };
        _chkBookmarks = new CheckBox { Content = "Clickable TOC Bookmarks", IsChecked = true, Margin = new Thickness(0, 0, 14, 4), FontSize = 12 };
        _chkDividers = new CheckBox { Content = "Insert Section Dividers", IsChecked = false, Margin = new Thickness(0, 0, 14, 4), FontSize = 12 };
        _chkBates = new CheckBox { Content = "Bates Prefix:", IsChecked = false, Margin = new Thickness(0, 0, 6, 4), FontSize = 12 };
        _batesPrefixBox = new TextBox { Text = "ANNEX-", Width = 88, FontSize = 12 };
        _chkDedup.Click += (_, _) => RefreshPreview();
        _chkDividers.Click += (_, _) => RefreshPreview();
        chkWrap.Children.Add(_chkDedup);
        chkWrap.Children.Add(_chkBookmarks);
        chkWrap.Children.Add(_chkDividers);
        chkWrap.Children.Add(_chkBates);
        chkWrap.Children.Add(_batesPrefixBox);
        optsStack.Children.Add(chkWrap);
        Grid.SetRow(optsStack, 2);
        body.Children.Add(optsStack);

        var prevBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 10)
        };
        prevBorder.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        prevBorder.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _previewBox = new TextBlock
        {
            Text = "Add PDFs, scanned images, a folder, or a ZIP to see Balanced vs. Lossless size & part estimates.",
            FontSize = 12,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        };
        prevBorder.Child = _previewBox;
        Grid.SetRow(prevBorder, 3);
        body.Children.Add(prevBorder);

        var footer = new DockPanel();
        var btnStack = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        _compileBtn = new Button { Content = "Compile & Export...", Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _compileBtn.Click += async (_, _) => await RunCompileAsync();
        btnStack.Children.Add(cancelBtn);
        btnStack.Children.Add(_compileBtn);
        DockPanel.SetDock(btnStack, Dock.Right);
        _statusText = new TextBlock { Text = "Ready", Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        footer.Children.Add(btnStack);
        footer.Children.Add(_statusText);
        Grid.SetRow(footer, 4);
        body.Children.Add(footer);
        Closed += (_, _) => { _isClosed = true; _dlgCts.Cancel(); _dlgCts.Dispose(); };
        if (initialPaths is { Count: > 0 })
        {
            List<string> valid = initialPaths.Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p))).ToList();
            if (valid.Count > 0)
                Loaded += async (_, _) => await LoadPathsAsync(valid);
        }
    }

    private AnnexureCompileOptions BuildOptions()
    {
        double cap = double.TryParse(_maxMbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0.2 ? v : 5.0;
        int minDpi = _dpiFloorCombo.SelectedIndex switch { 1 => 135, 2 => 180, _ => 150 };
        return new AnnexureCompileOptions(
            MaxPartSizeMb: cap,
            PackMode: _rbLossless.IsChecked == true ? AnnexurePackMode.LosslessOnly : AnnexurePackMode.QualityBalanced,
            MinReadableDpi: minDpi,
            RemoveDuplicates: _chkDedup.IsChecked == true,
            AddBookmarks: _chkBookmarks.IsChecked == true,
            InsertDividerPages: _chkDividers.IsChecked == true,
            AddBatesNumbers: _chkBates.IsChecked == true,
            BatesPrefix: _batesPrefixBox.Text.Trim());
    }

    private void RefreshPreview()
    {
        if (_entries.Count == 0)
        {
            _previewBox.Text = "Add PDFs, scanned images, a folder, or a ZIP to see Balanced vs. Lossless size & part estimates.";
            _compileBtn.IsEnabled = false;
            return;
        }
        AnnexurePlanComparison cmp = AnnexureCompilerService.EstimateComparison(_entries, BuildOptions());
        _previewBox.Text = cmp.SummaryText;
        _compileBtn.IsEnabled = true;
    }

    private async Task AddFilesAsync()
    {
        var d = new OpenFileDialog
        {
            Title = "Select Annexure PDFs, Images, or ZIP Archives",
            Multiselect = true,
            Filter = "Supported (*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.zip)|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.zip|All Files (*.*)|*.*"
        };
        if (d.ShowDialog(this) != true) return;
        await LoadPathsAsync(d.FileNames);
    }

    private async Task AddFolderOrZipAsync()
    {
        var d = new OpenFolderDialog { Title = "Select Folder of Annexures" };
        if (d.ShowDialog(this) != true) return;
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
        if (folderDlg.ShowDialog(this) != true) return;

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
                $"Compiled {res.FinalOutputPages} page(s) into {res.OutputFiles.Count} file(s):\n{string.Join("\n", res.OutputFiles.Select(Path.GetFileName))}\n\nDuplicates removed: {res.DuplicatesRemoved}\nStrategy: {res.StrategySummary}",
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
