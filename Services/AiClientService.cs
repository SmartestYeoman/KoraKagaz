using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace KoraKagaz;

public sealed record AiChatRequest(
    string SystemPrompt,
    string UserPrompt,
    double Temperature = 0.2);

public sealed record AiFeatureResult(
    string ResponseText,
    List<int> CitedPages,
    int RedactedPiiCount,
    bool WasRedacted,
    long ElapsedMs,
    int EstimatedTokens = 0,
    bool WasTruncated = false,
    int OmittedPageCount = 0,
    int PagesOcrd = 0);

/// <summary>
/// Strictly opt-in AI provider client &amp; AI-only feature suite.
/// Never initiates network requests unless the user explicitly configures a provider.
/// Enforces StrictOfflineRevocation (blocks cloud calls while still allowing local 127.0.0.1 Ollama).
/// </summary>
public static partial class AiClientService
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>Offline test hook used strictly by automated QA tests to verify all AI features with zero network calls.</summary>
    internal static Func<AiChatRequest, CancellationToken, Task<string>>? TestTransportOverride { get; set; }

    [GeneratedRegex(@"\[(?:p\.?|page\s*)(\d{1,4})\]|\bPage\s+(\d{1,4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex PageCitationRegex();

    public static bool CanExecuteAi(AiConnectionSettings settings, out string blockReason)
    {
        if (TestTransportOverride is not null)
        {
            blockReason = string.Empty;
            return true;
        }
        if (settings.Provider == AiProviderKind.Disabled || settings.Provider == AiProviderKind.McpOnly)
        {
            blockReason = "No AI model is connected. Click 'Configure AI & MCP...' to connect Local Ollama, an OpenAI-compatible endpoint, or Gemini.";
            return false;
        }
        if (!settings.IsAiModelConfigured)
        {
            blockReason = "AI provider configuration is incomplete (check Endpoint, Model Name, and API Key).";
            return false;
        }
        if (PdfSignatureService.StrictOfflineRevocation && !settings.IsLoopbackEndpoint)
        {
            blockReason = "Strict Air-Gapped Offline Mode is enabled — cloud AI endpoints are blocked (local 127.0.0.1 Ollama is still permitted).";
            return false;
        }
        blockReason = string.Empty;
        return true;
    }

    public static async Task<string> CompleteAsync(AiConnectionSettings settings, AiChatRequest request, CancellationToken ct = default)
    {
        if (TestTransportOverride is not null)
            return await TestTransportOverride(request, ct).ConfigureAwait(false);

        if (!CanExecuteAi(settings, out string reason))
            throw new InvalidOperationException(reason);

        if (settings.Provider == AiProviderKind.Gemini)
            return await CallGeminiAsync(settings, request, ct).ConfigureAwait(false);

        return await CallOpenAiCompatibleAsync(settings, request, ct).ConfigureAwait(false);
    }

    private static async Task<string> CallOpenAiCompatibleAsync(AiConnectionSettings settings, AiChatRequest req, CancellationToken ct)
    {
        string url = settings.EndpointUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidOperationException("AI endpoint must use https:// (or http://localhost / http://127.0.0.1 for local Ollama).");

        var payload = new JsonObject
        {
            ["model"] = settings.ModelName.Trim(),
            ["temperature"] = req.Temperature,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = req.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = req.UserPrompt })
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, uri);
        httpReq.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(settings.ApiKeyPlain))
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKeyPlain.Trim());

        using HttpResponseMessage resp = await SharedHttp.SendAsync(httpReq, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"AI endpoint returned HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");

        JsonNode? parsed = JsonNode.Parse(body);
        string? content = parsed?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("AI response contained no message content.");
        return content.Trim();
    }

    private static async Task<string> CallGeminiAsync(AiConnectionSettings settings, AiChatRequest req, CancellationToken ct)
    {
        string model = Uri.EscapeDataString(settings.ModelName.Trim());
        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";

        var payload = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = req.SystemPrompt })
            },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = req.UserPrompt })
            }),
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = req.Temperature
            }
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, url);
        httpReq.Headers.TryAddWithoutValidation("x-goog-api-key", settings.ApiKeyPlain.Trim());
        httpReq.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage resp = await SharedHttp.SendAsync(httpReq, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Gemini API returned HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");

        JsonNode? parsed = JsonNode.Parse(body);
        string? text = parsed?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Gemini response contained no text.");
        return text.Trim();
    }

    // =======================================================================
    // AI-Only Features (Strictly Protected by AiPrivacyFirewall)
    // =======================================================================

    public static async Task<AiFeatureResult> AskDocumentAsync(
        AiConnectionSettings settings,
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex,
        string userQuestion,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, currentPageIndex, null, progress, ct).ConfigureAwait(false);
        progress?.Report("Querying connected AI model...");
        const string sys =
            "You are KoraKagaz AI Document Assistant. Answer strictly based on the provided PDF text. " +
            "Always cite page numbers using [p.N] format (e.g. [p.1], [p.3]). Preserve any redacted placeholders like [PAN_1] verbatim. Be concise and accurate.";
        string ctx = snap.BuildPromptContext();
        string prompt = $"{ctx}\n\nUser Question: {userQuestion}";
        string answer = await CompleteAsync(settings, new AiChatRequest(sys, prompt, 0.15), ct).ConfigureAwait(false);
        sw.Stop();
        return new AiFeatureResult(answer, ExtractCitedPages(answer, engine.PageCount), snap.TotalRedactedItems, snap.IsRedacted, sw.ElapsedMilliseconds, snap.EstimatedTokens, snap.LastBuildWasTruncated, snap.LastBuildOmittedPages.Count, snap.PagesOcrd);
    }

    public static async Task<AiFeatureResult> TranslateDocumentAsync(
        AiConnectionSettings settings,
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex,
        string targetLanguage,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, currentPageIndex, null, progress, ct).ConfigureAwait(false);
        progress?.Report($"Translating to {targetLanguage}...");
        string sys =
            $"Translate the provided document into {targetLanguage} using clean Markdown (preserve headings #, bullet lists, tables |col|, numbers, dates, and redacted placeholders like [PAN_1] exactly). Include [p.N] markers for each page.";
        string ctx = snap.BuildPromptContext();
        string translated = await CompleteAsync(settings, new AiChatRequest(sys, ctx, 0.1), ct).ConfigureAwait(false);
        sw.Stop();
        return new AiFeatureResult(translated, ExtractCitedPages(translated, engine.PageCount), snap.TotalRedactedItems, snap.IsRedacted, sw.ElapsedMilliseconds, snap.EstimatedTokens, snap.LastBuildWasTruncated, snap.LastBuildOmittedPages.Count, snap.PagesOcrd);
    }

    public static async Task<AiFeatureResult> AuditRedFlagsAsync(
        AiConnectionSettings settings,
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, currentPageIndex, null, progress, ct).ConfigureAwait(false);
        progress?.Report("Running AI Red-Flag & Clause Audit...");
        const string sys =
            "Audit the document for risks, inconsistencies, missing annexures/references, deadline/penalty clauses, conflicting dates or totals, and required action items. " +
            "Return bullet points grouped by severity (High / Medium / Action Items) and cite exact page numbers using [p.N].";
        string ctx = snap.BuildPromptContext();
        string report = await CompleteAsync(settings, new AiChatRequest(sys, ctx, 0.15), ct).ConfigureAwait(false);
        sw.Stop();
        return new AiFeatureResult(report, ExtractCitedPages(report, engine.PageCount), snap.TotalRedactedItems, snap.IsRedacted, sw.ElapsedMilliseconds, snap.EstimatedTokens, snap.LastBuildWasTruncated, snap.LastBuildOmittedPages.Count, snap.PagesOcrd);
    }

    public static async Task<(int RowsExtracted, int RedactedCount)> ExtractStructuredToExcelAsync(
        AiConnectionSettings settings,
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex,
        IReadOnlyList<string> columns,
        string outputXlsxPath,
        bool restorePlaceholdersInLocalExcel = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (columns.Count == 0) throw new ArgumentException("Specify at least one column name.");
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, currentPageIndex, null, progress, ct).ConfigureAwait(false);
        progress?.Report("Extracting structured rows via AI...");

        string colCsv = string.Join(", ", columns);
        string sys =
            $"Extract every matching record from the document into a STRICT JSON array of objects with exact keys: [{colCsv}]. " +
            "Return ONLY valid JSON (no markdown fences, no commentary). Preserve placeholders like [PAN_1] verbatim.";
        string rawJson = await CompleteAsync(settings, new AiChatRequest(sys, snap.BuildPromptContext(), 0.05), ct).ConfigureAwait(false);
        string cleanedJson = ExtractJsonArraySubstring(rawJson);

        JsonArray arr = JsonNode.Parse(cleanedJson) as JsonArray
            ?? throw new InvalidOperationException("AI did not return a valid JSON array of records.");

        var rows = new List<List<string>>(arr.Count);
        foreach (JsonNode? item in arr)
        {
            if (item is not JsonObject obj) continue;
            var row = new List<string>(columns.Count);
            foreach (string col in columns)
            {
                string val = obj[col]?.ToString() ?? string.Empty;
                if (restorePlaceholdersInLocalExcel && snap.IsRedacted)
                    val = snap.RestorePlaceholdersLocally(val);
                row.Add(val);
            }
            rows.Add(row);
        }

        WriteStructuredExcel(outputXlsxPath, columns, rows);
        return (rows.Count, snap.TotalRedactedItems);
    }

    public static async Task<(List<string> SuggestedTerms, int AlreadyRedactedCount)> SuggestContextRedactionsAsync(
        AiConnectionSettings settings,
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, currentPageIndex, null, progress, ct).ConfigureAwait(false);
        progress?.Report("Scanning for indirect sensitive terms via AI...");
        const string sys =
            "Identify any remaining indirect confidential or identifying terms in this already-redacted text (such as proprietary pricing, client nicknames, account aliases, internal deal codenames, or specific street addresses). " +
            "Return ONLY a JSON array of exact short string phrases from the text to stage for redaction (empty array [] if none). Do not return placeholder tokens like [PAN_1].";
        string raw = await CompleteAsync(settings, new AiChatRequest(sys, snap.BuildPromptContext(), 0.1), ct).ConfigureAwait(false);
        string jsonArr = ExtractJsonArraySubstring(raw);

        var terms = new List<string>();
        if (JsonNode.Parse(jsonArr) is JsonArray arr)
        {
            foreach (JsonNode? n in arr)
            {
                string t = n?.GetValue<string>()?.Trim() ?? string.Empty;
                if (t.Length >= 3 && !(t.StartsWith('[') && t.EndsWith(']')))
                    terms.Add(t);
            }
        }
        return (terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), snap.TotalRedactedItems);
    }

    internal static List<int> ExtractCitedPages(string text, int maxPages)
    {
        var list = new List<int>();
        if (string.IsNullOrEmpty(text) || maxPages <= 0) return list;
        foreach (Match m in PageCitationRegex().Matches(text))
        {
            string digits = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pg) && pg >= 1 && pg <= maxPages && !list.Contains(pg))
                list.Add(pg);
        }
        return list;
    }

    private static string ExtractJsonArraySubstring(string raw)
    {
        int start = raw.IndexOf('[');
        int end = raw.LastIndexOf(']');
        if (start >= 0 && end > start)
            return raw[start..(end + 1)];
        return "[]";
    }

    private static void WriteStructuredExcel(string outputXlsxPath, IReadOnlyList<string> headers, List<List<string>> rows)
    {
        string? dir = Path.GetDirectoryName(outputXlsxPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{outputXlsxPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (SpreadsheetDocument doc = SpreadsheetDocument.Create(tmp, SpreadsheetDocumentType.Workbook))
            {
                WorkbookPart wbPart = doc.AddWorkbookPart();
                var wb = new S.Workbook();
                var sheets = new S.Sheets();
                wb.Append(sheets);
                wbPart.Workbook = wb;

                WorksheetPart wsPart = wbPart.AddNewPart<WorksheetPart>();
                var sd = new S.SheetData();

                static S.Cell MakeStr(int c, uint r, string v) => new()
                {
                    CellReference = $"{(char)('A' + Math.Min(25, c))}{r}",
                    DataType = S.CellValues.InlineString,
                    InlineString = new S.InlineString(new S.Text(v ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve })
                };

                var hdrRow = new S.Row { RowIndex = 1U };
                for (int c = 0; c < headers.Count; c++) hdrRow.Append(MakeStr(c, 1U, headers[c]));
                sd.Append(hdrRow);

                uint rNum = 2U;
                foreach (var row in rows)
                {
                    var sr = new S.Row { RowIndex = rNum };
                    for (int c = 0; c < headers.Count; c++)
                    {
                        string val = c < row.Count ? row[c] : string.Empty;
                        if (ReconciliationService.TryParseAmount(val, out decimal dec) && !val.Contains('-'))
                        {
                            sr.Append(new S.Cell
                            {
                                CellReference = $"{(char)('A' + Math.Min(25, c))}{rNum}",
                                CellValue = new S.CellValue(((double)dec).ToString("G17", CultureInfo.InvariantCulture))
                            });
                        }
                        else
                        {
                            sr.Append(MakeStr(c, rNum, val));
                        }
                    }
                    sd.Append(sr);
                    rNum++;
                }

                wsPart.Worksheet = new S.Worksheet(sd);
                wsPart.Worksheet.Save();
                sheets.Append(new S.Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = 1U, Name = "AI_Extracted" });
                wb.Save();
            }
            File.Move(tmp, outputXlsxPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ }
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
