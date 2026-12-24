using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace KoraKagaz;

public enum PdfFitMode { None, FitWidth, FitPage }

public enum PdfPageLayoutMode { Continuous, TwoPageSpread }

public enum PdfToolMode { Select, Hand, AddNote, AddStamp, Redact, CopyTable, QuickSum, DrawInk, DrawRect, DrawLine, DrawArrow, AddTypewriter, PlaceSignature, PlaceImage, EditText }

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
    bool SearchOpen);

public partial class PdfViewControl : UserControl
{
    private static int _pageCacheBudget = 16;
    public static bool ShowSidebarByDefault { get; set; } = true;
    internal bool PreserveSidebarOnLoad { get; set; }

    public static int PageCacheBudget
    {
        get => _pageCacheBudget;
        set => _pageCacheBudget = Math.Clamp(value, 6, 64);
    }
    private static int MaxCachedPages => _pageCacheBudget;
    private static int MaxCachedThumbs => Math.Clamp(_pageCacheBudget * 5, 30, 200);
    private const double PageGap = 16.0;
    private const double PagesTopMargin = 20.0;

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
    private double[] _slotTops = [];
    private double[] _thumbTops = [];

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

    // Velocity-accelerated smooth wheel scrolling & scroll-speed tracking
    private bool _scrollChaseActive;
    private double _lastAppliedChaseY = double.NaN;
    private double _targetScrollY;
    private Brush? _cachedAccentBrush;
    private Brush? _cachedThumbActiveBg;
    private long _lastChaseTickMs;
    private long _lastWheelTickMs;
    private int _lastWheelSign;
    private double _wheelBurst;
    private long _lastScrollEventMs;
    private double _scrollVelocityDipPerSec;
    private CancellationTokenSource? _docCts;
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

    // Smooth cross-page character-stream selection (+ Alt+drag box selection)
    private bool _isDraggingSelection;
    private bool _dragMoved;
    private bool _boxSelectMode;
    private int _boxPageIndex = -1;
    private Point _boxStartPt;
    private Point _dragStartViewportPt;
    private Point _lastDragViewportPt;
    private int _anchorPage = -1;
    private int _anchorChar = -1;
    private int _activePage = -1;
    private int _activeChar = -1;
    private readonly HashSet<int> _pagesWithSelection = [];
    private string _selectedText = string.Empty;

    // Annotation, markup & comments state
    private enum AnnotDragMode { None, Move, ResizeTL, ResizeTR, ResizeBL, ResizeBR }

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
    public double Zoom => _zoom;
    public PdfFitMode FitMode => _fitMode;
    public PdfPageLayoutMode LayoutMode => _layoutMode;
    public bool NightPages => _nightPages;
    public bool SidebarVisible => _sidebarVisible;
    public bool MarkupBarOpen => _markupBarVisible;
    public bool CommentsSidebarOpen => _commentsSidebarVisible;
    public int AnnotationCount => _annotations.Count;
    internal int RotationSteps => _rotationSteps;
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
    internal string CurrentToastText => SelectionToastText.Text;
    internal string CurrentSearchCountText => SearchCountText.Text;
    internal PdfAnnotInfo? SelectedAnnotation => _selectedAnnot;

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

        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _renderTimer.Tick += (_, _) => { _renderTimer.Stop(); _ = PumpVisiblePagesAsync(); };

        _thumbTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _thumbTimer.Tick += (_, _) => { _thumbTimer.Stop(); _ = PumpVisibleThumbsAsync(); };

        _resizeRefitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _resizeRefitTimer.Tick += (_, _) => { _resizeRefitTimer.Stop(); ApplyActiveFitMode(); };

        _liveSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _liveSearchTimer.Tick += (_, _) => { _liveSearchTimer.Stop(); _ = RunSearchAsync(jumpToFirst: true); };

        _dragAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _dragAutoScrollTimer.Tick += (_, _) => TickDragAutoScroll();

        _scrollSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        _scrollSettleTimer.Tick += (_, _) =>
        {
            _scrollSettleTimer.Stop();
            _scrollVelocityDipPerSec = 0;
            SchedulePageRender();
            ScheduleThumbRender();
            PrewarmCurrentPageTextAsync();
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.3) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); SelectionToast.Visibility = Visibility.Collapsed; };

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
        PagesPanel.MouseLeave += (_, _) => { ClearStampGhost(); ClearHoveredLink(); HideDscHoverTip(); };
        PagesPanel.LostMouseCapture += (_, _) => CancelActiveDrag();
        IsVisibleChanged += (_, _) => { if (!IsVisible) { ClearHoveredLink(); HideDscHoverTip(); } };
        PreviewKeyDown += (_, ke) => { if (ke.Key is Key.LeftCtrl or Key.RightCtrl) RefreshLinkHoverForCurrentMouse(); };
        PreviewKeyUp += (_, ke) => { if (ke.Key is Key.LeftCtrl or Key.RightCtrl) RefreshLinkHoverForCurrentMouse(); };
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
        SearchBar.Visibility == Visibility.Visible);

    public void LoadDocument(PdfEngine? engine, PdfViewState? restoreState = null, bool skipRefitOnRestore = false)
    {
        ResetPendingWork();
        _engine = engine;
        _fitMode = restoreState?.FitMode ?? PdfFitMode.None;
        _layoutMode = restoreState?.LayoutMode ?? PdfPageLayoutMode.Continuous;
        _nightPages = restoreState?.NightPages ?? false;
        _zoom = restoreState is not null ? Math.Clamp(restoreState.Zoom, 0.25, 4.0) : 1.0;
        _rotationSteps = restoreState is not null ? ((restoreState.RotationSteps % 4) + 4) % 4 : 0;
        _currentPage = restoreState is not null && engine is not null
            ? Math.Clamp(restoreState.CurrentPage, 1, Math.Max(1, engine.PageCount))
            : 1;
        _highlightedThumbIndex = -1;

        ClearSelection();
        ClearPendingRedactions();
        CancelSignaturePlacement(resetToolMode: false);
        CancelImagePlacement(resetToolMode: false);
        ClearStampGhost();
        _matches.Clear();
        _activeMatchIndex = -1;
        _lastSearchQuery = string.Empty;
        _lastSearchMatchCase = false;
        SearchCountText.Text = "0 / 0";

        PagesPanel.Children.Clear();
        ThumbPanel.Children.Clear();
        _slots.Clear();
        _thumbs.Clear();
        _slotTops = [];
        _thumbTops = [];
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
        if (_engine is null)
        {
            _annotations.Clear();
            _stickyNotes.Clear();
            _formFields.Clear();
            _verifiedSignatures.Clear();
            _unsignedSigFields.Clear();
            _xfaForm = null;
            UpdateFormBanner();
            UpdateXfaBanner();
            RebuildCommentsSidebar();
            SearchBar.Visibility = Visibility.Collapsed;
            SearchResultsPanel.Visibility = Visibility.Collapsed;
            EditTextBanner.Visibility = Visibility.Collapsed;
            CopyTableBanner.Visibility = Visibility.Collapsed;
            QuickSumBanner.Visibility = Visibility.Collapsed;
            QuickSumPill.Visibility = Visibility.Collapsed;
            BookmarkTree.ItemsSource = null;
            StateChanged?.Invoke();
            return;
        }

        _docCts = new CancellationTokenSource();
        BuildPageSlots();
        BuildThumbSlots();
        BookmarkTree.ItemsSource = null;
        NoBookmarksText.Visibility = Visibility.Visible;
        _annotations = [];
        _stickyNotes = [];
        _formFields = [];
        _pageLinksCache.Clear();
        ClearHoveredLink();
        _verifiedSignatures = [];
        _unsignedSigFields = [];
        HideDscHoverTip();
        _xfaForm = null;
        UpdateFormBanner();
        UpdateXfaBanner();
        RebuildCommentsSidebar();
        _ = LoadDocumentMetadataAsync(_engine, _docCts.Token);
        _ = LoadStickyNotesAsync(_engine, _docCts.Token);
        if (_engine.SignatureCount > 0)
            _ = LoadSignatureOverlaysAsync(_engine, _docCts.Token);
        if (_engine.HasInteractiveForm || _engine.HasXfaForm || _engine.SignatureCount > 0)
            _ = LoadUnsignedSignatureFieldsAsync(_engine, _docCts.Token);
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
            if (restoreState is not null)
            {
                PagesPanel.UpdateLayout();
                if (!skipRefitOnRestore && _fitMode != PdfFitMode.None)
                    ApplyActiveFitMode();
                if (restoreState.VerticalOffset < 0)
                {
                    // Reading Continuity restore: jump directly to saved page number cleanly
                    ScrollToPage(Math.Clamp(restoreState.CurrentPage, 1, Math.Max(1, _slots.Count)));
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
            SchedulePageRender();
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
            CloseActiveFormEditor(commit: false);
            _formFields = updatedEngine.HasInteractiveForm ? updatedEngine.ReadFormFields() : [];
            if (affectedPageIndex >= 0) _pageLinksCache.Remove(affectedPageIndex);
            else _pageLinksCache.Clear();
            ClearHoveredLink();
            _verifiedSignatures = [];
            HideDscHoverTip();
            _xfaForm = updatedEngine.HasXfaForm ? PdfXfaService.ParseXfa(updatedEngine.RawBytes, updatedEngine.OpenedPassword) : null;
            UpdateFormBanner();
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
                _thumbs[idx].Image.Source = null;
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
            ShowToast($"Selected {_selectedText.Length} characters — Ctrl+C to copy or pick highlight color");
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

        _toolMode = mode;
        if (stamp is not null) _activeStamp = stamp;
        if (mode == PdfToolMode.Redact && _engine is not null)
            DocumentOcrIndexService.SchedulePreIndex(_engine, Math.Max(0, _currentPage - 1), forcePriority: true);
        UpdateRedactBanner();
        if (EditTextBanner is not null) EditTextBanner.Visibility = mode == PdfToolMode.EditText ? Visibility.Visible : Visibility.Collapsed;
        if (CopyTableBanner is not null) CopyTableBanner.Visibility = mode == PdfToolMode.CopyTable ? Visibility.Visible : Visibility.Collapsed;
        if (QuickSumBanner is not null) QuickSumBanner.Visibility = mode == PdfToolMode.QuickSum ? Visibility.Visible : Visibility.Collapsed;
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

    public void SetMarkupBarVisible(bool visible)
    {
        if (_markupBarVisible == visible) return;
        _markupBarVisible = visible;
        MarkupBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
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

    public void HighlightSelection(Color color) => AddTextMarkupSelection(PdfAnnotKind.Highlight, color);

    public void AddTextMarkupSelection(PdfAnnotKind kind, Color color)
    {
        if (_engine is null || !HasCharSelection())
        {
            ShowToast($"Select text on the page first to {kind.ToString().ToLowerInvariant()}");
            return;
        }

        try
        {
            (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
            byte[] bytes = _engine.RawBytes;
            string? pwd = _engine.OpenedPassword;
            string snippet = _selectedText.Length > 140 ? _selectedText[..140] : _selectedText;
            int totalBands = 0;

            for (int p = sp; p <= ep; p++)
            {
                PageTextLayout layout = _engine.GetTextLayout(p);
                if (layout.CharCount <= 0) continue;
                int from = (p == sp) ? sc : 0;
                int to = (p == ep) ? ec : layout.CharCount - 1;
                if (to < from) continue;

                List<PdfRect> bands = layout.BuildMergedSelectionRects(from, to);
                if (bands.Count == 0) continue;
                bytes = PdfOperations.AddTextMarkup(bytes, pwd, p, bands, kind, color, snippet);
                totalBands += bands.Count;
            }

            if (totalBands > 0)
            {
                ClearSelection();
                DocumentEdited?.Invoke(bytes, sp == ep ? sp : -1, $"{kind} added");
                ShowToast($"{kind} added — Ctrl+S to save");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", $"AddTextMarkup({kind}) failed", ex);
            MessageBox.Show($"Could not add {kind.ToString().ToLowerInvariant()}: {ex.Message}", "Markup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void RotatePagePermanent(int zeroBasedPageIndex, int deltaDegrees)
    {
        if (_engine is null || zeroBasedPageIndex < 0 || zeroBasedPageIndex >= _engine.PageCount) return;
        try
        {
            byte[] updated = PdfOperations.RotatePage(_engine.RawBytes, _engine.OpenedPassword, zeroBasedPageIndex, deltaDegrees);
            DocumentEdited?.Invoke(updated, -1, $"Rotated page {zeroBasedPageIndex + 1}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not rotate page: {ex.Message}", "Rotate Page", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void DeletePagePermanent(int zeroBasedPageIndex)
    {
        if (_engine is null || zeroBasedPageIndex < 0 || zeroBasedPageIndex >= _engine.PageCount) return;
        if (_engine.PageCount <= 1)
        {
            ShowToast("Cannot delete the last remaining page");
            return;
        }
        try
        {
            byte[] updated = PdfOperations.DeletePage(_engine.RawBytes, _engine.OpenedPassword, zeroBasedPageIndex);
            DocumentEdited?.Invoke(updated, -1, $"Deleted page {zeroBasedPageIndex + 1}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not delete page: {ex.Message}", "Delete Page", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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

    public void SetZoom(double newZoom, Point? anchorInViewport = null, PdfFitMode mode = PdfFitMode.None)
    {
        if (_engine is null || _slots.Count == 0) return;
        CloseActiveFormEditor(commit: true);
        _fitMode = mode;
        double clamped = Math.Clamp(newZoom, 0.25, 4.0);
        if (Math.Abs(clamped - _zoom) < 0.005)
        {
            StateChanged?.Invoke();
            return;
        }

        double oldZoom = _zoom;
        double ratio = clamped / oldZoom;
        double viewW = PageScroller.ViewportWidth;
        double viewH = PageScroller.ViewportHeight;
        double ax = anchorInViewport?.X ?? viewW / 2.0;
        double ay = anchorInViewport?.Y ?? viewH / 2.0;
        double contentX = PageScroller.HorizontalOffset + ax;
        double contentY = PageScroller.VerticalOffset + ay;

        StopScrollChase();
        _zoom = clamped;
        HideSelectionActionBar();
        UpdateSlotSizes();
        ClearRenderedPages();
        PagesPanel.UpdateLayout();

        bool wasAtTop = PageScroller.VerticalOffset < 2.0 && anchorInViewport is null;
        DpiScale zDpi = VisualTreeHelper.GetDpi(this);
        double newY = wasAtTop ? 0.0 : SnapToDevicePixel(Math.Max(0, contentY * ratio - ay), zDpi.DpiScaleY);
        PageScroller.ScrollToVerticalOffset(newY);
        if (mode != PdfFitMode.None || wasAtTop)
            CenterViewportHorizontally();
        else
            PageScroller.ScrollToHorizontalOffset(SnapToDevicePixel(Math.Max(0, contentX * ratio - ax), zDpi.DpiScaleX));

        RedrawAllSelectionOverlays();
        RedrawAllSearchOverlays();
        RedrawAllAnnotOverlays();
        UpdateCurrentPageFromScroll();
        if (_selectedAnnot is PdfAnnotInfo selZ)
            PositionAnnotActionBar(selZ);
        SchedulePageRender();
        StateChanged?.Invoke();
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
        if (_layoutMode != PdfPageLayoutMode.TwoPageSpread || _engine!.PageCount < 2)
            return (w1, h1);
        int pairStart = (pageIdx / 2) * 2;
        (double lw, double lh) = GetBaseDipSize(pairStart);
        if (pairStart + 1 < _engine.PageCount)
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

    public void ScrollToPage(int oneBasedPage, double offsetWithinPage = 0, bool fromThumbClick = false)
    {
        if (_engine is null || _slots.Count == 0) return;
        StopScrollChase();
        int idx = Math.Clamp(oneBasedPage - 1, 0, _slots.Count - 1);
        double y = _slotTops[idx] + Math.Max(0, offsetWithinPage);

        PageScroller.ScrollToVerticalOffset(y);
        SetActivePage(idx + 1, scrollSidebar: !fromThumbClick);
        SchedulePageRender();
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

        if (_boxPageIndex >= 0 && _boxPageIndex < _slots.Count)
            _slots[_boxPageIndex].SelectionBox.Visibility = Visibility.Collapsed;
        _boxPageIndex = -1;

        foreach (int p in _pagesWithSelection)
        {
            if (p >= 0 && p < _slots.Count)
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
                Clipboard.SetText(text);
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
                    Clipboard.SetText(tsv);
                    return true;
                }
                var data = new DataObject();
                data.SetData(DataFormats.UnicodeText, tsv);
                data.SetData(DataFormats.Text, tsv);
                data.SetData(DataFormats.Html, cfHtml);
                Clipboard.SetDataObject(data, true);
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

    public void PrintDocument()
    {
        if (_engine is null || _engine.PageCount == 0) return;
        var previewDlg = new PrintPreviewDialog(_engine, _currentPage, _rotationSteps)
        {
            Owner = Window.GetWindow(this)
        };
        if (previewDlg.ShowDialog() != true || previewDlg.ResultOptions is null) return;

        PrintJobOptions opts = previewDlg.ResultOptions;
        try
        {
            var dlg = new PrintDialog();
            if (!string.IsNullOrWhiteSpace(previewDlg.SelectedPrinterName) &&
                !previewDlg.SelectedPrinterName.Equals("Default Windows Printer", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var server = new System.Printing.LocalPrintServer();
                    dlg.PrintQueue = server.GetPrintQueue(previewDlg.SelectedPrinterName);
                }
                catch (Exception ex) { AppLogger.Warn("Print", $"Could not select printer '{previewDlg.SelectedPrinterName}'", ex.Message); }
            }

            try
            {
                var ticket = dlg.PrintTicket ?? new System.Printing.PrintTicket();
                ticket.CopyCount = Math.Clamp(opts.Copies, 1, 99);
                ticket.Collation = opts.Collate ? System.Printing.Collation.Collated : System.Printing.Collation.Uncollated;

                Size paperPt = PdfEngine.GetPaperSizePt(opts.PaperSize);
                double pxW96 = paperPt.Width / 72.0 * 96.0;
                double pxH96 = paperPt.Height / 72.0 * 96.0;
                ticket.PageMediaSize = opts.PaperSize switch
                {
                    PrintPaperSize.Letter => new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.NorthAmericaLetter),
                    PrintPaperSize.Legal => new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.NorthAmericaLegal),
                    PrintPaperSize.A3 => new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.ISOA3),
                    PrintPaperSize.A5 => new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.ISOA5),
                    PrintPaperSize.Folio => new System.Printing.PageMediaSize(pxW96, pxH96),
                    _ => new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.ISOA4)
                };

                bool forceLand = opts.LayoutMode == PrintLayoutMode.Booklet || opts.Orientation == PrintOrientationMode.Landscape;
                if (forceLand)
                    ticket.PageOrientation = System.Printing.PageOrientation.Landscape;
                else if (opts.Orientation == PrintOrientationMode.Portrait)
                    ticket.PageOrientation = System.Printing.PageOrientation.Portrait;

                ticket.OutputColor = opts.ColorMode == PrintColorMode.Color
                    ? System.Printing.OutputColor.Color
                    : System.Printing.OutputColor.Monochrome;

                ticket.Duplexing = opts.ManualDuplex
                    ? System.Printing.Duplexing.OneSided
                    : opts.DuplexMode switch
                    {
                        1 => System.Printing.Duplexing.TwoSidedLongEdge,
                        2 => System.Printing.Duplexing.TwoSidedShortEdge,
                        _ => System.Printing.Duplexing.OneSided
                    };
                dlg.PrintTicket = ticket;
            }
            catch (Exception ex) { AppLogger.Warn("Print", "Custom PrintTicket properties unsupported by driver", ex.Message); }

            if (previewDlg.UseSystemPrintDialog && dlg.ShowDialog() != true)
                return;

            var printable = new Size(Math.Max(100, dlg.PrintableAreaWidth), Math.Max(100, dlg.PrintableAreaHeight));
            int totalSides = PdfEngine.ComputeTotalPrintSides(opts);

            if (opts.ManualDuplex && opts.DuplexMode != 0 && totalSides > 1)
            {
                var frontSides = Enumerable.Range(0, totalSides).Where(s => s % 2 == 0).ToList();
                var backSides = Enumerable.Range(0, totalSides).Where(s => s % 2 == 1).Reverse().ToList();

                dlg.PrintDocument(_engine.CreatePaginator(opts, printable, _rotationSteps, frontSides), $"{_engine.FileName} (Front Sides)");
                string flipHint = opts.DuplexMode == 2
                    ? "Flip the stack TOP-TO-BOTTOM (Short Edge) and place it back into the input tray."
                    : "Flip the stack LEFT-TO-RIGHT (Long Edge / Book Flip) without rotating top/bottom, and place it back into the input tray.";
                if (MessageBox.Show(
                        $"Step 1 Complete: Sent {frontSides.Count} FRONT side(s) to the printer.\n\n" +
                        $"Wait for all pages to finish printing, then:\n{flipHint}\n\n" +
                        $"Click OK to print the {backSides.Count} BACK side(s) in matching reverse order.",
                        "Manual Duplex — Reload Stack",
                        MessageBoxButton.OKCancel,
                        MessageBoxImage.Information) == MessageBoxResult.OK)
                {
                    dlg.PrintDocument(_engine.CreatePaginator(opts, printable, _rotationSteps, backSides), $"{_engine.FileName} (Back Sides)");
                    ShowToast($"Manual Duplex complete ({frontSides.Count} front + {backSides.Count} back sides)");
                }
                else
                {
                    ShowToast("Manual Duplex stopped after front sides");
                }
            }
            else
            {
                var paginator = _engine.CreatePaginator(opts, printable, _rotationSteps);
                dlg.PrintDocument(paginator, _engine.FileName);
                AppLogger.Action("Print", $"Printed {opts.PageIndices.Count} page(s) ({opts.LayoutMode}, {opts.PagesPerSheet}-up, {opts.PaperSize}, {opts.ColorMode}) of '{_engine.FileName}'");
                ShowToast($"Sent {opts.PageIndices.Count} page(s) to printer");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Print", "Printing failed", ex);
            MessageBox.Show($"Printing failed: {ex.Message}", "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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

        if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null && _pendingImagePageIndex >= 0 && _pendingImagePageIndex < _engine.PageCount)
        {
            _pendingImageRect = ShiftPdfRectClamped(_pendingImageRect, dxPt, dyPt, _engine.PageSizes[_pendingImagePageIndex]);
            RedrawAnnotOverlayForPage(_pendingImagePageIndex);
            return true;
        }

        if (_toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null && _pendingSigPageIndex >= 0 && _pendingSigPageIndex < _engine.PageCount)
        {
            _pendingSigRect = ShiftPdfRectClamped(_pendingSigRect, dxPt, dyPt, _engine.PageSizes[_pendingSigPageIndex]);
            RedrawAnnotOverlayForPage(_pendingSigPageIndex);
            return true;
        }

        if (_toolMode == PdfToolMode.Redact && _selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
        {
            RedactionRegion cur = _pendingRedactions[_selectedPendingRedactIndex];
            if (cur.PageIndex >= 0 && cur.PageIndex < _engine.PageCount)
            {
                PdfRect moved = ShiftPdfRectClamped(cur.Rect, dxPt, dyPt, _engine.PageSizes[cur.PageIndex]);
                _pendingRedactions[_selectedPendingRedactIndex] = cur with { Rect = moved };
                RedrawAnnotOverlayForPage(cur.PageIndex);
                return true;
            }
        }

        if (_selectedAnnot is PdfAnnotInfo sel && sel.PageIndex >= 0 && sel.PageIndex < _engine.PageCount)
        {
            PdfRect moved = ShiftPdfRectClamped(sel.Rect, dxPt, dyPt, _engine.PageSizes[sel.PageIndex]);
            try
            {
                byte[] updated = PdfOperations.MoveOrResizeAnnotation(_engine.RawBytes, _engine.OpenedPassword, sel.PageIndex, sel.AnnotIndex, moved);
                DocumentEdited?.Invoke(updated, sel.PageIndex, "Markup nudged");
                PdfAnnotInfo? reselect = _annotations.FirstOrDefault(a => a.PageIndex == sel.PageIndex && a.AnnotIndex == sel.AnnotIndex)
                    ?? _annotations.LastOrDefault(a => a.PageIndex == sel.PageIndex && a.Kind == sel.Kind);
                if (reselect is not null) SelectAnnotation(reselect);
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Annotate", "Keyboard nudge failed", ex);
            }
        }

        return false;
    }

    private static PdfRect ShiftPdfRectClamped(PdfRect r, double dx, double dy, PdfPageSize pageSize)
    {
        double w = Math.Max(4.0, r.Right - r.Left);
        double h = Math.Max(4.0, r.Top - r.Bottom);
        double nl = Math.Clamp(r.Left + dx, 0.0, Math.Max(0.0, pageSize.WidthPt - w));
        double nb = Math.Clamp(r.Bottom + dy, 0.0, Math.Max(0.0, pageSize.HeightPt - h));
        return new PdfRect(nl, nb + h, nl + w, nb);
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
            || _sigDragMode != AnnotDragMode.None
            || _imgDragMode != AnnotDragMode.None;
        if (!hadDrag) return false;

        int redrawPage = _isDrawingMarkup ? _drawPageIndex
            : _annotDragMode != AnnotDragMode.None ? _annotDragPageIndex
            : _redactDragMode != AnnotDragMode.None ? _redactDragPageIndex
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
        PdfPageSize pt = _engine!.PageSizes[pageIndex];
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
