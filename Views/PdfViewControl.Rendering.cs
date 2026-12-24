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

public partial class PdfViewControl
{

    private async Task LoadStickyNotesAsync(PdfEngine engine, CancellationToken ct)
    {
        try
        {
            var all = await Task.Run(() => engine.ReadAllAnnotations(), ct);
            if (ct.IsCancellationRequested || _engine != engine) return;
            _annotations = all;
            _stickyNotes = all
                .Where(a => a.Kind == PdfAnnotKind.StickyNote)
                .Select(a => new StickyNoteInfo(a.PageIndex, a.AnnotIndex, a.Rect, a.Author, a.Contents))
                .ToList();
            RebuildCommentsSidebar();
            if (all.Count > 0)
                RedrawAllAnnotOverlays();
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { AppLogger.Warn("Viewer", "Background annotation load skipped", ex.Message); }
    }

    private void PrewarmCurrentPageTextAsync() => _ = PrewarmPageTextAsync(_currentPage - 1);

    private async Task PrewarmPageTextAsync(int pageIdx)
    {
        PdfEngine? engine = _engine;
        CancellationTokenSource? cts = _docCts;
        if (engine is null || cts is null) return;
        if (pageIdx < 0 || pageIdx >= engine.PageCount) return;
        if (engine.TryGetCachedTextLayout(pageIdx, out _)) return;
        if (!_prewarmingTextPages.Add(pageIdx)) return;

        try
        {
            CancellationToken ct = cts.Token;
            await Task.Run(() => engine.GetTextLayout(pageIdx), ct);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { AppLogger.Warn("Viewer", "Background text prewarm skipped", ex.Message); }
        finally
        {
            if (ReferenceEquals(_engine, engine))
                _prewarmingTextPages.Remove(pageIdx);
        }
    }

    private async Task LoadDocumentMetadataAsync(PdfEngine engine, CancellationToken ct)
    {
        try
        {
            var (bookmarks, formFields, xfaForm) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                List<BookmarkItem> bm = engine.GetBookmarks();
                ct.ThrowIfCancellationRequested();
                List<PdfFormFieldInfo> ff = engine.HasInteractiveForm ? engine.ReadFormFields() : [];
                ct.ThrowIfCancellationRequested();
                XfaFormInfo? xfa = engine.HasXfaForm ? PdfXfaService.ParseXfa(engine.RawBytes, engine.OpenedPassword) : null;
                return (bm, ff, xfa);
            }, ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, engine)) return;

            BookmarkTree.ItemsSource = bookmarks;
            NoBookmarksText.Visibility = bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _formFields = formFields;
            _xfaForm = xfaForm;
            UpdateFormBanner();
            UpdateXfaBanner();
            if (_formFields.Count > 0) RedrawAllAnnotOverlays();
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { AppLogger.Warn("Viewer", "Background metadata load skipped", ex.Message); }
    }

    private void LoadBookmarks()
    {
        var items = _engine!.GetBookmarks();
        BookmarkTree.ItemsSource = items;
        NoBookmarksText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSlotSizes()
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        for (int i = 0; i < _slots.Count; i++)
        {
            (double w, double h, _, _) = GetSnappedPageSize(i, dpi);
            _slots[i].Surface.Width = w;
            _slots[i].Surface.Height = h;
            _slots[i].HasCoordMap = false;
            _slots[i].SelectionBox.Visibility = Visibility.Collapsed;
        }

        double y = PagesTopMargin;
        if (_layoutMode == PdfPageLayoutMode.TwoPageSpread && _slots.Count >= 2)
        {
            for (int i = 0; i < _slots.Count; i += 2)
            {
                _slotTops[i] = y;
                double rowH = _slots[i].Surface.Height + 2.0;
                if (i + 1 < _slots.Count)
                {
                    _slotTops[i + 1] = y;
                    rowH = Math.Max(rowH, _slots[i + 1].Surface.Height + 2.0);
                }
                y += rowH + PageGap;
            }
        }
        else
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                _slotTops[i] = y;
                y += _slots[i].Surface.Height + PageGap + 2.0;
            }
        }
    }

    private void ClearRenderedPages(bool blankBitmaps = false)
    {
        if (blankBitmaps)
        {
            foreach (int idx in _renderedPages)
                _slots[idx].Image.Source = null;
        }
        _renderedPages.Clear();
        _lruPages.Clear();
    }

    private void UpdateCurrentPageFromScroll()
    {
        if (_slots.Count == 0) return;

        double viewTop = PageScroller.VerticalOffset;
        double viewH = Math.Max(200, PageScroller.ViewportHeight);
        double probeY = viewTop + viewH * 0.35;

        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_slotTops[mid] <= probeY) lo = mid;
            else hi = mid - 1;
        }

        int bestIdx = lo;
        double viewBottom = viewTop + viewH;
        double bestOverlap = PageOverlap(lo, viewTop, viewBottom);
        if (lo + 1 < _slots.Count && PageOverlap(lo + 1, viewTop, viewBottom) > bestOverlap)
            bestIdx = lo + 1;

        // In Two-Page Spread, both pages in a row share the same Y; report the left page of the pair (1, 3, 5...).
        if (_layoutMode == PdfPageLayoutMode.TwoPageSpread)
            bestIdx = (bestIdx / 2) * 2;

        SetActivePage(bestIdx + 1, scrollSidebar: true);
    }

    private double PageOverlap(int idx, double viewTop, double viewBottom)
    {
        double top = _slotTops[idx];
        double bottom = top + _slots[idx].Surface.Height;
        return Math.Min(bottom, viewBottom) - Math.Max(top, viewTop);
    }

    private void SetActivePage(int oneBasedPage, bool scrollSidebar)
    {
        int clamped = Math.Clamp(oneBasedPage, 1, Math.Max(1, _slots.Count));
        if (clamped == _currentPage && _highlightedThumbIndex == clamped - 1)
            return;

        bool changed = clamped != _currentPage;
        _currentPage = clamped;
        HighlightActiveThumb(_currentPage - 1, scrollSidebar);
        if (changed)
            StateChanged?.Invoke();
    }

    private void HighlightActiveThumb(int pageIdx, bool scrollSidebar)
    {
        if (pageIdx < 0 || pageIdx >= _thumbs.Count) return;

        if (_highlightedThumbIndex != pageIdx)
        {
            if (_highlightedThumbIndex >= 0 && _highlightedThumbIndex < _thumbs.Count)
            {
                ThumbSlot prev = _thumbs[_highlightedThumbIndex];
                prev.Outer.BorderBrush = Brushes.Transparent;
                prev.Outer.Background = Brushes.Transparent;
                prev.Label.FontWeight = FontWeights.Normal;
                prev.Label.Opacity = 0.78;
            }

            _cachedAccentBrush ??= TryFindResource("AccentFillColorDefaultBrush") as Brush
                ?? TryFindResource("SystemAccentColorPrimaryBrush") as Brush
                ?? Brushes.DodgerBlue;
            _cachedThumbActiveBg ??= TryFindResource("SubtleFillColorSecondaryBrush") as Brush
                ?? new SolidColorBrush(Color.FromArgb(40, 56, 152, 255));
            Brush accent = _cachedAccentBrush;
            Brush activeBg = _cachedThumbActiveBg;

            ThumbSlot cur = _thumbs[pageIdx];
            cur.Outer.BorderBrush = accent;
            cur.Outer.Background = activeBg;
            cur.Label.FontWeight = FontWeights.Bold;
            cur.Label.Opacity = 1.0;
            _highlightedThumbIndex = pageIdx;
        }

        if (scrollSidebar && _sidebarVisible)
            ScrollThumbIntoView(pageIdx);
    }

    private void ScrollThumbIntoView(int pageIdx)
    {
        if (!_sidebarVisible || pageIdx < 0 || pageIdx >= _thumbs.Count) return;

        ThumbSlot slot = _thumbs[pageIdx];
        double top = _thumbTops[pageIdx];
        double height = slot.EstimatedHeight;
        if (slot.Outer.ActualHeight > 0 && slot.Outer.IsDescendantOf(ThumbPanel))
        {
            top = slot.Outer.TransformToAncestor(ThumbPanel).Transform(new Point(0, 0)).Y;
            height = slot.Outer.ActualHeight;
        }

        double viewTop = ThumbScroller.VerticalOffset;
        double viewH = ThumbScroller.ViewportHeight;
        if (viewH <= 0) return;

        if (top < viewTop + 8 || top + height > viewTop + viewH - 8)
        {
            double target = Math.Max(0, top - (viewH - height) / 2.0);
            ThumbScroller.ScrollToVerticalOffset(target);
            ScheduleThumbRender();
        }
    }

    private void SchedulePageRender()
    {
        if (_engine is null) return;
        if (!_renderTimer.IsEnabled) _renderTimer.Start();
    }

    private void ScheduleThumbRender()
    {
        if (_engine is null || !_sidebarVisible) return;
        if (!_thumbTimer.IsEnabled) _thumbTimer.Start();
    }

    private bool IsFastScrolling()
        => _scrollVelocityDipPerSec > 2600.0 && (Environment.TickCount64 - _lastScrollEventMs) < 110;

    private List<int> GetVisiblePageIndices(double padPx)
    {
        var visible = new List<int>();
        if (_slots.Count == 0) return visible;

        double viewTop = PageScroller.VerticalOffset - padPx;
        double viewBottom = PageScroller.VerticalOffset + Math.Max(400, PageScroller.ViewportHeight) + padPx;

        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_slotTops[mid] + _slots[mid].Surface.Height < viewTop) lo = mid + 1;
            else hi = mid;
        }

        for (int i = lo; i < _slots.Count; i++)
        {
            if (_slotTops[i] > viewBottom) break;
            if (_slotTops[i] + _slots[i].Surface.Height >= viewTop)
                visible.Add(i);
        }

        // Render the page directly in front of the user before off-screen buffer neighbors.
        int anchor = _currentPage - 1;
        visible.Sort((a, b) => Math.Abs(a - anchor).CompareTo(Math.Abs(b - anchor)));
        return visible;
    }

    private async Task PumpVisiblePagesAsync()
    {
        if (_isRenderingPages)
        {
            _renderAgainRequested = true;
            return;
        }
        _isRenderingPages = true;
        try
        {
            do
            {
                _renderAgainRequested = false;
                if (_engine is null || _slots.Count == 0 || _docCts is null) break;

                CancellationToken ct = _docCts.Token;
                PdfEngine engine = _engine;
                int rot = _rotationSteps;
                double zoomSnapshot = _zoom;
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                bool fast = IsFastScrolling();
                double pad = fast ? 80.0 : 600.0;
                List<int> visible = GetVisiblePageIndices(pad);

                foreach (int idx in visible)
                {
                    if (ct.IsCancellationRequested || _engine != engine || Math.Abs(_zoom - zoomSnapshot) > 0.001 || _rotationSteps != rot)
                        break;

                    if (_renderedPages.Contains(idx))
                    {
                        TouchLru(_lruPages, idx);
                        continue;
                    }

                    double recheckPad = IsFastScrolling() ? 120.0 : 700.0;
                    double curTop = PageScroller.VerticalOffset - recheckPad;
                    double curBottom = PageScroller.VerticalOffset + Math.Max(400, PageScroller.ViewportHeight) + recheckPad;
                    if (_slotTops[idx] + _slots[idx].Surface.Height < curTop || _slotTops[idx] > curBottom)
                        continue;

                    // Exact 1:1 physical device-pixel rendering with PDFium FPDF_LCD_TEXT (ClearType RGB subpixel text)
                    // + FPDF_RENDER_FORCEHALFTONE (bicubic image scaling) + NearestNeighbor 1:1 blit (zero WPF resampling blur).
                    double dipW = _slots[idx].Surface.Width;
                    double dipH = _slots[idx].Surface.Height;
                    int pxW = Math.Max(32, (int)Math.Round(dipW * dpi.DpiScaleX));
                    int pxH = Math.Max(32, (int)Math.Round(dipH * dpi.DpiScaleY));
                    bool isNative1To1 = true;

                    // Hardware-adaptive bitmap cap bounds RAM smoothly across low/mid/high devices.
                    int maxCapPx = HardwareProfile.Current.MaxBitmapSidePx;
                    int maxSide = Math.Max(pxW, pxH);
                    if (maxSide > maxCapPx)
                    {
                        double shrink = (double)maxCapPx / maxSide;
                        pxW = Math.Max(32, (int)Math.Round(pxW * shrink));
                        pxH = Math.Max(32, (int)Math.Round(pxH * shrink));
                        isNative1To1 = false;
                    }
                    double renderDpi = 96.0 * (pxW / Math.Max(1.0, dipW));

                    try
                    {
                        bool night = _nightPages;
                        (BitmapSource bmp, PageCoordMap coordMap) = await Task.Run(() =>
                        {
                            BitmapSource b = engine.RenderPage(idx, pxW, pxH, rot, renderDpi, forPrint: false, lcdText: isNative1To1 && !night, nightMode: night);
                            PageCoordMap cm = engine.GetPageCoordMap(idx, dipW, dipH, rot);
                            return (b, cm);
                        }, ct);
                        if (ct.IsCancellationRequested || _engine != engine || Math.Abs(_zoom - zoomSnapshot) > 0.001 || _rotationSteps != rot)
                            break;

                        _slots[idx].CoordMap = coordMap;
                        _slots[idx].MapW = dipW;
                        _slots[idx].MapH = dipH;
                        _slots[idx].MapRot = rot;
                        _slots[idx].HasCoordMap = coordMap.IsValid;
                        RenderOptions.SetBitmapScalingMode(_slots[idx].Image, isNative1To1 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
                        _slots[idx].Image.Source = bmp;
                        _renderedPages.Add(idx);
                        TouchLru(_lruPages, idx);
                        EvictPagesIfNeeded(visible);
                        RedrawSearchOverlayForPage(idx);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }
            while (_renderAgainRequested && _engine is not null);
        }
        finally
        {
            _isRenderingPages = false;
        }
    }

    private async Task PumpVisibleThumbsAsync()
    {
        if (_isRenderingThumbs)
        {
            _thumbAgainRequested = true;
            return;
        }
        _isRenderingThumbs = true;
        try
        {
            do
            {
                _thumbAgainRequested = false;
                if (_engine is null || !_sidebarVisible || _thumbs.Count == 0 || _docCts is null) break;

                CancellationToken ct = _docCts.Token;
                PdfEngine engine = _engine;
                double viewTop = ThumbScroller.VerticalOffset - 260;
                double viewBottom = ThumbScroller.VerticalOffset + Math.Max(400, ThumbScroller.ViewportHeight) + 260;

                if (IsFastScrolling()) break;

                var visibleThumbs = new List<int>();
                for (int i = 0; i < _thumbs.Count; i++)
                {
                    double top = _thumbTops[i];
                    if (top > viewBottom) break;
                    if (top + _thumbs[i].EstimatedHeight >= viewTop)
                        visibleThumbs.Add(i);
                }
                int thumbAnchor = _currentPage - 1;
                visibleThumbs.Sort((a, b) => Math.Abs(a - thumbAnchor).CompareTo(Math.Abs(b - thumbAnchor)));

                foreach (int idx in visibleThumbs)
                {
                    if (ct.IsCancellationRequested || _engine != engine || !_sidebarVisible || IsFastScrolling()) break;
                    if (_renderedThumbs.Contains(idx))
                    {
                        TouchLru(_lruThumbs, idx);
                        continue;
                    }

                    ThumbSlot t = _thumbs[idx];
                    try
                    {
                        DpiScale tDpi = VisualTreeHelper.GetDpi(this);
                        int tw = Math.Clamp((int)Math.Round(t.Width * tDpi.DpiScaleX * 2.0), 200, 560);
                        int th = Math.Clamp((int)Math.Round(t.Height * tDpi.DpiScaleY * 2.0), 120, 760);
                        double tdpi = Math.Clamp(96.0 * tDpi.DpiScaleX * 2.0, 192.0, 320.0);
                        BitmapSource bmp = await Task.Run(() => engine.RenderPage(t.PageIndex, tw, th, 0, tdpi, forPrint: false, lcdText: false), ct);
                        if (ct.IsCancellationRequested || _engine != engine) break;
                        t.Image.Source = bmp;
                        _renderedThumbs.Add(idx);
                        TouchLru(_lruThumbs, idx);
                        EvictThumbsIfNeeded(visibleThumbs);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }
            while (_thumbAgainRequested && _engine is not null && _sidebarVisible);
        }
        finally
        {
            _isRenderingThumbs = false;
        }
    }

    private static void TouchLru(LinkedList<int> lru, int idx)
    {
        lru.Remove(idx);
        lru.AddFirst(idx);
    }

    private void EvictPagesIfNeeded(List<int> keepVisible)
    {
        LinkedListNode<int>? node = _lruPages.Last;
        while (_lruPages.Count > MaxCachedPages && node is not null)
        {
            LinkedListNode<int>? prev = node.Previous;
            int idx = node.Value;
            if (!keepVisible.Contains(idx))
            {
                _lruPages.Remove(node);
                _renderedPages.Remove(idx);
                if (idx >= 0 && idx < _slots.Count)
                    _slots[idx].Image.Source = null;
            }
            node = prev;
        }
    }

    public void TrimMemoryCaches()
    {
        EvictPagesIfNeeded([]);
        EvictThumbsIfNeeded([]);
    }

    private void EvictThumbsIfNeeded(List<int> keepVisible)
    {
        LinkedListNode<int>? node = _lruThumbs.Last;
        while (_lruThumbs.Count > MaxCachedThumbs && node is not null)
        {
            LinkedListNode<int>? prev = node.Previous;
            int idx = node.Value;
            if (!keepVisible.Contains(idx))
            {
                _lruThumbs.Remove(node);
                _renderedThumbs.Remove(idx);
                if (idx >= 0 && idx < _thumbs.Count)
                    _thumbs[idx].Image.Source = null;
            }
            node = prev;
        }
    }

    private async Task HandleSearchAdvanceAsync(int delta)
    {
        _liveSearchTimer.Stop();
        string q = SearchInput.Text.Trim();
        bool matchCase = MatchCaseToggle.IsChecked == true;
        bool wholeWord = WholeWordToggle.IsChecked == true;
        bool useRegex = RegexToggle.IsChecked == true;
        bool allTabs = AllTabsSearchToggle.IsChecked == true;
        if (!string.Equals(q, _lastSearchQuery, StringComparison.Ordinal) ||
            matchCase != _lastSearchMatchCase ||
            wholeWord != _lastSearchWholeWord ||
            useRegex != _lastSearchRegex ||
            allTabs != _lastSearchAllTabs)
        {
            await RunSearchAsync(jumpToFirst: true);
            return;
        }
        if (_matches.Count == 0) return;
        _activeMatchIndex = (_activeMatchIndex + delta + _matches.Count) % _matches.Count;
        UpdateSearchDisplay(jumpToActive: true);
    }

    private async Task RunSearchAsync(bool jumpToFirst)
    {
        _liveSearchTimer.Stop();
        if (_engine is null) return;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        CancellationToken ct = _searchCts.Token;

        string q = SearchInput.Text.Trim();
        bool matchCase = MatchCaseToggle.IsChecked == true;
        bool wholeWord = WholeWordToggle.IsChecked == true;
        bool useRegex = RegexToggle.IsChecked == true;
        bool allTabs = AllTabsSearchToggle.IsChecked == true;
        _lastSearchQuery = q;
        _lastSearchMatchCase = matchCase;
        _lastSearchWholeWord = wholeWord;
        _lastSearchRegex = useRegex;
        _lastSearchAllTabs = allTabs;

        if (string.IsNullOrEmpty(q))
        {
            _matches = [];
            _allTabMatches = [];
            _activeMatchIndex = -1;
            UpdateSearchDisplay(jumpToActive: false);
            RebuildSearchResultsList();
            return;
        }

        // Validate regex syntax upfront with friendly feedback instead of silently failing
        if (useRegex)
        {
            try
            {
                _ = new System.Text.RegularExpressions.Regex(q, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException rxEx)
            {
                SearchCountText.Text = "Regex!";
                ShowToast($"Invalid regex: {rxEx.Message}");
                return;
            }
        }

        SearchCountText.Text = "...";
        PdfEngine engine = _engine;
        IReadOnlyList<(string FilePath, string FileName, PdfEngine Engine)>? openTabs = allTabs ? OpenTabsSearchProvider?.Invoke() : null;
        try
        {
            var (localFound, combinedFound) = await Task.Run(() =>
            {
                List<SearchMatch> curHits = engine.SearchAdvanced(q, matchCase, wholeWord, useRegex, ct);
                if (!allTabs || openTabs is null || openTabs.Count <= 1)
                    return (curHits, curHits);

                var allHits = new List<SearchMatch>(curHits.Count * 2);
                foreach (var (fp, fn, tabEng) in openTabs)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        List<SearchMatch> hits = ReferenceEquals(tabEng, engine)
                            ? curHits
                            : tabEng.SearchAdvanced(q, matchCase, wholeWord, useRegex, ct);
                        foreach (SearchMatch h in hits)
                        {
                            allHits.Add(h with { TabFileName = fn, TabFilePath = fp });
                            if (allHits.Count >= 2500) break;
                        }
                    }
                    catch (ObjectDisposedException) { }
                    if (allHits.Count >= 2500) break;
                }
                return (curHits, allHits);
            }, ct);
            if (ct.IsCancellationRequested || _engine != engine) return;

            _matches = localFound;
            _allTabMatches = combinedFound;
            _activeMatchIndex = _matches.Count > 0 ? 0 : -1;
            UpdateSearchDisplay(jumpToActive: jumpToFirst);
            RebuildSearchResultsList();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void RebuildSearchResultsList()
    {
        if (SearchResultsList is null || SearchResultsSummaryText is null) return;
        bool multiTab = AllTabsSearchToggle.IsChecked == true;
        List<SearchMatch> source = multiTab ? _allTabMatches : _matches;

        _suppressSearchListSelection = true;
        try
        {
            SearchResultsList.Items.Clear();
            int displayCap = Math.Min(source.Count, 300);
            for (int i = 0; i < displayCap; i++)
            {
                SearchMatch m = source[i];
                string prefix = multiTab && !string.IsNullOrWhiteSpace(m.TabFileName)
                    ? $"[{m.TabFileName}]  p.{m.PageIndex + 1}"
                    : $"Page {m.PageIndex + 1}";
                string snip = string.IsNullOrWhiteSpace(m.Snippet) ? m.Query : m.Snippet;
                var row = new DockPanel { LastChildFill = true };
                var badge = new TextBlock
                {
                    Text = prefix,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.2,
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                badge.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentBrush");
                DockPanel.SetDock(badge, Dock.Left);
                row.Children.Add(badge);
                row.Children.Add(new TextBlock
                {
                    Text = snip,
                    FontSize = 11.6,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                SearchResultsList.Items.Add(new ListBoxItem { Content = row, Tag = i, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 0, 3) });
            }

            if (multiTab)
            {
                int tabCount = source.Select(x => x.TabFilePath ?? x.TabFileName ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count();
                SearchResultsSummaryText.Text = source.Count == 0
                    ? "0 matches across open tabs"
                    : $"{source.Count} match(es) across {tabCount} tab(s)" + (source.Count > displayCap ? $" (showing first {displayCap})" : "");
            }
            else
            {
                SearchResultsSummaryText.Text = source.Count == 0
                    ? "0 matches in current document"
                    : $"{source.Count} match(es) in current document" + (source.Count > displayCap ? $" (showing first {displayCap})" : "");
            }
        }
        finally
        {
            _suppressSearchListSelection = false;
        }
    }

    private void SearchResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSearchListSelection || SearchResultsList.SelectedItem is not ListBoxItem lbi || lbi.Tag is not int idx)
            return;
        bool multiTab = AllTabsSearchToggle.IsChecked == true;
        List<SearchMatch> source = multiTab ? _allTabMatches : _matches;
        if (idx < 0 || idx >= source.Count) return;

        SearchMatch match = source[idx];
        if (multiTab && !string.IsNullOrWhiteSpace(match.TabFilePath) &&
            !string.Equals(match.TabFilePath, _engine?.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            CrossTabSearchMatchRequested?.Invoke(match.TabFilePath, match);
            return;
        }

        int localIdx = multiTab
            ? _matches.FindIndex(m => m.PageIndex == match.PageIndex && m.Rects.Count > 0 && match.Rects.Count > 0 && Math.Abs(m.Rects[0].Top - match.Rects[0].Top) < 1.5 && Math.Abs(m.Rects[0].Left - match.Rects[0].Left) < 1.5)
            : idx;
        if (localIdx >= 0 && localIdx < _matches.Count)
        {
            _activeMatchIndex = localIdx;
            UpdateSearchDisplay(jumpToActive: true);
        }
        else
        {
            ScrollToPage(match.PageIndex + 1);
        }
    }

    private void UpdateSearchDisplay(bool jumpToActive)
    {
        SearchCountText.Text = _matches.Count == 0 ? "0 / 0" : $"{_activeMatchIndex + 1} / {_matches.Count}";
        RedrawAllSearchOverlays();

        if (jumpToActive && _activeMatchIndex >= 0 && _activeMatchIndex < _matches.Count && _engine is not null)
        {
            SearchMatch m = _matches[_activeMatchIndex];
            double offsetY = 0;
            if (m.Rects.Count > 0 && m.PageIndex < _slots.Count)
            {
                PageSlot slot = _slots[m.PageIndex];
                PageCoordMap map = GetOrBuildCoordMap(slot);
                if (map.IsValid)
                {
                    Rect r = map.PdfRectToDip(m.Rects[0]);
                    if (!r.IsEmpty)
                        offsetY = Math.Max(0, r.Top - Math.Max(80, PageScroller.ViewportHeight * 0.25));
                }
            }
            ScrollToPage(m.PageIndex + 1, offsetY);
        }
    }

    private void RedrawAllSearchOverlays()
    {
        for (int i = 0; i < _slots.Count; i++)
            RedrawSearchOverlayForPage(i);
    }

    private void RedrawSearchOverlayForPage(int pageIdx)
    {
        if (_engine is null || pageIdx < 0 || pageIdx >= _slots.Count) return;
        PageSlot slot = _slots[pageIdx];
        slot.SearchLayer.Children.Clear();
        if (_matches.Count == 0) return;

        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;

        for (int m = 0; m < _matches.Count; m++)
        {
            if (_matches[m].PageIndex != pageIdx) continue;
            Brush fill = (m == _activeMatchIndex) ? ActiveMatchBrush : OtherMatchBrush;
            foreach (PdfRect pr in _matches[m].Rects)
            {
                Rect r = map.PdfRectToDip(pr);
                if (r.IsEmpty) continue;
                var box = new Rectangle
                {
                    Width = r.Width + 2.0,
                    Height = r.Height + 2.0,
                    Fill = fill,
                    RadiusX = 2,
                    RadiusY = 2,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(box, Math.Max(0, r.Left - 1.0));
                Canvas.SetTop(box, Math.Max(0, r.Top - 1.0));
                slot.SearchLayer.Children.Add(box);
            }
        }
    }

    public void ShowToast(string message)
    {
        SelectionToastText.Text = message;
        SelectionToast.Visibility = Visibility.Visible;
        MotionEffects.FadeSlideIn(SelectionToast, fromY: 4.0, durationMs: 120);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        SelectionToast.Visibility = Visibility.Collapsed;
    }

    private void ResetPendingWork()
    {
        StopScrollChase();
        _renderTimer.Stop();
        _thumbTimer.Stop();
        _resizeRefitTimer.Stop();
        _liveSearchTimer.Stop();
        _dragAutoScrollTimer.Stop();
        _scrollSettleTimer.Stop();
        _toastTimer.Stop();
        _dscHoverTimer.Stop();
        _scrollVelocityDipPerSec = 0;
        _docCts?.Cancel();
        _docCts?.Dispose();
        _docCts = null;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
    }

    /// <summary>
    /// Computes vertical scroll distance in DIPs:
    /// normal wheel notches match standard Windows apps (~185 DIPs at 3-line setting),
    /// while rapid wheel flicks ramp smoothly up to ~8x speed.
    /// </summary>
    internal static double ComputeWheelStep(int wheelDelta, long dtMs, ref int lastSign, ref double burst, double baseDipPerNotch = 185.0)
    {
        if (wheelDelta == 0) return 0;
        int sign = wheelDelta > 0 ? 1 : -1;
        double notches = Math.Abs(wheelDelta) / 120.0;

        if (sign != lastSign || dtMs > 175)
        {
            burst = 0.0;
        }
        else
        {
            double speed = Math.Clamp((175.0 - dtMs) / 175.0, 0.0, 1.0);
            burst = Math.Clamp(burst + speed * Math.Min(notches, 2.0) * 0.26, 0.0, 1.0);
        }

        lastSign = sign;
        double multiplier = 1.0 + 3.2 * burst * burst;
        return -sign * notches * baseDipPerNotch * multiplier;
    }

    private void StartScrollChase()
    {
        if (_scrollChaseActive) return;
        _scrollChaseActive = true;
        _lastChaseTickMs = Environment.TickCount64;
        CompositionTarget.Rendering += OnScrollChaseFrame;
    }

    private void StopScrollChase()
    {
        if (!_scrollChaseActive) return;
        _scrollChaseActive = false;
        _lastAppliedChaseY = double.NaN;
        CompositionTarget.Rendering -= OnScrollChaseFrame;
        _wheelBurst = 0.0;
    }

    private void OnScrollChaseFrame(object? sender, EventArgs e)
    {
        if (_engine is null || !_scrollChaseActive)
        {
            StopScrollChase();
            return;
        }

        long now = Environment.TickCount64;
        double dtSec = Math.Clamp((now - _lastChaseTickMs) / 1000.0, 0.004, 0.05);
        _lastChaseTickMs = now;

        double maxY = PageScroller.ScrollableHeight;
        _targetScrollY = Math.Clamp(_targetScrollY, 0.0, maxY);
        double curY = PageScroller.VerticalOffset;
        double diff = _targetScrollY - curY;

        double nextY;
        bool done = Math.Abs(diff) < 0.75;
        if (done)
        {
            double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
            nextY = Math.Clamp(SnapToDevicePixel(_targetScrollY, scaleY), 0.0, maxY);
        }
        else
        {
            // Critically damped exponential chase: butter-smooth across 60/120/144Hz monitors.
            double alpha = 1.0 - Math.Exp(-dtSec * 24.0);
            nextY = curY + diff * alpha;
        }

        _lastAppliedChaseY = nextY;
        PageScroller.ScrollToVerticalOffset(nextY);

        if (done)
            StopScrollChase();
    }

    internal static bool IsExternalScrollJump(bool chaseActive, double lastAppliedChaseY, double actualOffset)
        => chaseActive && !double.IsNaN(lastAppliedChaseY) && Math.Abs(actualOffset - lastAppliedChaseY) > 4.0;

    private void PageScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) > 0.5 || Math.Abs(e.HorizontalChange) > 0.5) HideDscHoverTip();
        if (_engine is null) return;

        // WPF fires ScrollChanged asynchronously after ScrollToVerticalOffset; only cancel chase on a real external jump (scrollbar drag / PgDn).
        if (IsExternalScrollJump(_scrollChaseActive, _lastAppliedChaseY, e.VerticalOffset))
            StopScrollChase();

        if (Math.Abs(e.VerticalChange) > 0.5 || Math.Abs(e.HorizontalChange) > 0.5)
        {
            HideSelectionActionBar();
            if (_selectedAnnot is PdfAnnotInfo selS)
                PositionAnnotActionBar(selS);
        }

        if (Math.Abs(e.VerticalChange) > 0.1)
        {
            long now = Environment.TickCount64;
            long dt = Math.Max(8, now - _lastScrollEventMs);
            _lastScrollEventMs = now;
            double instVel = Math.Abs(e.VerticalChange) / (dt / 1000.0);
            _scrollVelocityDipPerSec = _scrollVelocityDipPerSec * 0.4 + instVel * 0.6;
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Start();
        }

        UpdateCurrentPageFromScroll();
        SchedulePageRender();
    }

    private void PageScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_engine is null) return;
        if (IsSelectionActionBarVisible && HasCharSelection())
            PositionSelectionActionBar();
        if (_selectedAnnot is PdfAnnotInfo selR)
            PositionAnnotActionBar(selR);
        if (_fitMode == PdfFitMode.None) return;
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 2.0 ||
            (_fitMode == PdfFitMode.FitPage && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 2.0))
        {
            _resizeRefitTimer.Stop();
            _resizeRefitTimer.Start();
        }
    }

    private void ThumbScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_engine is null) return;
        ScheduleThumbRender();
    }

    private void ThumbScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_engine is null || !_sidebarVisible) return;
        ScheduleThumbRender();
    }

    private void PageScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_engine is null) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            Point mouseInViewport = e.GetPosition(PageScroller);
            double notches = Math.Clamp(e.Delta / 120.0, -3.0, 3.0);
            double factor = Math.Pow(1.12, notches);
            SetZoom(_zoom * factor, mouseInViewport, PdfFitMode.None);
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            e.Handled = true;
            ScrollHorizontalBy(-e.Delta * 0.90);
            return;
        }

        e.Handled = true;
        bool isPrecisionTouchpad = Math.Abs(e.Delta) < 120 || (e.Delta % 120) != 0;
        if (isPrecisionTouchpad)
        {
            StopScrollChase();
            double scaleY = VisualTreeHelper.GetDpi(this).DpiScaleY;
            double rawY = Math.Clamp(PageScroller.VerticalOffset - e.Delta * 0.90, 0.0, PageScroller.ScrollableHeight);
            double nextY = Math.Clamp(SnapToDevicePixel(rawY, scaleY), 0.0, PageScroller.ScrollableHeight);
            PageScroller.ScrollToVerticalOffset(nextY);
            return;
        }

        long now = Environment.TickCount64;
        long dt = _lastWheelTickMs == 0 ? 1000 : Math.Max(1, now - _lastWheelTickMs);
        _lastWheelTickMs = now;

        int sysLines = Math.Clamp(SystemParameters.WheelScrollLines, 1, 10);
        double baseDip = Math.Max(96.0, sysLines * 36.0);
        double step = ComputeWheelStep(e.Delta, dt, ref _lastWheelSign, ref _wheelBurst, baseDip);
        double baseY = _scrollChaseActive ? _targetScrollY : PageScroller.VerticalOffset;
        _targetScrollY = Math.Clamp(baseY + step, 0.0, PageScroller.ScrollableHeight);
        StartScrollChase();
    }

    private void BookmarkTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is BookmarkItem bm && bm.PageIndex >= 0)
            ScrollToPage(bm.PageIndex + 1);
    }

    private void BookmarkTree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Re-clicking an already-selected bookmark must still jump back to its target page after scrolling away
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur is not null && cur is not TreeViewItem)
            cur = VisualTreeHelper.GetParent(cur);
        if (cur is TreeViewItem tvi && tvi.IsSelected && tvi.DataContext is BookmarkItem bm && bm.PageIndex >= 0)
            ScrollToPage(bm.PageIndex + 1);
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchBar.Visibility != Visibility.Visible || _engine is null) return;
        _liveSearchTimer.Stop();
        if (string.IsNullOrWhiteSpace(SearchInput.Text))
            _ = RunSearchAsync(jumpToFirst: false);
        else
            _liveSearchTimer.Start();
    }

    private void SearchInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            _ = HandleSearchAdvanceAsync(shift ? -1 : 1);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSearch();
        }
    }

    private void MatchCase_Click(object sender, RoutedEventArgs e) => _ = RunSearchAsync(jumpToFirst: true);
    private void WholeWord_Click(object sender, RoutedEventArgs e) => _ = RunSearchAsync(jumpToFirst: true);
    private void Regex_Click(object sender, RoutedEventArgs e) => _ = RunSearchAsync(jumpToFirst: true);
    private void AllTabsSearch_Click(object sender, RoutedEventArgs e)
    {
        if (AllTabsSearchToggle.IsChecked == true && SearchResultsPanel.Visibility != Visibility.Visible)
        {
            SearchResultsToggle.IsChecked = true;
            SearchResultsPanel.Visibility = Visibility.Visible;
        }
        _ = RunSearchAsync(jumpToFirst: false);
    }
    private void SearchResultsToggle_Click(object sender, RoutedEventArgs e)
    {
        SearchResultsPanel.Visibility = SearchResultsToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (SearchResultsPanel.Visibility == Visibility.Visible)
            RebuildSearchResultsList();
    }
    private void SearchPrev_Click(object sender, RoutedEventArgs e) => _ = HandleSearchAdvanceAsync(-1);
    private void SearchNext_Click(object sender, RoutedEventArgs e) => _ = HandleSearchAdvanceAsync(1);
    private void SearchClose_Click(object sender, RoutedEventArgs e) => CloseSearch();

    internal void CloseSearch()
    {
        _liveSearchTimer.Stop();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        SearchBar.Visibility = Visibility.Collapsed;
        SearchResultsPanel.Visibility = Visibility.Collapsed;
        SearchResultsToggle.IsChecked = false;
        AllTabsSearchToggle.IsChecked = false;
        _matches.Clear();
        _allTabMatches.Clear();
        SearchResultsList.Items.Clear();
        _activeMatchIndex = -1;
        _lastSearchQuery = string.Empty;
        SearchCountText.Text = "0 / 0";
        RedrawAllSearchOverlays();
        PageScroller.Focus();
    }

    private static Brush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

}
