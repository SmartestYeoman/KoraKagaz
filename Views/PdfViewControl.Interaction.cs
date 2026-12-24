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

    private void BuildPageSlots()
    {
        _slotTops = new double[_engine!.PageCount];
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double y = PagesTopMargin;

        for (int i = 0; i < _engine.PageCount; i++)
        {
            (double w, double h, _, _) = GetSnappedPageSize(i, dpi);
            _slotTops[i] = y;
            y += h + PageGap + 2.0; // +2 for 1px outer border top+bottom

            var img = new Image
            {
                Stretch = Stretch.Fill,
                SnapsToDevicePixels = true,
                UseLayoutRounding = true,
                IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);

            var searchLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
            var annotLayer = new Canvas { Name = "AnnotLayer", IsHitTestVisible = false, ClipToBounds = true };
            var selectionLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
            var selBox = new Rectangle
            {
                Fill = BoxSelFillBrush,
                Stroke = BoxSelStrokeBrush,
                StrokeThickness = 1,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            var boxLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
            boxLayer.Children.Add(selBox);
            var formLayer = new Canvas { Name = "FormLayer", ClipToBounds = true };

            var surface = new Grid
            {
                Width = w,
                Height = h,
                Background = Brushes.White,
                SnapsToDevicePixels = true,
                UseLayoutRounding = true
            };
            surface.Children.Add(img);
            surface.Children.Add(searchLayer);
            surface.Children.Add(annotLayer);
            surface.Children.Add(selectionLayer);
            surface.Children.Add(boxLayer);
            surface.Children.Add(formLayer);

            // Crisp zero-shader page frame (no DropShadowEffect GPU blur passes while scrolling).
            var contentBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = PageDropBorderBrush,
                BorderThickness = new Thickness(1, 1, 1, 2),
                CornerRadius = new CornerRadius(2),
                SnapsToDevicePixels = true,
                UseLayoutRounding = true,
                Child = surface
            };

            var wrapper = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, PageGap),
                SnapsToDevicePixels = true,
                UseLayoutRounding = true
            };
            wrapper.Children.Add(contentBorder);

            _slots.Add(new PageSlot(i, wrapper, contentBorder, surface, img, searchLayer, annotLayer, selectionLayer, selBox, formLayer));
        }

        RebuildPageContainerLayout();
    }

    private void RebuildPageContainerLayout()
    {
        // Detach wrappers cleanly from any previous parent (PagesPanel or spread row StackPanels)
        foreach (PageSlot s in _slots)
        {
            if (s.Container.Parent is Panel prevParent)
                prevParent.Children.Remove(s.Container);
        }
        PagesPanel.Children.Clear();
        if (_slots.Count == 0) return;

        double y = PagesTopMargin;
        if (_layoutMode == PdfPageLayoutMode.TwoPageSpread && _slots.Count >= 2)
        {
            for (int i = 0; i < _slots.Count; i += 2)
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, PageGap)
                };

                PageSlot left = _slots[i];
                left.Container.Margin = new Thickness(0, 0, (i + 1 < _slots.Count) ? PageGap : 0, 0);
                row.Children.Add(left.Container);
                _slotTops[i] = y;
                double rowH = left.Surface.Height + 2.0;

                if (i + 1 < _slots.Count)
                {
                    PageSlot right = _slots[i + 1];
                    right.Container.Margin = new Thickness(0);
                    row.Children.Add(right.Container);
                    _slotTops[i + 1] = y;
                    rowH = Math.Max(rowH, right.Surface.Height + 2.0);
                }

                PagesPanel.Children.Add(row);
                y += rowH + PageGap;
            }
        }
        else
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                PageSlot s = _slots[i];
                s.Container.Margin = new Thickness(0, 0, 0, PageGap);
                PagesPanel.Children.Add(s.Container);
                _slotTops[i] = y;
                y += s.Surface.Height + PageGap + 2.0;
            }
        }
    }

    private ContextMenu BuildPageContextMenu()
    {
        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
        copyItem.Click += (_, _) => CopySelectionOrPage();

        var selectAllItem = new MenuItem { Header = "Select All on Page", InputGestureText = "Ctrl+A" };
        selectAllItem.Click += (_, _) => SelectAllOnCurrentPage();

        var removeHlItem = new MenuItem { Header = "Remove Highlight Under Cursor" };
        removeHlItem.Click += (_, _) => RemoveHighlightAtCurrentMouse();

        var findItem = new MenuItem { Header = "Find...", InputGestureText = "Ctrl+F" };
        findItem.Click += (_, _) => OpenSearchBar();

        var rotateItem = new MenuItem { Header = "Rotate Clockwise" };
        rotateItem.Click += (_, _) => RotateClockwise();

        var printItem = new MenuItem { Header = "Print...", InputGestureText = "Ctrl+P" };
        printItem.Click += (_, _) => PrintDocument();

        PdfPageLinkInfo? contextLink = null;

        var openLinkItem = new MenuItem { Header = "Open Hyperlink...", InputGestureText = "Ctrl+Click" };
        openLinkItem.Click += (_, _) => { if (contextLink is not null) ActivatePageLink(contextLink); };

        var copyLinkItem = new MenuItem { Header = "Copy Link Address" };
        copyLinkItem.Click += (_, _) =>
        {
            if (contextLink is { IsExternalUrl: true, Url: { Length: > 0 } url })
                ShowToast(TrySetClipboardText(url) ? $"Copied link: {url}" : "Clipboard is busy — please try copying again");
        };

        var manageLinksItem = new MenuItem { Header = "Manage Hyperlinks..." };
        manageLinksItem.Click += (_, _) => AddLinkFromSelectionRequested?.Invoke();

        var linkSep = new Separator();

        var editActiveItem = new MenuItem { Header = "Edit..." };
        editActiveItem.Click += (_, _) =>
        {
            if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null)
                EditPendingImage_Click(this, new RoutedEventArgs());
            else if (_selectedAnnot is not null)
                EditAnnotation(_selectedAnnot);
            else if (HasSelectedText)
                EditSelectedPdfText();
        };

        var addLinkSelItem = new MenuItem { Header = "Add Hyperlink on Selection..." };
        addLinkSelItem.Click += (_, _) => AddLinkFromSelectionRequested?.Invoke();

        var deleteActiveItem = new MenuItem { Header = "Delete", InputGestureText = "Del" };
        deleteActiveItem.Click += (_, _) =>
        {
            if (!DeleteSelectedAnnotation() && HasSelectedText)
                DeleteSelectedPdfText();
        };

        var dynamicSep = new Separator();

        menu.Opened += (_, _) =>
        {
            contextLink = null;
            if (_engine is not null && _slots.Count > 0)
            {
                (PageSlot? hitSlot, Point hitLocal) = FindPageAtCurrentMouse();
                if (hitSlot is not null && hitLocal.X >= 0 && hitLocal.Y >= 0 &&
                    hitLocal.X <= hitSlot.Surface.Width && hitLocal.Y <= hitSlot.Surface.Height)
                {
                    PageCoordMap cmap = GetOrBuildCoordMap(hitSlot);
                    if (cmap.IsValid)
                        contextLink = FindPageLinkAt(hitSlot.PageIndex, cmap.DipToPdf(hitLocal));
                }
            }

            bool hasLink = contextLink is not null;
            openLinkItem.Visibility = hasLink ? Visibility.Visible : Visibility.Collapsed;
            if (hasLink)
                openLinkItem.Header = contextLink!.IsExternalUrl ? "Open External Link..." : contextLink.TargetLabel;
            copyLinkItem.Visibility = (contextLink is { IsExternalUrl: true, Url: { Length: > 0 } }) ? Visibility.Visible : Visibility.Collapsed;
            manageLinksItem.Visibility = hasLink ? Visibility.Visible : Visibility.Collapsed;
            linkSep.Visibility = hasLink ? Visibility.Visible : Visibility.Collapsed;

            bool isPendingImg = _toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null;
            bool isPendingSig = _toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null;
            bool isPendingRed = _toolMode == PdfToolMode.Redact && _selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count;
            bool hasAnnot = _selectedAnnot is not null;
            bool canEditAnnot = _selectedAnnot is { Kind: PdfAnnotKind.StickyNote or PdfAnnotKind.Typewriter or PdfAnnotKind.Image or PdfAnnotKind.Stamp };
            bool hasSelText = HasSelectedText;

            editActiveItem.Visibility = (isPendingImg || canEditAnnot || hasSelText) ? Visibility.Visible : Visibility.Collapsed;
            if (isPendingImg) editActiveItem.Header = "Edit Photo / Bg...";
            else if (_selectedAnnot?.Kind == PdfAnnotKind.Image) editActiveItem.Header = "Edit Photo in Studio...";
            else if (_selectedAnnot?.Kind == PdfAnnotKind.Stamp) editActiveItem.Header = "Edit Stamp...";
            else if (canEditAnnot) editActiveItem.Header = "Edit Selected Markup...";
            else editActiveItem.Header = "Edit Selected Text...";

            addLinkSelItem.Visibility = (hasSelText && !hasLink) ? Visibility.Visible : Visibility.Collapsed;

            deleteActiveItem.Visibility = (isPendingImg || isPendingSig || isPendingRed || hasAnnot || hasSelText) ? Visibility.Visible : Visibility.Collapsed;
            if (isPendingImg) deleteActiveItem.Header = "Remove Pending Image";
            else if (isPendingSig) deleteActiveItem.Header = "Remove Pending Signature";
            else if (isPendingRed) deleteActiveItem.Header = "Remove Redaction Box";
            else if (hasAnnot) deleteActiveItem.Header = $"Delete {FormatAnnotKindLabel(_selectedAnnot!.Kind)}";
            else deleteActiveItem.Header = "Delete Selected Text";

            dynamicSep.Visibility = (editActiveItem.Visibility == Visibility.Visible || addLinkSelItem.Visibility == Visibility.Visible || deleteActiveItem.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        };

        menu.Items.Add(openLinkItem);
        menu.Items.Add(copyLinkItem);
        menu.Items.Add(manageLinksItem);
        menu.Items.Add(linkSep);
        menu.Items.Add(editActiveItem);
        menu.Items.Add(addLinkSelItem);
        menu.Items.Add(deleteActiveItem);
        menu.Items.Add(dynamicSep);
        menu.Items.Add(copyItem);
        menu.Items.Add(selectAllItem);
        menu.Items.Add(removeHlItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(findItem);
        menu.Items.Add(rotateItem);
        menu.Items.Add(printItem);
        return menu;
    }

    private PageCoordMap GetOrBuildCoordMap(PageSlot slot)
    {
        if (slot.HasCoordMap &&
            Math.Abs(slot.MapW - slot.Surface.Width) < 0.01 &&
            Math.Abs(slot.MapH - slot.Surface.Height) < 0.01 &&
            slot.MapRot == _rotationSteps)
        {
            return slot.CoordMap;
        }

        PageCoordMap map = _engine!.GetPageCoordMap(slot.PageIndex, slot.Surface.Width, slot.Surface.Height, _rotationSteps);
        slot.CoordMap = map;
        slot.MapW = slot.Surface.Width;
        slot.MapH = slot.Surface.Height;
        slot.MapRot = _rotationSteps;
        slot.HasCoordMap = map.IsValid;
        return map;
    }

    private (PageSlot? Slot, Point LocalPos) FindPageAtCurrentMouse()
    {
        if (_slots.Count == 0) return (null, default);
        Point inPanel = Mouse.GetPosition(PagesPanel);

        double panelY = inPanel.Y + PagesTopMargin;
        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_slotTops[mid] <= panelY) lo = mid;
            else hi = mid - 1;
        }

        for (int candidate = Math.Max(0, lo - 2); candidate <= Math.Min(_slots.Count - 1, lo + 2); candidate++)
        {
            PageSlot s = _slots[candidate];
            Point p = Mouse.GetPosition(s.Surface);
            if (p.X >= 0 && p.X <= s.Surface.Width && p.Y >= 0 && p.Y <= s.Surface.Height)
                return (s, p);
        }

        PageSlot nearest = _slots[lo];
        Point clamped = Mouse.GetPosition(nearest.Surface);
        clamped = new Point(
            Math.Clamp(clamped.X, 0, nearest.Surface.Width),
            Math.Clamp(clamped.Y, 0, nearest.Surface.Height));
        return (nearest, clamped);
    }

    private (PageSlot? Slot, Point LocalPos) FindStrictPageAt(MouseEventArgs e)
    {
        if (_slots.Count == 0) return (null, default);
        Point inPanel = e.GetPosition(PagesPanel);
        double panelY = inPanel.Y + PagesTopMargin;
        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_slotTops[mid] <= panelY) lo = mid;
            else hi = mid - 1;
        }

        for (int candidate = Math.Max(0, lo - 2); candidate <= Math.Min(_slots.Count - 1, lo + 2); candidate++)
        {
            PageSlot s = _slots[candidate];
            Point p = e.GetPosition(s.Surface);
            if (p.X >= 0 && p.X <= s.Surface.Width && p.Y >= 0 && p.Y <= s.Surface.Height)
                return (s, p);
        }
        return (null, default);
    }

    private (PageSlot? Slot, Point LocalPos) FindPageAt(MouseEventArgs e)
    {
        if (_slots.Count == 0) return (null, default);
        Point inPanel = e.GetPosition(PagesPanel);

        // Binary search by Y so hit-testing is O(log N) even on 1000-page PDFs.
        double panelY = inPanel.Y + PagesTopMargin;
        int lo = 0, hi = _slots.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_slotTops[mid] <= panelY) lo = mid;
            else hi = mid - 1;
        }

        for (int candidate = Math.Max(0, lo - 2); candidate <= Math.Min(_slots.Count - 1, lo + 2); candidate++)
        {
            PageSlot s = _slots[candidate];
            Point p = e.GetPosition(s.Surface);
            if (p.X >= 0 && p.X <= s.Surface.Width && p.Y >= 0 && p.Y <= s.Surface.Height)
                return (s, p);
        }

        // While dragging outside margins/gaps, clamp cleanly to nearest page for smooth cross-page selection.
        PageSlot nearest = _slots[lo];
        Point clamped = e.GetPosition(nearest.Surface);
        clamped = new Point(
            Math.Clamp(clamped.X, 0, nearest.Surface.Width),
            Math.Clamp(clamped.Y, 0, nearest.Surface.Height));
        return (nearest, clamped);
    }

    private void PagesPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        StopScrollChase();
        PageScroller.Focus();
        if (_engine is null || _slots.Count == 0) return;

        if (_toolMode == PdfToolMode.Hand || Keyboard.IsKeyDown(Key.Space))
        {
            e.Handled = true;
            _isPanning = true;
            _panStartPt = e.GetPosition(PageScroller);
            _panStartH = PageScroller.HorizontalOffset;
            _panStartV = PageScroller.VerticalOffset;
            PagesPanel.Cursor = Cursors.ScrollAll;
            PagesPanel.CaptureMouse();
            return;
        }

        (PageSlot? slot, Point pos) = FindPageAt(e);
        if (slot is null) { ClearSelection(); return; }

        bool altDown = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
        bool shiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        bool ctrlDown = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;

        Point pdfPt = map.DipToPdf(pos);

        // Tool mode: In-Place PDF Text Editor
        if (_toolMode == PdfToolMode.EditText)
        {
            e.Handled = true;
            try
            {
                EditableTextBlock? hit = PdfOperations.HitTestTextBlock(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, pdfPt);
                if (hit is null) return;
                var dlg = new InlineTextEditDialog(hit) { Owner = Window.GetWindow(this) };
                if (dlg.ShowDialog() == true)
                {
                    bool isDel = dlg.DeleteRequested || string.IsNullOrWhiteSpace(dlg.EditedText);
                    byte[] updated = PdfOperations.ApplyInPlaceTextEdit(
                        _engine.RawBytes, _engine.OpenedPassword, hit,
                        dlg.EditedText, dlg.SelectedFontChoice, dlg.SelectedFontSizePt, dlg.SelectedColor,
                        deleteOnly: isDel,
                        camouflageBgColor: dlg.SelectedCamouflageBgColor);
                    DocumentEdited?.Invoke(updated, slot.PageIndex, isDel ? "Text block deleted" : "Text edited in-place");
                    ShowToast(isDel ? "Text deleted — Ctrl+Z to undo, Ctrl+S to save" : "Text updated — Ctrl+Z to undo, Ctrl+S to save");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("EditText", "In-place text edit failed", ex);
                MessageBox.Show($"Could not edit text: {ex.Message}", "Edit Text", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        // Tool mode: place Sticky Note or Vector Stamp on click
        if (_toolMode == PdfToolMode.AddNote)
        {
            e.Handled = true;
            var dlg = new NoteInputDialog { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.NoteText))
            {
                try
                {
                    byte[] updated = PdfOperations.AddStickyNote(
                        _engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, pdfPt,
                        dlg.NoteText, Environment.UserName, Color.FromRgb(255, 224, 66));
                    SetToolMode(PdfToolMode.Select);
                    DocumentEdited?.Invoke(updated, slot.PageIndex, "Sticky note added");
                    ShowToast("Sticky note added — Ctrl+S to save");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Annotate", "AddStickyNote failed", ex);
                    MessageBox.Show($"Could not add note: {ex.Message}", "Add Note", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            return;
        }

        if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null)
        {
            e.Handled = true;
            ClearSelection();
            if (slot.PageIndex == _pendingImagePageIndex)
            {
                Rect imgDip = map.PdfRectToDip(_pendingImageRect);
                AnnotDragMode corner = HitTestResizeHandle(imgDip, pos);
                if (corner != AnnotDragMode.None)
                {
                    StartImgDrag(corner, pos, imgDip);
                    return;
                }
                if (imgDip.Contains(pos))
                {
                    if (e.ClickCount >= 2)
                    {
                        EditPendingImage_Click(this, new RoutedEventArgs());
                        return;
                    }
                    StartImgDrag(AnnotDragMode.Move, pos, imgDip);
                    return;
                }
            }
            int oldImgPage = _pendingImagePageIndex;
            double bw = Math.Max(32.0, _pendingImageRect.Right - _pendingImageRect.Left);
            double bh = Math.Max(24.0, _pendingImageRect.Top - _pendingImageRect.Bottom);
            PdfPageSize psz = _engine.PageSizes[slot.PageIndex];
            double nl = Math.Clamp(pdfPt.X - bw * 0.5, 6.0, Math.Max(6.0, psz.WidthPt - bw - 6.0));
            double nb = Math.Clamp(pdfPt.Y - bh * 0.5, 6.0, Math.Max(6.0, psz.HeightPt - bh - 6.0));
            _pendingImagePageIndex = slot.PageIndex;
            _pendingImageRect = new PdfRect(nl, nb + bh, nl + bw, nb);
            UpdateImageBanner();
            if (oldImgPage >= 0 && oldImgPage != slot.PageIndex && oldImgPage < _slots.Count)
                RedrawAnnotOverlayForPage(oldImgPage);
            Rect movedDip = map.PdfRectToDip(_pendingImageRect);
            RedrawAnnotOverlayForPage(slot.PageIndex);
            StartImgDrag(AnnotDragMode.Move, pos, movedDip);
            return;
        }

        if (_toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null)
        {
            e.Handled = true;
            ClearSelection();
            if (slot.PageIndex == _pendingSigPageIndex)
            {
                Rect sigDip = map.PdfRectToDip(_pendingSigRect);
                AnnotDragMode corner = HitTestResizeHandle(sigDip, pos);
                if (corner != AnnotDragMode.None)
                {
                    StartSigDrag(corner, pos, sigDip);
                    return;
                }
                if (sigDip.Contains(pos))
                {
                    StartSigDrag(AnnotDragMode.Move, pos, sigDip);
                    return;
                }
            }
            // Clicked outside current box (or on a different page): re-center signature box right where clicked
            int oldSigPage = _pendingSigPageIndex;
            double bw = Math.Max(90.0, _pendingSigRect.Right - _pendingSigRect.Left);
            double bh = Math.Max(34.0, _pendingSigRect.Top - _pendingSigRect.Bottom);
            PdfPageSize psz = _engine.PageSizes[slot.PageIndex];
            double nl = Math.Clamp(pdfPt.X - bw * 0.5, 8.0, Math.Max(8.0, psz.WidthPt - bw - 8.0));
            double nb = Math.Clamp(pdfPt.Y - bh * 0.5, 8.0, Math.Max(8.0, psz.HeightPt - bh - 8.0));
            _pendingSigPageIndex = slot.PageIndex;
            _pendingSigRect = new PdfRect(nl, nb + bh, nl + bw, nb);
            UpdateSignatureBanner();
            if (oldSigPage >= 0 && oldSigPage != slot.PageIndex && oldSigPage < _slots.Count)
                RedrawAnnotOverlayForPage(oldSigPage);
            Rect movedDip = map.PdfRectToDip(_pendingSigRect);
            RedrawAnnotOverlayForPage(slot.PageIndex);
            StartSigDrag(AnnotDragMode.Move, pos, movedDip);
            return;
        }

        if (_toolMode == PdfToolMode.AddStamp)
        {
            e.Handled = true;
            ClearStampGhost();
            try
            {
                byte[] updated = PdfOperations.AddStamp(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, pdfPt, _activeStamp);
                Rect ringRect = new(Math.Max(0, pos.X - 66), Math.Max(0, pos.Y - 22), 132, 44);
                SetToolMode(PdfToolMode.Select);
                DocumentEdited?.Invoke(updated, slot.PageIndex, $"Stamp '{_activeStamp.Text}' added");
                MotionEffects.PlayInkRing(slot.AnnotLayer, ringRect, _activeStamp.Color);
                ShowToast($"Placed \"{_activeStamp.Text}\" stamp — Ctrl+S to save");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Annotate", "AddStamp failed", ex);
                MessageBox.Show($"Could not place stamp: {ex.Message}", "Add Stamp", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }

        // Markup drawing tools (Ink, Rect, Line, Arrow, Typewriter)
        if (IsDrawingTool(_toolMode))
        {
            e.Handled = true;
            ClearSelection();
            ClearSelectedAnnotation();
            _isDrawingMarkup = true;
            _drawPageIndex = slot.PageIndex;
            _drawStartDip = pos;
            _drawEndDip = pos;
            _inkDipPoints.Clear();
            if (_toolMode == PdfToolMode.DrawInk)
                _inkDipPoints.Add(pos);
            RedrawAnnotOverlayForPage(slot.PageIndex);
            PagesPanel.CaptureMouse();
            return;
        }

        // In normal Select mode: Ctrl+Click follows clickable PDF hyperlinks (/URI with security warning, or internal /GoTo jump)
        if (_toolMode == PdfToolMode.Select && ctrlDown && !altDown && !shiftDown)
        {
            PdfPageLinkInfo? hitLink = FindPageLinkAt(slot.PageIndex, pdfPt);
            if (hitLink is not null)
            {
                e.Handled = true;
                ClearSelection();
                ClearHoveredLink();
                HideDscHoverTip();
                ActivatePageLink(hitLink);
                return;
            }
        }

        // In normal Select mode: check live DSC signature boxes first, then AcroForm fields, then annotations
        if (_toolMode == PdfToolMode.Select && !altDown && !shiftDown)
        {
            if (_verifiedSignatures.Count > 0)
            {
                SignatureVerificationResult? hitSig = FindVerifiedSignatureAt(slot.PageIndex, pdfPt);
                if (hitSig is not null)
                {
                    e.Handled = true;
                    ClearSelection();
                    ClearSelectedAnnotation();
                    HideDscHoverTip();
                    SignatureClicked?.Invoke(hitSig.Index);
                    return;
                }
            }
            if (_unsignedSigFields.Count > 0)
            {
                UnsignedSigFieldInfo? hitUnsigned = FindUnsignedSignatureAt(slot.PageIndex, pdfPt);
                if (hitUnsigned is not null)
                {
                    e.Handled = true;
                    ClearSelection();
                    ClearSelectedAnnotation();
                    CloseActiveFormEditor(commit: true);
                    HideDscHoverTip();
                    UnsignedSignatureClicked?.Invoke(hitUnsigned);
                    return;
                }
            }
            if (_formFields.Count > 0)
            {
                PdfFormFieldInfo? hitField = FindFormFieldAt(slot.PageIndex, pdfPt);
                if (hitField is not null)
                {
                    e.Handled = true;
                    ClearSelection();
                    ClearSelectedAnnotation();
                    ActivateFormField(slot, hitField);
                    return;
                }
                CloseActiveFormEditor(commit: true);
            }
            if (_selectedAnnot is not null && _selectedAnnot.PageIndex == slot.PageIndex)
            {
                Rect selDip = map.PdfRectToDip(_selectedAnnot.Rect);
                AnnotDragMode corner = CanResizeAnnot(_selectedAnnot.Kind) ? HitTestResizeHandle(selDip, pos) : AnnotDragMode.None;
                if (corner != AnnotDragMode.None)
                {
                    e.Handled = true;
                    StartAnnotDrag(_selectedAnnot, corner, slot.PageIndex, pos, selDip);
                    return;
                }
            }

            PdfAnnotInfo? hitAnnot = FindAnnotationAt(slot.PageIndex, pdfPt);
            if (hitAnnot is not null)
            {
                e.Handled = true;
                ClearSelection();
                SelectAnnotation(hitAnnot);
                if (e.ClickCount >= 2 && hitAnnot.Kind is PdfAnnotKind.StickyNote or PdfAnnotKind.Typewriter or PdfAnnotKind.Image or PdfAnnotKind.Stamp)
                {
                    EditAnnotation(hitAnnot);
                    return;
                }
                Rect hitDip = map.PdfRectToDip(hitAnnot.Rect);
                StartAnnotDrag(hitAnnot, AnnotDragMode.Move, slot.PageIndex, pos, hitDip);
                return;
            }

            if (_selectedAnnot is not null)
                ClearSelectedAnnotation();
        }

        if (_toolMode == PdfToolMode.Redact && !altDown)
        {
            ClearSelection();
            if (_selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count &&
                _pendingRedactions[_selectedPendingRedactIndex].PageIndex == slot.PageIndex)
            {
                Rect selDip = map.PdfRectToDip(_pendingRedactions[_selectedPendingRedactIndex].Rect);
                AnnotDragMode corner = HitTestResizeHandle(selDip, pos);
                if (corner != AnnotDragMode.None)
                {
                    e.Handled = true;
                    StartRedactDrag(corner, slot.PageIndex, pos, selDip);
                    return;
                }
            }

            int hitRed = FindPendingRedactionAt(slot.PageIndex, pdfPt);
            if (hitRed >= 0)
            {
                e.Handled = true;
                SelectPendingRedaction(hitRed);
                Rect hitDip = map.PdfRectToDip(_pendingRedactions[hitRed].Rect);
                StartRedactDrag(AnnotDragMode.Move, slot.PageIndex, pos, hitDip);
                return;
            }

            if (_selectedPendingRedactIndex >= 0)
                SelectPendingRedaction(-1);
        }

        if (_toolMode == PdfToolMode.Redact || _toolMode == PdfToolMode.CopyTable || _toolMode == PdfToolMode.QuickSum || altDown)
        {
            ClearSelection();
            _isDraggingSelection = true;
            _boxSelectMode = true;
            _boxPageIndex = slot.PageIndex;
            _boxStartPt = pos;
            Canvas.SetLeft(slot.SelectionBox, pos.X);
            Canvas.SetTop(slot.SelectionBox, pos.Y);
            slot.SelectionBox.Width = 0;
            slot.SelectionBox.Height = 0;
            slot.SelectionBox.Visibility = Visibility.Visible;
            PagesPanel.CaptureMouse();
            return;
        }

        PageTextLayout layout = _engine.GetTextLayout(slot.PageIndex);

        // Shift+Click extends existing selection from anchor.
        if (shiftDown && _anchorPage >= 0 && _anchorChar >= 0)
        {
            int hit = layout.HitTestChar(pdfPt, snapToNearest: true);
            if (hit >= 0)
            {
                _activePage = slot.PageIndex;
                _activeChar = hit;
                RedrawAllSelectionOverlays();
                _selectedText = ExtractSelectedText();
                PositionSelectionActionBar();
            }
            e.Handled = true;
            return;
        }

        int charIdx = layout.HitTestChar(pdfPt, snapToNearest: false);
        ClearSelection();

        if (charIdx < 0) return;

        if (e.ClickCount >= 2)
        {
            bool wholeLine = e.ClickCount >= 3;
            (int s, int en) = layout.ExpandRange(charIdx, wholeLine);
            if (s >= 0 && en >= s)
            {
                _anchorPage = slot.PageIndex;
                _anchorChar = s;
                _activePage = slot.PageIndex;
                _activeChar = en;
                RedrawAllSelectionOverlays();
                _selectedText = ExtractSelectedText();
                PositionSelectionActionBar();
            }
            e.Handled = true;
            return;
        }

        e.Handled = true;
        _isDraggingSelection = true;
        _dragMoved = false;
        _boxSelectMode = false;
        _dragStartViewportPt = e.GetPosition(PageScroller);
        _lastDragViewportPt = _dragStartViewportPt;
        _anchorPage = slot.PageIndex;
        _anchorChar = charIdx;
        _activePage = slot.PageIndex;
        _activeChar = charIdx;
        PagesPanel.CaptureMouse();
        _dragAutoScrollTimer.Start();
    }

    private void PagesPanel_MouseMove(object sender, MouseEventArgs e)
    {
        if (_engine is null || _slots.Count == 0) return;

        if (_isPanning)
        {
            Point cur = e.GetPosition(PageScroller);
            PageScroller.ScrollToHorizontalOffset(Math.Max(0, _panStartH - (cur.X - _panStartPt.X)));
            PageScroller.ScrollToVerticalOffset(Math.Max(0, _panStartV - (cur.Y - _panStartPt.Y)));
            return;
        }

        if (_isDrawingMarkup)
        {
            if (_drawPageIndex < 0 || _drawPageIndex >= _slots.Count) return;
            PageSlot ds = _slots[_drawPageIndex];
            Point cur = e.GetPosition(ds.Surface);
            cur = new Point(Math.Clamp(cur.X, 0, ds.Surface.Width), Math.Clamp(cur.Y, 0, ds.Surface.Height));
            _drawEndDip = cur;
            if (_toolMode == PdfToolMode.DrawInk && (_inkDipPoints.Count == 0 || (cur - _inkDipPoints[^1]).Length >= 2.0))
                _inkDipPoints.Add(cur);
            RedrawAnnotOverlayForPage(_drawPageIndex);
            return;
        }

        if (_annotDragMode != AnnotDragMode.None && _selectedAnnot is not null)
        {
            if (_annotDragPageIndex < 0 || _annotDragPageIndex >= _slots.Count) return;
            PageSlot ds = _slots[_annotDragPageIndex];
            Point cur = e.GetPosition(ds.Surface);
            cur = new Point(Math.Clamp(cur.X, 0, ds.Surface.Width), Math.Clamp(cur.Y, 0, ds.Surface.Height));
            if (!_annotDragMoved && (cur - _annotDragStartDip).Length < 3.0) return;
            _annotDragMoved = true;
            _annotLiveDipRect = ComputeDraggedAnnotRect(_annotOrigDipRect, _annotDragMode, cur - _annotDragStartDip, ds.Surface.Width, ds.Surface.Height);
            HideAnnotActionBar();
            RedrawAnnotOverlayForPage(_annotDragPageIndex);
            return;
        }

        if (_imgDragMode != AnnotDragMode.None && _pendingImageRaw is not null)
        {
            if (_pendingImagePageIndex < 0 || _pendingImagePageIndex >= _slots.Count) return;
            PageSlot ds = _slots[_pendingImagePageIndex];
            Point cur = e.GetPosition(ds.Surface);
            cur = new Point(Math.Clamp(cur.X, 0, ds.Surface.Width), Math.Clamp(cur.Y, 0, ds.Surface.Height));
            if (!_imgDragMoved && (cur - _imgDragStartDip).Length < 2.0) return;
            _imgDragMoved = true;
            bool freeStretch = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            _imgLiveDipRect = ComputeDraggedImageRect(_imgOrigDipRect, _imgDragMode, cur - _imgDragStartDip, ds.Surface.Width, ds.Surface.Height, lockAspect: !freeStretch);
            RedrawAnnotOverlayForPage(_pendingImagePageIndex);
            return;
        }

        if (_sigDragMode != AnnotDragMode.None && _pendingSigOpts is not null)
        {
            if (_pendingSigPageIndex < 0 || _pendingSigPageIndex >= _slots.Count) return;
            PageSlot ds = _slots[_pendingSigPageIndex];
            Point cur = e.GetPosition(ds.Surface);
            cur = new Point(Math.Clamp(cur.X, 0, ds.Surface.Width), Math.Clamp(cur.Y, 0, ds.Surface.Height));
            if (!_sigDragMoved && (cur - _sigDragStartDip).Length < 2.0) return;
            _sigDragMoved = true;
            _sigLiveDipRect = ComputeDraggedAnnotRect(_sigOrigDipRect, _sigDragMode, cur - _sigDragStartDip, ds.Surface.Width, ds.Surface.Height);
            RedrawAnnotOverlayForPage(_pendingSigPageIndex);
            return;
        }

        if (_redactDragMode != AnnotDragMode.None && _selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
        {
            if (_redactDragPageIndex < 0 || _redactDragPageIndex >= _slots.Count) return;
            PageSlot ds = _slots[_redactDragPageIndex];
            Point cur = e.GetPosition(ds.Surface);
            cur = new Point(Math.Clamp(cur.X, 0, ds.Surface.Width), Math.Clamp(cur.Y, 0, ds.Surface.Height));
            if (!_redactDragMoved && (cur - _redactDragStartDip).Length < 2.0) return;
            _redactDragMoved = true;
            _redactLiveDipRect = ComputeDraggedAnnotRect(_redactOrigDipRect, _redactDragMode, cur - _redactDragStartDip, ds.Surface.Width, ds.Surface.Height);
            RedrawAnnotOverlayForPage(_redactDragPageIndex);
            return;
        }

        if (!_isDraggingSelection)
        {
            if (_toolMode == PdfToolMode.AddStamp)
                UpdateStampGhostAt(e);
            UpdateHoverCursor(e);
            return;
        }

        _lastDragViewportPt = e.GetPosition(PageScroller);

        if (_boxSelectMode)
        {
            if (_boxPageIndex < 0 || _boxPageIndex >= _slots.Count) return;
            PageSlot bs = _slots[_boxPageIndex];
            Point cur = e.GetPosition(bs.Surface);
            cur = new Point(Math.Clamp(cur.X, 0, bs.Surface.Width), Math.Clamp(cur.Y, 0, bs.Surface.Height));
            Canvas.SetLeft(bs.SelectionBox, Math.Min(_boxStartPt.X, cur.X));
            Canvas.SetTop(bs.SelectionBox, Math.Min(_boxStartPt.Y, cur.Y));
            bs.SelectionBox.Width = Math.Abs(cur.X - _boxStartPt.X);
            bs.SelectionBox.Height = Math.Abs(cur.Y - _boxStartPt.Y);
            return;
        }

        if (!_dragMoved && (_lastDragViewportPt - _dragStartViewportPt).Length < 3.0)
            return;
        _dragMoved = true;

        UpdateDragSelectionAt(e);
    }

    private void PagesPanel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            PagesPanel.ReleaseMouseCapture();
            PagesPanel.Cursor = _toolMode == PdfToolMode.Hand ? Cursors.Hand : Cursors.Arrow;
            return;
        }
        if (_isDrawingMarkup)
        {
            _isDrawingMarkup = false;
            PagesPanel.ReleaseMouseCapture();
            int pIdx = _drawPageIndex;
            _drawPageIndex = -1;
            if (_engine is not null && pIdx >= 0 && pIdx < _slots.Count)
                CommitMarkupDrawing(_slots[pIdx]);
            if (pIdx >= 0 && pIdx < _slots.Count)
                RedrawAnnotOverlayForPage(pIdx);
            return;
        }

        if (_annotDragMode != AnnotDragMode.None)
        {
            AnnotDragMode finishedMode = _annotDragMode;
            PdfAnnotInfo? target = _selectedAnnot;
            int pIdx = _annotDragPageIndex;
            bool moved = _annotDragMoved;
            Rect finalDip = _annotLiveDipRect;

            _annotDragMode = AnnotDragMode.None;
            _annotDragPageIndex = -1;
            _annotDragMoved = false;
            PagesPanel.ReleaseMouseCapture();

            if (moved && target is not null && _engine is not null && pIdx >= 0 && pIdx < _slots.Count)
            {
                PageSlot slot = _slots[pIdx];
                PageCoordMap map = GetOrBuildCoordMap(slot);
                if (map.IsValid)
                {
                    Point p1 = map.DipToPdf(finalDip.TopLeft);
                    Point p2 = map.DipToPdf(finalDip.BottomRight);
                    var newPdfRect = new PdfRect(
                        Math.Min(p1.X, p2.X),
                        Math.Max(p1.Y, p2.Y),
                        Math.Max(p1.X, p2.X),
                        Math.Min(p1.Y, p2.Y));
                    try
                    {
                        byte[] updated = PdfOperations.MoveOrResizeAnnotation(_engine.RawBytes, _engine.OpenedPassword, target.PageIndex, target.AnnotIndex, newPdfRect);
                        DocumentEdited?.Invoke(updated, target.PageIndex, finishedMode == AnnotDragMode.Move ? "Markup moved" : "Markup resized");
                        ShowToast(finishedMode == AnnotDragMode.Move ? "Markup moved — Ctrl+S to save" : "Markup resized — Ctrl+S to save");
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("Annotate", "MoveOrResizeAnnotation failed", ex);
                        MessageBox.Show($"Could not update markup: {ex.Message}", "Edit Markup", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
            }
            else if (target is not null)
            {
                RedrawAnnotOverlayForPage(target.PageIndex);
                PositionAnnotActionBar(target);
            }
            return;
        }

        if (_imgDragMode != AnnotDragMode.None)
        {
            bool moved = _imgDragMoved;
            Rect finalDip = _imgLiveDipRect;
            int pIdx = _pendingImagePageIndex;
            _imgDragMode = AnnotDragMode.None;
            _imgDragMoved = false;
            PagesPanel.ReleaseMouseCapture();

            if (moved && _pendingImageRaw is not null && pIdx >= 0 && pIdx < _slots.Count)
            {
                PageSlot slot = _slots[pIdx];
                PageCoordMap map = GetOrBuildCoordMap(slot);
                if (map.IsValid)
                {
                    Point p1 = map.DipToPdf(finalDip.TopLeft);
                    Point p2 = map.DipToPdf(finalDip.BottomRight);
                    _pendingImageRect = new PdfRect(
                        Math.Min(p1.X, p2.X),
                        Math.Max(p1.Y, p2.Y),
                        Math.Max(p1.X, p2.X),
                        Math.Min(p1.Y, p2.Y));
                    UpdateImageBanner();
                }
            }
            if (pIdx >= 0 && pIdx < _slots.Count) RedrawAnnotOverlayForPage(pIdx);
            return;
        }

        if (_sigDragMode != AnnotDragMode.None)
        {
            bool moved = _sigDragMoved;
            Rect finalDip = _sigLiveDipRect;
            int pIdx = _pendingSigPageIndex;
            _sigDragMode = AnnotDragMode.None;
            _sigDragMoved = false;
            PagesPanel.ReleaseMouseCapture();

            if (moved && _pendingSigOpts is not null && pIdx >= 0 && pIdx < _slots.Count)
            {
                PageSlot slot = _slots[pIdx];
                PageCoordMap map = GetOrBuildCoordMap(slot);
                if (map.IsValid)
                {
                    Point p1 = map.DipToPdf(finalDip.TopLeft);
                    Point p2 = map.DipToPdf(finalDip.BottomRight);
                    _pendingSigRect = new PdfRect(
                        Math.Min(p1.X, p2.X),
                        Math.Max(p1.Y, p2.Y),
                        Math.Max(p1.X, p2.X),
                        Math.Min(p1.Y, p2.Y));
                    UpdateSignatureBanner();
                }
            }
            if (pIdx >= 0 && pIdx < _slots.Count) RedrawAnnotOverlayForPage(pIdx);
            return;
        }

        if (_redactDragMode != AnnotDragMode.None)
        {
            bool moved = _redactDragMoved;
            Rect finalDip = _redactLiveDipRect;
            int pIdx = _redactDragPageIndex;
            int idx = _selectedPendingRedactIndex;
            _redactDragMode = AnnotDragMode.None;
            _redactDragPageIndex = -1;
            _redactDragMoved = false;
            PagesPanel.ReleaseMouseCapture();

            if (moved && idx >= 0 && idx < _pendingRedactions.Count && pIdx >= 0 && pIdx < _slots.Count)
            {
                PageSlot slot = _slots[pIdx];
                PageCoordMap map = GetOrBuildCoordMap(slot);
                if (map.IsValid)
                {
                    Point p1 = map.DipToPdf(finalDip.TopLeft);
                    Point p2 = map.DipToPdf(finalDip.BottomRight);
                    var updatedRect = new PdfRect(
                        Math.Min(p1.X, p2.X),
                        Math.Max(p1.Y, p2.Y),
                        Math.Max(p1.X, p2.X),
                        Math.Min(p1.Y, p2.Y));
                    _pendingRedactions[idx] = _pendingRedactions[idx] with { Rect = updatedRect };
                }
            }
            if (pIdx >= 0 && pIdx < _slots.Count) RedrawAnnotOverlayForPage(pIdx);
            return;
        }

        if (!_isDraggingSelection) return;
        _isDraggingSelection = false;
        _dragAutoScrollTimer.Stop();
        PagesPanel.ReleaseMouseCapture();

        if (_engine is null)
        {
            ClearSelection();
            return;
        }

        if (_boxSelectMode)
        {
            if (_boxPageIndex < 0 || _boxPageIndex >= _slots.Count) { ClearSelection(); return; }
            PageSlot bs = _slots[_boxPageIndex];
            Point endPt = e.GetPosition(bs.Surface);
            var rect = new Rect(_boxStartPt, endPt);
            if (rect.Width < 4 || rect.Height < 4) { ClearSelection(); return; }

            if (_toolMode == PdfToolMode.CopyTable || _toolMode == PdfToolMode.QuickSum)
            {
                bs.SelectionBox.Visibility = Visibility.Collapsed;
                PageCoordMap map = GetOrBuildCoordMap(bs);
                if (map.IsValid)
                {
                    Point p1 = map.DipToPdf(rect.TopLeft);
                    Point p2 = map.DipToPdf(rect.TopRight);
                    Point p3 = map.DipToPdf(rect.BottomLeft);
                    Point p4 = map.DipToPdf(rect.BottomRight);
                    var pdfRect = new PdfRect(
                        Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X)),
                        Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y)),
                        Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X)),
                        Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y)));
                    if (_toolMode == PdfToolMode.QuickSum)
                        _ = RunQuickSumRegionAsync(bs.PageIndex, pdfRect);
                    else
                        _ = CopyRegionTableToClipboardAsync(bs.PageIndex, pdfRect);
                }
                return;
            }

            if (_toolMode == PdfToolMode.Redact)
            {
                bs.SelectionBox.Visibility = Visibility.Collapsed;
                PageCoordMap map = GetOrBuildCoordMap(bs);
                if (map.IsValid)
                {
                    Point p1 = map.DipToPdf(rect.TopLeft);
                    Point p2 = map.DipToPdf(rect.BottomRight);
                    var pdfRect = new PdfRect(
                        Math.Min(p1.X, p2.X),
                        Math.Max(p1.Y, p2.Y),
                        Math.Max(p1.X, p2.X),
                        Math.Min(p1.Y, p2.Y));
                    _pendingRedactions.Add(new RedactionRegion(bs.PageIndex, pdfRect, "Manual"));
                    UpdateRedactBanner();
                    RedrawAnnotOverlayForPage(bs.PageIndex);
                }
                return;
            }

            if (rect.Height < 10)
                rect = new Rect(rect.X, Math.Max(0, rect.Y - 6), rect.Width, rect.Height + 12);

            _selectedText = _engine.GetBoundedTextFromDipRect(bs.PageIndex, rect, bs.Surface.Width, bs.Surface.Height, _rotationSteps);
            if (string.IsNullOrWhiteSpace(_selectedText))
                ClearSelection();
            else
                PositionSelectionActionBar(bs, rect);
            return;
        }

        if (!_dragMoved)
        {
            ClearSelection();
            return;
        }

        _selectedText = ExtractSelectedText();
        if (string.IsNullOrWhiteSpace(_selectedText))
            ClearSelection();
        else
            PositionSelectionActionBar();
    }

    private void UpdateHoverCursor(MouseEventArgs e)
    {
        if (_toolMode == PdfToolMode.Hand || Keyboard.IsKeyDown(Key.Space))
        {
            HideDscHoverTip();
            PagesPanel.Cursor = Cursors.Hand;
            return;
        }
        if ((_toolMode != PdfToolMode.Select && _toolMode != PdfToolMode.Redact && _toolMode != PdfToolMode.PlaceSignature && _toolMode != PdfToolMode.PlaceImage) ||
            (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            HideDscHoverTip();
            PagesPanel.Cursor = Cursors.Cross;
            return;
        }

        (PageSlot? hitSlot, Point local) = FindStrictPageAt(e);
        if (hitSlot is null)
        {
            HideDscHoverTip();
            PagesPanel.Cursor = Cursors.Arrow;
            return;
        }
        PageSlot slot = hitSlot;

        if (_toolMode == PdfToolMode.Select)
        {
            PageCoordMap hmap = GetOrBuildCoordMap(slot);
            if (hmap.IsValid)
            {
                Point hPdf = hmap.DipToPdf(local);
                bool ctrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                if (ctrlHeld)
                {
                    PdfPageLinkInfo? hoverLink = FindPageLinkAt(slot.PageIndex, hPdf);
                    if (hoverLink is not null)
                    {
                        PagesPanel.Cursor = Cursors.Hand;
                        SetHoveredLink(hoverLink, slot);
                        return;
                    }
                }
                ClearHoveredLink();

                if (_verifiedSignatures.Count > 0 || _unsignedSigFields.Count > 0 || _formFields.Count > 0)
                {
                    SignatureVerificationResult? hoverSig = FindVerifiedSignatureAt(slot.PageIndex, hPdf);
                    if (hoverSig is not null)
                    {
                        PagesPanel.Cursor = Cursors.Hand;
                        ScheduleDscHoverTip(hoverSig, slot);
                        return;
                    }
                    UnsignedSigFieldInfo? hoverUnsigned = FindUnsignedSignatureAt(slot.PageIndex, hPdf);
                    if (hoverUnsigned is not null)
                    {
                        PagesPanel.Cursor = Cursors.Hand;
                        ScheduleUnsignedDscHoverTip(hoverUnsigned, slot);
                        return;
                    }
                    HideDscHoverTip();
                    if (FindFormFieldAt(slot.PageIndex, hPdf) is not null)
                    {
                        PagesPanel.Cursor = Cursors.Hand;
                        return;
                    }
                }
            }
        }

        ClearHoveredLink();
        HideDscHoverTip();

        // Only query text layout for pages already rendered so hovering never stalls initial page draw.
        if (!_renderedPages.Contains(slot.PageIndex))
        {
            PagesPanel.Cursor = Cursors.Arrow;
            return;
        }

        // Strictly lock-free on MouseMove: only read pre-built CoordMap + cached PageTextLayout so UI never stalls.
        if (!slot.HasCoordMap || !slot.CoordMap.IsValid)
        {
            PagesPanel.Cursor = Cursors.Arrow;
            return;
        }

        Point hoverPdf = slot.CoordMap.DipToPdf(local);
        if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null)
        {
            if (slot.PageIndex == _pendingImagePageIndex)
            {
                Rect iDip = slot.CoordMap.PdfRectToDip(_pendingImageRect);
                AnnotDragMode ic = HitTestResizeHandle(iDip, local);
                if (ic is AnnotDragMode.ResizeTL or AnnotDragMode.ResizeBR) { PagesPanel.Cursor = Cursors.SizeNWSE; return; }
                if (ic is AnnotDragMode.ResizeTR or AnnotDragMode.ResizeBL) { PagesPanel.Cursor = Cursors.SizeNESW; return; }
                if (iDip.Contains(local)) { PagesPanel.Cursor = Cursors.SizeAll; return; }
            }
            PagesPanel.Cursor = Cursors.Cross;
            return;
        }
        if (_toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null)
        {
            if (slot.PageIndex == _pendingSigPageIndex)
            {
                Rect sDip = slot.CoordMap.PdfRectToDip(_pendingSigRect);
                AnnotDragMode sc = HitTestResizeHandle(sDip, local);
                if (sc is AnnotDragMode.ResizeTL or AnnotDragMode.ResizeBR) { PagesPanel.Cursor = Cursors.SizeNWSE; return; }
                if (sc is AnnotDragMode.ResizeTR or AnnotDragMode.ResizeBL) { PagesPanel.Cursor = Cursors.SizeNESW; return; }
                if (sDip.Contains(local)) { PagesPanel.Cursor = Cursors.SizeAll; return; }
            }
            PagesPanel.Cursor = Cursors.Cross;
            return;
        }
        if (_toolMode == PdfToolMode.Redact)
        {
            if (_selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count &&
                _pendingRedactions[_selectedPendingRedactIndex].PageIndex == slot.PageIndex)
            {
                AnnotDragMode rc = HitTestResizeHandle(slot.CoordMap.PdfRectToDip(_pendingRedactions[_selectedPendingRedactIndex].Rect), local);
                if (rc is AnnotDragMode.ResizeTL or AnnotDragMode.ResizeBR) { PagesPanel.Cursor = Cursors.SizeNWSE; return; }
                if (rc is AnnotDragMode.ResizeTR or AnnotDragMode.ResizeBL) { PagesPanel.Cursor = Cursors.SizeNESW; return; }
            }
            PagesPanel.Cursor = FindPendingRedactionAt(slot.PageIndex, hoverPdf) >= 0 ? Cursors.SizeAll : Cursors.Cross;
            return;
        }
        if (_selectedAnnot is not null && _selectedAnnot.PageIndex == slot.PageIndex && CanResizeAnnot(_selectedAnnot.Kind))
        {
            AnnotDragMode corner = HitTestResizeHandle(slot.CoordMap.PdfRectToDip(_selectedAnnot.Rect), local);
            if (corner is AnnotDragMode.ResizeTL or AnnotDragMode.ResizeBR) { PagesPanel.Cursor = Cursors.SizeNWSE; return; }
            if (corner is AnnotDragMode.ResizeTR or AnnotDragMode.ResizeBL) { PagesPanel.Cursor = Cursors.SizeNESW; return; }
        }
        if (FindAnnotationAt(slot.PageIndex, hoverPdf) is not null)
        {
            PagesPanel.Cursor = Cursors.Hand;
            return;
        }
        if (_engine!.TryGetCachedTextLayout(slot.PageIndex, out PageTextLayout? layout) && layout is not null)
        {
            PagesPanel.Cursor = layout.IsOverText(hoverPdf) ? Cursors.IBeam : Cursors.Arrow;
        }
        else
        {
            PagesPanel.Cursor = Cursors.Arrow;
            _ = PrewarmPageTextAsync(slot.PageIndex);
        }
    }

    private void UpdateDragSelectionAt(MouseEventArgs e)
    {
        (PageSlot? slot, Point pos) = FindPageAt(e);
        if (slot is null || _engine is null) return;

        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;

        PageTextLayout layout = _engine.GetTextLayout(slot.PageIndex);
        int hit = layout.HitTestChar(map.DipToPdf(pos), snapToNearest: true);
        if (hit < 0) return;

        if (slot.PageIndex != _activePage || hit != _activeChar)
        {
            _activePage = slot.PageIndex;
            _activeChar = hit;
            RedrawAllSelectionOverlays();
        }
    }

    private void TickDragAutoScroll()
    {
        if (!_isDraggingSelection || _boxSelectMode) return;
        double vh = PageScroller.ViewportHeight;
        if (vh <= 0) return;

        const double edge = 36.0;
        double delta = 0;
        if (_lastDragViewportPt.Y < edge)
            delta = -Math.Clamp((edge - _lastDragViewportPt.Y) * 0.65, 6, 26);
        else if (_lastDragViewportPt.Y > vh - edge)
            delta = Math.Clamp((_lastDragViewportPt.Y - (vh - edge)) * 0.65, 6, 26);

        if (Math.Abs(delta) > 0.1)
        {
            PageScroller.ScrollToVerticalOffset(Math.Max(0, PageScroller.VerticalOffset + delta));
            _dragMoved = true;
            (PageSlot? slot, Point pos) = FindPageAtCurrentMouse();
            if (slot is not null && _engine is not null)
            {
                PageCoordMap map = GetOrBuildCoordMap(slot);
                if (map.IsValid)
                {
                    int hit = _engine.GetTextLayout(slot.PageIndex).HitTestChar(map.DipToPdf(pos), snapToNearest: true);
                    if (hit >= 0 && (slot.PageIndex != _activePage || hit != _activeChar))
                    {
                        _activePage = slot.PageIndex;
                        _activeChar = hit;
                        RedrawAllSelectionOverlays();
                    }
                }
            }
        }
    }

    private bool HasCharSelection() => _anchorPage >= 0 && _anchorChar >= 0 && _activePage >= 0 && _activeChar >= 0;

    private (int StartPage, int StartChar, int EndPage, int EndChar) GetNormalizedSelection()
    {
        if (_anchorPage < _activePage || (_anchorPage == _activePage && _anchorChar <= _activeChar))
            return (_anchorPage, _anchorChar, _activePage, _activeChar);
        return (_activePage, _activeChar, _anchorPage, _anchorChar);
    }

    private string ExtractSelectedText()
    {
        if (_engine is null || !HasCharSelection()) return string.Empty;
        (int sp, int sc, int ep, int ec) = GetNormalizedSelection();

        var sb = new StringBuilder();
        for (int p = sp; p <= ep; p++)
        {
            PageTextLayout layout = _engine.GetTextLayout(p);
            if (layout.CharCount <= 0) continue;
            int from = (p == sp) ? sc : 0;
            int to = (p == ep) ? ec : layout.CharCount - 1;
            if (to < from) continue;

            string chunk = _engine.GetTextRange(p, from, to - from + 1);
            if (sb.Length > 0 && chunk.Length > 0) sb.AppendLine();
            sb.Append(chunk);
        }
        return sb.ToString();
    }

    private void RedrawAllSelectionOverlays()
    {
        foreach (int p in _pagesWithSelection)
        {
            if (p >= 0 && p < _slots.Count)
                _slots[p].SelectionLayer.Children.Clear();
        }
        _pagesWithSelection.Clear();

        if (_engine is null || !HasCharSelection()) return;

        (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
        for (int p = sp; p <= ep; p++)
        {
            if (p < 0 || p >= _slots.Count) continue;
            PageTextLayout layout = _engine.GetTextLayout(p);
            if (layout.CharCount <= 0) continue;

            int from = (p == sp) ? sc : 0;
            int to = (p == ep) ? ec : layout.CharCount - 1;
            if (to < from) continue;

            PageSlot slot = _slots[p];
            PageCoordMap map = GetOrBuildCoordMap(slot);
            if (!map.IsValid) continue;

            List<PdfRect> bands = layout.BuildMergedSelectionRects(from, to);
            foreach (PdfRect band in bands)
            {
                Rect r = map.PdfRectToDip(band);
                if (r.IsEmpty) continue;
                var rect = new Rectangle
                {
                    Width = r.Width + 2.0,
                    Height = r.Height + 3.0,
                    Fill = SelectionFillBrush,
                    RadiusX = 2.0,
                    RadiusY = 2.0,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, Math.Max(0, r.Left - 1.0));
                Canvas.SetTop(rect, Math.Max(0, r.Top - 1.5));
                slot.SelectionLayer.Children.Add(rect);
            }
            _pagesWithSelection.Add(p);
        }
    }

    internal static Point ClampFloatingOverlayPosition(
        double anchorCenterX,
        double anchorTopY,
        double anchorHeight,
        double barWidth,
        double barHeight,
        double viewWidth,
        double viewHeight,
        double edgePad = 10.0,
        double gap = 8.0)
    {
        double maxX = Math.Max(edgePad, viewWidth - barWidth - edgePad);
        double x = Math.Clamp(anchorCenterX - barWidth * 0.5, edgePad, maxX);
        double maxY = Math.Max(edgePad, viewHeight - barHeight - edgePad);
        double y = anchorTopY - barHeight - gap;
        if (y < edgePad)
            y = anchorTopY + anchorHeight + gap;
        y = Math.Clamp(y, edgePad, maxY);
        return new Point(x, y);
    }

    private (double Width, double Height) GetVisibleViewportSize()
    {
        double w = PageScroller.ViewportWidth > 40 ? PageScroller.ViewportWidth : ViewportHost.ActualWidth;
        double h = PageScroller.ViewportHeight > 40 ? PageScroller.ViewportHeight : ViewportHost.ActualHeight;
        return (w, h);
    }

    private void PositionSelectionActionBar(PageSlot? explicitSlot = null, Rect? explicitRect = null)
    {
        if (_engine is null) { HideSelectionActionBar(); return; }

        PageSlot? slot = explicitSlot;
        Rect anchorRect = explicitRect ?? Rect.Empty;

        if (slot is null && HasCharSelection())
        {
            (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
            if (sp < 0 || sp >= _slots.Count) { HideSelectionActionBar(); return; }
            slot = _slots[sp];
            PageTextLayout layout = _engine.GetTextLayout(sp);
            int to = (sp == ep) ? ec : layout.CharCount - 1;
            var bands = layout.BuildMergedSelectionRects(sc, to);
            if (bands.Count == 0) { HideSelectionActionBar(); return; }
            PageCoordMap map = GetOrBuildCoordMap(slot);
            if (!map.IsValid) { HideSelectionActionBar(); return; }
            anchorRect = map.PdfRectToDip(bands[0]);
        }

        if (slot is null || anchorRect.IsEmpty || !slot.Surface.IsDescendantOf(ViewportHost))
        {
            HideSelectionActionBar();
            return;
        }

        Point topCenter = slot.Surface.TransformToAncestor(ViewportHost)
            .Transform(new Point(anchorRect.Left + anchorRect.Width / 2.0, anchorRect.Top));

        (double viewW, double viewH) = GetVisibleViewportSize();
        if (viewW > 40 && viewH > 40 &&
            (topCenter.Y + anchorRect.Height < 0 || topCenter.Y > viewH ||
             topCenter.X + anchorRect.Width * 0.5 < 0 || topCenter.X - anchorRect.Width * 0.5 > viewW))
        {
            HideSelectionActionBar();
            return;
        }

        bool wasHidden = SelectionActionBar.Visibility != Visibility.Visible;
        // Reset Margin before Measure: WPF DesiredSize includes Margin, so leaving the previous (x,y) Margin inflates barW/barH and drifts the bar!
        SelectionActionBar.Margin = new Thickness(0);
        SelectionActionBar.Visibility = Visibility.Visible;
        SelectionActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double barW = Math.Ceiling(SelectionActionBar.DesiredSize.Width > 10 ? SelectionActionBar.DesiredSize.Width : 340.0) + 2.0;
        double barH = Math.Ceiling(SelectionActionBar.DesiredSize.Height > 10 ? SelectionActionBar.DesiredSize.Height : 38.0) + 2.0;

        Point pos = ClampFloatingOverlayPosition(topCenter.X, topCenter.Y, anchorRect.Height, barW, barH, viewW, viewH);
        SelectionActionBar.Margin = new Thickness(pos.X, pos.Y, 0, 0);
        if (wasHidden) MotionEffects.FadeSlideIn(SelectionActionBar, fromY: 4.0, durationMs: 120);
    }

    private void HideSelectionActionBar() => SelectionActionBar.Visibility = Visibility.Collapsed;

    private void RemoveHighlightAtCurrentMouse()
    {
        if (_engine is null) return;
        (PageSlot? slot, Point pos) = FindPageAtCurrentMouse();
        if (slot is null) return;
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;

        int idx = PdfOperations.FindHighlightAnnotAt(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, map.DipToPdf(pos));
        if (idx < 0)
        {
            ShowToast("No highlight found under cursor");
            return;
        }
        try
        {
            byte[] updated = PdfOperations.DeleteAnnotation(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, idx);
            DocumentEdited?.Invoke(updated, slot.PageIndex, "Highlight removed");
            ShowToast("Highlight removed");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", "RemoveHighlight failed", ex);
            MessageBox.Show($"Could not remove highlight: {ex.Message}", "Remove Highlight", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void QuickCopy_Click(object sender, RoutedEventArgs e) => CopySelectionOrPage();
    private void QuickHighlightYellow_Click(object sender, RoutedEventArgs e) => HighlightSelection(Color.FromRgb(255, 232, 68));
    private void QuickHighlightGreen_Click(object sender, RoutedEventArgs e) => HighlightSelection(Color.FromRgb(103, 232, 122));
    private void QuickHighlightBlue_Click(object sender, RoutedEventArgs e) => HighlightSelection(Color.FromRgb(100, 196, 255));
    private void QuickHighlightPink_Click(object sender, RoutedEventArgs e) => HighlightSelection(Color.FromRgb(255, 138, 194));
    private void QuickUnderline_Click(object sender, RoutedEventArgs e) => AddTextMarkupSelection(PdfAnnotKind.Underline, Color.FromRgb(30, 136, 229));
    private void QuickStrikeout_Click(object sender, RoutedEventArgs e) => AddTextMarkupSelection(PdfAnnotKind.Strikeout, Color.FromRgb(229, 57, 53));
    private void QuickEditText_Click(object sender, RoutedEventArgs e) => EditSelectedPdfText();
    private void QuickDeleteText_Click(object sender, RoutedEventArgs e) => DeleteSelectedPdfText();
    private void QuickAddLink_Click(object sender, RoutedEventArgs e) => AddLinkFromSelectionRequested?.Invoke();

    private void QuickNoteSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        var sel = GetPrimarySelectionBox();
        if (sel is not { } sb) { ShowToast("Select text first to attach a note"); return; }
        string snippet = sb.SelectedText.Length > 80 ? sb.SelectedText[..80] + "..." : sb.SelectedText;
        string initial = string.IsNullOrWhiteSpace(snippet) ? "" : $"Re: \"{snippet}\"\n";
        var dlg = new NoteInputDialog("Add Note on Selection", "Comment:", initial, "Add Note") { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.NoteText)) return;
        try
        {
            PdfPageSize sz = _engine.PageSizes[sb.PageIndex];
            var pt = new Point(Math.Clamp(sb.Rect.Right + 6.0, 14.0, Math.Max(14.0, sz.WidthPt - 14.0)), Math.Clamp(sb.Rect.Top, 14.0, Math.Max(14.0, sz.HeightPt - 14.0)));
            byte[] updated = PdfOperations.AddStickyNote(_engine.RawBytes, _engine.OpenedPassword, sb.PageIndex, pt, dlg.NoteText, Environment.UserName, Color.FromRgb(255, 213, 79));
            ClearSelection();
            DocumentEdited?.Invoke(updated, sb.PageIndex, "Sticky note added");
            ShowToast("Sticky note attached — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", "QuickNoteSelection failed", ex);
            MessageBox.Show($"Could not add sticky note: {ex.Message}", "Sticky Note", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void QuickRedactSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || !HasCharSelection()) { ShowToast("Select text first to redact"); return; }
        (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
        var staged = new List<RedactionRegion>();
        for (int p = sp; p <= ep; p++)
        {
            PageTextLayout layout = _engine.GetTextLayout(p);
            if (layout.CharCount <= 0) continue;
            int from = p == sp ? sc : 0;
            int to = p == ep ? ec : layout.CharCount - 1;
            foreach (PdfRect band in BuildTightSelectionCharRects(layout, from, to))
                staged.Add(new RedactionRegion(p, band, "Manual"));
        }
        if (staged.Count == 0) { ShowToast("Could not resolve text coordinates to redact"); return; }
        ClearSelection();
        StagePendingRedactions(staged);
    }

    public (int PageIndex, PdfRect Rect, string SelectedText)? GetPrimarySelectionBox()
    {
        if (_engine is null || !HasCharSelection()) return null;
        (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
        PageTextLayout layout = _engine.GetTextLayout(sp);
        if (layout.CharCount <= 0) return null;
        int to = (sp == ep) ? ec : layout.CharCount - 1;
        List<PdfRect> bands = BuildTightSelectionCharRects(layout, sc, to);
        if (bands.Count == 0) return null;
        PdfRect union = new(
            bands.Min(b => b.Left),
            bands.Max(b => b.Top),
            bands.Max(b => b.Right),
            bands.Min(b => b.Bottom));
        return (sp, union, _selectedText.Trim());
    }

    private List<PdfPageLinkInfo> GetPageLinksCached(int pageIndex)
    {
        if (_engine is null || pageIndex < 0 || pageIndex >= _engine.PageCount) return [];
        if (_pageLinksCache.TryGetValue(pageIndex, out List<PdfPageLinkInfo>? cached))
            return cached;
        List<PdfPageLinkInfo> loaded = _engine.ReadPageLinks(pageIndex);
        _pageLinksCache[pageIndex] = loaded;
        return loaded;
    }

    private PdfPageLinkInfo? FindPageLinkAt(int pageIndex, Point pdfPt)
    {
        List<PdfPageLinkInfo> links = GetPageLinksCached(pageIndex);
        if (links.Count == 0) return null;
        const double pad = 2.5;
        for (int i = links.Count - 1; i >= 0; i--)
        {
            PdfRect r = links[i].Rect;
            if (pdfPt.X >= r.Left - pad && pdfPt.X <= r.Right + pad &&
                pdfPt.Y >= r.Bottom - pad && pdfPt.Y <= r.Top + pad)
                return links[i];
        }
        return null;
    }

    private void ActivatePageLink(PdfPageLinkInfo link)
    {
        if (_engine is null) return;
        if (link.IsExternalUrl && !string.IsNullOrWhiteSpace(link.Url))
        {
            try
            {
                string safeUrl = ManageLinksDialog.ValidateAndNormalizeExternalUrl(link.Url);
                if (!ManageLinksDialog.ConfirmOpenExternalLink(Window.GetWindow(this), safeUrl))
                    return;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(safeUrl) { UseShellExecute = true });
                ShowToast($"Opened link: {safeUrl}");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Links", $"Blocked or failed to open link '{link.Url}'", ex.Message);
                ShowToast($"Blocked unsafe or invalid link: {ex.Message}");
            }
        }
        else if (link.TargetPageIndex >= 0 && link.TargetPageIndex < _engine.PageCount)
        {
            ScrollToPage(link.TargetPageIndex + 1);
            ShowToast($"Jumped to Page {link.TargetPageIndex + 1}");
        }
    }

    private void RefreshLinkHoverForCurrentMouse()
    {
        if (_engine is null || _slots.Count == 0 || _toolMode != PdfToolMode.Select) return;
        bool ctrlHeld = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (!ctrlHeld)
        {
            if (_hoveredLink is not null)
            {
                ClearHoveredLink();
                HideDscHoverTip();
                PagesPanel.Cursor = Cursors.Arrow;
            }
            return;
        }
        (PageSlot? slot, Point local) = FindPageAtCurrentMouse();
        if (slot is null || local.X < 0 || local.Y < 0 || local.X > slot.Surface.Width || local.Y > slot.Surface.Height)
        {
            ClearHoveredLink();
            return;
        }
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;
        PdfPageLinkInfo? link = FindPageLinkAt(slot.PageIndex, map.DipToPdf(local));
        if (link is not null)
        {
            PagesPanel.Cursor = Cursors.Hand;
            SetHoveredLink(link, slot);
        }
        else
        {
            ClearHoveredLink();
        }
    }

    private static List<PdfRect> BuildTightSelectionCharRects(PageTextLayout layout, int startChar, int endChar)
    {
        var rects = new List<PdfRect>();
        if (layout.CharCount <= 0) return rects;
        int s = Math.Clamp(Math.Min(startChar, endChar), 0, layout.CharCount - 1);
        int e = Math.Clamp(Math.Max(startChar, endChar), s, layout.CharCount - 1);
        int activeLine = -1;
        double minL = 0, maxR = 0, minB = 0, maxT = 0;
        bool has = false;
        for (int i = s; i <= e; i++)
        {
            ref readonly TextCharBox c = ref layout.Chars[i];
            if (!c.HasBox) continue;
            bool extendsBand = false;
            if (has && c.LineId == activeLine)
            {
                if (layout.IsVerticalLines)
                {
                    double advTol = Math.Max((c.Right - c.Left) * 4.5, 48.0);
                    extendsBand = c.Bottom <= maxT + advTol && c.Top >= minB - advTol;
                }
                else
                {
                    double advTol = Math.Max(c.Height * 4.5, 48.0);
                    extendsBand = c.Left <= maxR + advTol && c.Right >= minL - advTol;
                }
            }
            if (!has)
            {
                activeLine = c.LineId;
                minL = c.Left; maxR = c.Right; minB = c.Bottom; maxT = c.Top;
                has = true;
            }
            else if (extendsBand)
            {
                minL = Math.Min(minL, c.Left); maxR = Math.Max(maxR, c.Right);
                minB = Math.Min(minB, c.Bottom); maxT = Math.Max(maxT, c.Top);
            }
            else
            {
                rects.Add(new PdfRect(minL, maxT, maxR, minB));
                activeLine = c.LineId;
                minL = c.Left; maxR = c.Right; minB = c.Bottom; maxT = c.Top;
            }
        }
        if (has) rects.Add(new PdfRect(minL, maxT, maxR, minB));
        return rects;
    }

    public void EditSelectedPdfText()
    {
        if (_engine is null || !HasCharSelection())
        {
            ShowToast("Select text on the page first to edit");
            return;
        }
        try
        {
            (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
            PageTextLayout layout = _engine.GetTextLayout(sp);
            if (layout.CharCount <= 0) return;
            int to = (sp == ep) ? ec : layout.CharCount - 1;
            List<PdfRect> bands = BuildTightSelectionCharRects(layout, sc, to);
            if (bands.Count == 0) return;

            EditableTextBlock? target = PdfOperations.FindTextBlockForSelection(_engine.RawBytes, _engine.OpenedPassword, sp, bands, _selectedText);
            if (target is null) return;

            var dlg = new InlineTextEditDialog(target) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;

            bool isDel = dlg.DeleteRequested || string.IsNullOrWhiteSpace(dlg.EditedText);
            byte[] updated;
            if (isDel && sp != ep)
            {
                updated = _engine.RawBytes;
                string? pwd = _engine.OpenedPassword;
                for (int p = sp; p <= ep; p++)
                {
                    PageTextLayout pl = _engine.GetTextLayout(p);
                    if (pl.CharCount <= 0) continue;
                    int pFrom = (p == sp) ? sc : 0;
                    int pTo = (p == ep) ? ec : pl.CharCount - 1;
                    if (pTo < pFrom) continue;
                    var pBands = BuildTightSelectionCharRects(pl, pFrom, pTo);
                    if (pBands.Count > 0)
                        updated = PdfOperations.DeleteTextSelectionOnPage(updated, pwd, p, pBands);
                }
            }
            else if (isDel)
            {
                updated = PdfOperations.DeleteTextSelectionOnPage(_engine.RawBytes, _engine.OpenedPassword, sp, bands);
            }
            else
            {
                updated = PdfOperations.ApplyInPlaceTextEdit(
                    _engine.RawBytes, _engine.OpenedPassword, target,
                    dlg.EditedText, dlg.SelectedFontChoice, dlg.SelectedFontSizePt, dlg.SelectedColor,
                    deleteOnly: false,
                    camouflageBgColor: dlg.SelectedCamouflageBgColor);
            }
            ClearSelection();
            DocumentEdited?.Invoke(updated, sp == ep ? sp : -1, isDel ? "PDF text deleted" : "PDF text edited");
            ShowToast(isDel ? "PDF text deleted — Ctrl+Z to undo, Ctrl+S to save" : "PDF text updated — Ctrl+Z to undo, Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("EditText", "EditSelectedPdfText failed", ex);
            MessageBox.Show($"Could not edit selected text: {ex.Message}", "Edit Text", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void DeleteSelectedPdfText()
    {
        if (_engine is null || !HasCharSelection())
        {
            ShowToast("Select text on the page first to delete");
            return;
        }
        try
        {
            (int sp, int sc, int ep, int ec) = GetNormalizedSelection();
            byte[] updated = _engine.RawBytes;
            string? pwd = _engine.OpenedPassword;
            int totalBands = 0;

            for (int p = sp; p <= ep; p++)
            {
                PageTextLayout layout = _engine.GetTextLayout(p);
                if (layout.CharCount <= 0) continue;
                int from = (p == sp) ? sc : 0;
                int to = (p == ep) ? ec : layout.CharCount - 1;
                if (to < from) continue;

                List<PdfRect> bands = BuildTightSelectionCharRects(layout, from, to);
                if (bands.Count == 0) continue;
                updated = PdfOperations.DeleteTextSelectionOnPage(updated, pwd, p, bands);
                totalBands += bands.Count;
            }

            if (totalBands == 0) return;
            ClearSelection();
            DocumentEdited?.Invoke(updated, sp == ep ? sp : -1, "Selected PDF text deleted");
            ShowToast(sp == ep
                ? "PDF text deleted — Ctrl+Z to undo, Ctrl+S to save"
                : $"Selected text deleted across {ep - sp + 1} page(s) — Ctrl+Z to undo, Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("EditText", "DeleteSelectedPdfText failed", ex);
            MessageBox.Show($"Could not delete selected text: {ex.Message}", "Delete Text", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PagesTab_Click(object sender, RoutedEventArgs e) => SwitchSidebarTab(showBookmarks: false);
    private void BookmarksTab_Click(object sender, RoutedEventArgs e) => SwitchSidebarTab(showBookmarks: true);

    private void SyncSidebarTabGlideRibbon(bool instant)
    {
        if (SidebarTabSwitcherGrid is null || SidebarTabGlideRibbon is null) return;
        double w = SidebarTabSwitcherGrid.ActualWidth;
        if (w < 20) return;
        bool showBookmarks = BookmarksTabBtn.IsChecked == true;
        SidebarTabGlideRibbon.Width = Math.Max(44.0, w * 0.5 - 8.0);
        double targetX = showBookmarks ? (w * 0.5 + 2.0) : 0.0;
        MotionEffects.GlideRibbon(SidebarTabGlideTx, TranslateTransform.XProperty, targetX, durationMs: 170, instant: instant);
    }

    public void SwitchSidebarTab(bool showBookmarks)
    {
        PagesTabBtn.IsChecked = !showBookmarks;
        BookmarksTabBtn.IsChecked = showBookmarks;
        PagesSidebarPane.Visibility = showBookmarks ? Visibility.Collapsed : Visibility.Visible;
        BookmarksSidebarPane.Visibility = showBookmarks ? Visibility.Visible : Visibility.Collapsed;
        SyncSidebarTabGlideRibbon(instant: false);
        if (!showBookmarks) ScheduleThumbRender();
    }

    private void SidebarRotatePage_Click(object sender, RoutedEventArgs e) => RotatePagePermanent(_currentPage - 1, 90);
    private void SidebarInsertPages_Click(object sender, RoutedEventArgs e) => InsertPagesRequested?.Invoke(_currentPage);
    private void SidebarExtractPages_Click(object sender, RoutedEventArgs e) => ExtractPagesRequested?.Invoke(_currentPage);
    private void SidebarDeletePage_Click(object sender, RoutedEventArgs e) => DeletePagePermanent(_currentPage - 1);

    private void BuildThumbSlots()
    {
        _thumbTops = new double[_engine!.PageCount];
        double y = 0;

        for (int i = 0; i < _engine.PageCount; i++)
        {
            int pageNum = i + 1;
            PdfPageSize pt = _engine.PageSizes[i];
            double w = 136;
            double h = Math.Round(Math.Clamp(w * (pt.HeightPt / Math.Max(1, pt.WidthPt)), 60, 220));
            double itemTotalH = h + 44;

            _thumbTops[i] = y;
            y += itemTotalH;

            var img = new Image { Width = w, Height = h, Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var pageBorder = new Border
            {
                Width = w,
                Height = h,
                Background = Brushes.White,
                CornerRadius = new CornerRadius(3),
                Child = img
            };
            var label = new TextBlock
            {
                Text = pageNum.ToString(),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                FontSize = 11,
                Opacity = 0.78
            };
            var stack = new StackPanel();
            stack.Children.Add(pageBorder);
            stack.Children.Add(label);

            var outer = new Border
            {
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = stack
            };
            int thumbIdx = i;
            outer.ContextMenu = BuildThumbContextMenu(thumbIdx);
            outer.MouseLeftButtonDown += (_, e) =>
            {
                _dragThumbFrom = thumbIdx;
                _dragThumbTarget = thumbIdx;
                _thumbDragging = false;
                _thumbMouseDownPt = e.GetPosition(ThumbPanel);
                ThumbPanel.CaptureMouse();
            };

            _thumbs.Add(new ThumbSlot(i, outer, img, label, (int)w, (int)h, itemTotalH));
            ThumbPanel.Children.Add(outer);
        }
    }

    private ContextMenu BuildThumbContextMenu(int pageIdx)
    {
        var menu = new ContextMenu();

        var rotCw = new MenuItem { Header = "Rotate Right (+90°)" };
        rotCw.Click += (_, _) => RotatePagePermanent(pageIdx, 90);

        var rotCcw = new MenuItem { Header = "Rotate Left (-90°)" };
        rotCcw.Click += (_, _) => RotatePagePermanent(pageIdx, -90);

        var extract = new MenuItem { Header = "Extract Pages..." };
        extract.Click += (_, _) => ExtractPagesRequested?.Invoke(pageIdx + 1);

        var insBefore = new MenuItem { Header = "Insert PDF Before This Page..." };
        insBefore.Click += (_, _) => InsertPagesRequested?.Invoke(pageIdx);

        var insAfter = new MenuItem { Header = "Insert PDF After This Page..." };
        insAfter.Click += (_, _) => InsertPagesRequested?.Invoke(pageIdx + 1);

        var del = new MenuItem { Header = "Delete Page" };
        del.Click += (_, _) => DeletePagePermanent(pageIdx);

        menu.Items.Add(rotCw);
        menu.Items.Add(rotCcw);
        menu.Items.Add(new Separator());
        menu.Items.Add(insBefore);
        menu.Items.Add(insAfter);
        menu.Items.Add(extract);
        menu.Items.Add(new Separator());
        menu.Items.Add(del);
        return menu;
    }

    private void ThumbPanel_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragThumbFrom < 0 || _thumbs.Count < 2) return;
        Point cur = e.GetPosition(ThumbPanel);
        if (!_thumbDragging && (cur - _thumbMouseDownPt).Length < 7.0) return;
        _thumbDragging = true;

        int target = _thumbs.Count - 1;
        double lineY = 0;
        for (int i = 0; i < _thumbs.Count; i++)
        {
            double top = _thumbTops[i];
            double h = _thumbs[i].Outer.ActualHeight > 0 ? _thumbs[i].Outer.ActualHeight + 8 : _thumbs[i].EstimatedHeight;
            if (cur.Y < top + h * 0.5)
            {
                target = i;
                lineY = Math.Max(0, top - 2);
                break;
            }
            lineY = top + h - 2;
        }

        _dragThumbTarget = target;
        ThumbDropIndicator.Width = Math.Max(120, ThumbPanel.ActualWidth - 12);
        Canvas.SetLeft(ThumbDropIndicator, 6);
        Canvas.SetTop(ThumbDropIndicator, lineY);
        ThumbDropIndicator.Visibility = Visibility.Visible;
    }

    private void ThumbPanel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragThumbFrom < 0) return;
        int from = _dragThumbFrom;
        int to = _dragThumbTarget;
        bool wasDrag = _thumbDragging;

        _dragThumbFrom = -1;
        _dragThumbTarget = -1;
        _thumbDragging = false;
        ThumbDropIndicator.Visibility = Visibility.Collapsed;
        if (ThumbPanel.IsMouseCaptured) ThumbPanel.ReleaseMouseCapture();

        if (!wasDrag)
        {
            ScrollToPage(from + 1, fromThumbClick: true);
            return;
        }

        if (_engine is null || from == to || to < 0 || to >= _engine.PageCount) return;
        try
        {
            byte[] reordered = PdfOperations.ReorderPages(_engine.RawBytes, _engine.OpenedPassword, from, to);
            DocumentEdited?.Invoke(reordered, -1, $"Moved page {from + 1} → {to + 1}");
            ShowToast($"Moved page {from + 1} to position {to + 1} — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Organize", "ReorderPages failed", ex);
            MessageBox.Show($"Could not reorder pages: {ex.Message}", "Reorder Pages", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
