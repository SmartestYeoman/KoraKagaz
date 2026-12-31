using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

public partial class MainWindow
{
    private bool _homeRecPinnedOnly;
    private bool _homeRecSelectMode;
    private readonly HashSet<string> _selectedRecentPaths = new(StringComparer.OrdinalIgnoreCase);
    private double _rotateVisualAngle;

    // -----------------------------------------------------------------------
    // Integrated 36px Titlebar & Window Caption Controls
    // -----------------------------------------------------------------------

    private void EnsureTitleBarWindowChrome()
    {
        var wc = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (wc is not null)
        {
            if (wc.CaptionHeight < 36)
            {
                if (wc.IsFrozen) wc = (System.Windows.Shell.WindowChrome)wc.Clone();
                wc.CaptionHeight = 36;
                System.Windows.Shell.WindowChrome.SetWindowChrome(this, wc);
            }
            return;
        }
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 36,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(-1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
    }

    private static bool IsInsideTabPill(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is FrameworkElement fe && Equals(fe.Tag, "tab_pill")) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (e.OriginalSource is DependencyObject dep &&
            (FindVisualAncestor<Button>(dep) is not null || IsInsideTabPill(dep)))
            return;

        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }
        if (WindowState == WindowState.Maximized)
        {
            Point rel = e.GetPosition(this);
            Point screen = PointToScreen(rel);
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double fracX = ActualWidth > 1 ? Math.Clamp(rel.X / ActualWidth, 0.1, 0.9) : 0.5;
            WindowState = WindowState.Normal;
            Left = (screen.X / dpi.DpiScaleX) - Width * fracX;
            Top = (screen.Y / dpi.DpiScaleY) - Math.Min(rel.Y, 18.0);
        }
        try { DragMove(); }
        catch (InvalidOperationException) { /* DragMove rejected if mouse button released before dispatch */ }
    }

    private void WinMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void WinMax_Click(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();
    private void WinClose_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        if (WinMaxBtn is not null)
            WinMaxBtn.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void HomeLogo_Click(object sender, RoutedEventArgs e) => SetHomeVisible(!_showingHome || _tabs.Count == 0);

    // -----------------------------------------------------------------------
    // Quick tools bar below the toolbar (WorkspaceMode "power" = shown)
    // -----------------------------------------------------------------------

    private void StatusWorkspaceMode_Click(object sender, RoutedEventArgs e)
        => SetWorkspaceMode(UxLifecycleService.IsPowerStudioMode(_uxState) ? "focused" : "power", animate: true);

    private void StatusModeFocused_Click(object sender, RoutedEventArgs e)
        => SetWorkspaceMode("focused", animate: true);

    internal void SetWorkspaceMode(string mode, bool animate = true)
    {
        string next = string.Equals(mode, "power", StringComparison.OrdinalIgnoreCase) ? "power" : "focused";
        bool changed = !string.Equals(_uxState.WorkspaceMode, next, StringComparison.OrdinalIgnoreCase);
        _uxState = _uxState with { WorkspaceMode = next };
        ApplyWorkspaceModeUi(animate: animate && changed);
        if (changed)
        {
            PersistAppPreferencesNow();
            if (!_showingHome && _activeView.Engine is not null)
                _activeView.ShowToast(next == "power"
                    ? "Quick tools bar shown (Alt+M)"
                    : "Quick tools bar hidden (Alt+M)");
        }
    }

    internal void ApplyWorkspaceModeUi(bool animate = false)
    {
        bool power = UxLifecycleService.IsPowerStudioMode(_uxState);

        if (PowerStudioStrip is not null)
        {
            if (power) RebuildPowerStudioStrip();
            if (animate)
                MotionEffects.AnimateStripHeight(PowerStudioStrip, power, expandedHeight: 34.0);
            else
            {
                PowerStudioStrip.Visibility = power ? Visibility.Visible : Visibility.Collapsed;
                PowerStudioStrip.Height = power ? 34.0 : 0.0;
                PowerStudioStrip.Opacity = power ? 1.0 : 0.0;
            }
        }
    }

    private bool _powerStripCacheBuilt;
    private readonly List<(Button Btn, bool ReqDoc)> _powerStripCacheBtns = [];

    private void RebuildPowerStudioStrip()
    {
        if (PowerStudioStripPanel is null) return;
        bool hasDoc = _activeView?.Engine is not null;

        if (!_powerStripCacheBuilt)
        {
            PowerStudioStripPanel.Children.Clear();
            _powerStripCacheBtns.Clear();

            var items = new[] { "organize", "edit_text", "eraser", "table", "redact", "compress", "ocr", "sign" }.Select(Tool);

            foreach (var it in items)
            {
                var chipPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                var mainBtn = new Button
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(7, 2, 5, 2),
                    Cursor = Cursors.Hand,
                    Focusable = false,
                    IsEnabled = !it.NeedsPdf || hasDoc
                };
                var btnInner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var icEl = AtelierIcons.Create(it.Icon, 13, "KoraKagazInk2Brush");
                icEl.Margin = new Thickness(0, 0, 5, 0);
                btnInner.Children.Add(icEl);

                var lbl = new TextBlock { Text = it.Name, FontSize = 11, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
                btnInner.Children.Add(lbl);


                mainBtn.Content = btnInner;
                mainBtn.ToolTip = it.Keys is null ? it.What : $"{it.What} ({it.Keys})";
                mainBtn.Click += it.Open;
                chipPanel.Children.Add(mainBtn);
                _powerStripCacheBtns.Add((mainBtn, it.NeedsPdf));

                var chip = new Border
                {
                    Height = 24,
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = Brushes.Transparent,
                    Background = Brushes.Transparent,
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = chipPanel
                };
                chip.MouseEnter += (_, _) =>
                {
                    chip.SetResourceReference(Border.BackgroundProperty, "KoraKagazHoverBrush");
                    chip.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                };
                chip.MouseLeave += (_, _) =>
                {
                    chip.Background = Brushes.Transparent;
                    chip.BorderBrush = Brushes.Transparent;
                };

                PowerStudioStripPanel.Children.Add(chip);
            }
            _powerStripCacheBuilt = true;
        }

        foreach (var (btn, reqDoc) in _powerStripCacheBtns)
            btn.IsEnabled = !reqDoc || hasDoc;
    }

    // -----------------------------------------------------------------------
    // Home Launchpad Tabs & What's New
    // -----------------------------------------------------------------------

    private void HomeRecTabAll_Click(object sender, RoutedEventArgs e)
    {
        _homeRecPinnedOnly = false;
        if (HomeRecAllBtn is not null) HomeRecAllBtn.IsChecked = true;
        if (HomeRecPinnedBtn is not null) HomeRecPinnedBtn.IsChecked = false;
        if (HomeRecGlideRibbon is not null && HomeRecGlideTx is not null)
        {
            double w = (HomeRecAllBtn?.ActualWidth ?? 0) > 10 ? HomeRecAllBtn!.ActualWidth : 56.0;
            HomeRecGlideRibbon.Width = w;
            MotionEffects.GlideRibbon(HomeRecGlideTx, TranslateTransform.XProperty, 0.0, durationMs: 120);
        }
        RebuildRecentList();
    }

    private void HomeRecTabPinned_Click(object sender, RoutedEventArgs e)
    {
        _homeRecPinnedOnly = true;
        if (HomeRecAllBtn is not null) HomeRecAllBtn.IsChecked = false;
        if (HomeRecPinnedBtn is not null) HomeRecPinnedBtn.IsChecked = true;
        if (HomeRecGlideRibbon is not null && HomeRecGlideTx is not null)
        {
            double allW = (HomeRecAllBtn?.ActualWidth ?? 0) > 10 ? HomeRecAllBtn!.ActualWidth : 56.0;
            double pinW = (HomeRecPinnedBtn?.ActualWidth ?? 0) > 10 ? HomeRecPinnedBtn!.ActualWidth : 68.0;
            HomeRecGlideRibbon.Width = pinW;
            MotionEffects.GlideRibbon(HomeRecGlideTx, TranslateTransform.XProperty, allW, durationMs: 120);
        }
        RebuildRecentList();
    }

    // -----------------------------------------------------------------------
    // Grounded 48px Atelier Precision Left Rail <-> Draggable Floating Canvas Dock
    // -----------------------------------------------------------------------
    private bool _canvasDockFloating;
    private bool _isDraggingCanvasDock;
    private Point _canvasDockDragStartWin;
    private double _canvasDockStartTxX, _canvasDockStartTxY;
    private bool _canvasDockCustomPos;

    private void RailFloatToggle_Click(object sender, RoutedEventArgs e)
        => SetCanvasDockFloating(!_canvasDockFloating);

    internal void SetCanvasDockFloating(bool floating)
    {
        _canvasDockFloating = floating;
        if (LeftRailCol is not null && LeftPrecisionRail is not null)
        {
            LeftRailCol.Width = floating ? new GridLength(0) : new GridLength(48);
            LeftPrecisionRail.Visibility = floating ? Visibility.Collapsed : Visibility.Visible;
        }
        if (ToolbarDetachedUtils is not null)
            ToolbarDetachedUtils.Visibility = floating ? Visibility.Visible : Visibility.Collapsed;
        if (!floating && CanvasDockPosTx is not null)
        {
            _canvasDockCustomPos = false;
            CanvasDockPosTx.BeginAnimation(TranslateTransform.XProperty, null);
            CanvasDockPosTx.BeginAnimation(TranslateTransform.YProperty, null);
            CanvasDockPosTx.X = 0;
            CanvasDockPosTx.Y = 0;
        }
        SyncToolbar();
        if (floating && CanvasToolDockHost is not null && CanvasToolDockHost.Visibility == Visibility.Visible)
            MotionEffects.FadeSlideIn(CanvasToolDockHost, fromY: 6.0, durationMs: 115);
        else if (!floating && LeftPrecisionRail is not null && LeftPrecisionRail.Visibility == Visibility.Visible)
            MotionEffects.FadeSlideIn(LeftPrecisionRail, fromY: 0.0, durationMs: 110);
    }

    private void CanvasDockGrip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (CanvasDockPosTx is null || CanvasToolDockHost is null) return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            // Double-click grip: if displaced, reset cleanly; if already at home edge, dock back into the Left Precision Rail!
            if (_canvasDockCustomPos)
                ResetCanvasDockPosition();
            else
                SetCanvasDockFloating(false);
            return;
        }
        _isDraggingCanvasDock = true;
        _canvasDockDragStartWin = e.GetPosition(this);
        _canvasDockStartTxX = CanvasDockPosTx.X;
        _canvasDockStartTxY = CanvasDockPosTx.Y;
        CanvasDockDragGrip.CaptureMouse();
    }

    internal void SyncLeftRailGlideRibbon(bool instant = false)
    {
        if (LeftRailGlideRibbon is null || LeftRailGlideTx is null || LeftRailToolsGrid is null) return;
        ToggleButton? active = _showingOrganizeGrid ? RailOrganizeBtn : _activeView?.ToolMode switch
        {
            PdfToolMode.Hand => RailHandBtn,
            PdfToolMode.EditText => RailEditTextBtn,
            PdfToolMode.AddNote => RailNoteBtn,
            PdfToolMode.Redact => RailRedactBtn,
            _ => RailSelectBtn
        };
        if (active is null) { LeftRailGlideRibbon.Visibility = Visibility.Collapsed; return; }
        LeftRailGlideRibbon.Visibility = Visibility.Visible;

        double targetY;
        if (LeftRailToolsGrid.ActualHeight > 20 && active.ActualHeight > 10)
        {
            try { targetY = active.TranslatePoint(new Point(0, 0), LeftRailToolsGrid).Y; }
            catch { /* Element not in the visual tree yet: estimate its position. */ targetY = EstimateRailButtonY(active); }
        }
        else
        {
            targetY = EstimateRailButtonY(active);
        }
        MotionEffects.GlideRibbon(LeftRailGlideTx, TranslateTransform.YProperty, targetY, durationMs: 135, instant: instant);
    }

    private static double EstimateRailButtonY(ToggleButton btn) => btn.Name switch
    {
        "RailSelectBtn" => 0.0,
        "RailHandBtn" => 37.0,
        "RailOrganizeBtn" => 74.0,
        "RailEditTextBtn" => 119.0,
        "RailNoteBtn" => 156.0,
        "RailRedactBtn" => 238.0,
        _ => 0.0
    };

    private void CanvasDockGrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingCanvasDock || e.LeftButton != MouseButtonState.Pressed) return;
        Point cur = e.GetPosition(this);
        ApplyCanvasDockOffset(_canvasDockStartTxX + (cur.X - _canvasDockDragStartWin.X),
                              _canvasDockStartTxY + (cur.Y - _canvasDockDragStartWin.Y));
    }

    private void CanvasDockGrip_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingCanvasDock) return;
        _isDraggingCanvasDock = false;
        if (CanvasDockDragGrip.IsMouseCaptured) CanvasDockDragGrip.ReleaseMouseCapture();
    }

    private void CanvasDockGrip_LostCapture(object sender, MouseEventArgs e) => _isDraggingCanvasDock = false;

    internal void ApplyCanvasDockOffset(double dx, double dy)
    {
        if (CanvasDockPosTx is null || CanvasToolDockHost is null) return;
        double hostW = Math.Max(320.0, WorkspaceShell.ActualWidth - (_toolsSidebarVisible ? 290.0 : 0.0) - (_aiSidebarVisible ? 320.0 : 0.0));
        double hostH = Math.Max(320.0, WorkspaceShell.ActualHeight - 80.0);
        double dockW = Math.Max(40.0, CanvasToolDockHost.ActualWidth);
        double dockH = Math.Max(280.0, CanvasToolDockHost.ActualHeight);
        double baseLeft = CanvasToolDockHost.Margin.Left;

        double minX = 6.0 - baseLeft;
        double maxX = Math.Max(minX, hostW - dockW - 12.0 - baseLeft);
        double halfV = Math.Max(24.0, (hostH - dockH) * 0.5 - 8.0);

        CanvasDockPosTx.BeginAnimation(TranslateTransform.XProperty, null);
        CanvasDockPosTx.BeginAnimation(TranslateTransform.YProperty, null);
        CanvasDockPosTx.X = Math.Clamp(dx, minX, maxX);
        CanvasDockPosTx.Y = Math.Clamp(dy, -halfV, halfV);
        _canvasDockCustomPos = Math.Abs(CanvasDockPosTx.X) > 2.0 || Math.Abs(CanvasDockPosTx.Y) > 2.0;
    }

    internal void ResetCanvasDockPosition()
    {
        if (CanvasDockPosTx is null) return;
        _canvasDockCustomPos = false;
        MotionEffects.GlideRibbon(CanvasDockPosTx, TranslateTransform.XProperty, 0.0, durationMs: 140);
        MotionEffects.GlideRibbon(CanvasDockPosTx, TranslateTransform.YProperty, 0.0, durationMs: 140);
    }

    internal void SyncCanvasDockGlideRibbon(bool instant = false)
    {
        if (CanvasDockGlideRibbon is null || CanvasDockGlideTx is null || CanvasToolDockGrid is null) return;
        ToggleButton? active = _showingOrganizeGrid ? CanvasOrganizeBtn : _activeView?.ToolMode switch
        {
            PdfToolMode.Hand => CanvasHandBtn,
            PdfToolMode.EditText => CanvasEditTextBtn,
            PdfToolMode.AddNote => CanvasNoteBtn,
            PdfToolMode.Redact => CanvasRedactBtn,
            _ => CanvasSelectBtn
        };
        if (active is null) { CanvasDockGlideRibbon.Visibility = Visibility.Collapsed; return; }
        CanvasDockGlideRibbon.Visibility = Visibility.Visible;

        double targetY = 1.0;
        if (CanvasToolDockGrid.ActualHeight > 10 && active.ActualHeight > 10)
        {
            try { targetY = active.TranslatePoint(new Point(0, 0), CanvasToolDockGrid).Y; }
            catch { /* Element not in the visual tree yet: estimate its position. */ targetY = EstimateDockButtonY(active); }
        }
        else
        {
            targetY = EstimateDockButtonY(active);
        }
        MotionEffects.GlideRibbon(CanvasDockGlideTx, TranslateTransform.YProperty, targetY, durationMs: 135, instant: instant);
    }

    private double EstimateDockButtonY(ToggleButton btn) => btn.Name switch
    {
        "CanvasSelectBtn" => 1.0,
        "CanvasHandBtn" => 35.0,
        "CanvasEditTextBtn" => 76.0,
        "CanvasNoteBtn" => 110.0,
        "CanvasRedactBtn" => 185.0,
        "CanvasOrganizeBtn" => 253.0,
        _ => 1.0
    };

    private void HomeWhatsNew_Click(object sender, RoutedEventArgs e)
    {
        var wn = new WhatsNewSpotlightDialog(AppUpdaterService.CurrentVersion) { Owner = this };
        wn.ShowDialog();
        HandleSpotlightAction(wn.RequestedActionKey);
    }

    internal void HandleSpotlightAction(string? actionKey)
    {
        if (string.IsNullOrWhiteSpace(actionKey)) return;
        switch (actionKey)
        {
            case "home": SetHomeVisible(true); break;
            case "command": CommandPalette_Click(this, new RoutedEventArgs()); break;
            case "settings": Settings_Click(this, new RoutedEventArgs()); break;
            case "reconcile": ReconcileDocuments_Click(this, new RoutedEventArgs()); break;
        }
    }

    // -----------------------------------------------------------------------
    // Right Collapsible Tools Drawer (290px — Exact Blueprint .right-drawer)
    // -----------------------------------------------------------------------

    private void ToolsSidebarToggle_Click(object sender, RoutedEventArgs e)
        => SetToolsSidebarVisible(!_toolsSidebarVisible);

    private void ToolsSidebarClose_Click(object sender, RoutedEventArgs e)
        => SetToolsSidebarVisible(false);

    private void ToolsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = ToolsSearchBox.Text;
        ToolsSearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
        RebuildToolsSidebar(q);
    }

    internal void SetToolsSidebarVisible(bool visible, bool refitAfter = true)
    {
        if (_toolsSidebarVisible == visible)
        {
            ToolsSidebarToggle.IsChecked = visible;
            return;
        }
        _toolsSidebarVisible = visible;
        if (visible)
        {
            if (_activeView.CommentsSidebarOpen) _activeView.SetCommentsSidebarVisible(false);
            if (_aiSidebarVisible) SetAiSidebarVisible(false, refitAfter: false);
            RebuildToolsSidebar(ToolsSearchBox?.Text ?? string.Empty);
        }

        ToolsSidebarBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ToolsSidebarCol.Width = visible ? new GridLength(290) : new GridLength(0);
        if (visible) MotionEffects.PopInFromRight(ToolsSidebarBorder, fromX: 24.0, durationMs: 120);
        ToolsSidebarToggle.IsChecked = visible;

        if (refitAfter && !_showingHome && !_showingOrganizeGrid)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                PrimaryView.RefitToCurrentLayout();
                if (_splitEnabled) SplitView.RefitToCurrentLayout();
            });
        }
    }

    // -----------------------------------------------------------------------
    // File Open & Standard Toolbar Handlers
    // -----------------------------------------------------------------------

    private string? PickPdfFile(string title = "Open PDF")
    {
        if (_droppedForTool is { } dropped) { _droppedForTool = null; return dropped; }
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            Multiselect = false
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (dlg.ShowDialog(this) != true) return null;
        DialogPathMemory.RememberOpenPath(dlg.FileName);
        return dlg.FileName;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            Multiselect = true
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            _ = OpenPdfFilesAsync(dlg.FileNames);
        }
    }

    private void OpenSplitFile_Click(object sender, RoutedEventArgs e)
    {
        string? file = PickPdfFile();
        if (file is not null) OpenPdfFile(file, intoSplit: true);
    }

    private void SelectMode_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetToolMode(PdfToolMode.Select); }
    private void HandMode_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetToolMode(PdfToolMode.Hand); }
    private void OrganizeGrid_Click(object sender, RoutedEventArgs e) => SetOrganizeGridVisible(!_showingOrganizeGrid);

    private void SpreadMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetLayoutMode(_activeView.LayoutMode == PdfPageLayoutMode.TwoPageSpread ? PdfPageLayoutMode.Continuous : PdfPageLayoutMode.TwoPageSpread);
    }

    private void NightPages_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetNightPages(!_activeView.NightPages);
    }

    private void ClearRecent_Click(object sender, RoutedEventArgs e)
    {
        _homeRecSelectMode = false;
        _selectedRecentPaths.Clear();
        _clearedRecent = RecentFilesStore.Load();
        RecentFilesStore.Clear();
        RebuildRecentList();
    }

    private void UndoClearRecent_Click(object sender, RoutedEventArgs e)
    {
        if (_clearedRecent is { } back) RecentFilesStore.PutBack(back);
        RebuildRecentList();
    }

    private void SelectRecent_Click(object sender, RoutedEventArgs e)
    {
        _homeRecSelectMode = SelectRecentBtn?.IsChecked == true;
        if (!_homeRecSelectMode) _selectedRecentPaths.Clear();
        RebuildRecentList();
    }

    private void RemoveSelectedRecent_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRecentPaths.Count == 0) return;
        RecentFilesStore.RemoveMany(_selectedRecentPaths);
        _selectedRecentPaths.Clear();
        _homeRecSelectMode = false;
        RebuildRecentList();
    }
    private void SupportReport_Click(object sender, RoutedEventArgs e) => new SupportReportDialog { Owner = this }.ShowDialog();
    private void BulkRedactZip_Click(object sender, RoutedEventArgs e) => OpenBulkRedactZipDialog(null);

    internal async void OpenBulkRedactZipDialog(IReadOnlyList<string>? initialPaths)
    {
        ToolUsageStore.Record("bulk_redact");
        var dlg = new MultiFormatRedactDialog(initialPaths) { Owner = this };
        try { if (await ShowToolAsync(dlg)) dlg.ShowOutcome?.Invoke(this); }
        catch (Exception ex)
        {
            AppLogger.Error("Redact", "Redacting many files failed", ex);
            MessageBox.Show(this, $"Redacting the files failed: {ex.Plain()}", "Redact Many Files", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenExportPdfHub_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        var dlg = new ToolHubDialog(
            "Export",
            $"Save \"{_activeView.Engine.FileName}\" as:",
            [
                new("word", "Word (.docx)", "Text, tables and pictures you can edit", "editText"),
                new("excel", "Excel (.xlsx)", "Tables as cells, with totals as formulas", "table"),
                new("pptx", "PowerPoint (.pptx)", "One slide for each page", "spread"),
                new("html", "Web page (.html)", "Opens in every browser", "link"),
                new("markdown", "Markdown (.md)", "Plain text with headings and tables", "list"),
                new("images", "Pictures (PNG or JPG)", "One picture for each page", "photos"),
                new("pdfa", "PDF/A for archives", "Keeps its look for many years, as some offices ask for", "archive")
            ]) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        switch (dlg.SelectedKey)
        {
            case "word": ExportWord_Click(sender, e); break;
            case "excel": ExportExcel_Click(sender, e); break;
            case "pptx": ExportPowerPoint_Click(sender, e); break;
            case "html": ExportHtml_Click(sender, e); break;
            case "markdown": ExportMarkdown_Click(sender, e); break;
            case "images": ExportPagesAsImages_Click(sender, e); break;
            case "pdfa": ConvertToPdfA_Click(sender, e); break;
        }
    }

    private void CopyTableSnip_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("table");
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.CopyTable ? PdfToolMode.Select : PdfToolMode.CopyTable);
        SyncToolbar();
    }

    private void QuickSumSnip_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.QuickSum ? PdfToolMode.Select : PdfToolMode.QuickSum);
        SyncToolbar();
    }

    private void EraseRegionMode_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("eraser");
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.EraseRegion ? PdfToolMode.Select : PdfToolMode.EraseRegion);
        SyncToolbar();
    }

    private void TableReflowMode_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("tableReflow");
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.TableReflow ? PdfToolMode.Select : PdfToolMode.TableReflow);
        SyncToolbar();
    }

    private void CopyTableToWordSnip_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("table");
        if (!EnsureViewerActive()) return;
        _activeView.SetCopyTableMode(wordPreferred: true, openPreview: true);
        SyncToolbar();
    }

    private void AnnexureCompiler_Click(object sender, RoutedEventArgs e) => OpenAnnexureCompilerDialog(null);

    internal async void OpenAnnexureCompilerDialog(IReadOnlyList<string>? initialPaths)
    {
        ToolUsageStore.Record("annexure");
        var dlg = new AnnexureCompilerDialog(initialPaths) { Owner = this };
        if (await ShowToolAsync(dlg) && dlg.CompiledOutputFiles.Count > 0)
        {
            string? firstPdf = dlg.CompiledOutputFiles.FirstOrDefault(f => File.Exists(f) && f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
            if (firstPdf is not null)
                OpenPdfFile(firstPdf);
            else if (File.Exists(dlg.CompiledOutputFiles[0]))
            {
                string? dir = Path.GetDirectoryName(dlg.CompiledOutputFiles[0]);
                if (!string.IsNullOrEmpty(dir))
                    Outside.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
    }

    private void CreatePdfFromImages_Click(object sender, RoutedEventArgs e) => RunUiAction("Convert", "Images to PDF", () => ImagesToPdfAsync(scan: false));

    private void ScanToPdf_Click(object sender, RoutedEventArgs e) => RunUiAction("Convert", "Scan to PDF", () => ImagesToPdfAsync(scan: true));

    private async Task ImagesToPdfAsync(bool scan)
    {
        ToolUsageStore.Record(scan ? "scan" : "images_to_pdf");
        string? imgPdfOutPath = null;
        int imgPdfCount = 0;
        string scans = Path.Combine(TempCopies.Folder(TempCopies.Scans), Guid.NewGuid().ToString("N"));
        var dlg = new ImagesToPdfDialog(scans, scan) { Owner = this };
        dlg.ExecuteInDialogAsync = async (d, ctx) =>
        {
            if (d.SelectedImagePaths.Count == 0) return false;
            var sfd = new SaveFileDialog
            {
                Title = "Save PDF Created from Images",
                FileName = scan ? $"Scan {DateTime.Now:yyyy-MM-dd HH.mm}.pdf" : Path.GetFileNameWithoutExtension(d.SelectedImagePaths[0]) + ".pdf",
                Filter = "PDF Document (*.pdf)|*.pdf"
            };
            DialogPathMemory.ApplySaveDirectory(sfd);
            if (sfd.ShowDialog(ctx.Dialog) != true) return false;
            DialogPathMemory.RememberSavePath(sfd.FileName);

            string outPath = sfd.FileName;
            bool conflictOpen = _tabs.Any(t => string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
                || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
            if (conflictOpen)
            {
                MessageBox.Show(ctx.Dialog, $"\"{Path.GetFileName(outPath)}\" is currently open in a tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            var imgPaths = d.SelectedImagePaths;
            var pageMode = d.PageMode;
            double marginPt = d.MarginPt;
            try
            {
                await ctx.Shell.RunInDialogAsync($"Building PDF from {Words.N(imgPaths.Count, "Image")}...", async (report, ct) =>
                {
                    await Task.Run(() =>
                    {
                        byte[] pdfBytes = ImagePdfService.CreatePdfFromImageFiles(imgPaths, pageMode, marginPt, ct);
                        ct.ThrowIfCancellationRequested();
                        report("Saving PDF...", 95);
                        PdfOperations.SaveAtomic(outPath, pdfBytes);
                    }, ct);
                    return true;
                }, $"Packing {Words.N(imgPaths.Count, "image")}...");
                imgPdfOutPath = outPath;
                imgPdfCount = imgPaths.Count;
                return true;
            }
            catch (OperationCanceledException)
            {
                _activeView.ShowToast("Images to PDF cancelled");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Convert", "CreatePdfFromImages failed", ex);
                MessageBox.Show(ctx.Dialog, $"Could not create PDF from images: {ex.Plain()}", "Images to PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        };
        try { if (!await ShowToolAsync(dlg, null) || string.IsNullOrEmpty(imgPdfOutPath)) return; }
        finally
        {
            try { if (Directory.Exists(scans)) Directory.Delete(scans, recursive: true); }
            catch (Exception ex) { AppLogger.Warn("Convert", "Scanned pages stay until the app is closed", ex.Message); }
        }
        OpenPdfFile(imgPdfOutPath);
        _activeView.ShowToast($"Created a PDF with {Words.N(imgPdfCount, "page")}");
    }

    private async void ExportPagesAsImages_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("export_images");
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = Settled(_activeView)!;

        List<string>? exportedImages = null;
        string exportedFolder = string.Empty;
        var dlg = new ExportImagesDialog(eng.FileName, eng.PageCount, _activeView.CurrentPage) { Owner = this };
        dlg.ExecuteInDialogAsync = async (d, ctx) =>
        {
            if (d.SelectedPages.Count == 0) return false;
            var folderDlg = new OpenFolderDialog { Title = "Select Folder to Save Exported Page Images" };
            DialogPathMemory.ApplyOutputFolder(folderDlg, Path.GetDirectoryName(eng.FilePath));
            if (folderDlg.ShowDialog(ctx.Dialog) != true) return false;
            DialogPathMemory.RememberOutputFolder(folderDlg.FolderName);

            string outFolder = folderDlg.FolderName;
            List<int> pages = d.SelectedPages;
            bool asJpeg = string.Equals(d.Format, "jpg", StringComparison.OrdinalIgnoreCase);
            int dpi = d.Dpi;
            string baseName = Path.GetFileNameWithoutExtension(eng.FileName);
            byte[] raw = eng.RawBytes;
            string? pwd = eng.OpenedPassword;
            try
            {
                exportedImages = await ctx.Shell.RunInDialogAsync($"Exporting {Words.N(pages.Count, "Page")} as {(asJpeg ? "JPG" : "PNG")}...", async (report, ct) =>
                {
                    var prog = new Progress<string>(msg => report(msg, null));
                    return await ImagePdfService.ExportPagesToImagesAsync(raw, pwd, pages, outFolder, baseName, dpi, asJpeg, 90, prog, ct);
                }, $"Rendering {Words.N(pages.Count, "page")} at {dpi} DPI...");
                exportedFolder = outFolder;
                return true;
            }
            catch (OperationCanceledException)
            {
                _activeView.ShowToast("Image export cancelled");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Convert", "ExportPagesAsImages failed", ex);
                MessageBox.Show(ctx.Dialog, $"Image export failed: {ex.Plain()}", "Export Images", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        };
        if (!await ShowToolAsync(dlg, eng) || exportedImages is null) return;
        if (MessageBox.Show(this, $"Saved {Words.N(exportedImages.Count, "image")} to:\n{exportedFolder}\n\nOpen the output folder now?", "Export Images Complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(exportedFolder);
                Outside.Start(psi);
            }
            catch (Exception ex) { AppLogger.Warn("Shell", "Could not open output file/folder", ex.Message); }
        }
    }

    private async void CaptureUiAudit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
#if INCLUDE_QA_TOOLS
            string outDir = await UiAuditCapture.RunInteractiveCaptureAsync(this);
            MessageBox.Show(this, $"Captured UI audit snapshots and report in:\n{outDir}\n\nReview '00_UI_AUDIT_ALL_SNAPSHOTS.pdf' and 'audit_report.txt'.", "UI Audit Capture Complete", MessageBoxButton.OK, MessageBoxImage.Information);
#else
            await Task.CompletedTask;
            MessageBox.Show(this, "UI Audit Capture tools are stripped from production release builds.", "Production Build", MessageBoxButton.OK, MessageBoxImage.Information);
#endif
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("UiAudit", "Interactive UI capture", ex);
        }
    }

    private void ComparePdfs_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = Settled(_activeView);
        if (eng is null) return;
        var others = _tabs.Select(t => t.Engine).Where(x => !ReferenceEquals(x, eng)).ToList();
        new PdfCompareDialog(eng, others) { Owner = this }.ShowDialog();
    }

    private void ReconcileDocuments_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("reconcile");
        PdfEngine? active = Settled(_activeView);
        var others = _tabs.Select(t => t.Engine).Where(x => !ReferenceEquals(x, active)).ToList();
        new ReconciliationDialog(active, others, (targetEng, pageIdx) =>
        {
            int tabIdx = _tabs.FindIndex(t => ReferenceEquals(t.Engine, targetEng));
            if (tabIdx >= 0)
            {
                ShowPages();
                if (ReferenceEquals(SplitView.Engine, targetEng))
                    SplitView.ScrollToPage(pageIdx + 1);
                else
                {
                    if (tabIdx != _activeTabIndex) ActivateTab(tabIdx, forcePrimary: true);
                    PrimaryView.ScrollToPage(pageIdx + 1);
                }
            }
        }) { Owner = this }.ShowDialog();
    }

    private async void DocumentInspector_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;
            PdfDocumentInspection info = await RunBusyTaskAsync("Inspecting PDF structure...", () => PdfFormService.InspectDocument(eng));
            var dlg = new PdfInspectorDialog(info) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ExtractImagesRequested)
            {
                var folderDlg = new OpenFolderDialog { Title = "Select Folder to Save Extracted Images" };
                if (folderDlg.ShowDialog(this) != true) return;
                string outFolder = folderDlg.FolderName;
                string stem = Path.GetFileNameWithoutExtension(eng.FileName);
                string? pwd = eng.OpenedPassword;
                int count = await RunBusyTaskAsync("Extracting embedded images...", () =>
                    PdfFormService.ExtractAllEmbeddedImages(eng.RawBytes, pwd, outFolder, stem));
                _activeView.ShowToast($"Extracted {Words.N(count, "image")} to {Path.GetFileName(outFolder)}");
            }
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("Inspector", "Document inspection", ex);
        }
    }

    private void WindowsIntegration_Click(object sender, RoutedEventArgs e)
        => new WindowsIntegrationDialog { Owner = this }.ShowDialog();

    private void NewWindow_Click(object sender, RoutedEventArgs e)
    {
        var win = new MainWindow();
        if (win.IsDarkTheme != _isDark) win.ToggleTheme();
        win.Show();
    }

    private void CommandPalette_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CommandPaletteDialog(BuildCommandPaletteEntries()) { Owner = this };
        if (dlg.ShowDialog() == true)
            dlg.SelectedEntry?.Execute();
    }

    private void AuditLog_Click(object sender, RoutedEventArgs e)
        => new AuditLogDialog { Owner = this }.ShowDialog();

    private void TabsScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TabsScroller.ScrollableWidth <= 0) return;
        e.Handled = true;
        TabsScroller.ScrollToHorizontalOffset(Math.Clamp(TabsScroller.HorizontalOffset - e.Delta * 0.4, 0, TabsScroller.ScrollableWidth));
    }

    private void ToolsSidebarScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ToolsSidebarScroll.ScrollableHeight <= 0.5) return;
        e.Handled = true;
        ToolsSidebarScroll.ScrollToVerticalOffset(Math.Clamp(ToolsSidebarScroll.VerticalOffset - e.Delta * 0.35, 0, ToolsSidebarScroll.ScrollableHeight));
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetSidebarVisible(!_activeView.SidebarVisible); }
    private void PrevPage_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.ScrollToPage(_activeView.CurrentPage - 1); }
    private void NextPage_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.ScrollToPage(_activeView.CurrentPage + 1); }
    private void Undo_Click(object sender, RoutedEventArgs e) => UndoOrRedo(isRedo: false);
    private void Redo_Click(object sender, RoutedEventArgs e) => UndoOrRedo(isRedo: true);
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is not null)
            SaveDocument(_activeView.Engine, FindTabForEngine(_activeView.Engine), saveAs: _defaultSaveAsCopy, promptSaveChoice: !_defaultSaveAsCopy);
    }
    private void ExtractPages_Click(object sender, RoutedEventArgs e) => RunUiAction("Extract", "Extract pages", () => ExtractPagesFromViewAsync(_activeView, _activeView.CurrentPage));
    private void InsertPages_Click(object sender, RoutedEventArgs e) => RunUiAction("InsertPages", "Insert pages", () => InsertPagesIntoViewAsync(_activeView, _activeView.CurrentPage));
    private void ZoomIn_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetZoom(_activeView.Zoom * 1.15); }
    private void ZoomOut_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetZoom(_activeView.Zoom / 1.15); }
    private void FitWidth_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.FitWidth(); }
    private void FitPage_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.FitPage(); }
    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _rotateVisualAngle = (_rotateVisualAngle + 90) % 360;
        if (RotateIconRot is not null) MotionEffects.AnimateRotate(RotateIconRot, _rotateVisualAngle);
        _activeView.RotateClockwise();
    }
    private void Search_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.OpenSearchBar(); }
    private void Print_Click(object sender, RoutedEventArgs e) { ToolUsageStore.Record("print"); _activeView.PrintDocument(); }
    private void Highlight_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.HighlightSelection(Color.FromRgb(255, 232, 68)); }

    private void MarkupBar_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is null) { MarkupBarToggle.IsChecked = false; return; }
        ShowPages();
        _activeView.SetMarkupBarVisible(!_activeView.MarkupBarOpen);
    }

    private void CommentsSidebar_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is null) { CommentsBarToggle.IsChecked = false; return; }
        ShowPages();
        bool openComments = !_activeView.CommentsSidebarOpen;
        if (openComments && _toolsSidebarVisible) SetToolsSidebarVisible(false, refitAfter: false);
        if (openComments && _aiSidebarVisible) SetAiSidebarVisible(false, refitAfter: false);
        _activeView.SetCommentsSidebarVisible(openComments);
    }

    private void NoteMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.AddNote ? PdfToolMode.Select : PdfToolMode.AddNote);
    }

    private void InsertImage_Click(object sender, RoutedEventArgs e) => InsertImageIntoView(_activeView);

    private void InsertImageIntoView(PdfViewControl view)
    {
        if (view.Engine is null) return;
        var libDlg = new SavedImageLibraryDialog { Owner = this };
        if (libDlg.ShowDialog() != true || libDlg.Action == SavedImageLibraryAction.Cancel)
            return;

        if (libDlg.Action == SavedImageLibraryAction.PlaceSaved && libDlg.SelectedBitmap is not null)
        {
            ShowPages();
            view.StartInteractiveImagePlacement(libDlg.SelectedBitmap, libDlg.SelectedName, originalSource: libDlg.SelectedBitmap, editConfig: null);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Select Image to Insert into PDF",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var rawBmp = PdfOperations.LoadImageFromFile(dlg.FileName);
            string fileName = Path.GetFileName(dlg.FileName);
            var studio = new ImageEditorDialog(rawBmp, fileName) { Owner = this };
            if (studio.ShowDialog() != true || studio.ResultImage is null) return;

            ShowPages();
            view.StartInteractiveImagePlacement(studio.ResultImage, fileName, originalSource: rawBmp, editConfig: studio.ResultConfig);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", $"Failed to import image '{dlg.FileName}'", ex);
            MessageBox.Show(this, $"Could not load image: {ex.Plain()}", "Insert Image", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StampMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        if (_activeView.ToolMode == PdfToolMode.AddStamp)
        {
            _activeView.SetToolMode(PdfToolMode.Select);
            return;
        }
        var dlg = new StampPickerDialog(_activeView.ActiveStamp) { Owner = this };
        if (dlg.ShowDialog() == true)
            _activeView.SetToolMode(PdfToolMode.AddStamp, dlg.ResultStamp);
    }
}
