using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Grid = System.Windows.Controls.Grid;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// PDF Structure Inspector Dialog (Focused Sheet)
// ===========================================================================
public sealed class PdfInspectorDialog : FluentWindow
{
    public bool ExtractImagesRequested { get; private set; }

    public PdfInspectorDialog(PdfDocumentInspection info)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Document Details", 580, 520, resizable: true, minWidth: 500, minHeight: 420, iconKey: "info");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("This PDF", 0, 8));

        static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

        void AddRow(string key, string val)
        {
            var dock = new DockPanel();
            var v = new TextBlock { Text = val, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) v.FontFamily = mf;
            v.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            DockPanel.SetDock(v, Dock.Right);
            dock.Children.Add(v);
            var k = new TextBlock { Text = key, FontSize = 12 };
            k.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            dock.Children.Add(k);
            var row = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(4, 6, 4, 6), Child = dock };
            row.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            sp.Children.Add(row);
        }

        string sz = info.FileBytes >= 1024 * 1024 ? $"{info.FileBytes / (1024.0 * 1024.0):0.00} MB" : $"{info.FileBytes / 1024.0:0.0} KB";
        AddRow("File Name", info.FileName);
        AddRow("File Size", sz);
        AddRow("Total Pages", $"{info.PageCount} ({info.PortraitPages} upright · {info.LandscapePages} wide)");
        AddRow("Page Sizes", info.PageSizeSummary);
        AddRow("Text / scanned", $"{info.DigitalPages} with text · {info.ScannedImageOnlyPages} scanned");
        AddRow("Pictures", info.EmbeddedImageCount.ToString());
        AddRow("Form fields / notes", $"{Count(info.FormFieldCount, "field")} · {Count(info.AnnotationCount, "note")}");
        AddRow("Bookmarks / Signatures", $"{Count(info.BookmarkCount, "bookmark")} · {Count(info.SignatureCount, "signature")}");
        AddRow("Password", info.IsEncrypted ? "Yes" : "None");

        shell.Workspace.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = DialogChrome.CreateFocusedSheetBody(sp) });

        var left = new List<UIElement>();
        if (info.EmbeddedImageCount > 0)
            left.Add(DialogChrome.SecondaryButton($"Save All {info.EmbeddedImageCount} Pictures...", (_, _) => { ExtractImagesRequested = true; DialogResult = true; }));

        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = false);
        shell.SetFooter(left.ToArray(), [closeBtn]);
    }
}

// ===========================================================================
// Local Session Audit Log Viewer (760x540)
// ===========================================================================
public sealed class AuditLogDialog : FluentWindow
{
    private readonly TextBox _logBox;
    private readonly ToggleButton _warnErrToggle;

    public AuditLogDialog()
    {
        var shell = DialogChrome.CreateStudioShell(this, "Log of This Session", 760, 540, resizable: true, minWidth: 600, minHeight: 420, iconKey: "info");

        var bodyDock = new DockPanel();
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _warnErrToggle = new ToggleButton { Content = "Warnings & Errors Only", Height = 25, Padding = new Thickness(9, 0, 9, 0) };
        if (Application.Current?.TryFindResource("AtelierPillToggle") is Style pts) _warnErrToggle.Style = pts;
        _warnErrToggle.Click += (_, _) => RefreshLog();
        DockPanel.SetDock(_warnErrToggle, Dock.Right);
        topDock.Children.Add(_warnErrToggle);
        topDock.Children.Add(DialogChrome.Eyebrow("What the app did", 5, 0));
        DockPanel.SetDock(topDock, Dock.Top);
        bodyDock.Children.Add(topDock);

        _logBox = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 11.2,
            Padding = new Thickness(12)
        };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _logBox.FontFamily = mf;
        bodyDock.Children.Add(_logBox);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(bodyDock, new Thickness(16, 12, 16, 14)));

        var openFolderBtn = DialogChrome.SmallButton("Open Logs Folder", (_, _) => AppLogger.OpenLogFolder());
        var copyBtn = DialogChrome.SmallButton("Copy Log", (_, _) =>
        {
            try { Outside.Copy(_logBox.Text); }
            catch (Exception ex) { AppLogger.Warn("AuditLog", "Copy log to clipboard failed", ex.Message); }
        });
        var clearBtn = DialogChrome.SmallButton("Clear View", (_, _) => { AppLogger.ClearMemory(); RefreshLog(); }).OnlyWhen(() => _logBox.Text.Contains("\n[", StringComparison.Ordinal));
        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = true);
        shell.SetFooter([openFolderBtn, copyBtn, clearBtn], [closeBtn]);

        RefreshLog();
    }

    private void RefreshLog()
    {
        string full = AppLogger.BuildAuditReport(250);
        if (_warnErrToggle.IsChecked == true)
        {
            var filtered = full.Split('\n').Where(l => l.Contains("[WARN", StringComparison.Ordinal) || l.Contains("[ERROR", StringComparison.Ordinal) || l.StartsWith("===", StringComparison.Ordinal));
            string txt = string.Join("\n", filtered);
            _logBox.Text = string.IsNullOrWhiteSpace(txt) ? "No warnings or errors recorded in this session." : txt;
        }
        else
        {
            _logBox.Text = full;
        }
    }
}

// ===========================================================================
// Windows Default PDF Viewer & Explorer Integration Dialog
// ===========================================================================
public sealed class WindowsIntegrationDialog : FluentWindow
{
    private readonly TextBlock _statusText;
    private readonly Button _regBtn;
    private readonly Button _unregBtn;

    internal static readonly (string Browser, string Address)[] BrowserPdfSettings =
        [("Chrome", "chrome://settings/content/pdfDocuments"), ("Edge", "edge://settings/content/pdfDocuments")];

    public WindowsIntegrationDialog()
    {
        var shell = DialogChrome.CreateStudioShell(this, "Open PDFs with KoraKagaz", 540, null, resizable: false, iconKey: "windows");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("For your Windows account only", 0, 8));
        _statusText = new TextBlock { FontSize = 12.2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        sp.Children.Add(_statusText);

        var row = new WrapPanel();
        _regBtn = DialogChrome.PrimaryButton("Add to Windows", (_, _) => { WindowsShellRegistrar.RegisterCurrentUser(); Sync(); }, isDefault: false);
        _regBtn.Margin = new Thickness(0, 0, 8, 6);
        _unregBtn = DialogChrome.SecondaryButton("Remove", (_, _) => { WindowsShellRegistrar.UnregisterCurrentUser(); Sync(); });
        _unregBtn.Margin = new Thickness(0, 0, 8, 6);
        var defBtn = DialogChrome.SecondaryButton("Windows Default Apps...", (_, _) =>
        {
            try { WindowsShellRegistrar.OpenWindowsDefaultAppsSettings(); }
            catch (Exception ex) { AppLogger.Warn("Shell", "Could not open Windows Default Apps settings", ex.Message); }
        });
        defBtn.Margin = new Thickness(0, 0, 0, 6);
        row.Children.Add(_regBtn); row.Children.Add(_unregBtn); row.Children.Add(defBtn);
        sp.Children.Add(row);

        sp.Children.Add(DialogChrome.Eyebrow("PDFs you click in the browser", 12, 6));
        var browsers = new TextBlock
        {
            Text = "Browsers show PDFs themselves, whatever Windows is set to. To get them here: copy the address, paste it into the address bar of the browser and choose the setting to download PDFs. A click on a downloaded PDF then opens it here.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        browsers.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        sp.Children.Add(browsers);
        var copyRow = new WrapPanel();
        var copied = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        copied.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(copied, System.Windows.Automation.AutomationLiveSetting.Polite);
        foreach (var (browser, address) in BrowserPdfSettings)
        {
            Button copy = DialogChrome.SecondaryButton($"Copy for {browser}", (_, _) =>
            {
                try { Outside.Copy(address); copied.Text = $"Copied. Paste it into {browser}."; }
                catch (Exception ex) { AppLogger.Warn("Shell", "Address could not be copied", ex.Message); copied.Text = $"Could not copy. Type this in {browser}: {address}"; }
            });
            copy.ToolTip = address;
            copy.Margin = new Thickness(0, 0, 8, 6);
            copyRow.Children.Add(copy);
        }
        copyRow.Children.Add(copied);
        sp.Children.Add(copyRow);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));
        var closeBtn = DialogChrome.PrimaryButton("Done", (_, _) => DialogResult = true);
        shell.SetFooter(null, [closeBtn]);
        Sync();
    }

    private void Sync()
    {
        bool reg = WindowsShellRegistrar.IsRegisteredForCurrentUser();
        bool isDefault = WindowsShellRegistrar.IsDefaultPdfHandler();
        if (reg && isDefault)
            _statusText.Text = "PDFs open with KoraKagaz when you double-click them.";
        else if (reg)
            _statusText.Text = "KoraKagaz is in the \"Open with\" menu, but a double-click still opens another program. Choose KoraKagaz for .pdf under Windows Default Apps.";
        else
            _statusText.Text = "Windows does not know KoraKagaz as a PDF program yet. Add it first, then choose it for .pdf under Windows Default Apps.";
        _unregBtn.IsEnabled = reg;
    }
}

// ===========================================================================
// App Updates & Changelog Dialog (660x520)
// ===========================================================================
public sealed class AppUpdateDialog : FluentWindow
{
    private readonly Func<bool>? _confirmBeforeInstall;
    private readonly Action? _onPreferencesChanged;
    private AppUpdateCheckResult? _result;
    private readonly TextBlock _headline;
    private readonly TextBlock _subStatus;
    private readonly TextBox _changelogBox;
    private readonly ProgressBar _progressBar;
    private readonly Button _checkBtn;
    private readonly Button _releasePageBtn;
    private readonly Button _skipBtn;
    private readonly Button _installBtn;
    private readonly Button _closeBtn;
    private CancellationTokenSource? _dlCts;
    private bool _isDownloading;

    public AppUpdateCheckResult? LatestCheckResult => _result;

    public AppUpdateDialog(AppUpdateCheckResult? initialResult = null, bool autoCheckOnOpen = false, Func<bool>? confirmBeforeInstall = null, Action? onPreferencesChanged = null)
    {
        _result = initialResult;
        _confirmBeforeInstall = confirmBeforeInstall;
        _onPreferencesChanged = onPreferencesChanged;

        var shell = DialogChrome.CreateStudioShell(this, "Updates", 680, 540, resizable: true, minWidth: 560, minHeight: 440, subtitleChip: $"v{AppUpdaterService.CurrentVersion}", iconKey: "info");

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topSp = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        _headline = new TextBlock { Text = $"KoraKagaz v{AppUpdaterService.CurrentVersion}", FontSize = 15, FontWeight = FontWeights.Bold };
        _headline.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        _subStatus = new TextBlock { Text = "Click Check Now to look for a new version.", FontSize = 11.8, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        _subStatus.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        topSp.Children.Add(_headline); topSp.Children.Add(_subStatus);
        Grid.SetRow(topSp, 0); grid.Children.Add(topSp);

        _changelogBox = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12, 10, 12, 10), FontSize = 11.8,
            Text = "Release notes will appear here after checking for updates."
        };
        Grid.SetRow(_changelogBox, 1); grid.Children.Add(_changelogBox);

        _progressBar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        Grid.SetRow(_progressBar, 2); grid.Children.Add(_progressBar);

        var prefSp = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        prefSp.Children.Add(DialogChrome.ToggleSwitchRow("Look for updates when the app starts", AppUpdaterService.AutoCheckEnabled, on => { AppUpdaterService.AutoCheckEnabled = on; _onPreferencesChanged?.Invoke(); }, out _));
        prefSp.Children.Add(DialogChrome.ToggleSwitchRow("Also offer test versions", AppUpdaterService.IncludePreReleases, on => { AppUpdaterService.IncludePreReleases = on; _onPreferencesChanged?.Invoke(); }, out _));
        Grid.SetRow(prefSp, 3); grid.Children.Add(prefSp);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(grid));

        _checkBtn = DialogChrome.SecondaryButton("Check Now", async (_, _) => await RunCheckAsync());
        _releasePageBtn = DialogChrome.SecondaryButton("Release Page", (_, _) => OpenReleasePage());
        _releasePageBtn.IsEnabled = false;
        _skipBtn = DialogChrome.SecondaryButton("Skip Version", (_, _) => SkipLatestVersion());
        _skipBtn.IsEnabled = false;
        _installBtn = DialogChrome.PrimaryButton("Download & Install", async (_, _) => await RunInstallAsync(), isDefault: false);
        _installBtn.IsEnabled = false;
        _closeBtn = DialogChrome.SecondaryButton("Close", (_, _) => { if (!_isDownloading) DialogResult = true; }, isCancel: true);
        // A button with "isCancel" closes the window whatever its click did, as Escape and the cross do. While something is downloaded, all three only stop that
        Closing += (_, e) => { if (_isDownloading) { e.Cancel = true; _dlCts?.Cancel(); } };
        shell.SetFooter([_checkBtn, _releasePageBtn, _skipBtn], [_closeBtn, _installBtn]);

        ApplyResult(_result);
        Closed += (_, _) => { _dlCts?.Cancel(); _dlCts?.Dispose(); };
        if (autoCheckOnOpen) Loaded += (_, _) => AsyncSafe.FireAndForget(RunCheckAsync, "Updater", "Check for updates");
    }

    private void ApplyResult(AppUpdateCheckResult? r)
    {
        if (r is null) return;
        _result = r;
        _headline.Text = r.IsUpdateAvailable && r.LatestRelease is not null
            ? $"Update Available: v{r.LatestRelease.Version}"
            : r.ErrorMessage is not null ? $"Not checked (you have v{AppUpdaterService.CurrentVersion})"
            : $"You're up to date (v{AppUpdaterService.CurrentVersion})";
        _subStatus.Text = r.StatusMessage;
        _changelogBox.Text = r.NewerReleases.Count > 0
            ? AppUpdaterService.BuildCombinedChangelog(r.NewerReleases)
            : (r.LatestRelease?.Changelog ?? (r.ErrorMessage is null ? "No newer releases found." : ""));
        _installBtn.IsEnabled = r.IsUpdateAvailable && !string.IsNullOrWhiteSpace(r.LatestRelease?.DownloadUrl);
        _releasePageBtn.IsEnabled = !string.IsNullOrWhiteSpace(r.LatestRelease?.ReleasePageUrl);
        _skipBtn.IsEnabled = r.IsUpdateAvailable && r.LatestRelease is not null;
    }

    private void OpenReleasePage()
    {
        string? url = _result?.LatestRelease?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Outside.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { _subStatus.Text = ex.Plain(); }
    }

    private void SkipLatestVersion()
    {
        if (_result?.LatestRelease is not AppReleaseInfo rel) return;
        AppUpdaterService.SkippedVersion = rel.Version;
        _onPreferencesChanged?.Invoke();
        _subStatus.Text = $"Skipped v{rel.Version} — you won't be reminded until a newer release.";
        _skipBtn.IsEnabled = false;
    }

    private async Task RunCheckAsync()
    {
        _checkBtn.IsEnabled = false;
        _subStatus.Text = "Looking for a new version...";
        try { ApplyResult(await AppUpdaterService.CheckForUpdatesAsync()); _onPreferencesChanged?.Invoke(); }
        catch (Exception ex) { _subStatus.Text = ex.Plain(); }
        finally { _checkBtn.IsEnabled = true; }
    }

    private async Task RunInstallAsync()
    {
        if (_result?.LatestRelease is not AppReleaseInfo rel) return;
        if (_confirmBeforeInstall is not null && !_confirmBeforeInstall()) return;
        _dlCts?.Cancel();
        _dlCts?.Dispose();
        _dlCts = new CancellationTokenSource();
        _isDownloading = true;
        _installBtn.IsEnabled = false;
        _closeBtn.Content = "Cancel Download";
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.Value = 0;
        try
        {
            var prog = new Progress<(long Received, long? Total)>(p =>
            {
                if (p.Total is > 0)
                {
                    double pct = Math.Clamp(p.Received * 100.0 / p.Total.Value, 0, 100);
                    _progressBar.IsIndeterminate = false;
                    _progressBar.Value = pct;
                    _subStatus.Text = $"Downloading v{rel.Version}: {AppUpdaterService.FormatFileSize(p.Received)} / {AppUpdaterService.FormatFileSize(p.Total.Value)} ({pct:0}%)";
                }
                else
                {
                    _progressBar.IsIndeterminate = true;
                    _subStatus.Text = $"Downloading v{rel.Version}: {AppUpdaterService.FormatFileSize(p.Received)}...";
                }
            });
            string pkg = await AppUpdaterService.DownloadAndVerifyInstallerAsync(rel, prog, _dlCts.Token);
            _isDownloading = false;
            if (AppUpdaterService.LaunchDownloadedPackage(pkg, rel.Sha256))
                Application.Current?.Shutdown();
        }
        catch (OperationCanceledException) { _subStatus.Text = "Update download cancelled."; _installBtn.IsEnabled = true; }
        catch (Exception ex) { _subStatus.Text = ex.Plain(); _installBtn.IsEnabled = true; }
        finally
        {
            _isDownloading = false;
            _closeBtn.Content = "Close";
            _progressBar.IsIndeterminate = false;
        }
    }
}

// ===========================================================================
// Bundled Engines & Dependencies Inspector (680x520)
// ===========================================================================
public sealed class EnginesAndDependenciesDialog : FluentWindow
{
    private readonly StackPanel _itemsHost = new();
    private readonly TextBlock _summaryText;
    private readonly Button _checkBtn;
    private readonly Button _fixBtn;

    public EnginesAndDependenciesDialog(DependencyCheckReport? initialReport = null)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Parts of the App", 680, 520, resizable: true, minWidth: 560, minHeight: 420, iconKey: "settings");

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _summaryText = new TextBlock { FontSize = 12.2, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        Grid.SetRow(_summaryText, 0); grid.Children.Add(_summaryText);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = _itemsHost };
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll);

        var swRow = DialogChrome.ToggleSwitchRow("Check these parts every week", DependencyUpdaterService.AutoCheckEnabled, on => DependencyUpdaterService.AutoCheckEnabled = on, out _);
        swRow.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(swRow, 2); grid.Children.Add(swRow);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(grid));

        _checkBtn = DialogChrome.SecondaryButton("Check Again", async (_, _) => await RefreshAsync(allowOnline: !PdfSignatureService.StrictOfflineRevocation));
        _fixBtn = DialogChrome.SecondaryButton("Install", async (_, _) => await InstallAsync());
        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = true);
        shell.SetFooter([_checkBtn, _fixBtn], [closeBtn]);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_summaryText, System.Windows.Automation.AutomationLiveSetting.Polite);

        RenderReport(initialReport ?? DependencyUpdaterService.InspectLocal());
    }

    // In everyday words; the exact names and versions stay in the tooltip
    private static string PlainName(DependencyItem it) => it.Id switch
    {
        "vcredist_x64" => "Microsoft C++ runtime",
        "tesseract_ocr" => "Hindi reader",
        "pdfium" => "Page drawing",
        "qpdf" => "Saving and compressing",
        "winrt_ocr" => "Text reader of Windows",
        "edge_headless" => "Web page converter",
        _ => "App and Office converter",
    };

    private static string WhatFor(DependencyItem it) => it.Id switch
    {
        "vcredist_x64" => "Needed to read scans.",
        "tesseract_ocr" => "Reads Hindi in scans, on this PC.",
        "pdfium" => "Shows and prints the pages.",
        "qpdf" => "Makes files smaller and repairs them.",
        "winrt_ocr" => "A second look at numbers in scans.",
        "edge_headless" => "Turns web pages into PDFs. It cannot go online.",
        _ => "Word, Excel, forms and passwords.",
    };

    private static string PlainStatus(DependencyStatusKind status) => status switch
    {
        DependencyStatusKind.Ready => "Ready",
        DependencyStatusKind.UpdateAvailable => "Update available",
        DependencyStatusKind.OutdatedRequired => "Too old",
        DependencyStatusKind.MissingRequired => "Missing",
        _ => "Not installed",
    };

    private void RenderReport(DependencyCheckReport rep, string? happened = null)
    {
        _summaryText.Text = happened is null ? rep.Summary : happened;
        DependencyItem? toInstall = rep.Items.FirstOrDefault(i => i.CanInstallOrUpdate);   // what belongs to the app itself comes back only by installing the app again
        _fixBtn.Content = toInstall?.ActionLabel ?? "Install";
        _fixBtn.IsEnabled = toInstall is not null;
        _itemsHost.Children.Clear();

        foreach (DependencyItem it in rep.Items)
        {
            string variant = it.Status == DependencyStatusKind.Ready ? "success"
                           : it.Status is DependencyStatusKind.MissingRequired or DependencyStatusKind.OutdatedRequired ? "accent"
                           : "warn";
            var dock = new DockPanel();
            var chip = DialogChrome.Chip(PlainStatus(it.Status), variant);
            DockPanel.SetDock(chip, Dock.Right);
            dock.Children.Add(chip);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            var t = new TextBlock { Text = PlainName(it), FontSize = 12.2, FontWeight = FontWeights.SemiBold };
            t.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            t.ToolTip = $"{it.Name} · {it.CurrentVersion}\n{it.Detail}";
            var d = new TextBlock { Text = it.Status == DependencyStatusKind.Ready ? WhatFor(it) : it.Detail, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            d.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            sp.Children.Add(t); sp.Children.Add(d);
            dock.Children.Add(sp);

            var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 7), Child = dock };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            _itemsHost.Children.Add(card);
        }
    }

    private async Task RefreshAsync(bool allowOnline)
        => await WorkAsync(allowOnline ? "Looking for newer versions..." : "Checking the parts on this PC...", async () =>
        {
            DependencyCheckReport rep = await DependencyUpdaterService.CheckForUpdatesAsync(allowOnline);
            RenderReport(rep, allowOnline ? null : rep.Summary + " Newer versions were not looked for, because Strict offline mode is on.");
        });

    private async Task InstallAsync()
        => await WorkAsync("Follow the window of the installer. Windows asks for your permission.", async () =>
        {
            DependencyUpdaterService.RuntimeSetupResult result = await DependencyUpdaterService.InstallRuntimeAsync();
            RenderReport(DependencyUpdaterService.InspectLocal(), result.Message);
        });

    private async Task WorkAsync(string doing, Func<Task> work)
    {
        bool canFix = _fixBtn.IsEnabled;
        _checkBtn.IsEnabled = _fixBtn.IsEnabled = false;
        _summaryText.Text = doing;
        try { await work(); }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "Parts of the app: the check or the installation failed", ex.Message);
            _summaryText.Text = ex.Plain();
            _fixBtn.IsEnabled = canFix;
        }
        finally { _checkBtn.IsEnabled = true; }
    }
}

// ===========================================================================
// Support Report & Developer Diagnostics Dialogs
// ===========================================================================
public sealed class SupportReportDialog : FluentWindow
{
    public SupportReportDialog()
    {
        var shell = DialogChrome.CreateStudioShell(this, "Report for Support", 560, null, resizable: false, iconKey: "info");
        var hw = HardwareProfile.Current;
        string summary = $"KoraKagaz v{AppUpdaterService.CurrentVersion}\nOS: {Environment.OSVersion}\nHardware: {hw.Tier} ({hw.TotalRamGb:0.#} GB RAM, {hw.LogicalCores} threads)\nLog Folder: {AppLogger.LogDirectory}\n\nNothing from your documents is in this report.";

        var tb = new TextBox { Text = summary, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 150, Padding = new Thickness(10, 8, 10, 8), FontSize = 11.8 };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) tb.FontFamily = mf;
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(tb));

        var openLogsBtn = DialogChrome.SecondaryButton("Open Logs Folder", (_, _) => AppLogger.OpenLogFolder());
        var copyBtn = DialogChrome.SecondaryButton("Copy Diagnostics", (_, _) =>
        {
            try { Outside.Copy(LogPrivacy.Clean(summary) + "\n\n" + AppLogger.BuildAuditReport(80)); }
            catch (Exception ex) { AppLogger.Warn("Diagnostics", "Copy diagnostics to clipboard failed", ex.Message); }
        });
        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = true);
        shell.SetFooter([openLogsBtn], [copyBtn, closeBtn]);
    }
}

public sealed class DeveloperDiagnosticsDialog : FluentWindow
{
    public DeveloperDiagnosticsDialog(Action onRunAuditCapture, Action onOpenAuditLog)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Developer Diagnostics", 480, null, resizable: false, iconKey: "command");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Internal QA Tools", 0, 8));
        var btn1 = DialogChrome.PrimaryButton("Run 79-Screen UI Audit Capture...", (_, _) => { DialogResult = true; onRunAuditCapture(); }, isDefault: false);
        btn1.HorizontalAlignment = HorizontalAlignment.Stretch; btn1.Margin = new Thickness(0, 0, 0, 8);
        var btn2 = DialogChrome.SecondaryButton("Open Session Audit Log...", (_, _) => { DialogResult = true; onOpenAuditLog(); });
        btn2.HorizontalAlignment = HorizontalAlignment.Stretch;
        sp.Children.Add(btn1); sp.Children.Add(btn2);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));
        var closeBtn = DialogChrome.SecondaryButton("Close", (_, _) => DialogResult = false, isCancel: true);
        shell.SetFooter(null, [closeBtn]);
    }
}
