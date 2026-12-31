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
    int PagesOcrd = 0)
{
    public int PagesRead { get; init; }
    public int PagesPermitted { get; init; }
    /// <summary>Pages the answer cites although the model never received them.</summary>
    public List<int> UnsupportedCitations { get; init; } = [];
    public bool AnswerWasCutOff { get; init; }

    /// <summary>What the reader must know before trusting the answer; empty when there is nothing to say.</summary>
    public string Caveats
    {
        get
        {
            var notes = new List<string>();
            if (PagesRead < PagesPermitted) notes.Add($"Read {PagesRead} of {PagesPermitted} pages. The answer may miss what is on the others.");
            if (UnsupportedCitations.Count > 0) notes.Add($"Cites page {string.Join(", ", UnsupportedCitations.Take(10))}, which the AI was not given. Do not rely on it.");
            if (AnswerWasCutOff) notes.Add("The AI's answer was cut off at its length limit and is incomplete.");
            return string.Join("\n", notes);
        }
    }
}

/// <summary>Result of a feature that returns a list (rows or terms) after reading the document in parts.</summary>
public sealed record AiListResult(int Count, List<string> Terms, int RedactedCount, int PagesRead, int PagesPermitted, int UnsureNumbers = 0)
{
    public string Coverage => (PagesRead < PagesPermitted ? $" Only {PagesRead} of {PagesPermitted} pages were read." : string.Empty)
        + (UnsureNumbers > 0 ? $" {Words.N(UnsureNumbers, "number")} come from a scan and were hard to read. Compare them with the page." : string.Empty);
}

/// <summary>A model's reply. <see cref="WasCutOff"/> means it stopped at its length limit.</summary>
internal sealed record AiCompletion(string Text, bool WasCutOff);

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
        return (await CompleteDetailedAsync(settings, request, ct).ConfigureAwait(false)).Text;
    }

    internal static async Task<AiCompletion> CompleteDetailedAsync(AiConnectionSettings settings, AiChatRequest request, CancellationToken ct = default)
    {
        if (TestTransportOverride is not null)
            return new AiCompletion(await TestTransportOverride(request, ct).ConfigureAwait(false), false);

        if (!CanExecuteAi(settings, out string reason))
            throw new InvalidOperationException(reason);

        if (settings.Provider == AiProviderKind.Gemini)
            return await CallGeminiAsync(settings, request, ct).ConfigureAwait(false);

        return await CallOpenAiCompatibleAsync(settings, request, ct).ConfigureAwait(false);
    }

    private static async Task<AiCompletion> CallOpenAiCompatibleAsync(AiConnectionSettings settings, AiChatRequest req, CancellationToken ct)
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

        return ParseOpenAiReply(body);
    }

    private static async Task<AiCompletion> CallGeminiAsync(AiConnectionSettings settings, AiChatRequest req, CancellationToken ct)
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

        return ParseGeminiReply(body);
    }

    internal static AiCompletion ParseOpenAiReply(string body)
    {
        JsonNode? choice = (JsonNode.Parse(body)?["choices"] as JsonArray)?.FirstOrDefault();
        string finish = choice?["finish_reason"]?.ToString() ?? string.Empty;
        string? refusal = choice?["message"]?["refusal"]?.ToString();
        if (!string.IsNullOrWhiteSpace(refusal)) throw new InvalidOperationException($"The AI declined this request: {Truncate(refusal, 220)}");
        if (finish == "content_filter") throw new InvalidOperationException("The AI provider's content filter blocked this request.");
        string? content = choice?["message"]?["content"]?.ToString();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("AI response contained no message content.");
        return new AiCompletion(content.Trim(), finish == "length");
    }

    internal static AiCompletion ParseGeminiReply(string body)
    {
        JsonNode? root = JsonNode.Parse(body);
        string? blocked = root?["promptFeedback"]?["blockReason"]?.ToString();
        if (!string.IsNullOrWhiteSpace(blocked)) throw new InvalidOperationException($"Gemini blocked this request ({blocked}).");
        JsonNode? candidate = (root?["candidates"] as JsonArray)?.FirstOrDefault();
        string finish = candidate?["finishReason"]?.ToString() ?? string.Empty;
        string text = string.Concat((candidate?["content"]?["parts"] as JsonArray ?? []).Select(p => p?["text"]?.ToString()));
        if (finish is not ("" or "STOP" or "MAX_TOKENS"))
            throw new InvalidOperationException($"Gemini stopped before finishing ({finish}).");
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Gemini response contained no text.");
        return new AiCompletion(text.Trim(), finish == "MAX_TOKENS");
    }

    // =======================================================================
    // AI-Only Features (Strictly Protected by AiPrivacyFirewall)
    // =======================================================================

    /// <summary>Longest document worked through without asking: about 190 dense pages. Anything beyond is reported as not read.</summary>
    internal const int MaxParts = 12;

    /// <summary>
    /// The only way a document feature reaches a model. Everything typed by the user is masked here with the document's own
    /// placeholders; page text and the document name come masked from the snapshot.
    /// </summary>
    private static async Task<AiCompletion> SendAsync(
        AiConnectionSettings settings, AiFirewallSnapshot snap, IReadOnlyList<ProtectedPageText> pages,
        string systemPrompt, string? typedByUser, double temperature, CancellationToken ct)
    {
        string prompt = snap.BuildPromptContext(onlyPages: pages);
        if (!string.IsNullOrWhiteSpace(typedByUser)) prompt += $"\n\nUser Question: {snap.MaskOutgoing(typedByUser)}";
        return await CompleteDetailedAsync(settings, new AiChatRequest(systemPrompt, prompt, temperature), ct).ConfigureAwait(false);
    }

    private static AiFeatureResult MakeResult(AiFirewallSnapshot snap, string answer, IReadOnlyCollection<int> pagesRead, bool cutOff, Stopwatch sw)
    {
        List<int> cited = ExtractCitedPages(answer, int.MaxValue);
        var sent = pagesRead.Select(p => p + 1).ToHashSet();
        return new AiFeatureResult(
            snap.RestorePlaceholdersLocally(answer),
            cited.Where(sent.Contains).ToList(),
            snap.TotalRedactedItems, snap.IsRedacted, sw.ElapsedMilliseconds, snap.EstimatedTokens,
            WasTruncated: sent.Count < snap.Pages.Count,
            OmittedPageCount: snap.Pages.Count - sent.Count,
            PagesOcrd: snap.PagesOcrd)
        {
            PagesRead = sent.Count,
            PagesPermitted = snap.Pages.Count,
            UnsupportedCitations = cited.Where(c => !sent.Contains(c)).ToList(),
            AnswerWasCutOff = cutOff
        };
    }

    /// <summary>Runs one instruction over the whole document, part by part.</summary>
    private static async Task<(List<(List<ProtectedPageText> Pages, AiCompletion Reply)> Parts, HashSet<int> PagesRead)> RunOverDocumentAsync(
        AiConnectionSettings settings, AiFirewallSnapshot snap, string sys, double temperature, string status, IProgress<string>? progress, CancellationToken ct)
    {
        if (snap.Pages.Count == 0) throw new InvalidOperationException("There are no pages to send. Check the page range.");
        List<List<ProtectedPageText>> parts = snap.SplitIntoParts();
        var done = new List<(List<ProtectedPageText>, AiCompletion)>();
        var read = new HashSet<int>();
        foreach (List<ProtectedPageText> part in parts.Take(MaxParts))
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(parts.Count == 1 ? status : $"{status} part {done.Count + 1} of {Math.Min(parts.Count, MaxParts)}...");
            done.Add((part, await SendAsync(settings, snap, part, sys, null, temperature, ct).ConfigureAwait(false)));
            foreach (ProtectedPageText p in part) read.Add(p.PageIndex);
        }
        // A page split across the last allowed part and the next one was not fully read.
        foreach (ProtectedPageText p in parts.Skip(MaxParts).SelectMany(x => x)) read.Remove(p.PageIndex);
        return (done, read);
    }

    private static string PageSpan(IReadOnlyList<ProtectedPageText> pages) =>
        pages[0].PageIndex == pages[^1].PageIndex ? $"Page {pages[0].PageIndex + 1}" : $"Pages {pages[0].PageIndex + 1}-{pages[^1].PageIndex + 1}";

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
            "Always cite page numbers using [p.N] format (e.g. [p.1], [p.3]). Preserve any redacted placeholders like [PAN_1] verbatim. " +
            "If the provided pages do not contain the answer, say so. " +
            "A number written as [unsure: 1,250] was hard to read in a scan; if your answer uses it, say that it needs checking. Be concise and accurate.";
        List<ProtectedPageText> pages = snap.SelectPagesFor(snap.MaskOutgoing(userQuestion));
        AiCompletion reply = await SendAsync(settings, snap, pages, sys, userQuestion, 0.15, ct).ConfigureAwait(false);
        return MakeResult(snap, reply.Text, pages.Select(p => p.PageIndex).ToHashSet(), reply.WasCutOff, sw);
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
        string sys =
            $"Translate the provided document into {targetLanguage} using clean Markdown (preserve headings #, bullet lists, tables |col|, numbers, dates, and redacted placeholders like [PAN_1] exactly). Include [p.N] markers for page breaks.";
        var (parts, read) = await RunOverDocumentAsync(settings, snap, sys, 0.1, $"Translating to {targetLanguage}...", progress, ct).ConfigureAwait(false);
        return MakeResult(snap, string.Join("\n\n", parts.Select(p => p.Reply.Text)), read, parts.Any(p => p.Reply.WasCutOff), sw);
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
        const string sys =
            "Audit the document for risks, inconsistencies, missing annexures/references, deadline/penalty clauses, conflicting dates or totals, and required action items. " +
            "Return bullet points grouped by severity (High / Medium / Action Items) and cite exact page numbers using [p.N].";
        var (parts, read) = await RunOverDocumentAsync(settings, snap, sys, 0.15, "Running AI Red-Flag & Clause Audit...", progress, ct).ConfigureAwait(false);
        string report = parts.Count == 1
            ? parts[0].Reply.Text
            : string.Join("\n\n", parts.Select(p => $"## {PageSpan(p.Pages)}\n{p.Reply.Text}"));
        return MakeResult(snap, report, read, parts.Any(p => p.Reply.WasCutOff), sw);
    }

    /// <summary>Writes the workbook only when at least one row was found; a reply that is not a list of records is an error.</summary>
    public static async Task<AiListResult> ExtractStructuredToExcelAsync(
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

        string colCsv = string.Join(", ", columns);
        string sys =
            $"Extract every matching record from the document into a STRICT JSON array of objects with exact keys: [{colCsv}]. " +
            "Return ONLY valid JSON (no markdown fences, no commentary; [] if there are none). Preserve placeholders like [PAN_1] verbatim.";
        var (parts, read) = await RunOverDocumentAsync(settings, snap, sys, 0.05, "Extracting structured rows via AI...", progress, ct).ConfigureAwait(false);

        var rows = new List<List<string>>();
        int unsure = 0;
        foreach (var (pages, reply) in parts)
        {
            string plain = AiPageCheck.WithoutMarks(reply.Text, out int marks);
            unsure += marks;
            foreach (JsonNode? item in ParseJsonArrayReply(reply with { Text = plain }, PageSpan(pages)))
            {
                if (item is not JsonObject obj)
                    throw new InvalidOperationException($"The AI's reply for {PageSpan(pages)} was not a list of records, so nothing was saved. Try again or use another model.");
                var row = new List<string>(columns.Count);
                foreach (string col in columns)
                {
                    string val = obj[col]?.ToString() ?? string.Empty;
                    if (restorePlaceholdersInLocalExcel && snap.IsRedacted)
                        val = snap.RestorePlaceholdersLocally(val);
                    row.Add(val);
                }
                if (row.Any(v => !string.IsNullOrWhiteSpace(v))) rows.Add(row);
            }
        }

        if (rows.Count > 0) WriteStructuredExcel(outputXlsxPath, columns, rows);
        return new AiListResult(rows.Count, [], snap.TotalRedactedItems, read.Count, snap.Pages.Count, unsure);
    }

    public static async Task<AiListResult> SuggestContextRedactionsAsync(
        AiConnectionSettings settings,
        PdfEngine engine,
        AiAccessPolicy policy,
        int currentPageIndex,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, currentPageIndex, null, progress, ct).ConfigureAwait(false);
        const string sys =
            "Identify any remaining indirect confidential or identifying terms in this already-redacted text (such as proprietary pricing, client nicknames, account aliases, internal deal codenames, or specific street addresses). " +
            "Return ONLY a JSON array of exact short string phrases from the text to stage for redaction (empty array [] if none). Do not return placeholder tokens like [PAN_1].";
        var (parts, read) = await RunOverDocumentAsync(settings, snap, sys, 0.1, "Scanning for indirect sensitive terms via AI...", progress, ct).ConfigureAwait(false);

        var terms = new List<string>();
        foreach (var (pages, reply) in parts)
        {
            foreach (JsonNode? n in ParseJsonArrayReply(reply, PageSpan(pages)))
            {
                if (n is not JsonValue v || !v.TryGetValue(out string? t))
                    throw new InvalidOperationException($"The AI's reply for {PageSpan(pages)} was not a list of terms. This is not a sign that the document is clean. Try again or use another model.");
                t = t.Trim();
                if (t.Length >= 3 && !(t.StartsWith('[') && t.EndsWith(']')))
                    terms.Add(t);
            }
        }
        terms = terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new AiListResult(terms.Count, terms, snap.TotalRedactedItems, read.Count, snap.Pages.Count);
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

    /// <summary>
    /// Finds the JSON array in a reply. Anything else (a refusal, prose, a list cut off half way) is an error, never "no results".
    /// </summary>
    private static JsonArray ParseJsonArrayReply(AiCompletion reply, string pages)
    {
        if (reply.WasCutOff)
            throw new InvalidOperationException($"The AI's list for {pages} was cut off at its length limit, so it is incomplete. Choose fewer pages and try again.");
        string raw = reply.Text;
        int end = raw.LastIndexOf(']');
        for (int start = raw.IndexOf('['), tries = 0; start >= 0 && start < end && tries < 40; start = raw.IndexOf('[', start + 1), tries++)
        {
            try
            {
                if (JsonNode.Parse(raw[start..(end + 1)]) is JsonArray arr) return arr;
            }
            catch (JsonException) { /* This bracket does not open the list; try the next one */ }
        }
        throw new InvalidOperationException($"The AI did not return a list for {pages}. It answered: \"{Truncate(raw.ReplaceLineEndings(" "), 160)}\"");
    }

    /// <summary>A plain amount. Codes such as 0042 and numbers too long for Excel to hold exactly stay text.</summary>
    private static bool IsExcelNumber(string val, out decimal number) =>
        ReconciliationService.TryParseAmount(val, out number)
        && !Regex.IsMatch(val.Trim(), @"^[-+(]?\s*0\d")
        && val.Count(char.IsDigit) <= 15;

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
                        if (IsExcelNumber(val, out decimal dec))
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
            SafeFile.CommitTempFile(tmp, outputXlsxPath);
        }
        finally
        {
            SafeFile.TryDelete(tmp, "AiClient");
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
