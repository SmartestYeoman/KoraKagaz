using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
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
    /// <summary>Pictures of pages. Not part of <see cref="All"/>: faces, signatures and handwriting cannot be covered automatically.</summary>
    ReadPictures = 1 << 5,
    AllReadOnly = ReadPages | Search | ExtractTables | Reconcile,
    All = ReadPages | Search | ExtractTables | Reconcile | StageRedactions
}

/// <summary>What the firewall masks. The user's own words are always masked, and so is any category not listed in <see cref="AiPrivacyFirewall.KindOf"/>.</summary>
[Flags]
public enum AiMaskKinds
{
    None = 0,
    Names = 1 << 0,
    GovernmentIds = 1 << 1,
    Bank = 1 << 2,
    Contact = 1 << 3,
    Addresses = 1 << 4,
    All = Names | GovernmentIds | Bank | Contact | Addresses
}

public sealed record AiAccessPolicy(
    bool AlwaysRedactForAi = true,
    bool AutoOcrScannedPages = true,
    string AllowedPageRange = "All",
    AiToolPermission AllowedTools = AiToolPermission.AllReadOnly,
    IReadOnlyList<string>? ExtraSensitiveKeywords = null,
    AiMaskKinds Mask = AiMaskKinds.All)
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
    string ExtraSensitiveKeywordsCsv = "",
    AiMaskKinds Mask = AiMaskKinds.All)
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
            ExtraSensitiveKeywords: kws,
            Mask: Mask);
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
        string ExtraSensitiveKeywordsCsv,
        AiMaskKinds? Mask = null); // absent in older files, which means everything

    public static string DefaultSettingsPath => AppDataPaths.GetPath("ai_settings.json");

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
                    ExtraSensitiveKeywordsCsv: dto.ExtraSensitiveKeywordsCsv ?? string.Empty,
                    Mask: dto.Mask ?? AiMaskKinds.All);
            }
            catch (Exception ex)
            {
                SafeFile.NotRead(path);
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
                settings.ExtraSensitiveKeywordsCsv ?? string.Empty,
                settings.Mask);

            SafeFile.WriteText(path, JsonSerializer.Serialize(dto, JsonOpts), new UTF8Encoding(false));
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
        catch (Exception ex)
        {
            AppLogger.Warn("AI", "Stored secret could not be decrypted for this Windows user; it must be entered again", ex.Message);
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
    /// <summary>File names often hold a client name or PAN, so the real one never leaves while the firewall is on.</summary>
    public string OutgoingDocumentName => AiPrivacyFirewall.SafeDocumentName(DocumentName, IsRedacted);
    private readonly AiAccessPolicy _policy;
    private readonly Dictionary<string, string> _originalToToken;
    private readonly Dictionary<string, int> _categoryCounters;
    private readonly Dictionary<string, string> _tokenToOriginal;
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
        int boilerplateLinesStripped = 0,
        AiAccessPolicy? policy = null,
        Dictionary<string, string>? originalToToken = null,
        Dictionary<string, int>? categoryCounters = null)
    {
        _policy = policy ?? new AiAccessPolicy(AlwaysRedactForAi: isRedacted);
        _originalToToken = originalToToken ?? new(StringComparer.Ordinal);
        _categoryCounters = categoryCounters ?? new(StringComparer.Ordinal);
        _tokenToOriginal = placeholderToOriginal;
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

    /// <summary>
    /// Masks text the user typed (a question, for example) with the same placeholders as the pages, including values that are
    /// only recognisable because the document labelled them somewhere.
    /// </summary>
    public string MaskOutgoing(string text)
    {
        if (!IsRedacted || string.IsNullOrEmpty(text)) return text ?? string.Empty;
        string known = AiPrivacyFirewall.MaskKnownOriginals(text, _tokenToOriginal, out _);
        return AiPrivacyFirewall.RedactTextWithTokenMap(known, _policy, _originalToToken, _tokenToOriginal, _categoryCounters).SanitizedText;
    }

    /// <summary>Private places in a text, with the placeholder each one has in this document.</summary>
    internal List<(int Start, int Length, string Token)> FindPrivate(string text)
    {
        if (!IsRedacted || string.IsNullOrEmpty(text)) return [];
        List<(int Start, int Length, string Token)> found = AiPrivacyFirewall.FindPrivateSpans(text, _policy, _originalToToken, _tokenToOriginal, _categoryCounters);
        found.AddRange(AiPrivacyFirewall.KnownOriginalSpans(text, _tokenToOriginal).Where(k => !found.Any(f => k.Start < f.Start + f.Length && f.Start < k.Start + k.Length)));
        return found;
    }

    /// <summary>
    /// Pages to send when the document does not fit: those sharing the rarest words with the question come first.
    /// Returns them in page order. When no page shares a word, the first pages that fit are used.
    /// </summary>
    public List<ProtectedPageText> SelectPagesFor(string maskedQuestion, int maxChars = 48_000)
    {
        int budget = Math.Max(256, maxChars) - 700;
        if (Pages.Sum(p => p.ContentForAi.Length + 60) <= budget) return Pages;

        var words = Regex.Matches(maskedQuestion, @"[\p{L}\p{M}\p{N}_]{3,}").Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var weight = words.ToDictionary(w => w, w =>
        {
            int n = Pages.Count(p => p.ContentForAi.Contains(w, StringComparison.OrdinalIgnoreCase));
            return n == 0 ? 0.0 : Math.Log(1.0 + (double)Pages.Count / n) - Math.Log(2.0) + 0.001;
        }, StringComparer.OrdinalIgnoreCase);

        var ranked = Pages
            .Select(p => (Page: p, Score: weight.Where(w => p.ContentForAi.Contains(w.Key, StringComparison.OrdinalIgnoreCase)).Sum(w => w.Value)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Page.PageIndex);
        var chosen = new List<ProtectedPageText>();
        int used = 0;
        foreach (var (page, _) in ranked)
        {
            int cost = page.ContentForAi.Length + 60;
            if (used + cost > budget && chosen.Count > 0) continue;
            chosen.Add(page);
            used += cost;
        }
        return chosen.OrderBy(p => p.PageIndex).ToList();
    }

    /// <summary>Splits the whole document into parts that each fit one request, so long files are read to the end.</summary>
    public List<List<ProtectedPageText>> SplitIntoParts(int maxChars = 48_000)
    {
        int budget = Math.Max(1_000, maxChars) - 700;
        var parts = new List<List<ProtectedPageText>>();
        var current = new List<ProtectedPageText>();
        int used = 0;
        foreach (ProtectedPageText page in Pages)
        {
            string rest = page.ContentForAi;
            do
            {
                string piece = rest;
                if (piece.Length + 60 > budget)
                {
                    int cut = rest.LastIndexOf('\n', budget - 61);
                    if (cut < budget / 2) cut = budget - 61;
                    piece = rest[..cut];
                }
                rest = rest[piece.Length..];
                int cost = piece.Length + 60;
                if (used + cost > budget && current.Count > 0)
                {
                    parts.Add(current);
                    current = [];
                    used = 0;
                }
                current.Add(page with { ContentForAi = piece });
                used += cost;
            }
            while (rest.Length > 0);
        }
        if (current.Count > 0) parts.Add(current);
        return parts;
    }

    public string BuildPromptContext(int maxChars = 48_000, IReadOnlyList<ProtectedPageText>? onlyPages = null)
    {
        IReadOnlyList<ProtectedPageText> source = onlyPages ?? Pages;
        int budget = Math.Max(256, maxChars);
        var sb = new StringBuilder(Math.Min(budget, OptimizedChars + 512));
        string fmtTag = UsedCompactMarkdown ? "CompactMarkdown" : "PlainText";
        string dedupTag = BoilerplateLinesStripped > 0 ? $", BoilerplateStripped={BoilerplateLinesStripped} lines" : string.Empty;
        sb.AppendLine($"Document: {OutgoingDocumentName} ({Words.N(Pages.Count, "permitted page")}, Format={fmtTag}, ~{EstimatedTokens} tok{dedupTag}, PrivacyFirewall={(IsRedacted ? $"ACTIVE — {TotalRedactedItems} PII redacted" : "BYPASSED BY USER")})");

        var omitted = new List<int>();
        bool truncated = false;
        const int footerReserve = 220;

        for (int i = 0; i < source.Count; i++)
        {
            ProtectedPageText p = source[i];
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
                ? $" Omitted pages: {string.Join(", ", omitted.Take(20))}{(omitted.Count > 20 ? $" (+{omitted.Count - 20} more)" : "")}."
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
public static partial class AiPrivacyFirewall
{
    private static readonly object CacheSync = new();
    private static readonly Dictionary<string, ExtractedAiPage> PageTextCache = new(StringComparer.Ordinal);
    private const int MaxCachedPageTexts = 240;

    /// <summary>Drops the text kept for one version of a document.</summary>
    internal static void Forget(string contentHash)
    {
        lock (CacheSync)
            foreach (string key in PageTextCache.Keys.Where(k => k.StartsWith(contentHash + "|", StringComparison.Ordinal)).ToList()) PageTextCache.Remove(key);
    }

    internal static int KeptPages(string contentHash)
    {
        lock (CacheSync) return PageTextCache.Keys.Count(k => k.StartsWith(contentHash + "|", StringComparison.Ordinal));
    }

    private sealed record ExtractedAiPage(
        string Text,
        bool UsedOcr,
        bool UsedMarkdown,
        string? ExtractionNote,
        int EmbeddedVisualCount,
        int RawDigitalChars,
        string? WholePageText = null,
        IReadOnlyList<string>? DoubtfulNumbers = null);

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
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            // Guessing here would send pages the user did not choose.
            throw new ArgumentException($"The page range '{spec}' could not be understood. Use 'All', 'Current' or for example '1-5, 8'.", ex);
        }
    }

    /// <summary>The name an AI may see: the real one only when the user switched the firewall off.</summary>
    public static string SafeDocumentName(string fileName, bool redacted) => redacted ? "document.pdf" : fileName;

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) ||
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark;

    /// <summary>
    /// Replaces every further mention of a value that was already recognised once. "Name: Asha Rao" is found by its label;
    /// a later bare "Asha Rao" is only found here. Whole words, any case, any spacing.
    /// </summary>
    public static string MaskKnownOriginals(string text, IReadOnlyDictionary<string, string> tokenToOriginal, out int replaced)
    {
        List<(int Start, int Length, string Token)> spans = KnownOriginalSpans(text, tokenToOriginal);
        replaced = spans.Count;
        return spans.Count == 0 ? text : ReplaceSpans(text, spans);
    }

    private static string ReplaceSpans(string text, List<(int Start, int Length, string Token)> spans)
    {
        var sb = new StringBuilder(text.Length);
        int pos = 0;
        foreach (var (start, length, token) in spans)
        {
            sb.Append(text, pos, start - pos).Append(token);
            pos = start + length;
        }
        return sb.Append(text, pos, text.Length - pos).ToString();
    }

    internal static List<(int Start, int Length, string Token)> KnownOriginalSpans(string text, IReadOnlyDictionary<string, string> tokenToOriginal)
    {
        var spans = new List<(int Start, int Length, string Token)>();
        if (string.IsNullOrEmpty(text) || tokenToOriginal.Count == 0) return spans;

        static int WordEnd(string s, int i) { while (i < s.Length && IsWordChar(s[i])) i++; return i; }

        var byFirstWord = new Dictionary<string, List<(string Original, string Token)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (token, original) in tokenToOriginal)
        {
            int start = 0;
            while (start < original.Length && !IsWordChar(original[start])) start++;
            string value = original[start..].TrimEnd();
            if (value.Length < 4) continue;
            string key = value[..WordEnd(value, 0)];
            if (!byFirstWord.TryGetValue(key, out var list)) byFirstWord[key] = list = [];
            list.Add((value, token));
        }
        foreach (var list in byFirstWord.Values) list.Sort((a, b) => b.Original.Length.CompareTo(a.Original.Length));

        static int MatchEnd(string s, int at, string value)
        {
            int i = at, v = 0;
            while (v < value.Length)
            {
                if (char.IsWhiteSpace(value[v]))
                {
                    if (i >= s.Length || !char.IsWhiteSpace(s[i])) return -1;
                    while (v < value.Length && char.IsWhiteSpace(value[v])) v++;
                    while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                    continue;
                }
                if (i >= s.Length || char.ToUpperInvariant(s[i]) != char.ToUpperInvariant(value[v])) return -1;
                i++;
                v++;
            }
            return i < s.Length && IsWordChar(s[i]) && IsWordChar(s[i - 1]) ? -1 : i;
        }

        int pos = 0;
        while (pos < text.Length)
        {
            if (!IsWordChar(text[pos])) { pos++; continue; }
            int end = WordEnd(text, pos);
            bool insideToken = pos > 0 && text[pos - 1] == '[' && PlaceholderRegex().IsMatch(text.AsSpan(pos - 1, Math.Min(40, text.Length - pos + 1)));
            int matchEnd = -1;
            string? tokenFor = null;
            if (!insideToken && byFirstWord.TryGetValue(text[pos..end], out var candidates))
            {
                foreach (var (original, token) in candidates)
                {
                    matchEnd = MatchEnd(text, pos, original);
                    if (matchEnd > 0) { tokenFor = token; break; }
                }
            }
            if (tokenFor is not null) spans.Add((pos, matchEnd - pos, tokenFor));
            pos = tokenFor is not null ? matchEnd : end;
        }
        return spans;
    }

    [GeneratedRegex(@"^\[[A-Z][A-Z0-9_]*_\d+\]")]
    private static partial Regex PlaceholderRegex();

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
        List<(int Start, int Length, string Token)> spans = FindPrivateSpans(rawText, policy, originalToToken, tokenToOriginal, categoryCounters);
        return (ReplaceSpans(rawText, spans), spans.Count);
    }

    /// <summary>The kind a category belongs to. Null means it is masked whatever the user switched off.</summary>
    internal static AiMaskKinds? KindOf(string category) => category switch
    {
        "Name" or "Entity" or "Declarant" or "Relative" => AiMaskKinds.Names,
        "Address" => AiMaskKinds.Addresses,
        "Email" or "Mobile" or "Phone" or "IP Addr" => AiMaskKinds.Contact,
        "Bank A/C" or "IFSC" or "UPI" or "Account ID" => AiMaskKinds.Bank,
        "PAN" or "TAN" or "GSTIN" or "Aadhaar" or "Passport" or "Voter ID" or "DL" or "DOB" or "UAN" or "EVC" or "UDYAM" or "CIN" or "LLPIN" or "DIN" or "DIN/Ref"
            or "ITBA DIN" or "CPC DIN" or "CBIC DIN" or "UDIN" or "URN" or "Challan CIN" or "Ack No." or "Post Track" => AiMaskKinds.GovernmentIds,
        _ => null
    };

    internal static List<(int Start, int Length, string Token)> FindPrivateSpans(
        string rawText,
        AiAccessPolicy policy,
        Dictionary<string, string> originalToToken,
        Dictionary<string, string> tokenToOriginal,
        Dictionary<string, int> categoryCounters)
    {
        bool Wanted(string category) => KindOf(category) is not AiMaskKinds kind || policy.Mask.HasFlag(kind);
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

        List<TextPiiMatch> matches = [.. PdfRedaction.ScanTextForPii(rawText, scanOpts, Wanted).Select(AiNameGuard.TrimToName)];
        // Names without a label. A stricter match already covering the spot wins, so an address is not cut in two.
        List<TextPiiMatch> names = policy.Mask.HasFlag(AiMaskKinds.Names) ? AiNameGuard.Find(rawText) : [];
        int strict = matches.Count;
        foreach (TextPiiMatch n in names)
            if (!matches.Take(strict).Any(m => n.Index < m.Index + m.Length && m.Index < n.Index + n.Length)) matches.Add(n);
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

        var spans = new List<(int Start, int Length, string Token)>(nonOverlap.Count);
        foreach (TextPiiMatch m in nonOverlap)
        {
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
            spans.Add((m.Index, m.Length, token));
        }
        return spans;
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
        if (explicitPageSubset is not null)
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
            // Added lines stand apart from their surroundings, so what is private on the page is looked up in its original order first.
            if (data.WholePageText is not null) RedactTextWithTokenMap(data.WholePageText, policy, originalToToken, tokenToOriginal, categoryCounters);
            (string safeText, int redCount) = RedactTextWithTokenMap(pageBodies[i], policy, originalToToken, tokenToOriginal, categoryCounters);
            pagesOut.Add(new ProtectedPageText(p, safeText, redCount, data.UsedOcr, data.UsedMarkdown, data.ExtractionNote, data.EmbeddedVisualCount));
        }

        // A person is recognisable by surname or first name alone, so those words get a placeholder of their own.
        if (policy.AlwaysRedactForAi)
        {
            bool UsedInLowerCase(string word) => pageBodies.Any(b => Regex.IsMatch(b, $@"(?<![\p{{L}}\p{{M}}]){Regex.Escape(word)}(?![\p{{L}}\p{{M}}])"));
            foreach (string full in tokenToOriginal.Where(t => t.Key.StartsWith("[NAME_", StringComparison.Ordinal)).Select(t => t.Value).ToList())
            {
                foreach (string part in AiNameGuard.PartsOf(full, UsedInLowerCase))
                {
                    string key = $"Name|{part.ToUpperInvariant()}";
                    if (originalToToken.ContainsKey(key)) continue;
                    int n = categoryCounters["NAME"] = categoryCounters.GetValueOrDefault("NAME") + 1;
                    originalToToken[key] = $"[NAME_{n}]";
                    tokenToOriginal[$"[NAME_{n}]"] = part;
                }
            }
        }

        // Second pass: a value labelled on one page is masked wherever else it appears, on earlier pages too.
        for (int i = 0; i < pagesOut.Count; i++)
        {
            string safeText = pagesOut[i].ContentForAi;
            int again = 0;
            if (policy.AlwaysRedactForAi) safeText = MaskKnownOriginals(safeText, tokenToOriginal, out again);
            if (extracted[i].Data.DoubtfulNumbers is { Count: > 0 } unsure) safeText = AiPageCheck.MarkUnsure(safeText, unsure);
            pagesOut[i] = pagesOut[i] with { ContentForAi = safeText, RedactedItemCount = pagesOut[i].RedactedItemCount + again };
            totalRedacted += pagesOut[i].RedactedItemCount;
            optChars += safeText.Length;
        }

        sw.Stop();
        AppLogger.Action("AIFirewall", $"Prepared {pagesOut.Count} page(s) for '{engine.FileName}' (md={useCompactMarkdown}, redacted={policy.AlwaysRedactForAi}, items={totalRedacted}, ocr={ocrd}, dedupLines={strippedLines}, ~{TextQualitySanitizer.EstimateTokenCount(optChars)} tok) in {sw.ElapsedMilliseconds}ms");
        return new AiFirewallSnapshot(engine.FileName, policy.AlwaysRedactForAi, pagesOut, totalRedacted, ocrd, tokenToOriginal, sw.ElapsedMilliseconds, useCompactMarkdown, rawChars, optChars, strippedLines, policy, originalToToken, categoryCounters);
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
        TextQualityReport quality = autoOcr ? await TrueText.JudgeAsync(engine, pageIndex, digitalRaw, ct).ConfigureAwait(false) : TextQualitySanitizer.EvaluateTextQuality(digitalRaw);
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
        List<string> doubtful = [];

        if (useCompactMarkdown)
        {
            try
            {
                List<PageBlock> blocks = await PdfConverterService.AnalyzePageStructureAsync(engine, pageIndex, useOcrForScanned: autoOcr, ct,
                    onOcr: read => doubtful.AddRange(OcrNumberCheck.Check(read).Select(d => d.Word.Text))).ConfigureAwait(false);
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
            if (visualCount > 0 && !combined.Contains("[Embedded Visual", StringComparison.Ordinal))
            {
                string dimNote = string.IsNullOrWhiteSpace(visualSummary) ? string.Empty : $" ({visualSummary})";
                combined = (combined + $"\n> [Embedded Visual: {Words.N(visualCount, "picture")}{dimNote}]").Trim();
            }
            finalContent = combined;
        }

        // Every number of the page must arrive. Text that came from OCR has nothing to be compared with.
        string? wholePage = null;
        if (!usedOcr && !quality.NeedsOcrFallback)
        {
            string plain = TextQualitySanitizer.SanitizeForConsumption(digitalRaw, healLineHyphens: true);
            finalContent = AiPageCheck.AddMissing(plain, finalContent, out int addedLines);
            if (addedLines > 0) wholePage = plain;
        }

        finalContent = await Task.Run(() => WithFilledFields(engine, pageIndex, finalContent), ct).ConfigureAwait(false);

        var result = new ExtractedAiPage(finalContent, usedOcr, actuallyMarkdown, note, visualCount, digitalRaw.Length, wholePage, doubtful);
        lock (CacheSync)
        {
            if (PageTextCache.Count >= MaxCachedPageTexts)
                PageTextCache.Clear();
            PageTextCache[cacheKey] = result;
        }
        return result;
    }

    private static readonly ConditionalWeakTable<PdfEngine, ILookup<int, PdfFormFieldInfo>> FieldsOf = [];

    /// <summary>What was typed into a form is seen on the page but is no part of its text. Added before anything is masked. Comments are not sent.</summary>
    private static string WithFilledFields(PdfEngine engine, int page, string content)
    {
        if (!engine.HasInteractiveForm) return content;
        var lines = new List<string>();
        foreach (PdfFormFieldInfo f in FieldsOf.GetValue(engine, static e => e.ReadFormFields().ToLookup(f => f.PageIndex))[page])
        {
            string label = string.IsNullOrWhiteSpace(f.Tooltip) ? f.Name : f.Tooltip;
            if (f.Kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton)
            {
                if (f.IsChecked) lines.Add($"- {label}: ticked{(f.ExportValue is "" or "Yes" or "On" or "Off" ? "" : $" ({f.ExportValue})")}");
            }
            else if ((f.Kind is PdfFormFieldKind.Text or PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox) && !string.IsNullOrWhiteSpace(f.Value))
                lines.Add($"- {label}: {Regex.Replace(f.Value.Trim(), @"\s+", " ")}");
        }
        return lines.Count == 0 ? content : $"{content}\n\nFilled in on this page:\n{string.Join('\n', lines)}";
    }

    private static string NormalizeCategoryTag(string category)
    {
        string up = Regex.Replace((category ?? "PII").ToUpperInvariant(), @"[^A-Z0-9]+", "_").Trim('_');
        return string.IsNullOrEmpty(up) ? "PII" : up;
    }
}
