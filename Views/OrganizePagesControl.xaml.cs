using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace KoraKagaz;

/// <summary>
/// Warm Swiss Atelier Organize Pages Grid — viewport-virtualized thumbnail rendering with LRU eviction,
/// true per-page aspect ratio frames, drag-to-reorder with drop-target feedback, multi-select, and
/// off-UI-thread async page operations (rotate, duplicate, insert blank/PDF, reverse, extract, delete).
/// </summary>
public partial class OrganizePagesControl : UserControl
{
    private const int MaxRenderedCards = 96;

    private PdfEngine? _engine;
    private CancellationTokenSource? _renderCts;
    private Task? _activeRenderTask;
    private bool _renderCardsAgain;
    private Task _activeEditTask = Task.CompletedTask;
    private bool _isBusy;
    private double _cardWidth = 176.0;
    private readonly DispatcherTimer _resizeDebounceTimer;

    private readonly HashSet<int> _selected = [];
    private readonly List<PageCardVisual> _cards = [];
    private readonly HashSet<int> _renderedCards = [];
    private readonly LinkedList<int> _cardLru = [];
    private int _lastClickedIndex = -1;
    private int _dragStartIndex = -1;
    private Point _dragStartPoint;
    private bool _isDragging;

    private sealed record PageCardVisual(int PageIndex, Border Card, Border PaperHost, Image Img, TextBlock Label);

    public event Action<byte[], string>? DocumentEdited;
    public event Action<int>? InsertPagesRequested;
    public event Action<IReadOnlyList<int>>? ExtractPagesRequested;
    public event Action<int>? OpenPageRequested;
    public event Action? CloseRequested;

    public OrganizePagesControl()
    {
        InitializeComponent();
        SelectNoneBtn.OnlyWhen(() => _selected.Count > 0);
        DeletePagesBtn.OnlyWhen(() => _selected.Count > 0);
        _resizeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _resizeDebounceTimer.Tick += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            RebuildCardsForResize();
        };
        Unloaded += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            CancelRenders();
        };
    }

    public void LoadDocument(PdfEngine? engine)
    {
        _resizeDebounceTimer.Stop();
        CancelRenders();
        _engine = engine;
        _selected.Clear();
        _renderedCards.Clear();
        _cardLru.Clear();
        _lastClickedIndex = -1;
        _dragStartIndex = -1;
        _isDragging = false;
        _cardWidth = Math.Round(ThumbSizeSlider?.Value ?? 176.0);
        RebuildCards();
        UpdateSummary();
    }

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleKeyboardShortcut(e.Key, e.KeyboardDevice.Modifiers))
            e.Handled = true;
    }

    internal bool HasChosen => _selected.Count > 0;

    public bool HandleKeyboardShortcut(Key key, ModifierKeys mods)
    {
        if (Visibility != Visibility.Visible || _engine is null) return false;
        bool ctrl = mods == ModifierKeys.Control; // with Shift or Alt these keys mean something else, such as signing
        if (key == Key.Escape)
        {
            if (HasChosen)
            {
                _selected.Clear();
                SyncCardSelectionVisuals();
                UpdateSummary();
                return true;
            }
            CloseRequested?.Invoke();
            return true;
        }
        if (ctrl && key == Key.A)
        {
            SelectAll_Click(this, new RoutedEventArgs());
            return true;
        }
        if (ctrl && key == Key.D && _selected.Count > 0)
        {
            Duplicate_Click(this, new RoutedEventArgs());
            return true;
        }
        if (mods == ModifierKeys.None && key == Key.R && _selected.Count > 0)
        {
            RotateRight_Click(this, new RoutedEventArgs());
            return true;
        }
        if (mods == ModifierKeys.None && key == Key.L && _selected.Count > 0)
        {
            RotateLeft_Click(this, new RoutedEventArgs());
            return true;
        }
        if (key is Key.Delete or Key.Back && _selected.Count > 0)
        {
            Delete_Click(this, new RoutedEventArgs());
            return true;
        }
        return false;
    }

    private void CancelRenders()
    {
        _renderCardsAgain = false;
        try { _renderCts?.Cancel(); }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        try { _renderCts?.Dispose(); }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        _renderCts = null;
    }

    private void RebuildCards()
    {
        CancelRenders();
        CardsPanel.Children.Clear();
        _cards.Clear();
        _renderedCards.Clear();
        _cardLru.Clear();
        if (_engine is null || _engine.PageCount == 0) return;

        double cardW = _cardWidth;
        double frameW = Math.Max(80.0, cardW - 18.0);
        FontFamily? monoFont = TryFindResource("AtelierMonoFont") as FontFamily;

        for (int i = 0; i < _engine.PageCount; i++)
        {
            int idx = i;
            double aspect = 1.32;
            if (i < _engine.PageSizes.Count)
            {
                PdfPageSize sz = _engine.PageSizes[i];
                if (sz.WidthPt > 1.0 && sz.HeightPt > 1.0)
                    aspect = sz.HeightPt / sz.WidthPt;
            }
            double frameH = Math.Round(Math.Clamp(frameW * aspect, frameW * 0.55, frameW * 1.55));

            var img = new Image
            {
                Width = Math.Max(40.0, frameW - 8.0),
                Height = Math.Max(40.0, frameH - 8.0),
                Stretch = Stretch.Uniform,
                SnapsToDevicePixels = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var paperHost = new Border
            {
                Width = frameW,
                Height = frameH,
                Background = Brushes.White,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4),
                SnapsToDevicePixels = true,
                Child = img
            };
            paperHost.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

            var lbl = new TextBlock
            {
                Text = $"Page {idx + 1}",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            };
            if (monoFont is not null) lbl.FontFamily = monoFont;
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");

            var stack = new StackPanel();
            stack.Children.Add(paperHost);
            stack.Children.Add(lbl);

            var card = new Border
            {
                Width = cardW,
                Margin = new Thickness(8),
                Padding = new Thickness(8, 9, 8, 8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1.5),
                Cursor = Cursors.Hand,
                AllowDrop = true,
                SnapsToDevicePixels = true,
                VerticalAlignment = VerticalAlignment.Top,
                Child = stack
            };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

            card.MouseLeftButtonDown += (_, e) =>
            {
                Focus();
                if (e.ClickCount >= 2)
                {
                    OpenPageRequested?.Invoke(idx + 1);
                    return;
                }
                _dragStartIndex = idx;
                _dragStartPoint = e.At(this);
                _isDragging = false;
                HandleCardSelect(idx);
            };
            card.MouseMove += (_, e) =>
            {
                if (_isBusy || _engine is null || _isDragging) return;
                if (e.LeftButton != MouseButtonState.Pressed || _dragStartIndex != idx) return;
                Vector d = e.At(this) - _dragStartPoint;
                if (d.Length > 7.0)
                {
                    _isDragging = true;
                    _dragStartIndex = -1;
                    try
                    {
                        DragDrop.DoDragDrop(card, new DataObject("KoraKagaz.OrgPageIdx", idx), DragDropEffects.Move);
                    }
                    finally
                    {
                        _isDragging = false;
                        SyncCardSelectionVisuals();
                    }
                }
            };
            card.MouseLeftButtonUp += (_, _) => { _dragStartIndex = -1; _isDragging = false; };
            card.DragEnter += (_, e) =>
            {
                if (e.Data.GetDataPresent("KoraKagaz.OrgPageIdx"))
                    OnCardDragVisual(idx, active: true);
            };
            card.DragLeave += (_, _) => OnCardDragVisual(idx, active: false);
            card.DragOver += (_, e) =>
            {
                if (e.Data.GetDataPresent("KoraKagaz.OrgPageIdx"))
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                }
            };
            card.Drop += (_, e) =>
            {
                SyncCardSelectionVisuals();
                if (_engine is null || !e.Data.GetDataPresent("KoraKagaz.OrgPageIdx")) return;
                if (e.Data.GetData("KoraKagaz.OrgPageIdx") is int fromIdx && fromIdx != idx)
                {
                    e.Handled = true;
                    ExecuteMovePage(fromIdx, idx);
                }
            };

            CardsPanel.Children.Add(card);
            _cards.Add(new PageCardVisual(idx, card, paperHost, img, lbl));
        }

        SyncCardSelectionVisuals();
        _ = RenderVisibleCardsAsync();
    }

    private void GridScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_engine is null || _cards.Count == 0) return;
        _ = RenderVisibleCardsAsync();
    }

    private void GridScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_engine is null || _cards.Count == 0) return;
        _ = RenderVisibleCardsAsync();
    }

    private Task RenderVisibleCardsAsync()
    {
        if (_activeRenderTask is Task inflight && !inflight.IsCompleted)
        {
            _renderCardsAgain = true;
            return inflight;
        }
        _activeRenderTask = RenderVisibleCardsCoreAsync();
        return _activeRenderTask;
    }

    private async Task RenderVisibleCardsCoreAsync()
    {
        try
        {
            do
            {
                _renderCardsAgain = false;
                if (_engine is null || _cards.Count == 0) break;
                _renderCts ??= new CancellationTokenSource();
                CancellationToken ct = _renderCts.Token;
                PdfEngine engine = _engine;

                double viewW = Math.Max(400.0, GridScroller.ViewportWidth > 0 ? GridScroller.ViewportWidth : ActualWidth);
                double viewH = Math.Max(400.0, GridScroller.ViewportHeight > 0 ? GridScroller.ViewportHeight : 720.0);
                int cols = Math.Max(1, (int)(viewW / (_cardWidth + 16.0)));
                double rowH = _cardWidth * 1.35 + 48.0;
                int firstRow = Math.Max(0, (int)Math.Floor(GridScroller.VerticalOffset / rowH) - 1);
                int visibleRows = (int)Math.Ceiling(viewH / rowH) + 3;
                int startIdx = Math.Clamp(firstRow * cols, 0, _cards.Count - 1);
                int endIdx = Math.Clamp((firstRow + visibleRows) * cols, startIdx, _cards.Count - 1);

                for (int i = startIdx; i <= endIdx; i++)
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(_engine, engine)) break;
                    if (_renderedCards.Contains(i))
                    {
                        _cardLru.Remove(i);
                        _cardLru.AddFirst(i);
                        continue;
                    }
                    PageCardVisual cv = _cards[i];
                    double rawW = cv.PaperHost.Width * 2.2;
                    double rawH = cv.PaperHost.Height * 2.2;
                    double downScale = Math.Min(1.0, Math.Min(560.0 / Math.Max(1.0, rawW), 780.0 / Math.Max(1.0, rawH)));
                    int pxW = Math.Max(64, (int)Math.Round(rawW * downScale));
                    int pxH = Math.Max(64, (int)Math.Round(rawH * downScale));
                    try
                    {
                        BitmapSource bmp = await Task.Run(() => engine.RenderPage(cv.PageIndex, pxW, pxH, 0, 216, forPrint: false, lcdText: false), ct);
                        if (ct.IsCancellationRequested || !ReferenceEquals(_engine, engine)) break;
                        cv.Img.Source = bmp;
                        _renderedCards.Add(i);
                        _cardLru.Remove(i);
                        _cardLru.AddFirst(i);
                        EvictCardsIfNeeded(startIdx, endIdx);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("OrganizeGrid", $"Thumbnail render skipped for page {cv.PageIndex + 1}", ex.Message);
                    }
                }
            }
            while (_renderCardsAgain && _engine is not null);
        }
        finally
        {
            _activeRenderTask = null;
        }
    }

    private void EvictCardsIfNeeded(int keepStart, int keepEnd)
    {
        LinkedListNode<int>? node = _cardLru.Last;
        while (_cardLru.Count > MaxRenderedCards && node is not null)
        {
            LinkedListNode<int>? prev = node.Previous;
            int idx = node.Value;
            if (idx < keepStart || idx > keepEnd)
            {
                _cardLru.Remove(node);
                _renderedCards.Remove(idx);
                if (idx >= 0 && idx < _cards.Count)
                    _cards[idx].Img.Source = null;
            }
            node = prev;
        }
    }

    private void OnCardDragVisual(int pageIdx, bool active)
    {
        if (pageIdx < 0 || pageIdx >= _cards.Count) return;
        if (active)
        {
            _cards[pageIdx].Card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");
            _cards[pageIdx].Card.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftHoverBrush");
        }
        else
        {
            SyncCardSelectionVisuals();
        }
    }

    private void HandleCardSelect(int idx)
    {
        bool ctrl = (Hands.Held & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Hands.Held & ModifierKeys.Shift) == ModifierKeys.Shift;

        if (shift && _lastClickedIndex >= 0)
        {
            if (!ctrl) _selected.Clear();
            int a = Math.Min(_lastClickedIndex, idx), b = Math.Max(_lastClickedIndex, idx);
            for (int p = a; p <= b; p++) _selected.Add(p);
        }
        else if (ctrl)
        {
            if (!_selected.Add(idx)) _selected.Remove(idx);
            _lastClickedIndex = idx;
        }
        else
        {
            _selected.Clear();
            _selected.Add(idx);
            _lastClickedIndex = idx;
        }
        SyncCardSelectionVisuals();
        UpdateSummary();
    }

    private void SyncCardSelectionVisuals()
    {
        foreach (PageCardVisual cv in _cards)
        {
            bool sel = _selected.Contains(cv.PageIndex);
            cv.Card.SetResourceReference(Border.BackgroundProperty, sel ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceBrush");
            cv.Card.SetResourceReference(Border.BorderBrushProperty, sel ? "KoraKagazAccentBrush" : "KoraKagazBorderBrush");
            cv.Label.SetResourceReference(TextBlock.ForegroundProperty, sel ? "KoraKagazAccentTextBrush" : "KoraKagazInk2Brush");
            cv.Label.FontWeight = sel ? FontWeights.Bold : FontWeights.SemiBold;
        }
    }

    private void UpdateSummary()
    {
        int total = _engine?.PageCount ?? 0;
        SelectionSummaryText.Text = _selected.Count > 0
            ? $"{_selected.Count} of {total} selected"
            : $"{total} page{(total == 1 ? "" : "s")} · Drag to reorder · Double-click to open";
    }

    private List<int> GetTargetIndicesOrCurrent()
    {
        if (_engine is null || _engine.PageCount == 0) return [];
        if (_selected.Count > 0) return _selected.OrderBy(x => x).ToList();
        return [0];
    }

    internal int TotalPageCount => _engine?.PageCount ?? 0;
    internal int SelectedPageCount => _selected.Count;
    internal int RenderedCardCount => _cards.Count(c => c.Img.Source is not null);
    internal Task WaitForGridEditAsync() => _activeEditTask;

    internal void SelectIndices(IEnumerable<int> indices)
    {
        _selected.Clear();
        if (_engine is not null)
        {
            foreach (int i in indices)
                if (i >= 0 && i < _engine.PageCount) _selected.Add(i);
        }
        SyncCardSelectionVisuals();
        UpdateSummary();
    }

    internal Task ForceRenderVisibleCardsAsync() => RenderVisibleCardsAsync();

    private async Task RunGridEditAsync(string actionName, Func<byte[], string?, byte[]> operation, string summary)
    {
        if (_engine is null || _isBusy) return;
        PdfEngine targetEngine = _engine;
        string? pwd = targetEngine.OpenedPassword;
        _isBusy = true;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            byte[] updated = await Task.Run(() => operation(targetEngine.RawBytes, pwd));
            if (ReferenceEquals(_engine, targetEngine))
                DocumentEdited?.Invoke(updated, summary);
        }
        catch (Exception ex)
        {
            AppLogger.Error("OrganizeGrid", $"{actionName} failed", ex);
            ShowGridMessage($"{actionName} failed: {ex.Plain()}", "Organize Pages", MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _isBusy = false;
        }
    }

    private void ShowGridMessage(string message, string caption, MessageBoxImage icon)
    {
        if (Window.GetWindow(this) is Window owner)
            MessageBox.Show(owner, message, caption, MessageBoxButton.OK, icon);
        else
            MessageBox.Show(message, caption, MessageBoxButton.OK, icon);
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        SelectIndices(Enumerable.Range(0, _engine.PageCount));
    }

    private void SelectOdd_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        SelectIndices(Enumerable.Range(0, _engine.PageCount).Where(i => i % 2 == 0));
    }

    private void SelectEven_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        SelectIndices(Enumerable.Range(0, _engine.PageCount).Where(i => i % 2 == 1));
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e) => SelectIndices([]);

    private void ExecuteMovePage(int fromIdx, int toIdx)
    {
        if (_engine is null) return;
        int[] pages = _selected.Contains(fromIdx) ? [.. _selected] : [fromIdx]; // chosen pages go together
        if (pages.Contains(toIdx)) return;
        _activeEditTask = RunGridEditAsync(
            pages.Length > 1 ? "Move Pages" : "Move Page",
            (raw, pwd) => PdfOperations.MovePages(raw, pwd, pages, fromIdx, toIdx),
            pages.Length > 1 ? $"Move {pages.Length} Pages to {toIdx + 1}" : $"Move Page {fromIdx + 1} → {toIdx + 1}");
    }

    private void RotateSelected(int deltaDeg)
    {
        if (_engine is null) return;
        List<int> indices = GetTargetIndicesOrCurrent();
        if (indices.Count == 0) return;
        _activeEditTask = RunGridEditAsync(
            "Rotate Pages",
            (raw, pwd) => PdfOperations.RotatePages(raw, pwd, indices, deltaDeg),
            $"Rotate {Words.N(indices.Count, "Page")} ({deltaDeg:+#;-#;0}°)");
    }

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => RotateSelected(-90);
    private void RotateRight_Click(object sender, RoutedEventArgs e) => RotateSelected(90);

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        List<int> indices = GetTargetIndicesOrCurrent();
        if (indices.Count == 0) return;
        _activeEditTask = RunGridEditAsync(
            "Duplicate Pages",
            (raw, pwd) => PdfOperations.DuplicatePages(raw, pwd, indices),
            $"Duplicate {Words.N(indices.Count, "Page")}");
    }

    private void Extract_Click(object sender, RoutedEventArgs e)
    {
        List<int> indices = GetTargetIndicesOrCurrent();
        if (indices.Count > 0) ExtractPagesRequested?.Invoke(indices);
    }

    private void InsertPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        int after = _selected.Count > 0 ? _selected.Max() + 1 : _engine.PageCount;
        InsertPagesRequested?.Invoke(after);
    }

    private void InsertBlank_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        int after = _selected.Count > 0 ? _selected.Max() + 1 : _engine.PageCount;
        _activeEditTask = RunGridEditAsync(
            "Insert Blank Page",
            (raw, pwd) => PdfOperations.InsertBlankPage(raw, pwd, after),
            "Insert Blank A4 Page");
    }

    private void ReverseOrder_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _engine.PageCount < 2) return;
        _activeEditTask = RunGridEditAsync(
            "Reverse Page Order",
            (raw, pwd) => PdfOperations.ReversePages(raw, pwd),
            "Reverse Page Order");
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _selected.Count == 0) return;
        if (_selected.Count >= _engine.PageCount)
        {
            ShowGridMessage("You must keep at least 1 page in the document.", "Delete Pages", MessageBoxImage.Warning);
            return;
        }
        List<int> toDelete = _selected.OrderBy(x => x).ToList();
        _activeEditTask = RunGridEditAsync(
            "Delete Pages",
            (raw, pwd) => PdfOperations.DeletePages(raw, pwd, toDelete),
            $"Delete {Words.N(toDelete.Count, "Page")}");
    }

    private void ThumbSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _engine is null) return;
        _cardWidth = Math.Round(e.NewValue);
        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
    }

    private void RebuildCardsForResize()
    {
        if (_engine is null) return;
        RebuildCards();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
