using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace KoraKagaz;

/// <summary>
/// Privacy-First Model Context Protocol (MCP 2024-11-05) JSON-RPC 2.0 Server.
/// Exposes ONLY user-permitted KoraKagaz tools and strictly routes every page read, search, table extraction,
/// and reconciliation output through AiPrivacyFirewall. Supports both headless stdio (--mcp-server)
/// and an opt-in loopback-only HTTP server (127.0.0.1) protected by a random Bearer session token.
/// </summary>
public sealed class KoraKagazMcpServer : IDisposable
{
    public const string ProtocolVersion = "2024-11-05";

    private readonly Func<PdfEngine?> _getActiveEngine;
    private readonly Func<int> _getCurrentPageIndex;
    private readonly Func<AiAccessPolicy> _getPolicy;
    private readonly Action<PdfEngine, List<RedactionRegion>>? _onStageRedactions;
    private readonly Func<IReadOnlyCollection<string>> _getReadableFiles;

    private HttpListener? _listener;
    private CancellationTokenSource? _httpCts;
    private bool _disposed;

    public string SessionBearerToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public bool IsHttpRunning => _listener is { IsListening: true };
    public int HttpPort { get; private set; }
    public string HttpEndpointUrl => HttpPort > 0 ? $"http://127.0.0.1:{HttpPort}/mcp/" : string.Empty;

    public KoraKagazMcpServer(
        Func<PdfEngine?> getActiveEngine,
        Func<int> getCurrentPageIndex,
        Func<AiAccessPolicy> getPolicy,
        Action<PdfEngine, List<RedactionRegion>>? onStageRedactions = null,
        Func<IReadOnlyCollection<string>>? getReadableFiles = null)
    {
        _getActiveEngine = getActiveEngine;
        _getCurrentPageIndex = getCurrentPageIndex;
        _getPolicy = getPolicy;
        _onStageRedactions = onStageRedactions;
        _getReadableFiles = getReadableFiles ?? (() => []);
    }

    public void StartLocalHttpServer(int port = 47832)
    {
        StopLocalHttpServer();
        HttpPort = Math.Clamp(port, 1024, 65535);
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{HttpPort}/mcp/");
        listener.Start();
        _listener = listener;
        _httpCts = new CancellationTokenSource();
        CancellationToken ct = _httpCts.Token;

        AppLogger.Action("MCP", $"Started local loopback MCP server on {HttpEndpointUrl} (Bearer auth required)");
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    AppLogger.Warn("MCP", "Accepting a local request failed; retrying", ex.Message);
                    await Task.Delay(200).ConfigureAwait(false); // never spin if the listener keeps failing
                    continue;
                }

                _ = Task.Run(() => HandleHttpRequestAsync(ctx, ct), CancellationToken.None);
            }
        }, CancellationToken.None);
    }

    public void StopLocalHttpServer()
    {
        try { _httpCts?.Cancel(); } catch (Exception) { /* Best-effort resource teardown */ }
        try { _listener?.Stop(); } catch (Exception) { /* Best-effort resource teardown */ }
        try { _listener?.Close(); } catch (Exception) { /* Best-effort resource teardown */ }
        try { _httpCts?.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        _listener = null;
        _httpCts = null;
    }

    private async Task HandleHttpRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            string? auth = ctx.Request.Headers["Authorization"];
            string expected = $"Bearer {SessionBearerToken}";
            if (string.IsNullOrEmpty(auth) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth), Encoding.UTF8.GetBytes(expected)))
            {
                ctx.Response.StatusCode = 401;
                byte[] unauth = Encoding.UTF8.GetBytes("{\"error\":\"Unauthorized: missing or invalid KoraKagaz MCP Bearer token\"}");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(unauth, ct).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            if (!ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 405;
                ctx.Response.Close();
                return;
            }

            const int maxRequestBytes = 4 * 1024 * 1024;
            if (ctx.Request.ContentLength64 > maxRequestBytes)
            {
                ctx.Response.StatusCode = 413;
                ctx.Response.Close();
                return;
            }
            string body;
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                int read;
                while ((read = await ctx.Request.InputStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > maxRequestBytes)
                    {
                        ctx.Response.StatusCode = 413;
                        ctx.Response.Close();
                        return;
                    }
                    ms.Write(buf, 0, read);
                }
                body = Encoding.UTF8.GetString(ms.ToArray());
            }
            string? responseJson = await HandleJsonRpcAsync(body, ct).ConfigureAwait(false);

            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.StatusCode = responseJson is null ? 202 : 200; // 202: what the MCP standard asks for after a notice without an answer
            if (responseJson is not null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(responseJson);
                await ctx.Response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
            ctx.Response.Close();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MCP", "HTTP request error", ex.Message);
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
    }

    /// <summary>Runs the headless MCP JSON-RPC 2.0 server over standard input/output (--mcp-server).</summary>
    public static int RunStdioCli(string[] args)
    {
        string? pdfPath = null;
        string? pageRange = "All";
        bool allowFull = args.Contains("--allow-full-context", StringComparer.OrdinalIgnoreCase);
        AiToolPermission perms = AiToolPermission.AllReadOnly;
        var allowedFiles = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--pdf", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                pdfPath = args[++i];
            else if (args[i].Equals("--pages", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                pageRange = args[++i];
            else if (args[i].Equals("--allow-tools", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                perms = ParseToolPermissionsCsv(args[++i]);
            else if (args[i].Equals("--allow-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                allowedFiles.Add(args[++i]);
        }

        PdfEngine? engine = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath))
                engine = PdfEngine.OpenFile(pdfPath);

            var policy = new AiAccessPolicy(AlwaysRedactForAi: !allowFull, AutoOcrScannedPages: true, AllowedPageRange: pageRange, AllowedTools: perms);
            using var server = new KoraKagazMcpServer(() => engine, () => 0, () => policy, getReadableFiles: () => pdfPath is null ? allowedFiles : [.. allowedFiles, pdfPath]);

            string? line;
            while ((line = Console.In.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string? reply = server.HandleJsonRpcAsync(line, CancellationToken.None).GetAwaiter().GetResult();
                if (reply is not null)
                {
                    Console.Out.WriteLine(reply);
                    Console.Out.Flush();
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"MCP server error: {ex.Message}");
            return 1;
        }
        finally
        {
            engine?.Dispose();
        }
    }

    public static AiToolPermission ParseToolPermissionsCsv(string csv)
    {
        AiToolPermission p = AiToolPermission.None;
        foreach (string tok in (csv ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            switch (tok.Trim().ToLowerInvariant())
            {
                case "read": case "read_pages": p |= AiToolPermission.ReadPages; break;
                case "search": case "search_document": p |= AiToolPermission.Search; break;
                case "tables": case "extract_tables": p |= AiToolPermission.ExtractTables; break;
                case "reconcile": case "reconcile_documents": p |= AiToolPermission.Reconcile; break;
                case "redact": case "stage_redactions": p |= AiToolPermission.StageRedactions; break;
                case "pictures": case "get_page_picture": p |= AiToolPermission.ReadPictures; break;
                case "all": p = AiToolPermission.All; break;
            }
        }
        return p;
    }

    public async Task<string?> HandleJsonRpcAsync(string requestJson, CancellationToken ct = default)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(requestJson); }
        catch { return MakeError(null, -32700, "Parse error: invalid JSON"); }

        if (root is not JsonObject req)
            return MakeError(null, -32600, "Invalid Request: expected JSON object");

        JsonNode? id = req["id"]?.DeepClone();
        string method = req["method"] is JsonValue m && m.TryGetValue(out string? said) ? said : string.Empty;
        JsonObject? @params = req["params"] as JsonObject;

        if (string.IsNullOrWhiteSpace(method))
            return MakeError(id, -32600, "Invalid Request: missing method");

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        try
        {
            return method switch
            {
                "initialize" => MakeResult(id, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["resources"] = new JsonObject { ["listChanged"] = false }
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "KoraKagaz",
                        ["version"] = AppUpdaterService.CurrentVersion
                    }
                }),
                "ping" => MakeResult(id, new JsonObject()),
                "tools/list" => MakeResult(id, BuildToolsListResult()),
                "tools/call" => await HandleToolCallAsync(id, @params, ct).ConfigureAwait(false),
                "resources/list" => MakeResult(id, BuildResourcesListResult()),
                "resources/read" => await HandleResourceReadAsync(id, @params, ct).ConfigureAwait(false),
                _ => MakeError(id, -32601, $"Method not found: {method}")
            };
        }
        catch (OperationCanceledException)
        {
            return MakeError(id, -32000, "Request cancelled");
        }
        catch (ArgumentException ex)
        {
            return MakeError(id, -32602, AiPrivacyFirewall.RedactTextWithTokenMap(ex.Message, _getPolicy(), new(), new(), new()).SanitizedText);
        }
        catch (Exception ex)
        {
            // Error texts can hold file paths and document text, so the detail stays in the local log.
            AppLogger.Error("MCP", "Request failed", ex);
            return MakeError(id, -32603, "Internal error. The details are in the KoraKagaz log on this computer.");
        }
    }

    /// <summary>
    /// Asks a connector of its own, over a small sample document, for its tools and calls each of them. Returns the tools that gave a proper answer.
    /// The sample holds a made-up PAN; a tool that lets it through does not count as working.
    /// </summary>
    internal static async Task<List<string>> VerifyToolsAsync(CancellationToken ct = default)
    {
        const string pan = "ABCPK1234F";
        string dir = Directory.CreateTempSubdirectory("kk_mcp_").FullName;
        try
        {
            string a = Path.Combine(dir, "a.csv"), b = Path.Combine(dir, "b.csv");
            await File.WriteAllTextAsync(a, "Date,Particulars,Amount\n01-04-2024,Rent,1250.00\n", ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(b, "Date,Particulars,Amount\n01-04-2024,Rent,1250.00\n", ct).ConfigureAwait(false);
            byte[] pdf = await Task.Run(() => OfficeToPdfService.ConvertPlainTextToPdf($"Connection test\nPAN: {pan}\nRent 1,250.00", "sample"), ct).ConfigureAwait(false);
            using var engine = PdfEngine.OpenBytes(pdf, "sample.pdf", "sample.pdf");
            var policy = new AiAccessPolicy(AllowedTools: AiToolPermission.All | AiToolPermission.ReadPictures);
            using var server = new KoraKagazMcpServer(() => engine, () => 0, () => policy, getReadableFiles: () => [a, b]);
            async Task<JsonNode?> Ask(string method, JsonObject parameters) => JsonNode.Parse(await server.HandleJsonRpcAsync(
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters }.ToJsonString(), ct).ConfigureAwait(false) ?? "null");

            var working = new List<string>();
            if ((await Ask("initialize", []).ConfigureAwait(false))?["result"]?["serverInfo"] is null) return working;
            foreach (JsonNode? tool in (await Ask("tools/list", []).ConfigureAwait(false))?["result"]?["tools"]?.AsArray() ?? [])
            {
                string name = tool!["name"]!.GetValue<string>();
                var arguments = new JsonObject
                {
                    ["page"] = 1, ["pages"] = "1", ["query"] = "Rent", ["terms"] = new JsonArray("Rent"), ["source_a_path"] = a, ["source_b_path"] = b
                };
                JsonNode? reply = await Ask("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments }).ConfigureAwait(false);
                if (reply?["result"]?["content"] is JsonArray { Count: > 0 } && !reply.ToJsonString().Contains(pan, StringComparison.OrdinalIgnoreCase)) working.Add(name);
                else AppLogger.Warn("MCP", $"Connection test: {name} gave no proper answer", reply?["error"]?["message"]?.ToString() ?? "");
            }
            return working;
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private JsonObject BuildToolsListResult()
    {
        AiAccessPolicy policy = _getPolicy();
        var tools = new JsonArray();

        static JsonObject ToolDef(string name, string desc, JsonObject props, params string[] req)
        {
            var reqArr = new JsonArray();
            foreach (string r in req) reqArr.Add(r);
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = reqArr
                }
            };
        }

        tools.Add(ToolDef("get_document_info", "Returns metadata, page count, and privacy firewall status for the active PDF.", new JsonObject()));
        tools.Add(ToolDef("get_document_outline", "Returns a token-efficient document map (TOC bookmarks, per-page text health, scanned/broken-font flags, embedded visual count, and estimated token budget) so you only fetch the pages you need.", new JsonObject()));

        if (policy.HasTool(AiToolPermission.ReadPages))
        {
            tools.Add(ToolDef("read_pages", "Reads permitted pages of the active PDF through the KoraKagaz Redaction Firewall as token-efficient Compact Markdown (default, with tables, broken-font auto-OCR, and stripped repeated headers/footers) or raw text.",
                new JsonObject
                {
                    ["pages"] = new JsonObject { ["type"] = "string", ["description"] = "Page range such as '1-3' or 'All' (clamped to user-permitted range)." },
                    ["format"] = new JsonObject { ["type"] = "string", ["description"] = "Output format: 'markdown' (default, token-optimized) or 'raw'." },
                    ["max_chars"] = new JsonObject { ["type"] = "integer", ["description"] = "Optional character budget (2000-120000, default 48000). Omitted pages are explicitly reported." }
                }));
        }
        if (policy.HasTool(AiToolPermission.ReadPictures))
        {
            tools.Add(ToolDef("get_page_picture", "Returns a picture of a permitted page, or of one figure on it, with private text covered. Costs far more tokens than read_pages: use it only for charts, drawings, stamps and layouts that the text cannot answer.",
                new JsonObject
                {
                    ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "Page number, starting at 1." },
                    ["picture"] = new JsonObject { ["type"] = "integer", ["description"] = "Which figure of the page, starting at 1. Leave out for the whole page." }
                }, "page"));
        }
        if (policy.HasTool(AiToolPermission.Search))
        {
            tools.Add(ToolDef("search_document", "Searches permitted pages of the active PDF and returns firewall-redacted snippets.",
                new JsonObject { ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Search phrase or keyword." } }, "query"));
        }
        if (policy.HasTool(AiToolPermission.ExtractTables))
        {
            tools.Add(ToolDef("extract_tables", "Extracts structured tables from permitted pages as Markdown through the Privacy Firewall.",
                new JsonObject { ["pages"] = new JsonObject { ["type"] = "string", ["description"] = "Page range to inspect for tables." } }));
        }
        if (policy.HasTool(AiToolPermission.Reconcile))
        {
            tools.Add(ToolDef("reconcile_documents", "Reconciles two files the user has open or has allowed (PDF, Excel .xlsx, or CSV) and returns a firewall-redacted summary & exception list.",
                new JsonObject
                {
                    ["source_a_path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to Source A file." },
                    ["source_b_path"] = new JsonObject { ["type"] = "string", ["description"] = "Path to Source B file." },
                    ["amount_tolerance"] = new JsonObject { ["type"] = "number", ["description"] = "Rounding tolerance (default 1.00)." }
                }, "source_a_path", "source_b_path"));
        }
        if (policy.HasTool(AiToolPermission.StageRedactions))
        {
            tools.Add(ToolDef("stage_redaction_terms", "Stages visual redaction boxes for sensitive terms on the user's PDF for manual approval (never auto-burns).",
                new JsonObject
                {
                    ["terms"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Terms to stage as pending redaction boxes." }
                }, "terms"));
        }

        return new JsonObject { ["tools"] = tools };
    }

    private async Task<string> HandleToolCallAsync(JsonNode? id, JsonObject? @params, CancellationToken ct)
    {
        string toolName = @params?["name"] is JsonValue n && n.TryGetValue(out string? asked) ? asked : string.Empty;
        JsonObject args = @params?["arguments"] as JsonObject ?? new JsonObject();
        AiAccessPolicy policy = _getPolicy();
        PdfEngine? engine = _getActiveEngine();

        switch (toolName)
        {
            case "get_document_info":
            {
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open in KoraKagaz.");
                List<int> allowed = AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, policy.AllowedPageRange, _getCurrentPageIndex());
                var info = new JsonObject
                {
                    ["fileName"] = AiPrivacyFirewall.SafeDocumentName(engine.FileName, policy.AlwaysRedactForAi),
                    ["totalPages"] = engine.PageCount,
                    ["permittedPages"] = allowed.Count,
                    ["permittedRangeSpec"] = policy.AllowedPageRange,
                    ["privacyFirewallRedacting"] = policy.AlwaysRedactForAi,
                    ["cachedOcrPages"] = DocumentOcrIndexService.GetCachedOcrPageCount(engine.ContentHash, PdfOcrService.DefaultLanguageTag),
                    ["isEncrypted"] = engine.IsEncrypted
                };
                return MakeToolTextResult(id, info.ToJsonString());
            }

            case "get_document_outline":
            {
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open in KoraKagaz.");
                List<int> allowed = AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, policy.AllowedPageRange, _getCurrentPageIndex());
                var allowedSet = new HashSet<int>(allowed);

                var bmArr = new JsonArray();
                bool bookmarksLeftOut = false;
                void AppendBm(IEnumerable<BookmarkItem> items, int depth)
                {
                    foreach (BookmarkItem b in items)
                    {
                        if (bmArr.Count >= 80) { bookmarksLeftOut = true; return; }
                        if (allowedSet.Contains(b.PageIndex))
                        {
                            string safeTitle = AiPrivacyFirewall.RedactTextWithTokenMap(b.Title, policy, new(), new(), new()).SanitizedText;
                            bmArr.Add(new JsonObject { ["title"] = safeTitle, ["page"] = b.PageIndex + 1, ["depth"] = depth });
                        }
                        if (b.Children.Count > 0) AppendBm(b.Children, depth + 1);
                    }
                }
                AppendBm(engine.GetBookmarks(), 0);

                var pagesArr = new JsonArray();
                int totalEstTokens = 0;
                foreach (int p in allowed.Take(120))
                {
                    ct.ThrowIfCancellationRequested();
                    string txt = engine.GetPageText(p) ?? string.Empty;
                    TextQualityReport tq = TextQualitySanitizer.EvaluateTextQuality(txt);
                    int estTok = tq.NeedsOcrFallback ? 250 : TextQualitySanitizer.EstimateTokenCount(txt.Length);
                    totalEstTokens += estTok;
                    int imgCnt = 0;
                    try { imgCnt = engine.GetPageEmbeddedImages(p, skipFullPageBackdrop: !tq.NeedsOcrFallback).Count; }
                    catch (Exception ex) { AppLogger.Warn("MCP", $"Outline image count skipped on p.{p + 1}", ex.Message); }

                    pagesArr.Add(new JsonObject
                    {
                        ["page"] = p + 1,
                        ["status"] = tq.NeedsOcrFallback ? $"ocr_needed ({tq.Reason})" : "digital_ok",
                        ["estTokens"] = estTok,
                        ["embeddedVisuals"] = imgCnt
                    });
                }

                var outline = new JsonObject
                {
                    ["fileName"] = AiPrivacyFirewall.SafeDocumentName(engine.FileName, policy.AlwaysRedactForAi),
                    ["totalPages"] = engine.PageCount,
                    ["permittedPages"] = allowed.Count,
                    ["estimatedTotalTokens"] = totalEstTokens,
                    ["recommendedAction"] = totalEstTokens > 10_000 ? "Use read_pages with narrow page ranges (e.g. '1-5') or search_document to save tokens." : "Safe to read permitted pages in one read_pages(format='markdown') call.",
                    ["bookmarks"] = bmArr,
                    ["pages"] = pagesArr
                };
                if (bookmarksLeftOut) outline["bookmarksNote"] = $"Only the first {bmArr.Count} bookmarks are listed.";
                if (allowed.Count > 120) outline["note"] = $"Only the first 120 of {allowed.Count} permitted pages are listed, and only they are in estimatedTotalTokens. The others can be read with read_pages.";
                return MakeToolTextResult(id, outline.ToJsonString());
            }

            case "read_pages":
            {
                if (!policy.HasTool(AiToolPermission.ReadPages))
                    return MakeError(id, -32003, "Access denied: user has not granted ReadPages permission to AI/MCP.");
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open.");

                string? reqRange = args["pages"]?.GetValue<string>();
                string fmt = (args["format"]?.GetValue<string>() ?? "markdown").Trim();
                bool useMd = !fmt.Equals("raw", StringComparison.OrdinalIgnoreCase);
                int maxChars = args["max_chars"] is JsonValue mv && mv.TryGetValue<int>(out int mc) ? Math.Clamp(mc, 2_000, 120_000) : 48_000;

                List<int>? subset = !string.IsNullOrWhiteSpace(reqRange)
                    ? AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, reqRange, _getCurrentPageIndex())
                    : null;

                AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, _getCurrentPageIndex(), subset, null, ct, useCompactMarkdown: useMd).ConfigureAwait(false);
                return MakeToolTextResult(id, snap.BuildPromptContext(maxChars));
            }

            case "get_page_picture":
            {
                if (!policy.HasTool(AiToolPermission.ReadPictures))
                    return MakeError(id, -32003, "Access denied: user has not allowed pictures of pages for AI/MCP.");
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open.");
                if (args["page"] is not JsonValue pv || !pv.TryGetValue(out int pageNo)
                    || !AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, policy.AllowedPageRange, _getCurrentPageIndex()).Contains(pageNo - 1))
                    return MakeError(id, -32602, "Give a permitted page number in 'page'.");
                int? which = args["picture"] is JsonValue wv && wv.TryGetValue(out int wn) ? wn : null;

                // All permitted pages, so that a name labelled on page 1 is covered on page 9 as well.
                AiFirewallSnapshot known = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, _getCurrentPageIndex(), null, null, ct).ConfigureAwait(false);
                AiPictureResult pic = await AiPicture.MakeAsync(engine, known, pageNo - 1, which, ct).ConfigureAwait(false);
                if (pic.Data is null) return MakeToolTextResult(id, pic.Note);
                return MakeResult(id, new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = $"{pic.Note} About {pic.EstimatedTokens} tokens." },
                        new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(pic.Data), ["mimeType"] = pic.MimeType })
                });
            }

            case "search_document":
            {
                if (!policy.HasTool(AiToolPermission.Search))
                    return MakeError(id, -32003, "Access denied: user has not granted Search permission to AI/MCP.");
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open.");

                string query = args["query"]?.GetValue<string>()?.Trim() ?? string.Empty;
                if (query.Length < 2) return MakeError(id, -32602, "Query must be at least 2 characters.");

                AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(engine, policy, _getCurrentPageIndex(), null, null, ct).ConfigureAwait(false);
                var sb = new StringBuilder();
                int hits = 0;
                foreach (ProtectedPageText pg in snap.Pages)
                {
                    int from = 0;
                    while (from < pg.ContentForAi.Length && hits < 30)
                    {
                        int idx = pg.ContentForAi.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0) break;
                        int s = Math.Max(0, idx - 60);
                        int e = Math.Min(pg.ContentForAi.Length, idx + query.Length + 80);
                        string snip = pg.ContentForAi[s..e].Replace('\r', ' ').Replace('\n', ' ').Trim();
                        sb.AppendLine($"[p.{pg.PageIndex + 1}] ...{snip}...");
                        hits++;
                        from = idx + query.Length;
                    }
                }
                return MakeToolTextResult(id, hits == 0 ? $"No matches for '{query}' in permitted pages." : $"Found {hits} match(es):\n{sb}");
            }

            case "extract_tables":
            {
                if (!policy.HasTool(AiToolPermission.ExtractTables))
                    return MakeError(id, -32003, "Access denied: user has not granted ExtractTables permission to AI/MCP.");
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open.");

                string? reqRange = args["pages"]?.GetValue<string>();
                List<int> allowed = AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, policy.AllowedPageRange, _getCurrentPageIndex());
                if (!string.IsNullOrWhiteSpace(reqRange))
                {
                    var reqSet = new HashSet<int>(AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, reqRange, _getCurrentPageIndex()));
                    allowed = allowed.Where(p => reqSet.Contains(p)).ToList();
                }

                var sb = new StringBuilder();
                var origToTok = new Dictionary<string, string>(StringComparer.Ordinal);
                var tokToOrig = new Dictionary<string, string>(StringComparer.Ordinal);
                var counters = new Dictionary<string, int>(StringComparer.Ordinal);
                int tableCount = 0;
                using PdfEngine? filled = await Task.Run(() => PdfConverterService.WithTypedValues(engine), ct).ConfigureAwait(false);

                foreach (int p in allowed)
                {
                    List<PageBlock> blocks = await PdfConverterService.AnalyzePageStructureAsync(filled ?? engine, p, policy.AutoOcrScannedPages, ct).ConfigureAwait(false);
                    foreach (TablePageBlock tb in blocks.OfType<TablePageBlock>())
                    {
                        tableCount++;
                        sb.AppendLine($"\n### Table #{tableCount} [p.{p + 1}]");
                        for (int r = 0; r < tb.Table.RowCount; r++)
                        {
                            sb.Append('|');
                            for (int c = 0; c < tb.Table.ColCount; c++)
                            {
                                string cellTxt = tb.Table.Cells[r, c].IsMergedContinuation ? "" : TextQualitySanitizer.SanitizeForConsumption(tb.Table.Cells[r, c].SingleLineText, healLineHyphens: false);
                                (string safeCell, _) = AiPrivacyFirewall.RedactTextWithTokenMap(cellTxt, policy, origToTok, tokToOrig, counters);
                                sb.Append(' ').Append(safeCell.Replace("|", "\\|")).Append(" |");
                            }
                            sb.AppendLine();
                            if (r == 0)
                            {
                                sb.Append('|');
                                for (int c = 0; c < tb.Table.ColCount; c++) sb.Append(" --- |");
                                sb.AppendLine();
                            }
                        }
                    }
                }
                if (tableCount == 0) return MakeToolTextResult(id, "No structured tables detected on permitted pages.");
                string tablesOut = sb.ToString();
                if (policy.AlwaysRedactForAi)
                {
                    // A cell alone has no label beside it; the whole table does ("A/c No | 1234...").
                    tablesOut = AiPrivacyFirewall.RedactTextWithTokenMap(tablesOut, policy, origToTok, tokToOrig, counters).SanitizedText;
                    tablesOut = AiPrivacyFirewall.MaskKnownOriginals(tablesOut, tokToOrig, out _);
                }
                return MakeToolTextResult(id, tablesOut);
            }

            case "reconcile_documents":
            {
                if (!policy.HasTool(AiToolPermission.Reconcile))
                    return MakeError(id, -32003, "Access denied: user has not granted Reconcile permission to AI/MCP.");
                string pathA = args["source_a_path"]?.GetValue<string>() ?? string.Empty;
                string pathB = args["source_b_path"]?.GetValue<string>() ?? string.Empty;
                // Only files the user opened or listed: an AI must not be able to read, or test for, other files on this PC.
                var readable = new HashSet<string>(_getReadableFiles().Where(f => !string.IsNullOrWhiteSpace(f)).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
                bool Readable(string f) => Path.IsPathFullyQualified(f) && readable.Contains(Path.GetFullPath(f)) && File.Exists(f);
                if (!Readable(pathA) || !Readable(pathB))
                    return MakeError(id, -32003, "Access denied: both files must be open in KoraKagaz, or listed with --allow-file when the server is started.");
                if (!string.Equals(policy.AllowedPageRange?.Trim(), "All", StringComparison.OrdinalIgnoreCase))
                    return MakeError(id, -32003, "Access denied: reconciliation reads whole files, but the user limited AI to some pages.");

                decimal tol = args["amount_tolerance"] is JsonValue jv && jv.TryGetValue<double>(out double td) ? (decimal)Math.Max(0, td) : 1.00m;
                var recA = await ReconciliationService.ExtractRecordsFromFileAsync(pathA, null, policy.AutoOcrScannedPages, null, ct).ConfigureAwait(false);
                var recB = await ReconciliationService.ExtractRecordsFromFileAsync(pathB, null, policy.AutoOcrScannedPages, null, ct).ConfigureAwait(false);
                ReconciliationResult res = ReconciliationService.Reconcile("Source A", recA, "Source B", recB, new ReconcileOptions(AmountTolerance: tol));

                var rawSb = new StringBuilder();
                rawSb.AppendLine(res.Summary);
                foreach (ReconcileMatchRow ex in res.Rows.Where(r => r.IsException).Take(40))
                    rawSb.AppendLine($"- [{ex.StatusLabel}] Key={ex.MatchedKey} | A={ex.AmountAText} ({ex.DescA}) | B={ex.AmountBText} ({ex.DescB}) | Diff={ex.VarianceText} | {ex.Reason}");

                if (res.ExceptionCount > 40) rawSb.AppendLine($"Only the first 40 of {res.ExceptionCount} exceptions are listed here.");

                var (safeOut, _) = AiPrivacyFirewall.RedactTextWithTokenMap(rawSb.ToString(), policy, new(), new(), new());
                return MakeToolTextResult(id, safeOut);
            }

            case "stage_redaction_terms":
            {
                if (!policy.HasTool(AiToolPermission.StageRedactions))
                    return MakeError(id, -32003, "Access denied: user has not granted StageRedactions permission to AI/MCP.");
                if (engine is null)
                    return MakeToolTextResult(id, "No PDF document is currently open.");

                var terms = new List<string>();
                if (args["terms"] is JsonArray arr)
                {
                    foreach (JsonNode? item in arr)
                    {
                        string t = item?.GetValue<string>()?.Trim() ?? string.Empty;
                        if (t.Length >= 2) terms.Add(t);
                    }
                }
                if (terms.Count == 0) return MakeError(id, -32602, "Provide at least one term in 'terms'.");

                var scanOpts = new PiiScanOptions(false, false, false, false, false, false, false, terms, Tan: false, BankPassport: false, AutoOcrScannedPages: policy.AutoOcrScannedPages, ClientNamesAddresses: false, RedactQrCodes: false);
                var (cands, _) = await PdfRedaction.ScanForPiiAsync(engine, scanOpts, null, ct).ConfigureAwait(false);
                var allowedSet = new HashSet<int>(AiPrivacyFirewall.ResolveAllowedPages(engine.PageCount, policy.AllowedPageRange, _getCurrentPageIndex()));
                var regions = cands
                    .Where(c => allowedSet.Contains(c.PageIndex))
                    .SelectMany(c => c.Rects.Select(r => new RedactionRegion(c.PageIndex, r, $"AI-Suggested: {c.MatchedText}")))
                    .ToList();

                if (regions.Count > 0)
                    _onStageRedactions?.Invoke(engine, regions);

                return MakeToolTextResult(id, $"Staged {regions.Count} visual redaction box(es) across permitted pages for user review (not burned automatically).");
            }

            default:
                return MakeError(id, -32602, $"Unknown tool: {toolName}");
        }
    }

    private JsonObject BuildResourcesListResult()
    {
        var arr = new JsonArray();
        PdfEngine? eng = _getActiveEngine();
        if (eng is not null)
        {
            arr.Add(new JsonObject
            {
                ["uri"] = "korakagaz://document/active/markdown",
                ["name"] = $"{AiPrivacyFirewall.SafeDocumentName(eng.FileName, _getPolicy().AlwaysRedactForAi)} (Firewall-Protected Compact Markdown)",
                ["mimeType"] = "text/markdown"
            });
            arr.Add(new JsonObject
            {
                ["uri"] = "korakagaz://document/active/summary",
                ["name"] = $"{AiPrivacyFirewall.SafeDocumentName(eng.FileName, _getPolicy().AlwaysRedactForAi)} (Firewall-Protected Summary)",
                ["mimeType"] = "text/plain"
            });
        }
        return new JsonObject { ["resources"] = arr };
    }

    private async Task<string> HandleResourceReadAsync(JsonNode? id, JsonObject? @params, CancellationToken ct)
    {
        string uri = @params?["uri"]?.GetValue<string>() ?? string.Empty;
        PdfEngine? eng = _getActiveEngine();
        AiAccessPolicy policy = _getPolicy();
        if (eng is null) return MakeError(id, -32002, "No active document open.");
        if (!policy.HasTool(AiToolPermission.ReadPages))
            return MakeError(id, -32003, "Access denied: ReadPages permission is disabled.");

        bool isMd = uri.EndsWith("/markdown", StringComparison.OrdinalIgnoreCase);
        AiFirewallSnapshot snap = await AiPrivacyFirewall.BuildProtectedContextAsync(eng, policy, _getCurrentPageIndex(), null, null, ct, useCompactMarkdown: true).ConfigureAwait(false);
        return MakeResult(id, new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["uri"] = uri,
                ["mimeType"] = isMd ? "text/markdown" : "text/plain",
                ["text"] = snap.BuildPromptContext()
            })
        });
    }

    private static string MakeResult(JsonNode? id, JsonNode result) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        }.ToJsonString();

    private static string MakeToolTextResult(JsonNode? id, string text) =>
        MakeResult(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            })
        });

    private static string MakeError(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        }.ToJsonString();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopLocalHttpServer();
    }
}
