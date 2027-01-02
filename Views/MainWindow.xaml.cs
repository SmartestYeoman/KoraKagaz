using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public partial class MainWindow : FluentWindow
{
    private const int MaxUndoSteps = 20;
    private const int MaxHotRamUndoSteps = 2;
    private const long MaxUndoTotalBytesPerTab = 80L * 1024 * 1024;
    private static bool s_crashRecoveryOffered;
    private static bool s_periodicDepCheckStarted;

    private sealed class UndoEntry(byte[]? bytes, int affectedPageIndex, int revision, string actionLabel = "Edit", string? spillPath = null, long byteLength = 0)
    {
        public byte[]? Bytes { get; set; } = bytes;
        public string? SpillPath { get; set; } = spillPath;
        public long ByteLength { get; } = byteLength > 0 ? byteLength : (bytes?.LongLength ?? 0);
        public int AffectedPageIndex { get; } = affectedPageIndex;
        public int Revision { get; } = revision;
        public string ActionLabel { get; } = actionLabel;
    }

    private sealed class TabDoc(PdfEngine engine, string? recoveryId = null)
    {
        public string RecoveryId { get; } = string.IsNullOrWhiteSpace(recoveryId) ? Guid.NewGuid().ToString("N") : recoveryId;
        public PdfEngine Engine { get; set; } = engine;
        public PdfViewState? SavedState { get; set; }
        public bool IsModified { get; set; }
        public int CurrentRevision { get; set; }
        public int SavedRevision { get; set; }
        public int NextRevision { get; set; }
        public bool WasOriginallyEncrypted { get; set; } = engine.IsEncrypted;
        public string? OriginalPassword { get; set; } = engine.OpenedPassword;
        public uint OriginalPermissions { get; set; } = engine.DocumentPermissions;
        /// <summary>The protection the file had before an edit removed it, see <see cref="PdfProtectionCopy"/>. Made in the background.</summary>
        public Task<byte[]?>? Protection { get; set; }
        public bool SignedEditWarned { get; set; }
        public bool RecoveryLimitWarned { get; set; }
        public DateTime? DismissedDiskWriteUtc { get; set; }
        public RedactPiiSessionState? RedactSession { get; set; }
        public List<UndoEntry> UndoStack { get; } = [];
        public List<UndoEntry> RedoStack { get; } = [];
    }

    private readonly List<TabDoc> _tabs = [];
    private int _activeTabIndex = -1;
    private int _splitTabIndex = -1;
    private bool _splitEnabled;
    private readonly bool _persistWindowState;
    private bool _defaultSaveAsCopy;
    private bool _backupBeforeOverwrite;
    public static bool OpenEachPdfInNewWindow { get; set; } = false;
    private int _activeTaskCount;
    private int _inDialogTaskCount;
    private string _activeTaskLabel = string.Empty;
    private readonly List<CancellationTokenSource> _activeTaskCts = [];
    private System.Windows.Threading.DispatcherTimer? _depAutoCheckTimer;
    private System.Windows.Threading.DispatcherTimer? _appUpdateTimer;
    private AppUpdateCheckResult? _cachedAppUpdateResult;
    private static bool s_appUpdateCheckStarted;
    private bool _sidebarBeforeSplit = true;
    private bool _toolsSidebarVisible;
    private bool _toolsBeforeSplit;
    private bool _isDark;
    private PersistedWindowState _uxState = new();
    private bool _showingHome = true;
    private Border? _primaryTabProgressFill;
    private ScaleTransform? _primaryTabProgressScale;
    private Border? _splitTabProgressFill;
    private ScaleTransform? _splitTabProgressScale;
    private double _lastPrimaryTabProgressFrac = -1;
    private double _lastSplitTabProgressFrac = -1;
    private bool _showingOrganizeGrid;
    private bool _isClosed;
    private PdfViewControl _activeView = null!;
    private int _draggingTabIndex = -1;
    private Point _tabDragStartScreen;
    private bool _tabDragStarted;
    private int _splitDropTargetSide; // 0=none, 1=Left, 2=Right
    private readonly Stack<string> _closedTabPaths = new();

    public MainWindow() : this(restoreWindowState: true) { }

    internal MainWindow(bool restoreWindowState)
    {
        _persistWindowState = restoreWindowState;
        InitializeComponent();
        Loaded += (_, _) => LeftOut.Told = SayLeftOut;
        Activated += (_, _) => LeftOut.Told = SayLeftOut;
        SizeChanged += (_, _) => SyncJobsBar();
        _activeView = PrimaryView;
        TitlebarLogoHost.Content = KoraKagazBrand.CreateLogoMark(20, animated: false, hoverTrigger: BrandLogoBtn);
        OpenPaperIconHost.Content = KoraKagazBrand.CreateOpenPaperGlyph(18, hoverTrigger: OpenPaperBtn);
        BuildHome();

        if (_persistWindowState)
            ApplySavedWindowState();
        else
            ApplyStudioVisualTheme();
        UpdateHomeGreeting();

        KoraKagazTheme.ThemeChanged += OnGlobalThemeChanged;
        ApplyWorkspaceModeUi(animate: false);


        PrimaryView.StateChanged += () =>
        {
            if (_activeView == PrimaryView) SyncToolbar();
            else SyncTabReadingProgress();
        };
        SplitView.StateChanged += () =>
        {
            if (_activeView == SplitView) SyncToolbar();
            else SyncTabReadingProgress();
        };

        PrimaryView.PreviewMouseDown += (_, _) => { if (_activeView != PrimaryView) SetActivePane(PrimaryView); };
        PrimaryView.GotKeyboardFocus += (_, _) => { if (_activeView != PrimaryView) SetActivePane(PrimaryView); };
        SplitView.PreviewMouseDown += (_, _) => { if (_splitEnabled && _activeView != SplitView) SetActivePane(SplitView); };
        SplitView.GotKeyboardFocus += (_, _) => { if (_splitEnabled && _activeView != SplitView) SetActivePane(SplitView); };

        PrimaryView.DocumentEdited += (bytes, pageIdx, label) => ApplyEditToView(PrimaryView, bytes, pageIdx, actionLabel: label);
        SplitView.DocumentEdited += (bytes, pageIdx, label) => ApplyEditToView(SplitView, bytes, pageIdx, actionLabel: label);
        PrimaryView.OpenTabsSearchProvider = GetOpenTabsForSearch;
        SplitView.OpenTabsSearchProvider = GetOpenTabsForSearch;
        PrimaryView.CrossTabSearchMatchRequested += HandleCrossTabSearchMatch;
        SplitView.CrossTabSearchMatchRequested += HandleCrossTabSearchMatch;
        PrimaryView.ExternalChangeReloadRequested += () => ReloadViewFromDisk(PrimaryView);
        SplitView.ExternalChangeReloadRequested += () => ReloadViewFromDisk(SplitView);
        PrimaryView.ExternalChangeKeepMineRequested += () => DismissExternalChangeForView(PrimaryView);
        SplitView.ExternalChangeKeepMineRequested += () => DismissExternalChangeForView(SplitView);
        PrimaryView.SignaturePlacementConfirmed += opts => RunUiAction("DSC", "Signing", () => ExecuteSignPdfAsync(PrimaryView, opts));
        SplitView.SignaturePlacementConfirmed += opts => RunUiAction("DSC", "Signing", () => ExecuteSignPdfAsync(SplitView, opts));
        PrimaryView.EditSignatureOptionsRequested += opts => { SetActivePane(PrimaryView); OpenSignPdfDialog(PrimaryView, opts); };
        SplitView.EditSignatureOptionsRequested += opts => { SetActivePane(SplitView); OpenSignPdfDialog(SplitView, opts); };
        PrimaryView.PreferenceChanged += () => PersistAppPreferencesNow();
        PrimaryView.Failed += SayFailed;
        SplitView.Failed += SayFailed;
        SplitView.PreferenceChanged += () => PersistAppPreferencesNow();
        PrimaryView.SignatureClicked += sigIdx => RunUiAction("DSC", "Verify signatures", () => OpenVerifySignaturesDialogAsync(PrimaryView.Engine, sigIdx, goOnline: false));
        SplitView.SignatureClicked += sigIdx => RunUiAction("DSC", "Verify signatures", () => OpenVerifySignaturesDialogAsync(SplitView.Engine, sigIdx, goOnline: false));
        PrimaryView.UnsignedSignatureClicked += uf => { SetActivePane(PrimaryView); OpenSignPdfDialog(PrimaryView, initialOptions: null, preselectedUnsignedField: uf); };
        SplitView.UnsignedSignatureClicked += uf => { SetActivePane(SplitView); OpenSignPdfDialog(SplitView, initialOptions: null, preselectedUnsignedField: uf); };
        PrimaryView.ManageBookmarksRequested += () => ManageBookmarks_Click(this, new RoutedEventArgs());
        SplitView.ManageBookmarksRequested += () => ManageBookmarks_Click(this, new RoutedEventArgs());
        PrimaryView.ImageInsertRequested += () => InsertImageIntoView(PrimaryView);
        SplitView.ImageInsertRequested += () => InsertImageIntoView(SplitView);
        PrimaryView.ScannedOcrRequested += () => { SetActivePane(PrimaryView); OcrPdf_Click(this, new RoutedEventArgs()); };
        SplitView.ScannedOcrRequested += () => { SetActivePane(SplitView); OcrPdf_Click(this, new RoutedEventArgs()); };
        PrimaryView.ScannedRedactRequested += () => { SetActivePane(PrimaryView); RedactPii_Click(this, new RoutedEventArgs()); };
        SplitView.ScannedRedactRequested += () => { SetActivePane(SplitView); RedactPii_Click(this, new RoutedEventArgs()); };
        PrimaryView.EditStagedRedactionsRequested += () => { SetActivePane(PrimaryView); RunUiAction("Redact", "Open PII redaction", () => OpenRedactPiiDialogAsync(PrimaryView, reopenFromStage: true)); };
        SplitView.EditStagedRedactionsRequested += () => { SetActivePane(SplitView); RunUiAction("Redact", "Open PII redaction", () => OpenRedactPiiDialogAsync(SplitView, reopenFromStage: true)); };
        PrimaryView.AddLinkFromSelectionRequested += () => { SetActivePane(PrimaryView); ManageLinks_Click(this, new RoutedEventArgs()); };
        SplitView.AddLinkFromSelectionRequested += () => { SetActivePane(SplitView); ManageLinks_Click(this, new RoutedEventArgs()); };

        PrimaryView.InsertPagesRequested += idx => RunUiAction("InsertPages", "Insert pages", () => InsertPagesIntoViewAsync(PrimaryView, idx));
        SplitView.InsertPagesRequested += idx => RunUiAction("InsertPages", "Insert pages", () => InsertPagesIntoViewAsync(SplitView, idx));

        PrimaryView.ExtractPagesRequested += pageNum => RunUiAction("Extract", "Extract pages", () => ExtractPagesFromViewAsync(PrimaryView, pageNum));
        SplitView.ExtractPagesRequested += pageNum => RunUiAction("Extract", "Extract pages", () => ExtractPagesFromViewAsync(SplitView, pageNum));

        OrganizeGridView.DocumentEdited += (bytes, label) => ApplyEditToView(PrimaryView, bytes, actionLabel: label);
        OrganizeGridView.InsertPagesRequested += idx => RunUiAction("InsertPages", "Insert pages", () => InsertPagesIntoViewAsync(PrimaryView, idx));
        OrganizeGridView.ExtractPagesRequested += indices => RunUiAction("OrganizeGrid", "Extract pages", () => ExtractSpecificPagesFromViewAsync(PrimaryView, indices.ToList()));
        OrganizeGridView.OpenPageRequested += pageNum =>
        {
            SetOrganizeGridVisible(false);
            PrimaryView.ScrollToPage(pageNum);
        };
        OrganizeGridView.CloseRequested += () => SetOrganizeGridVisible(false);

        PrimaryView.SetSidebarVisible(PdfViewControl.ShowSidebarByDefault, refitAfter: false);
        SplitView.PreserveSidebarOnLoad = true;
        SplitView.SetSidebarVisible(false, refitAfter: false);
        RebuildToolsSidebar();
        InitializeAiAndMcpSubsystem();
        RebuildRecentList();
        UpdateWorkspaceVisibility();
        SyncToolbar();
        HorizontalWheelHook.Attach(this, () => (!_showingHome && !_showingOrganizeGrid && _activeView?.Engine is not null) ? _activeView.PageScrollerRef : null);
        SourceInitialized += (_, _) => EnsureTitleBarWindowChrome();
        StateChanged += (_, _) =>
        {
            if (WinMaxBtn is not null)
                WinMaxBtn.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Loaded += (_, _) =>
        {
            EnsureTitleBarWindowChrome();
            if (WinMaxBtn is not null)
                WinMaxBtn.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            if (_persistWindowState)
            {
                RunOnboardingLifecycleIfNeeded();
                OfferCrashRecoveryIfPresent();
                StartPeriodicDependencyChecks();
                StartPeriodicAppUpdateCheck();
            }
        };
        Activated += (_, _) => CheckVisibleTabsForExternalDiskChanges();
        _placeTimer.Tick += (_, _) => SaveReadingPlace();
        _placeTimer.Start();
        Closed += (_, _) => _placeTimer.Stop();
        Deactivated += (_, _) =>
        {
            SaveReadingPlace();
            if (_draggingTabIndex >= 0 || TabsScroller.IsMouseCaptured)
            {
                _draggingTabIndex = -1;
                _tabDragStarted = false;
                _splitDropTargetSide = 0;
                SplitDropOverlay.Visibility = Visibility.Collapsed;
                if (TabsScroller.IsMouseCaptured) TabsScroller.ReleaseMouseCapture();
                RebuildTabStrip();
            }
        };
        Closed += (_, _) =>
        {
            _isClosed = true;
            KoraKagazTheme.ThemeChanged -= OnGlobalThemeChanged;
            DisposeAll();
        };
    }

    /// <summary>The app was started by opening a file. That file comes first: no welcome, no "what's new" in front of it. They come at the next start without one.</summary>
    internal bool StartsWithFiles { get; init; }

    private void RunOnboardingLifecycleIfNeeded()
    {
        if (MotionEffects.SuppressForAudit) return;
        bool launchedWithFile = StartsWithFiles || _tabs.Count > 0;

        if (UxLifecycleService.ShouldShowFirstRunSetup(_uxState, launchedWithFile))
        {
            var setup = new FirstRunSetupDialog(_isDark, _uxState.UserDisplayName, lookForUpdates: true) { Owner = this };
            if (setup.ShowDialog() == true)
            {
                _uxState = _uxState with
                {
                    UserDisplayName = setup.SelectedUserDisplayName,
                    OnboardingCompleted = true
                };
                AppUpdaterService.AutoCheckEnabled = DependencyUpdaterService.AutoCheckEnabled = setup.SelectedAutoUpdateChecks;
                if (_isDark != setup.SelectedDarkTheme)
                {
                    _isDark = setup.SelectedDarkTheme;
                    ApplyStudioVisualTheme();
                    RebuildTabStrip();
                    PrimaryView.RefreshThemeBrushes();
                    SplitView.RefreshThemeBrushes();
                    RebuildRecentList();
                    RebuildToolsSidebar(ToolsSearchBox?.Text ?? string.Empty);
                }
                UpdateHomeGreeting();
                ApplyWorkspaceModeUi(animate: false);
                // Someone who starts for the first time has nothing to compare "what's new" with
                _uxState = _uxState with { LastSeenWhatsNewVersion = AppUpdaterService.CurrentVersion };
                PersistAppPreferencesNow();
            }
            else
            {
                // Closed without Start: what the switch showed counts, and it showed that updates are looked for unless it was switched off
                AppUpdaterService.AutoCheckEnabled = DependencyUpdaterService.AutoCheckEnabled = setup.SelectedAutoUpdateChecks;
                _uxState = _uxState with { OnboardingCompleted = true, LastSeenWhatsNewVersion = AppUpdaterService.CurrentVersion };
                PersistAppPreferencesNow();
            }
        }
        else if (UxLifecycleService.ShouldShowWhatsNew(_uxState, AppUpdaterService.CurrentVersion, launchedWithFile))
        {
            var wn = new WhatsNewSpotlightDialog(AppUpdaterService.CurrentVersion) { Owner = this };
            wn.ShowDialog();
            _uxState = _uxState with { LastSeenWhatsNewVersion = AppUpdaterService.CurrentVersion };
            PersistAppPreferencesNow();
            HandleSpotlightAction(wn.RequestedActionKey);
        }
    }

    private void ApplySavedWindowState()
    {
        PersistedWindowState st = WindowStateStore.Load();
        _uxState = st;
        DialogPathMemory.LoadFromState(st);
        if (!string.IsNullOrWhiteSpace(st.OcrLanguage)) PdfOcrService.DefaultLanguageTag = st.OcrLanguage;
        // Hardware-adaptive default budget: respect user override, but clamp gently on low-RAM laptops
        int effBudget = HardwareProfile.Current.Tier == HardwareTier.Low
            ? Math.Min(st.PageCacheBudget, 10)
            : st.PageCacheBudget;
        PdfViewControl.PageCacheBudget = effBudget;
        SessionRecoveryStore.Enabled = st.EnableCrashRecovery;
        _defaultSaveAsCopy = st.DefaultSaveAsCopy;
        _backupBeforeOverwrite = st.BackupBeforeOverwrite;
        PdfEngine.LockOpenFilesAgainstDelete = st.LockOpenFilesAgainstDelete;
        OpenEachPdfInNewWindow = st.OpenEachPdfInNewWindow;
        PdfViewControl.ShowSidebarByDefault = st.ShowSidebarByDefault;
        PdfViewControl.HighClaritySupersampling = st.HighClaritySupersampling;
        MotionEffects.ReducedMotion = st.ReducedMotion;
        PdfSignatureService.StrictOfflineRevocation = st.StrictOfflineMode;
        PdfSignatureService.AlwaysCheckOnline = st.AlwaysCheckSignaturesOnline;
        _homeRecentAsList = !st.HomeRecentAsPages;
        DependencyUpdaterService.AutoCheckEnabled = st.AutoCheckDependencies;
        DependencyUpdaterService.LastCheckedUtc = st.LastDependencyCheckUtc;
        AppUpdaterService.AutoCheckEnabled = st.AutoCheckAppUpdates;
        AppUpdaterService.IncludePreReleases = st.IncludePreReleaseUpdates;
        AppUpdaterService.SkippedVersion = st.SkippedAppVersion ?? string.Empty;
        AppUpdaterService.LastCheckedUtc = st.LastAppUpdateCheckUtc;
        AppUpdaterService.LoadPersistedFeedCache(st.CachedUpdateFeedUrl, st.CachedUpdateFeedETag);
        Width = st.Width;
        Height = st.Height;
        if (!double.IsNaN(st.Left) && !double.IsNaN(st.Top))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = st.Left;
            Top = st.Top;
        }
        PdfViewControl.FirstPageAlone = st.FirstPageAlone;
        WindowState = st.IsMaximized ? WindowState.Maximized : WindowState.Normal;
        _isDark = st.IsDarkTheme;
        ApplyStudioVisualTheme();
    }

    static MainWindow() => Outside.IsOpen = (path, except) => Application.Current?.Windows.OfType<MainWindow>()
        .Any(w => w._tabs.Any(t => !ReferenceEquals(t.Engine, except) && string.Equals(t.Engine.FilePath, path, StringComparison.OrdinalIgnoreCase))) == true;

    private bool IsFileOpenInOtherWindow(string filePath, string? diskHash, out MainWindow? ownerWin, out int tabIdx)
    {
        ownerWin = null;
        tabIdx = -1;
        if (Application.Current is null) return false;
        foreach (MainWindow w in Application.Current.Windows.OfType<MainWindow>())
        {
            if (ReferenceEquals(w, this) || !w.IsLoaded) continue;
            int idx = w._tabs.FindIndex(t =>
                string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(diskHash) || string.Equals(t.Engine.ContentHash, diskHash, StringComparison.Ordinal)));
            if (idx >= 0) { ownerWin = w; tabIdx = idx; return true; }
        }
        return false;
    }

    private string MakeDisambiguatedDisplayName(string baseName)
    {
        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);
        int n = 2;
        while (_tabs.Any(t => string.Equals(t.Engine.FileName, $"{stem} ({n}){ext}", StringComparison.OrdinalIgnoreCase)))
            n++;
        return $"{stem} ({n}){ext}";
    }

    public void OpenPdfFile(string filePath, bool intoSplit = false)
    {
        if (MotionEffects.SuppressForAudit && File.Exists(filePath))
        {
            OpenPdfFileSync(filePath, intoSplit);
            return;
        }
        _ = OpenPdfFilesAsync([filePath], intoSplit);
    }

    /// <summary>Files handed over by Windows that are gone or are no PDF. Doing nothing would look like a broken app.</summary>
    internal void SayNotOpened(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        string names = string.Join(", ", paths.Take(3).Select(Path.GetFileName)) + (paths.Count > 3 ? $" and {paths.Count - 3} more" : "");
        bool gone = paths.All(p => !File.Exists(p));
        string why = gone ? $"{names} {(paths.Count == 1 ? "is" : "are")} no longer there. Maybe it was moved, renamed or deleted."
            : $"{names} {(paths.Count == 1 ? "is not a PDF" : "are not PDFs")}. To turn Word, Excel, PowerPoint files or pictures into a PDF, use Create PDF.";
        AppLogger.Warn("Open", "Not opened: " + why);
        SayFailed(paths.Count == 1 ? "The file was not opened" : "Some files were not opened", why);
    }

    public async Task OpenPdfFilesAsync(IReadOnlyList<string> filePaths, bool intoSplit = false)
    {
        var valid = filePaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
        SayNotOpened([.. filePaths.Where(p => !string.IsNullOrWhiteSpace(p) && !File.Exists(p))]);
        if (valid.Count == 0) return;

        bool multi = valid.Count > 1;
        BeginTaskProgress(multi ? $"Opening {valid.Count} PDF files..." : $"Opening {Path.GetFileName(valid[0])}...");
        int lastOpenedIdx = -1;
        List<RecentFileItem> recentSnapshot = _persistWindowState ? RecentFilesStore.Load() : [];
        var newlyOpenedRecents = new List<(string FilePath, int PageCount, long FileSizeBytes)>();
        try
        {
            for (int i = 0; i < valid.Count; i++)
            {
                if (_isClosed) break;
                string filePath = valid[i];
                if (multi)
                    UpdateTaskProgress($"Opening {Path.GetFileName(filePath)} ({i + 1}/{valid.Count})...", (i * 100.0) / valid.Count);

                bool pathOpenLocally = _tabs.Any(t => string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
                bool pathOpenElsewhere = Application.Current?.Windows.OfType<MainWindow>()
                    .Any(w => !ReferenceEquals(w, this) && w.IsLoaded && w._tabs.Any(t => string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase))) == true;

                string? diskHash = null;
                if (pathOpenLocally || pathOpenElsewhere)
                {
                    diskHash = await Task.Run(() =>
                    {
                        try { return PdfEngine.ComputeFileSha256(filePath); }
                        catch (Exception ex) { AppLogger.Warn("Open", "Could not hash open file for duplicate check", ex.Message); return (string?)null; }
                    });
                }

                int exactLocal = _tabs.FindIndex(t =>
                    string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(diskHash) || string.Equals(t.Engine.ContentHash, diskHash, StringComparison.Ordinal)));
                if (exactLocal >= 0)
                {
                    lastOpenedIdx = exactLocal;
                    continue;
                }

                if (IsFileOpenInOtherWindow(filePath, diskHash, out MainWindow? otherWin, out int otherIdx) && otherWin is not null)
                {
                    if (!multi)
                    {
                        SingleInstanceBus.BringWindowToForeground(otherWin);
                        otherWin.ActivateTab(otherIdx);
                    }
                    continue;
                }

                PdfEngine? engine;
                if ((pathOpenLocally || pathOpenElsewhere) && !string.IsNullOrEmpty(diskHash))
                {
                    string disamb = MakeDisambiguatedDisplayName(Path.GetFileName(filePath));
                    engine = await TryOpenDetachedSnapshotAsync(filePath, disamb);
                }
                else
                {
                    engine = await TryOpenWithPasswordPromptAsync(filePath);
                }

                if (engine is null || _isClosed)
                {
                    engine?.Dispose();
                    continue;
                }

                AppLogger.Action("Open", $"Opened '{engine.FileName}' ({engine.PageCount} pages, {engine.FileLength / 1024} KB, encrypted={engine.IsEncrypted}, tier={HardwareProfile.Current.Tier})");
                ReadingPositionSnapshot? savedPos = _persistWindowState ? RecentFilesStore.TryGetReadingPositionFromList(recentSnapshot, engine.FilePath) : null;
                newlyOpenedRecents.Add((engine.FilePath, engine.PageCount, engine.FileLength));
                var newTab = new TabDoc(engine, null);
                if (savedPos is not null && engine.PageCount > 0)
                    newTab.SavedState = BuildReadingRestoreState(savedPos, engine.PageCount);
                _tabs.Add(newTab);
                lastOpenedIdx = _tabs.Count - 1;
            }
        }
        finally
        {
            EndTaskProgress();
        }

        if (_isClosed) return;
        if (newlyOpenedRecents.Count > 0)
        {
            RecentFilesStore.RecordBatch(newlyOpenedRecents);
            if (_showingHome) RebuildRecentList();
        }
        if (lastOpenedIdx >= 0 && lastOpenedIdx < _tabs.Count)
        {
            if (intoSplit)
                OpenTabInSplitPane(lastOpenedIdx);
            else
                ActivateTab(lastOpenedIdx);
        }
    }

    internal void OpenPdfFileSync(string filePath, bool intoSplit = false)
    {
        if (!File.Exists(filePath)) return;

        bool pathOpenLocally = _tabs.Any(t => string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        bool pathOpenElsewhere = Application.Current?.Windows.OfType<MainWindow>()
            .Any(w => !ReferenceEquals(w, this) && w.IsLoaded && w._tabs.Any(t => string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase))) == true;

        string? diskHash = null;
        if (pathOpenLocally || pathOpenElsewhere)
        {
            try { diskHash = PdfEngine.ComputeFileSha256(filePath); }
            catch (Exception ex) { AppLogger.Warn("IO", "Disk hash check skipped", ex.Message); diskHash = null; }
        }

        int exactLocal = _tabs.FindIndex(t =>
            string.Equals(t.Engine.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(diskHash) || string.Equals(t.Engine.ContentHash, diskHash, StringComparison.Ordinal)));
        if (exactLocal >= 0)
        {
            if (intoSplit) OpenTabInSplitPane(exactLocal);
            else ActivateTab(exactLocal);
            return;
        }

        if (IsFileOpenInOtherWindow(filePath, diskHash, out MainWindow? otherWin, out int otherIdx) && otherWin is not null)
        {
            SingleInstanceBus.BringWindowToForeground(otherWin);
            otherWin.ActivateTab(otherIdx);
            return;
        }

        if ((pathOpenLocally || pathOpenElsewhere) && !string.IsNullOrEmpty(diskHash))
        {
            PdfEngine? detached = TryOpenDetachedSnapshot(filePath, MakeDisambiguatedDisplayName(Path.GetFileName(filePath)));
            if (detached is not null)
                OpenEngine(detached, intoSplit);
            return;
        }

        PdfEngine? engine = TryOpenWithPasswordPrompt(filePath);
        if (engine is null) return;

        OpenEngine(engine, intoSplit);
    }

    private async Task<PdfEngine?> TryOpenWithPasswordPromptAsync(string filePath)
    {
        string? password = null;
        while (true)
        {
            try
            {
                string? p = password;
                return await Task.Run(() => PdfEngine.OpenFile(filePath, p));
            }
            catch (PdfPasswordRequiredException)
            {
                if (password is null && KnownPassword(filePath) is { } known) { password = known; continue; }
                var dlg = new PasswordDialog(Path.GetFileName(filePath)) { Owner = this };
                if (dlg.ShowDialog() != true) return null;
                password = dlg.EnteredPassword;
            }
            catch (InvalidDataException ex)
            {
                return OfferRepairOfUnopenableFile(filePath, password, ex);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Open", $"Failed to open '{filePath}'", ex);
                MessageBox.Show(this, ex.Plain(), "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    /// <summary>A password that was typed for an open document and opens this file too, such as pages taken from it.</summary>
    private string? KnownPassword(string filePath) => _tabs.SelectMany(t => new[] { t.Engine.OpenedPassword, t.OriginalPassword })
        .Where(p => !string.IsNullOrEmpty(p)).Distinct().FirstOrDefault(p => { try { PdfEngine.OpenFile(filePath, p).Dispose(); return true; } catch (Exception) { return false; /* the answer: it does not open it */ } });

    private async Task<PdfEngine?> TryOpenDetachedSnapshotAsync(string filePath, string displayName)
    {
        byte[] bytes;
        try { bytes = await Task.Run(() => File.ReadAllBytes(filePath)); }
        catch (Exception ex)
        {
            AppLogger.Error("Open", $"Failed to read snapshot '{filePath}'", ex);
            MessageBox.Show(this, ex.Plain(), "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
        string? password = null;
        while (true)
        {
            try
            {
                string? p = password;
                return await Task.Run(() => PdfEngine.OpenBytes(bytes, filePath, displayName, p));
            }
            catch (PdfPasswordRequiredException)
            {
                var dlg = new PasswordDialog(displayName) { Owner = this };
                if (dlg.ShowDialog() != true) return null;
                password = dlg.EnteredPassword;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Open", $"Failed to open snapshot '{displayName}'", ex);
                MessageBox.Show(this, ex.Plain(), "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    private PdfEngine? TryOpenDetachedSnapshot(string filePath, string displayName)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(filePath); }
        catch (Exception ex)
        {
            AppLogger.Error("Open", $"Failed to read snapshot '{filePath}'", ex);
            MessageBox.Show(this, ex.Plain(), "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
        string? password = null;
        while (true)
        {
            try { return PdfEngine.OpenBytes(bytes, filePath, displayName, password); }
            catch (PdfPasswordRequiredException)
            {
                var dlg = new PasswordDialog(displayName) { Owner = this };
                if (dlg.ShowDialog() != true) return null;
                password = dlg.EnteredPassword;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Open", $"Failed to open snapshot '{displayName}'", ex);
                MessageBox.Show(this, ex.Plain(), "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    internal void BeginTaskProgress(string label, double? percent = null, CancellationTokenSource? cts = null, bool inDialog = false)
    {
        _activeTaskCount++;
        if (inDialog) _inDialogTaskCount++;
        _activeTaskLabel = string.IsNullOrWhiteSpace(label) ? "Background task" : label;
        if (cts is not null) _activeTaskCts.Add(cts);
        ShowTaskProgressHere();
        StatusProgressText.Text = _activeTaskLabel;
        SyncCancelTaskButton();
        ApplyProgressPercent(percent, _activeTaskLabel);
    }

    // A tool with a window or a place of its own shows its progress there
    private void ShowTaskProgressHere()
    {
        StatusProgressPanel.Visibility = _activeTaskCount > _inDialogTaskCount ? Visibility.Visible : Visibility.Collapsed;
        SyncJobsBar();
    }

    internal void UpdateTaskProgress(string label, double? percent = null)
    {
        if (_activeTaskCount <= 0) return;
        ShowTaskProgressHere();
        if (_activeTaskCts.Any(c => c.IsCancellationRequested))
        {
            StatusProgressText.Text = "Cancelling...";
            return;
        }
        if (!string.IsNullOrWhiteSpace(label))
            _activeTaskLabel = label;
        StatusProgressText.Text = _activeTaskLabel;
        ApplyProgressPercent(percent, _activeTaskLabel);
    }

    private void ApplyProgressPercent(double? percent, string label)
    {
        double? resolved = percent;
        if (resolved is null && DialogChrome.TryExtractPercent(label, out double parsed))
            resolved = parsed;

        if (resolved is double pct)
        {
            double clamped = Math.Clamp(pct, 0, 100);
            StatusProgressBar.IsIndeterminate = false;
            StatusProgressBar.Value = clamped;
        }
        else
        {
            StatusProgressBar.IsIndeterminate = true;
        }
    }

    internal void EndTaskProgress(CancellationTokenSource? cts = null, bool inDialog = false)
    {
        if (cts is not null)
        {
            _activeTaskCts.Remove(cts);
            if (!inDialog)
            {
                try { cts.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            }
        }
        if (inDialog) _inDialogTaskCount = Math.Max(0, _inDialogTaskCount - 1);
        _activeTaskCount = Math.Max(0, _activeTaskCount - 1);
        SyncCancelTaskButton();
        ShowTaskProgressHere();
        if (_activeTaskCount == 0)
        {
            _activeTaskLabel = string.Empty;
            StatusProgressPanel.Visibility = Visibility.Collapsed;
            StatusProgressBar.IsIndeterminate = true;
            StatusProgressBar.Value = 0;
            Mouse.OverrideCursor = null;
        }
    }

    private void SyncCancelTaskButton()
    {
        bool hasCancellable = _activeTaskCts.Count > 0;
        bool canCancel = hasCancellable && _activeTaskCts.Any(c => !c.IsCancellationRequested);
        if (StatusCancelTaskBtn is not null)
        {
            StatusCancelTaskBtn.Visibility = hasCancellable ? Visibility.Visible : Visibility.Collapsed;
            StatusCancelTaskBtn.IsEnabled = canCancel;
        }
    }

    private void CancelActiveTask_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTaskCts.Count == 0) return;
        if (StatusCancelTaskBtn is not null) StatusCancelTaskBtn.IsEnabled = false;
        StatusProgressText.Text = "Cancelling...";
        AppLogger.Action("Task", "User cancelled ongoing task");
        foreach (CancellationTokenSource cts in _activeTaskCts.ToArray())
        {
            try { cts.Cancel(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
    }

    private async Task<T> RunBusyTaskAsync<T>(string label, Func<T> backgroundWork)
    {
        BeginTaskProgress(label);
        Mouse.OverrideCursor = Cursors.AppStarting;
        try
        {
            return await Task.Run(backgroundWork);
        }
        finally
        {
            EndTaskProgress();
        }
    }

    private async Task<T> RunBusyTaskAsync<T>(string label, Func<CancellationToken, T> backgroundWork)
    {
        var cts = new CancellationTokenSource();
        BeginTaskProgress(label, cts: cts);
        Mouse.OverrideCursor = Cursors.AppStarting;
        try
        {
            return await Task.Run(() => backgroundWork(cts.Token), cts.Token);
        }
        finally
        {
            EndTaskProgress(cts);
        }
    }

    internal void OpenEngine(PdfEngine engine, bool intoSplit = false, string? existingRecoveryId = null)
    {
        AppLogger.Action("Open", $"Opened '{engine.FileName}' ({engine.PageCount} pages, {engine.FileLength / 1024} KB, encrypted={engine.IsEncrypted})");
        ReadingPositionSnapshot? savedPos = _persistWindowState ? RecentFilesStore.TryGetReadingPosition(engine.FilePath) : null;
        RecentFilesStore.Record(engine.FilePath, engine.PageCount, engine.FileLength);
        if (_showingHome) RebuildRecentList();
        var newTab = new TabDoc(engine, existingRecoveryId);
        if (savedPos is not null && engine.PageCount > 0)
            newTab.SavedState = BuildReadingRestoreState(savedPos, engine.PageCount);
        _tabs.Add(newTab);
        int newIdx = _tabs.Count - 1;
        if (intoSplit)
            OpenTabInSplitPane(newIdx);
        else
            ActivateTab(newIdx);
        if (_persistWindowState)
            DocumentOcrIndexService.SchedulePreIndex(engine, focusPageIndex: 0, forcePriority: false);
    }

    internal static PdfViewState BuildReadingRestoreState(ReadingPositionSnapshot pos, int pageCount)
    {
        int pg = Math.Clamp(pos.Page, 1, Math.Max(1, pageCount));
        return new PdfViewState(
            Zoom: pos.Zoom,
            FitMode: pos.FitMode,
            LayoutMode: pos.LayoutMode,
            NightPages: false,
            RotationSteps: 0,
            SidebarVisible: PdfViewControl.ShowSidebarByDefault,
            VerticalOffset: -1.0, // Sentinel: jump cleanly to CurrentPage after layout
            HorizontalOffset: 0,
            CurrentPage: pg,
            SearchQuery: string.Empty,
            SearchMatchCase: false,
            SearchOpen: false,
            PagePart: pos.PagePart);
    }

    private void PersistTabReadingPosition(TabDoc tab)
    {
        if (!_persistWindowState || IsSyntheticOrTempPath(tab.Engine.FilePath)) return;
        PdfViewState? st = ReferenceEquals(PrimaryView.Engine, tab.Engine)
            ? PrimaryView.CaptureState()
            : ReferenceEquals(SplitView.Engine, tab.Engine)
                ? SplitView.CaptureState()
                : tab.SavedState;
        if (st is null) return;
        var place = (tab.Engine.FilePath, st.CurrentPage, st.Zoom, st.FitMode, st.LayoutMode, Math.Round(st.PagePart, 3));
        if (place == _savedPlace) return;
        _savedPlace = place;
        RecentFilesStore.SaveReadingPosition(tab.Engine.FilePath, st.CurrentPage, st.Zoom, st.FitMode, st.LayoutMode, pagePart: st.PagePart);
    }

    // Also saved while reading, so that a power cut does not lose the place
    private (string, int, double, PdfFitMode, PdfPageLayoutMode, double) _savedPlace;
    private readonly System.Windows.Threading.DispatcherTimer _placeTimer = new(System.Windows.Threading.DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(30) };

    internal void SaveReadingPlace()
    {
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count) PersistTabReadingPosition(_tabs[_activeTabIndex]);
    }

    private IReadOnlyList<(string FilePath, string FileName, PdfEngine Engine)> GetOpenTabsForSearch()
        => _tabs.Select(t => (t.Engine.FilePath, t.Engine.FileName, t.Engine)).ToList();

    private void HandleCrossTabSearchMatch(string targetFilePath, SearchMatch match)
    {
        int idx = _tabs.FindIndex(t => string.Equals(t.Engine.FilePath, targetFilePath, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        ActivateTab(idx, forcePrimary: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_activeTabIndex == idx)
                PrimaryView.FocusExternalSearchMatch(match);
        });
    }

    private PdfEngine? TryOpenWithPasswordPrompt(string filePath)
    {
        string? password = null;
        while (true)
        {
            try
            {
                return PdfEngine.OpenFile(filePath, password);
            }
            catch (PdfPasswordRequiredException)
            {
                if (password is null && KnownPassword(filePath) is { } known) { password = known; continue; }
                var dlg = new PasswordDialog(Path.GetFileName(filePath)) { Owner = this };
                if (dlg.ShowDialog() != true) return null;
                password = dlg.EnteredPassword;
            }
            catch (InvalidDataException ex)
            {
                return OfferRepairOfUnopenableFile(filePath, password, ex);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Open", $"Failed to open '{filePath}'", ex);
                MessageBox.Show(this, ex.Plain(), "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    /// <summary>
    /// Runs slow work on a worker thread and returns when it is done, keeping the window painted and showing progress meanwhile.
    /// Input is blocked so the document cannot change underneath. For callers that need the result before they return (save, close).
    /// </summary>
    internal T RunWithWindowAlive<T>(string label, Func<T> work)
    {
        if (Dispatcher.HasShutdownStarted) return work();
        IInputElement? focused = Keyboard.FocusedElement;
        bool wasEnabled = IsEnabled;
        BeginTaskProgress(label);
        IsEnabled = false;
        try
        {
            Task<T> task = Task.Run(work);
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => frame.Continue = false, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            return task.GetAwaiter().GetResult();
        }
        finally
        {
            IsEnabled = wasEnabled;
            EndTaskProgress();
            focused?.Focus();
        }
    }

    /// <summary>Asks before repairing. The original file is never touched: the result opens as a new, unsaved document.</summary>
    private PdfEngine? OfferRepairOfUnopenableFile(string filePath, string? password, InvalidDataException reason)
    {
        string name = Path.GetFileName(filePath);
        AppLogger.Error("Open", $"Failed to open '{filePath}'", reason);
        if (new FileInfo(filePath) is { Exists: true, Length: < 64 })
        {
            MessageBox.Show(this, $"\"{name}\" is empty, so there is nothing to open. Ask the sender for a fresh copy, or download it again.", "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
        if (MessageBox.Show(this, $"\"{name}\" could not be opened.\n\n{reason.Message}\n\nTry to rebuild it from the parts that are still readable? Your original file will not be changed.", "Could Not Open PDF", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return null;
        return RebuildDamaged(filePath, password);
    }

    /// <summary>For files that open, but show empty pages or trouble other programs. The same that is offered when a file does not open.</summary>
    private void RepairPdf_Click(object sender, RoutedEventArgs e)
    {
        if (PickPdfFile("Choose the PDF to Repair") is not { } path) return;
        if (RebuildDamaged(path, null) is not { } repaired) return;
        ToolUsageStore.Record("repair");
        OpenEngine(repaired);
    }

    private PdfEngine? RebuildDamaged(string filePath, string? password)
    {
        string name = Path.GetFileName(filePath);
        try
        {
            byte[]? repaired = RunWithWindowAlive($"Repairing {name}...", () => QpdfNativeOptimizer.TryRepair(File.ReadAllBytes(filePath), password, out _));
            if (repaired is null)
            {
                MessageBox.Show(this, $"\"{name}\" is too badly damaged to rebuild. Ask the sender for a fresh copy, or download it again.", "Repair Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
            // A bare file name marks the document as never saved, so Save asks for a location instead of replacing the original.
            string repairedName = Path.GetFileNameWithoutExtension(name) + " (repaired).pdf";
            PdfEngine engine = PdfEngine.OpenBytes(repaired, repairedName, repairedName, password);
            AppLogger.Action("Open", $"Repaired '{name}': {engine.PageCount} page(s) recovered");
            MessageBox.Show(this, $"Recovered {Words.N(engine.PageCount, "page")} from \"{name}\".\n\nCompare it with another copy if you can: pages or details may be missing. Use Save to keep the repaired copy.", "Repaired Copy Opened", MessageBoxButton.OK, MessageBoxImage.Information);
            return engine;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Open", $"Repair of '{filePath}' failed", ex);
            MessageBox.Show(this, $"\"{name}\" could not be repaired: {ex.Plain()}", "Repair Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
    }

    private TabDoc? FindTabForEngine(PdfEngine? engine)
        => engine is null ? null : _tabs.FirstOrDefault(t => ReferenceEquals(t.Engine, engine));

    private static void ClearUndoStack(List<UndoEntry> stack)
    {
        for (int i = 0; i < stack.Count; i++)
            UndoSpillStore.DeleteSpill(stack[i].SpillPath);
        stack.Clear();
    }

    private static void TrimUndoStackToBudget(List<UndoEntry> stack, string tabRecoveryId)
    {
        while (stack.Count > MaxUndoSteps)
        {
            UndoSpillStore.DeleteSpill(stack[0].SpillPath);
            stack.RemoveAt(0);
        }

        // Keep the newest MaxHotRamUndoSteps revisions hot in RAM (within budget); spill older revisions to DPAPI disk files
        long hotRamBytes = 0;
        int hotCount = 0;
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            UndoEntry entry = stack[i];
            if (entry.Bytes is null) continue;

            bool keepHot = hotCount < MaxHotRamUndoSteps &&
                           (hotRamBytes + entry.ByteLength <= MaxUndoTotalBytesPerTab || hotCount == 0 && entry.ByteLength <= MaxUndoTotalBytesPerTab);
            if (keepHot)
            {
                hotCount++;
                hotRamBytes += entry.ByteLength;
                continue;
            }

            try
            {
                string spillPath = UndoSpillStore.WriteSpill(tabRecoveryId, entry.Bytes);
                entry.SpillPath = spillPath;
                entry.Bytes = null;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("History", "Disk undo spillover failed; enforcing RAM budget", ex.Message);
                hotRamBytes += entry.ByteLength;
            }
        }

        // Fallback RAM safety guard if spillover was unavailable (e.g. disk full)
        long inRamTotal = stack.Sum(e => e.Bytes?.LongLength ?? 0L);
        while (stack.Count > 1 && inRamTotal > MaxUndoTotalBytesPerTab)
        {
            UndoEntry oldest = stack[0];
            inRamTotal -= oldest.Bytes?.LongLength ?? 0L;
            UndoSpillStore.DeleteSpill(oldest.SpillPath);
            stack.RemoveAt(0);
        }
    }

    private void CheckVisibleTabsForExternalDiskChanges()
    {
        if (_isClosed || _showingHome) return;
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            CheckTabForExternalDiskChange(_tabs[_activeTabIndex], PrimaryView);
        if (_splitEnabled && _splitTabIndex >= 0 && _splitTabIndex < _tabs.Count)
            CheckTabForExternalDiskChange(_tabs[_splitTabIndex], SplitView);
    }

    private void CheckTabForExternalDiskChange(TabDoc? tab, PdfViewControl view)
    {
        if (_isClosed || tab is null || !ReferenceEquals(view.Engine, tab.Engine)) return;
        string path = tab.Engine.FilePath;
        if (IsSyntheticOrTempPath(path) || tab.Engine.DiskLastWriteUtc is not DateTime knownUtc)
        {
            view.HideExternalChangeBanner();
            return;
        }
        try
        {
            if (!File.Exists(path))
            {
                view.HideExternalChangeBanner();
                return;
            }
            DateTime curUtc = File.GetLastWriteTimeUtc(path);
            if (Math.Abs((curUtc - knownUtc).TotalSeconds) > 2.0)
            {
                if (tab.DismissedDiskWriteUtc is DateTime dismissed && Math.Abs((curUtc - dismissed).TotalSeconds) <= 2.0)
                    view.HideExternalChangeBanner();
                else
                    view.ShowExternalChangeBanner(tab.Engine.FileName, tab.IsModified);
            }
            else
            {
                view.HideExternalChangeBanner();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("File", $"External disk-change check skipped for '{tab.Engine.FileName}'", ex.Message);
        }
    }

    private void DismissExternalChangeForView(PdfViewControl view)
    {
        TabDoc? tab = FindTabForEngine(view.Engine);
        if (tab is null) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(tab.Engine.FilePath) && File.Exists(tab.Engine.FilePath))
                tab.DismissedDiskWriteUtc = File.GetLastWriteTimeUtc(tab.Engine.FilePath);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("File", "Could not record dismissed disk-change timestamp", ex.Message);
        }
        if (ReferenceEquals(PrimaryView.Engine, tab.Engine)) PrimaryView.HideExternalChangeBanner();
        if (ReferenceEquals(SplitView.Engine, tab.Engine)) SplitView.HideExternalChangeBanner();
    }

    private void ReloadViewFromDisk(PdfViewControl view)
    {
        TabDoc? tab = FindTabForEngine(view.Engine);
        if (tab is null) return;
        PdfEngine oldEngine = tab.Engine;
        string path = oldEngine.FilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            MessageBox.Show(this, $"File no longer exists on disk:\n{path}", "Reload from Disk", MessageBoxButton.OK, MessageBoxImage.Warning);
            view.HideExternalChangeBanner();
            return;
        }
        if (tab.IsModified)
        {
            MessageBoxResult res = MessageBox.Show(
                this,
                $"\"{oldEngine.FileName}\" has unsaved edits in KoraKagaz.\n\nReloading from disk will discard your unsaved edits. Continue?",
                "Reload Modified Document",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;
        }

        if (Reload(tab, oldEngine.OpenedPassword)) view.ShowToast($"Reloaded latest version of \"{tab.Engine.FileName}\" from disk");
    }

    /// <summary>After a tool replaced the file of an open document: its tab shows the new content. Else the old content would be saved over it later.</summary>
    private void ShowNewContent(string path, string? password)
    {
        if (_tabs.FirstOrDefault(t => string.Equals(t.Engine.FilePath, path, StringComparison.OrdinalIgnoreCase)) is { } tab) Reload(tab, password);
    }

    private bool Reload(TabDoc tab, string? password)
    {
        PdfEngine oldEngine = tab.Engine;
        string path = oldEngine.FilePath;
        PdfEngine? reloaded = null;
        try
        {
            reloaded = PdfEngine.OpenFile(path, password);
        }
        catch (PdfPasswordRequiredException)
        {
            reloaded = TryOpenWithPasswordPrompt(path);
        }
        catch (Exception ex)
        {
            AppLogger.Error("File", $"Reload from disk failed for '{path}'", ex);
            MessageBox.Show(this, $"Could not reload PDF from disk:\n{ex.Plain()}", "Reload Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        if (reloaded is null) return false;

        ClearUndoStack(tab.UndoStack);
        ClearUndoStack(tab.RedoStack);
        tab.Engine = reloaded;
        tab.IsModified = false;
        tab.CurrentRevision = 0;
        tab.SavedRevision = 0;
        tab.NextRevision = 0;
        tab.DismissedDiskWriteUtc = null;
        tab.RedactSession = null;
        tab.WasOriginallyEncrypted = reloaded.IsEncrypted;
        tab.OriginalPassword = reloaded.OpenedPassword;
        tab.OriginalPermissions = reloaded.DocumentPermissions;
        tab.Protection = null;
        if (_persistWindowState) SessionRecoveryStore.RemoveSnapshot(tab.RecoveryId);

        if (ReferenceEquals(PrimaryView.Engine, oldEngine))
        {
            PrimaryView.ReloadDocumentPreservingView(reloaded);
            PrimaryView.HideExternalChangeBanner();
            if (_showingOrganizeGrid) OrganizeGridView.LoadDocument(reloaded);
        }
        if (ReferenceEquals(SplitView.Engine, oldEngine))
        {
            SplitView.ReloadDocumentPreservingView(reloaded);
            SplitView.HideExternalChangeBanner();
        }

        ForgetReadText(oldEngine);
        oldEngine.Dispose();
        RebuildTabStrip();
        SyncToolbar();
        return true;
    }

    private bool IsProtected(PdfEngine eng) => eng.IsEncrypted || FindTabForEngine(eng) is { WasOriginallyEncrypted: true };

    /// <summary>Gives a file made from this document the same protection. A document that was changed is open inside the app, but still counts as protected.</summary>
    private Func<byte[], byte[]> ProtectedLike(PdfEngine eng)
    {
        if (eng.IsEncrypted)
        {
            (string? password, uint limits) = (eng.OpenedPassword, eng.DocumentPermissions);
            byte[]? like = null;
            return made => PdfProtectionCopy.Keep(made, like ??= PdfProtectionCopy.Remember(eng.RawBytes, password), password, limits);
        }
        if (FindTabForEngine(eng) is not { WasOriginallyEncrypted: true } tab) return made => made;
        (Task<byte[]?>? kept, string? known, uint allowed) = (tab.Protection, tab.OriginalPassword, tab.OriginalPermissions);
        return made => PdfProtectionCopy.Keep(made, kept?.GetAwaiter().GetResult(), known, allowed);
    }

    private static string SignatureNote(PdfEngine eng) => eng.SignatureCount > 0 ? $" The {(eng.SignatureCount == 1 ? "signature is" : "signatures are")} only valid in the original." : "";

    private void SayUnprotected(string path) => ShowToolNote("The new file has no password", $"One of the files was protected. {Path.GetFileName(path)} opens without a password.", stays: true, null, ("Set a password", () => SecurityPdf_Click(this, new RoutedEventArgs())));

    internal void SyncWindowTitle()
    {
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            Title = $"{_tabs[_activeTabIndex].Engine.FileName} — KoraKagaz";
        else
            Title = "KoraKagaz";
    }

    private static void ProtectUnsavedWork(TabDoc tab, PdfViewControl view, PdfEngine engine, byte[] bytes)
    {
        if (SessionRecoveryStore.SaveDirtySnapshotAsync(tab.RecoveryId, engine.FilePath, engine.FileName, bytes) || tab.RecoveryLimitWarned) return;
        tab.RecoveryLimitWarned = true;
        view.ShowToast($"This file is over {SessionRecoveryStore.MaxSnapshotBytes / (1024 * 1024)} MB, so unsaved changes cannot be recovered after a crash. Save often with Ctrl+S.");
    }

    internal bool ApplyEditToView(PdfViewControl view, byte[] updatedBytes, int affectedPageIndex = -1, PdfEngine? expectedEngine = null, string? actionLabel = null)
    {
        TabDoc? tab = expectedEngine is not null ? FindTabForEngine(expectedEngine) : FindTabForEngine(view.Engine);
        PdfEngine? oldEngine = expectedEngine ?? view.Engine;
        if (oldEngine is null || (expectedEngine is not null && tab is null))
            return false;

        if (_persistWindowState && tab is not null && oldEngine.SignatureCount > 0 && !tab.SignedEditWarned)
        {
            tab.SignedEditWarned = true;
            AppLogger.Warn("DSC", $"Editing digitally signed PDF '{oldEngine.FileName}' invalidates existing digital signature(s).");
            MessageBox.Show(
                this,
                $"Warning: \"{oldEngine.FileName}\" contains {Words.N(oldEngine.SignatureCount, "digital signature")}.\n\nA change makes the signatures invalid. Use 'Save As' (Ctrl+Shift+S) if you want to keep the original signed copy intact.",
                "Editing Digitally Signed PDF",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        PdfEngine nextEngine;
        try
        {
            nextEngine = PdfEngine.OpenBytes(
                updatedBytes,
                oldEngine.FilePath,
                oldEngine.FileName,
                oldEngine.OpenedPassword,
                knownPageSizes: affectedPageIndex >= 0 ? oldEngine.PageSizes : null,
                carryLayoutsFrom: affectedPageIndex >= 0 ? oldEngine : null,
                invalidatedPage: affectedPageIndex);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Edit", "Failed to reload edited PDF bytes", ex);
            MessageBox.Show(this, $"Failed to reload edited PDF: {ex.Plain()}", "Edit Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        bool dirtyChanged = false;
        if (tab is not null)
        {
            if (oldEngine.IsEncrypted)
            {
                tab.WasOriginallyEncrypted = true;
                tab.OriginalPermissions = oldEngine.DocumentPermissions;
                if (!string.IsNullOrEmpty(oldEngine.OpenedPassword))
                    tab.OriginalPassword = oldEngine.OpenedPassword;
                if (!nextEngine.IsEncrypted)
                {
                    byte[] closed = oldEngine.RawBytes;
                    string? opened = oldEngine.OpenedPassword;
                    tab.Protection = Task.Run(() => PdfProtectionCopy.Remember(closed, opened));
                }
            }
            bool wasModified = tab.IsModified;
            string cleanLabel = string.IsNullOrWhiteSpace(actionLabel) ? "Edit" : actionLabel.Trim();
            tab.UndoStack.Add(new UndoEntry(oldEngine.RawBytes, affectedPageIndex, tab.CurrentRevision, cleanLabel));
            TrimUndoStackToBudget(tab.UndoStack, tab.RecoveryId);
            ClearUndoStack(tab.RedoStack);
            tab.Engine = nextEngine;
            tab.RedactSession = null;
            tab.CurrentRevision = ++tab.NextRevision;
            tab.IsModified = tab.CurrentRevision != tab.SavedRevision;
            if (_persistWindowState && SessionRecoveryStore.Enabled)
                ProtectUnsavedWork(tab, view, nextEngine, updatedBytes);
            dirtyChanged = wasModified != tab.IsModified;
        }

        bool sameInPrimary = ReferenceEquals(PrimaryView.Engine, oldEngine);
        bool sameInSplit = ReferenceEquals(SplitView.Engine, oldEngine);

        if (sameInPrimary)
        {
            PrimaryView.ReloadDocumentPreservingView(nextEngine, affectedPageIndex);
            if (_showingOrganizeGrid) OrganizeGridView.LoadDocument(nextEngine);
        }
        if (sameInSplit) SplitView.ReloadDocumentPreservingView(nextEngine, affectedPageIndex);

        nextEngine.PreserveDiskLastWriteUtc(oldEngine.DiskLastWriteUtc);
        ForgetReadText(oldEngine);
        oldEngine.Dispose();
        nextEngine.ReacquireOpenFileLock();
        if (dirtyChanged) RebuildTabStrip();
        SyncToolbar();
        return true;
    }

    /// <summary>The document of a view with everything in it: also what is still being typed into a form, or being written.</summary>
    private PdfEngine? Settled(PdfViewControl view)
    {
        DrainPendingViewEditsSynchronously();
        return view.Engine;
    }

    private void DrainPendingViewEditsSynchronously()
    {
        PrimaryView.CommitPendingFormEdit();
        SplitView.CommitPendingFormEdit();
        for (int pass = 0; pass < 4; pass++)
        {
            var pending = new List<Task>(2);
            if (PrimaryView.HasPendingEdits) pending.Add(PrimaryView.DrainPendingEditsAsync());
            if (SplitView.HasPendingEdits) pending.Add(SplitView.DrainPendingEditsAsync());
            if (pending.Count == 0) return;

            Task all = Task.WhenAll(pending);
            if (all.IsCompleted) continue;

            var frame = new DispatcherFrame();
            // Safety ceiling avoids permanent UI freeze if a background edit ever stalls unexpectedly.
            Task waitWithCap = Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(15)));
            _ = waitWithCap.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
            if (!waitWithCap.IsCompleted)
                Dispatcher.PushFrame(frame);
            if (!all.IsCompleted)
            {
                AppLogger.Warn("Edit", "Timed out waiting for pending background edits to drain");
                return;
            }
        }
    }

    private void UndoOrRedo(bool isRedo, bool quiet = false)
    {
        DrainPendingViewEditsSynchronously();
        TabDoc? tab = FindTabForEngine(_activeView.Engine);
        if (tab is null) return;

        List<UndoEntry> fromStack = isRedo ? tab.RedoStack : tab.UndoStack;
        List<UndoEntry> toStack = isRedo ? tab.UndoStack : tab.RedoStack;
        if (fromStack.Count == 0) return;

        UndoEntry entry = fromStack[^1];
        PdfEngine oldEngine = tab.Engine;
        int pageHint = entry.AffectedPageIndex;
        byte[] entryBytes;
        PdfEngine restored;
        try
        {
            entryBytes = entry.Bytes ?? (!string.IsNullOrEmpty(entry.SpillPath)
                ? UndoSpillStore.ReadSpill(entry.SpillPath)
                : throw new InvalidOperationException("Undo revision data is unavailable."));
            restored = PdfEngine.OpenBytes(
                entryBytes,
                oldEngine.FilePath,
                oldEngine.FileName,
                oldEngine.OpenedPassword,
                knownPageSizes: pageHint >= 0 ? oldEngine.PageSizes : null,
                carryLayoutsFrom: pageHint >= 0 ? oldEngine : null,
                invalidatedPage: pageHint);
        }
        catch (Exception ex)
        {
            AppLogger.Error("History", isRedo ? "Redo failed to reload PDF" : "Undo failed to reload PDF", ex);
            MessageBox.Show(this, $"Could not {(isRedo ? "redo" : "undo")}: {ex.Plain()}", "History Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        fromStack.RemoveAt(fromStack.Count - 1);
        UndoSpillStore.DeleteSpill(entry.SpillPath);
        toStack.Add(new UndoEntry(oldEngine.RawBytes, pageHint, tab.CurrentRevision, entry.ActionLabel));
        TrimUndoStackToBudget(toStack, tab.RecoveryId);

        bool wasModified = tab.IsModified;
        tab.Engine = restored;
        tab.CurrentRevision = entry.Revision;
        tab.IsModified = tab.CurrentRevision != tab.SavedRevision;
        bool dirtyChanged = wasModified != tab.IsModified;

        if (_persistWindowState)
        {
            if (tab.IsModified && SessionRecoveryStore.Enabled)
                ProtectUnsavedWork(tab, _activeView, restored, entryBytes);
            else
                SessionRecoveryStore.RemoveSnapshot(tab.RecoveryId);
        }

        if (ReferenceEquals(PrimaryView.Engine, oldEngine))
        {
            PrimaryView.ReloadDocumentPreservingView(restored, pageHint);
            if (_showingOrganizeGrid) OrganizeGridView.LoadDocument(restored);
        }
        if (ReferenceEquals(SplitView.Engine, oldEngine)) SplitView.ReloadDocumentPreservingView(restored, pageHint);

        ForgetReadText(oldEngine);
        oldEngine.Dispose();
        string opLabel = string.IsNullOrWhiteSpace(entry.ActionLabel) ? "Edit" : entry.ActionLabel;
        AppLogger.Action("History", isRedo ? $"Redo applied: {opLabel}" : $"Undo applied: {opLabel}");
        if (!quiet) _activeView.ShowToast(isRedo ? $"Redid: {opLabel}" : $"Undid: {opLabel}");
        if (dirtyChanged) RebuildTabStrip();
        SyncToolbar();
    }

    /// <summary>
    /// Text read from a version of a document that is closed or replaced, by a redaction for example, must not stay in memory.
    /// It is kept while another tab shows the same version.
    /// </summary>
    private void ForgetReadText(PdfEngine leaving)
    {
        if (leaving.CachedContentHash is not { Length: > 0 } hash) return;
        if (_tabs.Any(t => !ReferenceEquals(t.Engine, leaving) && t.Engine.CachedContentHash == hash)) return;
        DocumentOcrIndexService.InvalidateDocument(hash);
        AiPrivacyFirewall.Forget(hash);
    }

    internal static bool IsSyntheticOrTempPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) return true;
        return filePath.Contains("KoraKagaz_DropConverted", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains("KoraKagaz_Revisions", StringComparison.OrdinalIgnoreCase)
            || filePath.Contains("\\recovery\\", StringComparison.OrdinalIgnoreCase);
    }

    private bool SaveDocument(PdfEngine engine, TabDoc? tab, bool saveAs, bool promptSaveChoice = false)
    {
        DrainPendingViewEditsSynchronously(); // with the form field that is still being typed in
        if (tab is not null && !ReferenceEquals(tab.Engine, engine))
            engine = tab.Engine;

        string targetPath = engine.FilePath;
        bool isSyntheticPath = IsSyntheticOrTempPath(targetPath);
        bool chooseCustomLocation = saveAs || isSyntheticPath;

        bool lostEncryption = tab is not null && tab.WasOriginallyEncrypted && !engine.IsEncrypted;
        bool willReEncrypt = false;
        if (lostEncryption && tab is not null)
        {
            if (!string.IsNullOrEmpty(tab.OriginalPassword) || (tab.Protection is { } kept && RunWithWindowAlive("Reading the protection...", () => kept.GetAwaiter().GetResult()) is not null))
            {
                willReEncrypt = true;
            }
            else
            {
                MessageBoxResult encRes = MessageBox.Show(
                    this,
                    $"Security Warning: \"{engine.FileName}\" was originally password-protected/restricted, and this edit produced an unprotected PDF.\n\nTo avoid overwriting the protected original with an open file, KoraKagaz will prompt for 'Save As'.\n\nContinue to Save As?",
                    "Encryption Protection Warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (encRes != MessageBoxResult.Yes) return false;
                chooseCustomLocation = true;
            }
        }

        if (!chooseCustomLocation && promptSaveChoice)
        {
            var choiceDlg = new SaveChoiceDialog(engine.FileName, targetPath, engine.SignatureCount > 0) { Owner = this };
            if (choiceDlg.ShowDialog() != true || choiceDlg.Choice == SaveChoiceResult.Cancel)
                return false;
            chooseCustomLocation = choiceDlg.Choice == SaveChoiceResult.CustomLocation;
        }

        if (chooseCustomLocation)
        {
            string? fallbackDir = !isSyntheticPath ? Path.GetDirectoryName(targetPath) : null;
            var dlg = new SaveFileDialog
            {
                Filter = "PDF Documents (*.pdf)|*.pdf",
                FileName = engine.FileName,
                DefaultExt = ".pdf"
            };
            DialogPathMemory.ApplySaveDirectory(dlg, fallbackDir);
            if (Outside.Choose(dlg, this, engine) != true) return false;
            targetPath = dlg.FileName;
            DialogPathMemory.RememberSavePath(targetPath);
        }

        bool conflictsWithOtherTab = _tabs.Any(t => !ReferenceEquals(t, tab) && string.Equals(t.Engine.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (conflictsWithOtherTab || IsFileOpenInOtherWindow(targetPath, diskHash: null, out _, out _))
        {
            MessageBox.Show(this, $"\"{Path.GetFileName(targetPath)}\" is currently open in another tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (string.Equals(targetPath, engine.FilePath, StringComparison.OrdinalIgnoreCase) &&
            engine.DiskLastWriteUtc is DateTime knownUtc &&
            File.Exists(targetPath))
        {
            DateTime curDiskUtc = File.GetLastWriteTimeUtc(targetPath);
            if (Math.Abs((curDiskUtc - knownUtc).TotalSeconds) > 2.0)
            {
                MessageBoxResult ow = MessageBox.Show(
                    this,
                    $"\"{Path.GetFileName(targetPath)}\" was modified on disk by another program since you opened it.\n\nOverwrite it with your KoraKagaz copy anyway?",
                    "File Changed on Disk",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (ow != MessageBoxResult.Yes) return false;
            }
        }

        try
        {
            bool samePath = string.Equals(targetPath, engine.FilePath, StringComparison.OrdinalIgnoreCase);
            bool isInPlaceOverwrite = samePath && File.Exists(targetPath);
            bool backup = _backupBeforeOverwrite && isInPlaceOverwrite;
            string? savedPassword = willReEncrypt ? tab!.OriginalPassword : engine.OpenedPassword;
            string saveLabel = $"Saving {Path.GetFileName(targetPath)}...";
            byte[] bytesToSave = [];
            bool wasRepaired = false;
            try
            {
                bytesToSave = RunWithWindowAlive(saveLabel, () =>
                {
                    byte[] bytes = engine.HasOpenFileLock && samePath ? engine.DetachFileStreamForOverwrite() : engine.RawBytes;
                    if (willReEncrypt)
                    {
                        uint pBits = tab!.OriginalPermissions;
                        bytes = (tab.Protection?.GetAwaiter().GetResult() is { } like ? PdfProtectionCopy.Apply(bytes, like, savedPassword) : null)
                            ?? PdfOperations.Protect(bytes, null, savedPassword, savedPassword,
                            allowPrint: (pBits & 0x0004u) != 0, allowCopy: (pBits & 0x0010u) != 0, allowModify: (pBits & 0x0008u) != 0);
                    }
                    bytesToSave = bytes;
                    PdfOperations.SaveAtomic(targetPath, bytes, backup, savedPassword, engine.PageCount);
                    return bytes;
                });
            }
            catch (InvalidDataException damaged)
            {
                AppLogger.Warn("File", "Integrity check rejected the document being saved", damaged.Message);
                byte[]? repaired = RunWithWindowAlive("Checking the document...", () => QpdfNativeOptimizer.TryRepair(bytesToSave, savedPassword, out int n) is { } r && n == engine.PageCount ? r : null);
                if (repaired is null) throw;
                if (MessageBox.Show(this, $"\"{engine.FileName}\" has internal damage, so it was not saved as it is.\n\nKoraKagaz can rebuild it with all {Words.N(engine.PageCount, "page")} and save that instead. Digital signatures in the file would no longer be valid.\n\nSave a rebuilt copy to \"{Path.GetFileName(targetPath)}\"?", "Damaged PDF", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return false;
                RunWithWindowAlive(saveLabel, () => { PdfOperations.SaveAtomic(targetPath, repaired, backup, savedPassword, engine.PageCount); return true; });
                bytesToSave = repaired;
                wasRepaired = true;
            }
            if (tab is not null)
            {
                bool pathChanged = !string.Equals(targetPath, engine.FilePath, StringComparison.OrdinalIgnoreCase);
                if (pathChanged || willReEncrypt || wasRepaired)
                {
                    PdfEngine reopened = PdfEngine.OpenBytes(bytesToSave, targetPath, Path.GetFileName(targetPath), savedPassword);
                    reopened.ReacquireOpenFileLock();
                    bool inPrimary = ReferenceEquals(PrimaryView.Engine, engine);
                    bool inSplit = ReferenceEquals(SplitView.Engine, engine);
                    tab.Engine = reopened;
                    if (inPrimary)
                    {
                        PrimaryView.ReloadDocumentPreservingView(reopened);
                        if (_showingOrganizeGrid) OrganizeGridView.LoadDocument(reopened);
                    }
                    if (inSplit) SplitView.ReloadDocumentPreservingView(reopened);
                    if (pathChanged)
                    {
                        if (inPrimary) PrimaryTitleText.Text = $"Left: {reopened.FileName}";
                        if (inSplit) SplitTitleText.Text = $"Right: {reopened.FileName}";
                        SyncWindowTitle();
                        RecentFilesStore.Record(targetPath, reopened.PageCount, reopened.FileLength);
                        RebuildRecentList();
                    }
                    engine.Dispose();
                }
                else
                {
                    engine.RefreshDiskLastWriteUtc(targetPath);
                    engine.ReacquireOpenFileLock();
                }
                tab.DismissedDiskWriteUtc = null;
                if (ReferenceEquals(PrimaryView.Engine, tab.Engine)) PrimaryView.HideExternalChangeBanner();
                if (ReferenceEquals(SplitView.Engine, tab.Engine)) SplitView.HideExternalChangeBanner();
                tab.SavedRevision = tab.CurrentRevision;
                tab.IsModified = false;
                if (_persistWindowState) SessionRecoveryStore.RemoveSnapshot(tab.RecoveryId);
            }
            RebuildTabStrip();
            SyncToolbar();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("File", $"Failed to save '{targetPath}'", ex);
            MessageBox.Show(this, $"Could not save PDF: {ex.Plain()}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private bool ConfirmCloseDirtyTab(TabDoc tab)
    {
        if (!tab.IsModified) return true;
        MessageBoxResult res = MessageBox.Show(
            this,
            $"Save changes to \"{tab.Engine.FileName}\" before closing?",
            "Unsaved Changes",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (res == MessageBoxResult.Cancel) return false;
        if (res == MessageBoxResult.Yes) return SaveDocument(tab.Engine, tab, saveAs: false);
        return true;
    }

    private void SaveCurrentTabState()
    {
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count && PrimaryView.Engine == _tabs[_activeTabIndex].Engine)
        {
            PdfViewState captured = PrimaryView.CaptureState();
            if (_splitEnabled)
            {
                bool preservedSidebar = _tabs[_activeTabIndex].SavedState?.SidebarVisible ?? _sidebarBeforeSplit;
                captured = captured with { SidebarVisible = preservedSidebar };
            }
            _tabs[_activeTabIndex].SavedState = captured;
        }
    }

    private void ActivateTab(int index, bool forcePrimary = false)
    {
        DrainPendingViewEditsSynchronously(); // a change still on its way would be lost with the page
        if (index < 0 || index >= _tabs.Count)
        {
            SaveCurrentTabState();
            _activeTabIndex = -1;
            _splitTabIndex = -1;
            PrimaryView.LoadDocument(null);
            OrganizeGridView.LoadDocument(null);
            if (_splitEnabled) SetSplitEnabled(false);
            SplitView.LoadDocument(null);
            _showingHome = true;
            _showingOrganizeGrid = false;
            Title = "KoraKagaz";
            UpdateWorkspaceVisibility();
            RebuildTabStrip();
            SyncToolbar();
            return;
        }

        // Focus-aware Split View: if Right pane has focus, clicking a tab switches the Right pane!
        if (!forcePrimary && _splitEnabled && _activeView == SplitView && !_showingHome && !_showingOrganizeGrid)
        {
            OpenTabInSplitPane(index);
            return;
        }

        if (index == _activeTabIndex)
        {
            if (_showingHome || _showingOrganizeGrid)
            {
                _showingHome = false;
                _showingOrganizeGrid = false;
                UpdateWorkspaceVisibility();
                SyncToolbar();
            }
            SetActivePane(PrimaryView);
            return;
        }
        SaveCurrentTabState();

        _activeTabIndex = index;
        _showingHome = false;
        _showingOrganizeGrid = false;
        UpdateWorkspaceVisibility();
        PrimaryView.LoadDocument(_tabs[index].Engine, _tabs[index].SavedState);
        PrimaryTitleText.Text = $"Left: {_tabs[index].Engine.FileName}";
        Title = $"{_tabs[index].Engine.FileName} — KoraKagaz";
        SetActivePane(PrimaryView);
        RebuildTabStrip();
        BringActiveTabIntoView();
        CheckTabForExternalDiskChange(_tabs[index], PrimaryView);
        SyncToolbar();
    }

    internal void OpenTabInSplitPane(int index)
    {
        DrainPendingViewEditsSynchronously();
        if (index < 0 || index >= _tabs.Count) return;
        _showingHome = false;
        _showingOrganizeGrid = false;
        UpdateWorkspaceVisibility();

        // Already showing this exact tab in the Right pane -> just focus Right without resetting scroll/zoom
        if (_splitEnabled && _splitTabIndex == index && ReferenceEquals(SplitView.Engine, _tabs[index].Engine))
        {
            SetActivePane(SplitView);
            return;
        }

        // Preserve outgoing Right-pane scroll/page state before loading a different tab into SplitView
        if (_splitEnabled && _splitTabIndex >= 0 && _splitTabIndex < _tabs.Count &&
            ReferenceEquals(SplitView.Engine, _tabs[_splitTabIndex].Engine) &&
            _splitTabIndex != _activeTabIndex)
        {
            bool rightPrevSidebar = _tabs[_splitTabIndex].SavedState?.SidebarVisible ?? PdfViewControl.ShowSidebarByDefault;
            _tabs[_splitTabIndex].SavedState = SplitView.CaptureState() with { SidebarVisible = rightPrevSidebar };
        }

        _splitTabIndex = index;
        PdfEngine target = _tabs[index].Engine;
        if (!_splitEnabled)
            SetSplitEnabled(true, autoLoadRight: false);

        SplitView.LoadDocument(target, _tabs[index].SavedState);
        SplitTitleText.Text = $"Right: {target.FileName}";
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            PrimaryTitleText.Text = $"Left: {_tabs[_activeTabIndex].Engine.FileName}";
        SetActivePane(SplitView);
        RebuildTabStrip();
        SyncToolbar();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            WorkspaceGrid.UpdateLayout();
            SplitView.RefitToCurrentLayout(forceFitWidth: true);
            SyncToolbar();
        });
    }

    private void SwapSplitPanes_Click(object sender, RoutedEventArgs e)
    {
        if (!_splitEnabled || PrimaryView.Engine is null || SplitView.Engine is null) return;


        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count || _splitTabIndex < 0 || _splitTabIndex >= _tabs.Count)
            return;

        SaveCurrentTabState();
        bool rightPrevSidebar = _tabs[_splitTabIndex].SavedState?.SidebarVisible ?? PdfViewControl.ShowSidebarByDefault;
        _tabs[_splitTabIndex].SavedState = SplitView.CaptureState() with { SidebarVisible = rightPrevSidebar };
        (_activeTabIndex, _splitTabIndex) = (_splitTabIndex, _activeTabIndex);

        PrimaryView.LoadDocument(_tabs[_activeTabIndex].Engine, _tabs[_activeTabIndex].SavedState);
        SplitView.LoadDocument(_tabs[_splitTabIndex].Engine, _tabs[_splitTabIndex].SavedState);
        PrimaryTitleText.Text = $"Left: {_tabs[_activeTabIndex].Engine.FileName}";
        SplitTitleText.Text = $"Right: {_tabs[_splitTabIndex].Engine.FileName}";
        Title = $"{_tabs[_activeTabIndex].Engine.FileName} — KoraKagaz";
        UpdatePaneFocusIndicators();
        RebuildTabStrip();
        SyncToolbar();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            PrimaryView.RefitToCurrentLayout(forceFitWidth: true);
            SplitView.RefitToCurrentLayout(forceFitWidth: true);
        });
    }

    internal void SetHomeVisible(bool showHome)
    {
        if (!showHome && _tabs.Count == 0) showHome = true;
        _showingHome = showHome;
        if (showHome)
        {
            _showingOrganizeGrid = false;
            UpdateHomeGreeting();
            RebuildRecentList();
            HomeRecentScroller.ScrollToTop();
        }
        UpdateWorkspaceVisibility();
        SyncToolbar();
    }

    /// <summary>Brings the pages to the front, from the home screen and from organizing pages. A tool that works on the page would otherwise do so unseen.</summary>
    private void ShowPages()
    {
        if (!_showingHome && !_showingOrganizeGrid) return;
        _showingOrganizeGrid = false;
        SetHomeVisible(false);
    }

    internal void SetOrganizeGridVisible(bool showGrid)
    {
        if (showGrid && PrimaryView.Engine is null) { SyncToolbar(); return; }
        _showingOrganizeGrid = showGrid;
        if (showGrid) _showingHome = false;
        UpdateWorkspaceVisibility();
        if (showGrid)
            OrganizeGridView.LoadDocument(PrimaryView.Engine);
        SyncToolbar();
    }

    private void UpdateWorkspaceVisibility()
    {
        HomePanel.Visibility = _showingHome ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceShell.Visibility = _showingHome ? Visibility.Collapsed : Visibility.Visible;
        SyncJobsBar();
        OrganizeGridView.Visibility = (!_showingHome && _showingOrganizeGrid) ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceGrid.Visibility = (!_showingHome && !_showingOrganizeGrid && _tabs.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CloseTab(int index)
    {
        if (index >= 0 && index < _tabs.Count && _backgroundJobs.Any(j => j.Running && ReferenceEquals(j.Engine, _tabs[index].Engine)))
        {
            _activeView.ShowToast("A tool still works on this file. Wait for it or stop it in the bar below");
            return;
        }
        if (_activeTaskCount > _backgroundJobs.Count(j => j.Running) && !MotionEffects.SuppressForAudit)
        {
            MessageBox.Show(
                this,
                $"Cannot close tab while a task is running:\n\"{_activeTaskLabel}\"\n\nWait for it to finish or click Cancel first.",
                "Task In Progress",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }
        DrainPendingViewEditsSynchronously();
        if (index < 0 || index >= _tabs.Count) return;
        if (!ConfirmCloseDirtyTab(_tabs[index])) return;

        if (index == _activeTabIndex)
            SaveCurrentTabState();
        PersistTabReadingPosition(_tabs[index]);

        PdfEngine closing = _tabs[index].Engine;
        bool closedWasSplit = _splitTabIndex == index || ReferenceEquals(SplitView.Engine, closing);
        if (closedWasSplit)
        {
            SplitView.LoadDocument(null);
            SplitTitleText.Text = "Right: (empty)";
            _splitTabIndex = -1;
            if (_activeView == SplitView) SetActivePane(PrimaryView);
        }
        else if (_splitTabIndex > index)
        {
            _splitTabIndex--;
        }

        string closedPath = closing.FilePath;
        if (!string.IsNullOrWhiteSpace(closedPath) && File.Exists(closedPath) &&
            !closedPath.Contains("KoraKagaz_Revisions", StringComparison.OrdinalIgnoreCase) &&
            !closedPath.Contains("\\recovery\\", StringComparison.OrdinalIgnoreCase))
        {
            _closedTabPaths.Push(closedPath);
        }
        if (_persistWindowState) SessionRecoveryStore.RemoveSnapshot(_tabs[index].RecoveryId);
        ClearUndoStack(_tabs[index].UndoStack);
        ClearUndoStack(_tabs[index].RedoStack);
        _tabs.RemoveAt(index);

        int nextIdx;
        if (_tabs.Count == 0) nextIdx = -1;
        else if (index == _activeTabIndex) nextIdx = Math.Min(index, _tabs.Count - 1);
        else if (index < _activeTabIndex) nextIdx = _activeTabIndex - 1;
        else nextIdx = _activeTabIndex;

        if (index == _activeTabIndex || _tabs.Count == 0)
        {
            _activeTabIndex = -1;
            ActivateTab(nextIdx, forcePrimary: true);
        }
        else
        {
            _activeTabIndex = nextIdx;
            RebuildTabStrip();
        }

        if (closedWasSplit && _splitEnabled && _tabs.Count > 0)
        {
            int fallbackRight = _tabs.Count > 1 ? (_activeTabIndex + 1) % _tabs.Count : _activeTabIndex;
            _splitTabIndex = fallbackRight;
            SplitView.LoadDocument(_tabs[fallbackRight].Engine);
            SplitTitleText.Text = $"Right: {_tabs[fallbackRight].Engine.FileName}";
            RebuildTabStrip();
        }

        ForgetReadText(closing);
        closing.Dispose();
    }

    private void SetActivePane(PdfViewControl pane)
    {
        _activeView = pane;
        UpdatePaneFocusIndicators();
        SyncToolbar();
    }

    private void PrimaryPaneHost_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_activeView != PrimaryView) SetActivePane(PrimaryView);
    }

    private void SplitPaneHost_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_splitEnabled && _activeView != SplitView) SetActivePane(SplitView);
    }

    private void SyncTabReadingProgress()
    {
        bool sameTabInBothPanes = _splitEnabled && _primaryTabProgressFill is not null && ReferenceEquals(_primaryTabProgressFill, _splitTabProgressFill);

        static void UpdateBar(Border? fill, ScaleTransform? scale, PdfViewControl pane, bool isFocused, ref double lastFrac)
        {
            if (fill is null || scale is null || pane.Engine is null || pane.PageCount <= 0) return;
            fill.Opacity = isFocused ? 1.0 : 0.45;
            double frac = Math.Clamp((double)Math.Max(1, pane.CurrentPage) / pane.PageCount, 0.10, 1.0);
            if (Math.Abs(frac - lastFrac) > 0.004)
            {
                lastFrac = frac;
                MotionEffects.AnimateScaleX(scale, frac, durationMs: 140);
            }
        }

        if (sameTabInBothPanes)
        {
            UpdateBar(_primaryTabProgressFill, _primaryTabProgressScale, _activeView, isFocused: true, ref _lastPrimaryTabProgressFrac);
            _lastSplitTabProgressFrac = _lastPrimaryTabProgressFrac;
            return;
        }

        bool primaryFocused = !_splitEnabled || _activeView == PrimaryView;
        bool splitFocused = _splitEnabled && _activeView == SplitView;
        UpdateBar(_primaryTabProgressFill, _primaryTabProgressScale, PrimaryView, primaryFocused, ref _lastPrimaryTabProgressFrac);
        if (_splitEnabled)
            UpdateBar(_splitTabProgressFill, _splitTabProgressScale, SplitView, splitFocused, ref _lastSplitTabProgressFrac);
    }

    private void UpdatePaneFocusIndicators()
    {
        Brush accent = TryFindResource("AccentFillColorDefaultBrush") as Brush
            ?? TryFindResource("SystemAccentColorPrimaryBrush") as Brush
            ?? Brushes.DodgerBlue;

        bool leftActive = _splitEnabled && _activeView == PrimaryView;
        bool rightActive = _splitEnabled && _activeView == SplitView;
        PrimaryFocusBar.Background = leftActive ? accent : Brushes.Transparent;
        SplitFocusBar.Background = rightActive ? accent : Brushes.Transparent;
        PrimaryPaneHeader.Visibility = _splitEnabled ? Visibility.Visible : Visibility.Collapsed;
        PrimaryPaneStatusBadge.Visibility = leftActive ? Visibility.Visible : Visibility.Collapsed;
        SplitPaneStatusBadge.Visibility = rightActive ? Visibility.Visible : Visibility.Collapsed;
        SyncTabReadingProgress();
    }

    internal void SetSplitEnabled(bool enabled, bool autoLoadRight = true)
    {
        bool wasEnabled = _splitEnabled;
        _splitEnabled = enabled;

        if (enabled && !wasEnabled)
        {
            _sidebarBeforeSplit = PrimaryView.SidebarVisible;
            _toolsBeforeSplit = _toolsSidebarVisible;
            PrimaryView.PreserveSidebarOnLoad = true;
            SplitView.PreserveSidebarOnLoad = true;
            if (PrimaryView.SidebarVisible)
                PrimaryView.SetSidebarVisible(false, refitAfter: false);
            if (SplitView.SidebarVisible)
                SplitView.SetSidebarVisible(false, refitAfter: false);
            if (_toolsSidebarVisible)
                SetToolsSidebarVisible(false, refitAfter: false);
        }
        else if (!enabled && wasEnabled)
        {
            PrimaryView.PreserveSidebarOnLoad = false;
            SplitView.PreserveSidebarOnLoad = true;
            if (SplitView.SidebarVisible)
                SplitView.SetSidebarVisible(false, refitAfter: false);
            PrimaryView.SetSidebarVisible(_sidebarBeforeSplit, refitAfter: false);
            if (_toolsBeforeSplit)
                SetToolsSidebarVisible(true, refitAfter: false);
        }

        SplitSplitter.Visibility = _splitEnabled ? Visibility.Visible : Visibility.Collapsed;
        SplitPaneHost.Visibility = _splitEnabled ? Visibility.Visible : Visibility.Collapsed;

        PrimaryCol.Width = new GridLength(1, GridUnitType.Star);
        SplitCol.Width = _splitEnabled ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            PrimaryTitleText.Text = $"Left: {_tabs[_activeTabIndex].Engine.FileName}";

        if (_splitEnabled && autoLoadRight && SplitView.Engine is null && _tabs.Count > 0)
        {
            int rightIdx = _tabs.Count > 1 ? (_activeTabIndex + 1) % _tabs.Count : _activeTabIndex;
            _splitTabIndex = rightIdx;
            PdfEngine target = _tabs[rightIdx].Engine;
            SplitView.LoadDocument(target);
            SplitTitleText.Text = $"Right: {target.FileName}";
        }

        if (!_splitEnabled && _activeView == SplitView)
            _activeView = PrimaryView;

        UpdatePaneFocusIndicators();
        RebuildTabStrip();
        SyncToolbar();

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            WorkspaceGrid.UpdateLayout();
            PrimaryView.RefitToCurrentLayout(forceFitWidth: true);
            if (_splitEnabled)
                SplitView.RefitToCurrentLayout(forceFitWidth: true);
            SyncToolbar();
        });
    }

    private double ComputeAdaptiveTabWidth()
    {
        if (_tabs.Count <= 0) return 180.0;
        double avail = TabsScroller is not null && TabsScroller.ActualWidth > 120
            ? TabsScroller.ActualWidth - 8.0
            : Math.Max(600.0, ActualWidth - 200.0);
        double ideal = (avail / _tabs.Count) - 3.0;
        return Math.Clamp(ideal, 72.0, 224.0);
    }

    private void UpdateTabOverflowControls()
    {
        if (TabsScroller is null || TabsScrollLeftBtn is null || TabsScrollRightBtn is null || AllTabsMenuBtn is null) return;
        bool hasAnyTab = _tabs.Count > 0;
        bool hasOverflow = TabsScroller.ScrollableWidth > 2.0;

        TabsScrollLeftBtn.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        TabsScrollRightBtn.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        TabsScrollLeftBtn.IsEnabled = TabsScroller.HorizontalOffset > 1.0;
        TabsScrollRightBtn.IsEnabled = TabsScroller.HorizontalOffset < TabsScroller.ScrollableWidth - 1.0;

        // Always show the tabs & close menu whenever at least 1 tab is open so Close Current / Close All are 1 click away
        AllTabsMenuBtn.Visibility = hasAnyTab ? Visibility.Visible : Visibility.Collapsed;
        AllTabsMenuBtn.Content = $"▾ {_tabs.Count}";
    }

    internal void BringActiveTabIntoView()
    {
        if (_activeTabIndex < 0 || _activeTabIndex >= TabsStrip.Children.Count) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_activeTabIndex < 0 || _activeTabIndex >= TabsStrip.Children.Count) return;
            if (TabsStrip.Children[_activeTabIndex] is FrameworkElement fe)
            {
                try
                {
                    Point pos = fe.TranslatePoint(new Point(0, 0), TabsStrip);
                    double left = pos.X;
                    double right = left + fe.ActualWidth + 6.0;
                    double vpLeft = TabsScroller.HorizontalOffset;
                    double vpRight = vpLeft + TabsScroller.ViewportWidth;
                    if (TabsScroller.ViewportWidth > 20)
                    {
                        if (left < vpLeft)
                            TabsScroller.ScrollToHorizontalOffset(Math.Max(0, left - 12.0));
                        else if (right > vpRight)
                            TabsScroller.ScrollToHorizontalOffset(Math.Min(TabsScroller.ScrollableWidth, right - TabsScroller.ViewportWidth + 12.0));
                    }
                }
                catch (InvalidOperationException) { /* Visual not yet connected to PresentationSource */ }
            }
            UpdateTabOverflowControls();
        });
    }

    internal bool MoveTabOrder(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= _tabs.Count || toIndex < 0 || toIndex >= _tabs.Count || fromIndex == toIndex)
            return false;

        TabDoc moved = _tabs[fromIndex];
        _tabs.RemoveAt(fromIndex);
        _tabs.Insert(toIndex, moved);

        static int RemapIndex(int cur, int from, int to)
        {
            if (cur == from) return to;
            if (cur > from && cur <= to) return cur - 1;
            if (cur < from && cur >= to) return cur + 1;
            return cur;
        }

        if (_activeTabIndex >= 0) _activeTabIndex = RemapIndex(_activeTabIndex, fromIndex, toIndex);
        if (_splitTabIndex >= 0) _splitTabIndex = RemapIndex(_splitTabIndex, fromIndex, toIndex);
        if (_draggingTabIndex == fromIndex) _draggingTabIndex = toIndex;

        RebuildTabStrip();
        BringActiveTabIntoView();
        return true;
    }

    internal void SwitchTabByDelta(int delta)
    {
        if (_tabs.Count <= 1) return;
        int baseIdx = _activeTabIndex >= 0 ? _activeTabIndex : 0;
        int next = (baseIdx + delta % _tabs.Count + _tabs.Count) % _tabs.Count;
        ActivateTab(next, forcePrimary: true);
    }

    internal bool ReopenLastClosedTab()
    {
        while (_closedTabPaths.Count > 0)
        {
            string path = _closedTabPaths.Pop();
            if (File.Exists(path))
            {
                OpenPdfFile(path);
                return true;
            }
        }
        return false;
    }

    private void TabsScrollLeft_Click(object sender, RoutedEventArgs e)
    {
        double step = Math.Max(180.0, TabsScroller.ViewportWidth * 0.55);
        TabsScroller.ScrollToHorizontalOffset(Math.Max(0.0, TabsScroller.HorizontalOffset - step));
        UpdateTabOverflowControls();
    }

    private void TabsScrollRight_Click(object sender, RoutedEventArgs e)
    {
        double step = Math.Max(180.0, TabsScroller.ViewportWidth * 0.55);
        TabsScroller.ScrollToHorizontalOffset(Math.Min(TabsScroller.ScrollableWidth, TabsScroller.HorizontalOffset + step));
        UpdateTabOverflowControls();
    }

    private void TabsScroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateTabOverflowControls();

    private void TabsScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_draggingTabIndex < 0 && _tabs.Count > 0 && Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 8.0)
            RebuildTabStrip();
        else
            UpdateTabOverflowControls();
    }

    private void TabsScroller_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_draggingTabIndex < 0) return;
        _draggingTabIndex = -1;
        _tabDragStarted = false;
        _splitDropTargetSide = 0;
        SplitDropOverlay.Visibility = Visibility.Collapsed;
        RebuildTabStrip();
    }

    private void ShowSplitDropZone(int side, string title, string subtitle = "")
    {
        _splitDropTargetSide = side;
        if (side == 0 || WorkspaceGrid.ActualWidth < 200 || WorkspaceGrid.Visibility != Visibility.Visible)
        {
            SplitDropOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        SplitDropOverlay.Width = Math.Max(220.0, WorkspaceGrid.ActualWidth * 0.5 - 24.0);
        SplitDropOverlay.HorizontalAlignment = side == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        SplitDropTitleText.Text = title;
        SplitDropSubText.Text = string.IsNullOrWhiteSpace(subtitle)
            ? "Release to compare side-by-side  •  Drag outside window to open in a new window"
            : subtitle;
        SplitDropOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Guarantees Drag-to-Split ALWAYS pairs two different PDFs side-by-side (never duplicating the same tab on Left and Right).
    /// When only 1 PDF is open, prompts the user to pick a 2nd PDF for comparison.
    /// </summary>
    internal void ApplyTabSplitDrop(int draggedIndex, int targetSide, bool allowFilePickerWhenSingle = true)
    {
        if (draggedIndex < 0 || draggedIndex >= _tabs.Count || targetSide is not (1 or 2)) return;

        // Only 1 PDF open -> prompt to pick a 2nd PDF rather than duplicating the same file!
        if (_tabs.Count == 1)
        {
            if (allowFilePickerWhenSingle)
            {
                string? secondPdf = PickPdfFile();
                if (!string.IsNullOrWhiteSpace(secondPdf))
                {
                    OpenPdfFile(secondPdf, intoSplit: true);
                    if (targetSide == 2 && _splitEnabled)
                        SwapSplitPanes_Click(this, new RoutedEventArgs());
                }
            }
            return;
        }

        int FindOtherTab(int exclude)
        {
            if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count && _activeTabIndex != exclude)
                return _activeTabIndex;
            if (_splitTabIndex >= 0 && _splitTabIndex < _tabs.Count && _splitTabIndex != exclude)
                return _splitTabIndex;
            return exclude > 0 ? exclude - 1 : 1;
        }

        if (targetSide == 2)
        {
            // Dropping onto RIGHT pane: ensure Left pane shows a DIFFERENT PDF
            if (_activeTabIndex == draggedIndex || _activeTabIndex < 0)
            {
                int leftIdx = FindOtherTab(draggedIndex);
                ActivateTab(leftIdx, forcePrimary: true);
            }
            OpenTabInSplitPane(draggedIndex);
        }
        else
        {
            // Dropping onto LEFT pane: ensure Right pane shows a DIFFERENT PDF
            if (_splitEnabled && _splitTabIndex == draggedIndex)
            {
                // Dragged the Right tab onto Left -> cleanly swap Left & Right!
                SwapSplitPanes_Click(this, new RoutedEventArgs());
                SetActivePane(PrimaryView);
            }
            else if (!_splitEnabled)
            {
                int rightIdx = FindOtherTab(draggedIndex);
                ActivateTab(draggedIndex, forcePrimary: true);
                OpenTabInSplitPane(rightIdx);
                SetActivePane(PrimaryView);
            }
            else
            {
                ActivateTab(draggedIndex, forcePrimary: true);
            }
        }
    }

    private void AllTabsMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs.Count == 0) return;
        var menu = new ContextMenu();
        for (int i = 0; i < _tabs.Count; i++)
        {
            int idx = i;
            bool isAct = i == _activeTabIndex;
            string mark = isAct ? "● " : "   ";
            string mod = _tabs[i].IsModified ? " •" : "";
            var mi = new System.Windows.Controls.MenuItem
            {
                Header = $"{mark}{i + 1}. {_tabs[i].Engine.FileName}{mod}",
                FontWeight = isAct ? FontWeights.Bold : FontWeights.Normal,
                ToolTip = _tabs[i].Engine.FilePath
            };
            mi.Click += (_, _) => ActivateTab(idx, forcePrimary: true);
            menu.Items.Add(mi);
        }
        if (_tabs.Count > 0)
        {
            menu.Items.Add(new Separator());
            if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            {
                var closeCur = new System.Windows.Controls.MenuItem { Header = "Close Current Tab (Ctrl+W)" };
                closeCur.Click += (_, _) => CloseTab(_activeTabIndex);
                menu.Items.Add(closeCur);
                if (_tabs.Count > 1)
                {
                    var closeOthers = new System.Windows.Controls.MenuItem { Header = "Close Other Tabs" };
                    closeOthers.Click += (_, _) => CloseOtherTabs(_activeTabIndex);
                    menu.Items.Add(closeOthers);
                }
            }
            var closeAll = new System.Windows.Controls.MenuItem { Header = "Close All Tabs (Ctrl+Shift+W)" };
            closeAll.Click += (_, _) => CloseAllTabs();
            menu.Items.Add(closeAll);
        }
        if (_closedTabPaths.Count > 0)
        {
            menu.Items.Add(new Separator());
            var reopen = new System.Windows.Controls.MenuItem { Header = "Reopen Last Closed Tab (Ctrl+Shift+T)" };
            reopen.Click += (_, _) => ReopenLastClosedTab();
            menu.Items.Add(reopen);
        }
        menu.PlacementTarget = AllTabsMenuBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static readonly Geometry TabDocIconGeo = CreateFrozenTabDocGeo();
    private static Geometry CreateFrozenTabDocGeo()
    {
        Geometry g = Geometry.Parse("M6,3 H14.5 L19,7.5 V19.5 A1.5,1.5 0 0 1 17.5,21 H6.5 A1.5,1.5 0 0 1 5,19.5 V4.5 A1.5,1.5 0 0 1 6.5,3 Z M14,3 V8 H19");
        if (g.CanFreeze) g.Freeze();
        return g;
    }

    private void PopulateTabContextMenu(ContextMenu ctx, int idx)
    {
        ctx.Items.Clear();
        if (idx < 0 || idx >= _tabs.Count) return;

        var splitItem = new System.Windows.Controls.MenuItem { Header = "Open in Side-by-Side Split View" };
        splitItem.Click += (_, _) => OpenTabInSplitPane(idx);
        ctx.Items.Add(splitItem);
        var detachItem = new System.Windows.Controls.MenuItem { Header = "Detach Tab to New Window" };
        detachItem.Click += (_, _) => DetachTabToNewWindow(idx);
        ctx.Items.Add(detachItem);

        if (_tabs.Count > 1)
        {
            if (idx > 0)
            {
                var moveLeft = new System.Windows.Controls.MenuItem { Header = "Move Tab Left (Ctrl+Shift+PgUp)" };
                moveLeft.Click += (_, _) => MoveTabOrder(idx, idx - 1);
                ctx.Items.Add(moveLeft);
            }
            if (idx < _tabs.Count - 1)
            {
                var moveRight = new System.Windows.Controls.MenuItem { Header = "Move Tab Right (Ctrl+Shift+PgDn)" };
                moveRight.Click += (_, _) => MoveTabOrder(idx, idx + 1);
                ctx.Items.Add(moveRight);
            }
        }

        var otherWin = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault(w => !ReferenceEquals(w, this) && w.IsLoaded);
        if (otherWin is not null)
        {
            var moveItem = new System.Windows.Controls.MenuItem { Header = "Move Tab to Other KoraKagaz Window" };
            moveItem.Click += (_, _) => TransferTabToWindow(idx, otherWin);
            ctx.Items.Add(moveItem);
        }

        if (_tabs.Count > 1)
        {
            foreach (var (header, run) in new (string, RoutedEventHandler)[]
                     { ("Compare Open PDFs...", ComparePdfs_Click), ("Reconcile Open PDFs...", ReconcileDocuments_Click) })
            {
                var item = new System.Windows.Controls.MenuItem { Header = header };
                item.Click += (_, e) => run(this, e);
                ctx.Items.Add(item);
            }
            ctx.Items.Add(new Separator());
        }

        var folderItem = new System.Windows.Controls.MenuItem { Header = "Open Containing Folder", IsEnabled = idx >= 0 && idx < _tabs.Count && File.Exists(_tabs[idx].Engine.FilePath) };
        folderItem.Click += (_, _) =>
        {
            if (idx >= 0 && idx < _tabs.Count && File.Exists(_tabs[idx].Engine.FilePath))
                try { var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false }; psi.ArgumentList.Add("/select," + _tabs[idx].Engine.FilePath); Outside.Start(psi); } catch (Exception ex) { AppLogger.Warn("Shell", "Reveal in Explorer failed", ex.Message); }
        };
        ctx.Items.Add(folderItem);
        ctx.Items.Add(new Separator());

        var closeThis = new System.Windows.Controls.MenuItem { Header = "Close Tab (Ctrl+W)" };
        closeThis.Click += (_, _) => CloseTab(idx);
        ctx.Items.Add(closeThis);

        if (_tabs.Count > 1)
        {
            var closeOthers = new System.Windows.Controls.MenuItem { Header = "Close Other Tabs" };
            closeOthers.Click += (_, _) => CloseOtherTabs(idx);
            ctx.Items.Add(closeOthers);
        }
        if (idx < _tabs.Count - 1)
        {
            var closeRight = new System.Windows.Controls.MenuItem { Header = "Close Tabs to the Right" };
            closeRight.Click += (_, _) => CloseTabsToRight(idx);
            ctx.Items.Add(closeRight);
        }
        var closeAllCtx = new System.Windows.Controls.MenuItem { Header = "Close All Tabs (Ctrl+Shift+W)" };
        closeAllCtx.Click += (_, _) => CloseAllTabs();
        ctx.Items.Add(closeAllCtx);

        if (_closedTabPaths.Count > 0)
        {
            ctx.Items.Add(new Separator());
            var reopen = new System.Windows.Controls.MenuItem { Header = "Reopen Last Closed Tab (Ctrl+Shift+T)" };
            reopen.Click += (_, _) => ReopenLastClosedTab();
            ctx.Items.Add(reopen);
        }
    }

    private void RebuildTabStrip()
    {
        TabsStrip.Children.Clear();
        _primaryTabProgressFill = null;
        _primaryTabProgressScale = null;
        _splitTabProgressFill = null;
        _splitTabProgressScale = null;
        _lastPrimaryTabProgressFrac = -1;
        _lastSplitTabProgressFrac = -1;

        double tabWidth = ComputeAdaptiveTabWidth();

        for (int i = 0; i < _tabs.Count; i++)
        {
            int idx = i;
            bool isPrimary = i == _activeTabIndex;
            bool isSplitTab = _splitEnabled && i == _splitTabIndex;
            bool isActive = isPrimary || isSplitTab;
            bool isDragging = _tabDragStarted && i == _draggingTabIndex;
            string paneTag = _splitEnabled ? (isPrimary && isSplitTab ? "[L+R] " : isPrimary ? "[L] " : isSplitTab ? "[R] " : "") : "";
            bool isDirty = _tabs[i].IsModified;
            bool isSigned = _tabs[i].Engine.SignatureCount > 0;

            var title = new TextBlock
            {
                Text = paneTag + _tabs[i].Engine.FileName,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "KoraKagazInkBrush" : "KoraKagazInk2Brush");

            var closeBtn = new Button
            {
                Content = "×",
                Focusable = false,
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = isActive ? 0.85 : 0.62,
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 13,
                ToolTip = "Close tab (Ctrl+W or Middle-click)"
            };
            if (TryFindResource("AtelierIconBtn") is Style tabCloseIconStyle)
                closeBtn.Style = tabCloseIconStyle;
            closeBtn.SetResourceReference(Control.ForegroundProperty, "KoraKagazInkBrush");
            closeBtn.Click += (_, e) => { e.Handled = true; CloseTab(idx); };

            bool compactTab = tabWidth < 110.0;
            bool hideInactiveClose = tabWidth < 92.0 && !isActive;
            if (hideInactiveClose) closeBtn.Visibility = Visibility.Collapsed;

            var leftCluster = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, compactTab ? 4 : 6, 0) };
            var docIconCanv = new Canvas { Width = 24, Height = 24 };
            var docPath = new System.Windows.Shapes.Path
            {
                Data = TabDocIconGeo,
                Opacity = isActive ? 1.0 : 0.58,
                StrokeThickness = 1.85,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = Brushes.Transparent
            };
            docPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, isActive ? "KoraKagazAccentBrush" : "KoraKagazInk2Brush");
            if (isActive) docPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "KoraKagazIconDuotoneFillBrush");
            docIconCanv.Children.Add(docPath);
            leftCluster.Children.Add(new Viewbox { Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center, Child = docIconCanv });
            if (isDirty || isSigned)
            {
                var statusDot = new System.Windows.Shapes.Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = isDirty ? "Unsaved edits" : "Digitally signed"
                };
                statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, isDirty ? "KoraKagazAccentBrush" : "KoraKagazSuccessBrush");
                leftCluster.Children.Add(statusDot);
            }

            var content = new DockPanel { LastChildFill = true, Margin = compactTab ? new Thickness(6, 3, 4, 3) : new Thickness(10, 3, 5, 3) };
            DockPanel.SetDock(leftCluster, Dock.Left);
            DockPanel.SetDock(closeBtn, Dock.Right);
            content.Children.Add(leftCluster);
            content.Children.Add(closeBtn);
            content.Children.Add(title);

            var tabShell = new Grid();
            tabShell.Children.Add(content);

            // Top-Edge 2.5px Rich Crimson Reading Progress Bar + Full-Width Subtle Track on Active Tab(s)
            if (isActive)
            {
                int totalPg = Math.Max(1, _tabs[i].Engine.PageCount);
                bool showFromSplit = isSplitTab && (!isPrimary || _activeView == SplitView);
                int rawPg = showFromSplit && ReferenceEquals(SplitView.Engine, _tabs[i].Engine)
                    ? SplitView.CurrentPage
                    : isPrimary && ReferenceEquals(PrimaryView.Engine, _tabs[i].Engine)
                        ? PrimaryView.CurrentPage
                        : (_tabs[i].SavedState?.CurrentPage ?? 1);
                int curPg = Math.Clamp(rawPg, 1, totalPg);
                double frac = Math.Clamp((double)curPg / totalPg, 0.10, 1.0);
                bool isFocusedTab = !_splitEnabled
                    || (isPrimary && _activeView == PrimaryView)
                    || (isSplitTab && _activeView == SplitView);

                var progressScale = new ScaleTransform(frac, 1.0);
                var progressFill = new Border
                {
                    Height = 2.5,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Top,
                    Opacity = isFocusedTab ? 1.0 : 0.45,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new Point(0, 0.5),
                    RenderTransform = progressScale
                };
                progressFill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentBrush");
                var progressTrack = new Border
                {
                    Height = 2.5,
                    Margin = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Top,
                    ClipToBounds = true,
                    IsHitTestVisible = false,
                    Child = progressFill
                };
                progressTrack.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
                tabShell.Children.Add(progressTrack);
                if (isPrimary)
                {
                    _primaryTabProgressFill = progressFill;
                    _primaryTabProgressScale = progressScale;
                    _lastPrimaryTabProgressFrac = frac;
                }
                if (isSplitTab)
                {
                    _splitTabProgressFill = progressFill;
                    _splitTabProgressScale = progressScale;
                    _lastSplitTabProgressFrac = frac;
                }
            }

            var pill = new Border
            {
                Tag = "tab_pill",
                Width = tabWidth,
                Height = isActive ? 30 : 29,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = isActive ? new Thickness(0, 0, 2, -1) : new Thickness(0, 0, 2, 0),
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                ClipToBounds = true,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = isDragging ? new Thickness(1.2, 1.2, 1.2, 0) : new Thickness(1, 1, 1, 0),
                Opacity = isDragging ? 0.92 : 1.0,
                Cursor = Cursors.Hand,
                Child = tabShell,
                ToolTip = $"{_tabs[i].Engine.FilePath}\nDrag left/right to reorder  •  Drag into workspace to split  •  Drag outside to detach  •  Middle-click to close"
            };
            if (isDragging || isActive)
                pill.SetResourceReference(Border.BackgroundProperty, "KoraKagazActiveTabBrush");
            if (isDragging)
                pill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");
            else if (isActive)
                pill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

            if (!isActive && !isDragging)
            {
                pill.MouseEnter += (_, _) => { pill.SetResourceReference(Border.BackgroundProperty, "KoraKagazHoverBrush"); if (hideInactiveClose) closeBtn.Visibility = Visibility.Visible; };
                pill.MouseLeave += (_, _) => { pill.Background = Brushes.Transparent; if (hideInactiveClose) closeBtn.Visibility = Visibility.Collapsed; };
            }

            // Populate the existing ContextMenu in-place on ContextMenuOpening so first right-click always works!
            var tabCtx = new ContextMenu();
            pill.ContextMenu = tabCtx;
            pill.ContextMenuOpening += (_, _) => PopulateTabContextMenu(tabCtx, idx);

            // Defer mouse capture until the 7px drag threshold is crossed so normal tab clicks NEVER drop on focus/LostMouseCapture!
            pill.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject dep && FindVisualAncestor<Button>(dep) == closeBtn)
                    return;
                e.Handled = true;
                _draggingTabIndex = idx;
                _tabDragStarted = false;
                _tabDragStartScreen = pill.PointToScreen(e.At(pill));
            };

            pill.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; CloseTab(idx); } };
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(pill, true);
            TabsStrip.Children.Add(pill);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateTabOverflowControls);
    }

    private void TabsScroller_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingTabIndex < 0 || _draggingTabIndex >= _tabs.Count || !e.LeftDown())
            return;

        Point curScreen = TabsScroller.PointToScreen(e.At(TabsScroller));
        Point startWin = PointFromScreen(_tabDragStartScreen);
        Point winPt = PointFromScreen(curScreen);
        double dx = winPt.X - startWin.X;
        double dy = winPt.Y - startWin.Y;
        if (!_tabDragStarted && Math.Sqrt(dx * dx + dy * dy) < 7.0) return;
        if (!_tabDragStarted)
        {
            _tabDragStarted = true;
            TabsScroller.CaptureMouse();
            RebuildTabStrip();
            if (_draggingTabIndex < 0) return; // the mouse was taken away again at once: the drag is over
        }

        int idx = _draggingTabIndex;
        string draggedName = _tabs[idx].Engine.FileName;

        // 1. Detach / cross-window transfer ONLY when cursor actually exits this window
        bool outsideSelfWindow = winPt.X < -18 || winPt.X > ActualWidth + 18 || winPt.Y < -18 || winPt.Y > ActualHeight + 18;
        if (outsideSelfWindow)
        {
            ShowSplitDropZone(0, "");
            _draggingTabIndex = -1;
            _tabDragStarted = false;
            if (TabsScroller.IsMouseCaptured) TabsScroller.ReleaseMouseCapture();

            MainWindow? dropTarget = FindWindowTabStripAtScreenPoint(curScreen, excludeSelf: true);
            if (dropTarget is not null)
                TransferTabToWindow(idx, dropTarget, curScreen);
            else if (_tabs.Count > 1)
                DetachTabToNewWindow(idx, curScreen);
            else
                RebuildTabStrip();
            return;
        }

        // 2. Side-by-Side Split View drop zone inside document workspace (always compares 2 different PDFs!)
        if (dy > 26.0 && WorkspaceGrid.ActualWidth > 200 && WorkspaceGrid.Visibility == Visibility.Visible)
        {
            Point wsPt = WorkspaceGrid.PointFromScreen(curScreen);
            if (wsPt.X >= 0 && wsPt.X <= WorkspaceGrid.ActualWidth && wsPt.Y >= 0 && wsPt.Y <= WorkspaceGrid.ActualHeight)
            {
                bool onRightHalf = wsPt.X >= WorkspaceGrid.ActualWidth * 0.5;
                if (_tabs.Count == 1)
                {
                    ShowSplitDropZone(onRightHalf ? 2 : 1,
                        onRightHalf ? "Drop for Right Pane (pick 2nd PDF)..." : "Drop for Left Pane (pick 2nd PDF)...",
                        $"Release to pick another PDF to compare side-by-side with '{draggedName}'");
                    return;
                }

                int otherIdx = (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count && _activeTabIndex != idx)
                    ? _activeTabIndex
                    : (_splitTabIndex >= 0 && _splitTabIndex < _tabs.Count && _splitTabIndex != idx)
                        ? _splitTabIndex
                        : (idx > 0 ? idx - 1 : 1);
                string otherName = _tabs[otherIdx].Engine.FileName;

                if (onRightHalf)
                {
                    ShowSplitDropZone(2,
                        $"Drop for Right Pane: {draggedName}",
                        $"Compares '{otherName}' (Left) vs '{draggedName}' (Right)");
                }
                else
                {
                    ShowSplitDropZone(1,
                        $"Drop for Left Pane: {draggedName}",
                        $"Compares '{draggedName}' (Left) vs '{otherName}' (Right)");
                }
                return;
            }
        }
        ShowSplitDropZone(0, "");

        // 3. Auto-scroll tab strip smoothly when dragging near left/right edge
        Point scrollerPt = TabsScroller.PointFromScreen(curScreen);
        if (TabsScroller.ScrollableWidth > 0)
        {
            if (scrollerPt.X < 28 && TabsScroller.HorizontalOffset > 0)
                TabsScroller.ScrollToHorizontalOffset(Math.Max(0, TabsScroller.HorizontalOffset - 18));
            else if (scrollerPt.X > TabsScroller.ViewportWidth - 28 && TabsScroller.HorizontalOffset < TabsScroller.ScrollableWidth)
                TabsScroller.ScrollToHorizontalOffset(Math.Min(TabsScroller.ScrollableWidth, TabsScroller.HorizontalOffset + 18));
        }

        // 4. Continuous horizontal tab reorder
        Point stripPt = TabsStrip.PointFromScreen(curScreen);
        for (int k = 0; k < TabsStrip.Children.Count; k++)
        {
            if (k == idx || TabsStrip.Children[k] is not FrameworkElement other) continue;
            Point otherPos = other.TranslatePoint(new Point(0, 0), TabsStrip);
            double midX = otherPos.X + other.ActualWidth * 0.5;
            bool crossed = k > idx ? stripPt.X > midX : stripPt.X < midX;
            if (crossed && stripPt.X >= otherPos.X - 6 && stripPt.X <= otherPos.X + other.ActualWidth + 6)
            {
                MoveTabOrder(idx, k);
                return;
            }
        }
    }

    private void TabsScroller_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingTabIndex < 0) return;
        int idx = _draggingTabIndex;
        int targetSide = _splitDropTargetSide;
        ShowSplitDropZone(0, "");
        bool wasDrag = _tabDragStarted;
        _draggingTabIndex = -1;
        _tabDragStarted = false;
        if (TabsScroller.IsMouseCaptured) TabsScroller.ReleaseMouseCapture();

        if (targetSide is 1 or 2)
            ApplyTabSplitDrop(idx, targetSide);
        else if (!wasDrag)
            ActivateTab(idx);
        else
            RebuildTabStrip();
    }

    private static T? FindVisualAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T match) return match;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private MainWindow? FindWindowTabStripAtScreenPoint(Point screenPx, bool excludeSelf)
    {
        foreach (MainWindow w in Application.Current.Windows.OfType<MainWindow>())
        {
            if (excludeSelf && ReferenceEquals(w, this)) continue;
            if (!w.IsVisible || w.WindowState == WindowState.Minimized) continue;
            try
            {
                Point local = w.TabsScroller.PointFromScreen(screenPx);
                if (local.X >= -30 && local.X <= w.TabsScroller.ActualWidth + 60 &&
                    local.Y >= -35 && local.Y <= w.TabsScroller.ActualHeight + 45)
                    return w;
            }
            catch (InvalidOperationException) { /* Window not yet connected to PresentationSource */ }
        }
        return null;
    }

    private TabDoc? ExtractTabDocForTransfer(int index)
    {
        if (index < 0 || index >= _tabs.Count) return null;
        if (_backgroundJobs.Any(j => j.Running && ReferenceEquals(j.Engine, _tabs[index].Engine)))
        {
            _activeView.ShowToast("A tool still works on this file. Wait for it or stop it in the bar below"); // its result would find no tab
            return null;
        }
        DrainPendingViewEditsSynchronously(); // a change still on its way would be lost
        if (index >= _tabs.Count) return null;
        if (index == _activeTabIndex) SaveCurrentTabState();
        TabDoc doc = _tabs[index];

        bool wasActive = index == _activeTabIndex;
        bool wasSplit = index == _splitTabIndex;
        if (wasSplit || ReferenceEquals(SplitView.Engine, doc.Engine))
        {
            _splitTabIndex = -1;
            SetSplitEnabled(false);
        }

        _tabs.RemoveAt(index);
        if (_tabs.Count == 0)
        {
            _activeTabIndex = -1;
            _splitTabIndex = -1;
            PrimaryView.LoadDocument(null);
            OrganizeGridView.LoadDocument(null);
            _showingHome = true;
            _showingOrganizeGrid = false;
        }
        else
        {
            if (index < _splitTabIndex)
                _splitTabIndex--;
            if (wasActive)
            {
                _activeTabIndex = -1;
                ActivateTab(Math.Clamp(index, 0, _tabs.Count - 1), forcePrimary: true);
            }
            else if (index < _activeTabIndex)
            {
                _activeTabIndex--;
            }
        }

        RebuildTabStrip();
        UpdateWorkspaceVisibility();
        SyncToolbar();
        return doc;
    }

    private void AcceptTransferredTabDoc(TabDoc doc, Point? dropScreenPos = null)
    {
        SaveCurrentTabState();
        int insertAt = _tabs.Count;
        if (dropScreenPos is Point pt && TabsStrip.Children.Count > 0)
        {
            try
            {
                Point stripPt = TabsStrip.PointFromScreen(pt);
                for (int k = 0; k < TabsStrip.Children.Count; k++)
                {
                    if (TabsStrip.Children[k] is not FrameworkElement fe) continue;
                    Point pos = fe.TranslatePoint(new Point(0, 0), TabsStrip);
                    if (stripPt.X < pos.X + fe.ActualWidth * 0.5) { insertAt = k; break; }
                }
            }
            catch (InvalidOperationException) { /* TabStrip not yet connected to PresentationSource */ }
        }

        _tabs.Insert(insertAt, doc);
        _showingHome = false;
        _showingOrganizeGrid = false;
        _activeTabIndex = insertAt;
        if (_splitTabIndex >= insertAt) _splitTabIndex++;
        PrimaryView.LoadDocument(doc.Engine, doc.SavedState);
        SetActivePane(PrimaryView);
        RebuildTabStrip();
        BringActiveTabIntoView();
        UpdateWorkspaceVisibility();
        SyncToolbar();
        Activate();
    }

    public MainWindow? DetachTabToNewWindow(int index, Point? dropScreenPos = null)
    {
        TabDoc? doc = ExtractTabDocForTransfer(index);
        if (doc is null) return null;

        var newWin = new MainWindow(restoreWindowState: _persistWindowState);
        if (newWin.IsDarkTheme != _isDark) newWin.ToggleTheme();
        if (dropScreenPos is Point pt)
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            newWin.WindowStartupLocation = WindowStartupLocation.Manual;
            // A second screen can lie to the left of the first or above it: its places are below zero
            (double left, double top) = (SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop);
            newWin.Left = Math.Clamp(pt.X / dpi.DpiScaleX - 180, left, left + Math.Max(0, SystemParameters.VirtualScreenWidth - 300));
            newWin.Top = Math.Clamp(pt.Y / dpi.DpiScaleY - 40, top, top + Math.Max(0, SystemParameters.VirtualScreenHeight - 200));
        }
        newWin.Show();
        newWin.AcceptTransferredTabDoc(doc);
        AppLogger.Action("Tabs", $"Detached '{doc.Engine.FileName}' into new window");
        return newWin;
    }

    internal void TransferTabToWindow(int index, MainWindow targetWindow, Point? dropScreenPos = null)
    {
        TabDoc? doc = ExtractTabDocForTransfer(index);
        if (doc is null) return;
        targetWindow.AcceptTransferredTabDoc(doc, dropScreenPos);
        AppLogger.Action("Tabs", $"Re-attached '{doc.Engine.FileName}' into target window");
        if (_tabs.Count == 0 && Application.Current.Windows.OfType<MainWindow>().Count() > 1)
            Close();
    }

    private void CloseOtherTabs(int keepIndex)
    {
        if (keepIndex < 0 || keepIndex >= _tabs.Count) return;
        TabDoc keep = _tabs[keepIndex];
        for (int i = _tabs.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_tabs[i], keep)) continue;
            int before = _tabs.Count;
            CloseTab(i);
            if (_tabs.Count == before) return; // the user pressed Cancel
        }
    }

    private void CloseTabsToRight(int keepIndex)
    {
        if (keepIndex < 0 || keepIndex >= _tabs.Count - 1) return;
        for (int i = _tabs.Count - 1; i > keepIndex; i--)
        {
            int before = _tabs.Count;
            CloseTab(i);
            if (_tabs.Count == before) return; // the user pressed Cancel
        }
    }

    internal void CloseAllTabs()
    {
        DrainPendingViewEditsSynchronously();
        while (_tabs.Count > 0)
        {
            int before = _tabs.Count;
            CloseTab(_tabs.Count - 1);
            // User clicked Cancel on an unsaved dirty tab prompt -> abort cleanly
            if (_tabs.Count == before)
                break;
        }
    }

    private bool? _lastToolsSyncHasDoc;

    private void SyncToolbar()
    {
        if (!PageBox.IsKeyboardFocused)
            PageBox.Text = _activeView.PageCount > 0 ? _activeView.CurrentPage.ToString() : "0";
        PageTotalText.Text = _activeView.PrintedNumber(_activeView.CurrentPage) is string printed ? $"/ {_activeView.PageCount} · {printed}" : $"/ {_activeView.PageCount}";
        if (!ZoomText.IsKeyboardFocused)
            ZoomText.Text = $"{Math.Round(_activeView.Zoom * 100)}%";
        if (_activeView.Engine is not null)
        {
            double maxPct = Math.Floor(_activeView.GetMaxZoom() * 100.0);
            ZoomText.ToolTip = $"Custom zoom (10% – {maxPct:N0}% for this PDF) — type a number and press Enter";
        }
        else
        {
            ZoomText.ToolTip = "Custom zoom percentage";
        }

        TabDoc? tab = FindTabForEngine(_activeView.Engine);
        UndoBtn.IsEnabled = tab is not null && tab.UndoStack.Count > 0;
        RedoBtn.IsEnabled = tab is not null && tab.RedoStack.Count > 0;
        UndoBtn.ToolTip = tab is { UndoStack.Count: > 0 } ? $"Undo {tab.UndoStack[^1].ActionLabel} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        RedoBtn.ToolTip = tab is { RedoStack.Count: > 0 } ? $"Redo {tab.RedoStack[^1].ActionLabel} (Ctrl+Y)" : "Redo (Ctrl+Y)";
        SaveBtn.IsEnabled = _activeView.Engine is not null;
        bool isDirty = tab?.IsModified == true;
        SaveDot.Visibility = isDirty ? Visibility.Visible : Visibility.Collapsed;
        if (isDirty)
        {
            SaveBtn.SetResourceReference(Control.BackgroundProperty, "KoraKagazAccentSoftBrush");
            SaveBtn.SetResourceReference(Control.BorderBrushProperty, "KoraKagazAccentBorderBrush");
        }
        else
        {
            SaveBtn.Background = Brushes.Transparent;
            SaveBtn.BorderBrush = Brushes.Transparent;
        }

        SplitViewToggle.IsChecked = _splitEnabled;
        bool viewerActive = !_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null;

        SpreadModeToggle.IsChecked = _activeView.LayoutMode == PdfPageLayoutMode.TwoPageSpread;
        NightPagesToggle.IsChecked = _activeView.NightPages;
        MarkupBarToggle.IsChecked = viewerActive && _activeView.MarkupBarOpen;
        CommentsBarToggle.IsChecked = viewerActive && _activeView.CommentsSidebarOpen;
        ToolsSidebarToggle.IsChecked = _toolsSidebarVisible;
        if (AiSidebarToggle is not null) AiSidebarToggle.IsChecked = _aiSidebarVisible;
        SyncAiSidebarState();
        SyncSmartContextStrip();

        bool hasDoc = _activeView.Engine is not null;
        int curPg = _activeView.CurrentPage;
        int totalPg = _activeView.PageCount;

        SidebarToggleBtn.IsEnabled = hasDoc;
        SidebarToggleBtn.IsChecked = viewerActive && _activeView.SidebarVisible;
        PrevPageBtn.IsEnabled = hasDoc && curPg > 1;
        NextPageBtn.IsEnabled = hasDoc && curPg < totalPg;
        PageBox.IsEnabled = hasDoc;
        SearchBtn.IsEnabled = hasDoc;
        PrintBtn.IsEnabled = hasDoc;
        ZoomOutBtn.IsEnabled = hasDoc;
        ZoomText.IsEnabled = hasDoc;
        ZoomInBtn.IsEnabled = hasDoc;
        FitWidthBtn.IsEnabled = hasDoc;
        FitPageBtn.IsEnabled = hasDoc;
        RotateBtn.IsEnabled = hasDoc;
        SpreadModeToggle.IsEnabled = hasDoc;
        NightPagesToggle.IsEnabled = hasDoc;
        MarkupBarToggle.IsEnabled = hasDoc;
        CommentsBarToggle.IsEnabled = hasDoc;
        SplitViewToggle.IsEnabled = _tabs.Count > 0;

        // Grounded 48px Atelier Precision Left Rail + Optional Undocked Draggable Floating Canvas Dock
        PdfToolMode curTool = _activeView.ToolMode;
        if (LeftPrecisionRail is not null)
        {
            bool railDocked = !_canvasDockFloating;
            LeftPrecisionRail.Visibility = railDocked ? Visibility.Visible : Visibility.Collapsed;
            if (LeftRailCol is not null) LeftRailCol.Width = railDocked ? new GridLength(48) : new GridLength(0);

            RailSelectBtn.IsChecked = viewerActive && curTool == PdfToolMode.Select;
            RailHandBtn.IsChecked = viewerActive && curTool == PdfToolMode.Hand;
            RailOrganizeBtn.IsChecked = _showingOrganizeGrid;
            RailEditTextBtn.IsChecked = viewerActive && curTool == PdfToolMode.EditText;
            RailNoteBtn.IsChecked = viewerActive && curTool == PdfToolMode.AddNote;
            RailRedactBtn.IsChecked = viewerActive && curTool == PdfToolMode.Redact;

            RailSelectBtn.IsEnabled = hasDoc;
            RailHandBtn.IsEnabled = hasDoc;
            RailOrganizeBtn.IsEnabled = hasDoc;
            RailEditTextBtn.IsEnabled = hasDoc;
            RailNoteBtn.IsEnabled = hasDoc;
            RailStampBtn.IsEnabled = hasDoc;
            RailRedactBtn.IsEnabled = hasDoc;
            RailSignBtn.IsEnabled = hasDoc;

            if (railDocked)
                SyncLeftRailGlideRibbon();
        }

        if (CanvasToolDockHost is not null)
        {
            bool showFloatingDock = _canvasDockFloating && viewerActive;
            bool wasDockVis = CanvasToolDockHost.Visibility == Visibility.Visible;
            CanvasToolDockHost.Visibility = showFloatingDock ? Visibility.Visible : Visibility.Collapsed;
            double dockLeft = PrimaryView.SidebarVisible ? 192.0 : 10.0;
            if (Math.Abs(CanvasToolDockHost.Margin.Left - dockLeft) > 0.5)
            {
                CanvasToolDockHost.Margin = new Thickness(dockLeft, 0, 0, 0);
                if (_canvasDockCustomPos && CanvasDockPosTx is not null)
                    ApplyCanvasDockOffset(CanvasDockPosTx.X, CanvasDockPosTx.Y);
            }

            CanvasSelectBtn.IsChecked = viewerActive && curTool == PdfToolMode.Select;
            CanvasHandBtn.IsChecked = viewerActive && curTool == PdfToolMode.Hand;
            CanvasEditTextBtn.IsChecked = viewerActive && curTool == PdfToolMode.EditText;
            CanvasNoteBtn.IsChecked = viewerActive && curTool == PdfToolMode.AddNote;
            CanvasRedactBtn.IsChecked = viewerActive && curTool == PdfToolMode.Redact;
            CanvasOrganizeBtn.IsChecked = _showingOrganizeGrid;
            CanvasSelectBtn.IsEnabled = hasDoc;
            CanvasHandBtn.IsEnabled = hasDoc;
            CanvasEditTextBtn.IsEnabled = hasDoc;
            CanvasNoteBtn.IsEnabled = hasDoc;
            CanvasStampBtn.IsEnabled = hasDoc;
            CanvasRedactBtn.IsEnabled = hasDoc;
            CanvasSignBtn.IsEnabled = hasDoc;
            CanvasOrganizeBtn.IsEnabled = hasDoc;

            if (showFloatingDock)
                SyncCanvasDockGlideRibbon(instant: !wasDockVis);
        }

        if (UxLifecycleService.IsPowerStudioMode(_uxState))
            RebuildPowerStudioStrip();

        if (_lastToolsSyncHasDoc != hasDoc)
        {
            _lastToolsSyncHasDoc = hasDoc;
            foreach (UIElement child in ToolsSidebarPanel.Children)
            {
                if (child is Button sb && sb.Tag is bool reqDoc && reqDoc)
                {
                    sb.IsEnabled = hasDoc;
                }
            }
        }

        SyncTabReadingProgress();

        int sigs = _activeView.Engine?.SignatureCount ?? 0;
        // The bar above the page says it already; the badge is the way back once that bar was closed
        SigBadgeBtn.Visibility = sigs > 0 && _activeView.Engine!.SignedBarClosed ? Visibility.Visible : Visibility.Collapsed;

        if (_activeView.Engine is PdfEngine stEng && stEng.PageCount > 0)
        {
            int curIdx = Math.Clamp(_activeView.CurrentPage - 1, 0, stEng.PageCount - 1);
            PdfPageSize psz = stEng.PageSizes[curIdx];
            double wMm = psz.WidthPt * 25.4 / 72.0;
            double hMm = psz.HeightPt * 25.4 / 72.0;
            string sizeTag = (Math.Abs(wMm - 210) < 4 && Math.Abs(hMm - 297) < 4) ? "A4"
                           : (Math.Abs(wMm - 297) < 4 && Math.Abs(hMm - 210) < 4) ? "A4 Landscape"
                           : (Math.Abs(wMm - 216) < 4 && Math.Abs(hMm - 279) < 4) ? "Letter"
                           : $"{wMm:0}×{hMm:0} mm";
            string szStr = stEng.FileLength >= 1024 * 1024
                ? $"{stEng.FileLength / (1024.0 * 1024.0):0.00} MB"
                : $"{stEng.FileLength / 1024.0:0.0} KB";
            string panePrefix = _splitEnabled ? (_activeView == SplitView ? "[Right] " : "[Left] ") : "";
            if (StatusPageDimsText is not null) StatusPageDimsText.Text = sizeTag.EndsWith("mm", StringComparison.Ordinal) ? sizeTag : $"{sizeTag}  ·  {wMm:0} × {hMm:0} mm";
            StatusDocInfoText.Text = $"{panePrefix}{stEng.FileName}  ·  {szStr}  ·  {stEng.PageCount} {(stEng.PageCount == 1 ? "page" : "pages")}";
        }
        else
        {
            if (StatusPageDimsText is not null) StatusPageDimsText.Text = string.Empty;
            StatusDocInfoText.Text = "Ready";
        }
    }

    private bool EnsureViewerActive()
    {
        if (_activeView.Engine is null)
        {
            SyncToolbar();
            return false;
        }
        ShowPages();
        return true;
    }



    private void SplitView_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs.Count == 0) { SyncToolbar(); return; }
        ShowPages();
        SetSplitEnabled(!_splitEnabled);
    }

    private void SyncThemeToggleIcons()
    {
        Visibility sunVis = _isDark ? Visibility.Visible : Visibility.Collapsed;
        Visibility moonVis = _isDark ? Visibility.Collapsed : Visibility.Visible;
        if (ThemeSunIcon is not null) ThemeSunIcon.Visibility = sunVis;
        if (ThemeMoonIcon is not null) ThemeMoonIcon.Visibility = moonVis;
        if (ToolbarThemeSunIcon is not null) ToolbarThemeSunIcon.Visibility = sunVis;
        if (ToolbarThemeMoonIcon is not null) ToolbarThemeMoonIcon.Visibility = moonVis;
    }

    private void OnGlobalThemeChanged(bool isDark)
    {
        if (_isClosed) return;
        _isDark = isDark;
        SyncThemeToggleIcons();
        UpdatePaneFocusIndicators();
        PrimaryView?.RefreshThemeBrushes();
        SplitView?.RefreshThemeBrushes();
    }

    internal void ApplyStudioVisualTheme()
    {
        KoraKagazTheme.Apply(_isDark);
        SyncThemeToggleIcons();
    }

    internal void SetThemeForAudit(bool isDark)
    {
        if (_isDark == isDark)
        {
            ApplyStudioVisualTheme();
            return;
        }
        ToggleTheme();
    }


    internal void ToggleTheme()
    {
        _isDark = !_isDark;
        ApplyStudioVisualTheme();
        RebuildTabStrip();
        UpdatePaneFocusIndicators();
        PrimaryView.RefreshThemeBrushes();
        SplitView.RefreshThemeBrushes();
        RebuildRecentList();
        RebuildToolsSidebar(ToolsSearchBox?.Text ?? string.Empty);
        if (UxLifecycleService.IsPowerStudioMode(_uxState))
            RebuildPowerStudioStrip();
        PersistAppPreferencesNow();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => ToggleTheme();

    private void PageBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => PageBox.SelectAll();

    private void PageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _activeView.GoToTypedPage(PageBox.Text))
        {
            e.Handled = true;
            _activeView.Focus();
            SyncToolbar();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _activeView.Focus();
            SyncToolbar();
        }
    }

    private void ZoomText_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ZoomText.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            ZoomText.Focus();
        }
    }

    private void ZoomText_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ZoomText.SelectAll();

    private void ZoomText_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_activeView.Engine is null) return;
        string expected = $"{Math.Round(_activeView.Zoom * 100)}%";
        if (!string.Equals(ZoomText.Text.Trim(), expected, StringComparison.Ordinal))
            CommitZoomTextInput(refocusViewer: false);
    }

    private void ZoomText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitZoomTextInput(refocusViewer: true);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ZoomText.Text = $"{Math.Round(_activeView.Zoom * 100)}%";
            _activeView.Focus();
            SyncToolbar();
        }
    }

    private void CommitZoomTextInput(bool refocusViewer)
    {
        if (_activeView.Engine is null) return;
        double maxZoom = _activeView.GetMaxZoom();
        double maxPct = Math.Floor(maxZoom * 100.0);
        if (PdfViewControl.TryParseZoomPercent(ZoomText.Text, maxZoom, out double clampedZoom, out string? warning))
        {
            ZoomText.Text = $"{Math.Round(clampedZoom * 100)}%";
            _activeView.SetZoom(clampedZoom, mode: PdfFitMode.None);
            if (!string.IsNullOrEmpty(warning))
                _activeView.ShowToast(warning);
        }
        else
        {
            ZoomText.Text = $"{Math.Round(_activeView.Zoom * 100)}%";
            _activeView.ShowToast($"Enter a zoom percentage between 10% and {maxPct:N0}%");
        }
        if (refocusViewer)
            _activeView.Focus();
        SyncToolbar();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            string[]? files = e.Data.GetData(DataFormats.FileDrop) as string[];
            bool supported = HasAnySupportedDropFile(files);
            e.Effects = supported ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            if (supported && _showingHome && ShowDropChoices(files!)) { PointAtDropChoice(e); return; }
            if (supported && !_showingHome && !_showingOrganizeGrid && _tabs.Count > 0 && WorkspaceGrid.Visibility == Visibility.Visible)
            {
                Point wsPt = e.GetPosition(WorkspaceGrid);
                double wsW = WorkspaceGrid.ActualWidth;
                if (wsW > 200 && wsPt.X >= 0 && wsPt.X <= wsW && wsPt.Y >= 0 && wsPt.Y <= WorkspaceGrid.ActualHeight)
                {
                    string? firstSupported = files?.FirstOrDefault(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported);
                    if (firstSupported is null) return;
                    string firstName = Path.GetFileName(firstSupported);
                    string curName = _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex].Engine.FileName : "Current PDF";
                    string rightName = _splitEnabled && _splitTabIndex >= 0 && _splitTabIndex < _tabs.Count ? _tabs[_splitTabIndex].Engine.FileName : curName;

                    double leftThreshold = _splitEnabled ? 0.50 : 0.35;
                    double rightThreshold = _splitEnabled ? 0.50 : 0.65;
                    if (wsPt.X < wsW * leftThreshold)
                    {
                        ShowSplitDropZone(1, $"Drop '{firstName}' into Left Split Pane", $"Opens/converts '{firstName}' (Left) alongside '{rightName}' (Right)");
                        return;
                    }
                    if (wsPt.X >= wsW * rightThreshold)
                    {
                        ShowSplitDropZone(2, $"Drop '{firstName}' into Right Split Pane", $"Opens/converts '{curName}' (Left) alongside '{firstName}' (Right)");
                        return;
                    }
                }
            }
            ShowSplitDropZone(0, "");
            return;
        }
        ShowSplitDropZone(0, "");
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        ShowSplitDropZone(0, "");
        // Also comes when the pointer moves from one element to the next
        Point at = e.GetPosition(this);
        if (at.X <= 1 || at.Y <= 1 || at.X >= ActualWidth - 2 || at.Y >= ActualHeight - 2) HideDropChoices();
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (TakeDropOnHome(e)) { e.Handled = true; return; }
        int dropSide = _splitDropTargetSide;
        ShowSplitDropZone(0, "");
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (dropSide == 0 && _splitEnabled && SplitPaneHost.IsMouseOver)
                dropSide = 2;
            RunUiAction("DropIntake", "Open dropped files", () => HandleUniversalFileDropAsync(files, dropSide));
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        SetFullScreen(false);
        if (_activeTaskCount > 0 && !MotionEffects.SuppressForAudit)
        {
            string activeName = string.IsNullOrWhiteSpace(_activeTaskLabel) ? "Background operation" : _activeTaskLabel;
            MessageBoxResult taskRes = MessageBox.Show(
                this,
                $"A task is currently running:\n\"{activeName}\"\n\nClosing KoraKagaz now will cancel the operation and may discard incomplete work.\n\nCancel the running task and exit anyway?",
                "Task In Progress — KoraKagaz",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (taskRes != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            // Re-check after prompt: if all tasks finished while the user was deciding, exit cleanly without firing a stale cancel.
            if (_activeTaskCount > 0)
            {
                foreach (CancellationTokenSource cts in _activeTaskCts.ToArray())
                {
                    try { cts.Cancel(); } catch (Exception) { /* Best-effort cancellation */ }
                }
            }
        }
        if (_backgroundJobs.FirstOrDefault(j => !j.Running && j.ResultNotSaved) is { } waiting && !MotionEffects.SuppressForAudit &&
            MessageBox.Show(this, $"\"{waiting.Title.TrimEnd('.')}\" is done, but its result was not used yet and will be lost.\n\nClose anyway?", "Result Not Used", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        DrainPendingViewEditsSynchronously();
        if (!s_confirmedUpdateShutdown && !MotionEffects.SuppressForAudit)
        {
            if (_tabs.Count >= 2 && _uxState.PromptOnCloseMultipleTabs)
            {
                int dirtyCount = _tabs.Count(t => t.IsModified);
                int curIdx = (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count) ? _activeTabIndex : 0;
                string curName = _tabs[curIdx].Engine.FileName;
                var multiDlg = new CloseMultipleTabsDialog(_tabs.Count, curName, dirtyCount) { Owner = this };
                bool? res = multiDlg.ShowDialog();
                if (res != true || multiDlg.Choice == MultiTabCloseChoice.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
                if (multiDlg.DontAskAgain)
                {
                    _uxState = _uxState with { PromptOnCloseMultipleTabs = false };
                    PersistAppPreferencesNow();
                }
                if (multiDlg.Choice == MultiTabCloseChoice.CloseCurrentTab)
                {
                    e.Cancel = true;
                    CloseTab(curIdx);
                    return;
                }
            }

            foreach (TabDoc tab in _tabs.ToList())
            {
                if (!ConfirmCloseDirtyTab(tab))
                {
                    e.Cancel = true;
                    return;
                }
            }
        }

        if (_persistWindowState)
        {
            foreach (TabDoc tab in _tabs)
                PersistTabReadingPosition(tab);

            WindowStateStore.Save(StateToKeep());
            SessionRecoveryStore.RemoveSnapshots(_tabs.Select(t => t.RecoveryId));
        }
        // Deterministically release all file-backed streams before window teardown so external apps never see a lingering lock
        DisposeAll();
    }

    private static bool IsTextInputFocused()
        => Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.PasswordBox or System.Windows.Controls.ComboBox;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys mods = e.KeyboardDevice.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (mods & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool alt = (mods & ModifierKeys.Alt) == ModifierKeys.Alt;
        bool inText = IsTextInputFocused();

        if (ctrl && shift && alt && e.Key == Key.D)
        {
            e.Handled = true;
            var devDlg = new DeveloperDiagnosticsDialog(
                () => CaptureUiAudit_Click(this, new RoutedEventArgs()),
                () => AuditLog_Click(this, new RoutedEventArgs())) { Owner = this };
            devDlg.ShowDialog();
            return;
        }

        if (e.Key == Key.F1)
        {
            e.Handled = true;
            KeyboardShortcuts_Click(this, new RoutedEventArgs());
            return;
        }

        if (e.Key == Key.F2)
        {
            e.Handled = true;
            SetToolsSidebarVisible(!_toolsSidebarVisible);
            return;
        }

        if (e.Key == Key.F11 || (e.Key == Key.Escape && IsFullScreen && !inText))
        {
            e.Handled = true;
            SetFullScreen(e.Key == Key.F11 && !IsFullScreen);
            return;
        }

        if (e.Key == Key.F3)
        {
            if (EnsureViewerActive())
            {
                e.Handled = true;
                _activeView.FindNextOrPrevious(shift);
            }
            return;
        }

        Key effectiveKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (alt && !ctrl && !shift && effectiveKey == Key.M && !inText)
        {
            e.Handled = true;
            StatusWorkspaceMode_Click(this, new RoutedEventArgs());
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox { IsDropDownOpen: true }
                or System.Windows.Controls.Primitives.MenuBase
                or System.Windows.Controls.MenuItem)
                return;

            if (_draggingTabIndex >= 0)
            {
                _draggingTabIndex = -1;
                _tabDragStarted = false;
                ShowSplitDropZone(0, "");
                if (TabsScroller.IsMouseCaptured) TabsScroller.ReleaseMouseCapture();
                RebuildTabStrip();
                e.Handled = true;
                return;
            }

            if (ToolsSearchBox.IsKeyboardFocused)
            {
                if (!string.IsNullOrEmpty(ToolsSearchBox.Text))
                    ToolsSearchBox.Clear();
                else
                {
                    SetToolsSidebarVisible(false);
                    if (_showingHome) HomePanel.Focus(); else _activeView.Focus();
                }
                e.Handled = true;
                return;
            }

            if (RecentSearchBox.IsKeyboardFocused)
            {
                if (!string.IsNullOrEmpty(RecentSearchBox.Text))
                    RecentSearchBox.Clear();
                else
                    HomePanel.Focus();
                e.Handled = true;
                return;
            }

            // Let PageBox, SearchInput, and inline AcroForm editors handle their own Escape first.
            if (inText) return;

            // What is going on on the page comes first: someone who stops drawing does not mean the list of tools beside it.
            if (!_showingHome && (_showingOrganizeGrid ? OrganizeGridView.HasChosen && OrganizeGridView.HandleKeyboardShortcut(Key.Escape, mods) : _activeView.HandleEscape()))
            {
                e.Handled = true;
                return;
            }

            if (_aiSidebarVisible)
            {
                SetAiSidebarVisible(false);
                e.Handled = true;
                return;
            }

            if (_toolsSidebarVisible)
            {
                SetToolsSidebarVisible(false);
                e.Handled = true;
                return;
            }

            if (_showingOrganizeGrid)
            {
                if (OrganizeGridView.HandleKeyboardShortcut(Key.Escape, mods))
                    e.Handled = true;
                return;
            }

            if (_showingHome)
            {
                if (_tabs.Count > 0)
                {
                    SetHomeVisible(false);
                    e.Handled = true;
                }
            }
            return;
        }

        if (_showingOrganizeGrid && !inText)
        {
            if (OrganizeGridView.HandleKeyboardShortcut(e.Key, mods))
            {
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter && !inText && !_showingHome && !_showingOrganizeGrid)
        {
            if (_activeView.ConfirmActivePlacement()) { e.Handled = true; return; }
        }

        if ((e.Key == Key.Delete || e.Key == Key.Back) && !inText && !_showingHome && !_showingOrganizeGrid)
        {
            if (ctrl && e.Key == Key.Delete && _activeView.Engine is not null)
            {
                e.Handled = true;
                _activeView.DeleteCurrentPage();
                return;
            }
            if (!ctrl && _activeView.DeleteSelectedAnnotation())
            {
                e.Handled = true;
                return;
            }
            if (!ctrl && e.Key == Key.Delete && _activeView.HasSelectedText)
            {
                _activeView.DeleteSelectedPdfText();
                e.Handled = true;
                return;
            }
        }

        if (!inText && !_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null)
        {
            if (!ctrl && !alt && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                double step = shift ? 10.0 : 2.0;
                double dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0.0;
                double dy = e.Key == Key.Up ? step : e.Key == Key.Down ? -step : 0.0;
                if (_activeView.NudgeActiveSelection(dx, dy))
                {
                    e.Handled = true;
                    return;
                }
                double scrollStep = shift ? 220.0 : 90.0;
                if (e.Key == Key.Down) { e.Handled = true; _activeView.ScrollViewportBy(scrollStep); return; }
                if (e.Key == Key.Up) { e.Handled = true; _activeView.ScrollViewportBy(-scrollStep); return; }
                if (_activeView.CanScrollHorizontally)
                {
                    if (e.Key == Key.Right) { e.Handled = true; _activeView.ScrollHorizontalBy(scrollStep); return; }
                    if (e.Key == Key.Left) { e.Handled = true; _activeView.ScrollHorizontalBy(-scrollStep); return; }
                }
                else if (!shift)
                {
                    if (e.Key == Key.Right) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage + 1); return; }
                    if (e.Key == Key.Left) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage - 1); return; }
                }
            }

            if (!ctrl && !alt)
            {
                if (e.Key == Key.PageDown) { e.Handled = true; _activeView.PageOn(1); return; }
                if (e.Key == Key.PageUp) { e.Handled = true; _activeView.PageOn(-1); return; }
                if (e.Key == Key.Home) { e.Handled = true; _activeView.ScrollToPage(1); return; }
                if (e.Key == Key.End) { e.Handled = true; _activeView.ScrollToPage(_activeView.PageCount); return; }
            }

            if (mods == ModifierKeys.None)
            {
                if (e.Key == Key.V) { e.Handled = true; _activeView.SetToolMode(PdfToolMode.Select); return; }
                if (e.Key == Key.H) { e.Handled = true; _activeView.SetToolMode(PdfToolMode.Hand); return; }
                if (e.Key == Key.T) { e.Handled = true; _activeView.SetToolMode(PdfToolMode.AddTypewriter); return; }
                if (e.Key == Key.N) { e.Handled = true; _activeView.SetToolMode(PdfToolMode.AddNote); return; }
                if (e.Key == Key.S) { e.Handled = true; StampMode_Click(this, new RoutedEventArgs()); return; }
                if (e.Key == Key.M) { e.Handled = true; MarkupBar_Click(this, new RoutedEventArgs()); return; }
            }
        }

        // Alt+Left / Alt+Right (viewer Back / Forward jump history) & Alt+1..9 (jump to tab N)
        if (alt && !ctrl && !inText)
        {
            Key effKey = e.Key == Key.System ? e.SystemKey : e.Key;
            if (!_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null)
            {
                if (effKey == Key.Left && _activeView.NavigateBack()) { e.Handled = true; return; }
                if (effKey == Key.Right && _activeView.NavigateForward()) { e.Handled = true; return; }
            }
            if (_tabs.Count > 0)
            {
                int num = effKey switch
                {
                    Key.D1 or Key.NumPad1 => 1,
                    Key.D2 or Key.NumPad2 => 2,
                    Key.D3 or Key.NumPad3 => 3,
                    Key.D4 or Key.NumPad4 => 4,
                    Key.D5 or Key.NumPad5 => 5,
                    Key.D6 or Key.NumPad6 => 6,
                    Key.D7 or Key.NumPad7 => 7,
                    Key.D8 or Key.NumPad8 => 8,
                    Key.D9 or Key.NumPad9 => 9,
                    _ => 0
                };
                if (num > 0)
                {
                    e.Handled = true;
                    int target = num == 9 ? _tabs.Count - 1 : Math.Min(num - 1, _tabs.Count - 1);
                    ActivateTab(target, forcePrimary: true);
                    return;
                }
            }
        }

        if (!ctrl) return;

        // A page that is not on the screen is not turned, moved or copied from
        bool reading = !_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null;
        switch (effectiveKey)
        {
            case Key.OemComma:
                e.Handled = true;
                Settings_Click(this, new RoutedEventArgs());
                break;
            case Key.D:
                if (shift && !alt && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    SignPdf_Click(this, new RoutedEventArgs());
                }
                break;
            case Key.I:
                if (shift && !alt && !inText)
                {
                    e.Handled = true;
                    AiConfigure_Click(this, new RoutedEventArgs());
                }
                break;
            case Key.E:
                if (alt && !shift && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    EraseRegionMode_Click(this, new RoutedEventArgs());
                }
                else if (shift && !alt && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    EditTextMode_Click(this, new RoutedEventArgs());
                }
                break;
            case Key.L:
                if (alt && !shift && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    TableReflowMode_Click(this, new RoutedEventArgs());
                }
                break;
            case Key.N:
                if (shift)
                {
                    e.Handled = true;
                    NewWindow_Click(this, new RoutedEventArgs());
                }
                break;
            case Key.O:
                if (alt && !shift && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    OcrPdf_Click(this, new RoutedEventArgs());
                }
                else
                {
                    e.Handled = true;
                    if (shift && PrimaryView.Engine is not null) SetOrganizeGridVisible(!_showingOrganizeGrid);
                    else Open_Click(this, new RoutedEventArgs());
                }
                break;
            case Key.S:
                if (alt && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    QuickSumSnip_Click(this, new RoutedEventArgs());
                }
                else if (_activeView.Engine is not null)
                {
                    e.Handled = true;
                    SaveDocument(_activeView.Engine, FindTabForEngine(_activeView.Engine), saveAs: shift || _defaultSaveAsCopy, promptSaveChoice: !(shift || _defaultSaveAsCopy));
                }
                break;
            case Key.Z:
                if (!inText) { e.Handled = true; UndoOrRedo(isRedo: shift); }
                break;
            case Key.Y:
                if (!inText) { e.Handled = true; UndoOrRedo(isRedo: true); }
                break;
            case Key.H:
                if (!inText) { e.Handled = true; Highlight_Click(this, new RoutedEventArgs()); }
                break;
            case Key.F:
                if (EnsureViewerActive())
                {
                    e.Handled = true;
                    _activeView.OpenSearchBar(allTabs: shift, showResultsPanel: shift);
                }
                break;
            case Key.G:
                if (_activeView.Engine is not null)
                {
                    e.Handled = true;
                    PageBox.Focus();
                    PageBox.SelectAll();
                }
                break;
            case Key.K:
                e.Handled = true; CommandPalette_Click(this, new RoutedEventArgs()); break;
            case Key.P:
                e.Handled = true;
                if (shift) CommandPalette_Click(this, new RoutedEventArgs());
                else _activeView.PrintDocument();
                break;
            case Key.C:
                if (alt && !shift && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    CompressPdf_Click(this, new RoutedEventArgs());
                }
                else if (!inText)
                {
                    e.Handled = true;
                    if (shift) CommentsSidebar_Click(this, new RoutedEventArgs());
                    else if (reading) _activeView.CopySelectionOrPage();
                }
                break;
            case Key.A:
                if (alt && !shift && !inText) { e.Handled = true; AnnexureCompiler_Click(this, new RoutedEventArgs()); }
                else if (shift) { e.Handled = true; SetAiSidebarVisible(!_aiSidebarVisible); }
                else if (!inText && reading) { e.Handled = true; _activeView.SelectAllOnCurrentPage(); }
                break;
            case Key.B:
                if (!inText && _activeView.Engine is not null) { e.Handled = true; ToggleSidebar_Click(this, new RoutedEventArgs()); }
                break;
            case Key.M:
                if (!inText && _activeView.Engine is not null) { e.Handled = true; MarkupBar_Click(this, new RoutedEventArgs()); }
                break;
            case Key.T:
                if (shift) { e.Handled = true; ReopenLastClosedTab(); }
                else if (alt && !inText && _activeView.Engine is not null) { e.Handled = true; CopyTableSnip_Click(this, new RoutedEventArgs()); }
                break;
            case Key.R:
                if (alt && !shift && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    RedactPii_Click(this, new RoutedEventArgs());
                }
                else if (!inText && reading)
                {
                    e.Handled = true;
                    if (shift) _activeView.RotateCounterClockwise();
                    else _activeView.RotateClockwise();
                }
                break;
            case Key.Left:
                if (!inText && reading) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage - 1); }
                break;
            case Key.Right:
                if (!inText && reading) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage + 1); }
                break;
            case Key.Home:
                if (!inText && reading) { e.Handled = true; _activeView.ScrollToPage(1); }
                break;
            case Key.End:
                if (!inText && reading) { e.Handled = true; _activeView.ScrollToPage(_activeView.PageCount); }
                break;
            case Key.W:
            case Key.F4:
            {
                if (e.Key == Key.W && shift)
                {
                    if (_tabs.Count > 0) { e.Handled = true; CloseAllTabs(); }
                    break;
                }
                int closeIdx = (_splitEnabled && _activeView == SplitView && _splitTabIndex >= 0 && _splitTabIndex < _tabs.Count)
                    ? _splitTabIndex
                    : _activeTabIndex;
                if (closeIdx >= 0) { e.Handled = true; CloseTab(closeIdx); }
                break;
            }
            case Key.Tab:
                if (_tabs.Count > 1)
                {
                    e.Handled = true;
                    SwitchTabByDelta(shift ? -1 : 1);
                }
                break;
            case Key.PageDown:
                if (_tabs.Count > 1)
                {
                    e.Handled = true;
                    if (shift && _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count - 1)
                        MoveTabOrder(_activeTabIndex, _activeTabIndex + 1);
                    else
                        SwitchTabByDelta(1);
                }
                break;
            case Key.PageUp:
                if (_tabs.Count > 1)
                {
                    e.Handled = true;
                    if (shift && _activeTabIndex > 0)
                        MoveTabOrder(_activeTabIndex, _activeTabIndex - 1);
                    else
                        SwitchTabByDelta(-1);
                }
                break;
            case Key.D9:
            case Key.NumPad9:
                if (!inText && _tabs.Count > 0)
                {
                    e.Handled = true;
                    ActivateTab(_tabs.Count - 1, forcePrimary: true);
                }
                break;
            case Key.OemPlus:
            case Key.Add:
                if (!_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null) { e.Handled = true; _activeView.SetZoom(_activeView.Zoom * 1.15); } break;
            case Key.OemMinus:
            case Key.Subtract:
                if (!_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null) { e.Handled = true; _activeView.SetZoom(_activeView.Zoom / 1.15); } break;
            case Key.D0:
            case Key.NumPad0:
                if (!_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null) { e.Handled = true; _activeView.SetZoom(1.0); } break;
            case Key.D1:
            case Key.NumPad1:
                if (!inText && !_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null) { e.Handled = true; _activeView.FitWidth(); } break;
            case Key.D2:
            case Key.NumPad2:
                if (!inText && !_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null) { e.Handled = true; _activeView.FitPage(); } break;
        }
    }

    internal int ActiveTabIndex => _activeTabIndex;
    internal bool IsDarkTheme => _isDark;

#if INCLUDE_QA_TOOLS
    internal PdfViewControl PrimaryViewRef => PrimaryView;
    internal PdfViewControl SplitViewRef => SplitView;
    internal PdfViewControl ActiveViewRef => _activeView;
    internal void FocusPaneForAudit(bool rightPane) => SetActivePane(rightPane ? SplitView : PrimaryView);
    internal void ActivateTabForAudit(int index) => ActivateTab(index);
    internal OrganizePagesControl OrganizeGridRef => OrganizeGridView;
    internal StackPanel ToolsSidebarPanelRef => ToolsSidebarPanel;
    internal TextBox ToolsSearchBoxRef => ToolsSearchBox;
    internal bool IsToolsSidebarVisible => _toolsSidebarVisible;
    internal bool IsShowingHome => _showingHome;
    internal bool IsShowingOrganizeGrid => _showingOrganizeGrid;
    internal bool IsSplitEnabled => _splitEnabled;
    internal int TabCount => _tabs.Count;
    internal Button TabsScrollLeftBtnRef => TabsScrollLeftBtn;
    internal Button TabsScrollRightBtnRef => TabsScrollRightBtn;
    internal Button AllTabsMenuBtnRef => AllTabsMenuBtn;
    internal ScrollViewer TabsScrollerRef => TabsScroller;
    internal StackPanel TabsStripRef => TabsStrip;
    internal FrameworkElement LeftPrecisionRailRef => LeftPrecisionRail;
    internal TranslateTransform LeftRailGlideTxRef => LeftRailGlideTx;
    internal FrameworkElement CanvasToolDockHostRef => CanvasToolDockHost;
    internal FrameworkElement ToolbarDetachedUtilsRef => ToolbarDetachedUtils;
    internal TranslateTransform CanvasDockPosTxRef => CanvasDockPosTx;
    internal TranslateTransform CanvasDockGlideTxRef => CanvasDockGlideTx;
    internal string GetTabFileNameAt(int idx) => (idx >= 0 && idx < _tabs.Count) ? _tabs[idx].Engine.FileName : string.Empty;
    internal void CloseTabForAudit(int idx) => CloseTab(idx);
    internal int SplitTabIndex => _splitTabIndex;
    internal void SyncToolbarNow() => SyncToolbar();
    internal bool ApplyEditForAudit(byte[] updatedBytes, int affectedPageIndex, string actionLabel)
        => ApplyEditToView(_activeView, updatedBytes, affectedPageIndex, _activeView.Engine, actionLabel);
    internal bool SaveActiveDocumentForAudit()
    {
        TabDoc? tab = _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex] : null;
        return tab is not null && SaveDocument(tab.Engine, tab, saveAs: false, promptSaveChoice: false);
    }
#endif

    internal void DisposeAll()
    {
        ShutdownAiAndMcpSubsystem();
        DocumentOcrIndexService.ClearAll();
        _depAutoCheckTimer?.Stop();
        _appUpdateTimer?.Stop();
        foreach (CancellationTokenSource cts in _activeTaskCts.ToArray())
        {
            try { cts.Cancel(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
        PrimaryView.LoadDocument(null);
        SplitView.LoadDocument(null);
        foreach (TabDoc t in _tabs)
        {
            ClearUndoStack(t.UndoStack);
            ClearUndoStack(t.RedoStack);
            t.Engine.Dispose();
        }
        _tabs.Clear();
        _closedTabPaths.Clear();
        _activeTabIndex = -1;
        _splitTabIndex = -1;
        _splitEnabled = false;
        RebuildTabStrip();
    }
}
