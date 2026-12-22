using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public partial class OrganizePagesControl : UserControl
{
    private sealed record CardSlot(int PageIndex, Border Outer, Border PageFrame, Image Image, TextBlock Badge);

    private PdfEngine? _engine;
    private readonly List<CardSlot> _cards = [];
    private readonly HashSet<int> _selected = [];
    private int _lastClickedIndex = -1;
    private int _dragFromIndex = -1;
    private Point _dragStartPt;
    private bool _isDragging;
    private const int MaxRenderedCards = 96;
    private double _cardWidth = 164;
    private readonly HashSet<int> _renderedCards = [];
    private readonly LinkedList<int> _cardLru = new();
    private CancellationTokenSource? _renderCts;
    private Task? _activeRenderTask;
    private bool _renderCardsAgain;
    private bool _isBusy;
    private Task? _activeEditTask;
    internal Task WaitForGridEditAsync() => _activeEditTask ?? Task.CompletedTask;
    private readonly DispatcherTimer _resizeDebounceTimer;

    public event Action<byte[], string>? DocumentEdited;
    public event Action<int>? InsertPagesRequested;
    public event Action<List<int>>? ExtractPagesRequested;
    public event Action<int>? OpenPageRequested;
    public event Action? CloseRequested;
    internal int SelectedPageCount => _selected.Count;
    internal int TotalPageCount => _engine?.PageCount ?? 0;
    internal int RenderedCardCount => _cards.Count(c => c.Image.Source is not null);

    public OrganizePagesControl()
    {
        InitializeComponent();
        _resizeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _resizeDebounceTimer.Tick += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            RebuildCardsForResize();
        };
        PreviewKeyDown += OnGridKeyDown;
        Unloaded += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            _renderCts?.Cancel();
            _renderCts?.Dispose();
            _renderCts = null;
        };
    }

    public void LoadDocument(PdfEngine? engine, IEnumerable<int>? preserveSelection = null)
    {
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = null;
        _engine = engine;
        _resizeDebounceTimer.Stop();
        _cards.Clear();
        _renderedCards.Clear();
        _cardLru.Clear();
        _selected.Clear();
        CardsPanel.Children.Clear();
        _lastClickedIndex = -1;

        if (_engine is null)
        {
            UpdateSummary();
            return;
        }

        if (preserveSelection is not null)
        {
            foreach (int p in preserveSelection)
            {
                if (p >= 0 && p < _engine.PageCount) _selected.Add(p);
            }
        }
        if (_selected.Count == 0 && _engine.PageCount > 0)
            _selected.Add(0);

        BuildCards();
        UpdateCardHighlights();
        UpdateSummary();
        _ = RenderAllCardsAsync();
    }

    public void SelectIndices(IEnumerable<int> indices)
    {
        if (_engine is null) return;
        _selected.Clear();
        foreach (int i in indices)
        {
            if (i >= 0 && i < _engine.PageCount) _selected.Add(i);
        }
        UpdateCardHighlights();
        UpdateSummary();
    }

    private void BuildCards()
    {
        if (_engine is null) return;
        CardsPanel.Children.Clear();
        _cards.Clear();

        double w = _cardWidth;
        for (int i = 0; i < _engine.PageCount; i++)
        {
            int pageIdx = i;
            PdfPageSize sz = _engine.PageSizes[i];
            double aspect = sz.HeightPt / Math.Max(1.0, sz.WidthPt);
            double h = Math.Round(Math.Clamp(w * aspect, w * 0.55, w * 1.55));

            var img = new Image
            {
                Width = w,
                Height = h,
                Stretch = Stretch.Uniform,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var pageFrame = new Border
            {
                Width = w,
                Height = h,
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromArgb(45, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = img
            };

            var badge = new TextBlock
            {
                Text = $"Page {i + 1}",
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0),
                FontSize = 12,
                FontWeight = FontWeights.Medium
            };

            var stack = new StackPanel();
            stack.Children.Add(pageFrame);
            stack.Children.Add(badge);

            var outer = new Border
            {
                Padding = new Thickness(10),
                Margin = new Thickness(8),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                AllowDrop = true,
                Child = stack
            };

            outer.MouseLeftButtonDown += (_, e) => OnCardMouseDown(pageIdx, e);
            outer.MouseMove += (_, e) => OnCardMouseMove(pageIdx, e);
            outer.MouseLeftButtonUp += (_, _) => { _dragFromIndex = -1; _isDragging = false; };
            outer.DragEnter += (_, _) => OnCardDragVisual(pageIdx, active: true);
            outer.DragLeave += (_, _) => OnCardDragVisual(pageIdx, active: false);
            outer.Drop += (_, e) => OnCardDrop(pageIdx, e);

            _cards.Add(new CardSlot(pageIdx, outer, pageFrame, img, badge));
            CardsPanel.Children.Add(outer);
        }
    }

    internal Task ForceRenderVisibleCardsAsync() => RenderVisibleCardsAsync();

    private Task RenderAllCardsAsync() => RenderVisibleCardsAsync();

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

                double viewW = Math.Max(400, GridScroller.ViewportWidth > 0 ? GridScroller.ViewportWidth : ActualWidth);
                double viewH = Math.Max(400, GridScroller.ViewportHeight > 0 ? GridScroller.ViewportHeight : 720);
                int cols = Math.Max(1, (int)(viewW / (_cardWidth + 36)));
                double rowH = _cardWidth * 1.45 + 54;
                int firstRow = Math.Max(0, (int)Math.Floor(GridScroller.VerticalOffset / rowH) - 1);
                int visibleRows = (int)Math.Ceiling(viewH / rowH) + 3;
                int startIdx = Math.Clamp(firstRow * cols, 0, _cards.Count - 1);
                int endIdx = Math.Clamp((firstRow + visibleRows) * cols, startIdx, _cards.Count - 1);

                for (int i = startIdx; i <= endIdx; i++)
                {
                    if (ct.IsCancellationRequested || _engine != engine) break;
                    if (_renderedCards.Contains(i))
                    {
                        _cardLru.Remove(i);
                        _cardLru.AddFirst(i);
                        continue;
                    }
                    CardSlot c = _cards[i];
                    double rawW = c.PageFrame.Width * 2.5;
                    double rawH = c.PageFrame.Height * 2.5;
                    double downScale = Math.Min(1.0, Math.Min(620.0 / Math.Max(1.0, rawW), 840.0 / Math.Max(1.0, rawH)));
                    int pxW = Math.Max(64, (int)Math.Round(rawW * downScale));
                    int pxH = Math.Max(64, (int)Math.Round(rawH * downScale));
                    try
                    {
                        BitmapSource bmp = await Task.Run(() => engine.RenderPage(c.PageIndex, pxW, pxH, 0, 216, forPrint: false, lcdText: false), ct);
                        if (ct.IsCancellationRequested || _engine != engine) break;
                        c.Image.Source = bmp;
                        _renderedCards.Add(i);
                        _cardLru.Remove(i);
                        _cardLru.AddFirst(i);
                        EvictCardsIfNeeded(startIdx, endIdx);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }
            while (_renderCardsAgain && _engine is not null);
        }
        finally
        {
            _activeRenderTask = null;
        }
    }

    private void OnCardMouseDown(int pageIdx, MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount >= 2)
        {
            OpenPageRequested?.Invoke(pageIdx + 1);
            return;
        }

        _dragFromIndex = pageIdx;
        _dragStartPt = e.GetPosition(this);
        _isDragging = false;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        if (shift && _lastClickedIndex >= 0)
        {
            int lo = Math.Min(_lastClickedIndex, pageIdx);
            int hi = Math.Max(_lastClickedIndex, pageIdx);
            if (!ctrl) _selected.Clear();
            for (int i = lo; i <= hi; i++) _selected.Add(i);
        }
        else if (ctrl)
        {
            if (!_selected.Remove(pageIdx)) _selected.Add(pageIdx);
            _lastClickedIndex = pageIdx;
        }
        else
        {
            _selected.Clear();
            _selected.Add(pageIdx);
            _lastClickedIndex = pageIdx;
        }

        UpdateCardHighlights();
        UpdateSummary();
    }

    private void OnCardMouseMove(int pageIdx, MouseEventArgs e)
    {
        if (_isBusy || _engine is null || pageIdx < 0 || pageIdx >= _cards.Count) return;
        if (e.LeftButton != MouseButtonState.Pressed || _dragFromIndex != pageIdx || _isDragging) return;
        if ((e.GetPosition(this) - _dragStartPt).Length < 8.0) return;

        _isDragging = true;
        DragDrop.DoDragDrop(_cards[pageIdx].Outer, new DataObject("KoraKagazPageIdx", pageIdx), DragDropEffects.Move);
        _dragFromIndex = -1;
        _isDragging = false;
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
                    _cards[idx].Image.Source = null;
            }
            node = prev;
        }
    }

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
            ShowGridMessage($"{actionName} failed: {ex.Message}", "Organize Pages", MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            _isBusy = false;
        }
    }

    private void OnCardDragVisual(int pageIdx, bool active)
    {
        if (pageIdx < 0 || pageIdx >= _cards.Count) return;
        if (active)
            _cards[pageIdx].Outer.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");
        else
            UpdateCardHighlights();
    }

    private void OnCardDrop(int targetIdx, DragEventArgs e)
    {
        UpdateCardHighlights();
        if (_engine is null || !e.Data.GetDataPresent("KoraKagazPageIdx")) return;
        if (e.Data.GetData("KoraKagazPageIdx") is not int fromIdx) return;
        if (fromIdx == targetIdx || fromIdx < 0 || fromIdx >= _engine.PageCount) return;
        _activeEditTask = RunGridEditAsync("Reorder pages", (raw, pwd) => PdfOperations.ReorderPages(raw, pwd, fromIdx, targetIdx), $"Moved page {fromIdx + 1} -> {targetIdx + 1}");
    }

    private void UpdateCardHighlights()
    {
        foreach (CardSlot c in _cards)
        {
            bool sel = _selected.Contains(c.PageIndex);
            if (sel)
            {
                c.Outer.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
                c.Outer.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            }
            else
            {
                c.Outer.BorderBrush = Brushes.Transparent;
                c.Outer.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            }
            c.Badge.FontWeight = sel ? FontWeights.Bold : FontWeights.Normal;
            c.Badge.Opacity = sel ? 1.0 : 0.8;
        }
    }

    private void UpdateSummary()
    {
        int total = _engine?.PageCount ?? 0;
        SelectionSummaryText.Text = $"{_selected.Count} of {total} selected";
    }

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleKeyboardShortcut(e.Key, Keyboard.Modifiers))
            e.Handled = true;
    }

    public bool HandleKeyboardShortcut(Key key, ModifierKeys mods)
    {
        bool ctrl = (mods & ModifierKeys.Control) == ModifierKeys.Control;
        if (key is Key.Delete or Key.Back && _selected.Count > 0)
        {
            Delete_Click(this, new RoutedEventArgs());
            return true;
        }
        if (key == Key.Escape)
        {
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
        return false;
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

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => ApplyBatchRotate(-90);
    private void RotateRight_Click(object sender, RoutedEventArgs e) => ApplyBatchRotate(90);

    private void ApplyBatchRotate(int delta)
    {
        if (_engine is null || _selected.Count == 0) return;
        List<int> pages = [.. _selected];
        _activeEditTask = RunGridEditAsync("Rotate", (raw, pwd) => PdfOperations.RotatePages(raw, pwd, pages, delta), $"Rotated {pages.Count} page(s) by {delta}°");
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _selected.Count == 0) return;
        List<int> pages = [.. _selected];
        _activeEditTask = RunGridEditAsync("Duplicate", (raw, pwd) => PdfOperations.DuplicatePages(raw, pwd, pages), $"Duplicated {pages.Count} page(s)");
    }

    private void InsertBlank_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        int insertAt = _selected.Count > 0 ? _selected.Max() + 1 : _engine.PageCount;
        _activeEditTask = RunGridEditAsync("Insert Blank Page", (raw, pwd) => PdfOperations.InsertBlankPage(raw, pwd, insertAt), $"Inserted blank page at position {insertAt + 1}");
    }

    private void Insert_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        int insertAt = _selected.Count > 0 ? _selected.Max() + 1 : _engine.PageCount;
        InsertPagesRequested?.Invoke(insertAt);
    }

    private void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _selected.Count == 0) return;
        ExtractPagesRequested?.Invoke(_selected.OrderBy(i => i).ToList());
    }

    private void Reverse_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _engine.PageCount < 2) return;
        _activeEditTask = RunGridEditAsync("Reverse", (raw, pwd) => PdfOperations.ReversePages(raw, pwd), "Reversed page order");
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _selected.Count == 0) return;
        if (_selected.Count >= _engine.PageCount)
        {
            ShowGridMessage("You must keep at least 1 page in the document.", "Organize Pages", MessageBoxImage.Information);
            return;
        }
        List<int> pages = [.. _selected];
        _activeEditTask = RunGridEditAsync("Delete", (raw, pwd) => PdfOperations.DeletePages(raw, pwd, pages), $"Deleted {pages.Count} page(s)");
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
        _renderedCards.Clear();
        _cardLru.Clear();
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = null;
        BuildCards();
        UpdateCardHighlights();
        _ = RenderVisibleCardsAsync();
    }

    private void ShowGridMessage(string message, string caption, MessageBoxImage icon)
    {
        if (Window.GetWindow(this) is Window owner)
            MessageBox.Show(owner, message, caption, MessageBoxButton.OK, icon);
        else
            MessageBox.Show(message, caption, MessageBoxButton.OK, icon);
    }

    private void Done_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
