using System.Security.Cryptography.X509Certificates;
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
        {
            if (_slots[i].IsRealized)
                RedrawAnnotOverlayForPage(i);
        }
    }

    private void RedrawAnnotOverlayForPage(int pageIdx)
    {
        if (_engine is null || pageIdx < 0 || pageIdx >= _slots.Count) return;
        PageSlot slot = _slots[pageIdx];
        if (!slot.IsRealized) return;
        bool hasSelectedHere = _selectedAnnot is not null && _selectedAnnot.PageIndex == pageIdx;
        bool hasLiveDrawHere = _isDrawingMarkup && _drawPageIndex == pageIdx;
        bool hasSigPreviewHere = _pendingSigOpts is not null && _pendingSigPageIndex == pageIdx;
        bool hasImgPreviewHere = _pendingImagePreview is not null && _pendingImagePageIndex == pageIdx;
        bool hasStampGhostHere = _toolMode == PdfToolMode.AddStamp && _stampGhostPageIndex == pageIdx;
        bool hasFormsHere = _highlightFormFields && _formFields.Any(f => f.PageIndex == pageIdx);
        bool hasUnsignedSigsHere = _unsignedSigFields.Any(u => u.PageIndex == pageIdx);
        bool hasHoveredLinkHere = _hoveredLink is not null && _hoveredLinkPage == pageIdx;
        bool hasSmartEraseHere = _toolMode == PdfToolMode.EraseRegion && _stagedEraseRect is not null && _erasePageIndex == pageIdx;
        bool hasTableReflowHere = _toolMode == PdfToolMode.TableReflow && _detectedTableGrid is not null && _detectedTableGrid.PageIndex == pageIdx;
        if (_stickyNotes.Count == 0 && _pendingRedactions.Count == 0 && !hasSelectedHere && !hasLiveDrawHere && !hasSigPreviewHere && !hasImgPreviewHere && !hasStampGhostHere && !hasFormsHere && !hasUnsignedSigsHere && !hasHoveredLinkHere && !hasSmartEraseHere && !hasTableReflowHere)
        {
            slot.AnnotLayer.Children.Clear();
            return;
        }

        if (!TryMapWithoutWaiting(slot, out PageCoordMap map)) return;
        slot.AnnotLayer.Children.Clear();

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

        // Phase 4: Smart Precision Area Eraser live preview (safe sub-rects + green auto-protected borders + manual protect zones + 8 handles)
        if (hasSmartEraseHere && _stagedEraseRect is PdfRect stagedErasePdf)
        {
            Rect mainDip = (_eraseDragMode != AnnotDragMode.None && _eraseDragMoved && _eraseDragTargetIndex == -1)
                ? _eraseLiveDipRect
                : map.PdfRectToDip(stagedErasePdf);

            // Show safe sub-rectangles (actual areas that will be erased)
            if (_eraseDragMode == AnnotDragMode.None && _eraseCachedPlan is not null && _eraseCachedPlan.SafeEraseSubRects.Count > 0)
            {
                var safeFill = new SolidColorBrush(Color.FromArgb(62, 220, 38, 56));
                var safeStroke = new SolidColorBrush(Color.FromArgb(160, 220, 38, 56));
                foreach (PdfRect sr in _eraseCachedPlan.SafeEraseSubRects)
                {
                    Rect dr = map.PdfRectToDip(sr);
                    if (dr.IsEmpty || dr.Width < 1 || dr.Height < 1) continue;
                    var subBox = new Rectangle
                    {
                        Width = dr.Width,
                        Height = dr.Height,
                        Fill = safeFill,
                        Stroke = safeStroke,
                        StrokeThickness = 1.0,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(subBox, dr.Left);
                    Canvas.SetTop(subBox, dr.Top);
                    slot.AnnotLayer.Children.Add(subBox);
                }
            }

            // Outer erase frame
            if (!mainDip.IsEmpty && mainDip.Width >= 2 && mainDip.Height >= 2)
            {
                bool mainSelected = _selectedEraseProtectIndex < 0;
                var outerBox = new Rectangle
                {
                    Width = mainDip.Width,
                    Height = mainDip.Height,
                    Fill = _eraseDragMode != AnnotDragMode.None ? new SolidColorBrush(Color.FromArgb(48, 220, 38, 56)) : Brushes.Transparent,
                    Stroke = new SolidColorBrush(Color.FromRgb(220, 38, 56)),
                    StrokeThickness = mainSelected ? 2.0 : 1.5,
                    StrokeDashArray = new DoubleCollection([5, 3]),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(outerBox, mainDip.Left);
                Canvas.SetTop(outerBox, mainDip.Top);
                slot.AnnotLayer.Children.Add(outerBox);

                if (mainSelected)
                    DrawEightResizeHandles(slot.AnnotLayer, mainDip, Color.FromRgb(220, 38, 56));
            }

            // Auto-detected table borders kept intact (glowing emerald bars)
            if (_eraseAutoProtectBorders && _eraseCachedPlan is not null && _eraseCachedPlan.AutoProtectedLines.Count > 0)
            {
                var autoFill = new SolidColorBrush(Color.FromArgb(110, 16, 185, 129));
                var autoStroke = new SolidColorBrush(Color.FromRgb(5, 150, 105));
                foreach (PdfRect al in _eraseCachedPlan.AutoProtectedLines)
                {
                    Rect dr = map.PdfRectToDip(al);
                    if (dr.IsEmpty) continue;
                    var bar = new Rectangle
                    {
                        Width = Math.Max(3.0, dr.Width),
                        Height = Math.Max(3.0, dr.Height),
                        Fill = autoFill,
                        Stroke = autoStroke,
                        StrokeThickness = 0.8,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(bar, dr.Left);
                    Canvas.SetTop(bar, dr.Top);
                    slot.AnnotLayer.Children.Add(bar);
                }
            }

            // Manual green Protect Zones (user keep-intact masks)
            for (int pi = 0; pi < _eraseProtectZones.Count; pi++)
            {
                bool pSel = pi == _selectedEraseProtectIndex;
                Rect pr = (_eraseDragMode != AnnotDragMode.None && _eraseDragMoved && _eraseDragTargetIndex == pi)
                    ? _eraseLiveDipRect
                    : map.PdfRectToDip(_eraseProtectZones[pi]);
                if (pr.IsEmpty) continue;

                var pBox = new Rectangle
                {
                    Width = Math.Max(4, pr.Width),
                    Height = Math.Max(4, pr.Height),
                    Fill = new SolidColorBrush(Color.FromArgb(pSel ? (byte)85 : (byte)64, 16, 185, 129)),
                    Stroke = new SolidColorBrush(Color.FromRgb(5, 150, 105)),
                    StrokeThickness = pSel ? 2.1 : 1.6,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(pBox, pr.Left);
                Canvas.SetTop(pBox, pr.Top);
                slot.AnnotLayer.Children.Add(pBox);

                if (pr.Width >= 38 && pr.Height >= 16)
                {
                    var tag = new Border
                    {
                        Background = new SolidColorBrush(Color.FromRgb(5, 150, 105)),
                        CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(4, 1, 4, 1),
                        IsHitTestVisible = false,
                        Child = new TextBlock { Text = "KEEP", FontSize = 8.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White }
                    };
                    Canvas.SetLeft(tag, pr.Left + 2);
                    Canvas.SetTop(tag, pr.Top + 2);
                    slot.AnnotLayer.Children.Add(tag);
                }

                if (pSel)
                    DrawEightResizeHandles(slot.AnnotLayer, pr, Color.FromRgb(5, 150, 105));
            }
        }

        // Phase 5: Table Row/Column Reflow live grid + active row/column highlight
        if (hasTableReflowHere && _detectedTableGrid is DetectedTableGrid tg)
        {
            Rect tDip = map.PdfRectToDip(tg.TableBounds);
            if (!tDip.IsEmpty)
            {
                var gridFrame = new Rectangle
                {
                    Width = Math.Max(4, tDip.Width),
                    Height = Math.Max(4, tDip.Height),
                    Fill = new SolidColorBrush(Color.FromArgb(14, 37, 99, 235)),
                    Stroke = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    StrokeThickness = 1.8,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(gridFrame, tDip.Left);
                Canvas.SetTop(gridFrame, tDip.Top);
                slot.AnnotLayer.Children.Add(gridFrame);

                // Row dividers
                var divBrush = new SolidColorBrush(Color.FromArgb(155, 37, 99, 235));
                for (int r = 1; r < tg.RowEdgesY.Count - 1; r++)
                {
                    Point pL = map.PdfToDip(tg.TableBounds.Left, tg.RowEdgesY[r]);
                    Point pR = map.PdfToDip(tg.TableBounds.Right, tg.RowEdgesY[r]);
                    slot.AnnotLayer.Children.Add(new Line
                    {
                        X1 = pL.X, Y1 = pL.Y, X2 = pR.X, Y2 = pR.Y,
                        Stroke = divBrush, StrokeThickness = 1.1,
                        StrokeDashArray = new DoubleCollection([4, 3]),
                        IsHitTestVisible = false
                    });
                }

                // Column dividers
                for (int c = 1; c < tg.ColEdgesX.Count - 1; c++)
                {
                    Point pT = map.PdfToDip(tg.ColEdgesX[c], tg.TableBounds.Top);
                    Point pB = map.PdfToDip(tg.ColEdgesX[c], tg.TableBounds.Bottom);
                    slot.AnnotLayer.Children.Add(new Line
                    {
                        X1 = pT.X, Y1 = pT.Y, X2 = pB.X, Y2 = pB.Y,
                        Stroke = divBrush, StrokeThickness = 1.1,
                        StrokeDashArray = new DoubleCollection([4, 3]),
                        IsHitTestVisible = false
                    });
                }

                // Highlight selected row or column for deletion & reflow
                PdfRect? selBand = null;
                string selLabel = string.Empty;
                if (!_tableReflowSelectColumns && _selectedTableRowIndex >= 0 && _selectedTableRowIndex < tg.RowCount)
                {
                    selBand = tg.GetRowRect(_selectedTableRowIndex);
                    selLabel = $"DELETE ROW {_selectedTableRowIndex + 1} · REFLOW UP ↑";
                }
                else if (_tableReflowSelectColumns && _selectedTableColIndex >= 0 && _selectedTableColIndex < tg.ColCount)
                {
                    selBand = tg.GetColRect(_selectedTableColIndex);
                    selLabel = $"DELETE COL {_selectedTableColIndex + 1} · REFLOW LEFT ←";
                }

                if (selBand is PdfRect sb)
                {
                    Rect sr = map.PdfRectToDip(sb);
                    var hi = new Rectangle
                    {
                        Width = Math.Max(4, sr.Width),
                        Height = Math.Max(4, sr.Height),
                        Fill = new SolidColorBrush(Color.FromArgb(88, 220, 38, 56)),
                        Stroke = new SolidColorBrush(Color.FromRgb(220, 38, 56)),
                        StrokeThickness = 2.0,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(hi, sr.Left);
                    Canvas.SetTop(hi, sr.Top);
                    slot.AnnotLayer.Children.Add(hi);

                    var pill = new Border
                    {
                        Background = new SolidColorBrush(Color.FromRgb(220, 38, 56)),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 2, 6, 2),
                        IsHitTestVisible = false,
                        Child = new TextBlock { Text = selLabel, FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White }
                    };
                    Canvas.SetLeft(pill, Math.Max(2, sr.Left + 4));
                    Canvas.SetTop(pill, Math.Max(2, sr.Top - 20));
                    slot.AnnotLayer.Children.Add(pill);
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

                PdfPageSize seenPage = _engine!.PageSizes[slot.PageIndex];
                bool onSide = _rotationSteps % 2 != 0;
                double perPoint = slot.Width / Math.Max(1.0, onSide ? seenPage.HeightPt : seenPage.WidthPt);
                (double sw, double sh) = onSide ? (ph, pw) : (pw, ph);
                var stampVisual = new Image
                {
                    Source = PdfSignatureService.DrawVisibleSignature(sw / perPoint, sh / perPoint, signer, issuer, DateTimeOffset.Now, sigOpts, perPoint * VisualTreeHelper.GetDpi(this).DpiScaleX),
                    Stretch = Stretch.Fill,
                    LayoutTransform = new RotateTransform(_rotationSteps * 90)
                };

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
    private void MarkupErase_Click(object sender, RoutedEventArgs e) => SetToolMode(_toolMode == PdfToolMode.EraseRegion ? PdfToolMode.Select : PdfToolMode.EraseRegion);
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
    private void ExitEraseRegionMode_Click(object sender, RoutedEventArgs e)
    {
        ClearStagedSmartErase(redraw: true);
        SetToolMode(PdfToolMode.Select);
    }

    private void EraseSmartProtectToggle_Click(object sender, RoutedEventArgs e)
    {
        _eraseAutoProtectBorders = EraseSmartProtectToggle?.IsChecked == true;
        RefreshSmartErasePlanAndOverlay();
    }

    private void EraseAddProtectToggle_Click(object sender, RoutedEventArgs e)
    {
        _eraseDrawingProtectZone = EraseAddProtectToggle?.IsChecked == true;
        UpdateEraseRegionBanner();
        if (_eraseDrawingProtectZone)
            ShowToast("Draw a frame around what must stay");
    }

    private void EraseClear_Click(object sender, RoutedEventArgs e) => ClearStagedSmartErase(redraw: true);

    private void EraseApply_Click(object sender, RoutedEventArgs e) => ApplyStagedSmartErase();

    private void ClearStagedSmartErase(bool redraw)
    {
        int prevPage = _erasePageIndex;
        _stagedEraseRect = null;
        _erasePageIndex = -1;
        _eraseProtectZones.Clear();
        _selectedEraseProtectIndex = -1;
        _eraseCachedPlan = null;
        _eraseDrawingProtectZone = false;
        _eraseDragMode = AnnotDragMode.None;
        _eraseDragMoved = false;
        if (EraseAddProtectToggle is not null) EraseAddProtectToggle.IsChecked = false;
        UpdateEraseRegionBanner();
        if (redraw && prevPage >= 0 && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
    }

    private void RefreshSmartErasePlanAndOverlay()
    {
        if (_engine is not null && _stagedEraseRect is PdfRect er && _erasePageIndex >= 0 && _erasePageIndex < _engine.PageCount)
            _eraseCachedPlan = PdfOperations.ComputeSmartErasePlan(_engine, _erasePageIndex, er, _eraseProtectZones, _eraseAutoProtectBorders);
        else
            _eraseCachedPlan = null;

        UpdateEraseRegionBanner();
        if (_erasePageIndex >= 0 && _erasePageIndex < _slots.Count)
            RedrawAnnotOverlayForPage(_erasePageIndex);
    }

    private void UpdateEraseRegionBanner()
    {
        if (EraseRegionStatusText is null) return;
        bool hasBox = _stagedEraseRect is not null;
        if (EraseApplyBtn is not null) EraseApplyBtn.IsEnabled = hasBox && (_eraseCachedPlan is null || _eraseCachedPlan.SafeEraseSubRects.Count > 0);
        if (EraseClearBtn is not null) EraseClearBtn.Visibility = hasBox ? Visibility.Visible : Visibility.Collapsed;
        if (EraseSmartProtectToggle is not null) EraseSmartProtectToggle.IsChecked = _eraseAutoProtectBorders;
        if (EraseAddProtectToggle is not null) EraseAddProtectToggle.IsChecked = _eraseDrawingProtectZone;

        if (!hasBox)
        {
            EraseRegionStatusText.Text = _eraseAutoProtectBorders
                ? "Draw a frame around what should go · table lines stay"
                : "Draw a frame around what should go · table lines go too";
            return;
        }

        PdfRect er = _stagedEraseRect!.Value;
        double w = Math.Abs(er.Right - er.Left);
        double h = Math.Abs(er.Top - er.Bottom);
        int autoN = _eraseAutoProtectBorders ? (_eraseCachedPlan?.AutoProtectedLines.Count ?? 0) : 0;
        int manN = _eraseProtectZones.Count;
        string modeHint = _eraseDrawingProtectZone ? " · now draw the area to keep" : "";
        EraseRegionStatusText.Text = (autoN + manN == 0 ? "Adjust the frame, then erase" : $"Adjust the frame, then erase · {autoN} table lines and {manN} areas are kept") + modeHint;
    }

    private void ApplyStagedSmartErase()
    {
        if (_engine is null || _stagedEraseRect is not PdfRect er || _erasePageIndex < 0 || _erasePageIndex >= _engine.PageCount)
            return;

        int pIdx = _erasePageIndex;
        List<PdfRect> protects = [.. _eraseProtectZones];
        bool autoProtect = _eraseAutoProtectBorders;
        ClearStagedSmartErase(redraw: true);

        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) => PdfOperations.EraseRegionSmartOnPage(latestBytes, latestPwd, pIdx, er, protects, autoProtect),
            pIdx,
            "Smart erased region",
            "Erase an Area",
            onSuccessUi: () => ShowToast("Erased — Ctrl+Z to undo, Ctrl+S to save"));
    }

    // -----------------------------------------------------------------------
    // Phase 5: Table Row / Column Reflow Controls
    // -----------------------------------------------------------------------

    private void ExitTableReflowMode_Click(object sender, RoutedEventArgs e)
    {
        ClearDetectedTableReflow(redraw: true);
        SetToolMode(PdfToolMode.Select);
    }

    private void TableReflowSelectRowMode_Click(object sender, RoutedEventArgs e)
    {
        _tableReflowSelectColumns = false;
        _selectedTableColIndex = -1;
        if (TableReflowModeRowBtn is not null) TableReflowModeRowBtn.IsChecked = true;
        if (TableReflowModeColBtn is not null) TableReflowModeColBtn.IsChecked = false;
        UpdateTableReflowBanner();
        if (_detectedTableGrid is not null && _detectedTableGrid.PageIndex < _slots.Count)
            RedrawAnnotOverlayForPage(_detectedTableGrid.PageIndex);
    }

    private void TableReflowSelectColMode_Click(object sender, RoutedEventArgs e)
    {
        _tableReflowSelectColumns = true;
        _selectedTableRowIndex = -1;
        if (TableReflowModeRowBtn is not null) TableReflowModeRowBtn.IsChecked = false;
        if (TableReflowModeColBtn is not null) TableReflowModeColBtn.IsChecked = true;
        UpdateTableReflowBanner();
        if (_detectedTableGrid is not null && _detectedTableGrid.PageIndex < _slots.Count)
            RedrawAnnotOverlayForPage(_detectedTableGrid.PageIndex);
    }

    private void TableReflowClear_Click(object sender, RoutedEventArgs e) => ClearDetectedTableReflow(redraw: true);

    private void TableReflowApply_Click(object sender, RoutedEventArgs e) => ApplySelectedTableReflowDelete();

    private void ClearDetectedTableReflow(bool redraw)
    {
        int prevPage = _detectedTableGrid?.PageIndex ?? -1;
        _detectedTableGrid = null;
        _selectedTableRowIndex = -1;
        _selectedTableColIndex = -1;
        UpdateTableReflowBanner();
        if (redraw && prevPage >= 0 && prevPage < _slots.Count)
            RedrawAnnotOverlayForPage(prevPage);
    }

    private void UpdateTableReflowBanner()
    {
        if (TableReflowStatusText is null) return;
        bool hasGrid = _detectedTableGrid is not null;
        bool hasSelection = hasGrid && ((!_tableReflowSelectColumns && _selectedTableRowIndex >= 0) || (_tableReflowSelectColumns && _selectedTableColIndex >= 0));
        if (TableReflowDeleteBtn is not null) TableReflowDeleteBtn.IsEnabled = hasSelection;
        if (TableReflowRedetectBtn is not null) TableReflowRedetectBtn.Visibility = hasGrid ? Visibility.Visible : Visibility.Collapsed;
        if (TableReflowModeRowBtn is not null) TableReflowModeRowBtn.IsChecked = !_tableReflowSelectColumns;
        if (TableReflowModeColBtn is not null) TableReflowModeColBtn.IsChecked = _tableReflowSelectColumns;

        if (!hasGrid)
        {
            TableReflowStatusText.Text = "Draw a frame around the table";
            return;
        }

        DetectedTableGrid tg = _detectedTableGrid!;
        string pickHint = hasSelection
            ? (!_tableReflowSelectColumns ? $"Row {_selectedTableRowIndex + 1} selected — press Enter to delete & pull lower rows up" : $"Column {_selectedTableColIndex + 1} selected — press Enter to delete & shift right columns left")
            : (!_tableReflowSelectColumns ? "Click any row inside the blue table grid to select it" : "Click any column inside the blue table grid to select it");
        TableReflowStatusText.Text = $"{tg.Summary} · {pickHint}";
    }

    private void ApplySelectedTableReflowDelete()
    {
        if (_engine is null || _detectedTableGrid is not DetectedTableGrid tg) return;
        int delRow = !_tableReflowSelectColumns ? _selectedTableRowIndex : -1;
        int delCol = _tableReflowSelectColumns ? _selectedTableColIndex : -1;
        if (delRow < 0 && delCol < 0) return;

        if (tg.HasMergedCellWarning)
        {
            var warn = MessageBox.Show(
                Window.GetWindow(this),
                "Merged cells were detected inside this table. Deleting this row/column will reflow surrounding cells cleanly, and you can undo anytime with Ctrl+Z.\n\nProceed with Delete & Reflow?",
                "Merged Cells Detected",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.Yes);
            if (warn != MessageBoxResult.Yes) return;
        }

        int pIdx = tg.PageIndex;
        bool shiftBelow = TableReflowShiftBelowCheck?.IsChecked != false;
        string lbl = delRow >= 0 ? $"Deleted table row #{delRow + 1} (reflow)" : $"Deleted table col #{delCol + 1} (reflow)";
        ClearDetectedTableReflow(redraw: true);

        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) => PdfOperations.ReflowDeleteTableRowOrColumn(latestBytes, latestPwd, pIdx, tg, delRow, delCol, shiftBelow),
            pIdx,
            lbl,
            "Table Row/Col Reflow",
            onSuccessUi: () => ShowToast($"{lbl} — Ctrl+Z to undo, Ctrl+S to save"));
    }

    private static void DrawEightResizeHandles(Canvas layer, Rect r, Color strokeColor)
    {
        var stroke = new SolidColorBrush(strokeColor);
        double mx = (r.Left + r.Right) * 0.5;
        double my = (r.Top + r.Bottom) * 0.5;
        Point[] pts =
        [
            r.TopLeft, new Point(mx, r.Top), r.TopRight,
            new Point(r.Right, my), r.BottomRight, new Point(mx, r.Bottom),
            r.BottomLeft, new Point(r.Left, my)
        ];
        foreach (Point pt in pts)
        {
            var h = new Rectangle
            {
                Width = 8,
                Height = 8,
                Fill = Brushes.White,
                Stroke = stroke,
                StrokeThickness = 1.6,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(h, pt.X - 4);
            Canvas.SetTop(h, pt.Y - 4);
            layer.Children.Add(h);
        }
    }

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
        ShowToast("Adding up...");
        try
        {
            QuickSumResult res = await QuickSumService.ExtractRegionSumAsync(eng, pageIndex, pdfRect, useOcrForScanned: true, ct: ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, eng)) return;

            if (res.Count == 0)
            {
                QuickSumPill.Visibility = Visibility.Collapsed;
                ShowToast("No numbers found in the frame");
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
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex)
        {
            AppLogger.Error("QuickSum", "Quick-Sum region tally failed", ex);
            SayFailed("Could not add up", ex);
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
            ShowToast("Draw a frame around a table first");
            return;
        }
        using PdfEngine? upright = _engine.Upright(_lastTableSnipPageIndex, _lastTableSnipRect);
        var dlg = new TableSnipPreviewDialog(_lastTableSnip, _lastTableSnipPageIndex + 1, upright ?? _engine, upright is null ? _lastTableSnipPageIndex : 0, _lastTableSnipRect)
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

        int pIdx = slot.PageIndex;
        Color col = _markupColor;
        float sw = _markupStrokeWidth;

        if (_toolMode == PdfToolMode.DrawInk)
        {
            if (_inkDipPoints.Count < 2) return;
            var pdfPts = _inkDipPoints.Select(map.DipToPdf).ToList();
            _ = EnqueuePdfEditAsync(
                (latestBytes, latestPwd) => PdfOperations.AddInk(latestBytes, latestPwd, pIdx, pdfPts, col, sw),
                pIdx,
                "Drawing added",
                "Markup",
                onSuccessUi: () => ShowToast("Drawing added — Ctrl+S to save"));
        }
        else if (_toolMode == PdfToolMode.DrawRect)
        {
            var dr = new Rect(_drawStartDip, _drawEndDip);
            if (dr.Width < 5 || dr.Height < 5) return;
            Point p1 = map.DipToPdf(dr.TopLeft);
            Point p2 = map.DipToPdf(dr.BottomRight);
            var pr = new PdfRect(Math.Min(p1.X, p2.X), Math.Max(p1.Y, p2.Y), Math.Max(p1.X, p2.X), Math.Min(p1.Y, p2.Y));
            _ = EnqueuePdfEditAsync(
                (latestBytes, latestPwd) => PdfOperations.AddRectangle(latestBytes, latestPwd, pIdx, pr, col, sw),
                pIdx,
                "Rectangle added",
                "Markup",
                onSuccessUi: () => ShowToast("Rectangle added — Ctrl+S to save"));
        }
        else if (_toolMode is PdfToolMode.DrawLine or PdfToolMode.DrawArrow)
        {
            if ((_drawEndDip - _drawStartDip).Length < 6.0) return;
            Point sPdf = map.DipToPdf(_drawStartDip);
            Point ePdf = map.DipToPdf(_drawEndDip);
            bool isArrow = _toolMode == PdfToolMode.DrawArrow;
            string actionDesc = isArrow ? "Arrow added" : "Line added";
            _ = EnqueuePdfEditAsync(
                (latestBytes, latestPwd) => PdfOperations.AddLineOrArrow(latestBytes, latestPwd, pIdx, sPdf, ePdf, col, sw, isArrow),
                pIdx,
                actionDesc,
                "Markup",
                onSuccessUi: () => ShowToast($"{actionDesc} — Ctrl+S to save"));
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
            string noteText = dlg.NoteText;
            Color camBg = PdfOperations.SampleBackgroundColorAtRect(_engine, pIdx, pr);
            SetToolMode(PdfToolMode.Select);
            _ = EnqueuePdfEditAsync(
                (latestBytes, latestPwd) => PdfOperations.AddTypewriter(latestBytes, latestPwd, pIdx, pr, noteText, col, drawBox: false, camouflageBgColor: camBg),
                pIdx,
                "Text added",
                "Markup",
                onSuccessUi: () => ShowToast("Text added — Ctrl+S to save"));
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

    private static AnnotDragMode HitTestResizeHandle(Rect dipRect, Point pos, bool includeEdges = false)
    {
        const double r = 9.0;
        if ((pos - dipRect.TopLeft).Length <= r) return AnnotDragMode.ResizeTL;
        if ((pos - dipRect.TopRight).Length <= r) return AnnotDragMode.ResizeTR;
        if ((pos - dipRect.BottomLeft).Length <= r) return AnnotDragMode.ResizeBL;
        if ((pos - dipRect.BottomRight).Length <= r) return AnnotDragMode.ResizeBR;
        if (includeEdges)
        {
            double mx = (dipRect.Left + dipRect.Right) * 0.5;
            double my = (dipRect.Top + dipRect.Bottom) * 0.5;
            if ((pos - new Point(mx, dipRect.Top)).Length <= r || (Math.Abs(pos.Y - dipRect.Top) <= 6.0 && pos.X >= dipRect.Left + r && pos.X <= dipRect.Right - r))
                return AnnotDragMode.ResizeT;
            if ((pos - new Point(mx, dipRect.Bottom)).Length <= r || (Math.Abs(pos.Y - dipRect.Bottom) <= 6.0 && pos.X >= dipRect.Left + r && pos.X <= dipRect.Right - r))
                return AnnotDragMode.ResizeB;
            if ((pos - new Point(dipRect.Left, my)).Length <= r || (Math.Abs(pos.X - dipRect.Left) <= 6.0 && pos.Y >= dipRect.Top + r && pos.Y <= dipRect.Bottom - r))
                return AnnotDragMode.ResizeL;
            if ((pos - new Point(dipRect.Right, my)).Length <= r || (Math.Abs(pos.X - dipRect.Right) <= 6.0 && pos.Y >= dipRect.Top + r && pos.Y <= dipRect.Bottom - r))
                return AnnotDragMode.ResizeR;
        }
        return AnnotDragMode.None;
    }

    private static Rect ComputeDraggedAnnotRect(Rect orig, AnnotDragMode mode, Vector delta, double pageW, double pageH)
    {
        const double minSize = 10.0;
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
            case AnnotDragMode.ResizeL:
                l = Math.Clamp(orig.Left + delta.X, 0, Math.Max(0, orig.Right - minSize));
                break;
            case AnnotDragMode.ResizeR:
                r = Math.Clamp(orig.Right + delta.X, Math.Min(pageW, orig.Left + minSize), pageW);
                break;
            case AnnotDragMode.ResizeT:
                t = Math.Clamp(orig.Top + delta.Y, 0, Math.Max(0, orig.Bottom - minSize));
                break;
            case AnnotDragMode.ResizeB:
                b = Math.Clamp(orig.Bottom + delta.Y, Math.Min(pageH, orig.Top + minSize), pageH);
                break;
        }
        return new Rect(new Point(l, t), new Point(r, b));
    }

    private void StartAnnotDrag(AnnotDragMode mode, int pageIdx, Point startDip, Rect origDip)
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

    /// <summary>After a change the page is read anew; the mark somebody works with is still the chosen one.</summary>
    private void StaysSelected(PdfAnnotInfo mark)
    {
        if ((_annotations.Find(a => a.PageIndex == mark.PageIndex && a.AnnotIndex == mark.AnnotIndex) ?? _annotations.FindLast(a => a.PageIndex == mark.PageIndex && a.Kind == mark.Kind)) is { } now) SelectAnnotation(now);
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
        if (!slot.IsRealized) { HideAnnotActionBar(); return; }
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid || !slot.Surface.IsDescendantOf(ViewportHost)) { HideAnnotActionBar(); return; }

        Rect dipR = map.PdfRectToDip(annot.Rect);
        if (dipR.IsEmpty) { HideAnnotActionBar(); return; }

        AnnotSelectedBadge.Text = FormatAnnotKindLabel(annot.Kind);
        bool isEditable = annot.CanBeEdited;
        AnnotEditBtn.Visibility = isEditable ? Visibility.Visible : Visibility.Collapsed;
        AnnotEditBtn.Content = annot.Kind switch
        {
            PdfAnnotKind.Image => "Edit Photo",
            PdfAnnotKind.Stamp => "Edit Stamp",
            _ => "Edit"
        };
        AnnotEditBtn.ToolTip = annot.Kind switch
        {
            PdfAnnotKind.Image => "Reopen image in photo editor (Crop, Rotate, Background Removal)",
            PdfAnnotKind.Stamp => "Edit stamp text, color or date",
            _ => "Edit text content"
        };
        AnnotColorPanel.Visibility = annot.CanTakeColour ? Visibility.Visible : Visibility.Collapsed;
        if (AnnotEmbedBtn is not null)
            AnnotEmbedBtn.Visibility = annot.Kind == PdfAnnotKind.Image ? Visibility.Visible : Visibility.Collapsed;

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

    private void EmbedSelectedImageAnnot_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _selectedAnnot is not PdfAnnotInfo target || target.Kind != PdfAnnotKind.Image) return;
        string lbl = string.IsNullOrWhiteSpace(target.Contents) ? "Image" : target.Contents;
        ClearSelectedAnnotation();
        _ = EnqueueMarkEditAsync(target,
            (latestBytes, latestPwd, at) => PdfOperations.EmbedExistingImageAnnotationPermanently(latestBytes, latestPwd, target.PageIndex, at, target.Rect, lbl),
            target.PageIndex,
            $"Embedded image '{lbl}' into paper",
            "Embed Image Permanently",
            onSuccessUi: () => ShowToast($"Image \"{lbl}\" permanently embedded into page (part of paper) — Ctrl+Z to undo, Ctrl+S to save"));
    }

    private void EditAnnotation(PdfAnnotInfo annot)
    {
        if (_engine is null) return;
        if (annot.Kind == PdfAnnotKind.StickyNote)
        {
            var note = new StickyNoteInfo(annot.PageIndex, annot.AnnotIndex, annot.Rect, annot.Author, annot.Contents);
            var vdlg = new NoteViewerDialog(note) { Owner = Window.GetWindow(this) };
            if (vdlg.ShowDialog() != true) return;
            if (vdlg.DeleteRequested)
            {
                _ = EnqueueMarkEditAsync(annot,
                    (bytes, pwd, at) => PdfOperations.DeleteAnnotation(bytes, pwd, annot.PageIndex, at),
                    annot.PageIndex, "Sticky note deleted", "Sticky Note",
                    onSuccessUi: () => ShowToast("Sticky note deleted"));
            }
            else if (vdlg.SaveRequested && vdlg.UpdatedText != annot.Contents)
            {
                string noteText = vdlg.UpdatedText;
                _ = EnqueueMarkEditAsync(annot,
                    (bytes, pwd, at) => PdfOperations.UpdateAnnotation(bytes, pwd, annot.PageIndex, at, newContents: noteText),
                    annot.PageIndex, "Sticky note updated", "Sticky Note",
                    onSuccessUi: () => ShowToast("Sticky note updated — Ctrl+S to save"));
            }
        }
        else if (annot.Kind == PdfAnnotKind.Typewriter)
        {
            var dlg = new NoteInputDialog("Edit Typewriter Text", "Text:", annot.Contents, "Save Text") { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.NoteText)) return;
            string typed = dlg.NoteText;
            _ = EnqueueMarkEditAsync(annot,
                (bytes, pwd, at) => PdfOperations.UpdateAnnotation(bytes, pwd, annot.PageIndex, at, newContents: typed),
                annot.PageIndex, "Text updated", "Typewriter Text",
                onSuccessUi: () => ShowToast("Text updated — Ctrl+S to save"));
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
                Rect old = _engine.PdfToSeen(annot.PageIndex, annot.Rect);
                double curW = Math.Max(24.0, old.Width);
                double newH = curW / Math.Max(0.15, aspect), most = _engine.PageSizes[annot.PageIndex].HeightPt * 0.85;
                if (newH > most) { newH = most; curW = newH * aspect; }
                PdfRect newRect = _engine.PlaceOnPage(annot.PageIndex, new Point(old.X + old.Width / 2, old.Y + old.Height / 2), curW, newH, 4.0);

                if (edited.CanFreeze && !edited.IsFrozen) edited.Freeze(); // the queue reads it from a worker thread
                _ = EnqueueMarkEditAsync(annot,
                    (bytes, pwd, at) => PdfOperations.ReplaceImageAnnotation(bytes, pwd, annot.PageIndex, at, newRect, edited, removeWhiteBg: false, opacity: 1.0, label: lbl),
                    annot.PageIndex, "Image edited", "Edit Image",
                    onSuccessUi: () =>
                    {
                        PdfAnnotInfo? reselect = _annotations.LastOrDefault(a => a.PageIndex == annot.PageIndex && a.Kind == PdfAnnotKind.Image);
                        if (reselect is not null) SelectAnnotation(reselect);
                        ShowToast("Image updated — Ctrl+S to save");
                    });
            }
            catch (Exception ex)
            {
                AppLogger.Error("Annotate", "ReplaceImageAnnotation failed", ex);
                MessageBox.Show($"Could not update image: {ex.Plain()}", "Edit Image", MessageBoxButton.OK, MessageBoxImage.Error);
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
            StampConfig newStamp = dlg.ResultStamp;
            _ = EnqueueMarkEditAsync(annot,
                (bytes, pwd, at) => PdfOperations.UpdateStampAnnotation(bytes, pwd, annot.PageIndex, at, newStamp),
                annot.PageIndex, "Stamp updated", "Edit Stamp",
                onSuccessUi: () =>
                {
                    PdfAnnotInfo? reselect = _annotations.LastOrDefault(a => a.PageIndex == annot.PageIndex && a.Kind == PdfAnnotKind.Stamp);
                    if (reselect is not null) SelectAnnotation(reselect);
                    ShowToast("Stamp updated — Ctrl+S to save");
                });
        }
    }

    private void RecolorSelectedAnnot(Color newColor)
    {
        if (_engine is null || _selectedAnnot is null) return;
        PdfAnnotInfo target = _selectedAnnot;
        _ = EnqueueMarkEditAsync(target,
            (latestBytes, latestPwd, at) => PdfOperations.UpdateAnnotation(latestBytes, latestPwd, target.PageIndex, at, newColor: newColor),
            target.PageIndex,
            $"{FormatAnnotKindLabel(target.Kind)} recolored",
            "Recolor Markup",
            onSuccessUi: () =>
            {
                PdfAnnotInfo? reselect = _annotations.FirstOrDefault(a => a.PageIndex == target.PageIndex && a.AnnotIndex == target.AnnotIndex)
                    ?? _annotations.LastOrDefault(a => a.PageIndex == target.PageIndex && a.Kind == target.Kind);
                if (reselect is not null) SelectAnnotation(reselect);
                ShowToast("Colour changed — Ctrl+S to save");
            });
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
        if (_toolMode == PdfToolMode.EraseRegion && _stagedEraseRect is not null)
        {
            if (_selectedEraseProtectIndex >= 0 && _selectedEraseProtectIndex < _eraseProtectZones.Count)
            {
                _eraseProtectZones.RemoveAt(_selectedEraseProtectIndex);
                _selectedEraseProtectIndex = -1;
                RefreshSmartErasePlanAndOverlay();
                ShowToast("Area to keep removed");
                return true;
            }
            ClearStagedSmartErase(redraw: true);
            ShowToast("Frame removed");
            return true;
        }
        if (_toolMode == PdfToolMode.Redact && _selectedPendingRedactIndex >= 0 && _selectedPendingRedactIndex < _pendingRedactions.Count)
        {
            RemoveSelectedRedactionBox();
            return true;
        }
        if (_engine is null || _selectedAnnot is null) return false;
        PdfAnnotInfo target = _selectedAnnot;
        string kindLbl = FormatAnnotKindLabel(target.Kind);
        ClearSelectedAnnotation();
        _ = EnqueueMarkEditAsync(target,
            (latestBytes, latestPwd, at) => PdfOperations.DeleteAnnotation(latestBytes, latestPwd, target.PageIndex, at),
            target.PageIndex,
            $"{kindLbl} deleted",
            "Delete Markup",
            onSuccessUi: () => ShowToast($"{kindLbl} deleted — Ctrl+S to save"));
        return true;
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
                delBtn.IsEnabled = false; // annotation indexes shift after a delete: never queue the same one twice
                Task deletion = EnqueueMarkEditAsync(captured,
                    (bytes, pwd, at) => PdfOperations.DeleteAnnotation(bytes, pwd, captured.PageIndex, at),
                    captured.PageIndex, $"{FormatAnnotKindLabel(captured.Kind)} deleted", "Delete Markup");
                // Success rebuilds this list; after a failure the same button must work again.
                _ = deletion.ContinueWith(_ => delBtn.IsEnabled = true, TaskScheduler.FromCurrentSynchronizationContext());
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            topRow.Children.Add(delBtn);

            if (captured.CanBeEdited)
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
        ShowToast($"Marked {regions.Count} place{(regions.Count == 1 ? "" : "s")} — click one to move or delete it, or use 'Find Private Data...' to add more");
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
        ShowToast($"{_pendingRedactions.Count} place{(_pendingRedactions.Count == 1 ? "" : "s")} ({manualBoxes.Count} manual kept)");
    }

    private void EditStagedRedactions_Click(object sender, RoutedEventArgs e)
        => EditStagedRedactionsRequested?.Invoke();

    public event Action<List<RedactionRegion>>? ReviewRedactionsCommitted;

    private bool _forReview;

    /// <summary>Only for looking at a file and drawing over what must not be seen, inside a window that keeps the boxes itself: without all that would change the file.</summary>
    public void ForReview()
    {
        _forReview = true;
        PagesPanel.ContextMenu = null;
        foreach (FrameworkElement away in new FrameworkElement[] { SidebarOrganizeBar, (FrameworkElement)EditBookmarksBtn.Parent, ScannedBanner, AttachmentsBanner, FormBanner, XfaBanner, SelectionActionBar, AnnotActionBar, RedactEditMatchesBtn, RedactApplyBtn })
            ((Panel)away.Parent).Children.Remove(away); // one that cannot be taken away must not be passed over
    }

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
            ? $"{_pendingRedactions.Count} {(_pendingRedactions.Count == 1 ? "place" : "places")} marked"
            : "Draw over what must not be seen";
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
        _pendingSigRect = opts.VisibleRect ?? _engine.SeenToPdf(pIdx, sz.WidthPt - 251.0, 36.0, 215.0, 58.0);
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
            SignaturePlacementText.Text = $"Signature on page {_pendingSigPageIndex + 1} · drag it where it belongs";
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
        if (_pendingSigPageIndex >= 0 && _pendingSigPageIndex < _slots.Count && _slots[_pendingSigPageIndex].IsRealized && _engine is not null)
        {
            PageSlot sSlot = _slots[_pendingSigPageIndex];
            PageCoordMap sMap = _engine.GetPageCoordMap(_pendingSigPageIndex, sSlot.Width, sSlot.Height, _rotationSteps);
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
        var centre = new Point(sz.WidthPt * 0.5, sz.HeightPt * 0.5);
        if (pIdx < _slots.Count && _slots[pIdx].IsRealized && ViewportHost.ActualWidth > 40 && ViewportHost.ActualHeight > 40)
        {
            PageSlot targetSlot = _slots[pIdx];
            PageCoordMap vmap = GetOrBuildCoordMap(targetSlot);
            if (vmap.IsValid && targetSlot.Surface.IsDescendantOf(ViewportHost))
            {
                Point viewCenterDip = ViewportHost.TransformToDescendant(targetSlot.Surface)
                    .Transform(new Point(ViewportHost.ActualWidth * 0.5, ViewportHost.ActualHeight * 0.5));
                Point viewCenterPdf = vmap.DipToPdf(new Point(
                    Math.Clamp(viewCenterDip.X, 0, targetSlot.Width),
                    Math.Clamp(viewCenterDip.Y, 0, targetSlot.Height)));
                centre = _engine.PdfToSeen(pIdx, viewCenterPdf);
            }
        }

        if (rawImage is { IsFrozen: false, CanFreeze: true }) rawImage.Freeze(); // it is put into the file by another thread
        _pendingImageRaw = rawImage;
        _pendingImageLabel = string.IsNullOrWhiteSpace(label) ? "Custom Image" : label;
        _pendingImagePageIndex = pIdx;
        _pendingImageRect = _engine.PlaceOnPage(pIdx, centre, targetW, targetH, 12.0);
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
            ImagePlacementText.Text = $"Picture on page {_pendingImagePageIndex + 1} · drag it where it belongs";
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
            ShowToast($"Saved '{name}' for next time");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ImageLibrary", "SavePendingImageToLibrary failed", ex);
            SayFailed("Could not save the image", ex);
        }
    }

    private async Task CopyRegionTableToClipboardAsync(int pageIndex, PdfRect pdfRect)
    {
        if (_engine is null) return;
        PdfEngine eng = _engine;
        CancellationToken ct = _docCts?.Token ?? CancellationToken.None;
        bool openPreview = CopyTablePreviewCheck?.IsChecked == true;
        CopyTableTargetMode target = _copyTableTarget;
        ShowToast("Reading the table...");
        try
        {
            using PdfEngine? upright = await Task.Run(() => eng.Upright(pageIndex, pdfRect), ct);
            TableSnipResult snip = await PdfConverterService.ExtractRegionTableAsync(upright ?? eng, upright is null ? pageIndex : 0, pdfRect, useOcrForScanned: true, mergeWrappedRows: true, ct: ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, eng)) return;
            if (snip.RowCount == 0 || string.IsNullOrWhiteSpace(snip.Tsv))
            {
                ShowToast("No table found in the frame. Try a wider one.");
                return;
            }

            _lastTableSnip = snip;
            _lastTableSnipPageIndex = pageIndex;
            _lastTableSnipRect = pdfRect;
            _lastTableSnipEngine = eng;
            SyncReopenPreviewButton();

            if (openPreview)
            {
                var dlg = new TableSnipPreviewDialog(snip, pageIndex + 1, upright ?? eng, upright is null ? pageIndex : 0, pdfRect) { Owner = Window.GetWindow(this) };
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
            ShowToast($"Copied {snip.RowCount} × {snip.ColCount} — Ctrl+V into {targetLabel}");
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "CopyRegionTableToClipboardAsync failed", ex);
            SayFailed("Could not copy the table", ex);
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
        Rect old = _engine.PdfToSeen(_pendingImagePageIndex, _pendingImageRect);
        double curW = Math.Max(40.0, old.Width);
        double newH = curW / Math.Max(0.15, aspect), most = _engine.PageSizes[_pendingImagePageIndex].HeightPt * 0.65;
        if (newH > most) { newH = most; curW = newH * aspect; }
        _pendingImageRect = _engine.PlaceOnPage(_pendingImagePageIndex, new Point(old.X + old.Width / 2, old.Y + old.Height / 2), curW, newH, 8.0);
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
        if (rawImg is { IsFrozen: false, CanFreeze: true }) rawImg.Freeze();
        bool removeWhite = ImageRemoveWhiteCheck.IsChecked == true;
        bool embedPermanent = ImageEmbedPermanentCheck?.IsChecked == true;
        double op = _pendingImageOpacity;
        string lbl = _pendingImageLabel;

        Rect imgDip = (pIdx >= 0 && pIdx < _slots.Count)
            ? _engine.GetPageCoordMap(pIdx, _slots[pIdx].Width, _slots[pIdx].Height, _rotationSteps).PdfRectToDip(targetRect)
            : Rect.Empty;
        CancelImagePlacement();

        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) => embedPermanent
                ? PdfOperations.EmbedImageIntoPageContent(latestBytes, latestPwd, pIdx, targetRect, rawImg, removeWhite, op, lbl)
                : PdfOperations.AddImage(latestBytes, latestPwd, pIdx, targetRect, rawImg, removeWhite, op, lbl),
            pIdx,
            embedPermanent ? $"Image '{lbl}' embedded into paper" : $"Image '{lbl}' added",
            "Insert Image",
            onSuccessUi: () =>
            {
                if (pIdx >= 0 && pIdx < _slots.Count && _slots[pIdx].IsRealized && !imgDip.IsEmpty)
                    MotionEffects.PlayInkRing(_slots[pIdx].AnnotLayer, imgDip, Color.FromRgb(220, 38, 56));
                ShowToast(embedPermanent
                    ? $"Embedded image \"{lbl}\" permanently into page (part of paper) — Ctrl+Z to undo, Ctrl+S to save"
                    : $"Placed image \"{lbl}\" — click anytime to move/resize or embed, Ctrl+S to save");
            });
    }

    private void CancelImagePlacement_Click(object sender, RoutedEventArgs e) => CancelImagePlacement();

#if INCLUDE_QA_TOOLS
    internal void ShowAuditImagePlacement(BitmapSource rawImage, string label) => StartInteractiveImagePlacement(rawImage, label);
    internal bool SuppressRedactionLeakModalForAudit { get; set; }
    internal int LastRedactionLeakCount { get; private set; }
#endif

    private async void ApplyRedactions_Click(object sender, RoutedEventArgs e)
    {
        bool acquiredLock = false;
        try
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
            acquiredLock = true;
            RedactApplyBtn.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;
            if (MotionEffects.Enabled)
            {
                foreach (IGrouping<int, RedactionRegion> grp in regions.GroupBy(r => r.PageIndex))
                {
                    if (grp.Key < 0 || grp.Key >= _slots.Count || !_slots[grp.Key].IsRealized) continue;
                    PageSlot rSlot = _slots[grp.Key];
                    PageCoordMap rMap = targetEngine.GetPageCoordMap(grp.Key, rSlot.Width, rSlot.Height, _rotationSteps);
                    List<Rect> dipBoxes = grp.Select(r => rMap.PdfRectToDip(r.Rect)).ToList();
                    MotionEffects.PlayBurnHairline(rSlot.AnnotLayer, dipBoxes);
                }
            }
            (byte[] scrubbed, IReadOnlyList<int> pictures, int files, List<string> remainingLeaks, List<string> leakLocations, string notChecked) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                List<string> redactedTerms = PdfRedaction.ExtractTextUnderRegions(targetEngine, regions);
                ct.ThrowIfCancellationRequested();
                PdfRedaction.RedactionResult done = PdfRedaction.Redact(targetEngine.RawBytes, pwd, regions, ct: ct);
                byte[] burned = done.Pdf;
                var leaks = new List<string>();
                var locs = new List<string>();
                string unsure = "";
                if (redactedTerms.Count > 0)
                {
                    try { leaks = PdfRedaction.VerifyRedactedPdfLeaksDetailed(burned, null, redactedTerms, out locs); }
                    catch (Exception vex) when (vex is not OperationCanceledException)
                    {
                        AppLogger.Warn("Redact", "The check after redacting did not finish", vex.Message);
                        unsure = vex.Plain();
                    }
                }
                return (burned, done.PicturePages, done.FilesTakenOut, leaks, locs, unsure);
            }, ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(_engine, targetEngine))
            {
                ShowToast("Tab changed during redaction — operation cancelled safely to protect the active document.");
                return;
            }

            ClearPendingRedactions();
            SetToolMode(PdfToolMode.Select);
            int singlePage = regions.Select(r => r.PageIndex).Distinct().Count() == 1 ? regions[0].PageIndex : -1;
            DocumentEdited?.Invoke(scrubbed, singlePage, $"Applied {Words.N(regions.Count, "permanent redaction")}");
#if INCLUDE_QA_TOOLS
            LastRedactionLeakCount = remainingLeaks.Count;
            bool suppressLeakModal = SuppressRedactionLeakModalForAudit;
#else
            const bool suppressLeakModal = false;
#endif
            ShowToast($"{Words.N(regions.Count, "redaction")} applied for good{(pictures.Count > 0 ? $", {Words.N(pictures.Count, "page")} became pictures" : "")}{(files > 0 ? $", {Words.N(files, "attached file")} taken out" : "")} — Ctrl+S to save");
            if (notChecked.Length > 0)
            {
                Mouse.OverrideCursor = null;
                MessageBox.Show(Window.GetWindow(this), $"The marked places are blacked out for good. {notChecked}\n\nLook through those yourself before you share the file, or use Remove Hidden Data.", "Redaction Not Fully Checked", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            if (remainingLeaks.Count > 0 && !suppressLeakModal)
            {
                Mouse.OverrideCursor = null;
                string whereText = leakLocations.Count > 0
                    ? $"\n\nDetected in: {string.Join(", ", leakLocations.Take(8))}{(leakLocations.Count > 8 ? $" (+{leakLocations.Count - 8} more)" : "")}"
                    : "";
                string leakMsg = $"The redactions were burned, but {Words.N(remainingLeaks.Count, "piece")} of text identical to what you redacted can still be extracted from elsewhere in this document.{whereText}\n\nReview or sanitize those locations before sharing this document. Text under 4 characters is not checked.";
                if (Window.GetWindow(this) is Window ownerWin)
                    MessageBox.Show(ownerWin, leakMsg, "Redaction Leak Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                else
                    MessageBox.Show(leakMsg, "Redaction Leak Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (ObjectDisposedException) { /* Control disposed during apply */ }
        catch (Exception ex)
        {
            AppLogger.Error("Redact", "ApplyPermanentRedactions failed", ex);
            SayFailed("The redaction did not work", ex);
        }
        finally
        {
            if (acquiredLock)
            {
                _isApplyingRedactions = false;
                RedactApplyBtn.IsEnabled = _pendingRedactions.Count > 0;
                Mouse.OverrideCursor = null;
            }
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
                ? $" and {_unsignedSigFields.Count} to sign"
                : string.Empty;
            FormBannerText.Text = $"This PDF is a form with {editable} {(editable == 1 ? "field" : "fields")} to fill in{dscPart}";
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
            CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, CheckedValue: !field.IsChecked, Field: field), "Form checkbox toggled");
            return;
        }

        if (field.Kind == PdfFormFieldKind.RadioButton)
        {
            if (!field.IsChecked)
                CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, CheckedValue: true, Field: field), "Form option selected");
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
                CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, OptionIndex: sel, Field: field), "Form choice updated");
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
                    bool backwards = (ke.KeyboardDevice.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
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
                bool backwards = (ke.KeyboardDevice.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                PdfFormFieldInfo curField = field;
                CloseActiveFormEditor(commit: true);
                FocusAdjacentFormField(curField, backwards ? -1 : 1);
            }
        };
        tb.LostKeyboardFocus += (_, _) => { if (ReferenceEquals(_activeFormEditor, tb)) CloseActiveFormEditor(commit: true); }; // not the box that was opened after this one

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
            EnsurePageRealized(next.PageIndex);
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

            if (pIdx >= 0 && pIdx < _slots.Count && _slots[pIdx].IsRealized)
                _slots[pIdx].FormLayer.Children.Remove(editor);

            if (commit && field is not null && editor is System.Windows.Controls.TextBox tb &&
                !string.Equals(tb.Text, field.Value, StringComparison.Ordinal))
            {
                CommitFormEditImmediate(new PdfFormFieldEdit(field.PageIndex, field.AnnotIndex, field.Kind, TextValue: tb.Text, Field: field), "Form field updated");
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
        _ = EnqueuePdfEditAsync(
            (latestBytes, latestPwd) => PdfFormService.ApplyFormEdits(latestBytes, latestPwd, [edit]),
            edit.PageIndex,
            toastMsg,
            "Interactive Form",
            onSuccessUi: () => ShowToast($"{toastMsg} — Ctrl+S to save"));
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
        _ = EnqueuePdfEditAsync(
            (bytes, pwd) => PdfFormService.ClearAllFormFields(bytes, pwd),
            -1, "Cleared all form fields", "Interactive Form",
            onSuccessUi: () => ShowToast("All fields emptied — Ctrl+Z to undo"));
    }

    private void FormFlatten_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null || _formFields.Count == 0) return;
        CloseActiveFormEditor(commit: true);
        _ = EnqueuePdfEditAsync(
            (bytes, pwd) => PdfOperations.FlattenAnnotations(bytes, pwd),
            -1, "Flattened & locked form fields", "Flatten Form",
            onSuccessUi: () => ShowToast("The entries are now part of the page — Ctrl+S to save"));
    }

    // -----------------------------------------------------------------------
    // On-Page Interactive DSC Verification Overlays & Native XFA Form Handlers
    // -----------------------------------------------------------------------

    public void ApplyVerifiedSignatures(PdfEngine expectedEngine, List<SignatureVerificationResult> verified, bool online)
    {
        if (!ReferenceEquals(_engine, expectedEngine)) return;
        _verifiedSignatures = [.. verified];
        expectedEngine.CachedVerifiedSignatures = verified;
        expectedEngine.SignaturesCheckedOnline = online;
        UpdateSignedBar();
        _ = ApplyLegacyDscVisualSwapAsync(expectedEngine, _verifiedSignatures, _docCts?.Token ?? CancellationToken.None);
    }

    private async Task ApplyLegacyDscVisualSwapAsync(PdfEngine engine, List<SignatureVerificationResult> verified, CancellationToken ct)
    {
        try
        {
            bool swapped = await Task.Run(() => engine.ApplyVerifiedLegacyDscAppearances(verified), ct);
            if (!swapped || ct.IsCancellationRequested || !ReferenceEquals(_engine, engine)) return;
            _pageLinksCache.Clear();
            ClearRenderedPages(blankBitmaps: false);
            ClearRenderedThumbs(blankBitmaps: false);
            SchedulePageRender();
            ScheduleThumbRender();
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex) { AppLogger.Warn("DSC", "Legacy /n1 render refresh skipped", ex.Message); }
    }

    private async Task LoadSignatureOverlaysAsync(PdfEngine engine, CancellationToken ct)
    {
        try
        {
            bool online = PdfSignatureService.GoOnlineOnOpening;
            (List<SignatureVerificationResult> verified, bool swapped) = await Task.Run(() =>
            {
                var res = PdfSignatureService.VerifySignatures(engine, allowOnlineRevocation: online);
                bool didSwap = engine.ApplyVerifiedLegacyDscAppearances(res);
                return (res, didSwap);
            }, ct);
            engine.CachedVerifiedSignatures = verified;
            engine.SignaturesCheckedOnline = online;
            if (ct.IsCancellationRequested || _engine != engine) return;
            _verifiedSignatures = verified;
            UpdateSignedBar();
            if (swapped)
            {
                EvictGlobalPageCacheForEngine(engine.InstanceId);
                _pageLinksCache.Clear();
                ClearRenderedPages(blankBitmaps: false);
                ClearRenderedThumbs(blankBitmaps: false);
                SchedulePageRender();
                ScheduleThumbRender();
            }
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Background signature overlay verification failed", ex);
        }
    }

    // The bar above a signed PDF: what is certain is said at once, going online is offered and never done unasked
    internal void UpdateSignedBar()
    {
        SignedBar.Message? m = _engine is null || _engine.SignedBarClosed ? null
            : SignedBar.For(_verifiedSignatures, _engine.SignaturesCheckedOnline, !PdfSignatureService.StrictOfflineRevocation);
        SignedBarBorder.Visibility = m is null ? Visibility.Collapsed : Visibility.Visible;
        if (m is null) return;

        (string back, string line, string icon) = m.Tone switch
        {
            SignedBar.Tone.Good => ("KoraKagazSuccessSoftBrush", "KoraKagazSuccessBorderBrush", "KoraKagazSuccessBrush"),
            SignedBar.Tone.Bad => ("KoraKagazDangerSoftBgBrush", "KoraKagazDangerSoftBorderBrush", "KoraKagazDangerFgBrush"),
            _ => ("KoraKagazInfoSoftBrush", "KoraKagazInfoBorderBrush", "KoraKagazInfoBrush")
        };
        SignedBarBorder.SetResourceReference(Border.BackgroundProperty, back);
        SignedBarBorder.SetResourceReference(Border.BorderBrushProperty, line);
        SignedBarIcon.Content = AtelierIcons.Create(m.Tone == SignedBar.Tone.Bad ? "warning" : "verifySig", 15, icon);
        SignedBarText.Text = m.Text;
        SignedBarCheckBtn.Visibility = SignedBarAlwaysBtn.Visibility = m.Offer ? Visibility.Visible : Visibility.Collapsed;
        SignedBarCheckBtn.IsEnabled = SignedBarAlwaysBtn.IsEnabled = true;
    }

    private async void SignedBarCheck_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? engine = _engine;
        if (engine is null) return;
        if (ReferenceEquals(sender, SignedBarAlwaysBtn))
        {
            PdfSignatureService.AlwaysCheckOnline = true;
            PreferenceChanged?.Invoke();
        }
        SignedBarCheckBtn.IsEnabled = SignedBarAlwaysBtn.IsEnabled = false;
        SignedBarText.Text = "Asking the issuer's server whether the certificate is still valid...";
        try
        {
            var verified = await Task.Run(() => PdfSignatureService.VerifySignatures(engine.ReadFileBytesWithoutCaching(), engine.OpenedPassword));
            ApplyVerifiedSignatures(engine, verified, online: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("DSC", "Online certificate check failed", ex.Message);
            if (!ReferenceEquals(_engine, engine)) return;
            UpdateSignedBar();
            SayFailed("The online check could not be done", ex);
        }
    }

    private void SignedBarDetails_Click(object sender, RoutedEventArgs e) => SignatureClicked?.Invoke(-1);

    private void SignedBarClose_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is not null) _engine.SignedBarClosed = true;
        UpdateSignedBar();
        StateChanged?.Invoke();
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
        if (_engine is null || sig.VisibleRect is not PdfRect sr || !slot.IsRealized || !slot.Surface.IsDescendantOf(ViewportHost))
        {
            HideDscHoverTip();
            return;
        }
        PageCoordMap map = GetOrBuildCoordMap(slot);
        if (!map.IsValid) { HideDscHoverTip(); return; }
        Rect dipR = map.PdfRectToDip(sr);
        if (dipR.IsEmpty) { HideDscHoverTip(); return; }

        string timePart = string.IsNullOrWhiteSpace(sig.SigningTime) ? "" : $"  •  {sig.SigningTime}";
        DscHoverText.Text = $"{sig.SignerName}{timePart}\n{SignedBar.InWords(sig)}\nClick for details";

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
        if (_engine is null || !slot.IsRealized || !slot.Surface.IsDescendantOf(ViewportHost))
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
            ? $"{link.TargetLabel}\nClick to open link"
            : $"{link.TargetLabel}\nClick to jump to page";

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
            List<UnsignedSigFieldInfo> unsigned = await Task.Run(() =>
                engine.ListUnsignedSignatureFields(), ct);
            engine.CachedUnsignedSigFields = unsigned;
            engine.HasCachedUnsignedSigFields = true;
            if (ct.IsCancellationRequested || _engine != engine) return;
            _unsignedSigFields = unsigned;
            if (_unsignedSigFields.Count > 0)
            {
                UpdateFormBanner();
                RedrawAllAnnotOverlays();
            }
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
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
        if (_engine is null || !slot.IsRealized || !slot.Surface.IsDescendantOf(ViewportHost))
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
        bool looksScanned = _xfaForm is null && _formFields.Count == 0 && _engine?.FirstPageNeedsOcr == true;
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
            string kindLabel = _xfaForm!.IsXfaOnly ? "This is an old kind of form, XFA" : "This form also has an old XFA part";
            XfaBannerText.Text = $"{kindLabel} ({_xfaForm.Fields.Count} fields)";
        }
        if (visChanged) StateChanged?.Invoke();
    }

    private void ScannedBannerOcr_Click(object sender, RoutedEventArgs e)
        => ScannedOcrRequested?.Invoke();

    private void ScannedBannerRedact_Click(object sender, RoutedEventArgs e)
        => ScannedRedactRequested?.Invoke();

    internal void ShowExternalChangeBanner(string fileName, bool hasUnsavedEdits)
    {
        ExternalChangeBannerText.Text = hasUnsavedEdits
            ? $"Another program changed \"{fileName}\". Loading it again discards your unsaved changes."
            : $"Another program changed \"{fileName}\".";
        bool visChanged = ExternalChangeBanner.Visibility != Visibility.Visible;
        ExternalChangeBanner.Visibility = Visibility.Visible;
        if (visChanged) StateChanged?.Invoke();
    }

    internal void HideExternalChangeBanner()
    {
        if (ExternalChangeBanner.Visibility == Visibility.Collapsed) return;
        ExternalChangeBanner.Visibility = Visibility.Collapsed;
        StateChanged?.Invoke();
    }

    private void ExternalChangeReload_Click(object sender, RoutedEventArgs e)
        => ExternalChangeReloadRequested?.Invoke();

    private void ExternalChangeKeep_Click(object sender, RoutedEventArgs e)
    {
        HideExternalChangeBanner();
        ExternalChangeKeepMineRequested?.Invoke();
    }

    internal bool HasContextualBannerVisible =>
        ExternalChangeBanner.Visibility == Visibility.Visible ||
        EraseRegionBanner.Visibility == Visibility.Visible ||
        TableReflowBanner.Visibility == Visibility.Visible ||
        ScannedBanner.Visibility == Visibility.Visible ||
        RedactBanner.Visibility == Visibility.Visible ||
        SignatureBanner.Visibility == Visibility.Visible ||
        ImageBanner.Visibility == Visibility.Visible ||
        EditTextBanner.Visibility == Visibility.Visible ||
        CopyTableBanner.Visibility == Visibility.Visible ||
        FormBanner.Visibility == Visibility.Visible ||
        AttachmentsBanner.Visibility == Visibility.Visible ||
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
            MessageBox.Show($"Could not update XFA form: {ex.Plain()}", "Dynamic XFA Form", MessageBoxButton.OK, MessageBoxImage.Error);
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
            MessageBox.Show($"Could not convert XFA form: {ex.Plain()}", "Dynamic XFA Form", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private sealed class PageVisual(
        Grid container,
        Border shadowBackdrop,
        Grid surface,
        Image image,
        Image highResImage,
        Canvas searchLayer,
        Canvas annotLayer,
        Canvas selectionLayer,
        Rectangle selectionBox,
        Canvas formLayer)
    {
        public Grid Container { get; } = container;
        public Border ShadowBackdrop { get; } = shadowBackdrop;
        public Grid Surface { get; } = surface;
        public Image Image { get; } = image;
        public Image HighResImage { get; } = highResImage;
        public Canvas SearchLayer { get; } = searchLayer;
        public Canvas AnnotLayer { get; } = annotLayer;
        public Canvas SelectionLayer { get; } = selectionLayer;
        public Rectangle SelectionBox { get; } = selectionBox;
        public Canvas FormLayer { get; } = formLayer;
    }

    private sealed class PageSlot(int pageIndex, double width, double height)
    {
        public int PageIndex { get; } = pageIndex;
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; } = width;
        public double Height { get; set; } = height;
        public PageVisual? Visual { get; set; }
        public bool IsRealized => Visual is not null;

        public Grid Container => Visual!.Container;
        public Border ShadowBackdrop => Visual!.ShadowBackdrop;
        public Grid Surface => Visual!.Surface;
        public Image Image => Visual!.Image;
        public Image HighResImage => Visual!.HighResImage;
        public Canvas SearchLayer => Visual!.SearchLayer;
        public Canvas AnnotLayer => Visual!.AnnotLayer;
        public Canvas SelectionLayer => Visual!.SelectionLayer;
        public Rectangle SelectionBox => Visual!.SelectionBox;
        public Canvas FormLayer => Visual!.FormLayer;

        public bool HasCoordMap { get; set; }
        public PageCoordMap CoordMap { get; set; }
        public double MapW { get; set; }
        public double MapH { get; set; }
        public int MapRot { get; set; }
        public bool HasBackingBitmap { get; set; }
        public bool OverlaysLate { get; set; }
        public BitmapSource? Preview { get; set; }
        public Rect HighResCropDip { get; set; } = Rect.Empty;
        public double HighResZoom { get; set; }
    }

    private sealed class ThumbVisual(
        Border outer,
        Border pageBorder,
        Image image,
        TextBlock label)
    {
        public Border Outer { get; } = outer;
        public Border PageBorder { get; } = pageBorder;
        public Image Image { get; } = image;
        public TextBlock Label { get; } = label;
        public int BoundPageIndex { get; set; } = -1;
    }

    private sealed class ThumbSlot(int pageIndex, int width, int height, double estimatedHeight)
    {
        public int PageIndex { get; } = pageIndex;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public double EstimatedHeight { get; } = estimatedHeight;
        public ThumbVisual? Visual { get; set; }
        public bool IsRealized => Visual is not null;
        public Border Outer => Visual!.Outer;
        public Image Image => Visual!.Image;
        public TextBlock Label => Visual!.Label;
    }
}
