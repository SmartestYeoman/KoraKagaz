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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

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
/// Respects Strict Offline Mode; verifies HTTPS and optional SHA-256 before launching installers.
/// </summary>
public static class AppUpdaterService
{
    // Set to the official GitHub repository / Releases API / latest.json HTTPS URL once published.
    public const string OfficialFeedUrl = "https://github.com/SmartestYeoman/KoraKagaz";
    public const int DefaultAutoCheckIntervalHours = 1;

    private static readonly string FeedCacheFilePath = AppDataPaths.GetPath("update_feed_cache.json");

    public static bool AutoCheckEnabled { get; set; } = true;
    public static bool IncludePreReleases { get; set; } = true;
    public static string SkippedVersion { get; set; } = string.Empty;
    public static DateTime? LastCheckedUtc { get; set; }

    private static readonly HttpClient SharedHttp = CreateHttpClient();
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

    internal static void SavePersistedFeedCache(string url, string etag, string json, string? customCachePath = null)
    {
        string cachePath = customCachePath ?? FeedCacheFilePath;
        string tmp = cachePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, cachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "Could not persist update feed cache", ex.Message);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp cleanup */ } }
        }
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
            if (v is null) return "2.2.0";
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

        Match ghRepo = Regex.Match(s, @"^https://github\.com/([^/\s]+)/([^/\s#?]+?)(?:\.git)?(?:/releases(?:/latest)?)?/?$", RegexOptions.IgnoreCase);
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
                "Strict air-gapped offline mode is enabled — online update checks are paused.");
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

                using HttpResponseMessage resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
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
                        SavePersistedFeedCache(reqUrl, etag, json);
                    }
                }
            }

            LastCheckedUtc = DateTime.UtcNow;
            AppUpdateCheckResult parsed = ParseFeedJson(json, curVer, allowPre);
            AppLogger.Action("Updater", $"Checked app updates ({feed}): {parsed.StatusMessage}");
            return parsed;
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
            Match mSha = Regex.Match(changelog, @"(?:sha-?256)\s*[:=]\s*`?([0-9a-fA-F]{64})`?", RegexOptions.IgnoreCase);
            if (mSha.Success)
                sha256 = mSha.Groups[1].Value.ToLowerInvariant();
        }

        list.Add(new AppReleaseInfo(ver, title, changelog.Trim(), pub, pre, dlUrl, sha256, pageUrl, size, assetName));
    }

    private static int ScoreAssetName(string name)
    {
        string n = name.ToLowerInvariant();
        if (n.EndsWith(".sha256") || n.EndsWith(".sig") || n.EndsWith(".cer") || n.EndsWith(".txt") || n.EndsWith(".pdb"))
            return -1;
        if (n.Contains("arm64") || n.Contains("x86") || n.Contains("win32") || n.Contains("linux") || n.Contains("macos"))
            return -1;
        if (n.EndsWith(".exe"))
            return (n.Contains("setup") || n.Contains("installer") ? 100 : 80)
                 + (n.Contains("x64") || n.Contains("win-x64") ? 20 : 0)
                 + (n.Contains("korakagaz") ? 5 : 0);
        if (n.EndsWith(".msi"))
            return 70 + (n.Contains("x64") ? 15 : 0);
        if (n.EndsWith(".zip") && (n.Contains("portable") || n.Contains("win-x64") || n.Contains("x64")))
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

        string dl = release.DownloadUrl.Trim();
        string updateDir = Path.Combine(Path.GetTempPath(), "KoraKagaz_Updates");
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
                throw new InvalidOperationException("Strict air-gapped offline mode is enabled — update downloads are disabled.");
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
                using var dlClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(10) };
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

            if (!string.IsNullOrWhiteSpace(release.Sha256))
            {
                string actual = ComputeSha256Hex(tempPath);
                if (!string.Equals(actual, release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 verification failed!\nExpected: {release.Sha256}\nActual:   {actual}");
            }

            File.Move(tempPath, destPath, overwrite: true);
            AppLogger.Action("Updater", $"Downloaded update package v{release.Version} -> '{destPath}'");
            return destPath;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (Exception) { /* Best-effort temp file cleanup */ }
            throw;
        }
    }

    /// <summary>Launches the downloaded installer and returns true when KoraKagaz should shut down so files unlock cleanly.</summary>
    public static bool LaunchDownloadedPackage(string packagePath)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            throw new FileNotFoundException("Downloaded update package not found.", packagePath);
        string ext = Path.GetExtension(packagePath).ToLowerInvariant();
        if (ext == ".exe")
        {
            Process.Start(new ProcessStartInfo(packagePath, "/CLOSEAPPLICATIONS") { UseShellExecute = true });
            return true;
        }
        if (ext == ".msi")
        {
            string safeMsi = packagePath.Replace("\"", "");
            Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{safeMsi}\"") { UseShellExecute = true });
            return true;
        }
        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        psi.ArgumentList.Add("/select," + packagePath);
        Process.Start(psi);
        return false;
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

/// <summary>
/// Interactive KoraKagaz App Update &amp; Changelog popup dialog.
/// Displays version diff, release notes, pre-release channel toggle, live download progress, and 1-click install.
/// </summary>
public sealed class AppUpdateDialog : FluentWindow
{
    private readonly TextBlock _headlineText;
    private readonly TextBlock _subStatusText;
    private readonly Border _channelBadge;
    private readonly TextBlock _channelBadgeText;
    private readonly TextBox _changelogBox;
    private readonly StackPanel _progressPanel;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _progressLabel;
    private readonly CheckBox _chkAutoCheck;
    private readonly CheckBox _chkPreRelease;
    private readonly Button _checkNowBtn;
    private readonly Button _releasePageBtn;
    private readonly Button _skipBtn;
    private readonly Button _primaryBtn;
    private readonly Button _closeBtn;
    private readonly Func<bool>? _confirmBeforeInstall;
    private readonly Action? _onPreferencesChanged;

    private AppUpdateCheckResult? _result;
    private CancellationTokenSource? _opCts;
    private bool _isBusy;
    private bool _isClosed;

    public AppUpdateCheckResult? LatestCheckResult => _result;

    public AppUpdateDialog(AppUpdateCheckResult? initialResult = null, bool autoCheckOnOpen = false, Func<bool>? confirmBeforeInstall = null, Action? onPreferencesChanged = null)
    {
        _confirmBeforeInstall = confirmBeforeInstall;
        _onPreferencesChanged = onPreferencesChanged;
        Grid body = DialogChrome.CreateShell(this, "KoraKagaz — App Updates & Changelog", 660, 510, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // header card
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // changelog label
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // changelog viewer
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // download progress
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // feed & preferences
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer

        // 1. Version & status card
        var headerCard = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        headerCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        headerCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var hdrDock = new DockPanel { LastChildFill = true };
        _channelBadgeText = new TextBlock { Text = "UP TO DATE", FontSize = 9.5, FontWeight = FontWeights.Bold };
        _channelBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
        _channelBadge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Child = _channelBadgeText
        };
        _channelBadge.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
        _channelBadge.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");
        DockPanel.SetDock(_channelBadge, Dock.Right);
        hdrDock.Children.Add(_channelBadge);

        var hdrStack = new StackPanel();
        _headlineText = new TextBlock { Text = $"KoraKagaz v{AppUpdaterService.CurrentVersion}", FontSize = 15, FontWeight = FontWeights.SemiBold };
        _subStatusText = new TextBlock { Text = "Click 'Check Now' to check for new builds and changelogs.", FontSize = 11.8, Opacity = 0.78, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        hdrStack.Children.Add(_headlineText);
        hdrStack.Children.Add(_subStatusText);
        hdrDock.Children.Add(hdrStack);
        headerCard.Child = hdrDock;
        Grid.SetRow(headerCard, 0);
        body.Children.Add(headerCard);

        // 2. Changelog header + scrollable release notes viewer
        var clLabel = DialogChrome.SectionLabel("Release Notes & Changelog");
        Grid.SetRow(clLabel, 1);
        body.Children.Add(clLabel);

        _changelogBox = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontSize = 12,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Text = AppUpdaterService.BuildCombinedChangelog([])
        };
        Grid.SetRow(_changelogBox, 2);
        body.Children.Add(_changelogBox);

        // 3. Download progress panel (collapsed until downloading)
        _progressPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
        _progressLabel = new TextBlock { Text = "Downloading update...", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        _progressBar = new ProgressBar { Height = 7, Minimum = 0, Maximum = 100, Value = 0 };
        _progressPanel.Children.Add(_progressLabel);
        _progressPanel.Children.Add(_progressBar);
        Grid.SetRow(_progressPanel, 3);
        body.Children.Add(_progressPanel);

        // 4. Compact update preferences strip
        var prefsCard = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 10)
        };
        prefsCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        prefsCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var prefsDock = new DockPanel { LastChildFill = true };
        _checkNowBtn = new Button { Content = "Check Now", Padding = new Thickness(12, 5, 12, 5), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(_checkNowBtn, Dock.Right);
        prefsDock.Children.Add(_checkNowBtn);

        var checksWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        _chkAutoCheck = new CheckBox
        {
            Content = "Auto-check on startup",
            IsChecked = AppUpdaterService.AutoCheckEnabled,
            FontSize = 11.8,
            Margin = new Thickness(0, 0, 18, 0)
        };
        _chkPreRelease = new CheckBox
        {
            Content = "Include pre-release / test builds",
            IsChecked = AppUpdaterService.IncludePreReleases,
            FontSize = 11.8
        };
        _chkAutoCheck.Checked += (_, _) => { AppUpdaterService.AutoCheckEnabled = true; _onPreferencesChanged?.Invoke(); };
        _chkAutoCheck.Unchecked += (_, _) => { AppUpdaterService.AutoCheckEnabled = false; _onPreferencesChanged?.Invoke(); };
        _chkPreRelease.Checked += (_, _) => { AppUpdaterService.IncludePreReleases = true; _onPreferencesChanged?.Invoke(); };
        _chkPreRelease.Unchecked += (_, _) => { AppUpdaterService.IncludePreReleases = false; _onPreferencesChanged?.Invoke(); };
        checksWrap.Children.Add(_chkAutoCheck);
        checksWrap.Children.Add(_chkPreRelease);
        prefsDock.Children.Add(checksWrap);
        prefsCard.Child = prefsDock;
        Grid.SetRow(prefsCard, 4);
        body.Children.Add(prefsCard);

        // 5. Footer action row
        var footer = new DockPanel { LastChildFill = false };
        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        _releasePageBtn = new Button { Content = "Release Page", Padding = new Thickness(11, 6, 11, 6), FontSize = 11.8, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
        _skipBtn = new Button { Content = "Skip Version", Padding = new Thickness(11, 6, 11, 6), FontSize = 11.8, Visibility = Visibility.Collapsed };
        leftBtns.Children.Add(_releasePageBtn);
        leftBtns.Children.Add(_skipBtn);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        _closeBtn = new Button { Content = "Close", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        _closeBtn.Click += (_, _) =>
        {
            if (_isBusy)
            {
                _opCts?.Cancel();
                return;
            }
            Close();
        };
        _primaryBtn = new Button
        {
            Content = "Check for Updates",
            IsDefault = true,
            Padding = new Thickness(16, 6, 16, 6),
            FontWeight = FontWeights.SemiBold
        };
        rightBtns.Children.Add(_closeBtn);
        rightBtns.Children.Add(_primaryBtn);

        DockPanel.SetDock(leftBtns, Dock.Left);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footer.Children.Add(leftBtns);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 5);
        body.Children.Add(footer);

        // Event wiring
        _checkNowBtn.Click += async (_, _) => await RunCheckAsync();
        _primaryBtn.Click += async (_, _) =>
        {
            if (_result is { IsUpdateAvailable: true, LatestRelease: not null })
                await DownloadAndInstallAsync(_result.LatestRelease);
            else
                await RunCheckAsync();
        };
        _skipBtn.Click += (_, _) =>
        {
            if (_result?.LatestRelease is AppReleaseInfo r)
            {
                AppUpdaterService.SkippedVersion = r.Version;
                _onPreferencesChanged?.Invoke();
                AppLogger.Action("Updater", $"User skipped app update v{r.Version}");
                Close();
            }
        };
        _releasePageBtn.Click += (_, _) =>
        {
            string? url = _result?.LatestRelease?.ReleasePageUrl;
            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps)
            {
                try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception ex) { AppLogger.Warn("Updater", "Could not open release page URL", ex.Message); }
            }
        };
        Closed += (_, _) =>
        {
            _isClosed = true;
            _opCts?.Cancel();
            _opCts?.Dispose();
            _opCts = null;
        };

        if (initialResult is not null)
            ApplyCheckResult(initialResult);

        Loaded += async (_, _) =>
        {
            if (!_isClosed && autoCheckOnOpen && initialResult is null)
                await RunCheckAsync();
        };
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _isBusy = busy;
        if (_isClosed) return;
        _checkNowBtn.IsEnabled = !busy;
        _primaryBtn.IsEnabled = !busy;
        _skipBtn.IsEnabled = !busy;
        _closeBtn.Content = busy ? "Cancel" : (_result?.IsUpdateAvailable == true ? "Remind Me Later" : "Close");
        if (status is not null) _subStatusText.Text = status;
    }

    private async Task RunCheckAsync()
    {
        if (_isBusy || _isClosed) return;
        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        CancellationToken ct = _opCts.Token;

        SetBusy(true, "Checking for KoraKagaz updates...");
        _channelBadgeText.Text = "CHECKING";
        try
        {
            AppUpdateCheckResult res = await AppUpdaterService.CheckForUpdatesAsync(
                includePreReleases: _chkPreRelease.IsChecked == true,
                ct: ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            ApplyCheckResult(res);
        }
        catch (OperationCanceledException) { }
        finally
        {
            SetBusy(false);
        }
    }

    private void ApplyCheckResult(AppUpdateCheckResult res)
    {
        _result = res;
        if (res.IsUpdateAvailable && res.LatestRelease is AppReleaseInfo latest)
        {
            _headlineText.Text = $"Update Available: v{latest.Version}  (Installed: v{res.CurrentVersion})";
            string formattedSize = AppUpdaterService.FormatFileSize(latest.FileSizeBytes);
            string assetTxt = !string.IsNullOrWhiteSpace(latest.AssetName) ? $"  •  {latest.AssetName}" : "";
            string sizeTxt = !string.IsNullOrEmpty(formattedSize) ? $"  •  {formattedSize}" : "";
            string dateTxt = latest.PublishedAt is DateTimeOffset d ? $"  •  {WindowsDateTime.FormatDate(d.LocalDateTime)}" : "";
            _subStatusText.Text = $"{latest.Title}{dateTxt}{sizeTxt}{assetTxt}";
            _channelBadgeText.Text = latest.IsPreRelease ? "PRE-RELEASE UPDATE" : "NEW UPDATE";
            _changelogBox.Text = AppUpdaterService.BuildCombinedChangelog(res.NewerReleases.Count > 0 ? res.NewerReleases : [latest]);
            _primaryBtn.Content = string.IsNullOrWhiteSpace(latest.DownloadUrl) ? "Open Release Page" : "Download & Install Now";
            _primaryBtn.IsEnabled = !string.IsNullOrWhiteSpace(latest.DownloadUrl) || !string.IsNullOrWhiteSpace(latest.ReleasePageUrl);
            _skipBtn.Visibility = Visibility.Visible;
            _releasePageBtn.Visibility = string.IsNullOrWhiteSpace(latest.ReleasePageUrl) ? Visibility.Collapsed : Visibility.Visible;
            _closeBtn.Content = "Remind Me Later";
        }
        else
        {
            _headlineText.Text = $"KoraKagaz v{res.CurrentVersion}";
            _subStatusText.Text = res.StatusMessage;
            _channelBadgeText.Text = res.ErrorMessage is null ? "UP TO DATE" : "OFFLINE / INFO";
            _changelogBox.Text = res.LatestRelease is not null
                ? AppUpdaterService.BuildCombinedChangelog([res.LatestRelease])
                : AppUpdaterService.BuildCombinedChangelog([]);
            _primaryBtn.Content = "Check for Updates";
            _primaryBtn.IsEnabled = true;
            _skipBtn.Visibility = Visibility.Collapsed;
            _releasePageBtn.Visibility = string.IsNullOrWhiteSpace(res.LatestRelease?.ReleasePageUrl) ? Visibility.Collapsed : Visibility.Visible;
            _closeBtn.Content = "Close";
        }
    }

    private async Task DownloadAndInstallAsync(AppReleaseInfo release)
    {
        if (_isBusy || _isClosed) return;
        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
        {
            if (!string.IsNullOrWhiteSpace(release.ReleasePageUrl) && Uri.TryCreate(release.ReleasePageUrl, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps)
            {
                try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception ex) { AppLogger.Warn("Updater", "Could not open release page URL", ex.Message); }
            }
            return;
        }

        if (_confirmBeforeInstall is not null && !_confirmBeforeInstall())
            return;

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        CancellationToken ct = _opCts.Token;

        _progressPanel.Visibility = Visibility.Visible;
        _progressBar.IsIndeterminate = false;
        _progressBar.Value = 0;
        _progressLabel.Text = $"Downloading KoraKagaz v{release.Version}...";
        SetBusy(true, $"Downloading update v{release.Version}...");

        try
        {
            var prog = new Progress<(long Received, long? Total)>(p =>
            {
                if (_isClosed) return;
                string recFmt = AppUpdaterService.FormatFileSize(Math.Max(1, p.Received));
                if (p.Total is long tot && tot > 0)
                {
                    double pct = Math.Clamp(p.Received * 100.0 / tot, 0, 100);
                    _progressBar.IsIndeterminate = false;
                    _progressBar.Value = pct;
                    _progressLabel.Text = $"Downloading v{release.Version}: {recFmt} / {AppUpdaterService.FormatFileSize(tot)} ({pct:0}%)";
                }
                else
                {
                    _progressBar.IsIndeterminate = true;
                    _progressLabel.Text = $"Downloading v{release.Version}: {recFmt}...";
                }
            });

            string pkgPath = await AppUpdaterService.DownloadAndVerifyInstallerAsync(release, prog, ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 100;
            _progressLabel.Text = string.IsNullOrWhiteSpace(release.Sha256)
                ? "Download complete — launching installer..."
                : "SHA-256 verified — launching installer...";

            bool shouldShutdown = AppUpdaterService.LaunchDownloadedPackage(pkgPath);
            if (shouldShutdown)
            {
                Close();
                Application.Current?.Shutdown();
            }
            else
            {
                MessageBox.Show(this, $"Downloaded portable update package to:\n{pkgPath}\n\nExtract the ZIP over your KoraKagaz folder after closing the app.", "Update Downloaded", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                _progressPanel.Visibility = Visibility.Collapsed;
                _subStatusText.Text = "Update download cancelled.";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Updater", $"Update download/install failed for v{release.Version}", ex);
            if (!_isClosed)
            {
                _progressPanel.Visibility = Visibility.Collapsed;
                MessageBox.Show(this, $"Could not download or verify update:\n\n{ex.Message}", "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
                _subStatusText.Text = "Download failed — you can retry or open the release page.";
            }
        }
        finally
        {
            SetBusy(false);
        }
    }
}
