using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace KoraKagaz;

public partial class PdfViewControl
{

    private async Task LoadStickyNotesAsync(PdfEngine engine, CancellationToken ct)
    {
        try
        {
            var all = await Task.Run(() => engine.ReadAllAnnotations(), ct);
            engine.CachedAnnotations = all;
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
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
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
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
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
                engine.LoadReadingAids();
                ct.ThrowIfCancellationRequested();
                List<BookmarkItem> bm = engine.GetBookmarks();
                ct.ThrowIfCancellationRequested();
                List<PdfFormFieldInfo> ff = engine.HasInteractiveForm ? engine.ReadFormFields() : [];
                ct.ThrowIfCancellationRequested();
                XfaFormInfo? xfa = engine.HasXfaForm ? PdfXfaService.ParseXfaFromEngine(engine) : null;
                return (bm, ff, xfa);
            }, ct);

            engine.CachedBookmarks = bookmarks;
            engine.CachedFormFields = formFields;
            engine.CachedXfaForm = xfaForm;
            engine.HasCachedMetadata = true;

            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, engine)) return;

            BookmarkTree.ItemsSource = bookmarks;
            NoBookmarksText.Visibility = bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _formFields = formFields;
            _xfaForm = xfaForm;
            UpdateFormBanner();
            UpdateAttachmentsBar();
            UpdateXfaBanner();
            if (_formFields.Count > 0) RedrawAllAnnotOverlays();
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex) { AppLogger.Warn("Viewer", "Background metadata load skipped", ex.Message); }
    }

    private void LoadBookmarks()
    {
        PdfEngine? eng = _engine;
        if (eng is null)
        {
            BookmarkTree.ItemsSource = null;
            NoBookmarksText.Visibility = Visibility.Visible;
            return;
        }
        var items = eng.GetBookmarks();
        BookmarkTree.ItemsSource = items;
        NoBookmarksText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSlotSizes(bool preserveHighResPlaceholder = false)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        for (int i = 0; i < _slots.Count; i++)
        {
            (double w, double h, _, _) = GetSnappedPageSize(i, dpi);
            PageSlot s = _slots[i];
            double oldW = s.Width;
            double oldH = s.Height;
            s.Width = w;
            s.Height = h;
            s.HasCoordMap = false;
            s.HasBackingBitmap = false;
            s.HighResCropDip = Rect.Empty;
            s.HighResZoom = 0;
            if (s.IsRealized)
            {
                s.Surface.Width = w;
                s.Surface.Height = h;
                s.SelectionBox.Visibility = Visibility.Collapsed;
                if (preserveHighResPlaceholder && s.HighResImage.Source is not null && oldW > 1.0 && oldH > 1.0)
                {
                    double sx = w / oldW;
                    double sy = h / oldH;
                    double curL = Canvas.GetLeft(s.HighResImage);
                    double curT = Canvas.GetTop(s.HighResImage);
                    if (!double.IsNaN(curL)) Canvas.SetLeft(s.HighResImage, curL * sx);
                    if (!double.IsNaN(curT)) Canvas.SetTop(s.HighResImage, curT * sy);
                    if (!double.IsNaN(s.HighResImage.Width) && s.HighResImage.Width > 0) s.HighResImage.Width *= sx;
                    if (!double.IsNaN(s.HighResImage.Height) && s.HighResImage.Height > 0) s.HighResImage.Height *= sy;
                    RenderOptions.SetBitmapScalingMode(s.HighResImage, BitmapScalingMode.HighQuality);
                }
                else
                {
                    s.HighResImage.Source = null;
                }
            }
        }

        RebuildPageContainerLayout();
    }

    private void ClearRenderedPages(bool blankBitmaps = false)
    {
        if (blankBitmaps)
        {
            foreach (int idx in _realizedPages)
            {
                if (idx >= 0 && idx < _slots.Count && _slots[idx].IsRealized)
                {
                    _slots[idx].Image.Source = null;
                    _slots[idx].HighResImage.Source = null;
                    _slots[idx].HasBackingBitmap = false;
                    _slots[idx].HighResCropDip = Rect.Empty;
                    _slots[idx].HighResZoom = 0;
                }
            }
        }
        else
        {
            foreach (int idx in _realizedPages)
            {
                if (idx >= 0 && idx < _slots.Count)
                {
                    _slots[idx].HasBackingBitmap = false;
                    _slots[idx].HighResCropDip = Rect.Empty;
                    _slots[idx].HighResZoom = 0;
                }
            }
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
            bestIdx = PairStart(bestIdx);

        SetActivePage(bestIdx + 1, scrollSidebar: true);
    }

    private double PageOverlap(int idx, double viewTop, double viewBottom)
    {
        double top = _slotTops[idx];
        double bottom = top + _slots[idx].Height;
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
            if (_highlightedThumbIndex >= 0 && _highlightedThumbIndex < _thumbs.Count && _thumbs[_highlightedThumbIndex].IsRealized)
            {
                ThumbSlot prev = _thumbs[_highlightedThumbIndex];
                prev.Outer.BorderBrush = Brushes.Transparent;
                prev.Outer.Background = Brushes.Transparent;
                prev.Label.FontWeight = FontWeights.Normal;
                prev.Label.Opacity = 0.78;
            }

            _highlightedThumbIndex = pageIdx;
            if (_thumbs[pageIdx].IsRealized)
            {
                _cachedAccentBrush ??= TryFindResource("AccentFillColorDefaultBrush") as Brush
                    ?? TryFindResource("SystemAccentColorPrimaryBrush") as Brush
                    ?? Brushes.DodgerBlue;
                _cachedThumbActiveBg ??= TryFindResource("SubtleFillColorSecondaryBrush") as Brush
                    ?? new SolidColorBrush(Color.FromArgb(40, 56, 152, 255));
                ThumbSlot cur = _thumbs[pageIdx];
                cur.Outer.BorderBrush = _cachedAccentBrush;
                cur.Outer.Background = _cachedThumbActiveBg;
                cur.Label.FontWeight = FontWeights.Bold;
                cur.Label.Opacity = 1.0;
            }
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

        double viewTop = ThumbScroller.VerticalOffset;
        double viewH = ThumbScroller.ViewportHeight;
        if (viewH <= 0) return;

        if (top < viewTop + 8 || top + height > viewTop + viewH - 8)
        {
            double target = Math.Max(0, top - (viewH - height) / 2.0);
            ThumbScroller.ScrollToVerticalOffset(target);
            RealizeVisibleThumbs();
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

    // A page that takes long to draw is given up as soon as the reader has left it, so that the page they went to comes at once
    private void StopDrawingLeftPage()
    {
        if (!_isDrawingPage || _drawingPageIndex < 0 || _drawingPageIndex >= _slots.Count) return;
        double top = PageScroller.VerticalOffset, bottom = top + Math.Max(400, PageScroller.ViewportHeight), at = _slotTops[_drawingPageIndex];
        double above = _scrollsDown ? 500 : ReadAheadDip + 200, below = _scrollsDown ? ReadAheadDip + 200 : 500;
        if (at + _slots[_drawingPageIndex].Height >= top - above && at <= bottom + below) return;
        _renderAgainRequested = true;
        CancelZoomRenderCts();
    }

    // How far ahead pages are drawn: more in the direction of reading, and more the quicker it goes
    private double ReadAheadDip => Math.Clamp(_scrollVelocityDipPerSec * 0.3, 1000.0, 4000.0);

    // The small picture from the page list stands in until the page is drawn, so that no page is ever plain white
    private void ShowPreviewUntilDrawn(PageSlot slot)
    {
        if (slot.Image.Source is not null || _nightPages || _rotationSteps != 0 || slot.PageIndex >= _thumbs.Count) return;
        ThumbSlot small = _thumbs[slot.PageIndex];
        if (!small.IsRealized || small.Image.Source is not BitmapSource picture) return;
        RenderOptions.SetBitmapScalingMode(slot.Image, BitmapScalingMode.HighQuality);
        slot.Image.Source = slot.Preview = picture;
    }

    private List<int> GetVisiblePageIndices(double padPx) => GetVisiblePageIndices(padPx, padPx);

    private List<int> GetVisiblePageIndices(double padAbove, double padBelow)
    {
        var visible = new List<int>();
        if (_slots.Count == 0) return visible;

        double viewTop = PageScroller.VerticalOffset - padAbove;
        double viewBottom = PageScroller.VerticalOffset + Math.Max(400, PageScroller.ViewportHeight) + padBelow;

        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_slotTops[mid] + _slots[mid].Height < viewTop) lo = mid + 1;
            else hi = mid;
        }

        for (int i = lo; i < _slots.Count; i++)
        {
            if (_slotTops[i] > viewBottom) break;
            if (_slotTops[i] + _slots[i].Height >= viewTop)
                visible.Add(i);
        }

        // Render the page directly in front of the user before off-screen buffer neighbors.
        int anchor = _currentPage - 1;
        visible.Sort((a, b) => Math.Abs(a - anchor).CompareTo(Math.Abs(b - anchor)));
        return visible;
    }

    private Rect ComputeVisiblePageCropDip(PageSlot slot, double overscanDip)
    {
        double vpW = Math.Max(200.0, PageScroller.ViewportWidth);
        double vpH = Math.Max(200.0, PageScroller.ViewportHeight);
        double panelOriginX = PagesPanel.Margin.Left;
        if (PageScroller.ViewportWidth > PagesPanel.Width + PagesPanel.Margin.Left + PagesPanel.Margin.Right)
            panelOriginX = (PageScroller.ViewportWidth - PagesPanel.Width) * 0.5;
        double panelOriginY = PagesPanel.Margin.Top;

        double pageScreenLeft = panelOriginX + slot.Left + 1.0 - PageScroller.HorizontalOffset;
        double pageScreenTop = panelOriginY + slot.Top + 1.0 - PageScroller.VerticalOffset;

        double visL = Math.Clamp(-pageScreenLeft - overscanDip, 0.0, slot.Width);
        double visT = Math.Clamp(-pageScreenTop - overscanDip, 0.0, slot.Height);
        double visR = Math.Clamp(vpW - pageScreenLeft + overscanDip, 0.0, slot.Width);
        double visB = Math.Clamp(vpH - pageScreenTop + overscanDip, 0.0, slot.Height);
        if (visR - visL < 4.0 || visB - visT < 4.0) return Rect.Empty;
        return new Rect(visL, visT, visR - visL, visB - visT);
    }

    // Settled 1:1 physical-pixel bitmaps copy straight to LCD subpixels without Fant softening at ANY DPI (100/125/150/175/200%).
    internal static BitmapScalingMode ChooseCrispScalingMode(BitmapSource bmp, int fullPxW, int fullPxH)
        => (bmp.PixelWidth == fullPxW && bmp.PixelHeight == fullPxH)
            ? BitmapScalingMode.NearestNeighbor
            : BitmapScalingMode.HighQuality;

    private bool TryHydrateSlotFromGlobalCache(PageSlot slot, PdfEngine? engine, DpiScale dpi)
    {
        if (engine is null || !slot.IsRealized) return false;
        int fullPxW = Math.Max(32, (int)Math.Round(slot.Width * dpi.DpiScaleX));
        int fullPxH = Math.Max(32, (int)Math.Round(slot.Height * dpi.DpiScaleY));
        bool enhance = HighClaritySupersampling;

        if (!TryGetGlobalPageCache(engine.InstanceId, slot.PageIndex, fullPxW, fullPxH, _rotationSteps, _nightPages, enhance, out var cached, out bool exact))
            return false;

        if (exact)
        {
            slot.CoordMap = cached.CoordMap;
            slot.MapW = cached.MapW;
            slot.MapH = cached.MapH;
            slot.MapRot = cached.MapRot;
            slot.HasCoordMap = cached.CoordMap.IsValid;
            slot.HighResImage.Source = null;
            slot.HighResCropDip = Rect.Empty;
            slot.HighResZoom = 0;
            slot.HasBackingBitmap = true;
            RenderOptions.SetBitmapScalingMode(slot.Image, ChooseCrispScalingMode(cached.Bitmap, fullPxW, fullPxH));
            slot.Image.Source = cached.Bitmap;
            _renderedPages.Add(slot.PageIndex);
            TouchLru(_lruPages, slot.PageIndex);
            return true;
        }

        // Zero-flash placeholder from another zoom level until exact DPI finishes
        if (slot.Image.Source is null)
        {
            RenderOptions.SetBitmapScalingMode(slot.Image, BitmapScalingMode.HighQuality);
            slot.Image.Source = cached.Bitmap;
        }
        return false;
    }

    private async Task<T> DrawPageAsync<T>(int pageIndex, Func<Task<T>> draw)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _drawingPageIndex = pageIndex;
        _isDrawingPage = true;
        _thumbDrawCts?.Cancel(); // the page on screen goes before the small picture of another one
        try { return await draw(); }
        finally
        {
            _isDrawingPage = false;
            _lastDrawMs = sw.ElapsedMilliseconds;
            DrawLateOverlays();
        }
    }

    private async Task PumpVisiblePagesAsync()
    {
        if (_isInteractiveZooming) return;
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
                if (_engine is null || _slots.Count == 0 || _docCts is null || _isInteractiveZooming) break;

                RealizeVisiblePages();
                CancellationToken ct = ResetZoomRenderToken();
                PdfEngine engine = _engine;
                int rot = _rotationSteps;
                double zoomSnapshot = _zoom;
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                bool fast = IsFastScrolling();
                List<int> onScreen = GetVisiblePageIndices(0.0);
                var onScreenSet = new HashSet<int>(onScreen);
                double ahead = ReadAheadDip, behind = fast ? 0.0 : 450.0;
                List<int> visible = GetVisiblePageIndices(_scrollsDown ? behind : ahead, _scrollsDown ? ahead : behind);
                // Always finish strictly on-screen pages before touching off-screen prefetch neighbors.
                if (visible.Count > onScreen.Count)
                {
                    var ordered = new List<int>(visible.Count);
                    ordered.AddRange(onScreen);
                    foreach (int idx0 in visible)
                    {
                        if (!onScreenSet.Contains(idx0)) ordered.Add(idx0);
                    }
                    visible = ordered;
                }
                int maxCapPx = HardwareProfile.Current.MaxBitmapSidePx;

                foreach (int idx in visible)
                {
                    if (ct.IsCancellationRequested || _engine != engine || Math.Abs(_zoom - zoomSnapshot) > 0.001 || _rotationSteps != rot)
                        break;

                    PageSlot slot = _slots[idx];

                    double liveTop = PageScroller.VerticalOffset;
                    double liveBottom = liveTop + Math.Max(400, PageScroller.ViewportHeight);
                    bool inLiveViewport = _slotTops[idx] + slot.Height >= liveTop && _slotTops[idx] <= liveBottom;
                    // During active pinch or scroll, finish only strictly on-screen pages and abort off-screen prefetch immediately.
                    // Pages that are drawn in no time may be drawn ahead even then: they are the next ones on screen.
                    bool comesNext = _scrollsDown ? _slotTops[idx] > liveBottom : _slotTops[idx] + slot.Height < liveTop;
                    if (_isInteractiveZooming && !inLiveViewport)
                        break;
                    if (_renderAgainRequested && !inLiveViewport && !(comesNext && _lastDrawMs < 40))
                        break;
                    double padBehind = IsFastScrolling() ? 20.0 : 500.0, padAhead = ReadAheadDip + 200.0;
                    if (_slotTops[idx] + slot.Height < liveTop - (_scrollsDown ? padBehind : padAhead) || _slotTops[idx] > liveBottom + (_scrollsDown ? padAhead : padBehind))
                        continue;

                    EnsurePageRealized(idx);

                    double dipW = slot.Width;
                    double dipH = slot.Height;
                    int fullPxW = Math.Max(32, (int)Math.Round(dipW * dpi.DpiScaleX));
                    int fullPxH = Math.Max(32, (int)Math.Round(dipH * dpi.DpiScaleY));
                    // Switch to bounded viewport-clipped 1:1 tiles above ~2400px so 200%-800% zoom stays ~15ms and low-RAM.
                    int highZoomTriggerPx = Math.Min(maxCapPx, 2400);
                    bool needsHighZoomCrop = Math.Max(fullPxW, fullPxH) > highZoomTriggerPx;

                    if (!needsHighZoomCrop)
                    {
                        if (_renderedPages.Contains(idx))
                        {
                            TouchLru(_lruPages, idx);
                            continue;
                        }

                        if (TryHydrateSlotFromGlobalCache(slot, engine, dpi))
                        {
                            EvictPagesIfNeeded(visible);
                            if (_matches.Count > 0) RedrawSearchOverlayForPage(idx);
                            continue;
                        }

                        bool enhance = HighClaritySupersampling;
                        double renderDpi = 96.0 * dpi.DpiScaleX;
                        bool night = _nightPages;
                        var renderKey = new GlobalPageCacheKey(engine.InstanceId, idx, fullPxW, fullPxH, rot, night, enhance);
                        if (_inFlightRenderKey == renderKey)
                            continue;
                        _inFlightRenderKey = renderKey;
                        try
                        {
                            var renderSw = System.Diagnostics.Stopwatch.StartNew();
                            (BitmapSource bmp, PageCoordMap coordMap) = await DrawPageAsync(idx, () => Task.Run(() =>
                                engine.RenderPageWithCoordMap(idx, fullPxW, fullPxH, dipW, dipH, rot, renderDpi, forPrint: false, lcdText: !night, nightMode: night, enhanceContrast: enhance, ct: ct), ct));
                            renderSw.Stop();
                            StoreGlobalPageCache(engine.InstanceId, idx, fullPxW, fullPxH, rot, night, enhance, bmp, coordMap, dipW, dipH);
                            if (ct.IsCancellationRequested || _engine != engine || Math.Abs(_zoom - zoomSnapshot) > 0.001 || _rotationSteps != rot)
                                break;
                            if (!slot.IsRealized) continue;
                            if (renderSw.ElapsedMilliseconds >= 120)
                                AppLogger.Warn("Perf.Render", $"Slow page render: p.{idx + 1} ({fullPxW}x{fullPxH}px @ {Math.Round(zoomSnapshot * 100)}%) took {renderSw.ElapsedMilliseconds} ms");

                            slot.CoordMap = coordMap;
                            slot.MapW = dipW;
                            slot.MapH = dipH;
                            slot.MapRot = rot;
                            slot.HasCoordMap = coordMap.IsValid;
                            slot.HighResImage.Source = null;
                            slot.HighResCropDip = Rect.Empty;
                            slot.HighResZoom = 0;
                            slot.HasBackingBitmap = true;
                            RenderOptions.SetBitmapScalingMode(slot.Image, _isInteractiveZooming ? BitmapScalingMode.HighQuality : ChooseCrispScalingMode(bmp, fullPxW, fullPxH));
                            slot.Image.Source = bmp;
                            _renderedPages.Add(idx);
                            TouchLru(_lruPages, idx);
                            EvictPagesIfNeeded(visible);
                            if (_matches.Count > 0) RedrawSearchOverlayForPage(idx);
                        }
                        catch (OperationCanceledException) { break; }
                        catch (ObjectDisposedException) { break; }
                        finally
                        {
                            if (_inFlightRenderKey == renderKey)
                                _inFlightRenderKey = null;
                        }
                        continue;
                    }

                    // High-Zoom Mode (>~175%-800%):
                    // Step 1 (Tile-First): Render exact 1:1 device-pixel viewport crop immediately so zoom sharpens in ~15ms
                    // without waiting for a redundant full-page backing pass when a previous zoom bitmap already covers the page.
                    Rect tightVisible = ComputeVisiblePageCropDip(slot, overscanDip: 0.0);
                    bool needTile = !tightVisible.IsEmpty && !(
                        Math.Abs(slot.HighResZoom - zoomSnapshot) < 0.001 &&
                        !slot.HighResCropDip.IsEmpty &&
                        slot.HighResCropDip.Contains(tightVisible));

                    if (needTile)
                    {
                        Rect cropDip = ComputeVisiblePageCropDip(slot, overscanDip: 160.0);
                        if (!cropDip.IsEmpty)
                        {
                            int cropPxX = Math.Clamp((int)Math.Floor(cropDip.X * dpi.DpiScaleX), 0, fullPxW - 1);
                            int cropPxY = Math.Clamp((int)Math.Floor(cropDip.Y * dpi.DpiScaleY), 0, fullPxH - 1);
                            int cropPxW = Math.Clamp((int)Math.Ceiling(cropDip.Width * dpi.DpiScaleX), 1, Math.Min(fullPxW - cropPxX, maxCapPx));
                            int cropPxH = Math.Clamp((int)Math.Ceiling(cropDip.Height * dpi.DpiScaleY), 1, Math.Min(fullPxH - cropPxY, maxCapPx));
                            double nativeDpi = 96.0 * dpi.DpiScaleX;
                            bool needMap = !slot.HasCoordMap;

                            try
                            {
                                bool night = _nightPages;
                                bool enhance = HighClaritySupersampling;
                                (BitmapSource hiBmp, PageCoordMap coordMap) = await DrawPageAsync(idx, () => Task.Run(() =>
                                    engine.RenderPageClippedWithCoordMap(idx, fullPxW, fullPxH, cropPxX, cropPxY, cropPxW, cropPxH, needMap ? dipW : 0, needMap ? dipH : 0, rot, nativeDpi, forPrint: false, lcdText: !night, nightMode: night, enhanceContrast: enhance, ct: ct), ct));
                                if (ct.IsCancellationRequested || _engine != engine || Math.Abs(_zoom - zoomSnapshot) > 0.001 || _rotationSteps != rot)
                                    break;
                                if (!slot.IsRealized) continue;

                                if (needMap && coordMap.IsValid)
                                {
                                    slot.CoordMap = coordMap;
                                    slot.MapW = dipW;
                                    slot.MapH = dipH;
                                    slot.MapRot = rot;
                                    slot.HasCoordMap = true;
                                }

                                double placedX = cropPxX / dpi.DpiScaleX;
                                double placedY = cropPxY / dpi.DpiScaleY;
                                double placedW = cropPxW / dpi.DpiScaleX;
                                double placedH = cropPxH / dpi.DpiScaleY;
                                Canvas.SetLeft(slot.HighResImage, placedX);
                                Canvas.SetTop(slot.HighResImage, placedY);
                                slot.HighResImage.Width = placedW;
                                slot.HighResImage.Height = placedH;
                                RenderOptions.SetBitmapScalingMode(slot.HighResImage, _isInteractiveZooming ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
                                slot.HighResImage.Source = hiBmp;
                                slot.HighResCropDip = new Rect(placedX, placedY, placedW, placedH);
                                slot.HighResZoom = zoomSnapshot;
                                _renderedPages.Add(idx);
                                TouchLru(_lruPages, idx);
                                EvictPagesIfNeeded(visible);
                                if (_matches.Count > 0) RedrawSearchOverlayForPage(idx);
                            }
                            catch (OperationCanceledException) { break; }
                            catch (ObjectDisposedException) { break; }
                        }
                    }

                    // Step 2: Only render a capped backing bitmap if the slot has NO base image yet (e.g., cold scroll into a page at 300%)
                    if (!slot.HasBackingBitmap && (slot.Image.Source is null || ReferenceEquals(slot.Image.Source, slot.Preview)))
                    {
                        int backingCapPx = Math.Min(maxCapPx, 1400);
                        double shrink = (double)backingCapPx / Math.Max(fullPxW, fullPxH);
                        int basePxW = Math.Max(32, (int)Math.Round(fullPxW * shrink));
                        int basePxH = Math.Max(32, (int)Math.Round(fullPxH * shrink));
                        double baseDpi = 96.0 * (basePxW / Math.Max(1.0, dipW));
                        try
                        {
                            bool night = _nightPages;
                            bool enhance = HighClaritySupersampling;
                            (BitmapSource baseBmp, PageCoordMap coordMap) = await DrawPageAsync(idx, () => Task.Run(() =>
                                engine.RenderPageWithCoordMap(idx, basePxW, basePxH, dipW, dipH, rot, baseDpi, forPrint: false, lcdText: false, nightMode: night, enhanceContrast: enhance, ct: ct), ct));
                            if (ct.IsCancellationRequested || _engine != engine || Math.Abs(_zoom - zoomSnapshot) > 0.001 || _rotationSteps != rot)
                                break;
                            if (!slot.IsRealized) continue;

                            slot.CoordMap = coordMap;
                            slot.MapW = dipW;
                            slot.MapH = dipH;
                            slot.MapRot = rot;
                            slot.HasCoordMap = coordMap.IsValid;
                            RenderOptions.SetBitmapScalingMode(slot.Image, BitmapScalingMode.HighQuality);
                            slot.Image.Source = baseBmp;
                            slot.HasBackingBitmap = true;
                            _renderedPages.Add(idx);
                            TouchLru(_lruPages, idx);
                            EvictPagesIfNeeded(visible);
                            if (_matches.Count > 0) RedrawSearchOverlayForPage(idx);
                        }
                        catch (OperationCanceledException) { break; }
                        catch (ObjectDisposedException) { break; }
                    }
                    else
                    {
                        slot.HasBackingBitmap = true;
                        TouchLru(_lruPages, idx);
                    }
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

                RealizeVisibleThumbs();
                CancellationToken ct = _docCts.Token;
                PdfEngine engine = _engine;
                double viewTop = ThumbScroller.VerticalOffset - 260;
                double viewBottom = ThumbScroller.VerticalOffset + Math.Max(400, ThumbScroller.ViewportHeight) + 260;

                if (IsFastScrolling()) break;

                var visibleThumbs = new List<int>();
                int lo = 0, hi = _thumbs.Count - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (_thumbTops[mid] + _thumbs[mid].EstimatedHeight < viewTop) lo = mid + 1;
                    else hi = mid;
                }
                for (int i = lo; i < _thumbs.Count; i++)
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

                    EnsureThumbRealized(idx);
                    ThumbSlot t = _thumbs[idx];
                    try
                    {
                        DpiScale tDpi = VisualTreeHelper.GetDpi(this);
                        int tw = Math.Clamp((int)Math.Round(t.Width * tDpi.DpiScaleX * 2.0), 200, 560);
                        int th = Math.Clamp((int)Math.Round(t.Height * tDpi.DpiScaleY * 2.0), 120, 760);
                        double tdpi = Math.Clamp(96.0 * tDpi.DpiScaleX * 2.0, 192.0, 320.0);
                        _thumbDrawCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        CancellationToken own = _thumbDrawCts.Token;
                        BitmapSource bmp = await Task.Run(() => engine.RenderPage(t.PageIndex, tw, th, 0, tdpi, forPrint: false, lcdText: false, ct: own), own);
                        if (ct.IsCancellationRequested || _engine != engine || !t.IsRealized) break;
                        t.Image.Source = bmp;
                        if (_slots[idx].IsRealized) ShowPreviewUntilDrawn(_slots[idx]);
                        _renderedThumbs.Add(idx);
                        TouchLru(_lruThumbs, idx);
                        EvictThumbsIfNeeded(visibleThumbs);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!ct.IsCancellationRequested) ScheduleThumbRender(); // it only stepped aside
                        break;
                    }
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

    private long DrawnBytes(int page)
    {
        if (page < 0 || page >= _slots.Count || !_slots[page].IsRealized) return 0;
        static long Of(ImageSource? s) => s is BitmapSource b ? 4L * b.PixelWidth * b.PixelHeight : 0;
        return Of(_slots[page].Image.Source) + Of(_slots[page].HighResImage.Source);
    }

    private void EvictPagesIfNeeded(List<int> keepVisible)
    {
        LinkedListNode<int>? node = _lruPages.Last;
        long bytes = _lruPages.Sum(DrawnBytes);
        while ((_lruPages.Count > MaxCachedPages || bytes > MaxCachedPageBytes) && node is not null)
        {
            LinkedListNode<int>? prev = node.Previous;
            int idx = node.Value;
            if (!keepVisible.Contains(idx))
            {
                bytes -= DrawnBytes(idx);
                _lruPages.Remove(node);
                _renderedPages.Remove(idx);
                if (idx >= 0 && idx < _slots.Count && _slots[idx].IsRealized)
                {
                    _slots[idx].Image.Source = null;
                    _slots[idx].HighResImage.Source = null;
                    _slots[idx].HasBackingBitmap = false;
                    _slots[idx].HighResCropDip = Rect.Empty;
                    _slots[idx].HighResZoom = 0;
                }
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
                if (idx >= 0 && idx < _thumbs.Count && _thumbs[idx].IsRealized)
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
                ShowToast($"This search pattern does not work: {rxEx.Message}");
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
                    catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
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
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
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
                badge.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");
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
                    : $"{source.Count} match(es) across {Words.N(tabCount, "tab")}" + (source.Count > displayCap ? $" (showing first {displayCap})" : "");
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
        {
            if (_slots[i].IsRealized)
                RedrawSearchOverlayForPage(i);
        }
    }

    private void RedrawSearchOverlayForPage(int pageIdx)
    {
        if (_engine is null || pageIdx < 0 || pageIdx >= _slots.Count) return;
        PageSlot slot = _slots[pageIdx];
        if (!slot.IsRealized) return;
        if (_matches.Count > 0 && !TryMapWithoutWaiting(slot, out _)) return;
        slot.SearchLayer.Children.Clear();
        if (_matches.Count == 0) return;

        PageCoordMap map = GetOrBuildCoordMap(slot);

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

    /// <summary>What did not work, and why. The window shows it until it is closed: a hint that goes after two seconds lets the user believe that it worked.</summary>
    internal event Action<string, string>? Failed;

    private void SayFailed(string what, Exception ex)
    {
        if (Failed is { } say) say(what, ex.Plain()); else ShowToast($"{what}: {ex.Plain()}");
    }

    public void ShowToast(string message)
    {
        SelectionToastText.Text = message;
        SelectionToast.Visibility = Visibility.Visible;
        MotionEffects.FadeSlideIn(SelectionToast, fromY: 4.0, durationMs: 120);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    internal void HideToast()
    {
        _toastTimer.Stop();
        SelectionToast.Visibility = Visibility.Collapsed;
    }

    private void ResetPendingWork()
    {
        StopScrollChase();
        ResetInteractiveZoomTransform();
        _renderTimer.Stop();
        _thumbTimer.Stop();
        _resizeRefitTimer.Stop();
        _liveSearchTimer.Stop();
        _dragAutoScrollTimer.Stop();
        _scrollSettleTimer.Stop();
        HideToast();
        _dscHoverTimer.Stop();
        _scrollVelocityDipPerSec = 0;
        _docCts?.Cancel();
        _docCts?.Dispose();
        _docCts = null;
        CancelZoomRenderCts();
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
        _lastChaseTime = TimeSpan.Zero;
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

        // The time of the picture that is being made. The system clock only moves every 10 to 16 ms, which made every step a different size.
        TimeSpan now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (now == _lastChaseTime && now != TimeSpan.Zero) return; // raised twice for one picture
        double dtSec = _lastChaseTime == TimeSpan.Zero ? 1.0 / 60.0 : Math.Clamp((now - _lastChaseTime).TotalSeconds, 0.002, 0.1);
        _lastChaseTime = now;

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
            if (SelectionActionBar.Visibility == Visibility.Visible) HideSelectionActionBar();
            if (_selectedAnnot is PdfAnnotInfo selS)
                PositionAnnotActionBar(selS);
        }

        if (Math.Abs(e.VerticalChange) > 0.1)
        {
            long now = Environment.TickCount64;
            long dt = Math.Max(8, now - _lastScrollEventMs);
            _lastScrollEventMs = now;
            _scrollsDown = e.VerticalChange > 0;
            double instVel = Math.Abs(e.VerticalChange) / (dt / 1000.0);
            _scrollVelocityDipPerSec = _scrollVelocityDipPerSec * 0.4 + instVel * 0.6;
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Start();
        }

        RealizeVisiblePages();
        UpdateCurrentPageFromScroll();
        StopDrawingLeftPage();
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
        RealizeVisibleThumbs();
        ScheduleThumbRender();
    }

    private void ThumbScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_engine is null || !_sidebarVisible) return;
        RealizeVisibleThumbs();
        ScheduleThumbRender();
    }

    private void PageScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_engine is null) return;

        if ((Hands.Held & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            Point mouseInViewport = e.At(PageScroller);
            double notches = Math.Clamp(e.Delta / 120.0, -3.0, 3.0);
            double factor = Math.Pow(1.12, notches);
            double curZoom = _isInteractiveZooming ? _interactiveTargetZoom : _zoom;
            BeginOrUpdateInteractiveZoom(curZoom * factor, mouseInViewport);
            return;
        }

        if (_isInteractiveZooming)
            CommitInteractiveZoom();

        if ((Hands.Held & ModifierKeys.Shift) == ModifierKeys.Shift)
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
            ScrollToPagePdfY(bm.PageIndex + 1, bm.TargetY, recordHistory: true);
    }

    private void BookmarkTree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Re-clicking an already-selected bookmark must still jump back to its target page after scrolling away
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur is not null && cur is not TreeViewItem)
            cur = VisualTreeHelper.GetParent(cur);
        if (cur is TreeViewItem tvi && tvi.IsSelected && tvi.DataContext is BookmarkItem bm && bm.PageIndex >= 0)
            ScrollToPagePdfY(bm.PageIndex + 1, bm.TargetY, recordHistory: true);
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
            bool shift = (e.KeyboardDevice.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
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
