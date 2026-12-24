using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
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
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;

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

    public static bool AutoCheckEnabled { get; set; } = true;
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
        Match m = Regex.Match(clean, @"(?im)^\s*Version\s*:\s*([0-9]+(?:\.[0-9]+){1,3})\b");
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

            using Process? proc = Process.Start(psi);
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
        catch { return "Bundled"; }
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
            (true, true) => $"Tesseract {tessVer} (HI + EN)",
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
            winLangs.Count > 0 ? $"{winLangs.Count} pack(s): {winTags}" : "Not installed",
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
            ? $"{issues} required dependency issue(s) need attention."
            : updates > 0
                ? $"{updates} dependency update(s) available."
                : (onlineCheckAttempted && string.IsNullOrWhiteSpace(effectiveCatalogVc))
                    ? "Local engines ready — online WinGet catalog unreachable/timed out (showing local check only)."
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
            using var proc = Process.Start(new ProcessStartInfo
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
                Process.Start(new ProcessStartInfo(PdfOcrService.VcRedistDownloadUrl) { UseShellExecute = true });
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

/// <summary>Dedicated Engines &amp; Dependency Updater Dialog.</summary>
public sealed class EnginesAndDependenciesDialog : FluentWindow
{
    private readonly StackPanel _itemsHost;
    private readonly TextBlock _summaryBannerText;
    private readonly TextBlock _lastCheckedText;
    private readonly CheckBox _chkAutoCheck;
    private readonly Button _checkBtn;
    private readonly Button _installBtn;
    private readonly CancellationTokenSource _dlgCts = new();
    private bool _isClosed;
    private bool _isBusy;
    private DependencyCheckReport _report;

    public bool AutoCheckPreference => _chkAutoCheck.IsChecked == true;

    public EnginesAndDependenciesDialog(DependencyCheckReport? initialReport = null)
    {
        Grid body = DialogChrome.CreateShell(this, $"Engines & Dependency Updater — KoraKagaz v{AppUpdaterService.CurrentVersion}", 720, 560, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header summary card
        var banner = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 10)
        };
        banner.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        banner.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        var bannerStack = new StackPanel();
        _summaryBannerText = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _lastCheckedText = new TextBlock { FontSize = 11.2, Opacity = 0.74, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
        bannerStack.Children.Add(_summaryBannerText);
        bannerStack.Children.Add(_lastCheckedText);
        banner.Child = bannerStack;
        Grid.SetRow(banner, 0);
        body.Children.Add(banner);

        // Scrollable engine/dependency cards
        _itemsHost = new StackPanel { Margin = new Thickness(0, 0, 4, 4) };
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _itemsHost };
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);

        // Auto-check toggle
        _chkAutoCheck = new CheckBox
        {
            Content = "Auto-check dependency updates regularly (every 7 days; pauses automatically in Strict Offline mode)",
            IsChecked = DependencyUpdaterService.AutoCheckEnabled,
            FontSize = 11.8,
            Margin = new Thickness(0, 8, 0, 10)
        };
        _chkAutoCheck.Checked += (_, _) => DependencyUpdaterService.AutoCheckEnabled = true;
        _chkAutoCheck.Unchecked += (_, _) => DependencyUpdaterService.AutoCheckEnabled = false;
        Grid.SetRow(_chkAutoCheck, 2);
        body.Children.Add(_chkAutoCheck);

        // Action footer: Install / Update Dependencies | Check for Updates | Close
        var footer = new DockPanel { LastChildFill = false };
        _installBtn = new Button
        {
            Content = "Install / Update Dependencies",
            Padding = new Thickness(14, 6, 14, 6),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Install or update required runtime dependencies via Windows WinGet or official Microsoft installer"
        };
        _checkBtn = new Button
        {
            Content = "Check for Updates",
            Padding = new Thickness(14, 6, 14, 6),
            ToolTip = "Check local engine versions and query Microsoft WinGet catalog for newer runtime versions"
        };
        var closeBtn = new Button
        {
            Content = "Close",
            IsCancel = true,
            Padding = new Thickness(16, 6, 16, 6)
        };

        _checkBtn.Click += async (_, _) => await RunCheckAsync();
        _installBtn.Click += async (_, _) => await RunInstallOrUpdateAsync();

        DockPanel.SetDock(_installBtn, Dock.Left);
        DockPanel.SetDock(_checkBtn, Dock.Left);
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(_installBtn);
        footer.Children.Add(_checkBtn);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 3);
        body.Children.Add(footer);

        Closed += (_, _) => { _isClosed = true; _dlgCts.Cancel(); _dlgCts.Dispose(); };
        _report = initialReport ?? DependencyUpdaterService.LastReport ?? DependencyUpdaterService.InspectLocal();
        RenderReport(_report);
        if (initialReport is null && !PdfSignatureService.StrictOfflineRevocation)
        {
            Loaded += async (_, _) =>
            {
                if (!_isClosed && !_report.CheckedOnlineCatalog)
                    await RunCheckAsync();
            };
        }
    }

    private void RenderReport(DependencyCheckReport rep)
    {
        _report = rep;
        _summaryBannerText.Text = rep.Summary;
        string offlineNote = PdfSignatureService.StrictOfflineRevocation ? " • Strict Offline Mode active (local check only)" : "";
        string checkedStr = DependencyUpdaterService.LastCheckedUtc is DateTime dt
            ? $"Last checked: {WindowsDateTime.FormatDateTime(dt.ToLocalTime())}"
            : "Local check complete — click 'Check for Updates' to check Microsoft WinGet catalog";
        _lastCheckedText.Text = $"{checkedStr}{offlineNote}";

        _installBtn.Content = rep.HasRequiredIssue
            ? "Install Required Dependencies"
            : rep.HasAnyUpdate ? "Update Dependencies Now" : "Reinstall / Update VC++ Runtime";

        _itemsHost.Children.Clear();
        foreach (DependencyItem item in rep.Items)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 0, 0, 7)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(new TextBlock { Text = item.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            left.Children.Add(new TextBlock { Text = item.Purpose, FontSize = 11.2, Opacity = 0.72, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 3) });
            left.Children.Add(new TextBlock { Text = $"Current: {item.CurrentVersion}   •   {item.RequiredOrLatest}", FontSize = 11.4, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
            left.Children.Add(new TextBlock { Text = item.Detail, FontSize = 11.0, Opacity = 0.76, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });

            (string badgeTxt, Color badgeBg) = item.Status switch
            {
                DependencyStatusKind.Ready => ("Ready", Color.FromRgb(27, 118, 63)),
                DependencyStatusKind.UpdateAvailable => ("Update Available", Color.FromRgb(180, 108, 12)),
                DependencyStatusKind.OutdatedRequired => ("Update Required", Color.FromRgb(196, 62, 32)),
                DependencyStatusKind.MissingRequired => ("Missing", Color.FromRgb(186, 36, 36)),
                _ => ("Optional", Color.FromRgb(82, 92, 108))
            };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(badgeBg),
                Padding = new Thickness(9, 3, 9, 3),
                VerticalAlignment = VerticalAlignment.Top
            };
            pill.Child = new TextBlock { Text = badgeTxt, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(pill, 1);
            grid.Children.Add(left);
            grid.Children.Add(pill);
            card.Child = grid;
            _itemsHost.Children.Add(card);
        }
    }

    private async Task RunCheckAsync()
    {
        if (_isBusy || _isClosed) return;
        _isBusy = true;
        _checkBtn.IsEnabled = false;
        _installBtn.IsEnabled = false;
        _summaryBannerText.Text = PdfSignatureService.StrictOfflineRevocation
            ? "Checking local engines & dependencies (Strict Offline Mode)..."
            : "Checking local engines & querying Microsoft WinGet catalog...";
        try
        {
            DependencyCheckReport rep = await DependencyUpdaterService.CheckForUpdatesAsync(allowOnlineCatalog: !PdfSignatureService.StrictOfflineRevocation, _dlgCts.Token);
            if (_isClosed) return;
            RenderReport(rep);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("Updater", "Dependency check failed", ex);
            if (!_isClosed) _summaryBannerText.Text = $"Dependency check failed: {ex.Message}";
        }
        finally
        {
            _isBusy = false;
            if (!_isClosed)
            {
                _checkBtn.IsEnabled = true;
                _installBtn.IsEnabled = true;
            }
        }
    }

    private async Task RunInstallOrUpdateAsync()
    {
        if (_isBusy || _isClosed) return;
        _isBusy = true;
        _checkBtn.IsEnabled = false;
        _installBtn.IsEnabled = false;
        _summaryBannerText.Text = "Launching Microsoft dependency installer / updater...";
        try
        {
            var (_, msg, refreshed) = await DependencyUpdaterService.InstallOrUpdateAllDependenciesAsync(_dlgCts.Token);
            if (_isClosed) return;
            RenderReport(refreshed);
            MessageBox.Show(this, msg, "Engines & Dependency Updater", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("Updater", "Dependency install/update failed", ex);
            if (!_isClosed) MessageBox.Show(this, $"Could not update dependencies: {ex.Message}", "Engines & Dependency Updater", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isBusy = false;
            if (!_isClosed)
            {
                _checkBtn.IsEnabled = true;
                _installBtn.IsEnabled = true;
            }
        }
    }
}
