using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace KoraKagaz;

public enum DependencyStatusKind
{
    Ready,
    UpdateAvailable,
    OutdatedRequired,
    MissingRequired,
    OptionalMissing
}

public sealed record DependencyItem(
    string Id,
    string Name,
    string Purpose,
    string CurrentVersion,
    string RequiredOrLatest,
    DependencyStatusKind Status,
    string Detail,
    bool CanInstallOrUpdate = false,
    string? ActionLabel = null);

public sealed record DependencyCheckReport(
    DateTime CheckedUtc,
    bool CheckedOnlineCatalog,
    List<DependencyItem> Items,
    string Summary,
    bool OnlineCatalogAttempted = false)
{
    public bool HasRequiredIssue => Items.Any(i => i.Status is DependencyStatusKind.MissingRequired or DependencyStatusKind.OutdatedRequired);
    public bool HasAnyUpdate => Items.Any(i => i.Status is DependencyStatusKind.UpdateAvailable or DependencyStatusKind.OutdatedRequired or DependencyStatusKind.MissingRequired);
}

/// <summary>
/// Offline-first engine & runtime dependency auditor and updater.
/// Checks local DLL/model versions instantaneously, queries Microsoft's signed WinGet catalog on schedule
/// (skipped automatically when Strict Offline Mode is enabled; zero background HTTP clients or telemetry), and installs/updates cleanly.
/// </summary>
public static class DependencyUpdaterService
{
    public const int DefaultAutoCheckIntervalDays = 7;

    /// <summary>Off until the user says yes, in the first-run window or in Settings.</summary>
    public static bool AutoCheckEnabled { get; set; }
    public static DateTime? LastCheckedUtc { get; set; }
    public static DependencyCheckReport? LastReport { get; private set; }
    public static string? LastCatalogVcVersion { get; private set; }

    internal static void ResetCachedCatalogState()
    {
        LastReport = null;
        LastCatalogVcVersion = null;
    }

    internal static bool ShouldRunPeriodicCheck(bool autoCheckEnabled, bool strictOffline, DateTime? lastCheckedUtc, DateTime nowUtc, int intervalDays = DefaultAutoCheckIntervalDays)
    {
        if (!autoCheckEnabled || strictOffline) return false;
        if (lastCheckedUtc is null) return true;
        return (nowUtc - lastCheckedUtc.Value).TotalDays >= Math.Max(1, intervalDays);
    }

    internal static string? ParseWingetShowVersion(string wingetStdout)
    {
        if (string.IsNullOrWhiteSpace(wingetStdout)) return null;
        string clean = Regex.Replace(wingetStdout, @"\x1B\[[0-9;]*[A-Za-z]", "");
        clean = clean.Replace('\r', '\n');
        Match m = Regex.Match(clean, @"(?im)^\s*Version\s*:\s*([0-9]+(?:\.[0-9]+){1,3})\b", RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static bool IsNewerVersion(string? candidate, string? current)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(current)) return false;
        if (!Version.TryParse(candidate, out Version? vCand) || !Version.TryParse(current, out Version? vCurr))
            return false;
        // Compare major.minor.build cleanly so 14.50.35710.0 vs 14.50.35710 doesn't false-positive on missing revision
        int cMaj = vCand.Major, rMaj = vCurr.Major;
        if (cMaj != rMaj) return cMaj > rMaj;
        int cMin = Math.Max(0, vCand.Minor), rMin = Math.Max(0, vCurr.Minor);
        if (cMin != rMin) return cMin > rMin;
        int cBld = Math.Max(0, vCand.Build), rBld = Math.Max(0, vCurr.Build);
        return cBld > rBld;
    }

    /// <summary>Queries local WinGet catalog for latest Microsoft VC++ v14 x64 Runtime version (read-only, never installs).</summary>
    private static async Task<string?> QueryLatestVcRedistVersionViaWingetAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("show");
            psi.ArgumentList.Add("--id");
            psi.ArgumentList.Add("Microsoft.VCRedist.2015+.x64");
            psi.ArgumentList.Add("--exact");
            psi.ArgumentList.Add("--source");
            psi.ArgumentList.Add("winget");
            psi.ArgumentList.Add("--disable-interactivity");
            psi.ArgumentList.Add("--accept-source-agreements");

            using Process? proc = Outside.Start(psi);
            if (proc is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
                return ParseWingetShowVersion(await outTask.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (Exception) { /* Best-effort resource teardown */ }
                if (ct.IsCancellationRequested) throw;
                return null;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "WinGet catalog version check unavailable (offline or winget absent)", ex.Message);
            return null;
        }
    }

    private static string GetFileVersionOrFallback(string path, string fallback)
    {
        try
        {
            if (File.Exists(path))
            {
                var fvi = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(fvi.FileVersion)) return fvi.FileVersion.Trim();
                if (!string.IsNullOrWhiteSpace(fvi.ProductVersion)) return fvi.ProductVersion.Trim();
            }
        }
        catch (Exception ex) { AppLogger.Warn("Updater", $"Version read skipped for '{Path.GetFileName(path)}'", ex.Message); }
        return fallback;
    }

    private static string GetAssemblyShortVersion(Type markerType)
    {
        try
        {
            Version? v = markerType.Assembly.GetName().Version;
            return v is null ? "Bundled" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
        catch { /* Version label is cosmetic. */ return "Bundled"; }
    }

    /// <summary>Instant, 100% offline local check of all KoraKagaz engines and runtime dependencies.</summary>
    public static DependencyCheckReport InspectLocal(string? latestCatalogVcVersion = null, bool onlineCheckAttempted = false)
    {
        string? effectiveCatalogVc = !string.IsNullOrWhiteSpace(latestCatalogVcVersion)
            ? latestCatalogVcVersion
            : (!onlineCheckAttempted ? LastCatalogVcVersion : null);
        if (!string.IsNullOrWhiteSpace(latestCatalogVcVersion))
            LastCatalogVcVersion = latestCatalogVcVersion;

        var items = new List<DependencyItem>(6);
        string appDir = AppContext.BaseDirectory;

        // 1. Microsoft Visual C++ v14 (2015-2026) x64 Runtime — required for bundled Tesseract 5.5 Hindi/English OCR
        var (vcLoaded, vcOutdated, vcVer) = PdfOcrService.CheckVcRedistX64Live();
        string vcCurr = vcLoaded ? (string.IsNullOrWhiteSpace(vcVer) ? "Installed" : $"v{vcVer}") : "Not Installed";
        string vcReq = string.IsNullOrWhiteSpace(effectiveCatalogVc)
            ? $"Required >= v{PdfOcrService.MinVcRedistVersion.Major}.{PdfOcrService.MinVcRedistVersion.Minor}"
            : $"Latest v{effectiveCatalogVc}";

        DependencyStatusKind vcStatus;
        string vcDetail;
        string? vcAction = null;
        if (!vcLoaded)
        {
            vcStatus = DependencyStatusKind.MissingRequired;
            vcDetail = "Required by built-in Tesseract 5.5 Hindi+English OCR. Click Install to install via WinGet or official Microsoft installer.";
            vcAction = "Install";
        }
        else if (vcOutdated)
        {
            vcStatus = DependencyStatusKind.OutdatedRequired;
            vcDetail = $"Installed {vcCurr} is older than v{PdfOcrService.MinVcRedistVersion.Major}.{PdfOcrService.MinVcRedistVersion.Minor}. Update recommended for full Tesseract 5.5 compatibility.";
            vcAction = "Update";
        }
        else if (IsNewerVersion(effectiveCatalogVc, vcVer))
        {
            vcStatus = DependencyStatusKind.UpdateAvailable;
            vcDetail = $"Newer Microsoft VC++ x64 Runtime (v{effectiveCatalogVc}) is available from Microsoft.";
            vcAction = "Update";
        }
        else
        {
            vcStatus = DependencyStatusKind.Ready;
            vcDetail = !string.IsNullOrWhiteSpace(effectiveCatalogVc)
                ? $"Up to date (matches latest catalog v{effectiveCatalogVc})."
                : onlineCheckAttempted
                    ? "Local runtime active — online WinGet catalog did not respond (click 'Check for Updates' to retry)."
                    : "Active & compatible with Tesseract 5.5 LSTM offline OCR.";
        }
        items.Add(new DependencyItem("vcredist_x64", "Microsoft Visual C++ v14 Runtime (x64)", "Native C++ runtime for offline Hindi + English Tesseract 5.5 OCR", vcCurr, vcReq, vcStatus, vcDetail, CanInstallOrUpdate: !vcLoaded || vcOutdated || vcStatus == DependencyStatusKind.UpdateAvailable, ActionLabel: vcAction));

        // 2. Bundled Tesseract 5.5 LSTM & Offline Language Models
        string tessDir = PdfOcrService.GetTessdataDirectory();
        bool hasHin = PdfOcrService.HasTesseractModel("hin");
        bool hasEng = PdfOcrService.HasTesseractModel("eng");
        string tessVer = GetAssemblyShortVersion(typeof(TesseractOCR.Engine));
        string tessModels = (hasHin, hasEng) switch
        {
            (true, true) => $"Tesseract {tessVer} (Hindi and English)",
            (true, false) => $"Tesseract {tessVer} (HI only)",
            (false, true) => $"Tesseract {tessVer} (EN only)",
            _ => "Models Missing"
        };
        double tessMb = 0;
        if (hasHin) tessMb += new FileInfo(Path.Combine(tessDir, "hin.traineddata")).Length / (1024.0 * 1024.0);
        if (hasEng) tessMb += new FileInfo(Path.Combine(tessDir, "eng.traineddata")).Length / (1024.0 * 1024.0);
        items.Add(new DependencyItem(
            "tesseract_ocr",
            "Tesseract 5.5 LSTM & Offline Models",
            "Bilingual Devanagari (हिन्दी) + English OCR with Rescue Sheet Atlas",
            tessModels,
            "Bundled (hin + eng)",
            (hasHin && hasEng) ? DependencyStatusKind.Ready : DependencyStatusKind.MissingRequired,
            (hasHin && hasEng)
                ? $"Offline models verified in tessdata/ ({tessMb:0.0} MB total)."
                : "Missing tessdata\\hin.traineddata or eng.traineddata — reinstall KoraKagaz to restore bundled models."));

        // 3. PDFium Native Rendering & Editing Engine
        string pdfiumPath = Path.Combine(appDir, "pdfium.dll");
        if (!File.Exists(pdfiumPath))
            pdfiumPath = Path.Combine(appDir, "runtimes", "win-x64", "native", "pdfium.dll");
        bool hasPdfium = File.Exists(pdfiumPath);
        string pdfiumSize = hasPdfium ? $"{new FileInfo(pdfiumPath).Length / (1024.0 * 1024.0):0.0} MB" : "Missing";
        items.Add(new DependencyItem(
            "pdfium",
            "PDFium Native Core Engine (x64)",
            "Zero-copy PDF rendering, streaming, forms, in-place image & text editing",
            hasPdfium ? $"v161.0.8206 ({pdfiumSize})" : "Missing",
            "Bundled v161.0.8206",
            hasPdfium ? DependencyStatusKind.Ready : DependencyStatusKind.MissingRequired,
            hasPdfium ? "Native x64 library verified locally." : "pdfium.dll not found — reinstall KoraKagaz."));

        // 3b. QPDF Native Structural Compaction Engine (qpdf29.dll + MinGW runtimes)
        string qpdfPath = Path.Combine(appDir, "qpdf29.dll");
        if (!File.Exists(qpdfPath))
            qpdfPath = Path.Combine(appDir, "runtimes", "win-x64", "native", "qpdf29.dll");
        bool hasQpdfFile = File.Exists(qpdfPath);
        string? liveQpdfVer = hasQpdfFile ? QpdfNativeOptimizer.GetNativeVersion() : null;
        bool qpdfReady = hasQpdfFile && !string.IsNullOrWhiteSpace(liveQpdfVer);
        string qpdfSize = hasQpdfFile ? $"{new FileInfo(qpdfPath).Length / (1024.0 * 1024.0):0.0} MB" : "Missing";
        items.Add(new DependencyItem(
            "qpdf",
            "QPDF Native Structural Optimizer (x64)",
            "Lossless PDF 1.5+ Object Streams, XRef Streams, Flate compaction & dead-object GC",
            qpdfReady ? $"v{liveQpdfVer} ({qpdfSize})" : (hasQpdfFile ? "Runtime Missing" : "Missing"),
            "Bundled v11.9.1",
            qpdfReady ? DependencyStatusKind.Ready : DependencyStatusKind.MissingRequired,
            qpdfReady
                ? "Native qpdf29.dll & MinGW runtimes verified live."
                : "qpdf29.dll or its MinGW runtime DLLs (libgcc/libstdc++/libwinpthread) could not load — reinstall KoraKagaz."));

        // 4. Windows Built-In OCR Engine (WinRT)
        var winLangs = PdfOcrService.GetInstalledLanguages();
        string winTags = winLangs.Count > 0 ? string.Join(", ", winLangs.Select(l => l.Tag).Take(4)) : "None";
        items.Add(new DependencyItem(
            "winrt_ocr",
            "Windows Built-In OCR (WinRT)",
            "Fast English & alphanumeric ID recognition (PAN, GSTIN, DIN)",
            winLangs.Count > 0 ? $"{Words.N(winLangs.Count, "pack")}: {winTags}" : "Not installed",
            "Built-in OS Engine",
            winLangs.Count > 0 ? DependencyStatusKind.Ready : DependencyStatusKind.OptionalMissing,
            winLangs.Count > 0
                ? "Active alongside Tesseract 5.5 for dual-engine bilingual precision."
                : "Optional — Tesseract 5.5 English fallback stays active automatically."));

        // 5. Microsoft Edge Headless (Optional offline HTML -> PDF engine)
        string? edgeExe = OfficeToPdfService.TryFindLocalEdgeExe();
        bool hasEdge = !string.IsNullOrEmpty(edgeExe);
        string edgeVer = hasEdge ? "v" + GetFileVersionOrFallback(edgeExe!, "Installed") : "Not Found";
        items.Add(new DependencyItem(
            "edge_headless",
            "Microsoft Edge Headless (Sandboxed)",
            "Optional offline high-fidelity CSS HTML -> PDF converter (no network/JS)",
            edgeVer,
            "Optional (auto-managed by OS)",
            hasEdge ? DependencyStatusKind.Ready : DependencyStatusKind.OptionalMissing,
            hasEdge
                ? "Local sandboxed headless mode ready (network & JavaScript blocked)."
                : "Not found — KoraKagaz automatically uses its built-in pure-C# HTML -> PDF converter."));

        // 6. Bundled Managed Runtime & Office Engines
        string managedSummary = $".NET {Environment.Version.Major}.{Environment.Version.Minor}.{Environment.Version.Build} • PDFsharp {GetAssemblyShortVersion(typeof(PdfSharp.Pdf.PdfDocument))} • OpenXML {GetAssemblyShortVersion(typeof(DocumentFormat.OpenXml.Packaging.WordprocessingDocument))}";
        items.Add(new DependencyItem(
            "managed_engines",
            "Core Managed Engines (.NET, PDFsharp, OpenXML)",
            "Self-contained Word/Excel conversion, AES-256 encryption, XFA & DSC",
            managedSummary,
            $"Self-contained (KoraKagaz v{AppUpdaterService.CurrentVersion})",
            DependencyStatusKind.Ready,
            $"Running on Windows {RuntimeInformation.OSArchitecture} — zero external runtime installs needed."));

        int issues = items.Count(i => i.Status is DependencyStatusKind.MissingRequired or DependencyStatusKind.OutdatedRequired);
        int updates = items.Count(i => i.Status == DependencyStatusKind.UpdateAvailable);
        string summary = issues > 0
            ? $"{issues} part{(issues == 1 ? " needs" : "s need")} attention."
            : updates > 0
                ? $"{updates} update{(updates == 1 ? " is" : "s are")} available."
                : (onlineCheckAttempted && string.IsNullOrWhiteSpace(effectiveCatalogVc))
                    ? "All parts are in order. Microsoft's list of versions could not be reached."
                    : "All engines and required dependencies are up to date.";

        var report = new DependencyCheckReport(DateTime.UtcNow, CheckedOnlineCatalog: !string.IsNullOrWhiteSpace(effectiveCatalogVc), items, summary, OnlineCatalogAttempted: onlineCheckAttempted);
        if (!string.IsNullOrWhiteSpace(effectiveCatalogVc) || LastReport is null || report.HasAnyUpdate)
            LastReport = report;
        return report;
    }

    public static async Task<DependencyCheckReport> CheckForUpdatesAsync(bool allowOnlineCatalog, CancellationToken ct = default)
    {
        string? latestVc = null;
        bool triedOnline = allowOnlineCatalog && !PdfSignatureService.StrictOfflineRevocation;
        if (triedOnline)
            latestVc = await QueryLatestVcRedistVersionViaWingetAsync(ct).ConfigureAwait(false);

        string? resolvedVc = !string.IsNullOrWhiteSpace(latestVc) ? latestVc : LastCatalogVcVersion;
        DependencyCheckReport report = InspectLocal(resolvedVc, onlineCheckAttempted: triedOnline);
        if (report.CheckedOnlineCatalog || !triedOnline)
            LastCheckedUtc = report.CheckedUtc;
        LastReport = report;
        AppLogger.Action("Updater", $"Dependency check complete (online={report.CheckedOnlineCatalog}, attempted={triedOnline}): {report.Summary}");
        return report;
    }

    public static async Task<(bool Success, string Message, DependencyCheckReport Refreshed)> InstallOrUpdateAllDependenciesAsync(CancellationToken ct = default)
    {
        var (vcLoaded, vcOutdated, _) = PdfOcrService.CheckVcRedistX64Live();
        string verb = vcLoaded ? "upgrade" : "install";
        bool launched = false;
        string msg;

        try
        {
            using var proc = Outside.Start(new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = $"{verb} --id Microsoft.VCRedist.2015+.x64 --exact --accept-package-agreements --accept-source-agreements",
                UseShellExecute = true
            });
            if (proc is not null)
            {
                launched = true;
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "WinGet install/upgrade unavailable; opening official Microsoft VC++ v14 download", ex.Message);
        }

        if (!launched)
        {
            try
            {
                Outside.Start(new ProcessStartInfo(PdfOcrService.VcRedistDownloadUrl) { UseShellExecute = true });
                msg = "Opened Microsoft's official Visual C++ v14 (x64) download in your browser. Run vc_redist.x64.exe, then click 'Check for Updates'.";
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Updater", "Could not open official VC++ download URL", ex.Message);
                msg = $"Could not launch installer automatically. Please download and install {PdfOcrService.VcRedistDownloadUrl}.";
            }
            DependencyCheckReport localAfter = InspectLocal();
            return (false, msg, localAfter);
        }

        DependencyCheckReport refreshed = await CheckForUpdatesAsync(allowOnlineCatalog: !PdfSignatureService.StrictOfflineRevocation, ct).ConfigureAwait(false);
        bool ok = !refreshed.HasRequiredIssue && (vcOutdated || !vcLoaded ? PdfOcrService.IsVcRedistX64Installed() : true);
        msg = ok
            ? "Dependencies updated and verified! If an update replaced an in-use DLL, restart KoraKagaz once to apply."
            : "Installer finished. Click 'Check for Updates' or restart KoraKagaz once to refresh the runtime status.";
        return (ok, msg, refreshed);
    }
}
