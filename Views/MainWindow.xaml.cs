using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public partial class MainWindow : FluentWindow
{
    private const int MaxUndoSteps = 8;
    private const long MaxUndoTotalBytesPerTab = 120L * 1024 * 1024;
    private static bool s_crashRecoveryOffered;
    private static bool s_periodicDepCheckStarted;

    private readonly record struct UndoEntry(byte[] Bytes, int AffectedPageIndex, int Revision, string ActionLabel = "Edit");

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
        public bool SignedEditWarned { get; set; }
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
    private readonly List<CancellationTokenSource> _activeTaskCts = [];
    private System.Windows.Threading.DispatcherTimer? _depAutoCheckTimer;
    private bool _depCheckPromptShown;
    private System.Windows.Threading.DispatcherTimer? _appUpdateTimer;
    private bool _appUpdatePromptShown;
    private AppUpdateCheckResult? _cachedAppUpdateResult;
    private static bool s_appUpdateCheckStarted;
    private bool _sidebarBeforeSplit = true;
    private bool _toolsSidebarVisible;
    // Progressive disclosure: keep everyday core categories open; collapse specialist/utility groups until clicked or searched
    private readonly HashSet<string> _collapsedToolCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Page Prep & Print",
        "Compare & Inspect",
        "Workspace & Settings"
    };
    private bool _toolsBeforeSplit;
    private bool _isDark = true;
    private bool _showingHome = true;
    private bool _homeAmbientMotionActive;
    private string? _heroLatestRecentPath;
    private string? _heroLatestRecentName;
    private Border? _primaryTabProgressFill;
    private Border? _primaryTabProgressHost;
    private Border? _splitTabProgressFill;
    private Border? _splitTabProgressHost;
    private double _lastPrimaryTabProgressW = -1;
    private double _lastSplitTabProgressW = -1;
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
        _activeView = PrimaryView;
        if (_persistWindowState)
            ApplySavedWindowState();
        else
            ApplyStudioVisualTheme();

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
        PrimaryView.SignaturePlacementConfirmed += opts => ExecuteSignPdf(PrimaryView, opts);
        SplitView.SignaturePlacementConfirmed += opts => ExecuteSignPdf(SplitView, opts);
        PrimaryView.EditSignatureOptionsRequested += opts => { SetActivePane(PrimaryView); OpenSignPdfDialog(PrimaryView, opts); };
        SplitView.EditSignatureOptionsRequested += opts => { SetActivePane(SplitView); OpenSignPdfDialog(SplitView, opts); };
        PrimaryView.SignatureClicked += sigIdx => OpenVerifySignaturesDialog(PrimaryView.Engine, sigIdx);
        SplitView.SignatureClicked += sigIdx => OpenVerifySignaturesDialog(SplitView.Engine, sigIdx);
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
        PrimaryView.EditStagedRedactionsRequested += () => { SetActivePane(PrimaryView); OpenRedactPiiDialog(PrimaryView, reopenFromStage: true); };
        SplitView.EditStagedRedactionsRequested += () => { SetActivePane(SplitView); OpenRedactPiiDialog(SplitView, reopenFromStage: true); };
        PrimaryView.AddLinkFromSelectionRequested += () => { SetActivePane(PrimaryView); ManageLinks_Click(this, new RoutedEventArgs()); };
        SplitView.AddLinkFromSelectionRequested += () => { SetActivePane(SplitView); ManageLinks_Click(this, new RoutedEventArgs()); };

        PrimaryView.InsertPagesRequested += idx => InsertPagesIntoView(PrimaryView, idx);
        SplitView.InsertPagesRequested += idx => InsertPagesIntoView(SplitView, idx);

        PrimaryView.ExtractPagesRequested += pageNum => ExtractPagesFromView(PrimaryView, pageNum);
        SplitView.ExtractPagesRequested += pageNum => ExtractPagesFromView(SplitView, pageNum);

        OrganizeGridView.DocumentEdited += (bytes, label) => ApplyEditToView(PrimaryView, bytes, actionLabel: label);
        OrganizeGridView.InsertPagesRequested += idx => InsertPagesIntoView(PrimaryView, idx);
        OrganizeGridView.ExtractPagesRequested += indices => ExtractSpecificPagesFromView(PrimaryView, indices);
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
            RebuildHomeQuickCards();
        UpdateWorkspaceVisibility();
        SyncToolbar();
        HorizontalWheelHook.Attach(this, () => (!_showingHome && !_showingOrganizeGrid && _activeView?.Engine is not null) ? _activeView.PageScrollerRef : null);
        Loaded += (_, _) =>
        {
            if (_persistWindowState)
            {
                OfferCrashRecoveryIfPresent();
                StartPeriodicDependencyChecks();
                StartPeriodicAppUpdateCheck();
            }
        };
        Closed += (_, _) => DisposeAll();
    }

    private void ApplySavedWindowState()
    {
        PersistedWindowState st = WindowStateStore.Load();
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
        OpenEachPdfInNewWindow = st.OpenEachPdfInNewWindow;
        PdfViewControl.ShowSidebarByDefault = st.ShowSidebarByDefault;
        MotionEffects.ReducedMotion = st.ReducedMotion;
        PdfSignatureService.StrictOfflineRevocation = st.StrictOfflineMode;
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
        WindowState = st.IsMaximized ? WindowState.Maximized : WindowState.Normal;
        if (!st.IsDarkTheme && _isDark)
        {
            _isDark = false;
            ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica, false);
        }
        ApplyStudioVisualTheme();
    }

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
        if (!File.Exists(filePath)) return;
        if (MotionEffects.SuppressForAudit)
        {
            OpenPdfFileSync(filePath, intoSplit);
            return;
        }
        _ = OpenPdfFilesAsync([filePath], intoSplit);
    }

    public async Task OpenPdfFilesAsync(IReadOnlyList<string> filePaths, bool intoSplit = false)
    {
        var valid = filePaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
        if (valid.Count == 0) return;

        bool multi = valid.Count > 1;
        BeginTaskProgress(multi ? $"Opening {valid.Count} PDF files..." : $"Opening {Path.GetFileName(valid[0])}...");
        int lastOpenedIdx = -1;
        bool addedAny = false;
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
                        catch { return (string?)null; }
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
                ReadingPositionSnapshot? savedPos = _persistWindowState ? RecentFilesStore.TryGetReadingPosition(engine.FilePath) : null;
                RecentFilesStore.Record(engine.FilePath, engine.PageCount, engine.FileLength);
                var newTab = new TabDoc(engine, null);
                if (savedPos is not null && engine.PageCount > 0)
                    newTab.SavedState = BuildReadingRestoreState(savedPos, engine.PageCount);
                _tabs.Add(newTab);
                lastOpenedIdx = _tabs.Count - 1;
                addedAny = true;
            }
        }
        finally
        {
            EndTaskProgress();
        }

        if (_isClosed) return;
        if (addedAny)
        {
            RebuildRecentList();
            RebuildHomeQuickCards();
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
            try { diskHash = PdfEngine.ComputeFileSha256(filePath); } catch { diskHash = null; }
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
                var dlg = new PasswordDialog(Path.GetFileName(filePath)) { Owner = this };
                if (dlg.ShowDialog() != true) return null;
                password = dlg.EnteredPassword;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Open", $"Failed to open '{filePath}'", ex);
                MessageBox.Show(this, ex.Message, "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    private async Task<PdfEngine?> TryOpenDetachedSnapshotAsync(string filePath, string displayName)
    {
        byte[] bytes;
        try { bytes = await Task.Run(() => File.ReadAllBytes(filePath)); }
        catch (Exception ex)
        {
            AppLogger.Error("Open", $"Failed to read snapshot '{filePath}'", ex);
            MessageBox.Show(this, ex.Message, "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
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
                MessageBox.Show(this, ex.Message, "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show(this, ex.Message, "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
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
                MessageBox.Show(this, ex.Message, "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    internal void BeginTaskProgress(string label, double? percent = null, CancellationTokenSource? cts = null)
    {
        _activeTaskCount++;
        if (cts is not null) _activeTaskCts.Add(cts);
        StatusProgressPanel.Visibility = Visibility.Visible;
        StatusProgressText.Text = label;
        SyncCancelTaskButton();
        if (percent is double pct)
        {
            StatusProgressBar.IsIndeterminate = false;
            StatusProgressBar.Value = Math.Clamp(pct, 0, 100);
        }
        else
        {
            StatusProgressBar.IsIndeterminate = true;
        }
    }

    internal void UpdateTaskProgress(string label, double? percent = null)
    {
        if (_activeTaskCount <= 0) return;
        StatusProgressPanel.Visibility = Visibility.Visible;
        if (_activeTaskCts.Any(c => c.IsCancellationRequested))
        {
            StatusProgressText.Text = "Cancelling...";
            return;
        }
        StatusProgressText.Text = label;
        if (percent is double pct)
        {
            StatusProgressBar.IsIndeterminate = false;
            StatusProgressBar.Value = Math.Clamp(pct, 0, 100);
        }
        else
        {
            var m = System.Text.RegularExpressions.Regex.Match(label, @"\((\d+)\s*/\s*(\d+)\)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int done) && int.TryParse(m.Groups[2].Value, out int tot) && tot > 0)
            {
                StatusProgressBar.IsIndeterminate = false;
                StatusProgressBar.Value = Math.Clamp(done * 100.0 / tot, 0, 100);
            }
            else
            {
                StatusProgressBar.IsIndeterminate = true;
            }
        }
    }

    internal void EndTaskProgress(CancellationTokenSource? cts = null)
    {
        if (cts is not null)
        {
            _activeTaskCts.Remove(cts);
            try { cts.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
        _activeTaskCount = Math.Max(0, _activeTaskCount - 1);
        SyncCancelTaskButton();
        if (_activeTaskCount == 0)
        {
            StatusProgressPanel.Visibility = Visibility.Collapsed;
            StatusProgressBar.IsIndeterminate = true;
            StatusProgressBar.Value = 0;
            Mouse.OverrideCursor = null;
        }
    }

    private void SyncCancelTaskButton()
    {
        if (StatusCancelTaskBtn is null) return;
        bool hasCancellable = _activeTaskCts.Count > 0;
        StatusCancelTaskBtn.Visibility = hasCancellable ? Visibility.Visible : Visibility.Collapsed;
        StatusCancelTaskBtn.IsEnabled = hasCancellable && _activeTaskCts.Any(c => !c.IsCancellationRequested);
    }

    private void CancelActiveTask_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTaskCts.Count == 0) return;
        StatusCancelTaskBtn.IsEnabled = false;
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
        Mouse.OverrideCursor = Cursors.Wait;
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

    private async Task<T> RunBusyAsync<T>(string label, Func<CancellationToken, Task<T>> asyncWork)
    {
        var cts = new CancellationTokenSource();
        BeginTaskProgress(label, cts: cts);
        Mouse.OverrideCursor = Cursors.AppStarting;
        try
        {
            return await asyncWork(cts.Token);
        }
        finally
        {
            EndTaskProgress(cts);
        }
    }

    private async Task RunBusyAsync(string label, Func<CancellationToken, Task> asyncWork)
    {
        var cts = new CancellationTokenSource();
        BeginTaskProgress(label, cts: cts);
        Mouse.OverrideCursor = Cursors.AppStarting;
        try
        {
            await asyncWork(cts.Token);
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
        RebuildRecentList();
        RebuildHomeQuickCards();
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

    private static PdfViewState BuildReadingRestoreState(ReadingPositionSnapshot pos, int pageCount)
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
            SearchOpen: false);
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
        RecentFilesStore.SaveReadingPosition(tab.Engine.FilePath, st.CurrentPage, st.Zoom, st.FitMode, st.LayoutMode);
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
                var dlg = new PasswordDialog(Path.GetFileName(filePath)) { Owner = this };
                if (dlg.ShowDialog() != true) return null;
                password = dlg.EnteredPassword;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Open", $"Failed to open '{filePath}'", ex);
                MessageBox.Show(this, ex.Message, "Could Not Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }

    private TabDoc? FindTabForEngine(PdfEngine? engine)
        => engine is null ? null : _tabs.FirstOrDefault(t => ReferenceEquals(t.Engine, engine));

    private static void TrimUndoStackToBudget(List<UndoEntry> stack)
    {
        while (stack.Count > MaxUndoSteps)
            stack.RemoveAt(0);
        long total = stack.Sum(e => e.Bytes.LongLength);
        while (stack.Count > 1 && total > MaxUndoTotalBytesPerTab)
        {
            total -= stack[0].Bytes.LongLength;
            stack.RemoveAt(0);
        }
    }

    internal void SyncWindowTitle()
    {
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            Title = $"{_tabs[_activeTabIndex].Engine.FileName} — KoraKagaz";
        else
            Title = "KoraKagaz";
    }

    private bool ApplyEditToView(PdfViewControl view, byte[] updatedBytes, int affectedPageIndex = -1, PdfEngine? expectedEngine = null, string? actionLabel = null)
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
                $"Warning: \"{oldEngine.FileName}\" contains {oldEngine.SignatureCount} digital signature(s).\n\nModifying a signed PDF invalidates its existing digital signature(s). Use 'Save As' (Ctrl+Shift+S) if you want to keep the original signed copy intact.",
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
            MessageBox.Show(this, $"Failed to reload edited PDF: {ex.Message}", "Edit Error", MessageBoxButton.OK, MessageBoxImage.Error);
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
            }
            bool wasModified = tab.IsModified;
            string cleanLabel = string.IsNullOrWhiteSpace(actionLabel) ? "Edit" : actionLabel.Trim();
            tab.UndoStack.Add(new UndoEntry(oldEngine.RawBytes, affectedPageIndex, tab.CurrentRevision, cleanLabel));
            TrimUndoStackToBudget(tab.UndoStack);
            tab.RedoStack.Clear();
            tab.Engine = nextEngine;
            tab.RedactSession = null;
            tab.CurrentRevision = ++tab.NextRevision;
            tab.IsModified = tab.CurrentRevision != tab.SavedRevision;
            if (_persistWindowState && SessionRecoveryStore.Enabled)
                SessionRecoveryStore.SaveDirtySnapshotAsync(tab.RecoveryId, nextEngine.FilePath, nextEngine.FileName, updatedBytes);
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

        oldEngine.Dispose();
        if (dirtyChanged) RebuildTabStrip();
        SyncToolbar();
        return true;
    }

    private void UndoOrRedo(bool isRedo)
    {
        TabDoc? tab = FindTabForEngine(_activeView.Engine);
        if (tab is null) return;

        List<UndoEntry> fromStack = isRedo ? tab.RedoStack : tab.UndoStack;
        List<UndoEntry> toStack = isRedo ? tab.UndoStack : tab.RedoStack;
        if (fromStack.Count == 0) return;

        UndoEntry entry = fromStack[^1];
        PdfEngine oldEngine = tab.Engine;
        int pageHint = entry.AffectedPageIndex;
        PdfEngine restored;
        try
        {
            restored = PdfEngine.OpenBytes(
                entry.Bytes,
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
            MessageBox.Show(this, $"Could not {(isRedo ? "redo" : "undo")}: {ex.Message}", "History Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        fromStack.RemoveAt(fromStack.Count - 1);
        toStack.Add(new UndoEntry(oldEngine.RawBytes, pageHint, tab.CurrentRevision, entry.ActionLabel));
        TrimUndoStackToBudget(toStack);

        bool wasModified = tab.IsModified;
        tab.Engine = restored;
        tab.CurrentRevision = entry.Revision;
        tab.IsModified = tab.CurrentRevision != tab.SavedRevision;
        bool dirtyChanged = wasModified != tab.IsModified;

        if (_persistWindowState)
        {
            if (tab.IsModified && SessionRecoveryStore.Enabled)
                SessionRecoveryStore.SaveDirtySnapshotAsync(tab.RecoveryId, restored.FilePath, restored.FileName, entry.Bytes);
            else
                SessionRecoveryStore.RemoveSnapshot(tab.RecoveryId);
        }

        if (ReferenceEquals(PrimaryView.Engine, oldEngine))
        {
            PrimaryView.ReloadDocumentPreservingView(restored, pageHint);
            if (_showingOrganizeGrid) OrganizeGridView.LoadDocument(restored);
        }
        if (ReferenceEquals(SplitView.Engine, oldEngine)) SplitView.ReloadDocumentPreservingView(restored, pageHint);

        oldEngine.Dispose();
        string opLabel = string.IsNullOrWhiteSpace(entry.ActionLabel) ? "Edit" : entry.ActionLabel;
        AppLogger.Action("History", isRedo ? $"Redo applied: {opLabel}" : $"Undo applied: {opLabel}");
        _activeView.ShowToast(isRedo ? $"Redid: {opLabel}" : $"Undid: {opLabel}");
        if (dirtyChanged) RebuildTabStrip();
        SyncToolbar();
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
        // Flush any in-progress inline AcroForm TextBox edit before saving so the last typed field is never dropped!
        if (ReferenceEquals(PrimaryView.Engine, engine)) PrimaryView.CommitPendingFormEdit();
        if (ReferenceEquals(SplitView.Engine, engine)) SplitView.CommitPendingFormEdit();
        if (tab is not null && !ReferenceEquals(tab.Engine, engine))
            engine = tab.Engine;

        string targetPath = engine.FilePath;
        bool isSyntheticPath = IsSyntheticOrTempPath(targetPath);
        bool chooseCustomLocation = saveAs || isSyntheticPath;

        bool lostEncryption = tab is not null && tab.WasOriginallyEncrypted && !engine.IsEncrypted;
        bool willReEncrypt = false;
        if (lostEncryption)
        {
            if (!string.IsNullOrEmpty(tab!.OriginalPassword))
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
            if (dlg.ShowDialog(this) != true) return false;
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
            byte[] bytesToSave = (engine.IsFileBackedStreaming && string.Equals(targetPath, engine.FilePath, StringComparison.OrdinalIgnoreCase))
                ? engine.DetachFileStreamForOverwrite()
                : engine.RawBytes;

            string? savedPassword = engine.OpenedPassword;
            if (willReEncrypt && tab is not null && !string.IsNullOrEmpty(tab.OriginalPassword))
            {
                uint pBits = tab.OriginalPermissions;
                bool allowPrint = (pBits & 0x0004u) != 0;
                bool allowCopy = (pBits & 0x0010u) != 0;
                bool allowModify = (pBits & 0x0008u) != 0;
                bytesToSave = PdfOperations.Protect(bytesToSave, null, tab.OriginalPassword, tab.OriginalPassword, allowPrint, allowCopy, allowModify);
                savedPassword = tab.OriginalPassword;
            }

            bool isInPlaceOverwrite = string.Equals(targetPath, engine.FilePath, StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath);
            PdfOperations.SaveAtomic(targetPath, bytesToSave, createBackup: _backupBeforeOverwrite && isInPlaceOverwrite);
            if (tab is not null)
            {
                bool pathChanged = !string.Equals(targetPath, engine.FilePath, StringComparison.OrdinalIgnoreCase);
                if (pathChanged || willReEncrypt)
                {
                    PdfEngine reopened = PdfEngine.OpenBytes(bytesToSave, targetPath, Path.GetFileName(targetPath), savedPassword);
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
                }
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
            MessageBox.Show(this, $"Could not save PDF: {ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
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
        SyncToolbar();
    }

    internal void OpenTabInSplitPane(int index)
    {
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
            RebuildRecentList();
            RebuildHomeQuickCards();
            HomePanel?.ScrollToTop();
        }
        UpdateWorkspaceVisibility();
        SyncToolbar();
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
        OrganizeGridView.Visibility = (!_showingHome && _showingOrganizeGrid) ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceGrid.Visibility = (!_showingHome && !_showingOrganizeGrid && _tabs.Count > 0) ? Visibility.Visible : Visibility.Collapsed;

        if (_homeAmbientMotionActive != _showingHome)
        {
            _homeAmbientMotionActive = _showingHome;
            MotionEffects.PulseOpacity(HomeHeroGlow, _showingHome);
            if (_showingHome)
                MotionEffects.FadeSlideIn(HomeHeroBanner, fromY: 6.0, durationMs: 180);
        }
    }

    private void HomePanel_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (HomePanel.ScrollableHeight <= 0.5) return;
        e.Handled = true;
        double step = -e.Delta * 0.32;
        double next = Math.Clamp(HomePanel.VerticalOffset + step, 0.0, HomePanel.ScrollableHeight);
        HomePanel.ScrollToVerticalOffset(next);
    }

    private void OpenPaperBtn_MouseEnter(object sender, MouseEventArgs e) => MotionEffects.AnimateOpenPaper(OpenPaperSheetTx, OpenPaperSheetRot, OpenPaperBackTx, OpenPaperBackRot, hover: true);
    private void OpenPaperBtn_MouseLeave(object sender, MouseEventArgs e) => MotionEffects.AnimateOpenPaper(OpenPaperSheetTx, OpenPaperSheetRot, OpenPaperBackTx, OpenPaperBackRot, hover: false);
    private void OpenPaperBtn_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => MotionEffects.AnimateOpenPaper(OpenPaperSheetTx, OpenPaperSheetRot, OpenPaperBackTx, OpenPaperBackRot, hover: true, pressed: true);
    private void OpenPaperBtn_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => MotionEffects.AnimateOpenPaper(OpenPaperSheetTx, OpenPaperSheetRot, OpenPaperBackTx, OpenPaperBackRot, hover: OpenPaperBtn.IsMouseOver);
    private void UpdateHomeHeroStageVisual(bool hover, bool pressed = false, bool dragActive = false)
    {
        MotionEffects.FanFolioSheets(HomeFolioBackRot, HomeFolioBackTx, HomeFolioFrontRot, HomeFolioFrontTx, HomeFolioFrontScale, fanned: hover, pressed: pressed, dragActive: dragActive);
        if (HomeHeroDropStage is null || HomeHeroActionPill is null || HomeHeroActionLabel is null) return;

        bool active = hover || dragActive || HomeHeroDropStage.IsKeyboardFocused;
        if (dragActive)
        {
            HomeHeroDropStage.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");
            HomeHeroDropStage.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
            HomeHeroActionPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");
            HomeHeroActionLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
            HomeHeroActionLabel.Text = "Drop to open in KoraKagaz";
        }
        else if (active)
        {
            HomeHeroDropStage.SetResourceReference(Border.BorderBrushProperty, HomeHeroDropStage.IsKeyboardFocused ? "KoraKagazFocusRingBrush" : "KoraKagazAccentSoftBorderBrush");
            HomeHeroDropStage.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
            HomeHeroActionPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");
            HomeHeroActionLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
            SyncHomeHeroActionText();
        }
        else
        {
            HomeHeroDropStage.BorderBrush = Brushes.Transparent;
            HomeHeroDropStage.Background = Brushes.Transparent;
            HomeHeroActionPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            HomeHeroActionLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
            SyncHomeHeroActionText();
        }
    }

    private void SyncHomeHeroActionText()
    {
        if (HomeHeroActionLabel is null || HomeHeroDropStage is null) return;
        if (!string.IsNullOrWhiteSpace(_heroLatestRecentName))
        {
            HomeHeroActionLabel.Text = $"Resume · {_heroLatestRecentName}";
            HomeHeroDropStage.ToolTip = $"Click to resume '{_heroLatestRecentName}' immediately — or drag & drop any PDF here (right-click for quick tools)";
            AutomationProperties.SetName(HomeHeroDropStage, $"Resume latest document {_heroLatestRecentName}, or drop a PDF");
        }
        else
        {
            HomeHeroActionLabel.Text = "Drop PDF or click to open";
            HomeHeroDropStage.ToolTip = "Click to open a PDF — or drag & drop any PDF here (right-click for quick tools)";
            AutomationProperties.SetName(HomeHeroDropStage, "Drop a PDF or click to open a document");
        }
    }

    private void ExecuteHomeHeroAction()
    {
        if (!string.IsNullOrWhiteSpace(_heroLatestRecentPath) && File.Exists(_heroLatestRecentPath))
        {
            OpenPdfFile(_heroLatestRecentPath);
            return;
        }
        Open_Click(this, new RoutedEventArgs());
    }

    private void HomeHeroDropStage_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed || HomeHeroDropStage.IsMouseOver)
            e.Handled = true;
    }

    private void HomeHeroQuickResume_Click(object sender, RoutedEventArgs e) => ExecuteHomeHeroAction();
    private void HomeHeroArt_MouseEnter(object sender, MouseEventArgs e) => UpdateHomeHeroStageVisual(hover: true);
    private void HomeHeroArt_MouseLeave(object sender, MouseEventArgs e) => UpdateHomeHeroStageVisual(hover: false);
    private void HomeHeroArt_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => UpdateHomeHeroStageVisual(hover: true, pressed: true);
    private void HomeHeroArt_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        UpdateHomeHeroStageVisual(hover: HomeHeroDropStage.IsMouseOver, pressed: false);
        ExecuteHomeHeroAction();
    }
    private void HomeHeroArt_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            ExecuteHomeHeroAction();
        }
    }
    private void HomeHeroArt_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateHomeHeroStageVisual(hover: true);
    private void HomeHeroArt_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateHomeHeroStageVisual(hover: HomeHeroDropStage.IsMouseOver);
    private void HomeHeroArt_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            UpdateHomeHeroStageVisual(hover: true, dragActive: true);
        }
    }
    private void HomeHeroArt_DragLeave(object sender, DragEventArgs e) => UpdateHomeHeroStageVisual(hover: false, dragActive: false);
    private void HomeHeroArt_Drop(object sender, DragEventArgs e)
    {
        UpdateHomeHeroStageVisual(hover: false, dragActive: false);
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            e.Handled = true;
            foreach (string f in files)
            {
                if (f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    OpenPdfFile(f);
            }
        }
    }

    private void RecentSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = RecentSearchBox.Text;
        RecentSearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
        RebuildRecentList(q);
    }

    private void RebuildRecentList(string? filter = null)
    {
        RecentFilesPanel.Children.Clear();
        List<RecentFileItem> allRecents = RecentFilesStore.Load();
        string q = (filter ?? RecentSearchBox?.Text ?? string.Empty).Trim();
        List<RecentFileItem> recents = string.IsNullOrEmpty(q)
            ? allRecents
            : allRecents.Where(r =>
                r.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.FolderPath.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        NoRecentText.Visibility = recents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearRecentBtn.Visibility = allRecents.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (RecentSearchHost is not null)
            RecentSearchHost.Visibility = allRecents.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        RecentFileItem? latestLive = allRecents.FirstOrDefault(r => File.Exists(r.FilePath));
        _heroLatestRecentPath = latestLive?.FilePath;
        _heroLatestRecentName = latestLive?.FileName;
        SyncHomeHeroActionText();

        Brush hoverBg = TryFindResource("KoraKagazHoverBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(30, 128, 128, 128));
        Brush fg = TryFindResource("TextFillColorPrimaryBrush") as Brush ?? Brushes.White;
        Brush dividerBrush = TryFindResource("KoraKagazDividerBrush") as Brush ?? Brushes.Transparent;

        for (int ri = 0; ri < recents.Count; ri++)
        {
            RecentFileItem item = recents[ri];
            string filePath = item.FilePath;
            if (ri > 0)
            {
                RecentFilesPanel.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(12, 1, 12, 1),
                    Background = dividerBrush,
                    IsHitTestVisible = false
                });
            }

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Color pdfRed = KoraKagazTheme.GetAccentColor(_isDark);
            var icon = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(_isDark ? (byte)36 : (byte)22, pdfRed.R, pdfRed.G, pdfRed.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(_isDark ? (byte)85 : (byte)64, pdfRed.R, pdfRed.G, pdfRed.B)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "PDF",
                    FontSize = 9,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(pdfRed),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(icon, 0);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock { Text = item.FileName, FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = fg, TextTrimming = TextTrimming.CharacterEllipsis });
            var metaTb = new TextBlock { Text = $"{item.MetaLine}  •  {item.FolderPath}", FontSize = 11.2, Opacity = 0.68, Foreground = fg, TextTrimming = TextTrimming.CharacterEllipsis };
            Typography.SetNumeralAlignment(metaTb, FontNumeralAlignment.Tabular);
            textStack.Children.Add(metaTb);
            Grid.SetColumn(textStack, 1);

            var remBtn = new Button
            {
                Content = "×",
                Focusable = true,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = fg,
                Opacity = 0.6,
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 15,
                Cursor = Cursors.Hand,
                ToolTip = "Remove from recent"
            };
            AutomationProperties.SetName(remBtn, $"Remove {item.FileName} from recent documents");
            remBtn.Click += (_, e) => { e.Handled = true; RecentFilesStore.Remove(filePath); RebuildRecentList(); };
            Grid.SetColumn(remBtn, 2);

            rowGrid.Children.Add(icon);
            rowGrid.Children.Add(textStack);
            rowGrid.Children.Add(remBtn);

            var card = new Border
            {
                Padding = new Thickness(12, 9, 8, 9),
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Focusable = true,
                ToolTip = filePath,
                Child = rowGrid
            };
            KeyboardNavigation.SetIsTabStop(card, true);
            AutomationProperties.SetName(card, $"Open {item.FileName}. {item.MetaLine}");
            card.RequestBringIntoView += (_, re) => { if (Mouse.LeftButton == MouseButtonState.Pressed || card.IsMouseOver) re.Handled = true; };
            card.MouseEnter += (_, _) => card.Background = hoverBg;
            card.MouseLeave += (_, _) => { if (!card.IsKeyboardFocused) card.Background = Brushes.Transparent; };
            card.GotKeyboardFocus += (_, _) =>
            {
                card.BorderThickness = new Thickness(1.5);
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazFocusRingBrush");
                card.Background = hoverBg;
            };
            card.LostKeyboardFocus += (_, _) =>
            {
                card.BorderThickness = new Thickness(1);
                card.BorderBrush = Brushes.Transparent;
                if (!card.IsMouseOver) card.Background = Brushes.Transparent;
            };
            void OpenRecent()
            {
                if (!File.Exists(filePath))
                {
                    MessageBox.Show(this, $"File no longer exists:\n{filePath}", "Missing File", MessageBoxButton.OK, MessageBoxImage.Warning);
                    RecentFilesStore.Remove(filePath);
                    RebuildRecentList();
                    RebuildHomeQuickCards();
                    return;
                }
                OpenPdfFile(filePath);
            }
            card.MouseLeftButtonUp += (_, _) => OpenRecent();
            card.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Space)
                {
                    e.Handled = true;
                    OpenRecent();
                }
            };

            RecentFilesPanel.Children.Add(card);
        }
    }

    private void CloseTab(int index)
    {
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

        DocumentOcrIndexService.CancelDocument(closing.ContentHash);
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
        double fallbackW = Math.Max(20.0, ComputeAdaptiveTabWidth() - 2.0);
        bool sameTabInBothPanes = _splitEnabled && _primaryTabProgressFill is not null && ReferenceEquals(_primaryTabProgressFill, _splitTabProgressFill);

        void UpdateBar(Border? fill, Border? host, PdfViewControl pane, bool isFocused, ref double lastTargetW)
        {
            if (fill is null || host is null || pane.Engine is null || pane.PageCount <= 0) return;
            fill.Opacity = isFocused ? 1.0 : 0.45;
            double hostW = host.ActualWidth > 10 ? host.ActualWidth : fallbackW;
            double frac = Math.Clamp((double)Math.Max(1, pane.CurrentPage) / pane.PageCount, 0.10, 1.0);
            double targetW = hostW * frac;
            if (Math.Abs(targetW - lastTargetW) > 0.75)
            {
                lastTargetW = targetW;
                MotionEffects.AnimateWidth(fill, targetW, durationMs: 170);
            }
        }

        if (sameTabInBothPanes)
        {
            UpdateBar(_primaryTabProgressFill, _primaryTabProgressHost, _activeView, isFocused: true, ref _lastPrimaryTabProgressW);
            _lastSplitTabProgressW = _lastPrimaryTabProgressW;
            return;
        }

        bool primaryFocused = !_splitEnabled || _activeView == PrimaryView;
        bool splitFocused = _splitEnabled && _activeView == SplitView;
        UpdateBar(_primaryTabProgressFill, _primaryTabProgressHost, PrimaryView, primaryFocused, ref _lastPrimaryTabProgressW);
        if (_splitEnabled)
            UpdateBar(_splitTabProgressFill, _splitTabProgressHost, SplitView, splitFocused, ref _lastSplitTabProgressW);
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
        double ideal = (avail / _tabs.Count) - 4.0;
        return Math.Clamp(ideal, 118.0, 224.0);
    }

    private void UpdateTabOverflowControls()
    {
        if (TabsScroller is null || TabsScrollLeftBtn is null || TabsScrollRightBtn is null || AllTabsMenuBtn is null) return;
        bool hasMulti = _tabs.Count > 1;
        bool overflows = TabsScroller.ScrollableWidth > 2.0;

        TabsScrollLeftBtn.Visibility = overflows ? Visibility.Visible : Visibility.Collapsed;
        TabsScrollRightBtn.Visibility = overflows ? Visibility.Visible : Visibility.Collapsed;
        TabsScrollLeftBtn.IsEnabled = TabsScroller.HorizontalOffset > 1.0;
        TabsScrollRightBtn.IsEnabled = TabsScroller.HorizontalOffset < TabsScroller.ScrollableWidth - 1.0;

        AllTabsMenuBtn.Visibility = hasMulti ? Visibility.Visible : Visibility.Collapsed;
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
        TabsScroller.ScrollToHorizontalOffset(Math.Max(0, TabsScroller.HorizontalOffset - Math.Max(180, TabsScroller.ViewportWidth * 0.55)));
        UpdateTabOverflowControls();
    }

    private void TabsScrollRight_Click(object sender, RoutedEventArgs e)
    {
        TabsScroller.ScrollToHorizontalOffset(Math.Min(TabsScroller.ScrollableWidth, TabsScroller.HorizontalOffset + Math.Max(180, TabsScroller.ViewportWidth * 0.55)));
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

    private void RebuildTabStrip()
    {
        TabsStrip.Children.Clear();
        _primaryTabProgressFill = null;
        _primaryTabProgressHost = null;
        _splitTabProgressFill = null;
        _splitTabProgressHost = null;
        _lastPrimaryTabProgressW = -1;
        _lastSplitTabProgressW = -1;

        Brush activeBg = TryFindResource("KoraKagazActiveTabBrush") as Brush ?? Brushes.DimGray;
        Brush hoverBg = TryFindResource("KoraKagazHoverBrush") as Brush ?? Brushes.Transparent;
        Brush sepRim = TryFindResource("KoraKagazDividerBrush") as Brush ?? Brushes.Transparent;
        Brush tabBorder = TryFindResource("KoraKagazBorderBrush") as Brush ?? sepRim;
        Brush fg = TryFindResource("TextFillColorPrimaryBrush") as Brush ?? Brushes.White;
        Brush accent = TryFindResource("KoraKagazAccentBrush") as Brush ?? Brushes.IndianRed;
        Brush accentTrack = TryFindResource("KoraKagazAccentSoftBgBrush") as Brush ?? Brushes.Transparent;
        Brush emerald = TryFindResource("KoraKagazSuccessBrush") as Brush ?? Brushes.MediumSeaGreen;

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
                Foreground = fg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal
            };

            var closeBtn = new Button
            {
                Content = "×",
                Focusable = false,
                Foreground = fg,
                Opacity = isActive ? 0.85 : 0.58,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 0, 3, 0),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 14,
                Cursor = Cursors.Hand,
                ToolTip = "Close tab (Ctrl+W or Middle-click)"
            };
            closeBtn.Click += (_, e) => { e.Handled = true; CloseTab(idx); };

            var leftCluster = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            var docIconCanv = new Canvas { Width = 24, Height = 24 };
            docIconCanv.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M6,3 H14.5 L19,7.5 V19.5 A1.5,1.5 0 0 1 17.5,21 H6.5 A1.5,1.5 0 0 1 5,19.5 V4.5 A1.5,1.5 0 0 1 6.5,3 Z M14,3 V8 H19"),
                Stroke = isActive ? accent : fg,
                Opacity = isActive ? 1.0 : 0.55,
                StrokeThickness = 1.85,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = isActive ? (TryFindResource("KoraKagazIconDuotoneFillBrush") as Brush ?? Brushes.Transparent) : Brushes.Transparent
            });
            leftCluster.Children.Add(new Viewbox { Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center, Child = docIconCanv });
            if (isDirty || isSigned)
            {
                leftCluster.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = isDirty ? accent : emerald,
                    ToolTip = isDirty ? "Unsaved edits" : "Digitally signed"
                });
            }

            var content = new DockPanel { LastChildFill = true, Margin = new Thickness(10, 6, 6, 6) };
            DockPanel.SetDock(leftCluster, Dock.Left);
            DockPanel.SetDock(closeBtn, Dock.Right);
            content.Children.Add(leftCluster);
            content.Children.Add(closeBtn);
            content.Children.Add(title);

            var tabShell = new Grid();
            tabShell.Children.Add(content);

            // Top-Edge Live Reading Progress Track on active tab(s) only — never paint a stray dash on an inactive dragged tab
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
                double innerW = Math.Max(20.0, tabWidth - 2.0);
                double initW = innerW * frac;
                bool isFocusedTab = !_splitEnabled
                    || (isPrimary && _activeView == PrimaryView)
                    || (isSplitTab && _activeView == SplitView);

                var progressFill = new Border
                {
                    Height = 2.5,
                    Width = initW,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = accent,
                    Opacity = isFocusedTab ? 1.0 : 0.45,
                    IsHitTestVisible = false
                };
                var progressTrack = new Border
                {
                    Height = 2.5,
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = accentTrack,
                    ClipToBounds = true,
                    IsHitTestVisible = false,
                    Child = progressFill
                };
                tabShell.Children.Add(progressTrack);
                if (isPrimary)
                {
                    _primaryTabProgressHost = progressTrack;
                    _primaryTabProgressFill = progressFill;
                    _lastPrimaryTabProgressW = initW;
                }
                if (isSplitTab)
                {
                    _splitTabProgressHost = progressTrack;
                    _splitTabProgressFill = progressFill;
                    _lastSplitTabProgressW = initW;
                }
            }

            var pill = new Border
            {
                Width = tabWidth,
                Margin = isActive ? new Thickness(0, 0, 3, -1) : new Thickness(0, 0, 3, 0),
                CornerRadius = new CornerRadius(4, 4, 0, 0),
                ClipToBounds = true,
                Background = isDragging ? activeBg : isActive ? activeBg : Brushes.Transparent,
                BorderBrush = isDragging ? accent : isActive ? tabBorder : sepRim,
                BorderThickness = isDragging ? new Thickness(1.2, 1.2, 1.2, 0) : isActive ? new Thickness(1, 1, 1, 0) : new Thickness(0, 0, 1, 0),
                Opacity = isDragging ? 0.92 : 1.0,
                Cursor = Cursors.Hand,
                Child = tabShell,
                ToolTip = $"{_tabs[i].Engine.FilePath}\nDrag left/right to reorder  •  Drag into workspace to split  •  Drag outside to detach  •  Middle-click to close"
            };
            if (!isActive && !isDragging)
            {
                pill.MouseEnter += (_, _) => pill.Background = hoverBg;
                pill.MouseLeave += (_, _) => pill.Background = Brushes.Transparent;
            }

            var ctx = new ContextMenu();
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

            var folderItem = new System.Windows.Controls.MenuItem { Header = "Open Containing Folder" };
            folderItem.Click += (_, _) =>
            {
                if (idx >= 0 && idx < _tabs.Count && File.Exists(_tabs[idx].Engine.FilePath))
                    try { var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false }; psi.ArgumentList.Add("/select," + _tabs[idx].Engine.FilePath); System.Diagnostics.Process.Start(psi); } catch (Exception ex) { AppLogger.Warn("Shell", "Reveal in Explorer failed", ex.Message); }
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
            pill.ContextMenu = ctx;

            // Smooth continuous tab drag: capture mouse on TabsScroller (survives live RebuildTabStrip swaps!)
            pill.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject dep && FindVisualAncestor<Button>(dep) == closeBtn)
                    return;
                _draggingTabIndex = idx;
                _tabDragStarted = false;
                _tabDragStartScreen = pill.PointToScreen(e.GetPosition(pill));
                TabsScroller.CaptureMouse();
            };

            pill.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; CloseTab(idx); } };
            TabsStrip.Children.Add(pill);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateTabOverflowControls);
    }

    private void TabsScroller_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingTabIndex < 0 || _draggingTabIndex >= _tabs.Count || e.LeftButton != MouseButtonState.Pressed)
            return;

        Point curScreen = TabsScroller.PointToScreen(e.GetPosition(TabsScroller));
        Point startWin = PointFromScreen(_tabDragStartScreen);
        Point winPt = PointFromScreen(curScreen);
        double dx = winPt.X - startWin.X;
        double dy = winPt.Y - startWin.Y;
        if (!_tabDragStarted && Math.Sqrt(dx * dx + dy * dy) < 7.0) return;
        if (!_tabDragStarted)
        {
            _tabDragStarted = true;
            RebuildTabStrip();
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
            newWin.Left = Math.Max(0, pt.X / dpi.DpiScaleX - 180);
            newWin.Top = Math.Max(0, pt.Y / dpi.DpiScaleY - 40);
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
            CloseTab(i);
        }
    }

    private void CloseTabsToRight(int keepIndex)
    {
        if (keepIndex < 0 || keepIndex >= _tabs.Count - 1) return;
        for (int i = _tabs.Count - 1; i > keepIndex; i--)
            CloseTab(i);
    }

    private void SyncToolbar()
    {
        if (!PageBox.IsKeyboardFocused)
            PageBox.Text = _activeView.PageCount > 0 ? _activeView.CurrentPage.ToString() : "0";
        PageTotalText.Text = $"/ {_activeView.PageCount}";
        ZoomText.Text = $"{Math.Round(_activeView.Zoom * 100)}%";

        TabDoc? tab = FindTabForEngine(_activeView.Engine);
        UndoBtn.IsEnabled = tab is not null && tab.UndoStack.Count > 0;
        RedoBtn.IsEnabled = tab is not null && tab.RedoStack.Count > 0;
        UndoBtn.ToolTip = tab is { UndoStack.Count: > 0 } ? $"Undo {tab.UndoStack[^1].ActionLabel} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        RedoBtn.ToolTip = tab is { RedoStack.Count: > 0 } ? $"Redo {tab.RedoStack[^1].ActionLabel} (Ctrl+Y)" : "Redo (Ctrl+Y)";
        SaveBtn.IsEnabled = _activeView.Engine is not null;
        bool isDirty = tab?.IsModified == true;
        SaveDot.Visibility = isDirty ? Visibility.Visible : Visibility.Collapsed;
        SaveBtn.Background = isDirty ? (TryFindResource("KoraKagazAccentSoftBgBrush") as Brush ?? Brushes.Transparent) : Brushes.Transparent;
        SaveBtn.BorderBrush = isDirty ? (TryFindResource("KoraKagazAccentSoftBorderBrush") as Brush ?? Brushes.Transparent) : Brushes.Transparent;

        HomeRailToggle.IsChecked = _showingHome;
        OrganizeRailToggle.IsChecked = !_showingHome && _showingOrganizeGrid;
        SplitViewToggle.IsChecked = _splitEnabled;

        bool viewerActive = !_showingHome && !_showingOrganizeGrid && _activeView.Engine is not null;
        SelectRailToggle.IsChecked = viewerActive && _activeView.ToolMode == PdfToolMode.Select;
        HandRailToggle.IsChecked = viewerActive && _activeView.ToolMode == PdfToolMode.Hand;
        EditTextRailToggle.IsChecked = viewerActive && _activeView.ToolMode == PdfToolMode.EditText;
        NoteModeToggle.IsChecked = viewerActive && _activeView.ToolMode == PdfToolMode.AddNote;
        StampModeToggle.IsChecked = viewerActive && _activeView.ToolMode == PdfToolMode.AddStamp;
        RedactModeToggle.IsChecked = viewerActive && _activeView.ToolMode == PdfToolMode.Redact;
        SyncRailGlideRibbon();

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
        ZoomInBtn.IsEnabled = hasDoc;
        FitWidthBtn.IsEnabled = hasDoc;
        FitPageBtn.IsEnabled = hasDoc;
        RotateBtn.IsEnabled = hasDoc;
        SpreadModeToggle.IsEnabled = hasDoc;
        NightPagesToggle.IsEnabled = hasDoc;
        MarkupBarToggle.IsEnabled = hasDoc;
        CommentsBarToggle.IsEnabled = hasDoc;

        SelectRailToggle.IsEnabled = hasDoc;
        HandRailToggle.IsEnabled = hasDoc;
        EditTextRailToggle.IsEnabled = hasDoc;
        HighlightRailBtn.IsEnabled = hasDoc;
        NoteModeToggle.IsEnabled = hasDoc;
        StampModeToggle.IsEnabled = hasDoc;
        InsertPhotoRailBtn.IsEnabled = hasDoc;
        OrganizeRailToggle.IsEnabled = PrimaryView.Engine is not null;
        RedactModeToggle.IsEnabled = hasDoc;
        SignRailBtn.IsEnabled = hasDoc;
        SplitViewToggle.IsEnabled = _tabs.Count > 0;

        foreach (UIElement child in ToolsSidebarPanel.Children)
        {
            if (child is Button sb && sb.Tag is bool reqDoc && reqDoc)
                sb.IsEnabled = hasDoc;
        }

        SyncTabReadingProgress();

        int sigs = _activeView.Engine?.SignatureCount ?? 0;
        SigBadgeBtn.Visibility = sigs > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (sigs > 0) SigBadgeText.Text = sigs == 1 ? "Signed" : $"{sigs} Sigs";

        StatusOcrLangText.Text = PdfOcrService.GetShortStatusBadge();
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
            StatusDocInfoText.Text = $"{panePrefix}{stEng.FileName}  •  {sizeTag} ({wMm:0} × {hMm:0} mm)  •  {szStr}  •  {stEng.PageCount} pg";
        }
        else
        {
            StatusDocInfoText.Text = "Ready — Drop PDF, Word, Excel, PPTX, MD, HTML, images, or ZIP";
        }
    }

    private bool EnsureViewerActive()
    {
        if (_activeView.Engine is null)
        {
            SyncToolbar();
            return false;
        }
        if (_showingHome || _showingOrganizeGrid)
            SetHomeVisible(false);
        return true;
    }



    private void SplitView_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs.Count == 0) { SyncToolbar(); return; }
        if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
        SetSplitEnabled(!_splitEnabled);
    }

    internal void ApplyStudioVisualTheme()
    {
        KoraKagazTheme.Apply(_isDark);
        if (ThemeSunIcon is not null) ThemeSunIcon.Visibility = _isDark ? Visibility.Visible : Visibility.Collapsed;
        if (ThemeMoonIcon is not null) ThemeMoonIcon.Visibility = _isDark ? Visibility.Collapsed : Visibility.Visible;
        if (SigBadgeIconPath is not null)
            SigBadgeIconPath.Stroke = new SolidColorBrush(_isDark ? Color.FromRgb(34, 197, 94) : Color.FromRgb(16, 138, 66));
    }


    internal void ToggleTheme()
    {
        _isDark = !_isDark;
        ApplicationThemeManager.Apply(_isDark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.Mica, false);
        ApplyStudioVisualTheme();
        RebuildTabStrip();
        UpdatePaneFocusIndicators();
        PrimaryView.RefreshThemeBrushes();
        SplitView.RefreshThemeBrushes();
        RebuildRecentList();
        RebuildHomeQuickCards();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => ToggleTheme();

    private void PageBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => PageBox.SelectAll();

    private void PageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && int.TryParse(PageBox.Text, out int page))
        {
            e.Handled = true;
            _activeView.ScrollToPage(page);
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

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            string[]? files = e.Data.GetData(DataFormats.FileDrop) as string[];
            bool supported = HasAnySupportedDropFile(files);
            e.Effects = supported ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            if (supported && !_showingHome && !_showingOrganizeGrid && _tabs.Count > 0 && WorkspaceGrid.Visibility == Visibility.Visible)
            {
                Point wsPt = e.GetPosition(WorkspaceGrid);
                double wsW = WorkspaceGrid.ActualWidth;
                if (wsW > 200 && wsPt.X >= 0 && wsPt.X <= wsW && wsPt.Y >= 0 && wsPt.Y <= WorkspaceGrid.ActualHeight)
                {
                    string firstName = Path.GetFileName(files!.First(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported));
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

    private void Window_DragLeave(object sender, DragEventArgs e) => ShowSplitDropZone(0, "");

    private void Window_Drop(object sender, DragEventArgs e)
    {
        int dropSide = _splitDropTargetSide;
        ShowSplitDropZone(0, "");
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (dropSide == 0 && _splitEnabled && SplitPaneHost.IsMouseOver)
                dropSide = 2;
            HandleUniversalFileDrop(files, dropSide);
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!s_confirmedUpdateShutdown)
        {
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

            bool isMax = WindowState == WindowState.Maximized;
            Rect b = (WindowState != WindowState.Normal && !RestoreBounds.IsEmpty)
                ? RestoreBounds
                : new Rect(Left, Top, ActualWidth, ActualHeight);
            WindowStateStore.Save(new PersistedWindowState(
                IsMaximized: isMax,
                Left: b.Left,
                Top: b.Top,
                Width: b.Width,
                Height: b.Height,
                IsDarkTheme: _isDark,
                OcrLanguage: PdfOcrService.DefaultLanguageTag,
            PageCacheBudget: PdfViewControl.PageCacheBudget,
            EnableCrashRecovery: SessionRecoveryStore.Enabled,
            DefaultSaveAsCopy: _defaultSaveAsCopy,
            StrictOfflineMode: PdfSignatureService.StrictOfflineRevocation,
            AutoCheckDependencies: DependencyUpdaterService.AutoCheckEnabled,
            LastDependencyCheckUtc: DependencyUpdaterService.LastCheckedUtc,
            OpenEachPdfInNewWindow: OpenEachPdfInNewWindow,
            ShowSidebarByDefault: PdfViewControl.ShowSidebarByDefault,
            ReducedMotion: MotionEffects.ReducedMotion,
            AutoCheckAppUpdates: AppUpdaterService.AutoCheckEnabled,
            IncludePreReleaseUpdates: AppUpdaterService.IncludePreReleases,
            SkippedAppVersion: AppUpdaterService.SkippedVersion,
            LastAppUpdateCheckUtc: AppUpdaterService.LastCheckedUtc,
            CachedUpdateFeedUrl: AppUpdaterService.GetPersistedFeedCacheState().Url,
            CachedUpdateFeedETag: AppUpdaterService.GetPersistedFeedCacheState().ETag,
            LastOpenDirectory: DialogPathMemory.LastOpenDirectory,
            LastSaveDirectory: DialogPathMemory.LastSaveDirectory,
            LastOutputDirectory: DialogPathMemory.LastOutputDirectory,
            BackupBeforeOverwrite: _backupBeforeOverwrite));
            SessionRecoveryStore.RemoveSnapshots(_tabs.Select(t => t.RecoveryId));
        }
        // Deterministically release all file-backed streams before window teardown so external apps never see a lingering lock
        DisposeAll();
    }

    private static bool IsTextInputFocused()
        => Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.PasswordBox or System.Windows.Controls.ComboBox;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys mods = Keyboard.Modifiers;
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

        if (e.Key == Key.F3)
        {
            if (EnsureViewerActive())
            {
                e.Handled = true;
                _activeView.FindNextOrPrevious(shift);
            }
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
                return;
            }

            if (_activeView.HandleEscape()) e.Handled = true;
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
                if (!shift)
                {
                    if (e.Key == Key.Down) { e.Handled = true; _activeView.ScrollViewportBy(90); return; }
                    if (e.Key == Key.Up) { e.Handled = true; _activeView.ScrollViewportBy(-90); return; }
                    if (!_activeView.CanScrollHorizontally)
                    {
                        if (e.Key == Key.Right) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage + 1); return; }
                        if (e.Key == Key.Left) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage - 1); return; }
                    }
                }
            }

            if (!ctrl && !alt)
            {
                if (e.Key == Key.PageDown) { e.Handled = true; _activeView.ScrollViewportBy(_activeView.ViewportHeightDip * 0.88); return; }
                if (e.Key == Key.PageUp) { e.Handled = true; _activeView.ScrollViewportBy(-_activeView.ViewportHeightDip * 0.88); return; }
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

        // Alt+1..8 (jump to tab N) & Alt+9 (jump to last tab)
        if (alt && !ctrl && _tabs.Count > 0)
        {
            int num = e.Key switch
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

        if (!ctrl) return;

        switch (e.Key)
        {
            case Key.OemComma:
                e.Handled = true;
                Settings_Click(this, new RoutedEventArgs());
                break;
            case Key.E:
                if (shift && !inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    EditTextMode_Click(this, new RoutedEventArgs());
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
                e.Handled = true;
                if (shift && PrimaryView.Engine is not null) SetOrganizeGridVisible(!_showingOrganizeGrid);
                else Open_Click(this, new RoutedEventArgs());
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
                if (IsActive && EnsureViewerActive())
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
                if (!inText)
                {
                    e.Handled = true;
                    if (shift) CommentsSidebar_Click(this, new RoutedEventArgs());
                    else _activeView.CopySelectionOrPage();
                }
                break;
            case Key.A:
                if (shift) { e.Handled = true; SetAiSidebarVisible(!_aiSidebarVisible); }
                else if (!inText) { e.Handled = true; _activeView.SelectAllOnCurrentPage(); }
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
                if (!inText && _activeView.Engine is not null)
                {
                    e.Handled = true;
                    if (shift) _activeView.RotateCounterClockwise();
                    else _activeView.RotateClockwise();
                }
                break;
            case Key.Left:
                if (!inText && _activeView.Engine is not null) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage - 1); }
                break;
            case Key.Right:
                if (!inText && _activeView.Engine is not null) { e.Handled = true; _activeView.ScrollToPage(_activeView.CurrentPage + 1); }
                break;
            case Key.Home:
                if (!inText && _activeView.Engine is not null) { e.Handled = true; _activeView.ScrollToPage(1); }
                break;
            case Key.End:
                if (!inText && _activeView.Engine is not null) { e.Handled = true; _activeView.ScrollToPage(_activeView.PageCount); }
                break;
            case Key.W:
            case Key.F4:
            {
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
    internal Border ToolsSidebarRef => ToolsSidebarBorder;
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
    internal string GetTabFileNameAt(int idx) => (idx >= 0 && idx < _tabs.Count) ? _tabs[idx].Engine.FileName : string.Empty;
    internal void CloseTabForAudit(int idx) => CloseTab(idx);
    internal int SplitTabIndex => _splitTabIndex;
    internal void SyncToolbarNow() => SyncToolbar();
#endif

    private ToggleButton? _lastRailActiveBtn;

    private void SyncRailGlideRibbon()
    {
        if (RailGlideRibbon is null || LeftRailTopGrid is null) return;
        ToggleButton? active = HomeRailToggle.IsChecked == true ? HomeRailToggle
            : OrganizeRailToggle.IsChecked == true ? OrganizeRailToggle
            : SelectRailToggle.IsChecked == true ? SelectRailToggle
            : HandRailToggle.IsChecked == true ? HandRailToggle
            : EditTextRailToggle.IsChecked == true ? EditTextRailToggle
            : NoteModeToggle.IsChecked == true ? NoteModeToggle
            : StampModeToggle.IsChecked == true ? StampModeToggle
            : RedactModeToggle.IsChecked == true ? RedactModeToggle
            : null;
        if (active is null)
        {
            RailGlideRibbon.Visibility = Visibility.Collapsed;
            _lastRailActiveBtn = null;
            return;
        }
        bool firstSnap = RailGlideRibbon.Visibility != Visibility.Visible || _lastRailActiveBtn is null;
        RailGlideRibbon.Visibility = Visibility.Visible;
        if (active.ActualHeight < 1 || LeftRailTopGrid.ActualHeight < 1)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, SyncRailGlideRibbon);
            return;
        }
        if (!firstSnap && ReferenceEquals(active, _lastRailActiveBtn)) return;
        _lastRailActiveBtn = active;
        try
        {
            Point pt = active.TransformToAncestor(LeftRailTopGrid).Transform(new Point(0, 0));
            double targetY = pt.Y + (active.ActualHeight - RailGlideRibbon.Height) * 0.5 - RailGlideRibbon.Margin.Top;
            MotionEffects.GlideRibbon(RailGlideRibbonTx, TranslateTransform.YProperty, targetY, durationMs: 170, instant: firstSnap);
        }
        catch (InvalidOperationException) { /* Visual disconnected during layout transition */ }
    }

    internal void DisposeAll()
    {
        _isClosed = true;
        ShutdownAiAndMcpSubsystem();
        DocumentOcrIndexService.CancelAll();
        _depAutoCheckTimer?.Stop();
        _appUpdateTimer?.Stop();
        foreach (CancellationTokenSource cts in _activeTaskCts.ToArray())
        {
            try { cts.Cancel(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
        PrimaryView.LoadDocument(null);
        SplitView.LoadDocument(null);
        foreach (TabDoc t in _tabs) t.Engine.Dispose();
        _tabs.Clear();
        _closedTabPaths.Clear();
        _activeTabIndex = -1;
        _splitTabIndex = -1;
        _splitEnabled = false;
        RebuildTabStrip();
    }
}
