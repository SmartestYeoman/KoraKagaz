using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KoraKagaz;

public sealed record AppReleaseInfo(
    string Version,
    string Title,
    string Changelog,
    DateTimeOffset? PublishedAt,
    bool IsPreRelease,
    string? DownloadUrl,
    string? Sha256,
    string? ReleasePageUrl,
    long FileSizeBytes = 0,
    string? AssetName = null);

public sealed record AppUpdateCheckResult(
    string CurrentVersion,
    bool IsUpdateAvailable,
    AppReleaseInfo? LatestRelease,
    IReadOnlyList<AppReleaseInfo> NewerReleases,
    string StatusMessage,
    string? ErrorMessage = null);

/// <summary>
/// Zero-dependency app updater supporting GitHub Releases API, static latest.json manifests,
/// and local manifest files for pre-release testing.
/// Respects Strict Offline Mode; verifies HTTPS and SHA-256 before launching installers; a package without a checksum is refused.
/// </summary>
public static class AppUpdaterService
{
    // Set to the official GitHub repository / Releases API / latest.json HTTPS URL once published.
    public const string OfficialFeedUrl = "https://github.com/SmartestYeoman/KoraKagaz";
    public const int DefaultAutoCheckIntervalHours = 24;

    private static readonly string FeedCacheFilePath = AppDataPaths.GetPath("update_feed_cache.json");

    /// <summary>On from the first-start window on, unless it is switched off there or in Settings. Nothing is asked online before that window is closed.</summary>
    public static bool AutoCheckEnabled { get; set; }
    public static bool IncludePreReleases { get; set; }
    public static string SkippedVersion { get; set; } = string.Empty;
    public static DateTime? LastCheckedUtc { get; set; }

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    /// <summary>Answers instead of the internet in the self-test.</summary>
    internal static HttpMessageHandler? WebForTest { get; set; }
    private static HttpClient Web => WebForTest is { } answers ? new HttpClient(answers, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(2) } : SharedHttp;
    private static readonly object ETagSync = new();
    private static string? _cachedFeedUrl;
    private static string? _cachedFeedETag;
    private static string? _cachedFeedJson;

    /// <summary>Restores the persisted GitHub Releases ETag + cached feed JSON so startup checks use free HTTP 304 responses.</summary>
    public static void LoadPersistedFeedCache(string? url, string? etag, string? customCachePath = null)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(etag)) return;
        string cachePath = customCachePath ?? FeedCacheFilePath;
        try
        {
            if (!File.Exists(cachePath)) return;
            string cachedJson = File.ReadAllText(cachePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(cachedJson)) return;
            lock (ETagSync)
            {
                _cachedFeedUrl = url.Trim();
                _cachedFeedETag = etag.Trim();
                _cachedFeedJson = cachedJson;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "Could not restore persisted update feed cache", ex.Message);
        }
    }

    public static (string Url, string ETag) GetPersistedFeedCacheState()
    {
        lock (ETagSync)
            return (_cachedFeedUrl ?? string.Empty, _cachedFeedETag ?? string.Empty);
    }

    internal static void SavePersistedFeedCache(string json, string? customCachePath = null)
    {
        string cachePath = customCachePath ?? FeedCacheFilePath;
        try { SafeFile.WriteText(cachePath, json, Encoding.UTF8); }
        catch (Exception ex) { AppLogger.Warn("Updater", "Could not persist update feed cache", ex.Message); }
    }

    /// <summary>Formats an installer byte size cleanly (B / KB / MB / GB) matching Windows File Explorer binary units.</summary>
    public static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KB");
        if (bytes < 1024L * 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.0} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB");
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KoraKagaz", CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2026-03-10");
        return client;
    }

    public static string CurrentVersion
    {
        get
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                string clean = NormalizeVersionTag(info);
                int plus = clean.IndexOf('+');
                if (plus >= 0) clean = clean[..plus];
                if (!string.IsNullOrWhiteSpace(clean))
                    return clean;
            }
            Version? v = asm.GetName().Version;
            if (v is null) return "2.3.2";
            return v.Build >= 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}.0";
        }
    }

    public static bool HasConfiguredFeed => !string.IsNullOrWhiteSpace(OfficialFeedUrl);

    public static bool ShouldRunAutoCheck(
        bool autoEnabled,
        bool strictOffline,
        DateTime? lastCheckedUtc,
        DateTime nowUtc,
        int intervalHours = DefaultAutoCheckIntervalHours)
    {
        if (!autoEnabled || strictOffline || !HasConfiguredFeed) return false;
        if (lastCheckedUtc is null) return true;
        return (nowUtc - lastCheckedUtc.Value).TotalHours >= Math.Max(1, intervalHours);
    }

    public static bool IsVersionSkipped(string? version)
        => !string.IsNullOrWhiteSpace(version) &&
           !string.IsNullOrWhiteSpace(SkippedVersion) &&
           string.Equals(NormalizeVersionTag(version), NormalizeVersionTag(SkippedVersion), StringComparison.OrdinalIgnoreCase);

    public static string NormalizeVersionTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase) && s.Length > 1 && char.IsDigit(s[1]))
            s = s[1..];
        return s;
    }

    /// <summary>SemVer comparison: 2.0.5 > 2.0.5-beta.2 > 2.0.5-beta.1 > 2.0.4.</summary>
    public static int CompareVersions(string? leftRaw, string? rightRaw)
    {
        (int[] lNums, string lPre) = SplitSemVer(leftRaw);
        (int[] rNums, string rPre) = SplitSemVer(rightRaw);

        int maxLen = Math.Max(lNums.Length, rNums.Length);
        for (int i = 0; i < maxLen; i++)
        {
            int lv = i < lNums.Length ? lNums[i] : 0;
            int rv = i < rNums.Length ? rNums[i] : 0;
            if (lv != rv) return lv.CompareTo(rv);
        }

        bool lHasPre = !string.IsNullOrEmpty(lPre);
        bool rHasPre = !string.IsNullOrEmpty(rPre);
        if (!lHasPre && !rHasPre) return 0;
        if (!lHasPre) return 1;  // stable > prerelease
        if (!rHasPre) return -1;

        string[] lp = lPre.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string[] rp = rPre.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int pLen = Math.Max(lp.Length, rp.Length);
        for (int i = 0; i < pLen; i++)
        {
            if (i >= lp.Length) return -1;
            if (i >= rp.Length) return 1;
            bool lInt = int.TryParse(lp[i], out int li);
            bool rInt = int.TryParse(rp[i], out int ri);
            int cmp = (lInt, rInt) switch
            {
                (true, true) => li.CompareTo(ri),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(lp[i], rp[i], StringComparison.OrdinalIgnoreCase)
            };
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    private static (int[] Core, string Pre) SplitSemVer(string? raw)
    {
        string s = NormalizeVersionTag(raw);
        if (string.IsNullOrEmpty(s)) return ([0, 0, 0], string.Empty);

        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        string pre = string.Empty;
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..].Trim();
            s = s[..dash];
        }

        string[] parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int[] nums = new int[Math.Max(3, parts.Length)];
        for (int i = 0; i < parts.Length; i++)
        {
            Match m = Regex.Match(parts[i], @"^\d+");
            if (m.Success && int.TryParse(m.Value, out int v)) nums[i] = v;
        }
        return (nums, pre);
    }

    /// <summary>
    /// Normalizes a user-supplied feed URL: converts https://github.com/OWNER/REPO to GitHub Releases API,
    /// allows HTTPS endpoints or local file paths for offline testing, and rejects plain http://.
    /// </summary>
    public static string NormalizeFeedUrl(string raw)
    {
        string s = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(s))
            throw new InvalidOperationException("Official update URL is not configured yet.");

        // Allow local manifest file path for offline testing
        if (Path.IsPathRooted(s) || s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return s;

        Match ghRepo = Regex.Match(s, @"^https://github\.com/([^/\s]+)/([^/\s#?]+?)(?:\.git)?(?:/releases(?:/latest)?)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (ghRepo.Success)
            return $"https://api.github.com/repos/{ghRepo.Groups[1].Value}/{ghRepo.Groups[2].Value}/releases";

        if (!Uri.TryCreate(s, UriKind.Absolute, out Uri? uri))
            throw new InvalidOperationException("Update feed URL is not a valid HTTPS URL or local file path.");
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Insecure http:// update feeds are blocked. Use https:// (or a local file path for testing).");

        return uri.AbsoluteUri;
    }

    public static async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        string? customFeedUrl = null,
        bool? includePreReleases = null,
        CancellationToken ct = default)
    {
        string curVer = CurrentVersion;
        bool allowPre = includePreReleases ?? IncludePreReleases;

        if (PdfSignatureService.StrictOfflineRevocation)
        {
            return new AppUpdateCheckResult(
                curVer,
                false,
                null,
                [],
                "The app is set to stay offline (Settings, Privacy & Updates), so it does not look for new versions.",
                "Offline");
        }

        string rawFeed = string.IsNullOrWhiteSpace(customFeedUrl) ? OfficialFeedUrl : customFeedUrl;
        if (string.IsNullOrWhiteSpace(rawFeed))
        {
            return new AppUpdateCheckResult(
                curVer,
                false,
                null,
                [],
                $"You are running KoraKagaz v{curVer}. Official release checks will activate once the GitHub release URL is configured.");
        }

        string feed;
        try
        {
            feed = NormalizeFeedUrl(rawFeed);
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(curVer, false, null, [], "Invalid update feed URL.", ex.Message);
        }

        try
        {
            string json;
            bool localFeed = Path.IsPathRooted(feed) || feed.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
            if (Path.IsPathRooted(feed) || feed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                string localPath = feed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(feed).LocalPath
                    : feed;
                if (!File.Exists(localPath))
                    return new AppUpdateCheckResult(curVer, false, null, [], $"Local update manifest not found: {localPath}", "File not found");
                json = await File.ReadAllTextAsync(localPath, ct).ConfigureAwait(false);
            }
            else
            {
                string reqUrl = feed.EndsWith("/releases", StringComparison.OrdinalIgnoreCase) && !feed.Contains('?', StringComparison.Ordinal)
                    ? feed + "?per_page=25"
                    : feed;
                using var req = new HttpRequestMessage(HttpMethod.Get, reqUrl);
                string? prevEtag = null;
                string? prevJson = null;
                lock (ETagSync)
                {
                    if (string.Equals(_cachedFeedUrl, reqUrl, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(_cachedFeedETag) &&
                        !string.IsNullOrWhiteSpace(_cachedFeedJson))
                    {
                        prevEtag = _cachedFeedETag;
                        prevJson = _cachedFeedJson;
                    }
                }
                if (prevEtag is not null)
                    req.Headers.TryAddWithoutValidation("If-None-Match", prevEtag);

                using HttpResponseMessage resp = await Web.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.RequestMessage?.RequestUri is Uri finalUri &&
                    !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    return new AppUpdateCheckResult(curVer, false, null, [], "Refused insecure redirect while checking for updates.", "Insecure redirect");
                }
                if (resp.StatusCode == System.Net.HttpStatusCode.NotModified && prevJson is not null)
                {
                    json = prevJson;
                }
                else
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        int code = (int)resp.StatusCode;
                        string resetNote = string.Empty;
                        if (code is 403 or 429 &&
                            resp.Headers.TryGetValues("X-RateLimit-Reset", out IEnumerable<string>? resetVals) &&
                            long.TryParse(resetVals.FirstOrDefault(), out long unixSec) && unixSec > 0)
                        {
                            DateTime resetLocal = DateTimeOffset.FromUnixTimeSeconds(unixSec).LocalDateTime;
                            resetNote = $" Resets around {resetLocal:hh:mm tt}.";
                        }
                        string hint = code == 404
                            ? "No published release found yet (HTTP 404)."
                            : code is 403 or 429
                                ? $"GitHub update API is temporarily rate-limited (HTTP {code}).{resetNote}"
                                : $"Update server returned HTTP {code} ({resp.ReasonPhrase}).";
                        return new AppUpdateCheckResult(curVer, false, null, [], hint, $"HTTP {code}");
                    }
                    json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    string? etag = resp.Headers.ETag?.Tag;
                    if (!string.IsNullOrWhiteSpace(etag) && !string.IsNullOrWhiteSpace(json))
                    {
                        lock (ETagSync)
                        {
                            _cachedFeedUrl = reqUrl;
                            _cachedFeedETag = etag;
                            _cachedFeedJson = json;
                        }
                        SavePersistedFeedCache(json);
                    }
                }
            }

            LastCheckedUtc = DateTime.UtcNow;
            AppUpdateCheckResult parsed = ParseFeedJson(json, curVer, allowPre);
            if (!localFeed) parsed = OnlyWebPackages(parsed);
            AppLogger.Action("Updater", $"Checked app updates ({feed}): {parsed.StatusMessage}");
            return parsed;
        }
        catch (JsonException ex)
        {
            // Damaged, or the sign-in page of a hotel network. Kept as it is, the answer "nothing new since then" would lead back here every time
            lock (ETagSync) _cachedFeedUrl = _cachedFeedETag = _cachedFeedJson = null;
            AppLogger.Warn("Updater", "The list of releases could not be read", ex.Message);
            return new AppUpdateCheckResult(curVer, false, null, [], "The update server sent something else than the list of releases. Please try again later.", "Unreadable feed");
        }
        catch (TaskCanceledException)
        {
            return new AppUpdateCheckResult(curVer, false, null, [], "Update check timed out or was cancelled.", "Timeout");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "App update check failed", ex.Message);
            return new AppUpdateCheckResult(curVer, false, null, [], $"Could not reach update feed: {ex.Message}", ex.Message);
        }
    }

    /// <summary>A feed from the internet must not make the app start a file from this PC or from a network share.</summary>
    internal static AppUpdateCheckResult OnlyWebPackages(AppUpdateCheckResult result)
    {
        static AppReleaseInfo Web(AppReleaseInfo r) => Uri.TryCreate(r.DownloadUrl, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps ? r : r with { DownloadUrl = null };
        return result with { LatestRelease = result.LatestRelease is { } latest ? Web(latest) : null, NewerReleases = [.. result.NewerReleases.Select(Web)] };
    }

    public static AppUpdateCheckResult ParseFeedJson(string json, string currentVersion, bool includePreReleases)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new AppUpdateCheckResult(currentVersion, false, null, [], "Update feed returned empty content.", "Empty feed");

        using JsonDocument doc = JsonDocument.Parse(json);
        var releases = new List<AppReleaseInfo>();
        JsonElement root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in root.EnumerateArray())
                TryAddParsedRelease(item, releases);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("releases", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                    TryAddParsedRelease(item, releases);
            }
            else
            {
                TryAddParsedRelease(root, releases);
            }
        }

        List<AppReleaseInfo> eligible = releases
            .Where(r => !string.IsNullOrWhiteSpace(r.Version) && (includePreReleases || !r.IsPreRelease))
            .OrderByDescending(r => r.Version, Comparer<string>.Create(CompareVersions))
            .ToList();

        if (eligible.Count == 0)
            return new AppUpdateCheckResult(currentVersion, false, null, [], $"You are up to date (v{currentVersion}). No matching releases published yet.");

        AppReleaseInfo latest = eligible[0];
        List<AppReleaseInfo> newer = eligible
            .Where(r => CompareVersions(r.Version, currentVersion) > 0)
            .ToList();

        bool hasUpdate = newer.Count > 0;
        string status = hasUpdate
            ? (latest.IsPreRelease
                ? $"Pre-release update available: v{latest.Version} (you have v{currentVersion})"
                : $"Update available: v{latest.Version} (you have v{currentVersion})")
            : $"You are running the latest version (v{currentVersion}).";

        return new AppUpdateCheckResult(currentVersion, hasUpdate, latest, newer, status);
    }

    private static void TryAddParsedRelease(JsonElement el, List<AppReleaseInfo> list)
    {
        if (el.ValueKind != JsonValueKind.Object) return;
        if (GetBool(el, "draft")) return;

        string? verRaw = GetString(el, "version") ?? GetString(el, "tag_name");
        if (string.IsNullOrWhiteSpace(verRaw)) return;
        string ver = NormalizeVersionTag(verRaw);

        bool pre = GetBool(el, "prerelease") || GetBool(el, "isPreRelease") || ver.Contains('-', StringComparison.Ordinal);
        string title = GetString(el, "title") ?? GetString(el, "name") ?? $"KoraKagaz v{ver}";
        string changelog = GetString(el, "changelog") ?? GetString(el, "notes") ?? GetString(el, "body") ?? string.Empty;
        string? pageUrl = GetString(el, "releasePageUrl") ?? GetString(el, "html_url");

        DateTimeOffset? pub = null;
        string? pubStr = GetString(el, "publishedAt") ?? GetString(el, "published_at") ?? GetString(el, "created_at");
        if (!string.IsNullOrWhiteSpace(pubStr) && DateTimeOffset.TryParse(pubStr, out DateTimeOffset dto))
            pub = dto;

        string? dlUrl = GetString(el, "downloadUrl") ?? GetString(el, "download_url") ?? GetString(el, "installerUrl");
        string? sha256 = NormalizeSha256(GetString(el, "sha256") ?? GetString(el, "digest"));
        long size = Math.Max(0, GetLong(el, "fileSizeBytes") ?? GetLong(el, "size") ?? 0);
        string? assetName = GetString(el, "assetName");

        // GitHub Releases assets[] auto-selection: prefer win-x64 Setup .exe -> any x64 .exe -> .msi -> portable .zip
        if (el.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            if (string.IsNullOrWhiteSpace(dlUrl))
            {
                string? topLevelSha256 = sha256;
                long topLevelSize = size;
                int bestScore = -1;
                foreach (JsonElement a in assets.EnumerateArray())
                {
                    string? name = GetString(a, "name");
                    string? url = GetString(a, "browser_download_url");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                    int score = ScoreAssetName(name);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        dlUrl = url;
                        assetName = name;
                        long? assetSize = GetLong(a, "size");
                        size = assetSize is > 0 ? assetSize.Value : topLevelSize;
                        string? assetDigest = NormalizeSha256(GetString(a, "digest"));
                        sha256 = !string.IsNullOrWhiteSpace(assetDigest) ? assetDigest : topLevelSha256;
                    }
                }
            }
            else if (size <= 0 || string.IsNullOrWhiteSpace(assetName))
            {
                foreach (JsonElement a in assets.EnumerateArray())
                {
                    string? url = GetString(a, "browser_download_url");
                    if (!string.Equals(url, dlUrl, StringComparison.OrdinalIgnoreCase)) continue;
                    assetName ??= GetString(a, "name");
                    long? assetSize = GetLong(a, "size");
                    if (size <= 0 && assetSize is > 0) size = assetSize.Value;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(assetName) && !string.IsNullOrWhiteSpace(dlUrl))
        {
            try
            {
                string cand = Path.GetFileName(Uri.TryCreate(dlUrl, UriKind.Absolute, out Uri? u) ? u.LocalPath : dlUrl);
                if (!string.IsNullOrWhiteSpace(cand)) assetName = cand;
            }
            catch (Exception) { /* Non-fatal URL filename hint */ }
        }

        if (string.IsNullOrWhiteSpace(sha256) && !string.IsNullOrWhiteSpace(changelog))
        {
            Match mSha = Regex.Match(changelog, @"(?:sha-?256)\s*[:=]\s*`?([0-9a-fA-F]{64})`?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (mSha.Success)
                sha256 = mSha.Groups[1].Value.ToLowerInvariant();
        }

        list.Add(new AppReleaseInfo(ver, title, changelog.Trim(), pub, pre, dlUrl, sha256, pageUrl, size, assetName));
    }

    private static int ScoreAssetName(string name)
    {
        string n = name.ToLowerInvariant();
        if (n.EndsWith(".sha256", StringComparison.Ordinal) || n.EndsWith(".sig", StringComparison.Ordinal) || n.EndsWith(".cer", StringComparison.Ordinal) || n.EndsWith(".txt", StringComparison.Ordinal) || n.EndsWith(".pdb", StringComparison.Ordinal))
            return -1;
        if (n.Contains("arm64") || n.Contains("x86") || n.Contains("win32") || n.Contains("linux") || n.Contains("macos"))
            return -1;
        if (n.EndsWith(".exe", StringComparison.Ordinal))
            return (n.Contains("setup") || n.Contains("installer") ? 100 : 80)
                 + (n.Contains("x64") || n.Contains("win-x64") ? 20 : 0)
                 + (n.Contains("korakagaz") ? 5 : 0);
        if (n.EndsWith(".msi", StringComparison.Ordinal))
            return 70 + (n.Contains("x64") ? 15 : 0);
        if (n.EndsWith(".zip", StringComparison.Ordinal) && (n.Contains("portable") || n.Contains("win-x64") || n.Contains("x64")))
            return 50 + (n.Contains("portable") ? 10 : 0);
        return -1;
    }

    private static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) s = s[7..].Trim();
        return Regex.IsMatch(s, "^[0-9a-fA-F]{64}$") ? s.ToLowerInvariant() : null;
    }

    public static string BuildCombinedChangelog(IReadOnlyList<AppReleaseInfo> releases)
    {
        if (releases.Count == 0)
            return $"KoraKagaz v{CurrentVersion}\n\n• Open-source, local-first native PDF studio for Windows\n• Zero cloud uploads, zero subscriptions, zero telemetry.";

        var sb = new StringBuilder();
        for (int i = 0; i < releases.Count; i++)
        {
            AppReleaseInfo r = releases[i];
            if (i > 0) sb.AppendLine().AppendLine("────────────────────────────────────────────").AppendLine();
            string badge = r.IsPreRelease ? "  [PRE-RELEASE]" : "";
            string date = r.PublishedAt is DateTimeOffset d ? $"  •  {WindowsDateTime.FormatDate(d.LocalDateTime)}" : "";
            sb.AppendLine($"v{r.Version}{badge}{date}");
            if (!string.IsNullOrWhiteSpace(r.Title) && !r.Title.Contains(r.Version, StringComparison.OrdinalIgnoreCase))
                sb.AppendLine(r.Title);
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(r.Changelog) ? "• Bug fixes and stability improvements." : r.Changelog);
        }
        return sb.ToString().TrimEnd();
    }

    public static async Task<string> DownloadAndVerifyInstallerAsync(
        AppReleaseInfo release,
        IProgress<(long Received, long? Total)>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
            throw new InvalidOperationException("This release does not include a direct Windows installer download URL.");

        if (string.IsNullOrWhiteSpace(release.Sha256))
            throw new InvalidDataException("This release has no checksum, so the app cannot tell whether the download is the real one. Nothing was downloaded. Please use the release page in your browser.");

        string dl = release.DownloadUrl.Trim();
        string updateDir = Path.Combine(Path.GetTempPath(), "KoraKagaz_Updates", Guid.NewGuid().ToString("N")); // an installer also loads files that lie beside it
        try { Directory.Delete(Path.GetDirectoryName(updateDir)!, recursive: true); } // earlier downloads
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* None, or one is still running */ }
        Directory.CreateDirectory(updateDir);

        bool isLocal = Path.IsPathRooted(dl) || dl.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        string rawName;
        if (isLocal)
        {
            string localSrc = dl.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(dl).LocalPath : dl;
            if (!File.Exists(localSrc))
                throw new FileNotFoundException("Local update package not found.", localSrc);
            rawName = Path.GetFileName(localSrc);
        }
        else
        {
            if (PdfSignatureService.StrictOfflineRevocation)
                throw new InvalidOperationException("The app is set to stay offline (Settings, Privacy & Updates), so it does not download new versions.");
            if (!Uri.TryCreate(dl, UriKind.Absolute, out Uri? uri) || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refused insecure download URL (HTTPS required).");
            rawName = Path.GetFileName(uri.LocalPath);
        }

        string safeName = Regex.Replace(string.IsNullOrWhiteSpace(rawName) ? $"KoraKagaz_Setup_{release.Version}_x64.exe" : rawName, @"[^A-Za-z0-9._-]", "_");
        string ext = Path.GetExtension(safeName).ToLowerInvariant();
        if (ext is not (".exe" or ".msi" or ".zip"))
            throw new InvalidOperationException($"Unsupported update package type '{ext}'. Expected .exe, .msi, or .zip.");

        string destPath = Path.Combine(updateDir, safeName);
        string tempPath = destPath + $".{Guid.NewGuid():N}.part";

        try
        {
            if (isLocal)
            {
                string localSrc = dl.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(dl).LocalPath : dl;
                long total = new FileInfo(localSrc).Length;
                using FileStream src = File.OpenRead(localSrc);
                using FileStream dst = File.Create(tempPath);
                await CopyWithProgressAsync(src, dst, total, progress, ct).ConfigureAwait(false);
            }
            else
            {
                using var dlClient = new HttpClient(WebForTest ?? new HttpClientHandler { AllowAutoRedirect = true }, disposeHandler: WebForTest is null) { Timeout = TimeSpan.FromMinutes(10) };
                dlClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KoraKagaz", CurrentVersion));
                using HttpResponseMessage resp = await dlClient.GetAsync(dl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.RequestMessage?.RequestUri is Uri finalDlUri &&
                    !string.Equals(finalDlUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Refused insecure redirect during update download (HTTPS required).");
                }
                resp.EnsureSuccessStatusCode();
                long? contentLen = resp.Content.Headers.ContentLength;
                long? total = (contentLen is long cl && cl > 0)
                    ? cl
                    : (release.FileSizeBytes > 0 ? release.FileSizeBytes : null);
                using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using FileStream dst = File.Create(tempPath);
                await CopyWithProgressAsync(src, dst, total, progress, ct).ConfigureAwait(false);
            }

            VerifyChecksum(tempPath, release.Sha256);

            SafeFile.CommitTempFile(tempPath, destPath);
            AppLogger.Action("Updater", $"Downloaded update package v{release.Version} -> '{destPath}'");
            return destPath;
        }
        catch
        {
            SafeFile.TryDelete(tempPath, "Updater");
            throw;
        }
    }

    /// <summary>Launches the downloaded installer and returns true when KoraKagaz should shut down so files unlock cleanly.</summary>
    public static bool LaunchDownloadedPackage(string packagePath, string? sha256)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            throw new FileNotFoundException("Downloaded update package not found.", packagePath);
        // Checked again right before the start, and nobody can change the file in between.
        using FileStream held = new(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        VerifyChecksum(packagePath, sha256);
        string ext = Path.GetExtension(packagePath).ToLowerInvariant();
        if (ext == ".exe")
        {
            Outside.Start(new ProcessStartInfo(packagePath, "/CLOSEAPPLICATIONS") { UseShellExecute = true });
            return true;
        }
        if (ext == ".msi")
        {
            string safeMsi = packagePath.Replace("\"", "");
            Outside.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{safeMsi}\"") { UseShellExecute = true });
            return true;
        }
        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        psi.ArgumentList.Add("/select," + packagePath);
        Outside.Start(psi);
        return false;
    }

    private static void VerifyChecksum(string path, string? expected)
    {
        if (!string.Equals(ComputeSha256Hex(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded update is not the file that was published, so it was not started. Please try again later or use the release page in your browser.");
    }

    internal static string ComputeSha256Hex(string filePath)
    {
        using FileStream fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task CopyWithProgressAsync(Stream src, Stream dst, long? total, IProgress<(long, long?)>? progress, CancellationToken ct)
    {
        byte[] buf = new byte[81920];
        long received = 0;
        int read;
        while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            progress?.Report((received, total));
        }
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool GetBool(JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b) && b));

    private static long? GetLong(JsonElement el, string prop)
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l) ? l : null;
}
