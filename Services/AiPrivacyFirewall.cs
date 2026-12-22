using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KoraKagaz;

public enum AiProviderKind
{
    Disabled = 0,
    LocalOllama = 1,
    OpenAiCompatible = 2,
    Gemini = 3,
    McpOnly = 4
}

[Flags]
public enum AiToolPermission
{
    None = 0,
    ReadPages = 1 << 0,
    Search = 1 << 1,
    ExtractTables = 1 << 2,
    Reconcile = 1 << 3,
    StageRedactions = 1 << 4,
    AllReadOnly = ReadPages | Search | ExtractTables | Reconcile,
    All = ReadPages | Search | ExtractTables | Reconcile | StageRedactions
}

public sealed record AiAccessPolicy(
    bool AlwaysRedactForAi = true,
    bool AutoOcrScannedPages = true,
    string AllowedPageRange = "All",
    AiToolPermission AllowedTools = AiToolPermission.AllReadOnly,
    IReadOnlyList<string>? ExtraSensitiveKeywords = null)
{
    public bool HasTool(AiToolPermission perm) => (AllowedTools & perm) == perm;
}

public sealed record AiConnectionSettings(
    AiProviderKind Provider = AiProviderKind.Disabled,
    string EndpointUrl = "http://127.0.0.1:11434/v1/chat/completions",
    string ModelName = "llama3.1",
    string ApiKeyPlain = "",
    bool AlwaysRedactDefault = true,
    string DefaultPageScope = "All",
    AiToolPermission DefaultAllowedTools = AiToolPermission.AllReadOnly,
    bool McpHttpEnabled = false,
    int McpHttpPort = 47832,
    string ExtraSensitiveKeywordsCsv = "")
{
    public bool IsAiModelConfigured => Provider switch
    {
        AiProviderKind.LocalOllama => !string.IsNullOrWhiteSpace(EndpointUrl) && !string.IsNullOrWhiteSpace(ModelName),
        AiProviderKind.OpenAiCompatible => !string.IsNullOrWhiteSpace(EndpointUrl) && !string.IsNullOrWhiteSpace(ModelName) && !string.IsNullOrWhiteSpace(ApiKeyPlain),
        AiProviderKind.Gemini => !string.IsNullOrWhiteSpace(ModelName) && !string.IsNullOrWhiteSpace(ApiKeyPlain),
        _ => false
    };

    public bool IsLoopbackEndpoint
    {
        get
        {
            if (Provider == AiProviderKind.Disabled || Provider == AiProviderKind.McpOnly) return true;
            if (Provider == AiProviderKind.Gemini) return false;
            return Uri.TryCreate(EndpointUrl, UriKind.Absolute, out Uri? u) && u.IsLoopback;
        }
    }

    public AiAccessPolicy BuildPolicy(bool? redactOverride = null, string? pageScopeOverride = null)
    {
        var kws = (ExtraSensitiveKeywordsCsv ?? string.Empty)
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length >= 2)
            .ToList();
        return new AiAccessPolicy(
            AlwaysRedactForAi: redactOverride ?? AlwaysRedactDefault,
            AutoOcrScannedPages: true,
            AllowedPageRange: string.IsNullOrWhiteSpace(pageScopeOverride) ? DefaultPageScope : pageScopeOverride.Trim(),
            AllowedTools: DefaultAllowedTools,
            ExtraSensitiveKeywords: kws);
    }

    public string StatusLabel => Provider switch
    {
        AiProviderKind.Disabled => "Offline (AI Disabled)",
        AiProviderKind.McpOnly => McpHttpEnabled ? $"MCP Local (:{McpHttpPort})" : "MCP Only (Stopped)",
        AiProviderKind.LocalOllama => IsAiModelConfigured ? $"Ollama: {ModelName}" : "Ollama (Configure)",
        AiProviderKind.OpenAiCompatible => IsAiModelConfigured ? $"API: {ModelName}" : "API (Add Key)",
        AiProviderKind.Gemini => IsAiModelConfigured ? $"Gemini: {ModelName}" : "Gemini (Add Key)",
        _ => "Offline"
    };
}

/// <summary>
/// Persists AI/MCP settings under %LocalAppData%\KoraKagaz\ai_settings.json with API keys
/// encrypted using Windows DPAPI (CurrentUser scope — zero plaintext secrets on disk).
/// </summary>
public static class AiConfigStore
{
    private static readonly object Sync = new();
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("KoraKagaz.AiConfig.v1");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed record PersistedAiConfig(
        AiProviderKind Provider,
        string EndpointUrl,
        string ModelName,
        string ProtectedApiKeyB64,
        bool AlwaysRedactDefault,
        string DefaultPageScope,
        int DefaultAllowedTools,
        bool McpHttpEnabled,
        int McpHttpPort,
        string ExtraSensitiveKeywordsCsv);

    public static string DefaultSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoraKagaz", "ai_settings.json");

    public static AiConnectionSettings Load(string? customPath = null)
    {
        string path = customPath ?? DefaultSettingsPath;
        lock (Sync)
        {
            try
            {
                if (!File.Exists(path)) return new AiConnectionSettings();
                string json = File.ReadAllText(path, Encoding.UTF8);
                PersistedAiConfig? dto = JsonSerializer.Deserialize<PersistedAiConfig>(json);
                if (dto is null) return new AiConnectionSettings();
                string key = UnprotectSecret(dto.ProtectedApiKeyB64);
                return new AiConnectionSettings(
                    Provider: dto.Provider,
                    EndpointUrl: string.IsNullOrWhiteSpace(dto.EndpointUrl) ? "http://127.0.0.1:11434/v1/chat/completions" : dto.EndpointUrl,
                    ModelName: string.IsNullOrWhiteSpace(dto.ModelName) ? "llama3.1" : dto.ModelName,
                    ApiKeyPlain: key,
                    AlwaysRedactDefault: dto.AlwaysRedactDefault,
                    DefaultPageScope: string.IsNullOrWhiteSpace(dto.DefaultPageScope) ? "All" : dto.DefaultPageScope,
                    DefaultAllowedTools: (AiToolPermission)dto.DefaultAllowedTools,
                    McpHttpEnabled: dto.McpHttpEnabled,
                    McpHttpPort: Math.Clamp(dto.McpHttpPort, 1024, 65535),
                    ExtraSensitiveKeywordsCsv: dto.ExtraSensitiveKeywordsCsv ?? string.Empty);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("AI", "Failed to load AI config; defaulting to Offline", ex.Message);
                return new AiConnectionSettings();
            }
        }
    }

    public static void Save(AiConnectionSettings settings, string? customPath = null)
    {
        string path = customPath ?? DefaultSettingsPath;
        lock (Sync)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new PersistedAiConfig(
                settings.Provider,
                settings.EndpointUrl ?? string.Empty,
                settings.ModelName ?? string.Empty,
                ProtectSecret(settings.ApiKeyPlain),
                settings.AlwaysRedactDefault,
                settings.DefaultPageScope ?? "All",
                (int)settings.DefaultAllowedTools,
                settings.McpHttpEnabled,
                Math.Clamp(settings.McpHttpPort, 1024, 65535),
                settings.ExtraSensitiveKeywordsCsv ?? string.Empty);

            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(dto, JsonOpts), new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ }
            }
        }
    }

    internal static string ProtectSecret(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        byte[] raw = Encoding.UTF8.GetBytes(plain);
        byte[] enc = ProtectedData.Protect(raw, DpapiEntropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(enc);
    }

    internal static string UnprotectSecret(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return string.Empty;
        try
        {
            byte[] enc = Convert.FromBase64String(b64);
            byte[] raw = ProtectedData.Unprotect(enc, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch
        {
            return string.Empty;
        }
    }
}

public sealed record ProtectedPageText(
    int PageIndex,
    string ContentForAi,
    int RedactedItemCount,
    bool UsedOcr,
    bool UsedMarkdown = true,
    string? ExtractionNote = null,
    int EmbeddedVisualCount = 0);

/// <summary>
/// Dual-view privacy snapshot: the user always sees the original unredacted PDF on screen, while AI/MCP
/// receives only the token-optimized, sanitized placeholder-mapped Markdown/text for the user-approved page subset.
/// </summary>
public sealed class AiFirewallSnapshot
{
    public string DocumentName { get; }
    public bool IsRedacted { get; }
    public List<ProtectedPageText> Pages { get; }
    public int TotalRedactedItems { get; }
    public int PagesOcrd { get; }
    public IReadOnlyDictionary<string, string> PlaceholderToOriginal { get; }
    public long ElapsedMs { get; }
    public bool UsedCompactMarkdown { get; }
    public int RawCharsBeforeOptimization { get; }
    public int OptimizedChars { get; }
    public int EstimatedTokens { get; }
    public int BoilerplateLinesStripped { get; }
    public bool LastBuildWasTruncated { get; private set; }
    public List<int> LastBuildOmittedPages { get; private set; } = [];

    internal AiFirewallSnapshot(
        string documentName,
        bool isRedacted,
        List<ProtectedPageText> pages,
        int totalRedactedItems,
        int pagesOcrd,
        Dictionary<string, string> placeholderToOriginal,
        long elapsedMs,
        bool usedCompactMarkdown = true,
        int rawCharsBeforeOptimization = 0,
        int optimizedChars = 0,
        int boilerplateLinesStripped = 0)
    {
        DocumentName = documentName;
        IsRedacted = isRedacted;
        Pages = pages;
        TotalRedactedItems = totalRedactedItems;
        PagesOcrd = pagesOcrd;
        PlaceholderToOriginal = placeholderToOriginal;
        ElapsedMs = elapsedMs;
        UsedCompactMarkdown = usedCompactMarkdown;
        RawCharsBeforeOptimization = rawCharsBeforeOptimization;
        OptimizedChars = optimizedChars > 0 ? optimizedChars : pages.Sum(p => p.ContentForAi.Length);
        EstimatedTokens = TextQualitySanitizer.EstimateTokenCount(OptimizedChars);
        BoilerplateLinesStripped = boilerplateLinesStripped;
    }

    public string BuildPromptContext(int maxChars = 48_000)
    {
        int budget = Math.Max(256, maxChars);
        var sb = new StringBuilder(Math.Min(budget, OptimizedChars + 512));
        string fmtTag = UsedCompactMarkdown ? "CompactMarkdown" : "PlainText";
        string dedupTag = BoilerplateLinesStripped > 0 ? $", BoilerplateStripped={BoilerplateLinesStripped} lines" : string.Empty;
        sb.AppendLine($"Document: {DocumentName} ({Pages.Count} permitted page(s), Format={fmtTag}, ~{EstimatedTokens} tok{dedupTag}, PrivacyFirewall={(IsRedacted ? $"ACTIVE — {TotalRedactedItems} PII redacted" : "BYPASSED BY USER")})");

        var omitted = new List<int>();
        bool truncated = false;
        const int footerReserve = 220;

        for (int i = 0; i < Pages.Count; i++)
        {
            ProtectedPageText p = Pages[i];
            if (truncated)
            {
                omitted.Add(p.PageIndex + 1);
                continue;
            }

            string noteSuffix = !string.IsNullOrWhiteSpace(p.ExtractionNote) ? $" ({p.ExtractionNote})" : string.Empty;
            string header = $"\n--- [Page {p.PageIndex + 1}]{noteSuffix} ---\n";
            int effectiveLimit = Math.Max(header.Length + 64, budget - footerReserve);

            if (sb.Length + header.Length >= effectiveLimit)
            {
                truncated = true;
                omitted.Add(p.PageIndex + 1);
                continue;
            }

            sb.Append(header);
            int remaining = effectiveLimit - sb.Length;
            if (p.ContentForAi.Length <= remaining)
            {
                sb.AppendLine(p.ContentForAi);
            }
            else
            {
                sb.AppendLine(p.ContentForAi[..Math.Max(0, remaining)].TrimEnd());
                sb.AppendLine($"[...Page {p.PageIndex + 1} truncated at context budget...]");
                truncated = true;
            }
        }

        LastBuildWasTruncated = truncated;
        LastBuildOmittedPages = omitted;

        if (truncated)
        {
            string omitNote = omitted.Count > 0
                ? $" Omitted page(s): {string.Join(", ", omitted.Take(20))}{(omitted.Count > 20 ? $" (+{omitted.Count - 20} more)" : "")}."
                : string.Empty;
            sb.AppendLine($"\n[CONTEXT BUDGET NOTICE: Stopped at {budget:N0} chars (~{TextQualitySanitizer.EstimateTokenCount(sb.Length)} tokens).{omitNote} Request specific ranges via read_pages(pages=\"...\") or narrow AI Scope to inspect remaining pages with zero data loss.]");
        }

        return sb.ToString();
    }

    /// <summary>Restores placeholders locally on the user's screen if desired without ever sending originals to the AI.</summary>
    public string RestorePlaceholdersLocally(string aiResponse)
    {
        if (string.IsNullOrEmpty(aiResponse) || PlaceholderToOriginal.Count == 0) return aiResponse;
        string result = aiResponse;
        foreach (var kv in PlaceholderToOriginal)
            result = result.Replace(kv.Key, kv.Value, StringComparison.Ordinal);
        return result;
    }
}

/// <summary>
/// Real-time Redaction Proxy sitting between KoraKagaz documents and any AI model / MCP client.
/// Reuses Phase B1 DocumentOcrIndexService + OcrRedactionBridge for near-instant latency on scanned PDFs.
/// </summary>
public static class AiPrivacyFirewall
{
    private static readonly object CacheSync = new();
    private static readonly Dictionary<string, ExtractedAiPage> PageTextCache = new(StringComparer.Ordinal);
    private const int MaxCachedPageTexts = 240;

    private sealed record ExtractedAiPage(
        string Text,
        bool UsedOcr,
        bool UsedMarkdown,
        string? ExtractionNote,
        int EmbeddedVisualCount,
        int RawDigitalChars);

    public static List<int> ResolveAllowedPages(int totalPages, string? rangeSpec, int currentPageIndex = 0)
    {
        if (totalPages <= 0) return [];
        string spec = (rangeSpec ?? "All").Trim();
        if (spec.Equals("Current", StringComparison.OrdinalIgnoreCase))
            return [Math.Clamp(currentPageIndex, 0, totalPages - 1)];
        if (string.IsNullOrEmpty(spec) || spec.Equals("All", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, totalPages).ToList();
        try
        {
            return PdfOperations.ParsePageRanges(spec, totalPages);
        }
        catch
        {
            return [Math.Clamp(currentPageIndex, 0, totalPages - 1)];
        }
    }

    public static void ClearCache()
    {
        lock (CacheSync) PageTextCache.Clear();
    }

    /// <summary>Redacts raw text with deterministic reversible tokens ([PAN_1], [EMAIL_1], [NAME_1], etc.) using the full KoraKagaz PII engine.</summary>
    public static (string SanitizedText, int RedactedCount) RedactTextWithTokenMap(
        string rawText,
        AiAccessPolicy policy,
        Dictionary<string, string> originalToToken,
        Dictionary<string, string> tokenToOriginal,
        Dictionary<string, int> categoryCounters)
    {
        if (string.IsNullOrEmpty(rawText) || !policy.AlwaysRedactForAi)
            return (rawText ?? string.Empty, 0);

        var scanOpts = new PiiScanOptions(
            Pan: true,
            Aadhaar: true,
            Gstin: true,
            Mobile: true,
            Email: true,
            Ifsc: true,
            DinCin: true,
            CustomKeywords: policy.ExtraSensitiveKeywords ?? [],
            Tan: true,
            BankPassport: true,
            AutoOcrScannedPages: false,
            ClientNamesAddresses: true,
            RedactQrCodes: false);

        List<TextPiiMatch> matches = PdfRedaction.ScanTextForPii(rawText, scanOpts);
        if (matches.Count == 0)
            return (rawText, 0);

        matches.Sort((a, b) =>
        {
            int c = a.Index.CompareTo(b.Index);
            return c != 0 ? c : b.Length.CompareTo(a.Length);
        });

        var nonOverlap = new List<TextPiiMatch>(matches.Count);
        int cursor = -1;
        foreach (TextPiiMatch m in matches)
        {
            if (m.Index < cursor || m.Index < 0 || m.Index + m.Length > rawText.Length || m.Length <= 0)
                continue;
            nonOverlap.Add(m);
            cursor = m.Index + m.Length;
        }

        var sb = new StringBuilder(rawText.Length);
        int pos = 0;
        foreach (TextPiiMatch m in nonOverlap)
        {
            if (m.Index > pos)
                sb.Append(rawText, pos, m.Index - pos);
            string orig = rawText.Substring(m.Index, m.Length).Trim();
            string lookupKey = $"{m.Category}|{orig.ToUpperInvariant()}";
            if (!originalToToken.TryGetValue(lookupKey, out string? token))
            {
                string tag = NormalizeCategoryTag(m.Category);
                int nextN = categoryCounters.GetValueOrDefault(tag, 0) + 1;
                categoryCounters[tag] = nextN;
                token = $"[{tag}_{nextN}]";
                originalToToken[lookupKey] = token;
                tokenToOriginal[token] = orig;
            }
            sb.Append(token);
            pos = m.Index + m.Length;
        }
        if (pos < rawText.Length)
            sb.Append(rawText, pos, rawText.Length - pos);

        return (sb.ToString(), nonOverlap.Count);
    }

    public static async Task<AiFirewallSnapshot> BuildProtectedContextAsync(
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex = 0,
        IReadOnlyList<int>? explicitPageSubset = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool useCompactMarkdown = true)
    {
        var sw = Stopwatch.StartNew();
        List<int> allowed = ResolveAllowedPages(engine.PageCount, policy.AllowedPageRange, currentPageIndex);
        if (explicitPageSubset is { Count: > 0 })
        {
            var allowSet = new HashSet<int>(allowed);
            allowed = explicitPageSubset.Where(p => allowSet.Contains(p)).Distinct().OrderBy(p => p).ToList();
        }

        var extracted = new List<(int PageIndex, ExtractedAiPage Data)>(allowed.Count);
        int ocrd = 0;
        int rawChars = 0;

        for (int idx = 0; idx < allowed.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int p = allowed[idx];
            if (allowed.Count > 3)
                progress?.Report($"Privacy Firewall: preparing page {p + 1} ({idx + 1}/{allowed.Count})...");

            ExtractedAiPage data = await ExtractPageContentFastAsync(engine, p, policy.AutoOcrScannedPages, useCompactMarkdown, ct).ConfigureAwait(false);
            if (data.UsedOcr) ocrd++;
            rawChars += Math.Max(data.RawDigitalChars, data.Text.Length);
            extracted.Add((p, data));
        }

        List<string> pageBodies = extracted.Select(x => x.Data.Text).ToList();
        int strippedLines = 0;
        if (useCompactMarkdown && pageBodies.Count >= 3)
            (pageBodies, strippedLines) = TextQualitySanitizer.StripRepeatedHeaderFooterLines(pageBodies);

        var originalToToken = new Dictionary<string, string>(StringComparer.Ordinal);
        var tokenToOriginal = new Dictionary<string, string>(StringComparer.Ordinal);
        var categoryCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        var pagesOut = new List<ProtectedPageText>(allowed.Count);
        int totalRedacted = 0;
        int optChars = 0;

        for (int i = 0; i < extracted.Count; i++)
        {
            var (p, data) = extracted[i];
            (string safeText, int redCount) = RedactTextWithTokenMap(pageBodies[i], policy, originalToToken, tokenToOriginal, categoryCounters);
            totalRedacted += redCount;
            optChars += safeText.Length;
            pagesOut.Add(new ProtectedPageText(p, safeText, redCount, data.UsedOcr, data.UsedMarkdown, data.ExtractionNote, data.EmbeddedVisualCount));
        }

        sw.Stop();
        AppLogger.Action("AIFirewall", $"Prepared {pagesOut.Count} page(s) for '{engine.FileName}' (md={useCompactMarkdown}, redacted={policy.AlwaysRedactForAi}, items={totalRedacted}, ocr={ocrd}, dedupLines={strippedLines}, ~{TextQualitySanitizer.EstimateTokenCount(optChars)} tok) in {sw.ElapsedMilliseconds}ms");
        return new AiFirewallSnapshot(engine.FileName, policy.AlwaysRedactForAi, pagesOut, totalRedacted, ocrd, tokenToOriginal, sw.ElapsedMilliseconds, useCompactMarkdown, rawChars, optChars, strippedLines);
    }

    private static async Task<ExtractedAiPage> ExtractPageContentFastAsync(PdfEngine engine, int pageIndex, bool autoOcr, bool useCompactMarkdown, CancellationToken ct)
    {
        string cacheKey = $"{engine.ContentHash}|{pageIndex}|{autoOcr}|{(useCompactMarkdown ? "md" : "raw")}";
        lock (CacheSync)
        {
            if (PageTextCache.TryGetValue(cacheKey, out ExtractedAiPage? cached))
                return cached;
        }

        string digitalRaw = await Task.Run(() => engine.GetPageText(pageIndex) ?? string.Empty, ct).ConfigureAwait(false);
        TextQualityReport quality = TextQualitySanitizer.EvaluateTextQuality(digitalRaw);
        bool usedOcr = false;
        string? note = null;
        int visualCount = 0;
        string? visualSummary = null;

        List<PageEmbeddedImage> imgs = await Task.Run(() =>
        {
            try { return engine.GetPageEmbeddedImages(pageIndex, skipFullPageBackdrop: !quality.NeedsOcrFallback); }
            catch (Exception ex) { AppLogger.Warn("AIFirewall", $"Embedded image probe skipped on p.{pageIndex + 1}", ex.Message); return new List<PageEmbeddedImage>(); }
        }, ct).ConfigureAwait(false);

        if (imgs.Count > 0)
        {
            visualCount = imgs.Count;
            var dims = imgs.Take(3).Select(im => $"{Math.Max(1, (int)Math.Round(im.Right - im.Left))}x{Math.Max(1, (int)Math.Round(im.Top - im.Bottom))}pt");
            visualSummary = string.Join(", ", dims) + (imgs.Count > 3 ? $" +{imgs.Count - 3} more" : string.Empty);
        }

        string finalContent = string.Empty;
        bool actuallyMarkdown = false;

        if (useCompactMarkdown)
        {
            try
            {
                List<PageBlock> blocks = await PdfConverterService.AnalyzePageStructureAsync(engine, pageIndex, useOcrForScanned: autoOcr, ct).ConfigureAwait(false);
                if (blocks.Count > 0 || visualCount > 0)
                {
                    if (autoOcr && quality.NeedsOcrFallback)
                    {
                        usedOcr = true;
                        note = $"OCR fallback: {quality.Reason}";
                    }
                    finalContent = PdfConverterService.RenderPageBlocksToCompactMarkdown(
                        engine.PageSizes[pageIndex], blocks, 10.5, visualCount, visualSummary, pageIndex + 1);
                    actuallyMarkdown = true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn("AIFirewall", $"Compact Markdown fallback to sanitized text on p.{pageIndex + 1}", ex.Message);
            }
        }

        if (string.IsNullOrWhiteSpace(finalContent))
        {
            string combined = TextQualitySanitizer.SanitizeForConsumption(digitalRaw, healLineHyphens: true);
            if (autoOcr)
            {
                if (DocumentOcrIndexService.TryGetPage(engine.ContentHash, pageIndex, PdfOcrService.DefaultLanguageTag, out IndexedOcrPage? idxPage) && idxPage is not null &&
                    (!quality.NeedsOcrFallback || !idxPage.IsDigitalOnly))
                {
                    if (!idxPage.IsDigitalOnly && !string.IsNullOrWhiteSpace(idxPage.Ocr.FullText))
                    {
                        usedOcr = true;
                        string ocrClean = TextQualitySanitizer.SanitizeForConsumption(idxPage.Bridge.SpaceText, healLineHyphens: true);
                        combined = quality.NeedsOcrFallback ? ocrClean : (combined + "\n" + ocrClean).Trim();
                        note ??= quality.NeedsOcrFallback ? $"OCR fallback: {quality.Reason}" : "Hybrid OCR";
                    }
                }
                else if (quality.NeedsOcrFallback)
                {
                    OcrPageResult ocr = await PdfOcrService.RecognizePageAsync(engine, pageIndex, PdfOcrService.DefaultLanguageTag, dpi: 300, ct: ct).ConfigureAwait(false);
                    if (ocr.Words.Count > 0)
                    {
                        PageCoordMap map = engine.GetPageCoordMap(pageIndex, ocr.ImageWidth, ocr.ImageHeight, 0);
                        OcrBridgeDocument br = OcrRedactionBridge.Build(ocr, engine.PageSizes[pageIndex], map);
                        DocumentOcrIndexService.StorePage(engine.ContentHash, PdfOcrService.DefaultLanguageTag,
                            new IndexedOcrPage(pageIndex, ocr, br, engine.PageSizes[pageIndex], IsHybrid: false, IsDigitalOnly: false, 0, DateTime.UtcNow));
                        combined = TextQualitySanitizer.SanitizeForConsumption(br.SpaceText, healLineHyphens: true);
                        usedOcr = true;
                        note = $"OCR fallback: {quality.Reason}";
                    }
                }
            }
            if (visualCount > 0 && !combined.Contains("[Embedded Visual on p.", StringComparison.Ordinal))
            {
                string dimNote = string.IsNullOrWhiteSpace(visualSummary) ? string.Empty : $" ({visualSummary})";
                combined = (combined + $"\n> [Embedded Visual on p.{pageIndex + 1}: {visualCount} figure/photo object(s){dimNote}]").Trim();
            }
            finalContent = combined;
        }

        var result = new ExtractedAiPage(finalContent, usedOcr, actuallyMarkdown, note, visualCount, digitalRaw.Length);
        lock (CacheSync)
        {
            if (PageTextCache.Count >= MaxCachedPageTexts)
                PageTextCache.Clear();
            PageTextCache[cacheKey] = result;
        }
        return result;
    }

    private static string NormalizeCategoryTag(string category)
    {
        string up = Regex.Replace((category ?? "PII").ToUpperInvariant(), @"[^A-Z0-9]+", "_").Trim('_');
        return string.IsNullOrEmpty(up) ? "PII" : up;
    }
}
