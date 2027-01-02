using System.IO;

namespace KoraKagaz;

public enum BatchOperationKind
{
    CompressLossless,
    CompressBalanced150,
    AddWatermark,
    AddBatesFooter,
    DeskewNormalizeA4,
    OfflineOcr,
    AutoRedactPii,
    SanitizeMetadata,
    ConvertToPdfA2b,
    CompressSmallest,
    CompressBelowSize
}

public sealed record BatchRunOptions(
    BatchOperationKind Operation,
    string WatermarkText = "CONFIDENTIAL",
    string BatesPrefix = "ANNEX-",
    RedactionProfile? RedactProfile = null,
    double LimitMb = 2,
    IReadOnlyDictionary<string, string>? Passwords = null);

public sealed record BatchItemResult(string InputPath, string? OutputPath, bool Succeeded, string Note)
{
    /// <summary>The file was made, but not with everything in it. See <see cref="LeftOut"/>.</summary>
    internal IReadOnlyList<string> Missing { get; init; } = [];
}

public sealed record BatchRunSummary(int SucceededCount, int FailedCount, List<BatchItemResult> Items);

/// <summary>Headless multi-file PDF batch processor with per-file error isolation and cancellation.</summary>
public static class BatchProcessorService
{
    public static async Task<BatchRunSummary> RunBatchAsync(
        IReadOnlyList<string> inputPdfPaths,
        string outputFolder,
        BatchRunOptions options,
        IProgress<(int Done, int Total, string CurrentFile)>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputFolder);
        int total = inputPdfPaths.Count;
        var resultSlots = new BatchItemResult[total];
        var usedOutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int ok = 0, fail = 0, done = 0;
        int batesCursor = 1;

        string AllocateUniqueOutPath(string srcPath, string fileSuffix)
        {
            string stem = Path.GetFileNameWithoutExtension(srcPath);
            lock (usedOutPaths)
            {
                // Never over a file that is there already: it may be an earlier result, or even one of the originals
                string cand = Path.Combine(outputFolder, stem + fileSuffix + ".pdf");
                int n = 2;
                while (File.Exists(cand) || !usedOutPaths.Add(cand))
                    cand = Path.Combine(outputFolder, $"{stem}{fileSuffix}_{n++}.pdf");
                return cand;
            }
        }

        // Continuous Bates numbering must run strictly sequentially to preserve cross-file page numbering;
        // all other batch operations run with bounded parallelism while preserving exact output ordering.
        int maxWorkers = options.Operation == BatchOperationKind.AddBatesFooter || total <= 1
            ? 1
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

        string suffix = options.Operation switch
        {
            BatchOperationKind.CompressLossless => "_compressed",
            BatchOperationKind.CompressBalanced150 or BatchOperationKind.CompressSmallest or BatchOperationKind.CompressBelowSize => "_compressed",
            BatchOperationKind.AddWatermark => "_watermarked",
            BatchOperationKind.AddBatesFooter => "_bates",
            BatchOperationKind.DeskewNormalizeA4 => "_a4clean",
            BatchOperationKind.OfflineOcr => "_ocr",
            BatchOperationKind.AutoRedactPii => "_redacted",
            BatchOperationKind.SanitizeMetadata => "_sanitized",
            BatchOperationKind.ConvertToPdfA2b => "_PDFA2b",
            _ => "_processed"
        };

        async Task ProcessIndexAsync(int idx)
        {
            ct.ThrowIfCancellationRequested();
            string src = inputPdfPaths[idx];
            string fileName = Path.GetFileName(src);
            progress?.Report((Volatile.Read(ref done), total, fileName));

            using LeftOut.Listener missing = LeftOut.Listen();
            try
            {
                byte[] raw = await File.ReadAllBytesAsync(src, ct).ConfigureAwait(false);
                string? pwd = options.Passwords?.GetValueOrDefault(src);
                (raw, string note, bool signed) = await Task.Run(() => LookAt(raw, pwd, fileName), ct).ConfigureAwait(false);
                byte[] updated = options.Operation switch
                {
                    BatchOperationKind.CompressLossless => await Task.Run(() => PdfOperations.CompressLossless(raw, pwd, ct).Bytes, ct).ConfigureAwait(false),
                    BatchOperationKind.CompressBalanced150 => await Task.Run(() => PdfOperations.CompressSmart(raw, pwd, 150, 72, ct).Bytes, ct).ConfigureAwait(false),
                    BatchOperationKind.CompressSmallest => await Task.Run(() => PdfOperations.CompressSmart(raw, pwd, 110, 60, ct).Bytes, ct).ConfigureAwait(false),
                    BatchOperationKind.CompressBelowSize => await Task.Run(() => Below(raw, pwd, options.LimitMb * (PdfOperations.InspectPdfSecurity(raw, pwd).IsEncrypted ? 0.98 : 1), x => note += x, ct), ct).ConfigureAwait(false),
                    BatchOperationKind.AddWatermark => await Task.Run(() => PdfOperations.AddWatermark(raw, pwd, new WatermarkOptions(string.IsNullOrWhiteSpace(options.WatermarkText) ? "CONFIDENTIAL" : options.WatermarkText, [])), ct).ConfigureAwait(false),
                    BatchOperationKind.AddBatesFooter => await Task.Run(() =>
                    {
                        using var eng = PdfEngine.OpenBytes(raw, fileName, fileName, pwd);
                        int pgCount = eng.PageCount;
                        var hf = new HeaderFooterOptions("", "", "", "", "", "{bates}", [], BatesPrefix: string.IsNullOrWhiteSpace(options.BatesPrefix) ? "ANNEX-" : options.BatesPrefix, BatesStart: batesCursor, BatesDigits: 4);
                        byte[] stamped = PdfOperations.AddHeadersFootersOrBates(raw, pwd, hf);
                        batesCursor += pgCount;
                        return stamped;
                    }, ct).ConfigureAwait(false),
                    BatchOperationKind.DeskewNormalizeA4 => await Task.Run(() => PdfOperations.NormalizeAndDeskewPdf(raw, pwd, normalizeToA4: true, autoDeskewScans: true, enhanceScanContrast: false, ct: ct), ct).ConfigureAwait(false),
                    BatchOperationKind.OfflineOcr => await RunBatchOcrAsync(raw, pwd, fileName, ct).ConfigureAwait(false),
                    BatchOperationKind.AutoRedactPii => await RunBatchRedactAsync(raw, pwd, fileName, options.RedactProfile ?? RedactionProfileStore.BuiltInPresets[0], ct).ConfigureAwait(false) ?? [],
                    BatchOperationKind.SanitizeMetadata => await Task.Run(() => PdfOperations.SanitizeDocument(raw, pwd, stripMetadata: true, removeBookmarks: false, flattenAnnotations: false), ct).ConfigureAwait(false),
                    BatchOperationKind.ConvertToPdfA2b => await Task.Run(() => PdfArchivalService.ConvertToPdfA(raw, pwd, PdfAConformance.PdfA2b, flattenAnnotations: true, titleOverride: Path.GetFileNameWithoutExtension(src)), ct).ConfigureAwait(false),
                    _ => raw
                };

                if (options.Operation == BatchOperationKind.AutoRedactPii && updated.Length == 0)
                {
                    resultSlots[idx] = new BatchItemResult(src, null, false, "nothing private found, so there is nothing to redact");
                    Interlocked.Increment(ref fail);
                    return;
                }

                // What the original did not allow, the result must not allow either. PDF/A may not be protected at all
                if (options.Operation != BatchOperationKind.ConvertToPdfA2b && PdfOperations.InspectPdfSecurity(raw, pwd).IsEncrypted && !PdfOperations.InspectPdfSecurity(updated, pwd).IsEncrypted)
                {
                    byte[]? like = PdfProtectionCopy.Remember(raw, pwd);
                    updated = PdfProtectionCopy.Keep(updated, like, pwd, 0x0004u); // printing only, when the limits cannot be copied
                }
                if (signed) note += ", its signature is only valid in the original";
                string outPath = AllocateUniqueOutPath(src, suffix);
                PdfOperations.SaveAtomic(outPath, updated);
                Interlocked.Increment(ref ok);
                resultSlots[idx] = new BatchItemResult(src, outPath, true, $"{Size(new FileInfo(src).Length)} -> {Size(updated.Length)}{note}") { Missing = missing.Said };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref fail);
                AppLogger.Error("Batch", $"Batch {options.Operation} failed on {fileName}", ex);
                resultSlots[idx] = new BatchItemResult(src, null, false, ex.Plain());
            }
            finally
            {
                int completed = Interlocked.Increment(ref done);
                progress?.Report((completed, total, fileName));
            }
        }

        if (maxWorkers == 1)
        {
            for (int i = 0; i < total; i++)
                await ProcessIndexAsync(i).ConfigureAwait(false);
        }
        else
        {
            using var gate = new SemaphoreSlim(maxWorkers, maxWorkers);
            var tasks = new List<Task>(total);
            try
            {
                for (int i = 0; i < total; i++)
                {
                    int captured = i;
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    tasks.Add(Task.Run(async () =>
                    {
                        try { await ProcessIndexAsync(captured).ConfigureAwait(false); }
                        finally
                        {
                            try { gate.Release(); }
                            catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
                        }
                    }, CancellationToken.None));
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (tasks.Count > 0)
                {
                    try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                    catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
                    catch (Exception ex) { AppLogger.Warn("Batch", "Draining cancelled batch workers", ex.Message); }
                }
                throw;
            }
        }

        progress?.Report((total, total, "Completed"));
        AppLogger.Action("Batch", $"Completed {options.Operation}: {ok} succeeded, {fail} failed (workers={maxWorkers})");
        return new BatchRunSummary(ok, fail, resultSlots.ToList());
    }

    private static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} KB" : $"{bytes / 1048576.0:0.0} MB";

    /// <summary>Opens the file before anything is done with it. What cannot be read is rebuilt if possible, and otherwise named, never passed on as if it were done.</summary>
    private static (byte[] Pdf, string Note, bool Signed) LookAt(byte[] raw, string? password, string fileName)
    {
        if (raw.Length == 0) throw new InvalidDataException("The file is empty.");
        try
        {
            using PdfEngine e = PdfEngine.OpenBytes(raw, fileName, fileName, password);
            if (e.PageCount == 0) throw new InvalidDataException("The file has no pages.");
            // It opens although its inside is broken: rebuilt now, so that every step gets a sound file
            if (e.SignatureCount == 0 && QpdfNativeOptimizer.TryValidateStructure(raw, password, out _, out string? broken, out bool locked) && !locked && broken is not null
                && QpdfNativeOptimizer.TryRepair(raw, password, out int kept) is { } sound && kept >= e.PageCount) return (sound, $", was damaged, {Words.N(kept, "page")} rebuilt", false);
            return (raw, "", e.SignatureCount > 0);
        }
        catch (PdfPasswordRequiredException) { throw; }
        catch (Exception ex)
        {
            if (raw.AsSpan(0, Math.Min(raw.Length, 1024)).IndexOf("%PDF"u8) < 0)
                throw new InvalidDataException("This is not a PDF, although its name says so.", ex);
            if (QpdfNativeOptimizer.TryRepair(raw, password, out int pages) is { } repaired && pages > 0) return (repaired, $", was damaged, {Words.N(pages, "page")} rebuilt", false);
            throw new InvalidDataException("The file is damaged and could not be rebuilt.", ex);
        }
    }

    private static byte[] Below(byte[] raw, string? password, double limitMb, Action<string> say, CancellationToken ct)
    {
        TargetCompressResult r = PdfOperations.CompressToTargetSize(raw, password, (long)Math.Round(limitMb * 1024 * 1024), minReadableDpi: 96, allowRasterFallback: true, ct: ct);
        if (!r.MetTarget) say($", {limitMb:0.##} MB cannot be reached without making the text unreadable");
        return r.Bytes;
    }

    /// <summary>The files that ask for a password before they open.</summary>
    internal static List<string> Locked(IEnumerable<string> files)
    {
        var locked = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
        {
            try { using PdfEngine e = PdfEngine.OpenFile(f); }
            catch (PdfPasswordRequiredException) { locked.Add(f); }
            catch (Exception) { /* Reported with its reason when its turn comes */ }
        });
        return [.. files.Where(locked.Contains)];
    }

    /// <summary>All PDFs below a folder. A folder that may not be read is left out instead of stopping the rest.</summary>
    internal static IEnumerable<string> PdfsIn(string folder)
        => Directory.EnumerateFiles(folder, "*.pdf", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive }).OrderBy(f => f, NameOrder.AsInExplorer);

    private static async Task<byte[]> RunBatchOcrAsync(byte[] raw, string? pwd, string fileName, CancellationToken ct)
    {
        int pgCount;
        using (var eng = PdfEngine.OpenBytes(raw, fileName, fileName, pwd))
            pgCount = eng.PageCount;
        List<int> all = Enumerable.Range(0, pgCount).ToList();
        var (pdfOut, _) = await PdfOcrService.MakeSearchablePdfAsync(raw, pwd, all, skipPagesWithExistingText: true, languageTag: PdfOcrService.DefaultLanguageTag, ct: ct).ConfigureAwait(false);
        return pdfOut;
    }

    private static async Task<byte[]?> RunBatchRedactAsync(byte[] raw, string? pwd, string fileName, RedactionProfile profile, CancellationToken ct)
    {
        using var eng = PdfEngine.OpenBytes(raw, fileName, fileName, pwd);
        var failedOcrPages = new List<int>();
        var (candidates, _) = await PdfRedaction.ScanForPiiAsync(eng, profile.ToPiiScanOptions(), ct: ct, failedOcrPages: failedOcrPages).ConfigureAwait(false);
        if (failedOcrPages.Count > 0)
            throw new InvalidOperationException($"Reading the scan failed on page {string.Join(", ", failedOcrPages)} — redaction aborted to prevent PII leak.");
        var selected = candidates.Where(c => c.Selected).ToList();
        var regions = selected.SelectMany(c => c.Rects.Select(r => new RedactionRegion(c.PageIndex, r, c.Category))).ToList();
        if (regions.Count == 0) return null;
        var burnedTerms = selected.Where(c => c.Category != "QR Code").Select(c => c.MatchedText).ToList();
        byte[] burned = await Task.Run(() =>
        {
            byte[] b = PdfRedaction.ApplyPermanentRedactions(raw, pwd, regions, ct: ct, terms: burnedTerms);
            return PdfOperations.SanitizeDocument(b, pwd, stripMetadata: true, removeBookmarks: true, flattenAnnotations: false);
        }, ct).ConfigureAwait(false);
        List<string> leaks = await Task.Run(() => PdfRedaction.VerifyRedactedPdfLeaks(burned, pwd, burnedTerms), ct).ConfigureAwait(false);
        if (leaks.Count > 0)
            throw new InvalidOperationException($"Post-redaction leak check failed: {Words.N(leaks.Count, "term")} still extractable.");
        return burned;
    }
}
