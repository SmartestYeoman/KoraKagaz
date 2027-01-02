using System.Collections.Concurrent;
using System.Diagnostics;

namespace KoraKagaz;

/// <summary>
/// Cached per-page OCR &amp; normalized Redaction Bridge entry keyed by document SHA-256 content hash.
/// Eliminates OCR latency during Auto-Redact PII, live Redact Mode, and future AI Redaction Firewall queries.
/// </summary>
public sealed record IndexedOcrPage(
    int PageIndex,
    OcrPageResult Ocr,
    OcrBridgeDocument Bridge,
    PdfPageSize PageSize,
    bool IsHybrid,
    bool IsDigitalOnly,
    long ElapsedMs,
    DateTime IndexedUtc);

/// <summary>
/// Bounded, thread-safe background OCR &amp; PII pre-indexing service.
/// Runs low-priority incremental OCR outward from the user's active page (never starving UI rendering),
/// caches results by (ContentHash, PageIndex, LanguageTag) with LRU eviction, and cancels immediately on tab close.
/// </summary>
public static class DocumentOcrIndexService
{
    public const int DefaultMaxCachedPages = 120;
    public const int DefaultAutoPreIndexPageCap = 24;

    private static readonly object CacheSync = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, IndexedOcrPage Value)>> CacheMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, IndexedOcrPage Value)> CacheLru = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> ActiveDocJobs = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim BackgroundOcrGate = new(1, 1);

    private static int _maxCachedPages = DefaultMaxCachedPages;
    public static int MaxCachedPages
    {
        get => _maxCachedPages;
        set
        {
            _maxCachedPages = Math.Clamp(value, 16, 512);
            TrimCacheToBudget();
        }
    }

    /// <summary>When true, scanned/hybrid pages pre-index silently in the background. Default false so opening files never stalls low/mid devices (OCR runs on demand).</summary>
    public static bool BackgroundPreIndexEnabled { get; set; } = false;

    private static string MakeKey(string contentHash, int pageIndex, string? languageTag)
    {
        string effLang = string.IsNullOrWhiteSpace(languageTag) ? PdfOcrService.DefaultLanguageTag : languageTag.Trim();
        return $"{contentHash}|{pageIndex}|{effLang.ToLowerInvariant()}";
    }

    public static bool TryGetPage(string? contentHash, int pageIndex, string? languageTag, out IndexedOcrPage? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(contentHash)) return false;
        string key = MakeKey(contentHash, pageIndex, languageTag);
        lock (CacheSync)
        {
            if (CacheMap.TryGetValue(key, out var node))
            {
                CacheLru.Remove(node);
                CacheLru.AddFirst(node);
                entry = node.Value.Value;
                return true;
            }
        }
        return false;
    }

    public static void StorePage(string? contentHash, string? languageTag, IndexedOcrPage entry)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return;
        string key = MakeKey(contentHash, entry.PageIndex, languageTag);
        lock (CacheSync)
        {
            if (CacheMap.TryGetValue(key, out var existing))
            {
                CacheLru.Remove(existing);
                CacheMap.Remove(key);
            }
            var node = CacheLru.AddFirst((key, entry));
            CacheMap[key] = node;
            TrimCacheUnlocked();
        }
    }

    public static int GetCachedOcrPageCount(string? contentHash, string? languageTag = null)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return 0;
        string effLang = (string.IsNullOrWhiteSpace(languageTag) ? PdfOcrService.DefaultLanguageTag : languageTag.Trim()).ToLowerInvariant();
        string prefix = contentHash + "|";
        string suffix = "|" + effLang;
        int count = 0;
        lock (CacheSync)
        {
            foreach (var item in CacheLru)
            {
                if (item.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                    item.Key.EndsWith(suffix, StringComparison.Ordinal) &&
                    !item.Value.IsDigitalOnly &&
                    item.Value.Ocr.Words.Count > 0)
                {
                    count++;
                }
            }
        }
        return count;
    }

    public static int TotalCachedEntries
    {
        get { lock (CacheSync) return CacheMap.Count; }
    }

    public static void InvalidateDocument(string? contentHash)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return;
        CancelDocument(contentHash);
        string prefix = contentHash + "|";
        lock (CacheSync)
        {
            var node = CacheLru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    CacheMap.Remove(node.Value.Key);
                    CacheLru.Remove(node);
                }
                node = next;
            }
        }
    }

    public static void ClearAll()
    {
        CancelAll();
        lock (CacheSync)
        {
            CacheMap.Clear();
            CacheLru.Clear();
        }
    }

    public static void CancelDocument(string? contentHash)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return;
        if (ActiveDocJobs.TryRemove(contentHash, out CancellationTokenSource? cts))
        {
            try { cts.Cancel(); } catch (Exception) { /* Best-effort resource teardown */ }
            try { cts.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
    }

    public static void CancelAll()
    {
        foreach (string key in ActiveDocJobs.Keys.ToArray())
            CancelDocument(key);
    }

    /// <summary>
    /// Schedules low-priority outward-priority background OCR + Bridge pre-indexing for a document.
    /// Never blocks the UI thread; skips digital-only pages instantaneously; safe to call repeatedly.
    /// </summary>
    public static void SchedulePreIndex(PdfEngine? engine, int focusPageIndex = 0, bool forcePriority = false, string? languageTag = null)
    {
        if (engine is null || engine.PageCount <= 0)
            return;
        if (!BackgroundPreIndexEnabled && !forcePriority)
            return;
        if (MotionEffects.SuppressForAudit)
            return;

        string? cachedHash = engine.CachedContentHash;
        if (!forcePriority && !string.IsNullOrWhiteSpace(cachedHash) && ActiveDocJobs.ContainsKey(cachedHash))
            return;

        string effLang = string.IsNullOrWhiteSpace(languageTag) ? PdfOcrService.DefaultLanguageTag : languageTag;
        int totalPages = engine.PageCount;
        int pageCap = forcePriority ? Math.Min(totalPages, 60) : Math.Min(totalPages, DefaultAutoPreIndexPageCap);
        List<int> order = BuildOutwardPriorityOrder(totalPages, focusPageIndex, pageCap);

        // Compute ContentHash off the UI thread so opening large streamed PDFs stays <150 ms
        _ = Task.Run(async () =>
        {
            CancellationTokenSource? cts = null;
            string docHash = string.Empty;
            try
            {
                if (!forcePriority)
                    await Task.Delay(650).ConfigureAwait(false);

                docHash = engine.ContentHash;
                if (string.IsNullOrWhiteSpace(docHash))
                    return;

                if (!forcePriority && ActiveDocJobs.ContainsKey(docHash))
                    return;

                if (forcePriority)
                    CancelDocument(docHash);

                cts = new CancellationTokenSource();
                if (!ActiveDocJobs.TryAdd(docHash, cts))
                {
                    cts.Dispose();
                    cts = null;
                    return;
                }

                CancellationToken ct = cts.Token;

                foreach (int p in order)
                {
                    ct.ThrowIfCancellationRequested();
                    if (TryGetPage(docHash, p, effLang, out _))
                        continue;

                    await BackgroundOcrGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (TryGetPage(docHash, p, effLang, out _))
                            continue;

                        var sw = Stopwatch.StartNew();
                        PageTextLayout layout = engine.GetTextLayout(p);
                        PdfPageSize pageSize = engine.PageSizes[p];

                        bool needsFullOcr = layout.CharCount < 15 ||
                            (await TrueText.JudgeAsync(engine, p, engine.GetPageText(p), ct).ConfigureAwait(false)).NeedsOcrFallback;

                        if (needsFullOcr)
                        {
                            OcrPageResult ocr = await PdfOcrService.RecognizePageAsync(engine, p, effLang, dpi: 300, ct: ct).ConfigureAwait(false);
                            PageCoordMap map = engine.GetPageCoordMap(p, ocr.ImageWidth, ocr.ImageHeight, 0);
                            OcrBridgeDocument bridge = OcrRedactionBridge.Build(ocr, pageSize, map);
                            sw.Stop();
                            StorePage(docHash, effLang, new IndexedOcrPage(p, ocr, bridge, pageSize, IsHybrid: false, IsDigitalOnly: false, sw.ElapsedMilliseconds, DateTime.UtcNow));
                        }
                        else
                        {
                            List<PdfRect> untexted = PdfOcrService.FindUntextedImageRegions(engine, p, layout);
                            if (untexted.Count > 0)
                            {
                                OcrPageResult hybridOcr = await PdfOcrService.RecognizeImageRegionsAsync(engine, p, untexted, effLang, dpi: 300, ct: ct).ConfigureAwait(false);
                                PageCoordMap map = engine.GetPageCoordMap(p, hybridOcr.ImageWidth, hybridOcr.ImageHeight, 0);
                                OcrBridgeDocument bridge = OcrRedactionBridge.Build(hybridOcr, pageSize, map);
                                sw.Stop();
                                StorePage(docHash, effLang, new IndexedOcrPage(p, hybridOcr, bridge, pageSize, IsHybrid: true, IsDigitalOnly: false, sw.ElapsedMilliseconds, DateTime.UtcNow));
                            }
                            else
                            {
                                var emptyOcr = new OcrPageResult(p, string.Empty, [], 1, 1);
                                var emptyBridge = OcrRedactionBridge.Build(emptyOcr, pageSize, null);
                                sw.Stop();
                                StorePage(docHash, effLang, new IndexedOcrPage(p, emptyOcr, emptyBridge, pageSize, IsHybrid: false, IsDigitalOnly: true, sw.ElapsedMilliseconds, DateTime.UtcNow));
                            }
                        }
                    }
                    finally
                    {
                        try { BackgroundOcrGate.Release(); } catch (Exception) { /* Best-effort resource teardown */ }
                    }

                    if (!forcePriority)
                        await Task.Delay(60, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
            catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
            catch (Exception ex)
            {
                AppLogger.Warn("OCRIndex", "Background OCR pre-indexing paused", ex.Message);
            }
            finally
            {
                if (!string.IsNullOrEmpty(docHash) && ActiveDocJobs.TryGetValue(docHash, out var cur) && ReferenceEquals(cur, cts))
                    ActiveDocJobs.TryRemove(docHash, out _);
                if (cts is not null)
                    try { cts.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            }
        }, CancellationToken.None);
    }

    internal static List<int> BuildOutwardPriorityOrder(int totalPages, int focusPageIndex, int maxPages)
    {
        var order = new List<int>(Math.Min(totalPages, maxPages));
        if (totalPages <= 0 || maxPages <= 0) return order;
        int center = Math.Clamp(focusPageIndex, 0, totalPages - 1);
        order.Add(center);
        for (int delta = 1; order.Count < Math.Min(totalPages, maxPages); delta++)
        {
            if (center + delta < totalPages) order.Add(center + delta);
            if (order.Count >= maxPages) break;
            if (center - delta >= 0) order.Add(center - delta);
        }
        return order;
    }

    private static void TrimCacheToBudget()
    {
        lock (CacheSync) TrimCacheUnlocked();
    }

    private static void TrimCacheUnlocked()
    {
        while (CacheLru.Count > _maxCachedPages && CacheLru.Last is not null)
        {
            var oldest = CacheLru.Last;
            CacheMap.Remove(oldest.Value.Key);
            CacheLru.RemoveLast();
        }
    }
}
