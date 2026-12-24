using System.Security.Cryptography.X509Certificates;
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

    private void RedrawAllAnnotOverlays()
    {
        for (int i = 0; i < _slots.Count; i++)
            RedrawAnnotOverlayForPage(i);
    }

    private void RedrawAnnotOverlayForPage(int pageIdx)
    {
        if (_engine is null || pageIdx < 0 || pageIdx >= _slots.Count) return;
        PageSlot slot = _slots[pageIdx];
        slot.AnnotLayer.Children.Clear();
        bool hasSelectedHere = _selectedAnnot is not null && _selectedAnnot.PageIndex == pageIdx;
        bool hasLiveDrawHere = _isDrawingMarkup && _drawPageIndex == pageIdx;
        bool hasSigPreviewHere = _pendingSigOpts is not null && _pendingSigPageIndex == pageIdx;
        bool hasImgPreviewHere = _pendingImagePreview is not null && _pendingImagePageIndex == pageIdx;
        bool hasStampGhostHere = _toolMode == PdfToolMode.AddStamp && _stampGhostPageIndex == pageIdx;
        bool hasFormsHere = _highlightFormFields && _formFields.Any(f => f.PageIndex == pageIdx);
        bool hasUnsignedSigsHere = _unsignedSigFields.Any(u => u.PageIndex == pageIdx);
        bool hasHoveredLinkHere = _hoveredLink is not null && _hoveredLinkPage == pageIdx;
        if (_stickyNotes.Count == 0 && _pendingRedactions.Count == 0 && !hasSelectedHere && !hasLiveDrawHere && !hasSigPreviewHere && !hasImgPreviewHere && !hasStampGhostHere && !hasFormsHere && !hasUnsignedSigsHere && !hasHoveredLinkHere) return;

        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;

        if (hasHoveredLinkHere && _hoveredLink is PdfPageLinkInfo hl)
        {
            Rect lr = map.PdfRectToDip(hl.Rect);
            if (!lr.IsEmpty)
            {
                var linkBox = new Rectangle
                {
                    Width = Math.Max(6, lr.Width + 2),
                    Height = Math.Max(6, lr.Height + 2),
                    Fill = new SolidColorBrush(Color.FromArgb(34, 37, 99, 235)),
                    Stroke = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    StrokeThickness = 1.4,
                    RadiusX = 2.5,
                    RadiusY = 2.5,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(linkBox, Math.Max(0, lr.Left - 1));
                Canvas.SetTop(linkBox, Math.Max(0, lr.Top - 1));
                slot.AnnotLayer.Children.Add(linkBox);
            }
        }

        if (hasFormsHere)
        {
            var formFill = new SolidColorBrush(Color.FromArgb(34, 59, 130, 246));
            var formStroke = new SolidColorBrush(Color.FromArgb(145, 37, 99, 235));
            foreach (PdfFormFieldInfo ff in _formFields)
            {
                if (ff.PageIndex != pageIdx || ff.IsReadOnly) continue;
                Rect fr = map.PdfRectToDip(ff.Rect);
                if (fr.IsEmpty) continue;
                var box = new Rectangle
                {
                    Width = Math.Max(4, fr.Width),
                    Height = Math.Max(4, fr.Height),
                    Fill = formFill,
                    Stroke = formStroke,
                    StrokeThickness = 1.1,
                    RadiusX = ff.Kind == PdfFormFieldKind.RadioButton ? fr.Width * 0.5 : 2.0,
                    RadiusY = ff.Kind == PdfFormFieldKind.RadioButton ? fr.Height * 0.5 : 2.0,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(box, fr.Left);
                Canvas.SetTop(box, fr.Top);
                slot.AnnotLayer.Children.Add(box);
            }
        }

        if (hasUnsignedSigsHere)
        {
            foreach (UnsignedSigFieldInfo uf in _unsignedSigFields)
            {
                if (uf.PageIndex != pageIdx) continue;
                Rect ur = map.PdfRectToDip(uf.Rect);
                if (ur.IsEmpty || ur.Width < 10 || ur.Height < 8) continue;

                string uKey = $"{uf.PageIndex}:{uf.FieldName}";
                bool isHovered = string.Equals(_hoveredUnsignedSigKey, uKey, StringComparison.Ordinal);

                var boxFrame = new Rectangle
                {
                    Width = ur.Width,
                    Height = ur.Height,
                    Fill = new SolidColorBrush(isHovered ? Color.FromArgb(46, 220, 38, 56) : Color.FromArgb(24, 220, 38, 56)),
                    Stroke = new SolidColorBrush(isHovered ? Color.FromRgb(220, 38, 56) : Color.FromArgb(200, 185, 28, 44)),
                    StrokeThickness = isHovered ? 1.8 : 1.35,
                    StrokeDashArray = [4.0, 2.5],
                    RadiusX = 3.5,
                    RadiusY = 3.5,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(boxFrame, ur.Left);
                Canvas.SetTop(boxFrame, ur.Top);
                slot.AnnotLayer.Children.Add(boxFrame);

                if (ur.Width >= 56 && ur.Height >= 18)
                {
                    string lbl = uf.DisplayLabel.Length > 26 ? uf.DisplayLabel[..25] + "…" : uf.DisplayLabel;
                    var pill = new Border
                    {
                        MaxWidth = Math.Max(40, ur.Width - 6),
                        MaxHeight = Math.Max(14, ur.Height - 4),
                        CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(5, 1.5, 5, 1.5),
                        Background = new SolidColorBrush(isHovered ? Color.FromArgb(235, 185, 28, 44) : Color.FromArgb(215, 24, 24, 27)),
                        IsHitTestVisible = false,
                        ClipToBounds = true,
                        Child = new TextBlock
                        {
                            Text = $"Sign Here · {lbl}",
                            FontSize = ur.Height < 28 ? 9.2 : 10.2,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Brushes.White,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    };
                    Canvas.SetLeft(pill, ur.Left + 3);
                    Canvas.SetTop(pill, ur.Top + 3);
                    slot.AnnotLayer.Children.Add(pill);
                }
            }
        }

        foreach (StickyNoteInfo note in _stickyNotes)
        {
            if (note.PageIndex != pageIdx) continue;
            Rect r = map.PdfRectToDip(note.Rect);
            if (r.IsEmpty) continue;

            double size = Math.Clamp(Math.Max(r.Width, r.Height), 18, 28);
            var badge = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(5),
                Background = NoteBadgeFillBrush,
                BorderBrush = NoteBadgeStrokeBrush,
                BorderThickness = new Thickness(1.2),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "✎",
                    FontSize = size * 0.58,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(badge, Math.Max(0, r.Left));
            Canvas.SetTop(badge, Math.Max(0, r.Top));
            slot.AnnotLayer.Children.Add(badge);
        }

        for (int ri = 0; ri < _pendingRedactions.Count; ri++)
        {
            RedactionRegion reg = _pendingRedactions[ri];
            if (reg.PageIndex != pageIdx) continue;
            bool isSel = ri == _selectedPendingRedactIndex;
            Rect r = (isSel && _redactDragMode != AnnotDragMode.None && _redactDragMoved && _redactDragPageIndex == pageIdx)
                ? _redactLiveDipRect
                : map.PdfRectToDip(reg.Rect);
            if (r.IsEmpty) continue;
            var redBox = new Rectangle
            {
                Width = r.Width,
                Height = r.Height,
                Fill = isSel ? new SolidColorBrush(Color.FromArgb(105, 229, 57, 53)) : PendingRedactFillBrush,
                Stroke = isSel ? new SolidColorBrush(Color.FromRgb(42, 132, 255)) : PendingRedactStrokeBrush,
                StrokeThickness = isSel ? 2.0 : 1.6,
                StrokeDashArray = new DoubleCollection([4, 2]),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(redBox, Math.Max(0, r.Left));
            Canvas.SetTop(redBox, Math.Max(0, r.Top));
            slot.AnnotLayer.Children.Add(redBox);

            if (isSel)
            {
                foreach (Point corner in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
                {
                    var handle = new Rectangle
                    {
                        Width = 8,
                        Height = 8,
                        Fill = Brushes.White,
                        Stroke = new SolidColorBrush(Color.FromRgb(42, 132, 255)),
                        StrokeThickness = 1.6,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(handle, corner.X - 4);
                    Canvas.SetTop(handle, corner.Y - 4);
                    slot.AnnotLayer.Children.Add(handle);
                }
            }
        }

        // Interactive DSC Signature Preview Box + corner resize handles
        if (hasSigPreviewHere && _pendingSigOpts is SignatureOptions sigOpts)
        {
            Rect r = (_sigDragMode != AnnotDragMode.None && _sigDragMoved)
                ? _sigLiveDipRect
                : map.PdfRectToDip(_pendingSigRect);
            if (!r.IsEmpty)
            {
                string signer = sigOpts.Certificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
                string issuer = sigOpts.Certificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, true);
                double pw = Math.Max(68, r.Width);
                double ph = Math.Max(30, r.Height);

                UIElement stampVisual = SignPdfDialog.BuildStampPreviewElement(
                    signerName: signer,
                    issuerName: issuer,
                    dateText: PdfSignatureService.FormatIsoStampDate(DateTimeOffset.Now),
                    reason: sigOpts.Reason,
                    location: sigOpts.Location,
                    showDate: sigOpts.ShowDate,
                    showIssuer: sigOpts.ShowIssuer,
                    widthDip: Math.Max(64, pw - 4),
                    heightDip: Math.Max(26, ph - 4));

                var sigPreview = new Border
                {
                    Width = pw,
                    Height = ph,
                    BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    BorderThickness = new Thickness(1.6),
                    CornerRadius = new CornerRadius(6),
                    ClipToBounds = true,
                    IsHitTestVisible = false,
                    Child = stampVisual
                };
                Canvas.SetLeft(sigPreview, Math.Max(0, r.Left));
                Canvas.SetTop(sigPreview, Math.Max(0, r.Top));
                slot.AnnotLayer.Children.Add(sigPreview);

                foreach (Point corner in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
                {
                    var handle = new Rectangle
                    {
                        Width = 8,
                        Height = 8,
                        Fill = Brushes.White,
                        Stroke = new SolidColorBrush(Color.FromRgb(21, 122, 63)),
                        StrokeThickness = 1.6,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(handle, corner.X - 4);
                    Canvas.SetTop(handle, corner.Y - 4);
                    slot.AnnotLayer.Children.Add(handle);
                }
            }
        }

        // Custom Image Live Placement Preview + 4 corner resize handles
        if (hasImgPreviewHere && _pendingImagePreview is BitmapSource imgPrev)
        {
            Rect r = (_imgDragMode != AnnotDragMode.None && _imgDragMoved)
                ? _imgLiveDipRect
                : map.PdfRectToDip(_pendingImageRect);
            if (!r.IsEmpty)
            {
                var previewImg = new Image
                {
                    Source = imgPrev,
                    Width = Math.Max(16, r.Width),
                    Height = Math.Max(16, r.Height),
                    Stretch = Stretch.Fill,
                    IsHitTestVisible = false
                };
                RenderOptions.SetBitmapScalingMode(previewImg, BitmapScalingMode.HighQuality);
                Canvas.SetLeft(previewImg, Math.Max(0, r.Left));
                Canvas.SetTop(previewImg, Math.Max(0, r.Top));
                slot.AnnotLayer.Children.Add(previewImg);

                var frame = new Rectangle
                {
                    Width = Math.Max(16, r.Width),
                    Height = Math.Max(16, r.Height),
                    Stroke = new SolidColorBrush(Color.FromRgb(30, 136, 229)),
                    StrokeThickness = 1.8,
                    StrokeDashArray = new DoubleCollection([4, 2]),
                    Fill = Brushes.Transparent,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(frame, Math.Max(0, r.Left));
                Canvas.SetTop(frame, Math.Max(0, r.Top));
                slot.AnnotLayer.Children.Add(frame);

                foreach (Point corner in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
                {
                    var handle = new Rectangle
                    {
                        Width = 8,
                        Height = 8,
                        Fill = Brushes.White,
                        Stroke = new SolidColorBrush(Color.FromRgb(30, 136, 229)),
                        StrokeThickness = 1.6,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(handle, corner.X - 4);
                    Canvas.SetTop(handle, corner.Y - 4);
                    slot.AnnotLayer.Children.Add(handle);
                }
            }
        }

        // Live Stamp Cursor Ghost Preview
        if (hasStampGhostHere)
        {
            string label = string.IsNullOrWhiteSpace(_activeStamp.Text) ? "APPROVED" : _activeStamp.Text.Trim().ToUpperInvariant();
            double scale = _zoom * (96.0 / 72.0);
            double ghostW = Math.Max(108.0, label.Length * 10.5 + 26.0) * scale;
            double ghostH = (_activeStamp.IncludeDate ? 42.0 : 30.0) * scale;
            Color sc = _activeStamp.Color;

            var innerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            innerStack.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(sc),
                FontWeight = FontWeights.Bold,
                FontSize = Math.Clamp(14.0 * scale, 10.0, 26.0),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            if (_activeStamp.IncludeDate)
            {
                innerStack.Children.Add(new TextBlock
                {
                    Text = WindowsDateTime.FormatDate(DateTime.Now),
                    Foreground = new SolidColorBrush(sc),
                    FontSize = Math.Clamp(8.2 * scale, 7.5, 14.0),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }

            var ghost = new Border
            {
                Width = ghostW,
                Height = ghostH,
                Background = new SolidColorBrush(Color.FromArgb(215, 248, 250, 249)),
                BorderBrush = new SolidColorBrush(sc),
                BorderThickness = new Thickness(Math.Max(1.5, 2.0 * scale)),
                CornerRadius = new CornerRadius(3),
                Opacity = 0.78,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(-8.0),
                Child = new Border
                {
                    Margin = new Thickness(2.5),
                    BorderBrush = new SolidColorBrush(sc),
                    BorderThickness = new Thickness(0.8),
                    Child = innerStack
                }
            };
            Canvas.SetLeft(ghost, _stampGhostDip.X - ghostW * 0.5);
            Canvas.SetTop(ghost, _stampGhostDip.Y - ghostH * 0.5);
            slot.AnnotLayer.Children.Add(ghost);
        }

        // Selected annotation bounding box + 4 corner resize handles (or live drag preview)
        if (hasSelectedHere && _selectedAnnot is PdfAnnotInfo sel)
        {
            Rect r = (_annotDragMode != AnnotDragMode.None && _annotDragMoved && _annotDragPageIndex == pageIdx)
                ? _annotLiveDipRect
                : map.PdfRectToDip(sel.Rect);
            if (!r.IsEmpty)
            {
                var outline = new Rectangle
                {
                    Width = Math.Max(14, r.Width + 6),
                    Height = Math.Max(14, r.Height + 6),
                    Stroke = new SolidColorBrush(Color.FromRgb(42, 132, 255)),
                    StrokeThickness = 1.6,
                    StrokeDashArray = new DoubleCollection([4, 2]),
                    Fill = _annotDragMoved ? new SolidColorBrush(Color.FromArgb(26, 42, 132, 255)) : Brushes.Transparent,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(outline, Math.Max(0, r.Left - 3));
                Canvas.SetTop(outline, Math.Max(0, r.Top - 3));
                slot.AnnotLayer.Children.Add(outline);

                if (CanResizeAnnot(sel.Kind))
                {
                    foreach (Point corner in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
                    {
                        var handle = new Rectangle
                        {
                            Width = 8,
                            Height = 8,
                            Fill = Brushes.White,
                            Stroke = new SolidColorBrush(Color.FromRgb(42, 132, 255)),
                            StrokeThickness = 1.6,
                            IsHitTestVisible = false
                        };
                        Canvas.SetLeft(handle, corner.X - 4);
                        Canvas.SetTop(handle, corner.Y - 4);
                        slot.AnnotLayer.Children.Add(handle);
                    }
                }
            }
        }

        // Live preview while drawing Ink, Rect, Line, Arrow or Typewriter box
        if (hasLiveDrawHere)
        {
            var strokeBrush = new SolidColorBrush(_markupColor);
            double swDip = Math.Max(1.5, _markupStrokeWidth * _zoom);
            if (_toolMode == PdfToolMode.DrawInk && _inkDipPoints.Count >= 2)
            {
                var poly = new Polyline
                {
                    Stroke = strokeBrush,
                    StrokeThickness = swDip,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Points = new PointCollection(_inkDipPoints),
                    IsHitTestVisible = false
                };
                slot.AnnotLayer.Children.Add(poly);
            }
            else if (_toolMode is PdfToolMode.DrawRect or PdfToolMode.AddTypewriter)
            {
                var dr = new Rect(_drawStartDip, _drawEndDip);
                var box = new Rectangle
                {
                    Width = Math.Max(2, dr.Width),
                    Height = Math.Max(2, dr.Height),
                    Stroke = strokeBrush,
                    StrokeThickness = _toolMode == PdfToolMode.AddTypewriter ? 1.2 : swDip,
                    StrokeDashArray = _toolMode == PdfToolMode.AddTypewriter ? new DoubleCollection([3, 2]) : null,
                    Fill = _toolMode == PdfToolMode.AddTypewriter ? new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)) : Brushes.Transparent,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(box, dr.Left);
                Canvas.SetTop(box, dr.Top);
                slot.AnnotLayer.Children.Add(box);
            }
            else if (_toolMode is PdfToolMode.DrawLine or PdfToolMode.DrawArrow)
            {
                var ln = new Line
                {
                    X1 = _drawStartDip.X,
                    Y1 = _drawStartDip.Y,
                    X2 = _drawEndDip.X,
                    Y2 = _drawEndDip.Y,
                    Stroke = strokeBrush,
                    StrokeThickness = swDip,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                slot.AnnotLayer.Children.Add(ln);
            }
        }
    }

    // -----------------------------------------------------------------------
    // Markup Bar Handlers, Direct Manipulation & Comments Sidebar
    // -----------------------------------------------------------------------

    private void MarkupInk_Click(object sender, RoutedEventArgs e) => SetToolMode(_toolMode == PdfToolMode.DrawInk ? PdfToolMode.Select : PdfToolMode.DrawInk);
    private void MarkupRect_Click(object sender, RoutedEventArgs e) => SetToolMode(_toolMode == PdfToolMode.DrawRect ? PdfToolMode.Select : PdfToolMode.DrawRect);
    private void MarkupLine_Click(object sender, RoutedEventArgs e) => SetToolMode(_toolMode == PdfToolMode.DrawLine ? PdfToolMode.Select : PdfToolMode.DrawLine);
    private void MarkupArrow_Click(object sender, RoutedEventArgs e) => SetToolMode(_toolMode == PdfToolMode.DrawArrow ? PdfToolMode.Select : PdfToolMode.DrawArrow);
    private void MarkupText_Click(object sender, RoutedEventArgs e) => SetToolMode(_toolMode == PdfToolMode.AddTypewriter ? PdfToolMode.Select : PdfToolMode.AddTypewriter);
    private void MarkupImage_Click(object sender, RoutedEventArgs e) => ImageInsertRequested?.Invoke();
    private void CloseMarkupBar_Click(object sender, RoutedEventArgs e) => SetMarkupBarVisible(false);
    private enum CopyTableTargetMode { Both, Word, Excel }
    private CopyTableTargetMode _copyTableTarget = CopyTableTargetMode.Both;
    private TableSnipResult? _lastTableSnip;
    private int _lastTableSnipPageIndex = -1;
    private PdfRect _lastTableSnipRect;
    private PdfEngine? _lastTableSnipEngine;

    private void ExitEditTextMode_Click(object sender, RoutedEventArgs e) => SetToolMode(PdfToolMode.Select);
    private void ExitCopyTableMode_Click(object sender, RoutedEventArgs e) => SetToolMode(PdfToolMode.Select);
    private void ExitQuickSumMode_Click(object sender, RoutedEventArgs e) => SetToolMode(PdfToolMode.Select);

    private void QuickSumCopyValue_Click(object sender, RoutedEventArgs e)
    {
        if (_lastQuickSum is null || _lastQuickSum.Count == 0) return;
        string txt = QuickSumService.FormatPlainNumber(_lastQuickSum.Sum);
        ShowToast(TrySetClipboardText(txt) ? $"Copied Sum: {QuickSumService.FormatNumber(_lastQuickSum.Sum)}" : "Clipboard is busy — try again");
    }

    private void QuickSumCopyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_lastQuickSum is null || _lastQuickSum.Count == 0) return;
        string txt = QuickSumService.FormatClipboardSummary(_lastQuickSum);
        ShowToast(TrySetClipboardText(txt) ? $"Copied Quick-Sum stats ({_lastQuickSum.Count} values)" : "Clipboard is busy — try again");
    }

    private void QuickSumClose_Click(object sender, RoutedEventArgs e)
    {
        QuickSumPill.Visibility = Visibility.Collapsed;
    }

    private async Task RunQuickSumRegionAsync(int pageIndex, PdfRect pdfRect)
    {
        if (_engine is null) return;
        PdfEngine eng = _engine;
        CancellationToken ct = _docCts?.Token ?? CancellationToken.None;
        ShowToast("Tallying numbers in selection...");
        try
        {
            QuickSumResult res = await QuickSumService.ExtractRegionSumAsync(eng, pageIndex, pdfRect, useOcrForScanned: true, ct: ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, eng)) return;

            if (res.Count == 0)
            {
                QuickSumPill.Visibility = Visibility.Collapsed;
                ShowToast("No numbers detected in selection — drag over a numeric column.");
                return;
            }

            _lastQuickSum = res;
            string ocrBadge = res.UsedOcr ? " [OCR]" : "";
            QuickSumSummaryText.Text =
                $"Sum: {QuickSumService.FormatNumber(res.Sum)}   •   Count: {res.Count}   •   Avg: {QuickSumService.FormatNumber(res.Average)}   •   Min: {QuickSumService.FormatNumber(res.Min)}   •   Max: {QuickSumService.FormatNumber(res.Max)}{ocrBadge}";
            QuickSumPill.Visibility = Visibility.Visible;
            HideToast();
            AppLogger.Action("QuickSum", $"Tallied {res.Count} value(s) on page {pageIndex + 1}: Sum={QuickSumService.FormatPlainNumber(res.Sum)} (OCR={res.UsedOcr})");
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Error("QuickSum", "Quick-Sum region tally failed", ex);
            ShowToast($"Quick-Sum failed: {ex.Message}");
        }
    }

    internal void SetCopyTableMode(bool wordPreferred, bool openPreview = true)
    {
        _copyTableTarget = wordPreferred ? CopyTableTargetMode.Word : CopyTableTargetMode.Both;
        SyncCopyTableTargetButtons();
        if (CopyTablePreviewCheck is not null) CopyTablePreviewCheck.IsChecked = openPreview;
        SyncReopenPreviewButton();
        SetToolMode(PdfToolMode.CopyTable);
    }

    private void SyncReopenPreviewButton()
    {
        if (CopyTableReopenPreviewBtn is null) return;
        bool available = _lastTableSnip is not null && ReferenceEquals(_lastTableSnipEngine, _engine) && _lastTableSnipPageIndex >= 0;
        CopyTableReopenPreviewBtn.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReopenTableSnipPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_lastTableSnip is null || _engine is null || !ReferenceEquals(_lastTableSnipEngine, _engine) || _lastTableSnipPageIndex < 0)
        {
            ShowToast("Drag a box over a table first to open Table Snip Studio.");
            return;
        }
        var dlg = new TableSnipPreviewDialog(_lastTableSnip, _lastTableSnipPageIndex + 1, _engine, _lastTableSnipPageIndex, _lastTableSnipRect)
        {
            Owner = Window.GetWindow(this)
        };
        bool? ok = dlg.ShowDialog();
        if (dlg.EditedResult is not null)
            _lastTableSnip = dlg.EditedResult;
        if (ok == true && !string.IsNullOrEmpty(dlg.LastActionToast))
            ShowToast(dlg.LastActionToast);
    }

    private void SyncCopyTableTargetButtons()
    {
        if (CopyTableBothBtn is not null) CopyTableBothBtn.IsChecked = _copyTableTarget == CopyTableTargetMode.Both;
        if (CopyTableWordBtn is not null) CopyTableWordBtn.IsChecked = _copyTableTarget == CopyTableTargetMode.Word;
        if (CopyTableExcelBtn is not null) CopyTableExcelBtn.IsChecked = _copyTableTarget == CopyTableTargetMode.Excel;
    }

    private void CopyTableTargetBoth_Click(object sender, RoutedEventArgs e) { _copyTableTarget = CopyTableTargetMode.Both; SyncCopyTableTargetButtons(); }
    private void CopyTableTargetWord_Click(object sender, RoutedEventArgs e) { _copyTableTarget = CopyTableTargetMode.Word; SyncCopyTableTargetButtons(); }
    private void CopyTableTargetExcel_Click(object sender, RoutedEventArgs e) { _copyTableTarget = CopyTableTargetMode.Excel; SyncCopyTableTargetButtons(); }
    private void EditBookmarks_Click(object sender, RoutedEventArgs e) => ManageBookmarksRequested?.Invoke();
    private void CloseCommentsSidebar_Click(object sender, RoutedEventArgs e) => SetCommentsSidebarVisible(false);

    private void MarkupColorRed_Click(object sender, RoutedEventArgs e) { _markupColor = Color.FromRgb(229, 57, 53); SyncMarkupBarState(); }
    private void MarkupColorBlue_Click(object sender, RoutedEventArgs e) { _markupColor = Color.FromRgb(30, 136, 229); SyncMarkupBarState(); }
    private void MarkupColorGreen_Click(object sender, RoutedEventArgs e) { _markupColor = Color.FromRgb(30, 142, 78); SyncMarkupBarState(); }
    private void MarkupColorOrange_Click(object sender, RoutedEventArgs e) { _markupColor = Color.FromRgb(230, 126, 34); SyncMarkupBarState(); }
    private void MarkupColorBlack_Click(object sender, RoutedEventArgs e) { _markupColor = Color.FromRgb(26, 26, 26); SyncMarkupBarState(); }

    private void MarkupWidthThin_Click(object sender, RoutedEventArgs e) { _markupStrokeWidth = 1.5f; SyncMarkupBarState(); }
    private void MarkupWidthMed_Click(object sender, RoutedEventArgs e) { _markupStrokeWidth = 2.5f; SyncMarkupBarState(); }
    private void MarkupWidthBold_Click(object sender, RoutedEventArgs e) { _markupStrokeWidth = 4.0f; SyncMarkupBarState(); }

    private void CommitMarkupDrawing(PageSlot slot)
    {
        if (_engine is null) return;
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;

        try
        {
            byte[]? updated = null;
            string actionDesc = "Markup added";

            if (_toolMode == PdfToolMode.DrawInk)
            {
                if (_inkDipPoints.Count < 2) return;
                var pdfPts = _inkDipPoints.Select(map.DipToPdf).ToList();
                updated = PdfOperations.AddInk(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, pdfPts, _markupColor, _markupStrokeWidth);
                actionDesc = "Ink stroke added";
            }
            else if (_toolMode == PdfToolMode.DrawRect)
            {
                var dr = new Rect(_drawStartDip, _drawEndDip);
                if (dr.Width < 5 || dr.Height < 5) return;
                Point p1 = map.DipToPdf(dr.TopLeft);
                Point p2 = map.DipToPdf(dr.BottomRight);
                var pr = new PdfRect(Math.Min(p1.X, p2.X), Math.Max(p1.Y, p2.Y), Math.Max(p1.X, p2.X), Math.Min(p1.Y, p2.Y));
                updated = PdfOperations.AddRectangle(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, pr, _markupColor, _markupStrokeWidth);
                actionDesc = "Rectangle added";
            }
            else if (_toolMode is PdfToolMode.DrawLine or PdfToolMode.DrawArrow)
            {
                if ((_drawEndDip - _drawStartDip).Length < 6.0) return;
                Point sPdf = map.DipToPdf(_drawStartDip);
                Point ePdf = map.DipToPdf(_drawEndDip);
                bool isArrow = _toolMode == PdfToolMode.DrawArrow;
                updated = PdfOperations.AddLineOrArrow(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, sPdf, ePdf, _markupColor, _markupStrokeWidth, isArrow);
                actionDesc = isArrow ? "Arrow added" : "Line added";
            }
            else if (_toolMode == PdfToolMode.AddTypewriter)
            {
                var dr = new Rect(_drawStartDip, _drawEndDip);
                Point p1 = map.DipToPdf(dr.TopLeft);
                Point p2 = (dr.Width >= 24 && dr.Height >= 16)
                    ? map.DipToPdf(dr.BottomRight)
                    : new Point(p1.X + 180.0, p1.Y - 32.0);
                var pr = new PdfRect(Math.Min(p1.X, p2.X), Math.Max(p1.Y, p2.Y), Math.Max(p1.X, p2.X), Math.Min(p1.Y, p2.Y));

                var dlg = new NoteInputDialog("Add Typewriter Text", "Text to place on page:", "", "Insert Text") { Owner = Window.GetWindow(this) };
                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.NoteText)) return;
                Color camBg = PdfOperations.SampleBackgroundColorAtRect(_engine, slot.PageIndex, pr);
                updated = PdfOperations.AddTypewriter(_engine.RawBytes, _engine.OpenedPassword, slot.PageIndex, pr, dlg.NoteText, _markupColor, drawBox: false, camouflageBgColor: camBg);
                actionDesc = "Typewriter text added";
                SetToolMode(PdfToolMode.Select);
            }

            if (updated is not null)
            {
                DocumentEdited?.Invoke(updated, slot.PageIndex, actionDesc);
                ShowToast($"{actionDesc} — Ctrl+S to save");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", "CommitMarkupDrawing failed", ex);
            MessageBox.Show($"Could not add markup: {ex.Message}", "Markup", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool CanResizeAnnot(PdfAnnotKind kind)
        => kind is PdfAnnotKind.Rectangle or PdfAnnotKind.Typewriter or PdfAnnotKind.Stamp or PdfAnnotKind.Image or PdfAnnotKind.Ink or PdfAnnotKind.Line or PdfAnnotKind.Arrow;

    private PdfAnnotInfo? FindAnnotationAt(int pageIndex, Point pdfPt)
    {
        const double pad = 5.0;
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            PdfAnnotInfo a = _annotations[i];
            if (a.PageIndex != pageIndex) continue;
            if (pdfPt.X >= a.Rect.Left - pad && pdfPt.X <= a.Rect.Right + pad &&
                pdfPt.Y >= a.Rect.Bottom - pad && pdfPt.Y <= a.Rect.Top + pad)
                return a;
        }
        return null;
    }

    private static AnnotDragMode HitTestResizeHandle(Rect dipRect, Point pos)
    {
        const double r = 9.0;
        if ((pos - dipRect.TopLeft).Length <= r) return AnnotDragMode.ResizeTL;
        if ((pos - dipRect.TopRight).Length <= r) return AnnotDragMode.ResizeTR;
        if ((pos - dipRect.BottomLeft).Length <= r) return AnnotDragMode.ResizeBL;
        if ((pos - dipRect.BottomRight).Length <= r) return AnnotDragMode.ResizeBR;
        return AnnotDragMode.None;
    }

    private static Rect ComputeDraggedAnnotRect(Rect orig, AnnotDragMode mode, Vector delta, double pageW, double pageH)
    {
        const double minSize = 14.0;
        double l = orig.Left, t = orig.Top, r = orig.Right, b = orig.Bottom;
        switch (mode)
        {
            case AnnotDragMode.Move:
                double dx = Math.Clamp(delta.X, -orig.Left, Math.Max(0, pageW - orig.Right));
                double dy = Math.Clamp(delta.Y, -orig.Top, Math.Max(0, pageH - orig.Bottom));
                return new Rect(l + dx, t + dy, orig.Width, orig.Height);
            case AnnotDragMode.ResizeTL:
                l = Math.Clamp(orig.Left + delta.X, 0, Math.Max(0, orig.Right - minSize));
                t = Math.Clamp(orig.Top + delta.Y, 0, Math.Max(0, orig.Bottom - minSize));
                break;
            case AnnotDragMode.ResizeTR:
                r = Math.Clamp(orig.Right + delta.X, Math.Min(pageW, orig.Left + minSize), pageW);
                t = Math.Clamp(orig.Top + delta.Y, 0, Math.Max(0, orig.Bottom - minSize));
                break;
            case AnnotDragMode.ResizeBL:
                l = Math.Clamp(orig.Left + delta.X, 0, Math.Max(0, orig.Right - minSize));
                b = Math.Clamp(orig.Bottom + delta.Y, Math.Min(pageH, orig.Top + minSize), pageH);
                break;
            case AnnotDragMode.ResizeBR:
                r = Math.Clamp(orig.Right + delta.X, Math.Min(pageW, orig.Left + minSize), pageW);
                b = Math.Clamp(orig.Bottom + delta.Y, Math.Min(pageH, orig.Top + minSize), pageH);
                break;
        }
        return new Rect(new Point(l, t), new Point(r, b));
    }

    private void StartAnnotDrag(PdfAnnotInfo annot, AnnotDragMode mode, int pageIdx, Point startDip, Rect origDip)
    {
        _annotDragMode = mode;
        _annotDragPageIndex = pageIdx;
        _annotDragStartDip = startDip;
        _annotOrigDipRect = origDip;
        _annotLiveDipRect = origDip;
        _annotDragMoved = false;
        PagesPanel.CaptureMouse();
    }

    private void SelectAnnotation(PdfAnnotInfo annot)
    {
        int prevPage = _selectedAnnot?.PageIndex ?? -1;
        _selectedAnnot = annot;
        if (prevPage >= 0 && prevPage != annot.PageIndex && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
        if (annot.PageIndex >= 0 && annot.PageIndex < _slots.Count)
            RedrawAnnotOverlayForPage(annot.PageIndex);
        PositionAnnotActionBar(annot);
    }

    public void ClearSelectedAnnotation()
    {
        if (_selectedAnnot is null)
        {
            HideAnnotActionBar();
            return;
        }
        int prevPage = _selectedAnnot.PageIndex;
        _selectedAnnot = null;
        HideAnnotActionBar();
        if (prevPage >= 0 && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
    }

    private void PositionAnnotActionBar(PdfAnnotInfo annot)
    {
        if (_engine is null || annot.PageIndex < 0 || annot.PageIndex >= _slots.Count) { HideAnnotActionBar(); return; }
        PageSlot slot = _slots[annot.PageIndex];
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid || !slot.Surface.IsDescendantOf(ViewportHost)) { HideAnnotActionBar(); return; }

        Rect dipR = map.PdfRectToDip(annot.Rect);
        if (dipR.IsEmpty) { HideAnnotActionBar(); return; }

        AnnotSelectedBadge.Text = FormatAnnotKindLabel(annot.Kind);
        bool isEditable = annot.Kind is PdfAnnotKind.StickyNote or PdfAnnotKind.Typewriter or PdfAnnotKind.Image or PdfAnnotKind.Stamp;
        AnnotEditBtn.Visibility = isEditable ? Visibility.Visible : Visibility.Collapsed;
        AnnotEditBtn.Content = annot.Kind switch
        {
            PdfAnnotKind.Image => "Edit Photo",
            PdfAnnotKind.Stamp => "Edit Stamp",
            _ => "Edit"
        };
        AnnotEditBtn.ToolTip = annot.Kind switch
        {
            PdfAnnotKind.Image => "Reopen image in Photo Studio (Crop, Rotate, Background Removal)",
            PdfAnnotKind.Stamp => "Edit stamp text, color or date",
            _ => "Edit text content"
        };
        AnnotColorPanel.Visibility = annot.Kind == PdfAnnotKind.Image ? Visibility.Collapsed : Visibility.Visible;

        bool wasHidden = AnnotActionBar.Visibility != Visibility.Visible;
        AnnotActionBar.Margin = new Thickness(0);
        AnnotActionBar.Visibility = Visibility.Visible;
        AnnotActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double barW = Math.Ceiling(Math.Max(220, AnnotActionBar.DesiredSize.Width)) + 2.0;
        double barH = Math.Ceiling(Math.Max(34, AnnotActionBar.DesiredSize.Height)) + 2.0;

        Point topCenter = slot.Surface.TransformToAncestor(ViewportHost)
            .Transform(new Point(dipR.Left + dipR.Width * 0.5, dipR.Top));
        (double viewW, double viewH) = GetVisibleViewportSize();
        if (viewW > 40 && viewH > 40 &&
            (topCenter.Y + dipR.Height < 0 || topCenter.Y > viewH ||
             topCenter.X + dipR.Width * 0.5 < 0 || topCenter.X - dipR.Width * 0.5 > viewW))
        {
            HideAnnotActionBar();
            return;
        }

        Point pos = ClampFloatingOverlayPosition(topCenter.X, topCenter.Y, dipR.Height, barW, barH, viewW, viewH, edgePad: 10.0, gap: 6.0);
        AnnotActionBar.Margin = new Thickness(pos.X, pos.Y, 0, 0);
        if (wasHidden) MotionEffects.FadeSlideIn(AnnotActionBar, fromY: 4.0, durationMs: 120);
    }

    private void HideAnnotActionBar() => AnnotActionBar.Visibility = Visibility.Collapsed;

    private void EditSelectedAnnot_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAnnot is not null) EditAnnotation(_selectedAnnot);
    }

    private void EditAnnotation(PdfAnnotInfo annot)
    {
        if (_engine is null) return;
        if (annot.Kind == PdfAnnotKind.StickyNote)
        {
            var note = new StickyNoteInfo(annot.PageIndex, annot.AnnotIndex, annot.Rect, annot.Author, annot.Contents);
            var vdlg = new NoteViewerDialog(note) { Owner = Window.GetWindow(this) };
            if (vdlg.ShowDialog() != true) return;
            try
            {
                if (vdlg.DeleteRequested)
                {
                    byte[] delBytes = PdfOperations.DeleteAnnotation(_engine.RawBytes, _engine.OpenedPassword, annot.PageIndex, annot.AnnotIndex);
                    DocumentEdited?.Invoke(delBytes, annot.PageIndex, "Sticky note deleted");
                    ShowToast("Sticky note deleted");
                }
                else if (vdlg.SaveRequested && vdlg.UpdatedText != annot.Contents)
                {
                    byte[] upd = PdfOperations.UpdateAnnotation(_engine.RawBytes, _engine.OpenedPassword, annot.PageIndex, annot.AnnotIndex, newContents: vdlg.UpdatedText);
                    DocumentEdited?.Invoke(upd, annot.PageIndex, "Sticky note updated");
                    ShowToast("Sticky note updated — Ctrl+S to save");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not update note: {ex.Message}", "Sticky Note", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        else if (annot.Kind == PdfAnnotKind.Typewriter)
        {
            var dlg = new NoteInputDialog("Edit Typewriter Text", "Text:", annot.Contents, "Save Text") { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.NoteText)) return;
            try
            {
                byte[] upd = PdfOperations.UpdateAnnotation(_engine.RawBytes, _engine.OpenedPassword, annot.PageIndex, annot.AnnotIndex, newContents: dlg.NoteText);
                DocumentEdited?.Invoke(upd, annot.PageIndex, "Typewriter text updated");
                ShowToast("Typewriter text updated — Ctrl+S to save");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not update text: {ex.Message}", "Typewriter Text", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        else if (annot.Kind == PdfAnnotKind.Image)
        {
            BitmapSource? extracted = PdfOperations.ExtractImageAnnotationBitmap(_engine.RawBytes, _engine.OpenedPassword, annot.PageIndex, annot.AnnotIndex);
            if (extracted is null)
            {
                ShowToast("Could not extract embedded image for editing");
                return;
            }
            string lbl = string.IsNullOrWhiteSpace(annot.Contents) ? "Image" : annot.Contents;
            var studio = new ImageEditorDialog(extracted, lbl) { Owner = Window.GetWindow(this) };
            if (studio.ShowDialog() != true || studio.ResultImage is null) return;

            try
            {
                BitmapSource edited = studio.ResultImage;
                double aspect = edited.PixelWidth / (double)Math.Max(1, edited.PixelHeight);
                double cx = (annot.Rect.Left + annot.Rect.Right) * 0.5;
                double cy = (annot.Rect.Bottom + annot.Rect.Top) * 0.5;
                double curW = Math.Max(24.0, annot.Rect.Right - annot.Rect.Left);
                double newH = curW / Math.Max(0.15, aspect);
                PdfPageSize psz = _engine.PageSizes[annot.PageIndex];
                if (newH > psz.HeightPt * 0.85) { newH = psz.HeightPt * 0.85; curW = newH * aspect; }
                double nl = Math.Clamp(cx - curW * 0.5, 4.0, Math.Max(4.0, psz.WidthPt - curW - 4.0));
                double nb = Math.Clamp(cy - newH * 0.5, 4.0, Math.Max(4.0, psz.HeightPt - newH - 4.0));
                var newRect = new PdfRect(nl, nb + newH, nl + curW, nb);

                byte[] upd = PdfOperations.ReplaceImageAnnotation(_engine.RawBytes, _engine.OpenedPassword, annot.PageIndex, annot.AnnotIndex, newRect, edited, removeWhiteBg: false, opacity: 1.0, label: lbl);
                DocumentEdited?.Invoke(upd, annot.PageIndex, "Image edited");
                PdfAnnotInfo? reselect = _annotations.LastOrDefault(a => a.PageIndex == annot.PageIndex && a.Kind == PdfAnnotKind.Image);
                if (reselect is not null) SelectAnnotation(reselect);
                ShowToast("Image updated — Ctrl+S to save");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Annotate", "ReplaceImageAnnotation failed", ex);
                MessageBox.Show($"Could not update image: {ex.Message}", "Edit Image", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        else if (annot.Kind == PdfAnnotKind.Stamp)
        {
            (string baseLabel, bool hasDate) = ParseStampDisplayLabel(annot.Contents);
            var dlg = new StampPickerDialog(new StampConfig(string.IsNullOrEmpty(baseLabel) ? "APPROVED" : baseLabel, annot.Color, hasDate))
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                byte[] upd = PdfOperations.UpdateStampAnnotation(_engine.RawBytes, _engine.OpenedPassword, annot.PageIndex, annot.AnnotIndex, dlg.ResultStamp);
                DocumentEdited?.Invoke(upd, annot.PageIndex, "Stamp updated");
                PdfAnnotInfo? reselect = _annotations.LastOrDefault(a => a.PageIndex == annot.PageIndex && a.Kind == PdfAnnotKind.Stamp);
                if (reselect is not null) SelectAnnotation(reselect);
                ShowToast("Stamp updated — Ctrl+S to save");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Annotate", "UpdateStampAnnotation failed", ex);
                MessageBox.Show($"Could not update stamp: {ex.Message}", "Edit Stamp", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void RecolorSelectedAnnot(Color newColor)
    {
        if (_engine is null || _selectedAnnot is null) return;
        PdfAnnotInfo target = _selectedAnnot;
        try
        {
            byte[] updated = PdfOperations.UpdateAnnotation(_engine.RawBytes, _engine.OpenedPassword, target.PageIndex, target.AnnotIndex, newColor: newColor);
            DocumentEdited?.Invoke(updated, target.PageIndex, $"{FormatAnnotKindLabel(target.Kind)} recolored");
            PdfAnnotInfo? reselect = _annotations.FirstOrDefault(a => a.PageIndex == target.PageIndex && a.AnnotIndex == target.AnnotIndex)
                ?? _annotations.LastOrDefault(a => a.PageIndex == target.PageIndex && a.Kind == target.Kind);
            if (reselect is not null) SelectAnnotation(reselect);
            ShowToast("Markup color updated — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", "Recolor failed", ex);
            MessageBox.Show($"Could not recolor markup: {ex.Message}", "Recolor Markup", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RecolorAnnotYellow_Click(object sender, RoutedEventArgs e) => RecolorSelectedAnnot(Color.FromRgb(255, 232, 68));
    private void RecolorAnnotRed_Click(object sender, RoutedEventArgs e) => RecolorSelectedAnnot(Color.FromRgb(229, 57, 53));
    private void RecolorAnnotBlue_Click(object sender, RoutedEventArgs e) => RecolorSelectedAnnot(Color.FromRgb(30, 136, 229));
    private void RecolorAnnotGreen_Click(object sender, RoutedEventArgs e) => RecolorSelectedAnnot(Color.FromRgb(30, 142, 78));
    private void RecolorAnnotBlack_Click(object sender, RoutedEventArgs e) => RecolorSelectedAnnot(Color.FromRgb(26, 26, 26));

    private void DeleteSelectedAnnot_Click(object sender, RoutedEventArgs e) => DeleteSelectedAnnotation();

    public bool DeleteSelectedAnnotation()
    {
        if (_toolMode == PdfToolMode.PlaceImage && _pendingImageRaw is not null)
        {
            CancelImagePlacement();
            ShowToast("Image placement removed");
            return true;
        }
        if (_toolMode == PdfToolMode.PlaceSignature && _pendingSigOpts is not null)
        {
            CancelSignaturePlacement();
            ShowToast("Signature placement removed");
            return true;
        }
        if (_toolMode == PdfToolMode.Redact && _selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
        {
            RemoveSelectedRedactionBox();
            return true;
        }
        if (_engine is null || _selectedAnnot is null) return false;
        PdfAnnotInfo target = _selectedAnnot;
        try
        {
            byte[] updated = PdfOperations.DeleteAnnotation(_engine.RawBytes, _engine.OpenedPassword, target.PageIndex, target.AnnotIndex);
            DocumentEdited?.Invoke(updated, target.PageIndex, $"{FormatAnnotKindLabel(target.Kind)} deleted");
            ShowToast($"{FormatAnnotKindLabel(target.Kind)} deleted — Ctrl+S to save");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", "DeleteSelectedAnnotation failed", ex);
            MessageBox.Show($"Could not delete markup: {ex.Message}", "Delete Markup", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void RebuildCommentsSidebar()
    {
        CommentsListPanel.Children.Clear();
        CommentsCountText.Text = $"({_annotations.Count})";
        NoCommentsText.Visibility = _annotations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (PdfAnnotInfo annot in _annotations)
        {
            PdfAnnotInfo captured = annot;
            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 6),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var bodyStack = new StackPanel();

            var topRow = new DockPanel();
            var delBtn = new Button
            {
                Style = TryFindResource("ToolbarIconButton") as Style,
                Padding = new Thickness(5, 1, 5, 1),
                ToolTip = "Delete markup",
                Content = new TextBlock
                {
                    Text = "✕",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(239, 83, 80)),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            delBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                if (_engine is null) return;
                try
                {
                    byte[] updated = PdfOperations.DeleteAnnotation(_engine.RawBytes, _engine.OpenedPassword, captured.PageIndex, captured.AnnotIndex);
                    DocumentEdited?.Invoke(updated, captured.PageIndex, $"{FormatAnnotKindLabel(captured.Kind)} deleted");
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not delete markup: {ex.Message}", "Delete Markup", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            topRow.Children.Add(delBtn);

            if (captured.Kind is PdfAnnotKind.StickyNote or PdfAnnotKind.Typewriter or PdfAnnotKind.Image or PdfAnnotKind.Stamp)
            {
                var editItemBtn = new Button
                {
                    Style = TryFindResource("ToolbarIconButton") as Style,
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(0, 0, 2, 0),
                    ToolTip = "Edit markup",
                    Content = new TextBlock { Text = "Edit", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }
                };
                editItemBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    SelectAnnotation(captured);
                    EditAnnotation(captured);
                };
                DockPanel.SetDock(editItemBtn, Dock.Right);
                topRow.Children.Add(editItemBtn);
            }

            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = new SolidColorBrush(captured.Color),
                Stroke = new SolidColorBrush(Color.FromArgb(110, 128, 128, 128)),
                StrokeThickness = 0.8,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = $"Page {captured.PageIndex + 1} • {FormatAnnotKindLabel(captured.Kind)}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            topRow.Children.Add(titleStack);
            bodyStack.Children.Add(topRow);

            string preview = !string.IsNullOrWhiteSpace(captured.Contents)
                ? captured.Contents.Replace("\r", "").Replace("\n", " ")
                : (string.IsNullOrWhiteSpace(captured.Author) ? "Vector markup" : $"By {captured.Author}");
            bodyStack.Children.Add(new TextBlock
            {
                Text = preview,
                FontSize = 11.5,
                Opacity = 0.78,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 36,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            card.Child = bodyStack;
            card.MouseLeftButtonUp += (_, _) =>
            {
                ScrollToPage(captured.PageIndex + 1);
                SelectAnnotation(captured);
            };
            CommentsListPanel.Children.Add(card);
        }
    }

    internal static (string BaseLabel, bool HasDate) ParseStampDisplayLabel(string? contents)
    {
        string raw = (contents ?? "APPROVED").Trim();
        if (string.IsNullOrEmpty(raw)) return ("APPROVED", false);
        // Match trailing parenthesized dates across Windows locales: dd-MM-yyyy, MM/dd/yyyy, yyyy-MM-dd, dd MMM yyyy, dd.MM.yyyy
        var m = System.Text.RegularExpressions.Regex.Match(
            raw,
            @"\s*\((\d{1,4}[-/\.\s](?:[A-Za-z]{3,9}|\d{1,2})[-/\.\s]\d{2,4})\)$");
        if (m.Success)
        {
            string stripped = raw[..m.Index].Trim();
            return (string.IsNullOrEmpty(stripped) ? "APPROVED" : stripped, true);
        }
        return (raw, false);
    }

    private static string FormatAnnotKindLabel(PdfAnnotKind kind) => kind switch
    {
        PdfAnnotKind.Highlight => "Highlight",
        PdfAnnotKind.Underline => "Underline",
        PdfAnnotKind.Strikeout => "Strikeout",
        PdfAnnotKind.StickyNote => "Sticky Note",
        PdfAnnotKind.Typewriter => "Typewriter",
        PdfAnnotKind.Ink => "Ink",
        PdfAnnotKind.Rectangle => "Rectangle",
        PdfAnnotKind.Line => "Line",
        PdfAnnotKind.Arrow => "Arrow",
        PdfAnnotKind.Stamp => "Stamp",
        PdfAnnotKind.Image => "Image",
        _ => "Markup"
    };

#if INCLUDE_QA_TOOLS
    internal void ShowAuditMarkupAndCommentsOverlay()
    {
        if (_engine is null || _slots.Count == 0) return;
        _annotations = _engine.ReadAllAnnotations();
        _stickyNotes = _annotations
            .Where(a => a.Kind == PdfAnnotKind.StickyNote)
            .Select(a => new StickyNoteInfo(a.PageIndex, a.AnnotIndex, a.Rect, a.Author, a.Contents))
            .ToList();
        SetMarkupBarVisible(true);
        SetCommentsSidebarVisible(true);
        UpdateLayout();
        RebuildCommentsSidebar();
        PdfAnnotInfo? pick = _annotations.FirstOrDefault(a => a.Kind == PdfAnnotKind.Typewriter)
            ?? _annotations.FirstOrDefault(a => a.Kind == PdfAnnotKind.Stamp)
            ?? _annotations.FirstOrDefault();
        if (pick is not null)
            SelectAnnotation(pick);
    }
#endif

    public void StagePendingRedactions(IReadOnlyList<RedactionRegion> regions)
    {
        if (_engine is null || regions.Count == 0) return;
        foreach (RedactionRegion r in regions)
            _pendingRedactions.Add(r);
        _selectedPendingRedactIndex = -1;
        SetToolMode(PdfToolMode.Redact);
        int firstPage = regions.Min(r => r.PageIndex);
        ScrollToPage(firstPage + 1);
        UpdateRedactBanner();
        RedrawAllAnnotOverlays();
        ShowToast($"Staged {regions.Count} PII box{(regions.Count == 1 ? "" : "es")} — click any box to move/resize/delete, or click 'Edit Matches / Add Words...'");
    }

    public void ReplaceStagedRedactions(IReadOnlyList<RedactionRegion> autoRegions)
    {
        if (_engine is null) return;
        var manualBoxes = _pendingRedactions
            .Where(r => string.Equals(r.Label, "Manual Redaction", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(r.Label, "Manual", StringComparison.OrdinalIgnoreCase))
            .ToList();
        _pendingRedactions.Clear();
        foreach (RedactionRegion r in autoRegions)
            _pendingRedactions.Add(r);
        foreach (RedactionRegion m in manualBoxes)
            _pendingRedactions.Add(m);
        _selectedPendingRedactIndex = -1;
        SetToolMode(PdfToolMode.Redact);
        if (_pendingRedactions.Count > 0)
            ScrollToPage(_pendingRedactions.Min(r => r.PageIndex) + 1);
        UpdateRedactBanner();
        RedrawAllAnnotOverlays();
        ShowToast($"Updated staged preview: {_pendingRedactions.Count} box{(_pendingRedactions.Count == 1 ? "" : "es")} ({manualBoxes.Count} manual kept)");
    }

    private void EditStagedRedactions_Click(object sender, RoutedEventArgs e)
        => EditStagedRedactionsRequested?.Invoke();

    public event Action<List<RedactionRegion>>? ReviewRedactionsCommitted;

    public List<RedactionRegion> GetPendingRedactionsSnapshot() => [.. _pendingRedactions];

    public void ClearPendingRedactions()
    {
        _selectedPendingRedactIndex = -1;
        if (_pendingRedactions.Count == 0)
        {
            bool wasVis = RedactBanner.Visibility == Visibility.Visible;
            RedactBanner.Visibility = Visibility.Collapsed;
            RedactRemoveSelectedBtn.Visibility = Visibility.Collapsed;
            if (wasVis) StateChanged?.Invoke();
            return;
        }
        _pendingRedactions.Clear();
        UpdateRedactBanner();
        RedrawAllAnnotOverlays();
    }

    private void UpdateRedactBanner()
    {
        bool hasBoxes = _pendingRedactions.Count > 0;
        Visibility nextVis = (hasBoxes || _toolMode == PdfToolMode.Redact) ? Visibility.Visible : Visibility.Collapsed;
        bool visChanged = RedactBanner.Visibility != nextVis;
        RedactBanner.Visibility = nextVis;
        RedactApplyBtn.IsEnabled = hasBoxes;
        RedactUndoBtn.IsEnabled = hasBoxes;
        RedactClearBtn.IsEnabled = hasBoxes;
        RedactRemoveSelectedBtn.Visibility = (_selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RedactCountText.Text = hasBoxes
            ? $"{_pendingRedactions.Count} redaction box{(_pendingRedactions.Count == 1 ? "" : "es")} marked"
            : "Redact Mode — drag on any page to mark redaction boxes (Esc to exit)";
        if (visChanged) StateChanged?.Invoke();
    }

    private void RemoveSelectedRedaction_Click(object sender, RoutedEventArgs e) => RemoveSelectedRedactionBox();

    private void RemoveSelectedRedactionBox()
    {
        if (_selectedPendingRedactIndex < 0 || _selectedPendingRedactIndex >= _pendingRedactions.Count) return;
        int p = _pendingRedactions[_selectedPendingRedactIndex].PageIndex;
        _pendingRedactions.RemoveAt(_selectedPendingRedactIndex);
        _selectedPendingRedactIndex = -1;
        UpdateRedactBanner();
        RedrawAnnotOverlayForPage(p);
    }

    private int FindPendingRedactionAt(int pageIndex, Point pdfPt)
    {
        const double pad = 4.0;
        for (int i = _pendingRedactions.Count - 1; i >= 0; i--)
        {
            RedactionRegion reg = _pendingRedactions[i];
            if (reg.PageIndex != pageIndex) continue;
            if (pdfPt.X >= reg.Rect.Left - pad && pdfPt.X <= reg.Rect.Right + pad &&
                pdfPt.Y >= reg.Rect.Bottom - pad && pdfPt.Y <= reg.Rect.Top + pad)
                return i;
        }
        return -1;
    }

    private void SelectPendingRedaction(int index)
    {
        int prevPage = (_selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
            ? _pendingRedactions[_selectedPendingRedactIndex].PageIndex
            : -1;
        _selectedPendingRedactIndex = (index >= 0 && index < _pendingRedactions.Count) ? index : -1;
        int nextPage = _selectedPendingRedactIndex >= 0 ? _pendingRedactions[_selectedPendingRedactIndex].PageIndex : -1;
        UpdateRedactBanner();
        if (prevPage >= 0 && prevPage < _slots.Count) RedrawAnnotOverlayForPage(prevPage);
        if (nextPage >= 0 && nextPage != prevPage && nextPage < _slots.Count) RedrawAnnotOverlayForPage(nextPage);
    }

    private void StartRedactDrag(AnnotDragMode mode, int pageIdx, Point startDip, Rect origDip)
    {
        _redactDragMode = mode;
        _redactDragPageIndex = pageIdx;
        _redactDragStartDip = startDip;
        _redactOrigDipRect = origDip;
        _redactLiveDipRect = origDip;
        _redactDragMoved = false;
        PagesPanel.CaptureMouse();
    }

    // --- Interactive DSC Signature Placement ---

    public void StartInteractiveSignaturePlacement(SignatureOptions opts)
    {
        if (_engine is null || _slots.Count == 0) return;
        X509Certificate2? prevCert = _pendingSigOpts?.Certificate;
        if (prevCert is not null && !ReferenceEquals(prevCert, opts.Certificate))
        {
            try { prevCert.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        }
        int prevPage = _pendingSigPageIndex;
        int pIdx = Math.Clamp(opts.PageIndex, 0, _engine.PageCount - 1);
        PdfPageSize sz = _engine.PageSizes[pIdx];
        _pendingSigOpts = opts;
        _pendingSigPageIndex = pIdx;
        _pendingSigRect = opts.VisibleRect ?? new PdfRect(sz.WidthPt - 251.0, 94.0, sz.WidthPt - 36.0, 36.0);
        if (prevPage >= 0 && prevPage != pIdx && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);

        SetToolMode(PdfToolMode.PlaceSignature);
        ScrollToPage(pIdx + 1);
        UpdateSignatureBanner();
        RedrawAnnotOverlayForPage(pIdx);
    }

    public void CancelSignaturePlacement(bool resetToolMode = true)
    {
        int prevPage = _pendingSigPageIndex;
        X509Certificate2? pendingCert = _pendingSigOpts?.Certificate;
        _pendingSigOpts = null;
        if (pendingCert is not null) { try { pendingCert.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
        _pendingSigPageIndex = -1;
        _sigDragMode = AnnotDragMode.None;
        _sigDragMoved = false;
        bool sigWasVis = SignatureBanner.Visibility == Visibility.Visible;
        SignatureBanner.Visibility = Visibility.Collapsed;
        if (prevPage >= 0 && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
        if (resetToolMode && _toolMode == PdfToolMode.PlaceSignature)
            SetToolMode(PdfToolMode.Select);
        else if (sigWasVis)
            StateChanged?.Invoke();
    }

    private void UpdateSignatureBanner()
    {
        Visibility nextVis = (_pendingSigOpts is null || _pendingSigPageIndex < 0) ? Visibility.Collapsed : Visibility.Visible;
        bool visChanged = SignatureBanner.Visibility != nextVis;
        SignatureBanner.Visibility = nextVis;
        if (nextVis == Visibility.Visible)
            SignaturePlacementText.Text = $"Signature box on Page {_pendingSigPageIndex + 1} — drag/resize or click another page, then click 'Sign & Save PDF...'";
        if (visChanged) StateChanged?.Invoke();
    }

    private void StartSigDrag(AnnotDragMode mode, Point startDip, Rect origDip)
    {
        _sigDragMode = mode;
        _sigDragStartDip = startDip;
        _sigOrigDipRect = origDip;
        _sigLiveDipRect = origDip;
        _sigDragMoved = false;
        PagesPanel.CaptureMouse();
    }

    private void ConfirmSignaturePlacement_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingSigOpts is null || _pendingSigPageIndex < 0) return;
        SignatureOptions finalOpts = _pendingSigOpts with
        {
            PageIndex = _pendingSigPageIndex,
            VisibleRect = _pendingSigRect
        };
        if (_pendingSigPageIndex >= 0 && _pendingSigPageIndex < _slots.Count && _engine is not null)
        {
            PageSlot sSlot = _slots[_pendingSigPageIndex];
            PageCoordMap sMap = _engine.GetPageCoordMap(_pendingSigPageIndex, sSlot.Surface.Width, sSlot.Surface.Height, _rotationSteps);
            MotionEffects.PlayInkRing(sSlot.AnnotLayer, sMap.PdfRectToDip(_pendingSigRect), Color.FromRgb(16, 185, 129));
        }
        SignaturePlacementConfirmed?.Invoke(finalOpts);
    }

    private void EditSignatureOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingSigOpts is null || _pendingSigPageIndex < 0) return;
        SignatureOptions current = _pendingSigOpts with
        {
            PageIndex = _pendingSigPageIndex,
            VisibleRect = _pendingSigRect
        };
        EditSignatureOptionsRequested?.Invoke(current);
    }

    private void CancelSignaturePlacement_Click(object sender, RoutedEventArgs e) => CancelSignaturePlacement();

    // --- Live Stamp Cursor Ghost ---

    private void UpdateStampGhostAt(MouseEventArgs e)
    {
        if (_engine is null || _slots.Count == 0) { ClearStampGhost(); return; }
        (PageSlot? hitSlot, Point local) = FindStrictPageAt(e);
        if (hitSlot is null)
        {
            ClearStampGhost();
            return;
        }
        PageSlot slot = hitSlot;
        int prevPage = _stampGhostPageIndex;
        _stampGhostPageIndex = slot.PageIndex;
        _stampGhostDip = local;
        if (prevPage >= 0 && prevPage != slot.PageIndex && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
        RedrawAnnotOverlayForPage(slot.PageIndex);
    }

    private void ClearStampGhost()
    {
        int prevPage = _stampGhostPageIndex;
        if (prevPage < 0) return;
        _stampGhostPageIndex = -1;
        if (prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
    }

#if INCLUDE_QA_TOOLS
    internal void ShowAuditSignaturePlacement(SignatureOptions opts) => StartInteractiveSignaturePlacement(opts);

    internal void ShowAuditStagedPiiWithSelection(IReadOnlyList<RedactionRegion> regions)
    {
        ClearPendingRedactions();
        StagePendingRedactions(regions);
        if (_pendingRedactions.Count > 0)
            SelectPendingRedaction(0);
    }
#endif

    // --- Custom Image Import & Live Interactive Placement ---

    public void StartInteractiveImagePlacement(BitmapSource rawImage, string label, BitmapSource? originalSource = null, ImageEditConfig? editConfig = null)
    {
        if (_engine is null || _slots.Count == 0) return;
        _pendingImageOriginal = originalSource ?? rawImage;
        _pendingImageConfig = editConfig;
        int pIdx = Math.Clamp(_currentPage - 1, 0, _engine.PageCount - 1);
        PdfPageSize sz = _engine.PageSizes[pIdx];

        double aspect = rawImage.PixelWidth / (double)Math.Max(1, rawImage.PixelHeight);
        double targetW = Math.Clamp(sz.WidthPt * 0.34, 80.0, sz.WidthPt - 48.0);
        double targetH = targetW / Math.Max(0.15, aspect);
        if (targetH > sz.HeightPt * 0.42)
        {
            targetH = sz.HeightPt * 0.42;
            targetW = targetH * aspect;
        }
        double left = (sz.WidthPt - targetW) * 0.5;
        double bottom = (sz.HeightPt - targetH) * 0.5;
        if (pIdx < _slots.Count && ViewportHost.ActualWidth > 40 && ViewportHost.ActualHeight > 40)
        {
            PageSlot targetSlot = _slots[pIdx];
            PageCoordMap vmap = GetOrBuildCoordMap(targetSlot);
            if (vmap.IsValid && targetSlot.Surface.IsDescendantOf(ViewportHost))
            {
                Point viewCenterDip = ViewportHost.TransformToDescendant(targetSlot.Surface)
                    .Transform(new Point(ViewportHost.ActualWidth * 0.5, ViewportHost.ActualHeight * 0.5));
                Point viewCenterPdf = vmap.DipToPdf(new Point(
                    Math.Clamp(viewCenterDip.X, 0, targetSlot.Surface.Width),
                    Math.Clamp(viewCenterDip.Y, 0, targetSlot.Surface.Height)));
                left = Math.Clamp(viewCenterPdf.X - targetW * 0.5, 12.0, Math.Max(12.0, sz.WidthPt - targetW - 12.0));
                bottom = Math.Clamp(viewCenterPdf.Y - targetH * 0.5, 12.0, Math.Max(12.0, sz.HeightPt - targetH - 12.0));
            }
        }

        _pendingImageRaw = rawImage;
        _pendingImageLabel = string.IsNullOrWhiteSpace(label) ? "Custom Image" : label;
        _pendingImagePageIndex = pIdx;
        _pendingImageRect = new PdfRect(left, bottom + targetH, left + targetW, bottom);
        _pendingImageOpacity = 1.0;
        ImageRemoveWhiteCheck.IsChecked = false;
        SyncImageOpacityButtons();
        RefreshPendingImagePreview();

        SetToolMode(PdfToolMode.PlaceImage);
        ScrollToPage(pIdx + 1);
        UpdateImageBanner();
        RedrawAnnotOverlayForPage(pIdx);
    }

    public void CancelImagePlacement(bool resetToolMode = true)
    {
        int prevPage = _pendingImagePageIndex;
        _pendingImageOriginal = null;
        _pendingImageConfig = null;
        _pendingImageRaw = null;
        _pendingImagePreview = null;
        _pendingImagePageIndex = -1;
        _imgDragMode = AnnotDragMode.None;
        _imgDragMoved = false;
        bool imgWasVis = ImageBanner.Visibility == Visibility.Visible;
        ImageBanner.Visibility = Visibility.Collapsed;
        if (prevPage >= 0 && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
        if (resetToolMode && _toolMode == PdfToolMode.PlaceImage)
            SetToolMode(PdfToolMode.Select);
        else if (imgWasVis)
            StateChanged?.Invoke();
    }

    private void UpdateImageBanner()
    {
        Visibility nextVis = (_pendingImageRaw is null || _pendingImagePageIndex < 0) ? Visibility.Collapsed : Visibility.Visible;
        bool visChanged = ImageBanner.Visibility != nextVis;
        ImageBanner.Visibility = nextVis;
        if (nextVis == Visibility.Visible)
            ImagePlacementText.Text = $"Image on Page {_pendingImagePageIndex + 1} — drag/resize • Double-click to edit • Del to remove";
        if (visChanged) StateChanged?.Invoke();
    }

    private void SyncImageOpacityButtons()
    {
        ImageOp100Toggle.IsChecked = _pendingImageOpacity >= 0.90;
        ImageOp75Toggle.IsChecked = _pendingImageOpacity >= 0.65 && _pendingImageOpacity < 0.90;
        ImageOp50Toggle.IsChecked = _pendingImageOpacity < 0.65;
    }

    private void RefreshPendingImagePreview()
    {
        if (_pendingImageRaw is null) return;
        _pendingImagePreview = PdfOperations.PrepareImageForOverlay(_pendingImageRaw, ImageRemoveWhiteCheck.IsChecked == true, _pendingImageOpacity);
        if (_pendingImagePageIndex >= 0 && _pendingImagePageIndex < _slots.Count)
            RedrawAnnotOverlayForPage(_pendingImagePageIndex);
    }

    private void SavePendingImageToLibrary_Click(object sender, RoutedEventArgs e)
    {
        BitmapSource? imgToSave = _pendingImagePreview ?? _pendingImageRaw;
        if (imgToSave is null) return;
        try
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(_pendingImageLabel);
            if (string.IsNullOrWhiteSpace(name)) name = "Saved Image";
            SavedImageLibrary.SaveImage(imgToSave, name);
            ShowToast($"Saved '{name}' to your reusable Image Library");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ImageLibrary", "SavePendingImageToLibrary failed", ex);
            ShowToast($"Could not save image: {ex.Message}");
        }
    }

    private async Task CopyRegionTableToClipboardAsync(int pageIndex, PdfRect pdfRect)
    {
        if (_engine is null) return;
        PdfEngine eng = _engine;
        CancellationToken ct = _docCts?.Token ?? CancellationToken.None;
        bool openPreview = CopyTablePreviewCheck?.IsChecked == true;
        CopyTableTargetMode target = _copyTableTarget;
        ShowToast("Extracting table structure for Word & Excel...");
        try
        {
            TableSnipResult snip = await PdfConverterService.ExtractRegionTableAsync(eng, pageIndex, pdfRect, useOcrForScanned: true, mergeWrappedRows: true, ct: ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, eng)) return;
            if (snip.RowCount == 0 || string.IsNullOrWhiteSpace(snip.Tsv))
            {
                ShowToast("No table text found inside selection — drag a slightly wider box.");
                return;
            }

            _lastTableSnip = snip;
            _lastTableSnipPageIndex = pageIndex;
            _lastTableSnipRect = pdfRect;
            _lastTableSnipEngine = eng;
            SyncReopenPreviewButton();

            if (openPreview)
            {
                var dlg = new TableSnipPreviewDialog(snip, pageIndex + 1, eng, pageIndex, pdfRect) { Owner = Window.GetWindow(this) };
                bool? ok = dlg.ShowDialog();
                if (dlg.EditedResult is not null)
                    _lastTableSnip = dlg.EditedResult;
                if (ok == true && !string.IsNullOrEmpty(dlg.LastActionToast))
                    ShowToast(dlg.LastActionToast);
                return;
            }

            bool includeHtml = target != CopyTableTargetMode.Excel;
            if (!TrySetClipboardTable(snip.Tsv, snip.CfHtmlClipboard, includeHtml: includeHtml))
            {
                ShowToast("Clipboard is busy — please try copying the table again.");
                return;
            }

            string targetLabel = target switch
            {
                CopyTableTargetMode.Word => "Word (formatted table)",
                CopyTableTargetMode.Excel => "Excel (plain TSV)",
                _ => "Word & Excel (HTML + TSV)"
            };
            AppLogger.Action("Convert", $"Copied table region ({snip.RowCount}x{snip.ColCount}, {snip.DetectionMode}) from page {pageIndex + 1} for {targetLabel}");
            ShowToast($"Copied {snip.RowCount} × {snip.ColCount} ({snip.DetectionMode}) — Ctrl+V into {targetLabel}");
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "CopyRegionTableToClipboardAsync failed", ex);
            ShowToast($"Table snip failed: {ex.Message}");
        }
    }

    private void EditPendingImage_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _pendingImageOriginal is null || _pendingImagePageIndex < 0 || _pendingImagePageIndex >= _engine.PageCount) return;
        var studio = new ImageEditorDialog(_pendingImageOriginal, _pendingImageLabel, _pendingImageConfig)
        {
            Owner = Window.GetWindow(this)
        };
        if (studio.ShowDialog() != true || studio.ResultImage is null) return;
        if (_engine is null || _pendingImagePageIndex < 0 || _pendingImagePageIndex >= _engine.PageCount) return;

        _pendingImageRaw = studio.ResultImage;
        _pendingImageConfig = studio.ResultConfig;
        double aspect = _pendingImageRaw.PixelWidth / (double)Math.Max(1, _pendingImageRaw.PixelHeight);
        double cx = (_pendingImageRect.Left + _pendingImageRect.Right) * 0.5;
        double cy = (_pendingImageRect.Bottom + _pendingImageRect.Top) * 0.5;
        double curW = Math.Max(40.0, _pendingImageRect.Right - _pendingImageRect.Left);
        double newH = curW / Math.Max(0.15, aspect);
        PdfPageSize psz = _engine.PageSizes[_pendingImagePageIndex];
        if (newH > psz.HeightPt * 0.65) { newH = psz.HeightPt * 0.65; curW = newH * aspect; }
        double nl = Math.Clamp(cx - curW * 0.5, 8.0, Math.Max(8.0, psz.WidthPt - curW - 8.0));
        double nb = Math.Clamp(cy - newH * 0.5, 8.0, Math.Max(8.0, psz.HeightPt - newH - 8.0));
        _pendingImageRect = new PdfRect(nl, nb + newH, nl + curW, nb);
        ImageRemoveWhiteCheck.IsChecked = false;
        RefreshPendingImagePreview();
    }

    private void ImageOptionsChanged_Click(object sender, RoutedEventArgs e) => RefreshPendingImagePreview();
    private void ImageOpacity100_Click(object sender, RoutedEventArgs e) { _pendingImageOpacity = 1.0; SyncImageOpacityButtons(); RefreshPendingImagePreview(); }
    private void ImageOpacity75_Click(object sender, RoutedEventArgs e) { _pendingImageOpacity = 0.75; SyncImageOpacityButtons(); RefreshPendingImagePreview(); }
    private void ImageOpacity50_Click(object sender, RoutedEventArgs e) { _pendingImageOpacity = 0.50; SyncImageOpacityButtons(); RefreshPendingImagePreview(); }

    private void StartImgDrag(AnnotDragMode mode, Point startDip, Rect origDip)
    {
        _imgDragMode = mode;
        _imgDragStartDip = startDip;
        _imgOrigDipRect = origDip;
        _imgLiveDipRect = origDip;
        _imgDragMoved = false;
        PagesPanel.CaptureMouse();
    }

    private static Rect ComputeDraggedImageRect(Rect orig, AnnotDragMode mode, Vector delta, double pageW, double pageH, bool lockAspect)
    {
        if (mode == AnnotDragMode.Move || !lockAspect)
            return ComputeDraggedAnnotRect(orig, mode, delta, pageW, pageH);

        double aspect = orig.Width / Math.Max(1.0, orig.Height);
        const double minW = 24.0;
        double l = orig.Left, t = orig.Top, r = orig.Right, b = orig.Bottom;
        switch (mode)
        {
            case AnnotDragMode.ResizeBR:
            {
                double maxW = Math.Max(1.0, pageW - l);
                double minAllowedW = Math.Min(minW, maxW);
                double maxH = Math.Max(1.0, pageH - t);
                double nw = Math.Clamp(orig.Width + delta.X, minAllowedW, maxW);
                double nh = nw / aspect;
                if (nh > maxH) { nh = maxH; nw = Math.Clamp(nh * aspect, minAllowedW, maxW); }
                return new Rect(l, t, Math.Max(1.0, nw), Math.Max(1.0, nh));
            }
            case AnnotDragMode.ResizeTR:
            {
                double maxW = Math.Max(1.0, pageW - l);
                double minAllowedW = Math.Min(minW, maxW);
                double maxH = Math.Max(1.0, b);
                double nw = Math.Clamp(orig.Width + delta.X, minAllowedW, maxW);
                double nh = nw / aspect;
                if (nh > maxH) { nh = maxH; nw = Math.Clamp(nh * aspect, minAllowedW, maxW); }
                return new Rect(l, Math.Max(0.0, b - nh), Math.Max(1.0, nw), Math.Max(1.0, nh));
            }
            case AnnotDragMode.ResizeBL:
            {
                double maxW = Math.Max(1.0, r);
                double minAllowedW = Math.Min(minW, maxW);
                double maxH = Math.Max(1.0, pageH - t);
                double nw = Math.Clamp(orig.Width - delta.X, minAllowedW, maxW);
                double nh = nw / aspect;
                if (nh > maxH) { nh = maxH; nw = Math.Clamp(nh * aspect, minAllowedW, maxW); }
                return new Rect(Math.Max(0.0, r - nw), t, Math.Max(1.0, nw), Math.Max(1.0, nh));
            }
            case AnnotDragMode.ResizeTL:
            {
                double maxW = Math.Max(1.0, r);
                double minAllowedW = Math.Min(minW, maxW);
                double maxH = Math.Max(1.0, b);
                double nw = Math.Clamp(orig.Width - delta.X, minAllowedW, maxW);
                double nh = nw / aspect;
                if (nh > maxH) { nh = maxH; nw = Math.Clamp(nh * aspect, minAllowedW, maxW); }
                return new Rect(Math.Max(0.0, r - nw), Math.Max(0.0, b - nh), Math.Max(1.0, nw), Math.Max(1.0, nh));
            }
        }
        return orig;
    }

    private void ConfirmImagePlacement_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _pendingImageRaw is null || _pendingImagePageIndex < 0) return;
        int pIdx = _pendingImagePageIndex;
        PdfRect targetRect = _pendingImageRect;
        BitmapSource rawImg = _pendingImageRaw;
        bool removeWhite = ImageRemoveWhiteCheck.IsChecked == true;
        double op = _pendingImageOpacity;
        string lbl = _pendingImageLabel;

        try
        {
            Rect imgDip = (pIdx >= 0 && pIdx < _slots.Count)
                ? _engine.GetPageCoordMap(pIdx, _slots[pIdx].Surface.Width, _slots[pIdx].Surface.Height, _rotationSteps).PdfRectToDip(targetRect)
                : Rect.Empty;
            byte[] updated = PdfOperations.AddImage(_engine.RawBytes, _engine.OpenedPassword, pIdx, targetRect, rawImg, removeWhite, op, lbl);
            CancelImagePlacement();
            DocumentEdited?.Invoke(updated, pIdx, $"Image '{lbl}' added");
            if (pIdx >= 0 && pIdx < _slots.Count && !imgDip.IsEmpty)
                MotionEffects.PlayInkRing(_slots[pIdx].AnnotLayer, imgDip, Color.FromRgb(220, 38, 56));
            ShowToast($"Placed image \"{lbl}\" — click anytime to move/resize, Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", "AddImage failed", ex);
            MessageBox.Show($"Could not apply image: {ex.Message}", "Insert Image", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CancelImagePlacement_Click(object sender, RoutedEventArgs e) => CancelImagePlacement();

#if INCLUDE_QA_TOOLS
    internal void ShowAuditImagePlacement(BitmapSource rawImage, string label) => StartInteractiveImagePlacement(rawImage, label);
    internal bool SuppressRedactionLeakModalForAudit { get; set; }
    internal int LastRedactionLeakCount { get; private set; }
#endif

    private async void ApplyRedactions_Click(object sender, RoutedEventArgs e)
    {
        if (_isApplyingRedactions || _engine is null) return;
        var regions = _pendingRedactions.ToList();
        if (ReviewRedactionsCommitted is not null)
        {
            ReviewRedactionsCommitted.Invoke(regions);
            ShowToast($"Saved {regions.Count} redaction box{(regions.Count == 1 ? "" : "es")} for this file");
            return;
        }
        if (regions.Count == 0) return;
        PdfEngine targetEngine = _engine;
        string? pwd = targetEngine.OpenedPassword;
        CancellationToken ct = _docCts?.Token ?? CancellationToken.None;

        _isApplyingRedactions = true;
        RedactApplyBtn.IsEnabled = false;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            if (MotionEffects.Enabled)
            {
                foreach (IGrouping<int, RedactionRegion> grp in regions.GroupBy(r => r.PageIndex))
                {
                    if (grp.Key < 0 || grp.Key >= _slots.Count) continue;
                    PageSlot rSlot = _slots[grp.Key];
                    PageCoordMap rMap = targetEngine.GetPageCoordMap(grp.Key, rSlot.Surface.Width, rSlot.Surface.Height, _rotationSteps);
                    List<Rect> dipBoxes = grp.Select(r => rMap.PdfRectToDip(r.Rect)).ToList();
                    MotionEffects.PlayBurnHairline(rSlot.AnnotLayer, dipBoxes);
                }
            }
            (byte[] scrubbed, List<string> remainingLeaks, List<string> leakLocations) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                List<string> redactedTerms = PdfRedaction.ExtractTextUnderRegions(targetEngine, regions);
                ct.ThrowIfCancellationRequested();
                byte[] burned = PdfRedaction.ApplyPermanentRedactions(targetEngine.RawBytes, pwd, regions, ct: ct);
                var leaks = new List<string>();
                var locs = new List<string>();
                if (redactedTerms.Count > 0)
                {
                    try { leaks = PdfRedaction.VerifyRedactedPdfLeaksDetailed(burned, null, redactedTerms, out locs); }
                    catch (Exception vex) { AppLogger.Warn("Redact", "Post-burn leak check skipped", vex.Message); }
                }
                return (burned, leaks, locs);
            }, ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, targetEngine))
            {
                ShowToast("Tab changed during redaction — operation cancelled safely to protect the active document.");
                return;
            }

            ClearPendingRedactions();
            SetToolMode(PdfToolMode.Select);
            int singlePage = regions.Select(r => r.PageIndex).Distinct().Count() == 1 ? regions[0].PageIndex : -1;
            DocumentEdited?.Invoke(scrubbed, singlePage, $"Applied {regions.Count} permanent redaction(s)");
#if INCLUDE_QA_TOOLS
            LastRedactionLeakCount = remainingLeaks.Count;
            bool suppressLeakModal = SuppressRedactionLeakModalForAudit;
#else
            const bool suppressLeakModal = false;
#endif
            ShowToast($"Permanently burned {regions.Count} redaction(s) — Ctrl+S to save");
            if (remainingLeaks.Count > 0 && !suppressLeakModal)
            {
                Mouse.OverrideCursor = null;
                string whereText = leakLocations.Count > 0
                    ? $"\n\nDetected in: {string.Join(", ", leakLocations.Take(8))}{(leakLocations.Count > 8 ? $" (+{leakLocations.Count - 8} more)" : "")}"
                    : "";
                string leakMsg = $"The redactions were burned, but {remainingLeaks.Count} piece(s) of text identical to what you redacted can still be extracted from elsewhere in this document.{whereText}\n\nReview or sanitize those locations before sharing. Text under 4 characters is not checked.";
                if (Window.GetWindow(this) is Window ownerWin)
                    MessageBox.Show(ownerWin, leakMsg, "Redaction Leak Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                else
                    MessageBox.Show(leakMsg, "Redaction Leak Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Error("Redact", "ApplyPermanentRedactions failed", ex);
            MessageBox.Show($"Redaction failed: {ex.Message}", "Permanent Redaction", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isApplyingRedactions = false;
            RedactApplyBtn.IsEnabled = _pendingRedactions.Count > 0;
            Mouse.OverrideCursor = null;
        }
    }

    private void UndoLastRedaction_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingRedactions.Count == 0) return;
        int p = _pendingRedactions[^1].PageIndex;
        _pendingRedactions.RemoveAt(_pendingRedactions.Count - 1);
        if (_selectedPendingRedactIndex >= _pendingRedactions.Count) _selectedPendingRedactIndex = -1;
        UpdateRedactBanner();
        RedrawAnnotOverlayForPage(p);
    }

    private void ClearRedactions_Click(object sender, RoutedEventArgs e) => ClearPendingRedactions();


    // -----------------------------------------------------------------------
    // Interactive AcroForm Filling
    // -----------------------------------------------------------------------

    private void UpdateFormBanner()
    {
        Visibility nextVis = _formFields.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        bool visChanged = FormBanner.Visibility != nextVis;
        FormBanner.Visibility = nextVis;
        if (nextVis == Visibility.Visible)
        {
            FormHighlightToggle.IsChecked = _highlightFormFields;
            int editable = _formFields.Count(f => !f.IsReadOnly);
            string dscPart = _unsignedSigFields.Count > 0
                ? $" + {_unsignedSigFields.Count} DSC box{(_unsignedSigFields.Count == 1 ? "" : "es")} (click to sign)"
                : string.Empty;
            FormBannerText.Text = $"Interactive Form ({editable} fillable field{(editable == 1 ? "" : "s")}{dscPart}) — click any highlighted field to fill (Tab = next field)";
        }
        if (visChanged) StateChanged?.Invoke();
    }

    private PdfFormFieldInfo? FindFormFieldAt(int pageIndex, Point pdfPt)
    {
        const double pad = 3.0;
        for (int i = _formFields.Count - 1; i >= 0; i--)
        {
            PdfFormFieldInfo f = _formFields[i];
            if (f.PageIndex != pageIndex || f.IsReadOnly) continue;
            if (pdfPt.X >= f.Rect.Left - pad && pdfPt.X <= f.Rect.Right + pad &&
                pdfPt.Y >= f.Rect.Bottom - pad && pdfPt.Y <= f.Rect.Top + pad)
                return f;
        }
        return null;
    }

    private void ActivateFormField(PageSlot slot, PdfFormFieldInfo field)
    {
        if (_engine is null || field.IsReadOnly) return;
        CloseActiveFormEditor(commit: true);

        if (field.Kind == PdfFormFieldKind.CheckBox)
        {
            CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, CheckedValue: !field.IsChecked), "Form checkbox toggled");
            return;
        }

        if (field.Kind == PdfFormFieldKind.RadioButton)
        {
            if (!field.IsChecked)
                CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, CheckedValue: true), "Form option selected");
            return;
        }

        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) return;
        Rect r = map.PdfRectToDip(field.Rect);
        if (r.IsEmpty) return;

        if (field.Kind is PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
        {
            var cb = new System.Windows.Controls.ComboBox
            {
                Width = Math.Max(70, r.Width + 4),
                Height = Math.Max(26, r.Height + 2),
                FontSize = Math.Clamp(r.Height * 0.52, 10.5, 14.0),
                Background = Brushes.White,
                Foreground = Brushes.Black,
                BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                BorderThickness = new Thickness(1.6)
            };
            foreach (string opt in field.Options) cb.Items.Add(opt);
            if (field.SelectedOptionIndex >= 0 && field.SelectedOptionIndex < cb.Items.Count)
                cb.SelectedIndex = field.SelectedOptionIndex;

            bool committed = false;
            cb.SelectionChanged += (_, _) =>
            {
                if (committed || cb.SelectedIndex < 0) return;
                committed = true;
                int sel = cb.SelectedIndex;
                CloseActiveFormEditor(commit: false);
                CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, OptionIndex: sel), "Form choice updated");
            };
            cb.PreviewKeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Escape)
                {
                    ke.Handled = true;
                    CloseActiveFormEditor(commit: false);
                }
                else if (ke.Key == Key.Tab)
                {
                    ke.Handled = true;
                    bool backwards = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                    PdfFormFieldInfo curField = field;
                    CloseActiveFormEditor(commit: false);
                    FocusAdjacentFormField(curField, backwards ? -1 : 1);
                }
            };
            cb.LostKeyboardFocus += (_, _) =>
            {
                if (!committed)
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                    {
                        if (!committed && !cb.IsKeyboardFocusWithin && !cb.IsDropDownOpen && ReferenceEquals(_activeFormEditor, cb))
                            CloseActiveFormEditor(commit: false);
                    });
                }
            };

            Canvas.SetLeft(cb, Math.Max(0, r.Left - 2));
            Canvas.SetTop(cb, Math.Max(0, r.Top - 1));
            slot.FormLayer.Children.Add(cb);
            _activeFormEditor = cb;
            _activeFormEditorPage = slot.PageIndex;
            _activeFormField = field;
            cb.Focus();
            cb.IsDropDownOpen = true;
            return;
        }

        var tb = new System.Windows.Controls.TextBox
        {
            Text = field.Value,
            Width = Math.Max(48, r.Width + 2),
            Height = Math.Max(22, r.Height + 2),
            FontSize = field.IsMultiline ? 11.5 : Math.Clamp(r.Height * 0.56, 10.0, 15.0),
            Padding = new Thickness(4, 1, 4, 1),
            Background = new SolidColorBrush(Color.FromRgb(248, 251, 255)),
            Foreground = Brushes.Black,
            CaretBrush = Brushes.Black,
            BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
            BorderThickness = new Thickness(1.6),
            AcceptsReturn = field.IsMultiline,
            TextWrapping = field.IsMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = field.IsMultiline ? VerticalAlignment.Top : VerticalAlignment.Center
        };

        tb.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Escape)
            {
                ke.Handled = true;
                CloseActiveFormEditor(commit: false);
            }
            else if (ke.Key == Key.Enter && !field.IsMultiline)
            {
                ke.Handled = true;
                CloseActiveFormEditor(commit: true);
            }
            else if (ke.Key == Key.Tab)
            {
                ke.Handled = true;
                bool backwards = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                PdfFormFieldInfo curField = field;
                CloseActiveFormEditor(commit: true);
                FocusAdjacentFormField(curField, backwards ? -1 : 1);
            }
        };
        tb.LostKeyboardFocus += (_, _) => CloseActiveFormEditor(commit: true);

        Canvas.SetLeft(tb, Math.Max(0, r.Left - 1));
        Canvas.SetTop(tb, Math.Max(0, r.Top - 1));
        slot.FormLayer.Children.Add(tb);
        _activeFormEditor = tb;
        _activeFormEditorPage = slot.PageIndex;
        _activeFormField = field;
        tb.Focus();
        tb.SelectAll();
    }

    public void CommitPendingFormEdit() => CloseActiveFormEditor(commit: true);

    private void FocusAdjacentFormField(PdfFormFieldInfo current, int step)
    {
        // Only Tab-focus text/choice inputs — never auto-toggle CheckBoxes or RadioButtons on keyboard Tab!
        var tabbable = _formFields
            .Where(f => !f.IsReadOnly && f.Kind is PdfFormFieldKind.Text or PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
            .ToList();
        if (tabbable.Count == 0) return;
        int idx = tabbable.FindIndex(f => f.PageIndex == current.PageIndex && f.AnnotIndex == current.AnnotIndex);
        if (idx < 0) idx = 0;
        int nextIdx = (idx + step + tabbable.Count) % tabbable.Count;
        PdfFormFieldInfo next = tabbable[nextIdx];
        if (next.PageIndex >= 0 && next.PageIndex < _slots.Count)
        {
            if (next.PageIndex != _currentPage - 1) ScrollToPage(next.PageIndex + 1);
            ActivateFormField(_slots[next.PageIndex], next);
        }
    }

    private void CloseActiveFormEditor(bool commit)
    {
        if (_activeFormEditor is null || _isCommittingFormEdit) return;
        _isCommittingFormEdit = true;
        try
        {
            UIElement editor = _activeFormEditor;
            int pIdx = _activeFormEditorPage;
            PdfFormFieldInfo? field = _activeFormField;

            _activeFormEditor = null;
            _activeFormEditorPage = -1;
            _activeFormField = null;

            if (pIdx >= 0 && pIdx < _slots.Count)
                _slots[pIdx].FormLayer.Children.Remove(editor);

            if (commit && field is not null && editor is System.Windows.Controls.TextBox tb &&
                !string.Equals(tb.Text, field.Value, StringComparison.Ordinal))
            {
                CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, TextValue: tb.Text), "Form field updated");
            }
        }
        finally
        {
            _isCommittingFormEdit = false;
        }
    }

    private void CommitFormEditImmediate(PdfFormFieldEdit edit, string toastMsg)
    {
        if (_engine is null) return;
        try
        {
            byte[] updated = PdfFormService.ApplyFormEdits(_engine.RawBytes, _engine.OpenedPassword, [edit]);
            DocumentEdited?.Invoke(updated, edit.PageIndex, toastMsg);
            ShowToast($"{toastMsg} — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Forms", "ApplyFormEdits failed", ex);
            MessageBox.Show($"Could not update form field: {ex.Message}", "Interactive Form", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void FormHighlightToggle_Click(object sender, RoutedEventArgs e)
    {
        _highlightFormFields = FormHighlightToggle.IsChecked == true;
        RedrawAllAnnotOverlays();
    }

    private void FormClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _formFields.Count == 0) return;
        CloseActiveFormEditor(commit: false);
        try
        {
            byte[] cleared = PdfFormService.ClearAllFormFields(_engine.RawBytes, _engine.OpenedPassword);
            DocumentEdited?.Invoke(cleared, -1, "Cleared all form fields");
            ShowToast("Cleared all editable form fields — Ctrl+Z to undo");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Forms", "ClearAllFormFields failed", ex);
            MessageBox.Show($"Could not clear form fields: {ex.Message}", "Interactive Form", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void FormFlatten_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _formFields.Count == 0) return;
        CloseActiveFormEditor(commit: true);
        try
        {
            byte[] flattened = PdfOperations.FlattenAnnotations(_engine.RawBytes, _engine.OpenedPassword);
            DocumentEdited?.Invoke(flattened, -1, "Flattened & locked form fields");
            ShowToast("Form flattened & locked permanently — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Forms", "Flatten form failed", ex);
            MessageBox.Show($"Could not flatten form: {ex.Message}", "Flatten Form", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // -----------------------------------------------------------------------
    // On-Page Interactive DSC Verification Overlays & Native XFA Form Handlers
    // -----------------------------------------------------------------------

    public void ApplyVerifiedSignatures(PdfEngine expectedEngine, List<SignatureVerificationResult> verified)
    {
        if (!ReferenceEquals(_engine, expectedEngine)) return;
        _verifiedSignatures = [.. verified];
        _ = ApplyLegacyDscVisualSwapAsync(expectedEngine, _verifiedSignatures, _docCts?.Token ?? CancellationToken.None);
    }

    private async Task ApplyLegacyDscVisualSwapAsync(PdfEngine engine, List<SignatureVerificationResult> verified, CancellationToken ct)
    {
        try
        {
            bool swapped = await Task.Run(() => engine.ApplyVerifiedLegacyDscAppearances(verified), ct);
            if (!swapped || ct.IsCancellationRequested || !ReferenceEquals(_engine, engine)) return;
            ClearRenderedPages(blankBitmaps: false);
            ClearRenderedThumbs(blankBitmaps: false);
            SchedulePageRender();
            ScheduleThumbRender();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { AppLogger.Warn("DSC", "Legacy /n1 render refresh skipped", ex.Message); }
    }

    private async Task LoadSignatureOverlaysAsync(PdfEngine engine, CancellationToken ct)
    {
        try
        {
            string? pwd = engine.OpenedPassword;
            (List<SignatureVerificationResult> verified, bool swapped) = await Task.Run(() =>
            {
                byte[] raw = engine.RawBytes;
                var res = PdfSignatureService.VerifySignatures(raw, pwd, allowOnlineRevocation: !PdfSignatureService.StrictOfflineRevocation);
                bool didSwap = engine.ApplyVerifiedLegacyDscAppearances(res);
                return (res, didSwap);
            }, ct);
            if (ct.IsCancellationRequested || _engine != engine) return;
            _verifiedSignatures = verified;
            if (swapped)
            {
                ClearRenderedPages(blankBitmaps: false);
                ClearRenderedThumbs(blankBitmaps: false);
                SchedulePageRender();
                ScheduleThumbRender();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Background signature overlay verification failed", ex);
        }
    }

    private void ScheduleDscHoverTip(SignatureVerificationResult sig, PageSlot slot)
    {
        string key = $"{sig.PageIndex}:{sig.Index}";
        if (_hoveredSigKey == key && (DscHoverCard.Visibility == Visibility.Visible || _dscHoverTimer.IsEnabled))
            return;

        _hoveredSigKey = key;
        _pendingHoverSig = sig;
        _pendingHoverSlot = slot;
        if (DscHoverCard.Visibility == Visibility.Visible)
            DscHoverCard.Visibility = Visibility.Collapsed;
        _dscHoverTimer.Stop();
        _dscHoverTimer.Start();
    }

    private void ShowDscHoverTipAnchored(SignatureVerificationResult sig, PageSlot slot)
    {
        if (_engine is null || sig.VisibleRect is not PdfRect sr || !slot.Surface.IsDescendantOf(ViewportHost))
        {
            HideDscHoverTip();
            return;
        }
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) { HideDscHoverTip(); return; }
        Rect dipR = map.PdfRectToDip(sr);
        if (dipR.IsEmpty) { HideDscHoverTip(); return; }

        string timePart = string.IsNullOrWhiteSpace(sig.SigningTime) ? "" : $"  •  {sig.SigningTime}";
        DscHoverText.Text = $"{sig.SignerName}{timePart}\n{sig.StatusSummary}\nClick to view full verification details";

        // Always reset Margin before Measure because WPF DesiredSize includes Margin
        DscHoverCard.Margin = new Thickness(0);
        DscHoverCard.Visibility = Visibility.Visible;
        DscHoverCard.Measure(new Size(340, 200));

        double cardW = Math.Ceiling(DscHoverCard.DesiredSize.Width > 10 ? DscHoverCard.DesiredSize.Width : 220.0) + 2.0;
        double cardH = Math.Ceiling(DscHoverCard.DesiredSize.Height > 10 ? DscHoverCard.DesiredSize.Height : 64.0) + 2.0;
        (double vpW, double vpH) = GetVisibleViewportSize();

        Point topCenter = slot.Surface.TransformToAncestor(ViewportHost)
            .Transform(new Point(dipR.Left + dipR.Width * 0.5, dipR.Top));
        Point pos = ClampFloatingOverlayPosition(topCenter.X, topCenter.Y, dipR.Height, cardW, cardH, vpW, vpH, edgePad: 10.0, gap: 8.0);
        DscHoverCard.Margin = new Thickness(pos.X, pos.Y, 0, 0);
        MotionEffects.FadeSlideIn(DscHoverCard, fromY: 4.0, durationMs: 120);
    }

    private void SetHoveredLink(PdfPageLinkInfo link, PageSlot slot)
    {
        string key = $"{link.PageIndex}:{link.Index}:{link.TargetLabel}";
        if (_hoveredLinkKey == key && _hoveredLinkPage == slot.PageIndex && DscHoverCard.Visibility == Visibility.Visible)
            return;

        int prevPage = _hoveredLinkPage;
        _hoveredLink = link;
        _hoveredLinkPage = slot.PageIndex;
        _hoveredLinkKey = key;
        if (prevPage >= 0 && prevPage != slot.PageIndex && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
        RedrawAnnotOverlayForPage(slot.PageIndex);
        ShowLinkHoverTipAnchored(link, slot);
    }

    private void ClearHoveredLink()
    {
        if (_hoveredLink is null && _hoveredLinkPage < 0) return;
        int prevPage = _hoveredLinkPage;
        _hoveredLink = null;
        _hoveredLinkPage = -1;
        _hoveredLinkKey = null;
        if (prevPage >= 0 && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
    }

    private void ShowLinkHoverTipAnchored(PdfPageLinkInfo link, PageSlot slot)
    {
        if (_engine is null || !slot.Surface.IsDescendantOf(ViewportHost))
        {
            HideDscHoverTip();
            return;
        }
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) { HideDscHoverTip(); return; }
        Rect dipR = map.PdfRectToDip(link.Rect);
        if (dipR.IsEmpty) { HideDscHoverTip(); return; }

        _dscHoverTimer.Stop();
        _hoveredSigKey = null;
        _pendingHoverSig = null;
        _pendingHoverSlot = null;

        DscHoverText.Text = link.IsExternalUrl
            ? $"{link.TargetLabel}\nCtrl+Click to open link"
            : $"{link.TargetLabel}\nCtrl+Click to jump to page";

        DscHoverCard.Margin = new Thickness(0);
        DscHoverCard.Visibility = Visibility.Visible;
        DscHoverCard.Measure(new Size(340, 200));

        double cardW = Math.Ceiling(DscHoverCard.DesiredSize.Width > 10 ? DscHoverCard.DesiredSize.Width : 210.0) + 2.0;
        double cardH = Math.Ceiling(DscHoverCard.DesiredSize.Height > 10 ? DscHoverCard.DesiredSize.Height : 48.0) + 2.0;
        (double vpW, double vpH) = GetVisibleViewportSize();

        Point topCenter = slot.Surface.TransformToAncestor(ViewportHost)
            .Transform(new Point(dipR.Left + dipR.Width * 0.5, dipR.Top));
        Point pos = ClampFloatingOverlayPosition(topCenter.X, topCenter.Y, dipR.Height, cardW, cardH, vpW, vpH, edgePad: 10.0, gap: 8.0);
        DscHoverCard.Margin = new Thickness(pos.X, pos.Y, 0, 0);
        MotionEffects.FadeSlideIn(DscHoverCard, fromY: 4.0, durationMs: 95);
    }

    private async Task LoadUnsignedSignatureFieldsAsync(PdfEngine engine, CancellationToken ct)
    {
        try
        {
            string? pwd = engine.OpenedPassword;
            List<UnsignedSigFieldInfo> unsigned = await Task.Run(() =>
                PdfSignatureService.ListUnsignedSignatureFields(engine.RawBytes, pwd), ct);
            if (ct.IsCancellationRequested || _engine != engine) return;
            _unsignedSigFields = unsigned;
            if (_unsignedSigFields.Count > 0)
            {
                UpdateFormBanner();
                RedrawAllAnnotOverlays();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("DSC", "Background unsigned DSC box scan skipped", ex.Message);
        }
    }

    private void ScheduleUnsignedDscHoverTip(UnsignedSigFieldInfo uf, PageSlot slot)
    {
        string key = $"{uf.PageIndex}:{uf.FieldName}";
        bool changed = !string.Equals(_hoveredUnsignedSigKey, key, StringComparison.Ordinal);
        if (!changed && (DscHoverCard.Visibility == Visibility.Visible || _dscHoverTimer.IsEnabled))
            return;

        int prevPage = _pendingHoverUnsignedSig?.PageIndex ?? -1;
        _hoveredSigKey = null;
        _pendingHoverSig = null;
        _hoveredUnsignedSigKey = key;
        _pendingHoverUnsignedSig = uf;
        _pendingHoverSlot = slot;
        if (changed)
        {
            if (prevPage >= 0 && prevPage != slot.PageIndex && prevPage < _slots.Count)
                RedrawAnnotOverlayForPage(prevPage);
            RedrawAnnotOverlayForPage(slot.PageIndex);
        }
        if (DscHoverCard.Visibility == Visibility.Visible)
            DscHoverCard.Visibility = Visibility.Collapsed;
        _dscHoverTimer.Stop();
        _dscHoverTimer.Start();
    }

    private void ShowUnsignedDscHoverTipAnchored(UnsignedSigFieldInfo uf, PageSlot slot)
    {
        if (_engine is null || !slot.Surface.IsDescendantOf(ViewportHost))
        {
            HideDscHoverTip();
            return;
        }
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) { HideDscHoverTip(); return; }
        Rect dipR = map.PdfRectToDip(uf.Rect);
        if (dipR.IsEmpty) { HideDscHoverTip(); return; }

        string fieldLine = string.Equals(uf.DisplayLabel, uf.FieldName, StringComparison.OrdinalIgnoreCase)
            ? $"Embedded DSC Box (Page {uf.PageIndex + 1})"
            : $"Field: {uf.FieldName}  •  Page {uf.PageIndex + 1}";
        DscHoverText.Text = $"Sign Here — {uf.DisplayLabel}\n{fieldLine}\nClick to select certificate & sign into this box";

        DscHoverCard.Margin = new Thickness(0);
        DscHoverCard.Visibility = Visibility.Visible;
        DscHoverCard.Measure(new Size(340, 200));

        double cardW = Math.Ceiling(DscHoverCard.DesiredSize.Width > 10 ? DscHoverCard.DesiredSize.Width : 230.0) + 2.0;
        double cardH = Math.Ceiling(DscHoverCard.DesiredSize.Height > 10 ? DscHoverCard.DesiredSize.Height : 64.0) + 2.0;
        (double vpW, double vpH) = GetVisibleViewportSize();

        Point topCenter = slot.Surface.TransformToAncestor(ViewportHost)
            .Transform(new Point(dipR.Left + dipR.Width * 0.5, dipR.Top));
        Point pos = ClampFloatingOverlayPosition(topCenter.X, topCenter.Y, dipR.Height, cardW, cardH, vpW, vpH, edgePad: 10.0, gap: 8.0);
        DscHoverCard.Margin = new Thickness(pos.X, pos.Y, 0, 0);
        MotionEffects.FadeSlideIn(DscHoverCard, fromY: 4.0, durationMs: 110);
    }

    private UnsignedSigFieldInfo? FindUnsignedSignatureAt(int pageIndex, Point pdfPt)
    {
        const double pad = 3.0;
        for (int i = _unsignedSigFields.Count - 1; i >= 0; i--)
        {
            UnsignedSigFieldInfo u = _unsignedSigFields[i];
            if (u.PageIndex != pageIndex) continue;
            if (pdfPt.X >= u.Rect.Left - pad && pdfPt.X <= u.Rect.Right + pad &&
                pdfPt.Y >= u.Rect.Bottom - pad && pdfPt.Y <= u.Rect.Top + pad)
                return u;
        }
        return null;
    }

    private void HideDscHoverTip()
    {
        _dscHoverTimer.Stop();
        int prevUnsignedPg = _pendingHoverUnsignedSig?.PageIndex ?? -1;
        bool hadUnsignedHover = _hoveredUnsignedSigKey is not null;
        _hoveredSigKey = null;
        _pendingHoverSig = null;
        _hoveredUnsignedSigKey = null;
        _pendingHoverUnsignedSig = null;
        _pendingHoverSlot = null;
        if (hadUnsignedHover && prevUnsignedPg >= 0 && prevUnsignedPg < _slots.Count)
            RedrawAnnotOverlayForPage(prevUnsignedPg);
        if (DscHoverCard.Visibility != Visibility.Collapsed)
            DscHoverCard.Visibility = Visibility.Collapsed;
    }

    private SignatureVerificationResult? FindVerifiedSignatureAt(int pageIndex, Point pdfPt)
    {
        const double padX = 3.0;
        const double padTop = 3.0;
        const double padBottom = 3.0;
        for (int i = _verifiedSignatures.Count - 1; i >= 0; i--)
        {
            SignatureVerificationResult s = _verifiedSignatures[i];
            if (s.PageIndex != pageIndex || s.VisibleRect is not PdfRect r) continue;
            if (pdfPt.X >= r.Left - padX && pdfPt.X <= r.Right + padX &&
                pdfPt.Y >= r.Bottom - padBottom && pdfPt.Y <= r.Top + padTop)
                return s;
        }
        return null;
    }

    private void UpdateScannedBanner()
    {
        bool looksScanned = false;
        if (_engine is not null && _xfaForm is null && _formFields.Count == 0 && _engine.PageCount > 0)
        {
            int p0Chars = _engine.GetPageCharCount(0);
            looksScanned = p0Chars < 15 ||
                (p0Chars < 4000 && TextQualitySanitizer.EvaluateTextQuality(_engine.GetPageText(0)).NeedsOcrFallback);
        }
        Visibility nextVis = looksScanned ? Visibility.Visible : Visibility.Collapsed;
        bool visChanged = ScannedBanner.Visibility != nextVis;
        ScannedBanner.Visibility = nextVis;
        if (visChanged) StateChanged?.Invoke();
    }

    private void UpdateXfaBanner()
    {
        UpdateScannedBanner();
        Visibility nextVis = (_xfaForm is null || _xfaForm.Fields.Count == 0) ? Visibility.Collapsed : Visibility.Visible;
        bool visChanged = XfaBanner.Visibility != nextVis;
        XfaBanner.Visibility = nextVis;
        if (nextVis == Visibility.Visible)
        {
            string kindLabel = _xfaForm!.IsXfaOnly ? "Dynamic XFA Form" : "Hybrid XFA + AcroForm";
            XfaBannerText.Text = $"{kindLabel} ({_xfaForm.Fields.Count} fields) — fill native XML fields or convert to standard PDF";
        }
        if (visChanged) StateChanged?.Invoke();
    }

    private void ScannedBannerOcr_Click(object sender, RoutedEventArgs e)
        => ScannedOcrRequested?.Invoke();

    private void ScannedBannerRedact_Click(object sender, RoutedEventArgs e)
        => ScannedRedactRequested?.Invoke();

    internal bool HasContextualBannerVisible =>
        ScannedBanner.Visibility == Visibility.Visible ||
        RedactBanner.Visibility == Visibility.Visible ||
        SignatureBanner.Visibility == Visibility.Visible ||
        ImageBanner.Visibility == Visibility.Visible ||
        EditTextBanner.Visibility == Visibility.Visible ||
        CopyTableBanner.Visibility == Visibility.Visible ||
        FormBanner.Visibility == Visibility.Visible ||
        XfaBanner.Visibility == Visibility.Visible;

    private void ScannedBannerDismiss_Click(object sender, RoutedEventArgs e)
    {
        ScannedBanner.Visibility = Visibility.Collapsed;
        StateChanged?.Invoke();
    }

    private void XfaFill_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _xfaForm is null) return;
        var dlg = new XfaFormEditorDialog(_xfaForm, _engine.FileName) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.SelectedAction == XfaSaveAction.Cancel) return;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            byte[] updated = dlg.SelectedAction switch
            {
                XfaSaveAction.SaveXfaXml => PdfXfaService.SaveXfaEdits(_engine.RawBytes, _engine.OpenedPassword, dlg.UpdatedValues),
                XfaSaveAction.ConvertFlattenedPdf => PdfXfaService.ConvertXfaToStandardPdf(_engine.RawBytes, _engine.OpenedPassword, dlg.UpdatedValues, flatten: true),
                _ => PdfXfaService.ConvertXfaToStandardPdf(_engine.RawBytes, _engine.OpenedPassword, dlg.UpdatedValues, flatten: false)
            };
            string msg = dlg.SelectedAction switch
            {
                XfaSaveAction.SaveXfaXml => "Updated XFA XML data — Ctrl+S to save",
                XfaSaveAction.ConvertFlattenedPdf => "Converted XFA to flattened static PDF — Ctrl+S to save",
                _ => "Converted XFA to editable standard PDF — Ctrl+S to save"
            };
            DocumentEdited?.Invoke(updated, -1, msg);
            ShowToast(msg);
        }
        catch (Exception ex)
        {
            AppLogger.Error("XFA", "XFA form action failed", ex);
            MessageBox.Show($"Could not update XFA form: {ex.Message}", "Dynamic XFA Form", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void XfaConvertStandard_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _xfaForm is null) return;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            byte[] converted = PdfXfaService.ConvertXfaToStandardPdf(_engine.RawBytes, _engine.OpenedPassword, null, flatten: false);
            DocumentEdited?.Invoke(converted, -1, "Converted XFA to standard AcroForm PDF");
            ShowToast("Converted XFA to editable standard PDF — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("XFA", "ConvertXfaToStandardPdf failed", ex);
            MessageBox.Show($"Could not convert XFA form: {ex.Message}", "Dynamic XFA Form", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private sealed class PageSlot(
        int pageIndex,
        Grid container,
        Border shadowBackdrop,
        Grid surface,
        Image image,
        Canvas searchLayer,
        Canvas annotLayer,
        Canvas selectionLayer,
        Rectangle selectionBox,
        Canvas formLayer)
    {
        public int PageIndex { get; } = pageIndex;
        public Grid Container { get; } = container;
        public Border ShadowBackdrop { get; } = shadowBackdrop;
        public Grid Surface { get; } = surface;
        public Image Image { get; } = image;
        public Canvas SearchLayer { get; } = searchLayer;
        public Canvas AnnotLayer { get; } = annotLayer;
        public Canvas SelectionLayer { get; } = selectionLayer;
        public Rectangle SelectionBox { get; } = selectionBox;
        public Canvas FormLayer { get; } = formLayer;
        public bool HasCoordMap { get; set; }
        public PageCoordMap CoordMap { get; set; }
        public double MapW { get; set; }
        public double MapH { get; set; }
        public int MapRot { get; set; }
    }

    private sealed record ThumbSlot(
        int PageIndex,
        Border Outer,
        Image Image,
        TextBlock Label,
        int Width,
        int Height,
        double EstimatedHeight);
}
