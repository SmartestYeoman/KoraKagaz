using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wpf.Ui.Controls;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using Image = System.Windows.Controls.Image;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using Slider = System.Windows.Controls.Slider;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public enum CompressPreset { Lossless, Balanced150Dpi, Smallest110Dpi, TargetSizeMb }

// ===========================================================================
// Screen 5: Compress PDF (1040x600 Split Inspector + Draggable Vermilion Curtain)
// ===========================================================================
public sealed class CompressDialog : FluentWindow
{
    private readonly PdfEngine? _engine;
    private readonly long _fileBytes;
    private int _previewPageIndex;
    private string _viewMode = "side"; // side | curtain | zoom
    private bool _draggingCurtain;
    private bool _panningCurtain;
    private Point _panStartPt;
    private double _panStartX;
    private double _panStartY;
    private double _curtainRatio = 0.50;
    private double _curtainZoom = 1.0;
    private readonly ScaleTransform _curtainScale = new(1.0, 1.0);
    private readonly TranslateTransform _curtainPan = new(0.0, 0.0);
    private readonly Dictionary<string, CachedPresetPreview> _presetCache = new(StringComparer.Ordinal);
    private CompressionPreview? _lastPreview;
    private CancellationTokenSource? _previewCts;
    private bool _isClosed;

    private sealed record CachedPresetPreview(
        byte[]? CompressedBytes,
        long EstimatedTotalBytes,
        string Summary,
        string CompressedCaption,
        bool IsExactResult);

    private readonly RadioButton _rbLossless = new() { GroupName = "CompModeV3" };
    private readonly RadioButton _rbBalanced = new() { GroupName = "CompModeV3", IsChecked = true };
    private readonly RadioButton _rbSmallest = new() { GroupName = "CompModeV3" };
    private readonly RadioButton _rbTarget = new() { GroupName = "CompModeV3" };
    private readonly TextBox _targetMbBox;
    private readonly StackPanel _targetBox;

    private readonly TextBlock _estSizeText;
    private readonly TextBlock _estNoteText;
    private readonly Border _estPctChipHost;
    private readonly TextBlock? _pageLabel;
    private readonly ToggleButton? _btnSide;
    private readonly ToggleButton? _btnCurtain;
    private readonly ToggleButton? _btnZoom;
    private readonly Grid? _sideBySideGrid;
    private readonly Border? _curtainPane;
    private readonly Image? _origImg;
    private readonly Image? _compImg;
    private readonly TextBlock? _origCap;
    private readonly TextBlock? _compCap;
    private readonly Image? _curtainOrigImg;
    private readonly Image? _curtainCompImg;
    private readonly RectangleGeometry? _curtainClip;
    private readonly Border? _curtainLine;
    private readonly Border? _curtainKnob;
    private readonly TextBlock? _curtainCapRight;
    private readonly TextBlock? _curtainZoomLabel;
    private readonly Action? _refreshCurtainLayout;

    public CompressPreset SelectedPreset { get; private set; } = CompressPreset.Balanced150Dpi;
    public double TargetSizeMb { get; private set; } = 2.0;
    internal Func<CompressDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public CompressDialog(string fileName, long fileBytes, PdfEngine? engine = null, int previewPageIndex = 0)
    {
        _engine = engine;
        _fileBytes = fileBytes;
        _previewPageIndex = engine is not null ? Math.Clamp(previewPageIndex, 0, Math.Max(0, engine.PageCount - 1)) : 0;

        var shell = DialogChrome.CreateStudioShell(
            this,
            "Compress PDF",
            width: engine is not null ? 1040 : 520,
            height: engine is not null ? 600 : null,
            resizable: engine is not null,
            minWidth: engine is not null ? 860 : null,
            minHeight: engine is not null ? 520 : null,
            iconKey: "compress");

        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var modeStack = new StackPanel();
        modeStack.Children.Add(DialogChrome.Eyebrow("How much", 0, 8));

        double suggestedMb = fileBytes > 5L * 1024 * 1024 ? 5.0 : 2.0;
        FontFamily? mf = Application.Current?.TryFindResource("AtelierMonoFont") as FontFamily;
        _targetMbBox = new TextBox { Text = suggestedMb.ToString("0.0", CultureInfo.InvariantCulture), Width = 72, Height = 26, FontSize = 11.5, Padding = new Thickness(7, 2, 7, 2) };
        if (mf is not null) _targetMbBox.FontFamily = mf;

        var targetPills = DialogChrome.PresetPillGrid(
        [
            ("1 MB", () => SetTargetMb(1), false),
            ("2 MB", () => SetTargetMb(2), true),
            ("5 MB", () => SetTargetMb(5), false),
            ("10 MB", () => SetTargetMb(10), false),
            ("20 MB", () => SetTargetMb(20), false)
        ]);
        targetPills.Margin = new Thickness(0, 0, 0, 6);

        var customRow = new StackPanel { Orientation = Orientation.Horizontal };
        customRow.Children.Add(_targetMbBox);
        var customLbl = new TextBlock { Text = "MB, your own limit", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        customLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        customRow.Children.Add(customLbl);

        _targetBox = new StackPanel { Visibility = Visibility.Collapsed };
        _targetBox.Children.Add(targetPills);
        _targetBox.Children.Add(customRow);

        modeStack.Children.Add(DialogChrome.OptionTile(_rbLossless, "Lossless", "Looks exactly the same"));
        modeStack.Children.Add(DialogChrome.OptionTile(_rbBalanced, "Recommended", "Text stays sharp, pictures get smaller"));
        modeStack.Children.Add(DialogChrome.OptionTile(_rbSmallest, "Smallest", "For strict upload limits, pictures lose detail"));
        modeStack.Children.Add(DialogChrome.OptionTile(_rbTarget, "Under a size limit", "Best quality that fits", extraContent: _targetBox, bottomMargin: 0));

        void SyncTargetVis()
        {
            _targetBox.Visibility = _rbTarget.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            TriggerPreviewRefresh();
        }
        _rbLossless.Checked += (_, _) => SyncTargetVis();
        _rbBalanced.Checked += (_, _) => SyncTargetVis();
        _rbSmallest.Checked += (_, _) => SyncTargetVis();
        _rbTarget.Checked += (_, _) => SyncTargetVis();
        _targetMbBox.NumberOnly(0.1, 2000, counts: () => _rbTarget.IsChecked == true);
        _targetMbBox.TextChanged += (_, _) => { if (_rbTarget.IsChecked == true) TriggerPreviewRefresh(debounceMs: 320); };

        var leftScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = modeStack };
        Grid.SetRow(leftScroll, 0);
        leftGrid.Children.Add(leftScroll);

        _estPctChipHost = new Border { Child = DialogChrome.Chip("Estimating...", "muted", mono: true) };
        var metricCard = DialogChrome.MetricStrip(
            "Estimated Output",
            "Calculating...",
            out _estSizeText,
            out _estNoteText,
            out _,
            rightChip: _estPctChipHost,
            initialDetail: "Vector text & /SMask transparency intact");
        metricCard.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(metricCard, 1);
        leftGrid.Children.Add(metricCard);

        if (_engine is not null)
        {
            var panes = DialogChrome.CreateSplitInspector(leftWidth: 345);
            panes.LeftPane.Child = leftGrid;
            shell.Workspace.Children.Add(panes.Root);

            var rightDock = new DockPanel();

            // Top Preview Header Bar
            var topBar = new DockPanel();
            Style? segStyle = Application.Current?.TryFindResource("AtelierSegBtn") as Style;
            _btnSide = new ToggleButton { Content = "Full Page", IsChecked = true, Padding = new Thickness(9, 4, 9, 4), ToolTip = "The whole page, before and after" };
            _btnCurtain = new ToggleButton { Content = "Before / After", IsChecked = false, Padding = new Thickness(9, 4, 9, 4), ToolTip = "Drag the line to compare" };
            _btnZoom = new ToggleButton { Content = "Zoom Detail", IsChecked = false, Padding = new Thickness(9, 4, 9, 4), ToolTip = "A small part, enlarged" };
            if (segStyle is not null) { _btnSide.Style = segStyle; _btnCurtain.Style = segStyle; _btnZoom.Style = segStyle; }
            _btnSide.Click += (_, _) => SetViewMode("side");
            _btnCurtain.Click += (_, _) => SetViewMode("curtain");
            _btnZoom.Click += (_, _) => SetViewMode("zoom");

            var segStack = new StackPanel { Orientation = Orientation.Horizontal };
            segStack.Children.Add(_btnSide); segStack.Children.Add(_btnCurtain); segStack.Children.Add(_btnZoom);
            var segHost = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(2), Child = segStack };
            segHost.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
            segHost.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            DockPanel.SetDock(segHost, Dock.Right);
            topBar.Children.Add(segHost);

            var pgLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _pageLabel = new TextBlock { Text = $"Live Preview · Page {_previewPageIndex + 1} / {_engine.PageCount}", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            if (mf is not null) _pageLabel.FontFamily = mf;
            _pageLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            pgLeft.Children.Add(_pageLabel);
            if (_engine.PageCount > 1)
            {
                var prevBtn = DialogChrome.SmallButton("Prev", (_, _) => StepPage(-1));
                prevBtn.Margin = new Thickness(0, 0, 4, 0);
                var nextBtn = DialogChrome.SmallButton("Next", (_, _) => StepPage(1));
                pgLeft.Children.Add(prevBtn); pgLeft.Children.Add(nextBtn);
            }
            topBar.Children.Add(pgLeft);

            var topBarBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 9, 14, 9), Child = topBar };
            topBarBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            DockPanel.SetDock(topBarBd, Dock.Top);
            rightDock.Children.Add(topBarBd);

            // Stage: Side-by-Side OR Draggable Vermilion Split Curtain
            _origImg = new Image { Stretch = Stretch.Uniform };
            _compImg = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_origImg, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(_compImg, BitmapScalingMode.HighQuality);

            Border MakePrevPane(string title, Image img, out TextBlock rightCap)
            {
                var g = new Grid();
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                var capDock = new DockPanel();
                rightCap = new TextBlock { Text = "", FontSize = 11, FontWeight = FontWeights.SemiBold };
                if (mf is not null) rightCap.FontFamily = mf;
                rightCap.SetResourceReference(TextBlock.ForegroundProperty, title == "Original" ? "KoraKagazInk2Brush" : "KoraKagazSuccessBrush");
                rightCap.TextAlignment = TextAlignment.Right;
                rightCap.TextWrapping = TextWrapping.Wrap;

                var lt = new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeights.SemiBold };
                lt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
                lt.Margin = new Thickness(0, 0, 10, 0);
                DockPanel.SetDock(lt, Dock.Left);
                capDock.Children.Add(lt);
                capDock.Children.Add(rightCap);

                var capBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 6, 10, 6), Child = capDock };
                capBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                Grid.SetRow(capBd, 0); g.Children.Add(capBd);

                var well = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(0, 0, 7, 7), ClipToBounds = true, Child = img };
                well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
                Grid.SetRow(well, 1); g.Children.Add(well);

                var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true, Child = g };
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                return card;
            }

            _sideBySideGrid = new Grid();
            _sideBySideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _sideBySideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            _sideBySideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var cLeft = MakePrevPane("Original", _origImg, out _origCap);
            var cRight = MakePrevPane("Compressed", _compImg, out _compCap);
            Grid.SetColumn(cLeft, 0); Grid.SetColumn(cRight, 2);
            _sideBySideGrid.Children.Add(cLeft); _sideBySideGrid.Children.Add(cRight);

            // Draggable Swiss Vermilion Split Curtain Pane with Synchronized Zoom (100% - 400%) & Pan
            var sharedTransform = new TransformGroup();
            sharedTransform.Children.Add(_curtainScale);
            sharedTransform.Children.Add(_curtainPan);

            _curtainOrigImg = new Image
            {
                Stretch = Stretch.Uniform,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = sharedTransform
            };
            _curtainCompImg = new Image
            {
                Stretch = Stretch.Uniform,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = sharedTransform
            };
            RenderOptions.SetBitmapScalingMode(_curtainOrigImg, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(_curtainCompImg, BitmapScalingMode.HighQuality);

            _curtainClip = new RectangleGeometry(new Rect(0, 0, 200, 400));
            var compClipHost = new Grid { Clip = _curtainClip, IsHitTestVisible = false };
            compClipHost.Children.Add(_curtainCompImg);

            _curtainLine = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
            _curtainLine.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentBrush");
            _curtainKnob = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.SizeWE,
                Child = new TextBlock { Text = "⇄", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            _curtainKnob.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentBrush");

            Border MakeCornerTag(string text, HorizontalAlignment align, bool accent)
            {
                var t = new TextBlock { Text = text, FontSize = 9.5, FontWeight = FontWeights.Bold };
                t.SetResourceReference(TextBlock.ForegroundProperty, accent ? "KoraKagazSuccessBrush" : "KoraKagazInk2Brush");
                var bd = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(8),
                    HorizontalAlignment = align,
                    VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false,
                    Opacity = 0.92,
                    Child = t
                };
                bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
                bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                return bd;
            }

            var cGrid = new Grid { ClipToBounds = true, Cursor = Cursors.SizeWE, Background = Brushes.Transparent };
            cGrid.Children.Add(_curtainOrigImg);
            cGrid.Children.Add(compClipHost);
            cGrid.Children.Add(MakeCornerTag("ORIGINAL", HorizontalAlignment.Left, accent: false));
            cGrid.Children.Add(MakeCornerTag("COMPRESSED", HorizontalAlignment.Right, accent: true));
            cGrid.Children.Add(_curtainLine);
            cGrid.Children.Add(_curtainKnob);

            void ClampCurtainPan()
            {
                double w = cGrid.ActualWidth, h = cGrid.ActualHeight;
                if (w <= 4 || h <= 4 || _curtainZoom <= 1.01)
                {
                    _curtainPan.X = 0;
                    _curtainPan.Y = 0;
                    return;
                }
                double maxX = Math.Max(0, (w * (_curtainZoom - 1.0)) * 0.55);
                double maxY = Math.Max(0, (h * (_curtainZoom - 1.0)) * 0.55);
                _curtainPan.X = Math.Clamp(_curtainPan.X, -maxX, maxX);
                _curtainPan.Y = Math.Clamp(_curtainPan.Y, -maxY, maxY);
            }

            void UpdateCurtain()
            {
                double w = cGrid.ActualWidth, h = cGrid.ActualHeight;
                if (w <= 4 || h <= 4) return;
                double x = Math.Clamp(_curtainRatio, 0.05, 0.95) * w;
                _curtainClip.Rect = new Rect(x, 0, Math.Max(0, w - x), h);
                _curtainLine.Margin = new Thickness(x - 1, 0, 0, 0);
                _curtainKnob.Margin = new Thickness(x - 13, 0, 0, 0);
                ClampCurtainPan();
            }
            _refreshCurtainLayout = UpdateCurtain;

            void SetCurtainZoom(double newZoom, Point? anchorInGrid = null)
            {
                double clamped = Math.Clamp(newZoom, 1.0, 4.0);
                double oldZoom = _curtainZoom;
                if (Math.Abs(clamped - oldZoom) < 0.001) return;

                if (anchorInGrid is Point pt && cGrid.ActualWidth > 4 && cGrid.ActualHeight > 4 && clamped > 1.01)
                {
                    double cx = cGrid.ActualWidth * 0.5;
                    double cy = cGrid.ActualHeight * 0.5;
                    double ratio = clamped / oldZoom;
                    _curtainPan.X = (pt.X - cx) * (1.0 - ratio) + _curtainPan.X * ratio;
                    _curtainPan.Y = (pt.Y - cy) * (1.0 - ratio) + _curtainPan.Y * ratio;
                }
                else if (clamped <= 1.01)
                {
                    _curtainPan.X = 0;
                    _curtainPan.Y = 0;
                }

                _curtainZoom = clamped;
                _curtainScale.ScaleX = clamped;
                _curtainScale.ScaleY = clamped;
                BitmapScalingMode mode = clamped >= 1.95 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
                RenderOptions.SetBitmapScalingMode(_curtainOrigImg, mode);
                RenderOptions.SetBitmapScalingMode(_curtainCompImg, mode);
                if (_curtainZoomLabel is not null) _curtainZoomLabel.Text = $"{Math.Round(clamped * 100):0}%";
                UpdateCurtain();
            }

            cGrid.SizeChanged += (_, _) => UpdateCurtain();
            cGrid.PreviewMouseWheel += (_, ev) =>
            {
                ev.Handled = true;
                double factor = ev.Delta > 0 ? 1.25 : 0.80;
                SetCurtainZoom(_curtainZoom * factor, ev.GetPosition(cGrid));
            };
            cGrid.MouseDown += (_, ev) =>
            {
                if (ev.ChangedButton == MouseButton.Middle && _curtainZoom > 1.01)
                {
                    _panningCurtain = true;
                    _panStartPt = ev.GetPosition(cGrid);
                    _panStartX = _curtainPan.X;
                    _panStartY = _curtainPan.Y;
                    cGrid.Cursor = Cursors.ScrollAll;
                    cGrid.CaptureMouse();
                    ev.Handled = true;
                }
            };
            cGrid.MouseUp += (_, ev) =>
            {
                if (ev.ChangedButton == MouseButton.Middle && _panningCurtain)
                {
                    _panningCurtain = false;
                    if (cGrid.IsMouseCaptured) cGrid.ReleaseMouseCapture();
                    cGrid.Cursor = Cursors.SizeWE;
                    ev.Handled = true;
                }
            };
            cGrid.MouseLeftButtonDown += (_, ev) =>
            {
                if (cGrid.ActualWidth <= 4) return;
                Point pt = ev.GetPosition(cGrid);
                double dividerX = Math.Clamp(_curtainRatio, 0.05, 0.95) * cGrid.ActualWidth;
                if (ev.ClickCount == 2)
                {
                    SetCurtainZoom(_curtainZoom > 1.05 ? 1.0 : 2.5, pt);
                    return;
                }

                // Near the divider (or at 100% Fit): drag divider; away from divider when zoomed: pan both aligned pages
                if (_curtainZoom <= 1.01 || Math.Abs(pt.X - dividerX) <= 22.0)
                {
                    _draggingCurtain = true;
                    _panningCurtain = false;
                    cGrid.Cursor = Cursors.SizeWE;
                    cGrid.CaptureMouse();
                    _curtainRatio = Math.Clamp(pt.X / cGrid.ActualWidth, 0.05, 0.95);
                    UpdateCurtain();
                }
                else
                {
                    _panningCurtain = true;
                    _draggingCurtain = false;
                    _panStartPt = pt;
                    _panStartX = _curtainPan.X;
                    _panStartY = _curtainPan.Y;
                    cGrid.Cursor = Cursors.ScrollAll;
                    cGrid.CaptureMouse();
                }
            };
            cGrid.MouseMove += (_, ev) =>
            {
                if (cGrid.ActualWidth <= 4) return;
                Point pt = ev.GetPosition(cGrid);
                if (_draggingCurtain)
                {
                    _curtainRatio = Math.Clamp(pt.X / cGrid.ActualWidth, 0.05, 0.95);
                    UpdateCurtain();
                }
                else if (_panningCurtain)
                {
                    _curtainPan.X = _panStartX + (pt.X - _panStartPt.X);
                    _curtainPan.Y = _panStartY + (pt.Y - _panStartPt.Y);
                    ClampCurtainPan();
                }
                else
                {
                    double dividerX = Math.Clamp(_curtainRatio, 0.05, 0.95) * cGrid.ActualWidth;
                    cGrid.Cursor = (_curtainZoom <= 1.01 || Math.Abs(pt.X - dividerX) <= 22.0) ? Cursors.SizeWE : Cursors.Hand;
                }
            };
            cGrid.MouseLeftButtonUp += (_, _) =>
            {
                _draggingCurtain = false;
                _panningCurtain = false;
                if (cGrid.IsMouseCaptured) cGrid.ReleaseMouseCapture();
            };

            var curOuterGrid = new Grid();
            curOuterGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            curOuterGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var curCapDock = new DockPanel();

            var curRightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _curtainCapRight = new TextBlock { Text = "", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            if (mf is not null) _curtainCapRight.FontFamily = mf;
            _curtainCapRight.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazSuccessBrush");
            curRightControls.Children.Add(_curtainCapRight);

            var zoomOutBtn = DialogChrome.SmallButton("−", (_, _) => SetCurtainZoom(_curtainZoom / 1.35)).OnlyWhen(() => _curtainZoom > 1.001);
            zoomOutBtn.ToolTip = "Zoom out";
            zoomOutBtn.Margin = new Thickness(0, 0, 3, 0);
            _curtainZoomLabel = new TextBlock { Text = "100%", FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Width = 38, TextAlignment = TextAlignment.Center };
            if (mf is not null) _curtainZoomLabel.FontFamily = mf;
            _curtainZoomLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            var zoomInBtn = DialogChrome.SmallButton("+", (_, _) => SetCurtainZoom(_curtainZoom * 1.35)).OnlyWhen(() => _curtainZoom < 3.999);
            zoomInBtn.ToolTip = "Zoom in";
            zoomInBtn.Margin = new Thickness(3, 0, 4, 0);
            var zoomFitBtn = DialogChrome.SmallButton("Fit", (_, _) => SetCurtainZoom(1.0)).OnlyWhen(() => _curtainZoom > 1.001);
            zoomFitBtn.ToolTip = "Show the whole page";

            curRightControls.Children.Add(zoomOutBtn);
            curRightControls.Children.Add(_curtainZoomLabel);
            curRightControls.Children.Add(zoomInBtn);
            curRightControls.Children.Add(zoomFitBtn);
            DockPanel.SetDock(curRightControls, Dock.Right);
            curCapDock.Children.Add(curRightControls);

            var curCapLeft = new TextBlock { Text = "Drag the line to compare · mouse wheel zooms", FontSize = 10.8, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            curCapLeft.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            curCapDock.Children.Add(curCapLeft);
            var curCapBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 5, 10, 5), Child = curCapDock };
            curCapBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            Grid.SetRow(curCapBd, 0); curOuterGrid.Children.Add(curCapBd);

            var curWell = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(0, 0, 7, 7), Child = cGrid };
            curWell.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
            Grid.SetRow(curWell, 1); curOuterGrid.Children.Add(curWell);

            _curtainPane = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true, Visibility = Visibility.Collapsed, Child = curOuterGrid };
            _curtainPane.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
            _curtainPane.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

            var stageGrid = new Grid { Margin = new Thickness(14, 12, 14, 12) };
            stageGrid.Children.Add(_sideBySideGrid);
            stageGrid.Children.Add(_curtainPane);
            rightDock.Children.Add(stageGrid);
            panes.RightPane.Child = rightDock;

            Loaded += (_, _) => TriggerPreviewRefresh();
            Closed += (_, _) => { _isClosed = true; _previewCts?.Cancel(); _previewCts?.Dispose(); _previewCts = null; _presetCache.Clear(); };
        }
        else
        {
            shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(leftGrid));
        }

        var fileLbl = new TextBlock
        {
            Text = $"{fileName} · {(fileBytes >= 1024 * 1024 ? $"{fileBytes / (1024.0 * 1024.0):0.00} MB" : $"{fileBytes / 1024.0:0.0} KB")}",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (mf is not null) fileLbl.FontFamily = mf;
        fileLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Compress PDF", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            SelectedPreset = GetPreset();
            if (SelectedPreset == CompressPreset.TargetSizeMb)
            {
                if (!Entries.TryNumber(_targetMbBox.Text, out double mb) || mb < 0.1 || mb > 2000)
                {
                    MessageBox.Show(this, "Enter a valid target size in MB (e.g., 2, 5, or 10).", "Target Size", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                TargetSizeMb = mb;
            }
            if (ExecuteInDialogAsync is not null)
            {
                _previewCts?.Cancel();
                try { await _activePreviewTask; } catch { /* The preview is superseded and logs its own failures. */ }
                bool done = await shell.Track(ExecuteInDialogAsync(this, new DialogChrome.InDialogTaskContext(this, shell)));
                if (done && IsLoaded) DialogResult = true;
            }
            else
            {
                DialogResult = true;
            }
        });
        shell.SetFooter([fileLbl], [cancelBtn, okBtn]);
    }

    private void SetTargetMb(double mb)
    {
        _rbTarget.IsChecked = true;
        _targetMbBox.Text = mb.ToString("0.0", CultureInfo.InvariantCulture);
        TriggerPreviewRefresh();
    }

    private CompressPreset GetPreset()
        => _rbLossless.IsChecked == true ? CompressPreset.Lossless
         : _rbSmallest.IsChecked == true ? CompressPreset.Smallest110Dpi
         : _rbTarget.IsChecked == true ? CompressPreset.TargetSizeMb
         : CompressPreset.Balanced150Dpi;

    private void SetViewMode(string mode)
    {
        _viewMode = mode;
        if (_btnSide is not null) _btnSide.IsChecked = mode == "side";
        if (_btnCurtain is not null) _btnCurtain.IsChecked = mode == "curtain";
        if (_btnZoom is not null) _btnZoom.IsChecked = mode == "zoom";
        if (_sideBySideGrid is not null) _sideBySideGrid.Visibility = mode == "curtain" ? Visibility.Collapsed : Visibility.Visible;
        if (_curtainPane is not null) _curtainPane.Visibility = mode == "curtain" ? Visibility.Visible : Visibility.Collapsed;
        ApplyPreviewImages();
        if (mode == "curtain")
            Dispatcher.BeginInvoke(() => _refreshCurtainLayout?.Invoke(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void StepPage(int delta)
    {
        if (_engine is null) return;
        _previewPageIndex = Math.Clamp(_previewPageIndex + delta, 0, Math.Max(0, _engine.PageCount - 1));
        if (_pageLabel is not null) _pageLabel.Text = $"Live Preview · Page {_previewPageIndex + 1} / {_engine.PageCount}";
        TriggerPreviewRefresh(debounceMs: 30);
    }

    private Task _activePreviewTask = Task.CompletedTask;

    internal Task WaitForPreviewAsync() => _activePreviewTask;

    private static string BuildCacheKey(CompressPreset preset, double targetMb)
        => preset == CompressPreset.TargetSizeMb ? $"Target:{targetMb:0.###}" : preset.ToString();

    private void SetCalculatingUiState(CompressPreset preset, double targetMb)
    {
        _estSizeText.Text = "Calculating...";
        _estPctChipHost.Child = DialogChrome.Chip("Calculating...", "muted", mono: true);
        _estNoteText.Text = preset == CompressPreset.TargetSizeMb
            ? $"Solving highest readable quality under {targetMb:0.##} MB..."
            : preset == CompressPreset.Lossless
                ? "Analyzing duplicate streams & lossless QPDF compaction..."
                : "Running document-aware optimization preview...";
        if (_compCap is not null) _compCap.Text = "Calculating...";
        if (_curtainCapRight is not null) _curtainCapRight.Text = "Calculating...";
        if (_compImg is not null) _compImg.Opacity = 0.45;
        if (_curtainCompImg is not null) _curtainCompImg.Opacity = 0.45;
    }

    private void TriggerPreviewRefresh(int debounceMs = 60)
        => AsyncSafe.FireAndForget(() => TriggerPreviewRefreshAsync(debounceMs), "Compress", "Live compression preview");

    private async Task TriggerPreviewRefreshAsync(int debounceMs = 60)
    {
        if (_engine is null || _isClosed) return;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        CompressPreset preset = GetPreset();
        double targetMb = Entries.TryNumber(_targetMbBox.Text, out double v) && v >= 0.1 ? v : 2.0;
        int pageIdx = _previewPageIndex;
        string cacheKey = BuildCacheKey(preset, targetMb);
        bool hasCache = _presetCache.TryGetValue(cacheKey, out CachedPresetPreview? cached);

        if (!hasCache)
            SetCalculatingUiState(preset, targetMb);
        else
        {
            if (_compCap is not null) _compCap.Text = "Rendering page...";
            if (_curtainCapRight is not null) _curtainCapRight.Text = "Rendering page...";
        }

        async Task RunAsync()
        {
            try
            {
                if (debounceMs > 0)
                    await Task.Delay(debounceMs, ct);

                CompressionPreview prev;
                if (hasCache && cached is not null)
                {
                    prev = await Task.Run(() => PdfOperations.RenderCompressionPreviewFromCachedBytes(
                        _engine, pageIdx, cached.CompressedBytes, cached.EstimatedTotalBytes,
                        cached.Summary, cached.CompressedCaption, cached.IsExactResult, ct), ct);
                }
                else
                {
                    prev = await Task.Run(() => PdfOperations.EstimateCompressionPreview(_engine, pageIdx, preset, targetMb, ct), ct);
                    if (!_isClosed && !ct.IsCancellationRequested && prev.IsExactResult)
                    {
                        _presetCache[cacheKey] = new CachedPresetPreview(
                            prev.CompressedPdfBytes,
                            prev.EstimatedTotalBytes,
                            prev.Summary,
                            prev.CompressedCaption,
                            prev.IsExactResult);
                    }
                }

                if (_isClosed || ct.IsCancellationRequested) return;
                _lastPreview = prev;

                double estMb = prev.EstimatedTotalBytes / (1024.0 * 1024.0);
                string prefix = prev.IsExactResult ? "" : "~";
                _estSizeText.Text = prev.EstimatedTotalBytes >= 1024 * 1024
                    ? $"{prefix}{estMb:0.00} MB"
                    : $"{prefix}{prev.EstimatedTotalBytes / 1024.0:0} KB";
                double savedPct = _fileBytes > 0 ? Math.Max(0, (1.0 - (double)prev.EstimatedTotalBytes / _fileBytes) * 100.0) : 0;
                _estPctChipHost.Child = null;
                _estNoteText.Text = savedPct >= 0.1 ? $"{savedPct:0.#}% smaller" : "Hardly smaller: this file is small already";
                ApplyPreviewImages();
            }
            catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
            catch (Exception ex) { AppLogger.Warn("Compress", "Live compression preview skipped", ex.Message); }
        }
        _activePreviewTask = RunAsync();
        await _activePreviewTask;
    }

    private void ApplyPreviewImages()
    {
        if (_lastPreview is null) return;
        bool zoom = _viewMode == "zoom";
        BitmapScalingMode scale = zoom ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
        if (_origImg is not null) { RenderOptions.SetBitmapScalingMode(_origImg, scale); _origImg.Source = zoom ? _lastPreview.OriginalLoupe : _lastPreview.OriginalFull; }
        if (_compImg is not null) { RenderOptions.SetBitmapScalingMode(_compImg, scale); _compImg.Opacity = 1.0; _compImg.Source = zoom ? _lastPreview.CompressedLoupe : _lastPreview.CompressedFull; }
        if (_origCap is not null) _origCap.Text = _lastPreview.OriginalCaption;
        if (_compCap is not null) _compCap.Text = _lastPreview.CompressedCaption;
        if (_curtainOrigImg is not null) _curtainOrigImg.Source = _lastPreview.OriginalFull;
        if (_curtainCompImg is not null) { _curtainCompImg.Opacity = 1.0; _curtainCompImg.Source = _lastPreview.CompressedFull; }
        if (_curtainCapRight is not null) _curtainCapRight.Text = _lastPreview.CompressedCaption;
        _refreshCurtainLayout?.Invoke();
    }
}

// ===========================================================================
// Screen 6A: Watermark Studio (1040x600 Split Inspector — Blueprint 1:1)
// ===========================================================================
public sealed class WatermarkDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly TextBox _textBox;
    private readonly ComboBox _rotCombo;
    private readonly ComboBox _colorCombo;
    private readonly Slider _opacitySlider;
    private readonly TextBlock _opLbl;
    private readonly TextBox _sizeBox;
    private readonly TextBox _rangeBox;

    public WatermarkOptions? ResultOptions { get; private set; }
    internal ResultPreview Preview { get; }
    internal void FillForTest(string text, string range, string size) => (_textBox.Text, _rangeBox.Text, _sizeBox.Text) = (text, range, size);

    public WatermarkDialog(PdfEngine engine, int currentPageIndex)
    {
        _engine = engine;
        int pIdx = Math.Clamp(currentPageIndex, 0, Math.Max(0, engine.PageCount - 1));

        var shell = DialogChrome.CreateStudioShell(this, "Watermark", 1040, 600, resizable: true, minWidth: 820, minHeight: 500, iconKey: "markup");
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 345);
        shell.Workspace.Children.Add(panes.Root);

        // Left Controls Rail
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Common texts", 0, 6));
        _textBox = new TextBox { Text = "CONFIDENTIAL", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };
        var presets = DialogChrome.PresetPillGrid(
        [
            ("CONFIDENTIAL", () => _textBox.Text = "CONFIDENTIAL", true),
            ("DRAFT", () => _textBox.Text = "DRAFT", false),
            ("COPY", () => _textBox.Text = "COPY", false),
            ("AUDIT USE ONLY", () => _textBox.Text = "AUDIT USE ONLY", false)
        ], columns: 2);
        presets.Margin = new Thickness(0, 0, 0, 12);
        sp.Children.Add(presets);

        sp.Children.Add(DialogChrome.FieldLabel("Watermark Text"));
        sp.Children.Add(_textBox);

        var pair1 = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        pair1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pair1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rCol = new StackPanel();
        rCol.Children.Add(DialogChrome.FieldLabel("Rotation (°)"));
        _rotCombo = new ComboBox { Height = 30, FontSize = 12 };
        _rotCombo.Items.Add("Diagonal (45°)");
        _rotCombo.Items.Add("Horizontal (0°)");
        _rotCombo.Items.Add("Diagonal (-45°)");
        _rotCombo.Items.Add("Vertical (-90°)");
        _rotCombo.SelectedIndex = 0;
        rCol.Children.Add(_rotCombo);
        Grid.SetColumn(rCol, 0);

        var cCol = new StackPanel();
        cCol.Children.Add(DialogChrome.FieldLabel("Colour"));
        _colorCombo = new ComboBox { Height = 30, FontSize = 12 };
        _colorCombo.Items.Add("Red");
        _colorCombo.Items.Add("Grey");
        _colorCombo.Items.Add("Blue");
        _colorCombo.Items.Add("Green");
        _colorCombo.SelectedIndex = 0;
        cCol.Children.Add(_colorCombo);
        Grid.SetColumn(cCol, 2);
        pair1.Children.Add(rCol); pair1.Children.Add(cCol);
        sp.Children.Add(pair1);

        _opLbl = DialogChrome.FieldLabel("Opacity (24%)");
        sp.Children.Add(_opLbl);
        _opacitySlider = new Slider { Minimum = 8, Maximum = 65, Value = 24, Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(_opacitySlider);

        var pair2 = new Grid();
        pair2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pair2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sCol = new StackPanel();
        sCol.Children.Add(DialogChrome.FieldLabel("Font Size (pt)"));
        _sizeBox = new TextBox { Text = "48", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        sCol.Children.Add(_sizeBox);
        Grid.SetColumn(sCol, 0);

        var pCol = new StackPanel();
        pCol.Children.Add(DialogChrome.FieldLabel("Page Range"));
        _rangeBox = new TextBox { Text = $"1-{engine.PageCount}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        DialogChrome.SayIfNoPages(_rangeBox, () => engine.PageCount);
        pCol.Children.Add(_rangeBox);
        Grid.SetColumn(pCol, 2);
        pair2.Children.Add(sCol); pair2.Children.Add(pCol);
        sp.Children.Add(pair2);

        Grid.SetRow(sp, 0);
        leftGrid.Children.Add(sp);

        panes.LeftPane.Child = leftGrid;

        // Right Live Preview Stage
        var rightDock = new DockPanel();
        var topDock = new DockPanel();
        PdfPageSize psz = engine.PageSizes[pIdx];
        var dimChip = DialogChrome.Chip($"{psz.WidthPt:0} × {psz.HeightPt:0} pt", "muted", mono: true);
        DockPanel.SetDock(dimChip, Dock.Right);
        topDock.Children.Add(dimChip);
        var prevLbl = new TextBlock { Text = $"Live Page Preview · Page {pIdx + 1} / {engine.PageCount}", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        prevLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        topDock.Children.Add(prevLbl);
        var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 9, 14, 9), Child = topDock };
        topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        DockPanel.SetDock(topBd, Dock.Top);
        rightDock.Children.Add(topBd);

        var pageImg = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(pageImg, BitmapScalingMode.HighQuality);
        var sheetCard = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            Child = pageImg
        };
        var well = new Border { Child = sheetCard };
        well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
        rightDock.Children.Add(well);
        panes.RightPane.Child = rightDock;

        ResultPreview preview = Preview = new ResultPreview(engine, pageImg);
        void UpdatePreview()
        {
            _opLbl.Text = $"Opacity ({Math.Round(_opacitySlider.Value)}%)";
            WatermarkOptions? options = ReadOptions(tell: false);
            bool chosen = options is not null && options.PageIndices.Contains(pIdx);
            prevLbl.Text = $"Page {pIdx + 1} of {engine.PageCount}" + (options is null ? " · an entry on the left is not valid" : chosen ? "" : " · not among the chosen pages");
            preview.Show(pIdx, chosen ? page => PdfOperations.AddWatermark(page, null, options! with { PageIndices = [0] }) : null);
        }
        _textBox.TextChanged += (_, _) => UpdatePreview();
        _rotCombo.SelectionChanged += (_, _) => UpdatePreview();
        _colorCombo.SelectionChanged += (_, _) => UpdatePreview();
        _opacitySlider.ValueChanged += (_, _) => UpdatePreview();
        _sizeBox.NumberOnly(12, 120);
        _sizeBox.TextChanged += (_, _) => UpdatePreview();
        _rangeBox.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        var footNote = new TextBlock { Text = "", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        footNote.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Apply Watermark", (_, _) =>
        {
            if (ReadOptions(tell: true) is not { } options) return;
            ResultOptions = options;
            DialogResult = true;
        });
        shell.SetFooter([footNote], [cancelBtn, okBtn]);
    }

    private WatermarkOptions? ReadOptions(bool tell)
    {
        WatermarkOptions? Wrong(string why, TextBox where)
        {
            if (!tell) return null;
            MessageBox.Show(this, why, "Watermark", MessageBoxButton.OK, MessageBoxImage.Warning);
            where.Focus();
            return null;
        }
        if (string.IsNullOrWhiteSpace(_textBox.Text))
        {
            return Wrong("Enter watermark text before applying.", _textBox);
        }
        if (PdfOperations.TryParsePageRanges(_rangeBox.Text, _engine.PageCount, out string reason) is not { } pages) return Wrong(reason, _rangeBox);
        if (!Entries.TryNumber(_sizeBox.Text, out double parsedSz) || parsedSz < 12 || parsedSz > 120)
        {
            return Wrong("Enter a watermark font size between 12 and 120 pt.", _sizeBox);
        }
        double angle = _rotCombo.SelectedIndex switch { 1 => 0.0, 2 => -45.0, 3 => 90.0, _ => 45.0 };
        return new WatermarkOptions(_textBox.Text.Trim(), pages, (float)parsedSz, angle, _opacitySlider.Value / 100.0, GetSelectedColor());
    }

    private Color GetSelectedColor() => _colorCombo.SelectedIndex switch
    {
        1 => Color.FromRgb(0x6B, 0x65, 0x5D),
        2 => Color.FromRgb(0x1E, 0x56, 0xA0),
        3 => Color.FromRgb(0x1E, 0x7E, 0x4E),
        _ => Color.FromRgb(0xB8, 0x23, 0x30)
    };
}

// ===========================================================================
// Screen 6B: Crop Margins Studio (1040x600 Split Inspector — Blueprint 1:1)
// ===========================================================================
public sealed class CropPagesDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _currentPageIndex;
    private readonly PdfPageSize _pageSize;
    private readonly TextBox _topBox, _botBox, _leftBox, _rightBox;
    private readonly RadioButton _rbAll = new() { GroupName = "CropScopeV3", IsChecked = true };
    private readonly RadioButton _rbCur = new() { GroupName = "CropScopeV3" };
    private readonly RadioButton _rbRange = new() { GroupName = "CropScopeV3" };
    private readonly TextBox _rangeBox;
    private readonly TextBlock _resPtText, _resInText;
    private readonly Border _dimChipHost;
    private readonly Border _cropFrame;

    public List<int> TargetPages { get; private set; } = [];
    public double TrimLeftPt { get; private set; }
    public double TrimTopPt { get; private set; }
    public double TrimRightPt { get; private set; }
    public double TrimBottomPt { get; private set; }
    public bool ResetCropRequested { get; private set; }

    public CropPagesDialog(PdfEngine engine, int currentPageIndex)
    {
        _engine = engine;
        _currentPageIndex = Math.Clamp(currentPageIndex, 0, Math.Max(0, engine.PageCount - 1));
        _pageSize = engine.PageSizes[_currentPageIndex];

        var shell = DialogChrome.CreateStudioShell(this, "Crop", 1040, 600, resizable: true, minWidth: 820, minHeight: 500, iconKey: "crop");
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 345);
        shell.Workspace.Children.Add(panes.Root);

        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Common margins", 0, 6));
        _topBox = MakeNumBox("18");
        _botBox = MakeNumBox("18");
        _leftBox = MakeNumBox("18");
        _rightBox = MakeNumBox("18");

        void ApplyAll(double pt)
        {
            string s = pt.ToString("0", CultureInfo.InvariantCulture);
            _topBox.Text = s; _botBox.Text = s; _leftBox.Text = s; _rightBox.Text = s;
        }
        var presetGrid = DialogChrome.PresetPillGrid(
        [
            ("0 pt", () => ApplyAll(0), false),
            ("0.25\"", () => ApplyAll(18), true),
            ("0.5\"", () => ApplyAll(36), false),
            ("0.75\"", () => ApplyAll(54), false)
        ]);
        presetGrid.Margin = new Thickness(0, 0, 0, 12);
        sp.Children.Add(presetGrid);

        sp.Children.Add(DialogChrome.Eyebrow("Margins (points)", 0, 6));
        var mGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        mGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        mGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel Field(string lbl, TextBox tb) { var st = new StackPanel(); st.Children.Add(DialogChrome.FieldLabel(lbl)); st.Children.Add(tb); return st; }
        var fT = Field("Top (pt)", _topBox); Grid.SetRow(fT, 0); Grid.SetColumn(fT, 0);
        var fB = Field("Bottom (pt)", _botBox); Grid.SetRow(fB, 0); Grid.SetColumn(fB, 2);
        var fL = Field("Left (pt)", _leftBox); Grid.SetRow(fL, 2); Grid.SetColumn(fL, 0);
        var fR = Field("Right (pt)", _rightBox); Grid.SetRow(fR, 2); Grid.SetColumn(fR, 2);
        mGrid.Children.Add(fT); mGrid.Children.Add(fB); mGrid.Children.Add(fL); mGrid.Children.Add(fR);
        sp.Children.Add(mGrid);

        sp.Children.Add(DialogChrome.Eyebrow("Pages", 0, 6));
        _rangeBox = new TextBox { Text = $"1-{engine.PageCount}", Height = 26, Padding = new Thickness(8, 2, 8, 2), FontSize = 11.5 };
        System.Windows.Automation.AutomationProperties.SetName(_rangeBox, "Pages to crop");
        DialogChrome.SayIfNoPages(_rangeBox, () => engine.PageCount);
        _rangeBox.GotFocus += (_, _) => _rbRange.IsChecked = true;
        sp.Children.Add(DialogChrome.OptionTile(_rbAll, $"All Pages (1–{engine.PageCount})", bottomMargin: 5));
        sp.Children.Add(DialogChrome.OptionTile(_rbCur, $"Current Page Only (Page {_currentPageIndex + 1})", bottomMargin: 5));
        sp.Children.Add(DialogChrome.OptionTile(_rbRange, "Custom Page Range", extraContent: _rangeBox, bottomMargin: 0));

        var fields = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = sp, Padding = new Thickness(0, 0, 10, 0) };
        leftGrid.Children.Add(fields);

        var metric = DialogChrome.MetricStrip("Page after cropping", $"{_pageSize.WidthPt:0} × {_pageSize.HeightPt:0} pt", out _resPtText, out _resInText, out _, initialDetail: "0 × 0 in");
        metric.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(metric, 1);
        leftGrid.Children.Add(metric);
        panes.LeftPane.Child = leftGrid;

        // Right Preview Stage
        var rightDock = new DockPanel();
        var topDock = new DockPanel();
        _dimChipHost = new Border();
        DockPanel.SetDock(_dimChipHost, Dock.Right);
        topDock.Children.Add(_dimChipHost);
        var prevLbl = new TextBlock { Text = $"Live Page Preview · Page {_currentPageIndex + 1} / {engine.PageCount}", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        prevLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        topDock.Children.Add(prevLbl);
        var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 9, 14, 9), Child = topDock };
        topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        DockPanel.SetDock(topBd, Dock.Top);
        rightDock.Children.Add(topBd);

        var pageImg = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(pageImg, BitmapScalingMode.HighQuality);
        try { pageImg.Source = engine.RenderThumbnail(_currentPageIndex, 640); }
        catch (Exception ex) { AppLogger.Warn("Crop", "Preview backdrop render failed", ex.Message); }

        _cropFrame = new Border
        {
            BorderThickness = new Thickness(2),
            IsHitTestVisible = false
        };
        _cropFrame.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");

        var sheetGrid = new Grid();
        sheetGrid.Children.Add(pageImg);
        sheetGrid.Children.Add(_cutAway);
        sheetGrid.Children.Add(_cropFrame);
        sheetGrid.SizeChanged += (_, _) => UpdateCropPreview(sheetGrid);

        var sheetCard = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            Child = sheetGrid
        };
        var well = new Border { Child = sheetCard };
        well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
        rightDock.Children.Add(well);
        panes.RightPane.Child = rightDock;

        foreach (TextBox tb in new[] { _topBox, _botBox, _leftBox, _rightBox })
            tb.TextChanged += (_, _) => UpdateCropPreview(sheetGrid);
        UpdateCropPreview(sheetGrid);

        bool TryResolveTargetPages(out List<int> pages)
        {
            if (_rbCur.IsChecked == true) { pages = [_currentPageIndex]; return true; }
            if (_rbRange.IsChecked == true)
            {
                pages = PdfOperations.ParsePageRanges(_rangeBox.Text, _engine.PageCount);
                if (pages.Count == 0)
                {
                    MessageBox.Show(this, $"Enter valid page numbers between 1 and {_engine.PageCount}.", "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
                    _rangeBox.Focus();
                    return false;
                }
                return true;
            }
            pages = Enumerable.Range(0, _engine.PageCount).ToList();
            return true;
        }

        static bool TryParseCropPt(string raw, out double val)
        {
            string s = raw.Trim();
            if (string.IsNullOrEmpty(s)) { val = 0; return true; }
            return Entries.TryNumber(s, out val) && val >= 0 && val <= 300;
        }

        var resetBtn = DialogChrome.SecondaryButton("Undo Cropping", (_, _) =>
        {
            if (!TryResolveTargetPages(out List<int> pages)) return;
            ResetCropRequested = true;
            TargetPages = pages;
            DialogResult = true;
        });
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Crop Pages", (_, _) =>
        {
            if (!TryParseCropPt(_topBox.Text, out double t) || !TryParseCropPt(_botBox.Text, out double b) ||
                !TryParseCropPt(_leftBox.Text, out double l) || !TryParseCropPt(_rightBox.Text, out double r))
            {
                MessageBox.Show(this, "Enter valid non-negative crop margins (0 to 300 pt).", "Invalid Margins", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!TryResolveTargetPages(out List<int> pages)) return;
            TrimTopPt = t;
            TrimBottomPt = b;
            TrimLeftPt = l;
            TrimRightPt = r;
            TargetPages = pages;
            DialogResult = true;
        });
        shell.SetFooter([resetBtn], [cancelBtn, okBtn]);
    }

    // What will be cut off lies in the shade
    private readonly System.Windows.Shapes.Path _cutAway = new() { Fill = new SolidColorBrush(Color.FromArgb(150, 20, 18, 16)), IsHitTestVisible = false };

    private static TextBox MakeNumBox(string initial)
    {
        var tb = new TextBox { Text = initial, Height = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) tb.FontFamily = mf;
        return tb.NumberOnly(0, 300, mayBeEmpty: true);
    }

    private static double ParsePt(string s)
        => Math.Clamp(Entries.Number(s, 0), 0, 300);

    private void UpdateCropPreview(Grid sheetGrid)
    {
        double t = ParsePt(_topBox.Text), b = ParsePt(_botBox.Text), l = ParsePt(_leftBox.Text), r = ParsePt(_rightBox.Text);
        double resW = Math.Max(72, _pageSize.WidthPt - l - r);
        double resH = Math.Max(72, _pageSize.HeightPt - t - b);
        _resPtText.Text = $"{resW:0} × {resH:0} pt";
        _resInText.Text = $"{resW / 72.0:0.00} × {resH / 72.0:0.00} in";
        _dimChipHost.Child = DialogChrome.Chip($"Result: {resW:0} × {resH:0} pt", "muted", mono: true);

        double w = sheetGrid.ActualWidth, h = sheetGrid.ActualHeight;
        if (w > 10 && h > 10 && _pageSize.WidthPt > 1 && _pageSize.HeightPt > 1)
        {
            double sx = w / _pageSize.WidthPt, sy = h / _pageSize.HeightPt;
            _cropFrame.Margin = new Thickness(
                Math.Min(w * 0.45, l * sx),
                Math.Min(h * 0.45, t * sy),
                Math.Min(w * 0.45, r * sx),
                Math.Min(h * 0.45, b * sy));
            Thickness m = _cropFrame.Margin;
            _cutAway.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, w, h)), new RectangleGeometry(new Rect(m.Left, m.Top, w - m.Left - m.Right, h - m.Top - m.Bottom)));
        }
    }
}
