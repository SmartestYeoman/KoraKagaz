using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace KoraKagaz;

public enum PdfFitMode { None, FitWidth, FitPage }

public enum PdfPageLayoutMode { Continuous, TwoPageSpread }

public enum PdfToolMode { Select, Hand, AddNote, AddStamp, Redact, CopyTable, QuickSum, EraseRegion, TableReflow, DrawInk, DrawRect, DrawLine, DrawArrow, AddTypewriter, PlaceSignature, PlaceImage, EditText }

public sealed record PdfViewState(
    double Zoom,
    PdfFitMode FitMode,
    PdfPageLayoutMode LayoutMode,
    bool NightPages,
    int RotationSteps,
    bool SidebarVisible,
    double VerticalOffset,
    double HorizontalOffset,
    int CurrentPage,
    string SearchQuery,
    bool SearchMatchCase,
    bool SearchOpen,
    double PagePart = 0); // how far the current page is scrolled, as a part of its height

public partial class PdfViewControl : UserControl
{
    private static int _pageCacheBudget = 16;
    internal const double MinZoom = 0.10;
    // Document-dependent zoom ceiling: caps virtual page side at 250,000 physical pixels so PDFium & WPF stay
    // numerically exact with bounded viewport-tile RAM (e.g. ~17,800% on A4 @ 125% DPI, ~50,000% on receipts, ~4,400% on A0).
    internal const double MaxVirtualPageSidePx = 250_000.0;
    public static bool ShowSidebarByDefault { get; set; } = true;
    public static bool HighClaritySupersampling { get; set; } = true;

    internal static double ComputeMaxZoomForPageDip(double maxBaseDip, double dpiScale)
    {
        double basePx = Math.Max(64.0, maxBaseDip * Math.Max(1.0, dpiScale));
        return Math.Clamp(MaxVirtualPageSidePx / basePx, 16.0, 640.0);
    }

    public double GetMaxZoom()
    {
        PdfEngine? eng = _engine;
        if (eng is null || eng.PageSizes.Count == 0) return 128.0;
        double maxBaseDip = 0;
        for (int i = 0; i < eng.PageSizes.Count; i++)
        {
            PdfPageSize pt = eng.PageSizes[i];
            double m = Math.Max(pt.WidthPt, pt.HeightPt) * (96.0 / 72.0);
            if (m > maxBaseDip) maxBaseDip = m;
        }
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        return ComputeMaxZoomForPageDip(maxBaseDip, Math.Max(dpi.DpiScaleX, dpi.DpiScaleY));
    }

    internal static bool TryParseZoomPercent(string? raw, double maxZoom, out double clampedZoom, out string? warning)
    {
        clampedZoom = 1.0;
        warning = null;
        string cleaned = (raw ?? string.Empty).Trim().TrimEnd('%').Trim();
        if (string.IsNullOrEmpty(cleaned) ||
            (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.CurrentCulture, out double pct) &&
             !double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out pct)) ||
            !double.IsFinite(pct) || pct <= 0)
            return false;

        double minPct = Math.Round(MinZoom * 100.0);
        double maxPct = Math.Max(minPct, Math.Floor(maxZoom * 100.0));
        if (pct > maxPct)
        {
            clampedZoom = maxPct / 100.0;
            warning = $"Maximum zoom supported for this PDF is {maxPct:N0}% — adjusted to {maxPct:N0}%";
            return true;
        }
        if (pct < minPct)
        {
            clampedZoom = minPct / 100.0;
            warning = $"Minimum zoom is {minPct:N0}% — adjusted to {minPct:N0}%";
            return true;
        }
        clampedZoom = pct / 100.0;
        return true;
    }
    internal bool PreserveSidebarOnLoad { get; set; }

    public static int PageCacheBudget
    {
        get => _pageCacheBudget;
        set => _pageCacheBudget = Math.Clamp(value, 6, 64);
    }
    private static int MaxCachedPages => _pageCacheBudget;
    private static int MaxCachedThumbs => Math.Clamp(_pageCacheBudget * 5, 30, 200);
    private static int MaxGlobalCrossTabPages => Math.Clamp(_pageCacheBudget * 2, 24, 64);
    // A finished page takes 4 to 16 MB depending on the zoom, so the number of pages alone does not limit the memory
    internal static long MaxCachedPageBytes => (HardwareProfile.Current.Tier switch { HardwareTier.Low => 96L, HardwareTier.High => 256L, _ => 160L }) << 20;
    private const double PageGap = 16.0;
    private const double PagesTopMargin = 20.0;

    // Cross-tab bounded rendered page LRU cache (enables <5ms zero-flash tab switching)
    private readonly record struct GlobalPageCacheKey(long EngineId, int PageIndex, int PxW, int PxH, int Rotation, bool NightMode, bool Supersampled);
    private readonly record struct GlobalPageCacheEntry(BitmapSource Bitmap, PageCoordMap CoordMap, double MapW, double MapH, int MapRot);
    private static readonly object s_globalCacheLock = new();
    private static readonly Dictionary<GlobalPageCacheKey, GlobalPageCacheEntry> s_globalPageCache = [];
    private static readonly LinkedList<GlobalPageCacheKey> s_globalPageLru = new();

    internal static void EvictGlobalPageCacheForEngine(long engineId)
    {
        lock (s_globalCacheLock)
        {
            if (s_globalPageCache.Count == 0) return;
            var node = s_globalPageLru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.EngineId == engineId)
                {
                    s_globalPageCache.Remove(node.Value);
                    s_globalPageLru.Remove(node);
                }
                node = next;
            }
        }
    }

    private static void ClearGlobalPageCacheAll()
    {
        lock (s_globalCacheLock)
        {
            s_globalPageCache.Clear();
            s_globalPageLru.Clear();
        }
    }

    private static long BytesOf(GlobalPageCacheKey k) => 4L * k.PxW * k.PxH;

    internal static (int Pages, long Bytes) CachedPages { get { lock (s_globalCacheLock) return (s_globalPageLru.Count, s_globalPageLru.Sum(BytesOf)); } }

    internal static void StoreGlobalPageCache(
        long engineId,
        int pageIndex,
        int pxW,
        int pxH,
        int rot,
        bool night,
        bool supersampled,
        BitmapSource bmp,
        PageCoordMap coordMap,
        double mapW,
        double mapH)
    {
        var key = new GlobalPageCacheKey(engineId, pageIndex, pxW, pxH, rot, night, supersampled);
        var entry = new GlobalPageCacheEntry(bmp, coordMap, mapW, mapH, rot);
        lock (s_globalCacheLock)
        {
            s_globalPageCache[key] = entry;
            s_globalPageLru.Remove(key);
            s_globalPageLru.AddFirst(key);
            int limit = MaxGlobalCrossTabPages;
            while (s_globalPageLru.Count > limit || (s_globalPageLru.Count > 4 && s_globalPageLru.Sum(BytesOf) > MaxCachedPageBytes))
            {
                var last = s_globalPageLru.Last!;
                s_globalPageLru.RemoveLast();
                s_globalPageCache.Remove(last.Value);
            }
        }
    }

    private static bool TryGetGlobalPageCache(
        long engineId,
        int pageIndex,
        int pxW,
        int pxH,
        int rot,
        bool night,
        bool supersampled,
        out GlobalPageCacheEntry entry,
        out bool exactMatch)
    {
        var exactKey = new GlobalPageCacheKey(engineId, pageIndex, pxW, pxH, rot, night, supersampled);
        lock (s_globalCacheLock)
        {
            if (s_globalPageCache.TryGetValue(exactKey, out entry))
            {
                s_globalPageLru.Remove(exactKey);
                s_globalPageLru.AddFirst(exactKey);
                exactMatch = true;
                return true;
            }
            // Fallback: same engine/page/rot/night at a nearby resolution for zero-flash placeholder while exact DPI renders
            foreach (var kv in s_globalPageCache)
            {
                if (kv.Key.EngineId == engineId && kv.Key.PageIndex == pageIndex && kv.Key.Rotation == rot && kv.Key.NightMode == night)
                {
                    entry = kv.Value;
                    exactMatch = false;
                    return true;
                }
            }
        }
        entry = default;
        exactMatch = false;
        return false;
    }

    private static readonly Brush PageDropBorderBrush = CreateFrozenBrush(Color.FromArgb(60, 0, 0, 0));
    private static readonly Brush SelectionFillBrush = CreateFrozenBrush(Color.FromArgb(90, 0, 120, 215));
    private static readonly Brush ActiveMatchBrush = CreateFrozenBrush(Color.FromArgb(155, 255, 138, 0));
    private static readonly Brush OtherMatchBrush = CreateFrozenBrush(Color.FromArgb(95, 255, 224, 0));
    private static readonly Brush BoxSelFillBrush = CreateFrozenBrush(Color.FromArgb(50, 0, 120, 215));
    private static readonly Brush BoxSelStrokeBrush = CreateFrozenBrush(Color.FromArgb(190, 0, 120, 215));
    private static readonly Brush NoteBadgeFillBrush = CreateFrozenBrush(Color.FromRgb(255, 224, 72));
    private static readonly Brush NoteBadgeStrokeBrush = CreateFrozenBrush(Color.FromRgb(168, 124, 0));
    private static readonly Brush PendingRedactFillBrush = CreateFrozenBrush(Color.FromArgb(65, 220, 38, 38));
    private static readonly Brush PendingRedactStrokeBrush = CreateFrozenBrush(Color.FromRgb(220, 38, 38));

    private PdfEngine? _engine;
    private double _zoom = 1.0;
    private PdfFitMode _fitMode = PdfFitMode.FitWidth;
    private PdfPageLayoutMode _layoutMode = PdfPageLayoutMode.Continuous;
    private bool _nightPages;
    private int _rotationSteps;
    private bool _sidebarVisible = true;
    private bool _isPanning;
    private Point _panStartPt;
    private double _panStartH;
    private double _panStartV;

    private readonly List<PageSlot> _slots = [];
    private readonly List<ThumbSlot> _thumbs = [];
    private readonly Stack<PageVisual> _pageVisualPool = new();
    private readonly Stack<ThumbVisual> _thumbVisualPool = new();
    private readonly HashSet<int> _realizedPages = [];
    private readonly HashSet<int> _realizedThumbs = [];
    private double[] _slotTops = [];
    private double[] _thumbTops = [];

    // Navigation Back / Forward jump history (Alt+Left / Alt+Right & Mouse XButton1/XButton2)
    private readonly record struct NavJumpPoint(int PageIndex, double VerticalOffset, double HorizontalOffset);
    private readonly List<NavJumpPoint> _navBackStack = [];
    private readonly List<NavJumpPoint> _navForwardStack = [];
    private bool _suppressNavHistory;

    // Single-click hyperlink tracking (distinguishes <4px click from text selection drag)
    private PdfPageLinkInfo? _pendingClickLink;
    private Point _pendingClickLinkPt;
    private bool _middleButtonPanning;

    // Phase 3: Non-blocking serialized async edit pipeline (reads latest engine state inside worker; drainable on Save/Undo/Close)
    private readonly SemaphoreSlim _editQueueLock = new(1, 1);
    private long _documentSessionId;
    private int _pendingEditCount;
    private Task _lastEditTask = Task.CompletedTask;
    public bool HasPendingEdits => Volatile.Read(ref _pendingEditCount) > 0;
    public Task DrainPendingEditsAsync() => _lastEditTask;

    private readonly LinkedList<int> _lruPages = new();
    private readonly HashSet<int> _renderedPages = [];
    private readonly HashSet<int> _prewarmingTextPages = [];
    private readonly LinkedList<int> _lruThumbs = new();
    private readonly HashSet<int> _renderedThumbs = [];

    private readonly DispatcherTimer _renderTimer;
    private readonly DispatcherTimer _thumbTimer;
    private readonly DispatcherTimer _resizeRefitTimer;
    private readonly DispatcherTimer _liveSearchTimer;
    private readonly DispatcherTimer _dragAutoScrollTimer;
    private readonly DispatcherTimer _scrollSettleTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _zoomCommitTimer;

    // Two-stage GPU interactive zoom state (60-144 FPS cursor-anchored preview -> single crisp PDFium commit)
    private readonly ScaleTransform _pagesZoomScale = new(1.0, 1.0);
    private readonly TranslateTransform _pagesZoomTx = new(0.0, 0.0);
    private bool _isInteractiveZooming;
    private double _interactiveBaseZoom = 1.0;
    private double _interactiveTargetZoom = 1.0;
    private Point _interactiveAnchorViewport;
    private Point _interactivePanelAnchor;
    private GlobalPageCacheKey? _inFlightRenderKey;
    private bool _isDrawingPage;
    private int _drawingPageIndex = -1;
    private long _lastDrawMs;
    private bool _scrollsDown = true;
    private CancellationTokenSource? _thumbDrawCts;

    // Velocity-accelerated smooth wheel scrolling & scroll-speed tracking
    private bool _scrollChaseActive;
    private double _lastAppliedChaseY = double.NaN;
    private double _targetScrollY;
    private Brush? _cachedAccentBrush;
    private Brush? _cachedThumbActiveBg;
    private TimeSpan _lastChaseTime;
    private long _lastWheelTickMs;
    private int _lastWheelSign;
    private double _wheelBurst;
    private long _lastScrollEventMs;
    private double _scrollVelocityDipPerSec;
    private CancellationTokenSource? _docCts;
    private CancellationTokenSource? _zoomRenderCts;
    private CancellationTokenSource? _searchCts;
    private bool _isRenderingPages;
    private bool _renderAgainRequested;
    private bool _isRenderingThumbs;
    private bool _thumbAgainRequested;

    private int _currentPage = 1;
    private int _highlightedThumbIndex = -1;

    // Search state
    private List<SearchMatch> _matches = [];
    private List<SearchMatch> _allTabMatches = [];
    private int _activeMatchIndex = -1;
    private string _lastSearchQuery = string.Empty;
    private bool _lastSearchMatchCase;
    private bool _lastSearchWholeWord;
    private bool _lastSearchRegex;
    private bool _lastSearchAllTabs;
    private bool _suppressSearchListSelection;
    private QuickSumResult? _lastQuickSum;

    /// <summary>Optional provider returning all open tabs in the host window for D9 Cross-Tab Power Search.</summary>
    public Func<IReadOnlyList<(string FilePath, string FileName, PdfEngine Engine)>>? OpenTabsSearchProvider { get; set; }

    /// <summary>Raised when the user clicks a search result belonging to a different open tab.</summary>
    public event Action<string, SearchMatch>? CrossTabSearchMatchRequested;
    public event Action? ExternalChangeReloadRequested;
    public event Action? ExternalChangeKeepMineRequested;

    // Smooth cross-page character-stream selection (+ Alt+drag box selection)
    private bool _isDraggingSelection;
    private bool _dragMoved;
    private bool _boxSelectMode;
    private int _boxPageIndex = -1;
    private Point _boxStartPt;
    private Point _dragStartViewportPt;
    private Point _lastDragViewportPt;
    private int _anchorPage = -1;
    private (PdfEngine In, int Page, int Char)? _clicked; // the letter of the last click, where Shift+Click begins
    private int _anchorChar = -1;
    private int _activePage = -1;
    private int _activeChar = -1;
    private readonly HashSet<int> _pagesWithSelection = [];
    private string _selectedText = string.Empty;

    // Annotation, markup & comments state
    private enum AnnotDragMode { None, Move, ResizeTL, ResizeTR, ResizeBL, ResizeBR, ResizeL, ResizeR, ResizeT, ResizeB }

    // Phase 4: Smart Precision Area Eraser state (adjustable red box + green Protect Zones + auto table-border detector)
    private int _erasePageIndex = -1;
    private PdfRect? _stagedEraseRect;
    private readonly List<PdfRect> _eraseProtectZones = [];
    private int _selectedEraseProtectIndex = -1; // -1 = main erase box; >=0 = selected protect zone
    private bool _eraseAutoProtectBorders = true;
    private bool _eraseDrawingProtectZone;
    private PdfOperations.SmartErasePlan? _eraseCachedPlan;
    private AnnotDragMode _eraseDragMode = AnnotDragMode.None;
    private int _eraseDragTargetIndex = -1; // -1 = main erase box; >=0 = protect zone
    private Point _eraseDragStartDip;
    private Rect _eraseOrigDipRect;
    private Rect _eraseLiveDipRect;
    private bool _eraseDragMoved;

    // Phase 5: Table Row/Column Reflow state
    private DetectedTableGrid? _detectedTableGrid;
    private bool _tableReflowSelectColumns;
    private int _selectedTableRowIndex = -1;
    private int _selectedTableColIndex = -1;

    private PdfToolMode _toolMode = PdfToolMode.Select;
    private StampConfig _activeStamp = new("APPROVED", Color.FromRgb(22, 140, 68), IncludeDate: true);
    private List<PdfAnnotInfo> _annotations = [];
    private List<StickyNoteInfo> _stickyNotes = [];
    private List<PdfFormFieldInfo> _formFields = [];
    private List<SignatureVerificationResult> _verifiedSignatures = [];
    private List<UnsignedSigFieldInfo> _unsignedSigFields = [];
    private readonly DispatcherTimer _dscHoverTimer;
    private string? _hoveredSigKey;
    private SignatureVerificationResult? _pendingHoverSig;
    private string? _hoveredUnsignedSigKey;
    private UnsignedSigFieldInfo? _pendingHoverUnsignedSig;
    private PageSlot? _pendingHoverSlot;
    private XfaFormInfo? _xfaForm;
    private bool _highlightFormFields = true;
    private UIElement? _activeFormEditor;
    private int _activeFormEditorPage = -1;
    private PdfFormFieldInfo? _activeFormField;
    private bool _isCommittingFormEdit;
    private bool _isApplyingRedactions;
    private readonly List<RedactionRegion> _pendingRedactions = [];
    private readonly Dictionary<int, List<PdfPageLinkInfo>> _pageLinksCache = [];
    private PdfPageLinkInfo? _hoveredLink;
    private int _hoveredLinkPage = -1;
    private string? _hoveredLinkKey;

    private Color _markupColor = Color.FromRgb(229, 57, 53);
    private float _markupStrokeWidth = 2.5f;
    private bool _markupBarVisible;
    private bool _commentsSidebarVisible;

    private bool _isDrawingMarkup;
    private int _drawPageIndex = -1;
    private Point _drawStartDip;
    private Point _drawEndDip;
    private readonly List<Point> _inkDipPoints = [];

    private PdfAnnotInfo? _selectedAnnot;
    private AnnotDragMode _annotDragMode = AnnotDragMode.None;
    private int _annotDragPageIndex = -1;
    private Point _annotDragStartDip;
    private Rect _annotOrigDipRect;
    private Rect _annotLiveDipRect;
    private bool _annotDragMoved;

    // Interactive live previews (pending redactions, DSC placement, stamp ghost)
    private int _selectedPendingRedactIndex = -1;
    private AnnotDragMode _redactDragMode = AnnotDragMode.None;
    private int _redactDragPageIndex = -1;
    private Point _redactDragStartDip;
    private Rect _redactOrigDipRect;
    private Rect _redactLiveDipRect;
    private bool _redactDragMoved;

    private SignatureOptions? _pendingSigOpts;
    private int _pendingSigPageIndex = -1;
    private PdfRect _pendingSigRect;
    private AnnotDragMode _sigDragMode = AnnotDragMode.None;
    private Point _sigDragStartDip;
    private Rect _sigOrigDipRect;
    private Rect _sigLiveDipRect;
    private bool _sigDragMoved;

    private int _stampGhostPageIndex = -1;
    private Point _stampGhostDip;

    // Interactive Custom Image Import & Placement state
    private BitmapSource? _pendingImageOriginal;
    private ImageEditConfig? _pendingImageConfig;
    private BitmapSource? _pendingImageRaw;
    private BitmapSource? _pendingImagePreview;
    private string _pendingImageLabel = "Custom Image";
    private int _pendingImagePageIndex = -1;
    private PdfRect _pendingImageRect;
    private double _pendingImageOpacity = 1.0;
    private AnnotDragMode _imgDragMode = AnnotDragMode.None;
    private Point _imgDragStartDip;
    private Rect _imgOrigDipRect;
    private Rect _imgLiveDipRect;
    private bool _imgDragMoved;

    private int _dragThumbFrom = -1;
    private int _dragThumbTarget = -1;
    private Point _thumbMouseDownPt;
    private bool _thumbDragging;

    public event Action? StateChanged;
    public event Action<byte[], int, string>? DocumentEdited;
    public event Action<int>? InsertPagesRequested;
    public event Action<int>? ExtractPagesRequested;
    public event Action<SignatureOptions>? SignaturePlacementConfirmed;
    public event Action<SignatureOptions>? EditSignatureOptionsRequested;
    public event Action<int>? SignatureClicked;
    public event Action? PreferenceChanged;
    public event Action<UnsignedSigFieldInfo>? UnsignedSignatureClicked;
    public event Action? ManageBookmarksRequested;
    public event Action? ImageInsertRequested;
    public event Action? ScannedOcrRequested;
    public event Action? ScannedRedactRequested;
    public event Action? EditStagedRedactionsRequested;
    public event Action? AddLinkFromSelectionRequested;

    public PdfEngine? Engine => _engine;
    public PdfToolMode ToolMode => _toolMode;
    public StampConfig ActiveStamp => _activeStamp;
    public int CurrentPage => _currentPage;
    public int PageCount => _engine?.PageCount ?? 0;
    public double Zoom => _isInteractiveZooming ? _interactiveTargetZoom : _zoom;
    public PdfFitMode FitMode => _fitMode;
    public PdfPageLayoutMode LayoutMode => _layoutMode;
    public bool NightPages => _nightPages;
    public bool SidebarVisible => _sidebarVisible;
    public bool MarkupBarOpen => _markupBarVisible;
    public bool CommentsSidebarOpen => _commentsSidebarVisible;
    public int AnnotationCount => _annotations.Count;
    internal int RotationSteps => _rotationSteps;
    internal int LivePageVisualCount => PagesPanel.Children.Count;
    internal int LiveThumbVisualCount => ThumbPanel.Children.Count;
    internal bool IsSelectionActionBarVisible => SelectionActionBar.Visibility == Visibility.Visible;
    public int FormFieldCount => _formFields.Count;
    public void RefreshSignatureOverlaysAsync() { if (_engine is not null && _engine.SignatureCount > 0) _ = LoadSignatureOverlaysAsync(_engine, _docCts?.Token ?? CancellationToken.None); }

#if INCLUDE_QA_TOOLS
    internal bool IsSearchBarVisible => SearchBar.Visibility == Visibility.Visible;
    internal bool IsAnnotActionBarVisible => AnnotActionBar.Visibility == Visibility.Visible;
    internal bool IsRedactBannerVisible => RedactBanner.Visibility == Visibility.Visible;
    internal bool IsSigBannerVisible => SignatureBanner.Visibility == Visibility.Visible;
    internal bool IsImageBannerVisible => ImageBanner.Visibility == Visibility.Visible;
    internal bool IsFormBannerVisible => FormBanner.Visibility == Visibility.Visible;
    internal bool IsXfaBannerVisible => XfaBanner.Visibility == Visibility.Visible;
    internal int XfaFieldCount => _xfaForm?.Fields.Count ?? 0;
    internal int VerifiedSignatureOverlayCount => _verifiedSignatures.Count(s => s.PageIndex >= 0 && s.VisibleRect is not null);

    internal async Task WaitForSignatureOverlaysAsync()
    {
        PdfEngine? eng = _engine;
        if (eng is null || eng.SignatureCount == 0) return;
        if (_verifiedSignatures.Count == 0)
        {
            await LoadSignatureOverlaysAsync(eng, _docCts?.Token ?? CancellationToken.None);
        }
    }

    internal bool IsBookmarksTabActive => BookmarksTabBtn.IsChecked == true;
    internal Color ActiveMarkupColor => _markupColor;
    internal float ActiveMarkupStrokeWidth => _markupStrokeWidth;
    internal double PendingImageOpacityValue => _pendingImageOpacity;
    internal int PendingRedactionCount => _pendingRedactions.Count;
    internal string CurrentSearchCountText => SearchCountText.Text;
    internal PdfAnnotInfo? SelectedAnnotation => _selectedAnnot;

    /// <summary>Whether every page on the screen shows its final picture.</summary>
    internal bool OnScreenPageIsWhite => GetVisiblePageIndices(0.0).Any(i => !_slots[i].IsRealized || (_slots[i].Image.Source is null && _slots[i].HighResImage.Source is null));

    internal bool OnScreenPagesSharp => _slots.Count > 0 && GetVisiblePageIndices(0.0).All(_renderedPages.Contains);

    internal bool SelectFirstWordForAudit()
    {
        if (_engine is null || _slots.Count == 0) return false;
        PageTextLayout layout = _engine.GetTextLayout(0);
        if (layout.CharCount < 6) return false;
        _anchorPage = 0; _anchorChar = 0;
        _activePage = 0; _activeChar = Math.Min(18, layout.CharCount - 1);
        _selectedText = ExtractSelectedText();
        _pagesWithSelection.Clear();
        _pagesWithSelection.Add(0);
        RedrawAllSelectionOverlays();
        PositionSelectionActionBar();
        return HasCharSelection();
    }

    internal bool SelectFirstAnnotForAudit()
    {
        if (_annotations.Count == 0) return false;
        SelectAnnotation(_annotations[0]);
        return _selectedAnnot is not null;
    }
#endif

    public PdfViewControl()
    {
        InitializeComponent();
        SearchPrevBtn.OnlyWhen(() => _matches.Count > 0);
        SearchNextBtn.OnlyWhen(() => _matches.Count > 0);
        foreach (Button b in SidebarPageButtons.Children)
            if (b.Content is ContentPresenter { Tag: string icon })
                b.Content = AtelierIcons.Create(icon, 14, "KoraKagazInk2Brush");

        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        _renderTimer.Tick += (_, _) => { _renderTimer.Stop(); _ = PumpVisiblePagesAsync(); };

        _thumbTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _thumbTimer.Tick += (_, _) => { _thumbTimer.Stop(); _ = PumpVisibleThumbsAsync(); };

        _resizeRefitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _resizeRefitTimer.Tick += (_, _) => { _resizeRefitTimer.Stop(); ApplyActiveFitMode(); };

        _liveSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _liveSearchTimer.Tick += (_, _) => { _liveSearchTimer.Stop(); _ = RunSearchAsync(jumpToFirst: true); };

        _dragAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(28) };
        _dragAutoScrollTimer.Tick += (_, _) => TickDragAutoScroll();

        _scrollSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(85) };
        _scrollSettleTimer.Tick += (_, _) =>
        {
            _scrollSettleTimer.Stop();
            _scrollVelocityDipPerSec = 0;
            // Snap settled scroll offsets onto exact physical pixels so 1:1 NearestNeighbor bitmaps never land on fractional pixels.
            if (!_isPanning && !_isDraggingSelection && !_scrollChaseActive && Mouse.LeftButton != MouseButtonState.Pressed)
            {
                DpiScale sDpi = VisualTreeHelper.GetDpi(this);
                double curV = PageScroller.VerticalOffset;
                double snapV = Math.Clamp(SnapToDevicePixel(curV, sDpi.DpiScaleY), 0.0, PageScroller.ScrollableHeight);
                if (Math.Abs(snapV - curV) > 0.01)
                    PageScroller.ScrollToVerticalOffset(snapV);
                double curH = PageScroller.HorizontalOffset;
                double snapH = Math.Clamp(SnapToDevicePixel(curH, sDpi.DpiScaleX), 0.0, PageScroller.ScrollableWidth);
                if (Math.Abs(snapH - curH) > 0.01)
                    PageScroller.ScrollToHorizontalOffset(snapH);
            }
            SchedulePageRender();
            ScheduleThumbRender();
            PrewarmCurrentPageTextAsync();
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.3) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); SelectionToast.Visibility = Visibility.Collapsed; };

        _zoomCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _zoomCommitTimer.Tick += (_, _) => CommitInteractiveZoom();

        var zoomGroup = new TransformGroup();
        zoomGroup.Children.Add(_pagesZoomScale);
        zoomGroup.Children.Add(_pagesZoomTx);
        PagesPanel.RenderTransform = zoomGroup;

        _dscHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _dscHoverTimer.Tick += (_, _) =>
        {
            _dscHoverTimer.Stop();
            if (_pendingHoverSig is not null && _pendingHoverSlot is not null)
                ShowDscHoverTipAnchored(_pendingHoverSig, _pendingHoverSlot);
            else if (_pendingHoverUnsignedSig is not null && _pendingHoverSlot is not null)
                ShowUnsignedDscHoverTipAnchored(_pendingHoverUnsignedSig, _pendingHoverSlot);
        };

        PagesPanel.ContextMenu = BuildPageContextMenu();
        PagesPanel.MouseLeftButtonDown += PagesPanel_MouseLeftButtonDown;
        PagesPanel.MouseMove += PagesPanel_MouseMove;
        PagesPanel.MouseLeftButtonUp += PagesPanel_MouseLeftButtonUp;
        PagesPanel.MouseDown += PagesPanel_MouseDown;
        PagesPanel.MouseUp += PagesPanel_MouseUp;
        PagesPanel.MouseLeave += (_, _) => { ClearStampGhost(); ClearHoveredLink(); HideDscHoverTip(); };
        PagesPanel.LostMouseCapture += (_, _) => { if (Hands.Mouse is null) CancelActiveDrag(); }; // a click of the real mouse does not disturb a test
        PreviewMouseDown += PdfViewControl_PreviewMouseDown;
        IsVisibleChanged += (_, _) => { if (!IsVisible) { ClearHoveredLink(); HideDscHoverTip(); } };
        PageScroller.MouseLeftButtonDown += (_, _) => { if (!_isDraggingSelection) ClearSelection(); };
        Unloaded += (_, _) => ResetPendingWork();
        ThumbPanel.MouseMove += ThumbPanel_MouseMove;
        ThumbPanel.MouseLeftButtonUp += ThumbPanel_MouseLeftButtonUp;
        ThumbPanel.LostMouseCapture += (_, _) =>
        {
            if (_dragThumbFrom >= 0)
            {
                _dragThumbFrom = -1;
                _dragThumbTarget = -1;
                _thumbDragging = false;
                ThumbDropIndicator.Visibility = Visibility.Collapsed;
            }
        };
        SidebarTabSwitcherGrid.SizeChanged += (_, _) => SyncSidebarTabGlideRibbon(instant: true);
        BookmarkTree.PreviewMouseLeftButtonUp += BookmarkTree_PreviewMouseLeftButtonUp;
    }

    public PdfViewState CaptureState() => new(
        _zoom,
        _fitMode,
        _layoutMode,
        _nightPages,
        _rotationSteps,
        _sidebarVisible,
        PageScroller.VerticalOffset,
        PageScroller.HorizontalOffset,
        _currentPage,
        SearchInput.Text,
        MatchCaseToggle.IsChecked == true,
        SearchBar.Visibility == Visibility.Visible,
        _currentPage <= _slots.Count && _slots[_currentPage - 1].Height > 0 ? (PageScroller.VerticalOffset - _slotTops[_currentPage - 1]) / _slots[_currentPage - 1].Height : 0);

    // The saved scroll position is put back a moment after loading. A jump asked for in between must win over it.
    private bool _restorePending;
    private (int Page, double Offset)? _jumpDuringRestore;

    public void LoadDocument(PdfEngine? engine, PdfViewState? restoreState = null, bool skipRefitOnRestore = false)
    {
        Interlocked.Increment(ref _documentSessionId);
        _restorePending = engine is not null;
        _jumpDuringRestore = null;
        ResetPendingWork();
        _engine = engine;
        _fitMode = restoreState?.FitMode ?? PdfFitMode.None;
        _layoutMode = restoreState?.LayoutMode ?? PdfPageLayoutMode.Continuous;
        _nightPages = restoreState?.NightPages ?? false;
        _zoom = restoreState is not null ? Math.Clamp(restoreState.Zoom, MinZoom, GetMaxZoom()) : 1.0;
        _rotationSteps = restoreState is not null ? ((restoreState.RotationSteps % 4) + 4) % 4 : 0;
        _currentPage = restoreState is not null && engine is not null
            ? Math.Clamp(restoreState.CurrentPage, 1, Math.Max(1, engine.PageCount))
            : 1;
        _highlightedThumbIndex = -1;

        ClearSelection();
        ClearPendingRedactions();
        ClearStagedSmartErase(redraw: false);
        ClearDetectedTableReflow(redraw: false);
        CancelSignaturePlacement(resetToolMode: false);
        CancelImagePlacement(resetToolMode: false);
        if (_toolMode is PdfToolMode.PlaceSignature or PdfToolMode.PlaceImage) SetToolMode(PdfToolMode.Select); // there is nothing left to place
        ClearStampGhost();
        _matches.Clear();
        _activeMatchIndex = -1;
        _lastSearchQuery = string.Empty;
        _lastSearchMatchCase = false;
        SearchCountText.Text = "0 / 0";

        RecycleAllVisuals();
        PagesPanel.Children.Clear();
        ThumbPanel.Children.Clear();
        _slots.Clear();
        _thumbs.Clear();
        _slotTops = [];
        _thumbTops = [];
        _navBackStack.Clear();
        _navForwardStack.Clear();
        SyncBackNavPill();
        _pendingClickLink = null;
        _lruPages.Clear();
        _renderedPages.Clear();
        _prewarmingTextPages.Clear();
        _lruThumbs.Clear();
        _renderedThumbs.Clear();

        if (!PreserveSidebarOnLoad)
        {
            if (restoreState is not null)
                SetSidebarVisible(restoreState.SidebarVisible, refitAfter: false);
            else if (engine is not null)
                SetSidebarVisible(ShowSidebarByDefault, refitAfter: false);
        }

        ClearSelectedAnnotation();
        CloseActiveFormEditor(commit: false);
        ExternalChangeBanner.Visibility = Visibility.Collapsed;
        if (_engine is null)
        {
            _annotations.Clear();
            _stickyNotes.Clear();
            _formFields.Clear();
            _verifiedSignatures.Clear();
            _unsignedSigFields.Clear();
            _xfaForm = null;
            UpdateFormBanner();
            UpdateAttachmentsBar();
            UpdateXfaBanner();
            RebuildCommentsSidebar();
            SearchBar.Visibility = Visibility.Collapsed;
            SearchResultsPanel.Visibility = Visibility.Collapsed;
            EditTextBanner.Visibility = Visibility.Collapsed;
            CopyTableBanner.Visibility = Visibility.Collapsed;
            QuickSumBanner.Visibility = Visibility.Collapsed;
            EraseRegionBanner.Visibility = Visibility.Collapsed;
            if (TableReflowBanner is not null) TableReflowBanner.Visibility = Visibility.Collapsed;
            QuickSumPill.Visibility = Visibility.Collapsed;
            BookmarkTree.ItemsSource = null;
            StateChanged?.Invoke();
            return;
        }

        _docCts?.Cancel();
        _docCts?.Dispose();
        _docCts = new CancellationTokenSource();
        BuildPageSlots();
        BuildThumbSlots();
        _pageLinksCache.Clear();
        ClearHoveredLink();
        HideDscHoverTip();

        // Instant cached metadata restoration on tab switches (avoids redundant PDFium re-parsing & DSC checks!)
        if (_engine.HasCachedMetadata)
        {
            List<BookmarkItem> cachedBm = _engine.CachedBookmarks ?? [];
            BookmarkTree.ItemsSource = cachedBm;
            NoBookmarksText.Visibility = cachedBm.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _formFields = _engine.CachedFormFields ?? [];
            _xfaForm = _engine.CachedXfaForm;
            UpdateFormBanner();
            UpdateAttachmentsBar();
            UpdateXfaBanner();
        }
        else
        {
            BookmarkTree.ItemsSource = null;
            NoBookmarksText.Visibility = Visibility.Visible;
            _formFields = [];
            _xfaForm = null;
            UpdateFormBanner();
            UpdateAttachmentsBar();
            UpdateXfaBanner();
            _ = LoadDocumentMetadataAsync(_engine, _docCts.Token);
        }

        if (_engine.CachedAnnotations is List<PdfAnnotInfo> cachedAnnots)
        {
            _annotations = cachedAnnots;
            _stickyNotes = cachedAnnots
                .Where(a => a.Kind == PdfAnnotKind.StickyNote)
                .Select(a => new StickyNoteInfo(a.PageIndex, a.AnnotIndex, a.Rect, a.Author, a.Contents))
                .ToList();
            RebuildCommentsSidebar();
        }
        else
        {
            _annotations = [];
            _stickyNotes = [];
            RebuildCommentsSidebar();
            _ = LoadStickyNotesAsync(_engine, _docCts.Token);
        }

        if (_engine.CachedVerifiedSignatures is List<SignatureVerificationResult> cachedSigs)
        {
            _verifiedSignatures = cachedSigs;
            UpdateSignedBar();
        }
        else
        {
            _verifiedSignatures = [];
            UpdateSignedBar();
            if (_engine.SignatureCount > 0)
                _ = LoadSignatureOverlaysAsync(_engine, _docCts.Token);
        }

        if (_engine.HasCachedUnsignedSigFields)
        {
            _unsignedSigFields = _engine.CachedUnsignedSigFields ?? [];
            if (_unsignedSigFields.Count > 0) UpdateFormBanner();
 UpdateAttachmentsBar();
        }
        else
        {
            _unsignedSigFields = [];
            if (_engine.HasInteractiveForm || _engine.HasXfaForm || _engine.SignatureCount > 0)
                _ = LoadUnsignedSignatureFieldsAsync(_engine, _docCts.Token);
        }

        HighlightActiveThumb(_currentPage - 1, scrollSidebar: false);

        if (restoreState is not null)
        {
            SearchInput.Text = restoreState.SearchQuery;
            MatchCaseToggle.IsChecked = restoreState.SearchMatchCase;
            SearchBar.Visibility = restoreState.SearchOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            SearchBar.Visibility = Visibility.Collapsed;
            SearchInput.Text = string.Empty;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_engine != engine) return;
            _restorePending = false;
            var jump = _jumpDuringRestore;
            _jumpDuringRestore = null;
            if (restoreState is not null)
            {
                PagesPanel.UpdateLayout();
                if (!skipRefitOnRestore && _fitMode != PdfFitMode.None)
                    ApplyActiveFitMode();
                if (restoreState.VerticalOffset < 0)
                {
                    // Reading Continuity restore: jump directly to saved page number cleanly
                    int page = Math.Clamp(restoreState.CurrentPage, 1, Math.Max(1, _slots.Count));
                    ScrollToPage(page);
                    if (restoreState.PagePart != 0 && _slots.Count > 0)
                    {
                        PageScroller.ScrollToVerticalOffset(Math.Max(0, _slotTops[page - 1] + restoreState.PagePart * _slots[page - 1].Height));
                        RealizeVisiblePages();
                    }
                    CenterViewportHorizontally();
                }
                else
                {
                    PageScroller.ScrollToVerticalOffset(restoreState.VerticalOffset);
                    PageScroller.ScrollToHorizontalOffset(restoreState.HorizontalOffset);
                    UpdateCurrentPageFromScroll();
                    ScrollThumbIntoView(_currentPage - 1);
                }
                if (restoreState.SearchOpen && !string.IsNullOrWhiteSpace(restoreState.SearchQuery))
                    _ = RunSearchAsync(jumpToFirst: false);
            }
            else
            {
                FitDefaultOpenSize();
                PageScroller.ScrollToVerticalOffset(0);
                CenterViewportHorizontally();
                UpdateCurrentPageFromScroll();
            }
            if (jump is { } to) ScrollToPage(to.Page, to.Offset, recordHistory: false);
            RealizeVisiblePages();
            // Hydrate cached frames synchronously so tab switches paint instantaneously with zero white flash
            DpiScale loadDpi = VisualTreeHelper.GetDpi(this);
            bool anyNeedsRender = false;
            foreach (int visIdx in GetVisiblePageIndices(120.0))
            {
                if (visIdx >= 0 && visIdx < _slots.Count && _slots[visIdx].IsRealized)
                {
                    if (!TryHydrateSlotFromGlobalCache(_slots[visIdx], engine, loadDpi))
                        anyNeedsRender = true;
                }
            }
            if (anyNeedsRender)
            {
                _renderTimer.Stop();
                _ = PumpVisiblePagesAsync();
            }
            else
            {
                SchedulePageRender();
            }
            ScheduleThumbRender();
        });

        StateChanged?.Invoke();
    }

    public void ReloadDocumentPreservingView(PdfEngine updatedEngine, int affectedPageIndex = -1, int? jumpToOneBasedPage = null)
    {
        // Fast path: same page count & dimensions (Highlight, Note, Stamp, Delete Annot, Undo/Redo of annotations).
        // Swaps engine in place without tearing down UI slots or shifting scroll position!
        if (_engine is not null &&
            jumpToOneBasedPage is null &&
            updatedEngine.PageCount == _slots.Count &&
            PageSizesMatch(_engine.PageSizes, updatedEngine.PageSizes))
        {
            _engine = updatedEngine;
            ClearSelection();
            _prewarmingTextPages.Clear();

            // Fast incremental annotation refresh: read only the 1 edited page directly off the open PDFium handle (<1ms)
            if (affectedPageIndex >= 0 && affectedPageIndex < _slots.Count)
            {
                List<PdfAnnotInfo> pageAnnots = updatedEngine.ReadPageAnnotations(affectedPageIndex);
                _annotations.RemoveAll(a => a.PageIndex == affectedPageIndex);
                _annotations.AddRange(pageAnnots);
                _annotations.Sort((a, b) => a.PageIndex != b.PageIndex ? a.PageIndex.CompareTo(b.PageIndex) : a.AnnotIndex.CompareTo(b.AnnotIndex));
            }
            else
            {
                _annotations = updatedEngine.ReadAllAnnotations();
            }

            _stickyNotes = _annotations
                .Where(a => a.Kind == PdfAnnotKind.StickyNote)
                .Select(a => new StickyNoteInfo(a.PageIndex, a.AnnotIndex, a.Rect, a.Author, a.Contents))
                .ToList();
            _formFields = updatedEngine.HasInteractiveForm ? updatedEngine.ReadFormFields() : [];
            // The box somebody is typing in stays, if its field is as it was: saving the field before must not take the words away
            if (_activeFormField is { } editing)
            {
                PdfFormFieldInfo? now = _formFields.Find(f => f.PageIndex == editing.PageIndex && f.AnnotIndex == editing.AnnotIndex);
                if (now is null || now.Name != editing.Name || now.Kind != editing.Kind || now.Value != editing.Value || now.Rect != editing.Rect) CloseActiveFormEditor(commit: false);
            }
            if (affectedPageIndex >= 0) _pageLinksCache.Remove(affectedPageIndex);
            else _pageLinksCache.Clear();
            ClearHoveredLink();
            _verifiedSignatures = [];
            UpdateSignedBar();
            HideDscHoverTip();
            _xfaForm = updatedEngine.HasXfaForm ? PdfXfaService.ParseXfaFromEngine(updatedEngine) : null;
            UpdateFormBanner();
            UpdateAttachmentsBar();
            UpdateXfaBanner();
            if (updatedEngine.SignatureCount > 0 && _docCts is not null)
                _ = LoadSignatureOverlaysAsync(updatedEngine, _docCts.Token);
            ClearSelectedAnnotation();
            if (_commentsSidebarVisible) RebuildCommentsSidebar();
            else CommentsCountText.Text = $"({_annotations.Count})";
            LoadBookmarks();

            if (affectedPageIndex >= 0 && affectedPageIndex < _slots.Count)
            {
                InvalidateSinglePageCache(affectedPageIndex);
                RedrawAnnotOverlayForPage(affectedPageIndex);
                RedrawSearchOverlayForPage(affectedPageIndex);
            }
            else
            {
                // Double-buffered invalidation: keep current bitmaps visible until updated frames swap in (zero white flash!)
                ClearRenderedPages(blankBitmaps: false);
                ClearRenderedThumbs(blankBitmaps: false);
                RedrawAllAnnotOverlays();
                RedrawAllSearchOverlays();
            }

            if (SearchBar.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(SearchInput.Text))
                _ = RunSearchAsync(jumpToFirst: false);

            // Skip the 30ms scroll-debounce timer so edits & Undo/Redo paint on the very next frame
            _renderTimer.Stop();
            _ = PumpVisiblePagesAsync();
            _ = PrewarmPageTextAsync(affectedPageIndex >= 0 ? affectedPageIndex : _currentPage - 1);
            ScheduleThumbRender();
            StateChanged?.Invoke();
            return;
        }

        // Structural edit path (Reorder, Rotate, Delete, Insert): rebuild slots but preserve exact zoom & scroll offset.
        PdfViewState state = CaptureState();
        double thumbOffset = ThumbScroller.VerticalOffset;
        if (jumpToOneBasedPage is int targetPage)
            state = state with { CurrentPage = Math.Clamp(targetPage, 1, Math.Max(1, updatedEngine.PageCount)) };

        LoadDocument(updatedEngine, state, skipRefitOnRestore: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (jumpToOneBasedPage is int tp)
                ScrollToPage(tp);
            else
                ThumbScroller.ScrollToVerticalOffset(thumbOffset);
        });
    }

    private static bool PageSizesMatch(IReadOnlyList<PdfPageSize> a, IReadOnlyList<PdfPageSize> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (Math.Abs(a[i].WidthPt - b[i].WidthPt) > 0.5 || Math.Abs(a[i].HeightPt - b[i].HeightPt) > 0.5)
                return false;
        }
        return true;
    }

    private void InvalidateSinglePageCache(int pageIdx)
    {
        if (pageIdx < 0 || pageIdx >= _slots.Count) return;
        _renderedPages.Remove(pageIdx);
        _lruPages.Remove(pageIdx);
        PageSlot s = _slots[pageIdx];
        s.HasBackingBitmap = false;
        s.HighResCropDip = Rect.Empty;
        s.HighResZoom = 0;
        if (s.IsRealized)
            s.HighResImage.Source = null;
        if (pageIdx < _thumbs.Count)
        {
            _renderedThumbs.Remove(pageIdx);
            _lruThumbs.Remove(pageIdx);
        }
    }

    private void ClearRenderedThumbs(bool blankBitmaps = false)
    {
        if (blankBitmaps)
        {
            foreach (int idx in _renderedThumbs)
            {
                if (idx >= 0 && idx < _thumbs.Count && _thumbs[idx].IsRealized)
                    _thumbs[idx].Image.Source = null;
            }
        }
        _renderedThumbs.Clear();
        _lruThumbs.Clear();
    }

    public void SetLayoutMode(PdfPageLayoutMode mode)
    {
        if (_layoutMode == mode) return;
        _layoutMode = mode;
        if (_engine is null) { StateChanged?.Invoke(); return; }

        int anchorPage = _currentPage;
        CloseActiveFormEditor(commit: true);
        HideSelectionActionBar();
        ClearRenderedPages();
        RebuildPageContainerLayout();
        if (_fitMode == PdfFitMode.FitPage) FitPage();
        else FitDefaultOpenSize();
        ScrollToPage(anchorPage);
        RedrawAllSelectionOverlays();
        RedrawAllSearchOverlays();
        RedrawAllAnnotOverlays();
        SchedulePageRender();
        AppLogger.Action("View", $"Layout mode -> {mode}");
        StateChanged?.Invoke();
    }

    public void SetNightPages(bool enabled)
    {
        if (_nightPages == enabled) return;
        _nightPages = enabled;
        if (_engine is null) { StateChanged?.Invoke(); return; }
        ClearRenderedPages();
        SchedulePageRender();
        AppLogger.Action("View", $"Night pages -> {enabled}");
        StateChanged?.Invoke();
    }

    internal async Task ForceRenderVisibleNowAsync()
    {
        if (_engine is null) return;
        _renderTimer.Stop();
        _thumbTimer.Stop();
        await PumpVisiblePagesAsync();
        await PumpVisibleThumbsAsync();
    }

#if INCLUDE_QA_TOOLS
    internal async Task RunAuditSearchAsync(string query)
    {
        if (_engine is null) return;
        SearchBar.Visibility = Visibility.Visible;
        SearchInput.Text = query;
        await RunSearchAsync(jumpToFirst: true);
        await ForceRenderVisibleNowAsync();
    }

    internal void ShowAuditSelectionOverlayAndToast()
    {
        if (_engine is null || _slots.Count == 0) return;
        PageSlot slot = _slots[Math.Clamp(_currentPage - 1, 0, _slots.Count - 1)];
        PageTextLayout layout = _engine.GetTextLayout(slot.PageIndex);
        if (layout.CharCount >= 24)
        {
            _anchorPage = slot.PageIndex;
            _activePage = slot.PageIndex;
            _anchorChar = 0;
            _activeChar = Math.Min(layout.CharCount - 1, 42);
            _selectedText = _engine.GetTextRange(slot.PageIndex, 0, _activeChar + 1);
            RedrawAllSelectionOverlays();
            PositionSelectionActionBar();
            ShowToast($"Selected {_selectedText.Length} characters — Ctrl+C to copy or pick a colour to mark it");
        }
    }

    internal void ShowAuditPendingRedactions()
    {
        if (_engine is null || _slots.Count == 0) return;
        SetToolMode(PdfToolMode.Redact);
        _pendingRedactions.Clear();
        _pendingRedactions.Add(new RedactionRegion(0, new PdfRect(42, 754, 210, 738), "Manual"));
        _pendingRedactions.Add(new RedactionRegion(0, new PdfRect(230, 754, 415, 738), "Manual"));
        UpdateRedactBanner();
        RedrawAnnotOverlayForPage(0);
    }
#endif

    public void SetToolMode(PdfToolMode mode, StampConfig? stamp = null)
    {
        if (mode != PdfToolMode.AddStamp) ClearStampGhost();
        if (mode != PdfToolMode.PlaceSignature && _pendingSigOpts is not null)
            CancelSignaturePlacement(resetToolMode: false);
        if (mode != PdfToolMode.PlaceImage && _pendingImageRaw is not null)
            CancelImagePlacement(resetToolMode: false);
        if (mode != PdfToolMode.Redact && _selectedPendingRedactIndex >= 0)
        {
            int prevP = _selectedPendingRedactIndex < _pendingRedactions.Count ? _pendingRedactions[_selectedPendingRedactIndex].PageIndex : -1;
            _selectedPendingRedactIndex = -1;
            UpdateRedactBanner();
            if (prevP >= 0 && prevP < _slots.Count) RedrawAnnotOverlayForPage(prevP);
        }

        if (mode != PdfToolMode.EraseRegion && _stagedEraseRect is not null)
            ClearStagedSmartErase(redraw: true);
        if (mode != PdfToolMode.TableReflow && _detectedTableGrid is not null)
            ClearDetectedTableReflow(redraw: true);

        _toolMode = mode;
        if (stamp is not null) _activeStamp = stamp;
        if (mode == PdfToolMode.Redact && _engine is not null)
            DocumentOcrIndexService.SchedulePreIndex(_engine, Math.Max(0, _currentPage - 1), forcePriority: true);
        UpdateRedactBanner();
        if (EditTextBanner is not null) EditTextBanner.Visibility = mode == PdfToolMode.EditText ? Visibility.Visible : Visibility.Collapsed;
        if (CopyTableBanner is not null) CopyTableBanner.Visibility = mode == PdfToolMode.CopyTable ? Visibility.Visible : Visibility.Collapsed;
        if (QuickSumBanner is not null) QuickSumBanner.Visibility = mode == PdfToolMode.QuickSum ? Visibility.Visible : Visibility.Collapsed;
        if (EraseRegionBanner is not null) EraseRegionBanner.Visibility = mode == PdfToolMode.EraseRegion ? Visibility.Visible : Visibility.Collapsed;
        if (TableReflowBanner is not null) TableReflowBanner.Visibility = mode == PdfToolMode.TableReflow ? Visibility.Visible : Visibility.Collapsed;
        if (mode == PdfToolMode.EraseRegion) UpdateEraseRegionBanner();
        if (mode == PdfToolMode.TableReflow) UpdateTableReflowBanner();
        if (mode != PdfToolMode.QuickSum && QuickSumPill is not null) QuickSumPill.Visibility = Visibility.Collapsed;
        if (IsDrawingTool(mode))
            SetMarkupBarVisible(true);

        if (mode != PdfToolMode.Select)
        {
            ClearSelection();
            ClearSelectedAnnotation();
            PagesPanel.Cursor = mode == PdfToolMode.Hand ? Cursors.Hand : Cursors.Cross;
            if (mode != PdfToolMode.Hand && mode != PdfToolMode.PlaceSignature && mode != PdfToolMode.PlaceImage)
            {
                ShowToast(mode switch
                {
                    PdfToolMode.AddNote => "Click anywhere on a page to place a Sticky Note (Esc to exit)",
                    PdfToolMode.Redact => "Click a redaction box to move/resize/delete, or drag to add more (Esc to exit)",
                    PdfToolMode.CopyTable => "Drag a box around any table to copy formatted cells for Word & Excel (Esc to exit)",
                    PdfToolMode.QuickSum => "Drag a box over any column of numbers for instant Count, Sum, Avg, Min & Max (Esc to exit)",
                    PdfToolMode.EraseRegion => "Drag to stage erase zone — resize edges, add green Protect Areas, or press Enter to apply (Esc to exit)",
                    PdfToolMode.TableReflow => "Drag a box around any table, click a row or column, and press Enter to delete & reflow seamlessly",
                    PdfToolMode.DrawInk => "Drag to draw freehand ink stroke (Esc to exit)",
                    PdfToolMode.DrawRect => "Drag to draw a rectangle box (Esc to exit)",
                    PdfToolMode.DrawLine => "Drag to draw a straight line (Esc to exit)",
                    PdfToolMode.DrawArrow => "Drag to draw an arrow callout (Esc to exit)",
                    PdfToolMode.AddTypewriter => "Click or drag a box to insert Typewriter text (Esc to exit)",
                    PdfToolMode.EditText => "Click any text on the page to edit or delete inline (Esc to exit)",
                    _ => $"Move cursor to preview & click to place \"{_activeStamp.Text}\" stamp (Esc to exit)"
                });
            }
            else
            {
                HideToast();
            }
        }
        else
        {
            PagesPanel.Cursor = Cursors.Arrow;
            HideToast();
        }
        SyncMarkupBarState();
        StateChanged?.Invoke();
    }

    private static bool IsDrawingTool(PdfToolMode m)
        => m is PdfToolMode.DrawInk or PdfToolMode.DrawRect or PdfToolMode.DrawLine or PdfToolMode.DrawArrow or PdfToolMode.AddTypewriter;


    private void SyncBackNavPill()
    {
        if (BackNavPill is null || BackNavPillText is null) return;
        if (_engine is not null && _navBackStack.Count > 0)
        {
            int backPg = _navBackStack[^1].PageIndex + 1;
            BackNavPillText.Text = $"← Back to Page {backPg}";
            bool wasHidden = BackNavPill.Visibility != Visibility.Visible;
            BackNavPill.Visibility = Visibility.Visible;
            if (wasHidden) MotionEffects.PopDownPill(BackNavPill);
        }
        else
        {
            BackNavPill.Visibility = Visibility.Collapsed;
        }
    }

    private void BackNavPill_Click(object sender, RoutedEventArgs e) => NavigateBack();

    public void SetMarkupBarVisible(bool visible)
    {
        if (_markupBarVisible == visible) return;
        _markupBarVisible = visible;
        MarkupBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible) MotionEffects.PopUpDock(MarkupBar);
        if (!visible && IsDrawingTool(_toolMode))
            SetToolMode(PdfToolMode.Select);
        SyncMarkupBarState();
        StateChanged?.Invoke();
    }

    public void SetCommentsSidebarVisible(bool visible)
    {
        if (_commentsSidebarVisible == visible) return;
        _commentsSidebarVisible = visible;
        CommentsSidebarBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        CommentsCol.Width = visible ? new GridLength(248) : new GridLength(0);
        if (visible) RebuildCommentsSidebar();
        if (_selectedAnnot is PdfAnnotInfo sel)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (_selectedAnnot == sel) PositionAnnotActionBar(sel); });
        StateChanged?.Invoke();
    }

    private void SyncMarkupBarState()
    {
        MarkupInkToggle.IsChecked = _toolMode == PdfToolMode.DrawInk;
        MarkupRectToggle.IsChecked = _toolMode == PdfToolMode.DrawRect;
        MarkupLineToggle.IsChecked = _toolMode == PdfToolMode.DrawLine;
        MarkupArrowToggle.IsChecked = _toolMode == PdfToolMode.DrawArrow;
        MarkupTextToggle.IsChecked = _toolMode == PdfToolMode.AddTypewriter;
        if (MarkupEraseToggle is not null) MarkupEraseToggle.IsChecked = _toolMode == PdfToolMode.EraseRegion;

        WidthThinToggle.IsChecked = _markupStrokeWidth <= 1.8f;
        WidthMedToggle.IsChecked = _markupStrokeWidth > 1.8f && _markupStrokeWidth < 3.4f;
        WidthBoldToggle.IsChecked = _markupStrokeWidth >= 3.4f;

        Brush? accent = TryFindResource("AccentFillColorDefaultBrush") as Brush;
        void MarkSwatch(Button btn, Color c) => btn.BorderThickness = _markupColor == c ? new Thickness(1.5) : new Thickness(0);
        SwatchRedBtn.BorderBrush = accent;
        SwatchBlueBtn.BorderBrush = accent;
        SwatchGreenBtn.BorderBrush = accent;
        SwatchOrangeBtn.BorderBrush = accent;
        SwatchBlackBtn.BorderBrush = accent;
        MarkSwatch(SwatchRedBtn, Color.FromRgb(229, 57, 53));
        MarkSwatch(SwatchBlueBtn, Color.FromRgb(30, 136, 229));
        MarkSwatch(SwatchGreenBtn, Color.FromRgb(30, 142, 78));
        MarkSwatch(SwatchOrangeBtn, Color.FromRgb(230, 126, 34));
        MarkSwatch(SwatchBlackBtn, Color.FromRgb(26, 26, 26));
    }

    /// <summary>
    /// Serialized non-blocking async PDF edit queue:
    /// 1. Executes mutations off the UI thread (Task.Run) so 50-150 MB PDFs never freeze interactive markup.
    /// 2. Reads the LATEST _engine.RawBytes inside the serialized queue slot (never captures stale click-time bytes),
    ///    guaranteeing rapid sequential clicks preserve 100% of edits without overwriting earlier clicks.
    /// 3. Guards against tab switch / document reload via _documentSessionId and supports synchronous drain on Save/Undo/Close.
    /// </summary>
    internal Task EnqueuePdfEditAsync(
        Func<byte[], string?, byte[]> transform,
        int affectedPageIndex,
        string actionLabel,
        string errorTitle,
        Action? onSuccessUi = null,
        bool showErrorDialog = true)
    {
        if (_engine is null) return Task.CompletedTask;
        long expectedSession = Volatile.Read(ref _documentSessionId);
        Interlocked.Increment(ref _pendingEditCount);

        Task runTask = RunQueuedEditAsync(expectedSession, transform, affectedPageIndex, actionLabel, errorTitle, onSuccessUi, showErrorDialog);
        _lastEditTask = runTask;
        return runTask;
    }

    /// <summary>Where a mark goes once the changes that are still on their way are done.</summary>
    private sealed class MarkGoal(PdfAnnotInfo mark, PdfRect to, long session)
    {
        internal PdfAnnotInfo Mark => mark;
        internal long Session => session;
        internal PdfRect To { get { lock (this) return _to; } set { lock (this) _to = value; } }
        internal bool Waits { get => _waits; set => _waits = value; }
        private PdfRect _to = to;
        private volatile bool _waits;
    }
    private MarkGoal? _markGoal;

    /// <summary>
    /// Changes a mark on a page. The file knows marks by number only, and a change that is still on its way can shift the numbers:
    /// so the mark is looked for again when its turn comes. Otherwise deleting two notes quickly would delete the wrong second one.
    /// </summary>
    private Task EnqueueMarkEditAsync(PdfAnnotInfo mark, Func<byte[], string?, int, byte[]> transform, int affectedPageIndex, string actionLabel, string errorTitle,
        Action? onSuccessUi = null, bool showErrorDialog = true)
    {
        bool others = _pendingEditCount > 0;
        return EnqueuePdfEditAsync((bytes, pwd) => transform(bytes, pwd, others ? NumberNow(bytes, pwd, mark) : mark.AnnotIndex), affectedPageIndex, actionLabel, errorTitle, onSuccessUi, showErrorDialog);
    }

    /// <exception cref="OperationCanceledException">The change before this one took the mark away.</exception>
    internal static int NumberNow(byte[] pdf, string? password, PdfAnnotInfo mark)
    {
        static double Apart(PdfRect a, PdfRect b) => Math.Abs(a.Left - b.Left) + Math.Abs(a.Top - b.Top) + Math.Abs(a.Right - b.Right) + Math.Abs(a.Bottom - b.Bottom);
        List<PdfAnnotInfo> there = [.. PdfOperations.ReadAllAnnotations(pdf, password).Where(a => a.PageIndex == mark.PageIndex && a.Kind == mark.Kind)];
        return (there.Where(a => Apart(a.Rect, mark.Rect) < 1).OrderByDescending(a => a.Contents == mark.Contents).ThenBy(a => Math.Abs(a.AnnotIndex - mark.AnnotIndex)).FirstOrDefault()
            ?? there.Find(a => a.AnnotIndex == mark.AnnotIndex && a.Contents == mark.Contents)
            ?? throw new OperationCanceledException()).AnnotIndex;
    }

    private async Task RunQueuedEditAsync(
        long expectedSession,
        Func<byte[], string?, byte[]> transform,
        int affectedPageIndex,
        string actionLabel,
        string errorTitle,
        Action? onSuccessUi,
        bool showErrorDialog)
    {
        await _editQueueLock.WaitAsync();
        try
        {
            if (Volatile.Read(ref _documentSessionId) != expectedSession || _engine is null)
                return;

            PdfEngine liveEngine = _engine;
            byte[] updated = await Task.Run(() =>
            {
                byte[] latestBytes = liveEngine.RawBytes;
                string? latestPwd = liveEngine.OpenedPassword;
                return transform(latestBytes, latestPwd);
            });

            if (Volatile.Read(ref _documentSessionId) != expectedSession || !ReferenceEquals(_engine, liveEngine))
                return;

            if (updated.Length > 0 && !ReferenceEquals(updated, liveEngine.RawBytes))
            {
                DocumentEdited?.Invoke(updated, affectedPageIndex, actionLabel);
                onSuccessUi?.Invoke();
            }
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex)
        {
            AppLogger.Error("EditQueue", $"{errorTitle} ({actionLabel}) failed", ex);
            if (showErrorDialog)
                MessageBox.Show($"This did not work, the document is as it was: {ex.Plain()}", errorTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Interlocked.Decrement(ref _pendingEditCount);
            _editQueueLock.Release();
        }
    }

    public void HighlightSelection(Color color) => AddTextMarkupSelection(PdfAnnotKind.Highlight, color);

    public void AddTextMarkupSelection(PdfAnnotKind kind, Color color)
    {
        if (_engine is null || !HasCharSelection())
        {
            ShowToast($"Select text on the page first to {kind.ToString().ToLowerInvariant()}");
            return;
        }

        (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
        string snippet = _selectedText.Length > 140 ? _selectedText[..140] : _selectedText;
        var pageBands = new List<(int PageIndex, List<PdfRect> Bands)>();

        for (int p = sp; p <= ep; p++)
        {
            PageTextLayout layout = _engine.GetTextLayout(p);
            if (layout.CharCount <= 0) continue;
            int from = (p == sp) ? sc : 0;
            int to = (p == ep) ? ec : layout.CharCount - 1;
            if (to < from) continue;

            List<PdfRect> bands = layout.BuildMergedSelectionRects(from, to);
            if (bands.Count > 0)
                pageBands.Add((p, bands));
        }

        if (pageBands.Count == 0) return;
        ClearSelection();
        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) =>
            {
                byte[] working = latestBytes;
                foreach (var (pIdx, bands) in pageBands)
                    working = PdfOperations.AddTextMarkup(working, latestPwd, pIdx, bands, kind, color, snippet);
                return working;
            },
            sp == ep ? sp : -1,
            $"{kind} added",
            "Markup Error",
            onSuccessUi: () => ShowToast($"{kind} added — Ctrl+S to save"));
    }

    public void RotatePagePermanent(int zeroBasedPageIndex, int deltaDegrees)
    {
        if (_engine is null || zeroBasedPageIndex < 0 || zeroBasedPageIndex >= _engine.PageCount) return;
        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) => PdfOperations.RotatePage(latestBytes, latestPwd, zeroBasedPageIndex, deltaDegrees),
            -1,
            $"Rotated page {zeroBasedPageIndex + 1}",
            "Rotate Page");
    }

    public void DeletePagePermanent(int zeroBasedPageIndex)
    {
        if (_engine is null || zeroBasedPageIndex < 0 || zeroBasedPageIndex >= _engine.PageCount) return;
        if (_engine.PageCount <= 1)
        {
            ShowToast("Cannot delete the last remaining page");
            return;
        }
        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) => PdfOperations.DeletePage(latestBytes, latestPwd, zeroBasedPageIndex),
            -1,
            $"Deleted page {zeroBasedPageIndex + 1}",
            "Delete Page");
    }

    public void RefreshThemeBrushes()
    {
        _cachedAccentBrush = null;
        _cachedThumbActiveBg = null;
        int prev = _highlightedThumbIndex;
        _highlightedThumbIndex = -1;
        if (prev >= 0 && prev < _thumbs.Count)
            HighlightActiveThumb(prev, scrollSidebar: false);
    }

    public void SetSidebarVisible(bool visible, bool refitAfter = true)
    {
        _sidebarVisible = visible;
        SidebarBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarCol.Width = visible ? new GridLength(226) : new GridLength(0);

        if (visible && _engine is not null)
        {
            ScrollThumbIntoView(_currentPage - 1);
            ScheduleThumbRender();
        }
        if (refitAfter && _engine is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (_engine is null) return;
                if (_fitMode != PdfFitMode.None)
                {
                    ApplyActiveFitMode();
                }
                else if (visible)
                {
                    // If opening the sidebar squeezed the viewport narrower than the page, shrink cleanly to fit
                    double vw = GetEffectiveViewportWidth();
                    (double bw, _) = GetSpreadBaseDipSize(_currentPage - 1);
                    if (vw >= 120 && bw * _zoom > vw + 4.0)
                        SetZoom(vw / bw, mode: PdfFitMode.FitWidth);
                }
            });
        }
        StateChanged?.Invoke();
    }

    public void InvalidateRenderedPagesForClarityChange()
    {
        ClearGlobalPageCacheAll();
        if (_engine is null) return;
        ClearRenderedPages(blankBitmaps: false);
        _renderTimer.Stop();
        _ = PumpVisiblePagesAsync();
    }

    private void BeginOrUpdateInteractiveZoom(double newTargetZoom, Point anchorInViewport)
    {
        if (_engine is null || _slots.Count == 0) return;
        double clamped = Math.Clamp(newTargetZoom, MinZoom, GetMaxZoom());
        if (!_isInteractiveZooming)
        {
            if (Math.Abs(clamped - _zoom) < 0.005) return;
            StopScrollChase();
            _renderTimer.Stop();
            CloseActiveFormEditor(commit: true);
            HideSelectionActionBar();
            _interactiveBaseZoom = _zoom;
            _interactiveAnchorViewport = anchorInViewport;
            try
            {
                _interactivePanelAnchor = PageScroller.TranslatePoint(anchorInViewport, PagesPanel);
            }
            catch
            {
                // Panel not in the visual tree yet: compute the anchor from scroll offsets.
                _interactivePanelAnchor = new Point(
                    PageScroller.HorizontalOffset + anchorInViewport.X,
                    PageScroller.VerticalOffset + anchorInViewport.Y);
            }
            foreach (int idx in _realizedPages)
            {
                if (idx >= 0 && idx < _slots.Count && _slots[idx].IsRealized)
                {
                    if (_slots[idx].Image.Source is not null)
                        RenderOptions.SetBitmapScalingMode(_slots[idx].Image, BitmapScalingMode.HighQuality);
                    if (_slots[idx].HighResImage.Source is not null)
                        RenderOptions.SetBitmapScalingMode(_slots[idx].HighResImage, BitmapScalingMode.HighQuality);
                }
            }
            _isInteractiveZooming = true;
        }

        _interactiveTargetZoom = clamped;
        _fitMode = PdfFitMode.None;
        double scale = Math.Clamp(_interactiveTargetZoom / Math.Max(0.05, _interactiveBaseZoom), 0.15, 8.0);
        // Progressive mid-gesture sharpen: rebase when stretched >50% so long continuous pinches stay crisp like Acrobat.
        if (scale >= 1.50 || scale <= 0.67)
        {
            CommitInteractiveZoom();
            return;
        }
        _pagesZoomScale.ScaleX = scale;
        _pagesZoomScale.ScaleY = scale;
        _pagesZoomTx.X = _interactivePanelAnchor.X * (1.0 - scale);
        _pagesZoomTx.Y = _interactivePanelAnchor.Y * (1.0 - scale);

        _zoomCommitTimer.Stop();
        _zoomCommitTimer.Start();
        StateChanged?.Invoke();
    }

    private void CommitInteractiveZoom()
    {
        if (!_isInteractiveZooming) return;
        _zoomCommitTimer.Stop();
        double target = _interactiveTargetZoom;
        Point anchor = _interactiveAnchorViewport;
        ResetInteractiveZoomTransform();
        SetZoom(target, anchor, PdfFitMode.None);
    }

    private void ResetInteractiveZoomTransform()
    {
        _zoomCommitTimer.Stop();
        _isInteractiveZooming = false;
        _pagesZoomScale.ScaleX = 1.0;
        _pagesZoomScale.ScaleY = 1.0;
        _pagesZoomTx.X = 0.0;
        _pagesZoomTx.Y = 0.0;
    }

    internal static double ComputeAnchoredScrollOffset(
        double anchorInViewport,
        double viewportSize,
        double panelSize,
        double marginStart,
        double marginEnd,
        double slotOffsetInPanel,
        double slotSize,
        double anchorFracInSlot,
        double scrollableSize,
        bool centerWhenSmaller)
    {
        double totalExtent = panelSize + marginStart + marginEnd;
        double origin = (centerWhenSmaller && viewportSize > totalExtent)
            ? (viewportSize - panelSize) * 0.5
            : marginStart;
        double docPos = origin + slotOffsetInPanel + 1.0 + anchorFracInSlot * slotSize;
        return Math.Clamp(docPos - anchorInViewport, 0.0, Math.Max(0.0, scrollableSize));
    }

    private int FindNearestSlotIndexForPanelY(double panelY)
    {
        if (_slots.Count == 0) return 0;
        double topY = panelY + PagesTopMargin;
        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_slotTops[mid] <= topY) lo = mid;
            else hi = mid - 1;
        }
        return Math.Clamp(lo, 0, _slots.Count - 1);
    }

    public void SetZoom(double newZoom, Point? anchorInViewport = null, PdfFitMode mode = PdfFitMode.None)
    {
        if (_isInteractiveZooming)
            ResetInteractiveZoomTransform();
        if (_engine is null || _slots.Count == 0) return;
        CloseActiveFormEditor(commit: true);
        _fitMode = mode;
        double clamped = Math.Clamp(newZoom, MinZoom, GetMaxZoom());
        if (Math.Abs(clamped - _zoom) < 0.005)
        {
            DpiScale sameDpi = VisualTreeHelper.GetDpi(this);
            foreach (int idx in _realizedPages)
            {
                if (idx >= 0 && idx < _slots.Count && _slots[idx].IsRealized)
                {
                    PageSlot s = _slots[idx];
                    if (s.Image.Source is BitmapSource b)
                    {
                        int fw = Math.Max(32, (int)Math.Round(s.Width * sameDpi.DpiScaleX));
                        int fh = Math.Max(32, (int)Math.Round(s.Height * sameDpi.DpiScaleY));
                        RenderOptions.SetBitmapScalingMode(s.Image, ChooseCrispScalingMode(b, fw, fh));
                    }
                    if (s.HighResImage.Source is not null && Math.Abs(s.HighResZoom - _zoom) < 0.001)
                        RenderOptions.SetBitmapScalingMode(s.HighResImage, BitmapScalingMode.NearestNeighbor);
                }
            }
            StateChanged?.Invoke();
            return;
        }

        double viewW = PageScroller.ViewportWidth;
        double viewH = PageScroller.ViewportHeight;
        double ax = anchorInViewport?.X ?? viewW / 2.0;
        double ay = anchorInViewport?.Y ?? viewH / 2.0;
        bool wasAtTop = PageScroller.VerticalOffset < 2.0 && anchorInViewport is null;

        // Capture exact page-local anchor BEFORE resizing slots so centering margins & inter-page gaps never cause jump/drift.
        Point panelPt;
        try
        {
            panelPt = PageScroller.TranslatePoint(new Point(ax, ay), PagesPanel);
        }
        catch
        {
            // Panel not in the visual tree yet: compute the anchor from scroll offsets.
            double oldOriginX = viewW > (PagesPanel.Width + PagesPanel.Margin.Left + PagesPanel.Margin.Right)
                ? (viewW - PagesPanel.Width) * 0.5
                : PagesPanel.Margin.Left;
            panelPt = new Point(
                PageScroller.HorizontalOffset + ax - oldOriginX,
                PageScroller.VerticalOffset + ay - PagesPanel.Margin.Top);
        }
        int anchorIdx = FindNearestSlotIndexForPanelY(panelPt.Y);
        PageSlot anchorSlot = _slots[anchorIdx];
        double anchorFracX = anchorSlot.Width > 1.0 ? (panelPt.X - (anchorSlot.Left + 1.0)) / anchorSlot.Width : 0.5;
        double anchorFracY = anchorSlot.Height > 1.0 ? (panelPt.Y - (anchorSlot.Top + 1.0)) / anchorSlot.Height : 0.0;

        StopScrollChase();
        CancelZoomRenderCts();
        _zoom = clamped;
        HideSelectionActionBar();

        // Smooth Fant scaling on stale bitmaps during zoom transitions; keep rescaled HighResImage until fresh tile arrives.
        foreach (int idx in _realizedPages)
        {
            if (idx >= 0 && idx < _slots.Count && _slots[idx].IsRealized)
            {
                PageSlot s = _slots[idx];
                if (s.Image.Source is not null)
                    RenderOptions.SetBitmapScalingMode(s.Image, BitmapScalingMode.HighQuality);
                s.HighResCropDip = Rect.Empty;
                s.HasBackingBitmap = false;
            }
        }

        UpdateSlotSizes(preserveHighResPlaceholder: true);
        ClearRenderedPages();
        PagesPanel.UpdateLayout();
        PageScroller.UpdateLayout();

        DpiScale zDpi = VisualTreeHelper.GetDpi(this);
        double newViewW = PageScroller.ViewportWidth > 1.0 ? PageScroller.ViewportWidth : viewW;
        double newViewH = PageScroller.ViewportHeight > 1.0 ? PageScroller.ViewportHeight : viewH;
        double newY = wasAtTop
            ? 0.0
            : SnapToDevicePixel(
                ComputeAnchoredScrollOffset(
                    ay, newViewH, PagesPanel.Height,
                    PagesPanel.Margin.Top, PagesPanel.Margin.Bottom,
                    anchorSlot.Top, anchorSlot.Height, anchorFracY,
                    PageScroller.ScrollableHeight, centerWhenSmaller: false),
                zDpi.DpiScaleY);
        PageScroller.ScrollToVerticalOffset(newY);
        if (mode != PdfFitMode.None || wasAtTop)
            CenterViewportHorizontally();
        else
        {
            double newX = SnapToDevicePixel(
                ComputeAnchoredScrollOffset(
                    ax, newViewW, PagesPanel.Width,
                    PagesPanel.Margin.Left, PagesPanel.Margin.Right,
                    anchorSlot.Left, anchorSlot.Width, anchorFracX,
                    PageScroller.ScrollableWidth, centerWhenSmaller: true),
                zDpi.DpiScaleX);
            PageScroller.ScrollToHorizontalOffset(newX);
        }

        // Flush WPF's deferred scroll offsets synchronously so RealizeVisiblePages, PumpVisiblePagesAsync,
        // and any immediate follow-up pinch see exact post-zoom VerticalOffset/HorizontalOffset (zero teleport or off-screen waste).
        PageScroller.UpdateLayout();

        RealizeVisiblePages();
        if (_pagesWithSelection.Count > 0) RedrawAllSelectionOverlays();
        if (_matches.Count > 0) RedrawAllSearchOverlays();
        RedrawAllAnnotOverlays(); // also carries the frames of a picture, signature, erase area or table that is being placed
        UpdateCurrentPageFromScroll();
        if (_selectedAnnot is PdfAnnotInfo selZ)
            PositionAnnotActionBar(selZ);
        _renderTimer.Stop();
        _ = PumpVisiblePagesAsync();
        StateChanged?.Invoke();
    }

    private CancellationToken ResetZoomRenderToken()
    {
        CancelZoomRenderCts();
        _zoomRenderCts = _docCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(_docCts.Token)
            : new CancellationTokenSource();
        return _zoomRenderCts.Token;
    }

    private void CancelZoomRenderCts()
    {
        if (_zoomRenderCts is null) return;
        try { _zoomRenderCts.Cancel(); } catch (Exception) { /* Best-effort zoom render cancel */ }
        try { _zoomRenderCts.Dispose(); } catch (Exception) { /* Best-effort zoom render dispose */ }
        _zoomRenderCts = null;
    }

    /// <summary>Comfortable default open scale: crisp 100% on wide screens, auto-shrinking to Fit Width on narrow panes or landscape sheets.</summary>
    public void FitDefaultOpenSize()
    {
        if (_engine is null || _engine.PageCount == 0) return;
        double viewportW = GetEffectiveViewportWidth();
        if (viewportW < 120) return;
        (double baseW, _) = GetSpreadBaseDipSize(_currentPage - 1);
        double fitW = viewportW / baseW;
        if (fitW < 1.0)
            SetZoom(fitW, mode: PdfFitMode.FitWidth);
        else
            SetZoom(1.0, mode: PdfFitMode.None);
    }

    public void FitWidth()
    {
        if (_engine is null || _engine.PageCount == 0) return;
        double viewportW = GetEffectiveViewportWidth();
        if (viewportW < 120) return;
        (double baseW, _) = GetSpreadBaseDipSize(_currentPage - 1);
        SetZoom(viewportW / baseW, mode: PdfFitMode.FitWidth);
    }

    public void FitPage()
    {
        if (_engine is null || _engine.PageCount == 0) return;
        double viewportW = GetEffectiveViewportWidth();
        double viewportH = Math.Max(160, PageScroller.ViewportHeight - 38);
        if (viewportW < 120) return;
        (double baseW, double baseH) = GetSpreadBaseDipSize(_currentPage - 1);
        SetZoom(Math.Min(viewportW / baseW, viewportH / baseH), mode: PdfFitMode.FitPage);
    }

    private (double W, double H) GetSpreadBaseDipSize(int pageIdx)
    {
        (double w1, double h1) = GetBaseDipSize(pageIdx);
        PdfEngine? eng = _engine;
        if (_layoutMode != PdfPageLayoutMode.TwoPageSpread || eng is null || eng.PageCount < 2)
            return (w1, h1);
        int pairStart = PairStart(pageIdx);
        (double lw, double lh) = GetBaseDipSize(pairStart);
        if (pairStart + 1 < eng.PageCount && !(FirstPageAlone && pairStart == 0))
        {
            (double rw, double rh) = GetBaseDipSize(pairStart + 1);
            return (lw + rw + PageGap + 4.0, Math.Max(lh, rh));
        }
        return (lw, lh);
    }

    /// <summary>Refits the current view to the latest container dimensions (called on Split View open/close or pane resize).</summary>
    public void RefitToCurrentLayout(bool forceFitWidth = false)
    {
        if (_engine is null || _engine.PageCount == 0) return;
        if (forceFitWidth)
        {
            FitDefaultOpenSize();
            return;
        }
        ApplyActiveFitMode();
    }

    private void ApplyActiveFitMode()
    {
        if (_engine is null || _engine.PageCount == 0) return;
        if (_fitMode == PdfFitMode.FitWidth) FitWidth();
        else if (_fitMode == PdfFitMode.FitPage) FitPage();
    }

    private void CenterViewportHorizontally()
    {
        // When a mixed Portrait+Landscape PDF makes PagesPanel wider than the viewport,
        // centering HorizontalOffset keeps Portrait pages dead-center with equal margins!
        double scrollableW = PageScroller.ScrollableWidth;
        if (scrollableW > 0.5)
        {
            double scaleX = VisualTreeHelper.GetDpi(this).DpiScaleX;
            PageScroller.ScrollToHorizontalOffset(SnapToDevicePixel(scrollableW * 0.5, scaleX));
        }
        else
            PageScroller.ScrollToHorizontalOffset(0);
    }

    private double GetEffectiveViewportWidth()
    {
        double w = PageScroller.ViewportWidth;
        if (w <= 40) w = ViewportHost.ActualWidth - 18;
        if (w <= 40) w = ActualWidth - (_sidebarVisible ? 248 : 20);
        return Math.Max(0, w - 52);
    }

    public void RotateClockwise()
    {
        if (_engine is null) return;
        CloseActiveFormEditor(commit: true);
        int anchorPage = _currentPage;
        _rotationSteps = (_rotationSteps + 1) % 4;
        HideSelectionActionBar();
        UpdateSlotSizes();
        ClearRenderedPages();
        RedrawAllSelectionOverlays();
        RedrawAllSearchOverlays();
        RedrawAllAnnotOverlays();
        ScrollToPage(anchorPage);
        if (_fitMode != PdfFitMode.None) ApplyActiveFitMode();
        SchedulePageRender();
        StateChanged?.Invoke();
    }

    public void ScrollToPage(int oneBasedPage, double offsetWithinPage = 0, bool fromThumbClick = false, bool recordHistory = false)
    {
        if (_engine is null || _slots.Count == 0) return;
        if (_restorePending) _jumpDuringRestore = (oneBasedPage, offsetWithinPage);
        if (recordHistory) RecordNavHistoryPoint();
        StopScrollChase();
        int idx = Math.Clamp(oneBasedPage - 1, 0, _slots.Count - 1);
        double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        double y = SnapToDevicePixel(_slotTops[idx] + Math.Max(0, offsetWithinPage), scaleY);

        PageScroller.ScrollToVerticalOffset(y);
        RealizeVisiblePages();
        SetActivePage(idx + 1, scrollSidebar: !fromThumbClick);
        SchedulePageRender();
    }

    public void ScrollToPagePdfY(int oneBasedPage, double pdfY, bool recordHistory = true)
    {
        if (_engine is null || _slots.Count == 0) return;
        int idx = Math.Clamp(oneBasedPage - 1, 0, _slots.Count - 1);
        double offsetDip = 0;
        if (!double.IsNaN(pdfY) && double.IsFinite(pdfY))
        {
            PageSlot slot = _slots[idx];
            PageCoordMap map = GetOrBuildCoordMap(slot);
            if (map.IsValid)
            {
                Point dipPt = map.PdfToDip(0, pdfY);
                offsetDip = Math.Clamp(dipPt.Y - 18.0, 0, Math.Max(0, slot.Height - 40.0));
            }
        }
        ScrollToPage(oneBasedPage, offsetDip, fromThumbClick: false, recordHistory: recordHistory);
    }

    private void RecordNavHistoryPoint()
    {
        if (_suppressNavHistory || _engine is null || _slots.Count == 0) return;
        var cur = new NavJumpPoint(Math.Max(0, _currentPage - 1), PageScroller.VerticalOffset, PageScroller.HorizontalOffset);
        if (_navBackStack.Count > 0)
        {
            NavJumpPoint last = _navBackStack[^1];
            if (last.PageIndex == cur.PageIndex && Math.Abs(last.VerticalOffset - cur.VerticalOffset) < 24.0)
                return;
        }
        _navBackStack.Add(cur);
        if (_navBackStack.Count > 30) _navBackStack.RemoveAt(0);
        _navForwardStack.Clear();
        SyncBackNavPill();
    }

    public bool NavigateBack()
    {
        if (_engine is null || _navBackStack.Count == 0) return false;
        NavJumpPoint target = _navBackStack[^1];
        _navBackStack.RemoveAt(_navBackStack.Count - 1);
        _navForwardStack.Add(new NavJumpPoint(Math.Max(0, _currentPage - 1), PageScroller.VerticalOffset, PageScroller.HorizontalOffset));
        JumpToHistoryPoint(target, "Back");
        SyncBackNavPill();
        return true;
    }

    public bool NavigateForward()
    {
        if (_engine is null || _navForwardStack.Count == 0) return false;
        NavJumpPoint target = _navForwardStack[^1];
        _navForwardStack.RemoveAt(_navForwardStack.Count - 1);
        _navBackStack.Add(new NavJumpPoint(Math.Max(0, _currentPage - 1), PageScroller.VerticalOffset, PageScroller.HorizontalOffset));
        JumpToHistoryPoint(target, "Forward");
        SyncBackNavPill();
        return true;
    }

    private void JumpToHistoryPoint(NavJumpPoint pt, string dirLabel)
    {
        _suppressNavHistory = true;
        try
        {
            StopScrollChase();
            int idx = Math.Clamp(pt.PageIndex, 0, Math.Max(0, _slots.Count - 1));
            PageScroller.ScrollToVerticalOffset(Math.Max(0, pt.VerticalOffset));
            PageScroller.ScrollToHorizontalOffset(Math.Max(0, pt.HorizontalOffset));
            RealizeVisiblePages();
            SetActivePage(idx + 1, scrollSidebar: true);
            SchedulePageRender();
            ShowToast($"{dirLabel} to Page {idx + 1}");
        }
        finally
        {
            _suppressNavHistory = false;
        }
    }

    private void PdfViewControl_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_engine is null) return;
        if (e.ChangedButton == MouseButton.XButton1 && NavigateBack())
            e.Handled = true;
        else if (e.ChangedButton == MouseButton.XButton2 && NavigateForward())
            e.Handled = true;
    }

    public void OpenSearchBar(bool allTabs = false, bool showResultsPanel = false)
    {
        if (_engine is null) return;
        SearchBar.Visibility = Visibility.Visible;
        if (allTabs)
            AllTabsSearchToggle.IsChecked = true;
        if (showResultsPanel || allTabs)
        {
            SearchResultsToggle.IsChecked = true;
            SearchResultsPanel.Visibility = Visibility.Visible;
        }
        SearchInput.Focus();
        Keyboard.Focus(SearchInput);
        SearchInput.SelectAll();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_engine is not null && SearchBar.Visibility == Visibility.Visible)
            {
                SearchInput.Focus();
                Keyboard.Focus(SearchInput);
                SearchInput.SelectAll();
            }
        });
        if (!string.IsNullOrWhiteSpace(SearchInput.Text))
            _ = RunSearchAsync(jumpToFirst: false);
    }

    public void FocusExternalSearchMatch(SearchMatch match)
    {
        if (_engine is null) return;
        SearchBar.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(match.Query) && string.IsNullOrWhiteSpace(SearchInput.Text))
            SearchInput.Text = match.Query;
        _matches = [match];
        _activeMatchIndex = 0;
        UpdateSearchDisplay(jumpToActive: true);
    }

    public void FindNextOrPrevious(bool backwards)
    {
        if (_engine is null) return;
        if (SearchBar.Visibility != Visibility.Visible)
        {
            OpenSearchBar();
            return;
        }
        _ = HandleSearchAdvanceAsync(backwards ? -1 : 1);
    }

    public void SelectAllOnCurrentPage()
    {
        if (_engine is null || _slots.Count == 0) return;
        int idx = _currentPage - 1;
        PageTextLayout layout = _engine.GetTextLayout(idx);
        if (layout.CharCount <= 0)
        {
            ShowToast("No selectable text on this page");
            return;
        }
        ClearSelection();
        _anchorPage = idx;
        _anchorChar = 0;
        _activePage = idx;
        _activeChar = layout.CharCount - 1;
        RedrawAllSelectionOverlays();
        _selectedText = ExtractSelectedText();
        PositionSelectionActionBar();
        ShowToast($"Selected page {_currentPage} ({_selectedText.Length} chars) — Ctrl+C to copy");
    }

    public void ClearSelection()
    {
        _isDraggingSelection = false;
        _dragMoved = false;
        _boxSelectMode = false;
        _dragAutoScrollTimer.Stop();

        if (_boxPageIndex >= 0 && _boxPageIndex < _slots.Count && _slots[_boxPageIndex].IsRealized)
            _slots[_boxPageIndex].SelectionBox.Visibility = Visibility.Collapsed;
        _boxPageIndex = -1;

        foreach (int p in _pagesWithSelection)
        {
            if (p >= 0 && p < _slots.Count && _slots[p].IsRealized)
                _slots[p].SelectionLayer.Children.Clear();
        }
        _pagesWithSelection.Clear();

        _anchorPage = -1;
        _anchorChar = -1;
        _activePage = -1;
        _activeChar = -1;
        _selectedText = string.Empty;
        HideSelectionActionBar();
    }

    internal static bool TrySetClipboardText(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Outside.Copy(text);
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException ex) when (attempt < 4)
            {
                AppLogger.Warn("Clipboard", "Clipboard busy, retrying copy", ex.Message);
                Thread.Sleep(35 * (attempt + 1));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Clipboard", "Could not write to clipboard", ex.Message);
                return false;
            }
        }
        return false;
    }

    internal static bool TrySetClipboardTable(string tsv, string cfHtml, bool includeHtml = true)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!includeHtml || string.IsNullOrEmpty(cfHtml))
                {
                    Outside.Copy(tsv);
                    return true;
                }
                var data = new DataObject();
                data.SetData(DataFormats.UnicodeText, tsv);
                data.SetData(DataFormats.Text, tsv);
                data.SetData(DataFormats.Html, cfHtml);
                Outside.Copy(data);
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException ex) when (attempt < 4)
            {
                AppLogger.Warn("Clipboard", "Clipboard busy, retrying table copy", ex.Message);
                Thread.Sleep(35 * (attempt + 1));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Clipboard", "Could not write table to clipboard", ex.Message);
                return false;
            }
        }
        return false;
    }

    public void CopySelectionOrPage()
    {
        if (_engine is null) return;

        if (string.IsNullOrEmpty(_selectedText) && HasCharSelection())
            _selectedText = ExtractSelectedText();

        if (!string.IsNullOrEmpty(_selectedText))
        {
            if (TrySetClipboardText(_selectedText))
            {
                HideSelectionActionBar();
                ShowToast($"Copied {_selectedText.Length} characters");
            }
            else
            {
                ShowToast("Clipboard is busy — please try copying again");
            }
            return;
        }

        string text = _engine.GetPageText(_currentPage - 1);
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowToast("No selectable text on this page (scanned page?)");
            return;
        }
        ShowToast(TrySetClipboardText(text)
            ? $"Copied page {_currentPage} text ({text.Length} chars)"
            : "Clipboard is busy — please try copying again");
    }

    public void RotateCounterClockwise()
    {
        if (_engine is null) return;
        CloseActiveFormEditor(commit: true);
        int anchorPage = _currentPage;
        _rotationSteps = (_rotationSteps + 3) % 4;
        HideSelectionActionBar();
        UpdateSlotSizes();
        ClearRenderedPages();
        RedrawAllSelectionOverlays();
        RedrawAllSearchOverlays();
        RedrawAllAnnotOverlays();
        ScrollToPage(anchorPage);
        if (_fitMode != PdfFitMode.None) ApplyActiveFitMode();
        SchedulePageRender();
        StateChanged?.Invoke();
    }

    public void DeleteCurrentPage()
    {
        if (_engine is null || _engine.PageCount <= 1)
        {
            ShowToast("Document must have at least 1 page");
            return;
        }
        DeletePagePermanent(_currentPage - 1);
    }

    public bool HasSelectedText => HasCharSelection() || !string.IsNullOrEmpty(_selectedText);

    public bool ConfirmActivePlacement()
    {
        if (_toolMode == PdfToolMode.EraseRegion && _stagedEraseRect is not null)
        {
            ApplyStagedSmartErase();
            return true;
        }
        if (_toolMode == PdfToolMode.TableReflow && _detectedTableGrid is not null &&
            (_selectedTableRowIndex >= 0 || _selectedTableColIndex >= 0))
        {
            ApplySelectedTableReflowDelete();
            return true;
        }
        if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null)
        {
            ConfirmImagePlacement_Click(this, new RoutedEventArgs());
            return true;
        }
        if (_toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null)
        {
            ConfirmSignaturePlacement_Click(this, new RoutedEventArgs());
            return true;
        }
        return false;
    }

    public bool NudgeActiveSelection(double dxPt, double dyPt)
    {
        if (_engine is null) return false;

        if (_toolMode == PdfToolMode.EraseRegion && _stagedEraseRect is PdfRect er && _erasePageIndex >= 0 && _erasePageIndex < _engine.PageCount)
        {
            if (_selectedEraseProtectIndex >= 0 && _selectedEraseProtectIndex < _eraseProtectZones.Count)
                _eraseProtectZones[_selectedEraseProtectIndex] = ShiftPdfRectClamped(_eraseProtectZones[_selectedEraseProtectIndex], dxPt, dyPt, _erasePageIndex);
            else
                _stagedEraseRect = ShiftPdfRectClamped(er, dxPt, dyPt, _erasePageIndex);
            RefreshSmartErasePlanAndOverlay();
            return true;
        }

        if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null && _pendingImagePageIndex >= 0 && _pendingImagePageIndex < _engine.PageCount)
        {
            _pendingImageRect = ShiftPdfRectClamped(_pendingImageRect, dxPt, dyPt, _pendingImagePageIndex);
            RedrawAnnotOverlayForPage(_pendingImagePageIndex);
            return true;
        }

        if (_toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null && _pendingSigPageIndex >= 0 && _pendingSigPageIndex < _engine.PageCount)
        {
            _pendingSigRect = ShiftPdfRectClamped(_pendingSigRect, dxPt, dyPt, _pendingSigPageIndex);
            RedrawAnnotOverlayForPage(_pendingSigPageIndex);
            return true;
        }

        if (_toolMode == PdfToolMode.Redact && _selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
        {
            RedactionRegion cur = _pendingRedactions[_selectedPendingRedactIndex];
            if (cur.PageIndex >= 0 && cur.PageIndex < _engine.PageCount)
            {
                PdfRect moved = ShiftPdfRectClamped(cur.Rect, dxPt, dyPt, cur.PageIndex);
                _pendingRedactions[_selectedPendingRedactIndex] = cur with { Rect = moved };
                RedrawAnnotOverlayForPage(cur.PageIndex);
                return true;
            }
        }

        if (_selectedAnnot is PdfAnnotInfo sel && sel.PageIndex >= 0 && sel.PageIndex < _engine.PageCount)
        {
            // A change before this one may still be on its way: go on from where it puts the mark, not from where it was
            MarkGoal? on = _pendingEditCount > 0 && _markGoal is { } g && g.Session == _documentSessionId
                && (g.Mark.PageIndex, g.Mark.AnnotIndex, g.Mark.Kind) == (sel.PageIndex, sel.AnnotIndex, sel.Kind) ? g : null;
            PdfRect moved = ShiftPdfRectClamped(on?.To ?? sel.Rect, dxPt, dyPt, sel.PageIndex);
            if (on is { Waits: true }) { on.To = moved; return true; } // a key that is held down: one change takes all its steps
            var goal = new MarkGoal(sel, moved, _documentSessionId) { Waits = true };
            _markGoal = goal;
            _ = EnqueueMarkEditAsync(sel,
                (latestBytes, latestPwd, at) =>
                {
                    goal.Waits = false;
                    return PdfOperations.MoveOrResizeAnnotation(latestBytes, latestPwd, sel.PageIndex, at, goal.To);
                },
                sel.PageIndex,
                "Markup nudged",
                "Move Markup",
                onSuccessUi: () => StaysSelected(sel),
                showErrorDialog: false);
            return true;
        }

        return false;
    }

    // The arrow keys move things the way they are seen, also on a page that is stored sideways or turned in the view
    internal PdfRect ShiftPdfRectClamped(PdfRect r, double dx, double dy, int page)
    {
        Rect seen = _engine!.PdfToSeen(page, r);
        (double right, double down) = (((_rotationSteps % 4) + 4) % 4) switch { 1 => (-dy, -dx), 2 => (-dx, dy), 3 => (dy, dx), _ => (dx, -dy) };
        return _engine.PlaceOnPage(page, new Point(seen.X + seen.Width / 2 + right, seen.Y + seen.Height / 2 + down), Math.Max(4.0, seen.Width), Math.Max(4.0, seen.Height), 0.0);
    }

    public void ScrollViewportBy(double dyDip)
    {
        if (_engine is null) return;
        double baseY = _scrollChaseActive ? _targetScrollY : PageScroller.VerticalOffset;
        _targetScrollY = Math.Clamp(baseY + dyDip, 0.0, PageScroller.ScrollableHeight);
        StartScrollChase();
    }

    public double ViewportHeightDip => Math.Max(200.0, PageScroller.ViewportHeight);
    public bool CanScrollHorizontally => PageScroller.ScrollableWidth > 8.0;
    internal ScrollViewer PageScrollerRef => PageScroller;

    public bool ScrollHorizontalBy(double deltaDip)
    {
        if (PageScroller.ScrollableWidth <= 0.5 || Math.Abs(deltaDip) < 0.01) return false;
        double scaleX = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double rawNext = Math.Clamp(PageScroller.HorizontalOffset + deltaDip, 0.0, PageScroller.ScrollableWidth);
        double next = Math.Clamp(SnapToDevicePixel(rawNext, scaleX), 0.0, PageScroller.ScrollableWidth);
        PageScroller.ScrollToHorizontalOffset(next);
        return true;
    }

    public bool HandleEscape()
    {
        if (_activeFormEditor is not null)
        {
            CloseActiveFormEditor(commit: false);
            return true;
        }
        if (CancelActiveDrag())
            return true;
        if (_toolMode == PdfToolMode.EraseRegion && _stagedEraseRect is not null)
        {
            ClearStagedSmartErase(redraw: true);
            return true;
        }
        if (_toolMode == PdfToolMode.TableReflow && _detectedTableGrid is not null)
        {
            ClearDetectedTableReflow(redraw: true);
            return true;
        }
        if (QuickSumPill is not null && QuickSumPill.Visibility == Visibility.Visible)
        {
            QuickSumPill.Visibility = Visibility.Collapsed;
            return true;
        }
        if (_toolMode != PdfToolMode.Select)
        {
            SetToolMode(PdfToolMode.Select);
            return true;
        }
        if (SearchBar.Visibility == Visibility.Visible)
        {
            CloseSearch();
            return true;
        }
        if (_selectedAnnot is not null)
        {
            ClearSelectedAnnotation();
            return true;
        }
        if (HasCharSelection() || !string.IsNullOrEmpty(_selectedText))
        {
            ClearSelection();
            return true;
        }
        if (_markupBarVisible)
        {
            SetMarkupBarVisible(false);
            return true;
        }
        if (_commentsSidebarVisible)
        {
            SetCommentsSidebarVisible(false);
            return true;
        }
        return false;
    }

    private bool CancelActiveDrag()
    {
        bool hadDrag = _isPanning || _isDrawingMarkup || _isDraggingSelection
            || _annotDragMode != AnnotDragMode.None
            || _redactDragMode != AnnotDragMode.None
            || _eraseDragMode != AnnotDragMode.None
            || _sigDragMode != AnnotDragMode.None
            || _imgDragMode != AnnotDragMode.None;
        if (!hadDrag) return false;

        int redrawPage = _isDrawingMarkup ? _drawPageIndex
            : _annotDragMode != AnnotDragMode.None ? _annotDragPageIndex
            : _redactDragMode != AnnotDragMode.None ? _redactDragPageIndex
            : _eraseDragMode != AnnotDragMode.None ? _erasePageIndex
            : _sigDragMode != AnnotDragMode.None ? _pendingSigPageIndex
            : _imgDragMode != AnnotDragMode.None ? _pendingImagePageIndex
            : -1;

        _isPanning = false;
        _isDrawingMarkup = false;
        _isDraggingSelection = false;
        _dragAutoScrollTimer.Stop();
        _drawPageIndex = -1;
        _annotDragMode = AnnotDragMode.None;
        _annotDragPageIndex = -1;
        _annotDragMoved = false;
        _redactDragMode = AnnotDragMode.None;
        _redactDragPageIndex = -1;
        _redactDragMoved = false;
        _eraseDragMode = AnnotDragMode.None;
        _eraseDragMoved = false;
        _sigDragMode = AnnotDragMode.None;
        _sigDragMoved = false;
        _imgDragMode = AnnotDragMode.None;
        _imgDragMoved = false;
        if (PagesPanel.IsMouseCaptured) PagesPanel.ReleaseMouseCapture();
        PagesPanel.Cursor = _toolMode == PdfToolMode.Hand ? Cursors.Hand : _toolMode == PdfToolMode.Select ? Cursors.Arrow : Cursors.Cross;

        if (redrawPage >= 0 && redrawPage < _slots.Count)
            RedrawAnnotOverlayForPage(redrawPage);
        else
            RedrawAllSelectionOverlays();
        return true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_engine is null || _slots.Count == 0) return;
        UpdateSlotSizes();
        ClearRenderedPages();
        RedrawAllSelectionOverlays();
        RedrawAllSearchOverlays();
        RedrawAllAnnotOverlays();
        SchedulePageRender();
    }

    private (double W, double H) GetBaseDipSize(int pageIndex)
    {
        PdfEngine? eng = _engine;
        if (eng is null || pageIndex < 0 || pageIndex >= eng.PageSizes.Count)
            return (793.7, 1122.5);
        PdfPageSize pt = eng.PageSizes[pageIndex];
        double w = pt.WidthPt * (96.0 / 72.0);
        double h = pt.HeightPt * (96.0 / 72.0);
        return (_rotationSteps % 2 == 1) ? (h, w) : (w, h);
    }

    internal static double SnapToDevicePixel(double dip, double dpiScale)
        => dpiScale > 0.01 ? Math.Round(dip * dpiScale) / dpiScale : Math.Round(dip);

    private (double DipW, double DipH, int PxW, int PxH) GetSnappedPageSize(int pageIndex, DpiScale dpi)
    {
        (double bw, double bh) = GetBaseDipSize(pageIndex);
        int pxW = Math.Max(32, (int)Math.Round(bw * _zoom * dpi.DpiScaleX));
        int pxH = Math.Max(32, (int)Math.Round(bh * _zoom * dpi.DpiScaleY));
        return (pxW / dpi.DpiScaleX, pxH / dpi.DpiScaleY, pxW, pxH);
    }
}
