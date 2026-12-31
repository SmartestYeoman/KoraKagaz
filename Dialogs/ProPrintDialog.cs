using System.Diagnostics;
using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;

namespace KoraKagaz;

// ===========================================================================
// Pro Print Studio — Fast Cached HiDPI Preview, Exact Fit-to-Window Auto-Scale,
// True-to-Life Orientation & Short/Long-Edge Direction, Print-Order Strip,
// Async Printer Discovery (+Add/Refresh/Properties), Booklet & Toner Saver
// ===========================================================================
public sealed class PrintPreviewDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _currentPage1Based;
    private readonly int _viewRotationSteps;

    // Fast per-dialog PDF page bitmap cache (eliminates PDFium lock stalls when toggling settings!)
    private readonly object _cacheLock = new();
    private readonly Dictionary<(int PageIdx, int Rot, bool Annots), BitmapSource> _pageCache = new();
    private readonly Queue<(int PageIdx, int Rot, bool Annots)> _pageCacheOrder = new();

    // Debounce & cancellation
    private readonly DispatcherTimer _debounceTimer;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _printerCts;
    private bool _isClosed;
    private bool _isExportingPdf;
    private Task _activePreviewTask = Task.CompletedTask;
    private bool _suppressRefresh = true;

    // Left Stage Controls
    private readonly TextBlock _stageBadgeText;
    private readonly ToggleButton _zoomFitBtn, _zoom150Btn, _zoom200Btn;
    private readonly ToggleButton _guidesToggle, _readingViewToggle;
    private readonly ScrollViewer _previewScroll;
    private readonly Image _previewImage;
    private readonly Button _prevSheetBtn, _nextSheetBtn;
    private readonly TextBlock _sheetLabel, _summaryText;

    // Right Panel 2-Tab Navigation
    private readonly ToggleButton _tabSetupBtn, _tabLayoutBtn;
    private readonly StackPanel _tabSetupPane, _tabLayoutPane;

    // Tab 1: Print Setup (All 95% essentials visible at a glance!)
    private readonly ComboBox _printerCombo;
    private readonly TextBlock _printerStatusText;
    private readonly Border _printerStatusDot;
    private readonly RadioButton _rbAll, _rbCurrent, _rbCustom;
    private readonly TextBox _customRangeBox;
    private readonly ComboBox _subsetCombo;
    private readonly CheckBox _chkReverse;
    private readonly TextBox _copiesBox;
    private readonly CheckBox _chkCollate;
    private readonly ComboBox _paperCombo;
    private readonly ToggleButton _orientAutoBtn, _orientPortBtn, _orientLandBtn;
    private readonly ToggleButton _dupSimplexBtn, _dupLongBtn, _dupShortBtn;
    private readonly CheckBox _chkManualDuplex;
    private readonly ToggleButton _colFullBtn, _colBwBtn, _colTonerBtn;

    // Tab 2: Layout & Finishing (Pro Imposition, Scaling, Gutter & Marks)
    private readonly ComboBox _layoutModeCombo, _nupCountCombo, _nupOrderCombo, _scalingCombo, _gutterEdgeCombo;
    private readonly CheckBox _chkBorders, _chkAnnotations, _chkCropMarks, _chkPrintFooter;
    private readonly Slider _customScaleSlider, _gutterSlider;
    private readonly TextBlock _customScaleVal, _gutterVal;
    private readonly StackPanel _nupSettingsBox, _customScaleBox;

    // State
    private int _orientationIdx; // 0=Auto, 1=Portrait, 2=Landscape
    private int _duplexMode;     // 0=Simplex, 1=LongEdge, 2=ShortEdge
    private int _colorModeIdx;   // 0=Color, 1=Grayscale, 2=TonerSaver
    private double _previewZoom = 1.0;
    private int _currentPhysicalSheet;
    private int _totalPhysicalSheets = 1;

    public PrintJobOptions? ResultOptions { get; private set; }
    public string? SelectedPrinterName { get; private set; }
    public bool UseSystemPrintDialog { get; private set; }

    public PrintPreviewDialog(PdfEngine engine, int currentPage1Based, int viewRotationSteps = 0, int initialDuplexMode = 0)
    {
        _engine = engine;
        _currentPage1Based = Math.Clamp(currentPage1Based, 1, Math.Max(1, engine.PageCount));
        _viewRotationSteps = viewRotationSteps;
        _duplexMode = Math.Clamp(initialDuplexMode, 0, 2);

        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _debounceTimer.Tick += (_, _) => { _debounceTimer.Stop(); TriggerPreviewRefreshImmediate(); };

        Style? segStyle = TryFindResource("ProPrintCardToggle") as Style;

        Grid body = DialogChrome.CreateShell(this, $"Print — {engine.FileName}", 1060, 680, resizable: true, iconKey: "print");
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var mainGrid = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(416) });

        // ===================================================================
        // LEFT STAGE: Auto-Fitting Crisp HiDPI Print & Direction Visualizer
        // ===================================================================
        var previewCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10)
        };
        previewCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        previewCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var prevGrid = new Grid();
        prevGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        prevGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        prevGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        prevGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Stage Top Bar
        var stageBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var stageRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        ToggleButton MakeStageToggle(string txt, string tip, bool isChecked = false)
        {
            var tb = new ToggleButton
            {
                Content = txt,
                ToolTip = tip,
                IsChecked = isChecked,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(3, 0, 0, 0),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };
            if (segStyle is not null) tb.Style = segStyle;
            return tb;
        }

        _zoomFitBtn = MakeStageToggle("Fit", "Fit sheet automatically to the preview window", true);
        _zoom150Btn = MakeStageToggle("150%", "Zoom preview to 150%");
        _zoom200Btn = MakeStageToggle("200%", "Zoom preview to 200%");
        _guidesToggle = MakeStageToggle("Guides", "Shows the margin of the printer and the space for binding", true);
        _readingViewToggle = MakeStageToggle("Turn Back Side", "Shows the back side upright here. The print stays as it is.", false);

        stageRight.Children.Add(_zoomFitBtn);
        stageRight.Children.Add(_zoom150Btn);
        stageRight.Children.Add(_zoom200Btn);
        stageRight.Children.Add(_guidesToggle);
        stageRight.Children.Add(_readingViewToggle);
        DockPanel.SetDock(stageRight, Dock.Right);

        _stageBadgeText = new TextBlock
        {
            Text = "A4 • One-Sided",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.85,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        stageBar.Children.Add(stageRight);
        stageBar.Children.Add(_stageBadgeText);
        Grid.SetRow(stageBar, 0);
        prevGrid.Children.Add(stageBar);

        // Preview Viewport (Disabled scrollbars in Fit mode -> 100% exact Fit-to-Window!)
        var stageFrame = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        stageFrame.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
        stageFrame.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        _previewScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(6)
        };
        _previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_previewImage, BitmapScalingMode.HighQuality);
        _previewScroll.Content = _previewImage;
        HorizontalWheelHook.Attach(this, () => _previewScroll);
        stageFrame.Child = _previewScroll;
        Grid.SetRow(stageFrame, 1);
        prevGrid.Children.Add(stageFrame);

        // Sheet Prev / Next Navigation
        var navRow = new DockPanel { Margin = new Thickness(0, 4, 0, 3) };
        _prevSheetBtn = new Button { Content = "Prev Sheet", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        _nextSheetBtn = new Button { Content = "Next Sheet", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        DockPanel.SetDock(_prevSheetBtn, Dock.Left);
        DockPanel.SetDock(_nextSheetBtn, Dock.Right);
        _sheetLabel = new TextBlock
        {
            Text = "Sheet 1 / 1",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        navRow.Children.Add(_prevSheetBtn);
        navRow.Children.Add(_nextSheetBtn);
        navRow.Children.Add(_sheetLabel);
        Grid.SetRow(navRow, 2);
        prevGrid.Children.Add(navRow);

        _summaryText = new TextBlock
        {
            Text = "Preparing the preview...",
            FontSize = 11.5,
            Opacity = 0.78,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetRow(_summaryText, 3);
        prevGrid.Children.Add(_summaryText);

        previewCard.Child = prevGrid;
        Grid.SetColumn(previewCard, 0);
        mainGrid.Children.Add(previewCard);

        // ===================================================================
        // RIGHT PANEL: Clean 2-Tab Pro Controls (Print Setup | Layout & Finishing)
        // ===================================================================
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var tabStrip = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        tabStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        tabStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        ToggleButton MakeSegBtn(string label, bool active, string? tip = null)
        {
            var tb = new ToggleButton
            {
                Content = label,
                ToolTip = tip,
                IsChecked = active,
                Padding = new Thickness(8, 6, 8, 6),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (segStyle is not null) tb.Style = segStyle;
            return tb;
        }

        _tabSetupBtn = MakeSegBtn("Printer and Pages", true);
        _tabLayoutBtn = MakeSegBtn("Layout", false);
        Grid.SetColumn(_tabSetupBtn, 0);
        Grid.SetColumn(_tabLayoutBtn, 2);
        tabStrip.Children.Add(_tabSetupBtn);
        tabStrip.Children.Add(_tabLayoutBtn);
        Grid.SetRow(tabStrip, 0);
        rightGrid.Children.Add(tabStrip);

        var tabHostScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var tabHostGrid = new Grid { Margin = new Thickness(0, 0, 12, 0) };

        StackPanel MakeField(string lbl, UIElement ctrl, double bottomMargin = 6)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, bottomMargin) };
            sp.Children.Add(new TextBlock { Text = lbl, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.85, Margin = new Thickness(0, 0, 0, 3) });
            sp.Children.Add(ctrl);
            return sp;
        }

        // --- TAB 1: PRINT SETUP ---
        _tabSetupPane = new StackPanel();

        // Destination Printer + Live Status + Add/Refresh/Properties
        var prHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _printerStatusDot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        _printerStatusText = new TextBlock { Text = "Checking...", FontSize = 11, Opacity = 0.80, VerticalAlignment = VerticalAlignment.Center };
        statusRow.Children.Add(_printerStatusDot);
        statusRow.Children.Add(_printerStatusText);
        DockPanel.SetDock(statusRow, Dock.Right);
        prHdr.Children.Add(statusRow);
        prHdr.Children.Add(new TextBlock { Text = "Printer", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        _tabSetupPane.Children.Add(prHdr);

        _printerCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        System.Windows.Automation.AutomationProperties.SetName(_printerCombo, "Printer");
        _printerCombo.Items.Add("Looking for printers...");
        _printerCombo.SelectedIndex = 0;
        _tabSetupPane.Children.Add(_printerCombo);

        var prActions = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        prActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        prActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        prActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        prActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        prActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var addPrinterBtn = new Button { Content = "+ Add Printer", ToolTip = "Opens the printer settings of Windows", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        var refreshPrintersBtn = new Button { Content = "Refresh", ToolTip = "Look for printers again", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        var driverPropsBtn = new Button { Content = "Properties...", ToolTip = "Settings of the printer itself", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        Grid.SetColumn(addPrinterBtn, 0);
        Grid.SetColumn(refreshPrintersBtn, 2);
        Grid.SetColumn(driverPropsBtn, 4);
        prActions.Children.Add(addPrinterBtn);
        prActions.Children.Add(refreshPrintersBtn);
        prActions.Children.Add(driverPropsBtn);
        _tabSetupPane.Children.Add(prActions);

        // Pages & Order
        _tabSetupPane.Children.Add(DialogChrome.SectionLabel("Pages"));
        var rangeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        _rbAll = new RadioButton { Content = $"All (1-{engine.PageCount})", IsChecked = true, Margin = new Thickness(0, 0, 10, 3) };
        _rbCurrent = new RadioButton { Content = $"Current ({_currentPage1Based})", Margin = new Thickness(0, 0, 10, 3) };
        _rbCustom = new RadioButton { Content = "Custom:", Margin = new Thickness(0, 0, 4, 3) };
        rangeRow.Children.Add(_rbAll);
        rangeRow.Children.Add(_rbCurrent);
        rangeRow.Children.Add(_rbCustom);
        _tabSetupPane.Children.Add(rangeRow);

        var rangeInputGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        rangeInputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rangeInputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        rangeInputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });

        _customRangeBox = new TextBox { Text = $"1-{engine.PageCount}" };
        DialogChrome.SayIfNoPages(_customRangeBox, () => engine.PageCount);
        _subsetCombo = new ComboBox();
        _subsetCombo.Items.Add("All of these");
        _subsetCombo.Items.Add("Odd pages");
        _subsetCombo.Items.Add("Even pages");
        _subsetCombo.SelectedIndex = 0;
        Grid.SetColumn(_customRangeBox, 0);
        Grid.SetColumn(_subsetCombo, 2);
        rangeInputGrid.Children.Add(_customRangeBox);
        rangeInputGrid.Children.Add(_subsetCombo);
        _tabSetupPane.Children.Add(rangeInputGrid);

        // Copies + Collate + Reverse + Paper Size compact row
        var cpPaperGrid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        cpPaperGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        cpPaperGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        cpPaperGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _copiesBox = new TextBox { Text = "1" }.NumberOnly(1, 99, whole: true);
        _paperCombo = new ComboBox();
        _paperCombo.Items.Add("A4 (210 × 297 mm)");
        _paperCombo.Items.Add("Letter (8.5 × 11 in)");
        _paperCombo.Items.Add("Legal (8.5 × 14 in)");
        _paperCombo.Items.Add("Folio / Foolscap (8.5 × 13 in)");
        _paperCombo.Items.Add("A3 (297 × 420 mm)");
        _paperCombo.Items.Add("A5 (148 × 210 mm)");
        _paperCombo.SelectedIndex = 0;

        var fCopies = MakeField("Copies", _copiesBox, 0);
        var fPaper = MakeField("Paper", _paperCombo, 0);
        Grid.SetColumn(fCopies, 0);
        Grid.SetColumn(fPaper, 2);
        cpPaperGrid.Children.Add(fCopies);
        cpPaperGrid.Children.Add(fPaper);
        _tabSetupPane.Children.Add(cpPaperGrid);

        var orderOptsRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        _chkCollate = new CheckBox { Content = "Collate", IsChecked = true, Margin = new Thickness(0, 0, 14, 0) };
        _chkReverse = new CheckBox { Content = "Last page first" };
        orderOptsRow.Children.Add(_chkCollate);
        orderOptsRow.Children.Add(_chkReverse);
        _tabSetupPane.Children.Add(orderOptsRow);

        // Orientation Segmented Buttons (1-click visual sheet rotation!)
        _tabSetupPane.Children.Add(DialogChrome.SectionLabel("Direction"));
        var orientGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _orientAutoBtn = MakeSegBtn("Auto", true, "As each page is");
        _orientPortBtn = MakeSegBtn("Portrait", false, "All pages upright");
        _orientLandBtn = MakeSegBtn("Landscape", false, "All pages wide");
        Grid.SetColumn(_orientAutoBtn, 0);
        Grid.SetColumn(_orientPortBtn, 2);
        Grid.SetColumn(_orientLandBtn, 4);
        orientGrid.Children.Add(_orientAutoBtn);
        orientGrid.Children.Add(_orientPortBtn);
        orientGrid.Children.Add(_orientLandBtn);
        _tabSetupPane.Children.Add(orientGrid);

        // Two-Sided (Duplex) Visual Cards
        _tabSetupPane.Children.Add(DialogChrome.SectionLabel("Both sides"));
        var dupGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        dupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        ToggleButton MakeDuplexCard(string title, string sub, int modeIdx, int col)
        {
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(BuildDuplexMiniIcon(modeIdx));
            sp.Children.Add(new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
            sp.Children.Add(new TextBlock { Text = sub, FontSize = 10, Opacity = 0.78, HorizontalAlignment = HorizontalAlignment.Center });

            var tb = new ToggleButton
            {
                Content = sp,
                IsChecked = _duplexMode == modeIdx,
                Padding = new Thickness(6, 5, 6, 5),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            System.Windows.Automation.AutomationProperties.SetName(tb, $"{title}, {sub}");
            if (segStyle is not null) tb.Style = segStyle;
            Grid.SetColumn(tb, col);
            dupGrid.Children.Add(tb);
            return tb;
        }
        _dupSimplexBtn = MakeDuplexCard("One-Sided", "Front only", 0, 0);
        _dupLongBtn = MakeDuplexCard("Long Edge", "Book flip", 1, 2);
        _dupShortBtn = MakeDuplexCard("Short Edge", "Flip top", 2, 4);
        _tabSetupPane.Children.Add(dupGrid);

        _chkManualDuplex = new CheckBox
        {
            Content = "Printer cannot do both sides: tell me when to turn the paper",
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 6)
        };
        _tabSetupPane.Children.Add(_chkManualDuplex);

        // Color & Ink Segmented Row
        _tabSetupPane.Children.Add(DialogChrome.SectionLabel("Colour"));
        var colGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        colGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _colFullBtn = MakeSegBtn("Colour", true, "As in the PDF");
        _colBwBtn = MakeSegBtn("Grayscale", false, "Black and white");
        _colTonerBtn = MakeSegBtn("Toner Saver", false, "Prints shaded areas lighter to save ink");
        Grid.SetColumn(_colFullBtn, 0);
        Grid.SetColumn(_colBwBtn, 2);
        Grid.SetColumn(_colTonerBtn, 4);
        colGrid.Children.Add(_colFullBtn);
        colGrid.Children.Add(_colBwBtn);
        colGrid.Children.Add(_colTonerBtn);
        _tabSetupPane.Children.Add(colGrid);

        // --- TAB 2: LAYOUT & FINISHING ---
        _tabLayoutPane = new StackPanel { Visibility = Visibility.Collapsed };

        _tabLayoutPane.Children.Add(DialogChrome.SectionLabel("Quick choice"));
        var presetRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var presetFilingBtn = new Button { Content = "For a Binder", Margin = new Thickness(0, 0, 5, 4), Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        var presetEcoBtn = new Button { Content = "Save Paper and Ink", Margin = new Thickness(0, 0, 5, 4), Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        var presetBookletBtn = new Button { Content = "Booklet", Margin = new Thickness(0, 0, 0, 4), Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        presetRow.Children.Add(presetFilingBtn);
        presetRow.Children.Add(presetEcoBtn);
        presetRow.Children.Add(presetBookletBtn);
        _tabLayoutPane.Children.Add(presetRow);

        _layoutModeCombo = new ComboBox();
        _layoutModeCombo.Items.Add("One page on a sheet");
        _layoutModeCombo.Items.Add("Several pages on a sheet");
        _layoutModeCombo.Items.Add("Booklet to fold");
        _layoutModeCombo.SelectedIndex = 0;
        _tabLayoutPane.Children.Add(MakeField("Pages on a sheet", _layoutModeCombo, 8));

        _nupSettingsBox = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        var nupGrid = new Grid();
        nupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        nupGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _nupCountCombo = new ComboBox();
        _nupCountCombo.Items.Add("2 pages");
        _nupCountCombo.Items.Add("4 pages");
        _nupCountCombo.Items.Add("6 pages");
        _nupCountCombo.Items.Add("9 pages");
        _nupCountCombo.SelectedIndex = 0;

        _nupOrderCombo = new ComboBox();
        _nupOrderCombo.Items.Add("Row by row");
        _nupOrderCombo.Items.Add("Column by column");
        _nupOrderCombo.SelectedIndex = 0;

        var fNupCnt = MakeField("How many", _nupCountCombo, 4);
        var fNupOrd = MakeField("Order", _nupOrderCombo, 4);
        Grid.SetColumn(fNupCnt, 0);
        Grid.SetColumn(fNupOrd, 2);
        nupGrid.Children.Add(fNupCnt);
        nupGrid.Children.Add(fNupOrd);
        _nupSettingsBox.Children.Add(nupGrid);
        _chkBorders = new CheckBox { Content = "Frame around every page", IsChecked = true };
        _nupSettingsBox.Children.Add(_chkBorders);
        _tabLayoutPane.Children.Add(_nupSettingsBox);

        _scalingCombo = new ComboBox();
        _scalingCombo.Items.Add("Fit to paper");
        _scalingCombo.Items.Add("Actual size");
        _scalingCombo.Items.Add("Shrink only pages that are too big");
        _scalingCombo.Items.Add("Own size");
        _scalingCombo.SelectedIndex = 0;
        _tabLayoutPane.Children.Add(MakeField("Size", _scalingCombo, 8));

        _customScaleBox = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        var csHdr = new DockPanel();
        _customScaleVal = new TextBlock { Text = "100%", FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(_customScaleVal, Dock.Right);
        csHdr.Children.Add(_customScaleVal);
        csHdr.Children.Add(new TextBlock { Text = "Own size (25% to 400%)", FontSize = 11.5, Opacity = 0.82 });
        _customScaleBox.Children.Add(csHdr);
        _customScaleSlider = new Slider { Minimum = 25, Maximum = 400, Value = 100, TickFrequency = 5, IsSnapToTickEnabled = true };
        _customScaleBox.Children.Add(_customScaleSlider);
        _tabLayoutPane.Children.Add(_customScaleBox);

        var gHdr = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        _gutterVal = new TextBlock { Text = "0 mm", FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(_gutterVal, Dock.Right);
        gHdr.Children.Add(_gutterVal);
        gHdr.Children.Add(new TextBlock { Text = "Space for binding", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.85 });
        _tabLayoutPane.Children.Add(gHdr);

        _gutterSlider = new Slider { Minimum = 0, Maximum = 30, Value = 0, TickFrequency = 5, IsSnapToTickEnabled = true, Margin = new Thickness(0, 2, 0, 6) };
        _tabLayoutPane.Children.Add(_gutterSlider);

        _gutterEdgeCombo = new ComboBox();
        _gutterEdgeCombo.Items.Add("Left (changes sides when printing both sides)");
        _gutterEdgeCombo.Items.Add("Top");
        _gutterEdgeCombo.SelectedIndex = 0;
        _tabLayoutPane.Children.Add(MakeField("Binding at", _gutterEdgeCombo, 10));

        _tabLayoutPane.Children.Add(DialogChrome.SectionLabel("Also print"));
        _chkAnnotations = new CheckBox { Content = "Notes, highlights and stamps", IsChecked = true, Margin = new Thickness(0, 0, 0, 5) };
        _chkCropMarks = new CheckBox { Content = "Cutting marks at the corners", IsChecked = false, Margin = new Thickness(0, 0, 0, 5) };
        _chkPrintFooter = new CheckBox { Content = "File name, sheet number and date at the bottom", IsChecked = false, Margin = new Thickness(0, 0, 0, 4) };
        _tabLayoutPane.Children.Add(_chkAnnotations);
        _tabLayoutPane.Children.Add(_chkCropMarks);
        _tabLayoutPane.Children.Add(_chkPrintFooter);

        tabHostGrid.Children.Add(_tabSetupPane);
        tabHostGrid.Children.Add(_tabLayoutPane);
        tabHostScroll.Content = tabHostGrid;
        Grid.SetRow(tabHostScroll, 1);
        rightGrid.Children.Add(tabHostScroll);

        Grid.SetColumn(rightGrid, 2);
        mainGrid.Children.Add(rightGrid);

        Grid.SetRow(mainGrid, 0);
        body.Children.Add(mainGrid);

        // ===================================================================
        // BOTTOM FOOTER
        // ===================================================================
        var footer = new DockPanel { LastChildFill = false };
        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var sysBtn = new Button { Content = "Windows Print...", Margin = new Thickness(0, 0, 8, 0), Style = DialogChrome.ButtonLook("AtelierBtn") };
        var savePdfBtn = new Button { Content = "Save as PDF...", ToolTip = "Saves exactly this layout as a PDF", Style = DialogChrome.ButtonLook("AtelierBtn") };
        leftBtns.Children.Add(sysBtn);
        leftBtns.Children.Add(savePdfBtn);
        DockPanel.SetDock(leftBtns, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        cancelBtn.Margin = new Thickness(0, 0, 8, 0);
        var printBtn = DialogChrome.PrimaryButton("Print", (_, _) => Confirm(useSystemDialog: false));
        printBtn.MinWidth = 96;
        rightBtns.Children.Add(cancelBtn);
        rightBtns.Children.Add(printBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        footer.Children.Add(leftBtns);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 1);
        body.Children.Add(footer);

        // ===================================================================
        // EVENT WIRING (all fields definitely assigned — zero CS8602!)
        // ===================================================================
        _tabSetupBtn.Click += (_, _) => SwitchControlTab(0);
        _tabLayoutBtn.Click += (_, _) => SwitchControlTab(1);

        _zoomFitBtn.Click += (_, _) => SetPreviewZoom(1.0);
        _zoom150Btn.Click += (_, _) => SetPreviewZoom(1.5);
        _zoom200Btn.Click += (_, _) => SetPreviewZoom(2.0);
        _guidesToggle.Click += (_, _) => TriggerPreviewRefreshImmediate();
        _readingViewToggle.Click += (_, _) => TriggerPreviewRefreshImmediate();
        _previewScroll.SizeChanged += (_, _) => ApplyPreviewZoomLayout();

        _prevSheetBtn.Click += (_, _) => StepSheet(-1);
        _nextSheetBtn.Click += (_, _) => StepSheet(1);

        _printerCombo.SelectionChanged += (_, _) => _ = RefreshSelectedPrinterStatusAsync();
        addPrinterBtn.Click += (_, _) => OpenWindowsAddPrinter();
        refreshPrintersBtn.Click += (_, _) => AsyncSafe.FireAndForget(async () =>
        {
            await PopulatePrintersAsync(keepSelection: true);
            refreshPrintersBtn.SayFor2Seconds($"{_printerCombo.Items.Count} found");
        }, "Print", "Look for printers");
        driverPropsBtn.Click += (_, _) => OpenPrinterDriverProperties();

        _rbAll.Checked += (_, _) => { _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _rbCurrent.Checked += (_, _) => { _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _rbCustom.Checked += (_, _) => { _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _customRangeBox.GotKeyboardFocus += (_, _) => _rbCustom.IsChecked = true;
        _customRangeBox.TextChanged += (_, _) => { if (_rbCustom.IsChecked == true) { _currentPhysicalSheet = 0; ScheduleDebouncedRefresh(); } };
        _subsetCombo.SelectionChanged += (_, _) => { _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _chkReverse.Click += (_, _) => { _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _paperCombo.SelectionChanged += (_, _) => TriggerPreviewRefreshImmediate();

        _orientAutoBtn.Click += (_, _) => SetOrientationMode(0);
        _orientPortBtn.Click += (_, _) => SetOrientationMode(1);
        _orientLandBtn.Click += (_, _) => SetOrientationMode(2);

        _dupSimplexBtn.Click += (_, _) => SetDuplexMode(0);
        _dupLongBtn.Click += (_, _) => SetDuplexMode(1);
        _dupShortBtn.Click += (_, _) => SetDuplexMode(2);

        _colFullBtn.Click += (_, _) => SetColorMode(0);
        _colBwBtn.Click += (_, _) => SetColorMode(1);
        _colTonerBtn.Click += (_, _) => SetColorMode(2);

        _layoutModeCombo.SelectionChanged += (_, _) => { SyncConditionalVisibility(); _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _nupCountCombo.SelectionChanged += (_, _) => { _currentPhysicalSheet = 0; TriggerPreviewRefreshImmediate(); };
        _nupOrderCombo.SelectionChanged += (_, _) => TriggerPreviewRefreshImmediate();
        _chkBorders.Click += (_, _) => TriggerPreviewRefreshImmediate();
        _scalingCombo.SelectionChanged += (_, _) => { SyncConditionalVisibility(); TriggerPreviewRefreshImmediate(); };
        _customScaleSlider.ValueChanged += (_, _) => { _customScaleVal.Text = $"{_customScaleSlider.Value:0}%"; ScheduleDebouncedRefresh(); };

        _gutterSlider.ValueChanged += (_, _) => { _gutterVal.Text = $"{_gutterSlider.Value:0} mm"; ScheduleDebouncedRefresh(); };
        _gutterEdgeCombo.SelectionChanged += (_, _) => TriggerPreviewRefreshImmediate();
        _chkAnnotations.Click += (_, _) => TriggerPreviewRefreshImmediate();
        _chkCropMarks.Click += (_, _) => TriggerPreviewRefreshImmediate();
        _chkPrintFooter.Click += (_, _) => TriggerPreviewRefreshImmediate();

        presetFilingBtn.Click += (_, _) => ApplyPresetBatch(() =>
        {
            _paperCombo.SelectedIndex = 0;
            _layoutModeCombo.SelectedIndex = 0;
            _gutterSlider.Value = 15;
            _gutterEdgeCombo.SelectedIndex = 0;
            _chkPrintFooter.IsChecked = true;
            SetColorMode(1, refresh: false);
            SetDuplexMode(1, refresh: false);
        });
        presetEcoBtn.Click += (_, _) => ApplyPresetBatch(() =>
        {
            _layoutModeCombo.SelectedIndex = 1;
            _nupCountCombo.SelectedIndex = 0;
            _chkBorders.IsChecked = true;
            SetColorMode(2, refresh: false);
            SetDuplexMode(1, refresh: false);
        });
        presetBookletBtn.Click += (_, _) => ApplyPresetBatch(() =>
        {
            _layoutModeCombo.SelectedIndex = 2;
            _gutterSlider.Value = 0;
            SetDuplexMode(1, refresh: false);
        });

        sysBtn.Click += (_, _) => Confirm(useSystemDialog: true);
        savePdfBtn.Click += (_, _) => AsyncSafe.FireAndForget(ExportImposedPdfFromDialogAsync, "Print", "Export imposed PDF");

        SyncConditionalVisibility();
        _suppressRefresh = false;

        Loaded += (_, _) =>
        {
            TriggerPreviewRefreshImmediate();
            _ = PopulatePrintersAsync(keepSelection: false);
        };
        Closed += (_, _) =>
        {
            _isClosed = true;
            _debounceTimer.Stop();
            _previewCts?.Cancel(); _previewCts?.Dispose(); _previewCts = null;
            _printerCts?.Cancel(); _printerCts?.Dispose(); _printerCts = null;
        };
    }

    private void ApplyPresetBatch(Action apply)
    {
        bool prev = _suppressRefresh;
        _suppressRefresh = true;
        try { apply(); }
        finally { _suppressRefresh = prev; }
        SyncConditionalVisibility();
        _currentPhysicalSheet = 0;
        TriggerPreviewRefreshImmediate();
    }

    private BitmapSource GetCachedPageBitmap(int pageIndex, int rot, bool includeAnnotations)
    {
        var key = (pageIndex, rot, includeAnnotations);
        lock (_cacheLock)
        {
            if (_pageCache.TryGetValue(key, out BitmapSource? hit))
                return hit;
        }

        PdfPageSize sz = _engine.PageSizes[pageIndex];
        double wPt = (rot % 2 == 1) ? sz.HeightPt : sz.WidthPt;
        double hPt = (rot % 2 == 1) ? sz.WidthPt : sz.HeightPt;
        const double cacheDpi = 240.0;
        double rawW = wPt / 72.0 * cacheDpi;
        double rawH = hPt / 72.0 * cacheDpi;
        double maxSide = Math.Max(rawW, rawH);
        if (maxSide > 1900.0)
        {
            double s = 1900.0 / maxSide;
            rawW *= s; rawH *= s;
        }
        BitmapSource rendered = _engine.RenderPage(
            pageIndex, Math.Max(64, (int)Math.Round(rawW)), Math.Max(64, (int)Math.Round(rawH)),
            rotationSteps: rot, dpi: cacheDpi, forPrint: true, lcdText: false,
            nightMode: false, renderAnnotations: includeAnnotations);

        lock (_cacheLock)
        {
            if (!_pageCache.ContainsKey(key))
            {
                if (_pageCacheOrder.Count >= 24)
                    _pageCache.Remove(_pageCacheOrder.Dequeue());
                _pageCache[key] = rendered;
                _pageCacheOrder.Enqueue(key);
            }
        }
        return rendered;
    }

    private static UIElement BuildDuplexMiniIcon(int modeIdx)
    {
        var canvas = new Canvas { Width = 32, Height = 22 };
        var pageStrokeBind = new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ToggleButton), 1) };
        var accent = new SolidColorBrush(modeIdx == 2 ? Color.FromRgb(245, 158, 11) : Color.FromRgb(59, 130, 246));

        var r1 = new System.Windows.Shapes.Rectangle { Width = 14, Height = 16, RadiusX = 1.5, RadiusY = 1.5, StrokeThickness = 1.4, Fill = Brushes.Transparent };
        r1.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, pageStrokeBind);
        Canvas.SetLeft(r1, modeIdx == 0 ? 9 : 4);
        Canvas.SetTop(r1, 3);
        canvas.Children.Add(r1);

        if (modeIdx == 1)
        {
            var r2 = new System.Windows.Shapes.Rectangle { Width = 14, Height = 16, RadiusX = 1.5, RadiusY = 1.5, StrokeThickness = 1.2, Opacity = 0.75 };
            r2.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, pageStrokeBind);
            Canvas.SetLeft(r2, 14); Canvas.SetTop(r2, 3);
            canvas.Children.Add(r2);
            canvas.Children.Add(new System.Windows.Shapes.Line { X1 = 16, Y1 = 2, X2 = 16, Y2 = 20, Stroke = accent, StrokeThickness = 2.8 });
        }
        else if (modeIdx == 2)
        {
            var r2 = new System.Windows.Shapes.Rectangle { Width = 14, Height = 16, RadiusX = 1.5, RadiusY = 1.5, StrokeThickness = 1.2, Opacity = 0.75 };
            r2.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, pageStrokeBind);
            Canvas.SetLeft(r2, 14); Canvas.SetTop(r2, 3);
            canvas.Children.Add(r2);
            canvas.Children.Add(new System.Windows.Shapes.Line { X1 = 4, Y1 = 3, X2 = 28, Y2 = 3, Stroke = accent, StrokeThickness = 2.8 });
        }
        return canvas;
    }

    private void SwitchControlTab(int idx)
    {
        _tabSetupBtn.IsChecked = idx == 0;
        _tabLayoutBtn.IsChecked = idx == 1;
        _tabSetupPane.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        _tabLayoutPane.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetOrientationMode(int idx)
    {
        _orientationIdx = Math.Clamp(idx, 0, 2);
        _orientAutoBtn.IsChecked = _orientationIdx == 0;
        _orientPortBtn.IsChecked = _orientationIdx == 1;
        _orientLandBtn.IsChecked = _orientationIdx == 2;
        TriggerPreviewRefreshImmediate();
    }

    private void SetDuplexMode(int mode, bool refresh = true)
    {
        _duplexMode = Math.Clamp(mode, 0, 2);
        _dupSimplexBtn.IsChecked = _duplexMode == 0;
        _dupLongBtn.IsChecked = _duplexMode == 1;
        _dupShortBtn.IsChecked = _duplexMode == 2;
        if (refresh)
        {
            SyncConditionalVisibility();
            _currentPhysicalSheet = 0;
            TriggerPreviewRefreshImmediate();
        }
    }

    private void SetColorMode(int idx, bool refresh = true)
    {
        _colorModeIdx = Math.Clamp(idx, 0, 2);
        _colFullBtn.IsChecked = _colorModeIdx == 0;
        _colBwBtn.IsChecked = _colorModeIdx == 1;
        _colTonerBtn.IsChecked = _colorModeIdx == 2;
        if (refresh) TriggerPreviewRefreshImmediate();
    }

    private void SetPreviewZoom(double zoom)
    {
        _previewZoom = zoom;
        _zoomFitBtn.IsChecked = Math.Abs(zoom - 1.0) < 0.05;
        _zoom150Btn.IsChecked = Math.Abs(zoom - 1.5) < 0.05;
        _zoom200Btn.IsChecked = Math.Abs(zoom - 2.0) < 0.05;
        ApplyPreviewZoomLayout();
    }

    private void ApplyPreviewZoomLayout()
    {
        if (_previewZoom <= 1.01)
        {
            // Disabling scrollbars forces ScrollViewer to constrain child to exact viewport bounds (zero enlarged overflow!)
            _previewScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _previewScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _previewImage.Width = double.NaN;
            _previewImage.Height = double.NaN;
            _previewImage.Stretch = Stretch.Uniform;
            return;
        }

        _previewScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _previewScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        if (_previewImage.Source is not BitmapSource bmp) return;

        double viewW = Math.Max(220.0, _previewScroll.ActualWidth - 26.0);
        double viewH = Math.Max(180.0, _previewScroll.ActualHeight - 26.0);
        double imgAspect = bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight);
        double fitW = Math.Min(viewW, viewH * imgAspect);
        double fitH = fitW / Math.Max(0.15, imgAspect);

        _previewImage.Stretch = Stretch.Uniform;
        _previewImage.Width = Math.Round(fitW * _previewZoom);
        _previewImage.Height = Math.Round(fitH * _previewZoom);
    }

    private void SyncConditionalVisibility()
    {
        bool isNUp = _layoutModeCombo.SelectedIndex == 1;
        bool isBooklet = _layoutModeCombo.SelectedIndex == 2;
        _nupSettingsBox.Visibility = isNUp ? Visibility.Visible : Visibility.Collapsed;
        _customScaleBox.Visibility = _scalingCombo.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        _chkManualDuplex.IsEnabled = _duplexMode != 0 || isBooklet;
        _readingViewToggle.IsEnabled = _duplexMode == 2 && !isBooklet;
        if (!_readingViewToggle.IsEnabled) _readingViewToggle.IsChecked = false;
    }

    private async Task PopulatePrintersAsync(bool keepSelection)
    {
        _printerCts?.Cancel();
        _printerCts?.Dispose();
        _printerCts = new CancellationTokenSource();
        CancellationToken ct = _printerCts.Token;

        string? prev = keepSelection ? _printerCombo.SelectedItem as string : null;
        _printerStatusText.Text = "Scanning...";

        List<string> names;
        string? defName;
        try
        {
            (names, defName) = await Task.Run(() =>
            {
                var list = new List<string>();
                string? dName = null;
                try
                {
                    using var server = new LocalPrintServer();
                    try { using PrintQueue? defQ = server.DefaultPrintQueue; dName = defQ?.Name; } catch (Exception ex) { AppLogger.Warn("Print", "Default printer query unavailable", ex.Message); }
                    foreach (PrintQueue q in server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections]))
                    {
                        list.Add(q.Name);
                        q.Dispose();
                    }
                }
                catch (Exception ex) { AppLogger.Warn("Print", "Printer queue enumeration fallback", ex.Message); }
                return (list, dName);
            }, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_isClosed || ct.IsCancellationRequested) return;

        _printerCombo.Items.Clear();
        if (names.Count == 0)
            _printerCombo.Items.Add("Default Windows Printer");
        else
            foreach (string n in names) _printerCombo.Items.Add(n);

        int idx = prev is not null ? _printerCombo.Items.IndexOf(prev) : -1;
        if (idx < 0 && defName is not null) idx = _printerCombo.Items.IndexOf(defName);
        _printerCombo.SelectedIndex = idx >= 0 ? idx : 0;
        await RefreshSelectedPrinterStatusAsync();
    }

    private async Task RefreshSelectedPrinterStatusAsync()
    {
        string? name = _printerCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(name) ||
            name.Equals("Default Windows Printer", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Loading ", StringComparison.Ordinal))
        {
            _printerStatusText.Text = "System Default";
            _printerStatusDot.Background = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            return;
        }

        string targetName = name;
        var (text, dotColor) = await Task.Run(() =>
        {
            try
            {
                using var server = new LocalPrintServer();
                using PrintQueue q = server.GetPrintQueue(targetName);
                q.Refresh();
                int jobs = q.NumberOfJobs;
                if (q.IsOffline || q.IsInError || q.IsPaperJammed || q.IsOutOfPaper)
                    return (q.IsPaperJammed ? "Paper Jam" : q.IsOutOfPaper ? "Out of Paper" : "Offline / Attention", Color.FromRgb(239, 68, 68));
                if (q.IsPaused)
                    return ($"Paused • {Words.N(jobs, "job")}", Color.FromRgb(245, 158, 11));
                return (jobs > 0 ? $"Ready • {Words.N(jobs, "job")}" : "Ready", Color.FromRgb(34, 197, 94));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Print", "Printer status query failed", ex.Message);
                return ("Status unknown", Color.FromRgb(148, 163, 184));
            }
        }).ConfigureAwait(true);

        if (!_isClosed && string.Equals(_printerCombo.SelectedItem as string, targetName, StringComparison.Ordinal))
        {
            _printerStatusText.Text = text;
            _printerStatusDot.Background = new SolidColorBrush(dotColor);
        }
    }

    private void OpenWindowsAddPrinter()
    {
        try
        {
            Outside.Start(new ProcessStartInfo { FileName = "ms-settings:printers", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open Windows Printers & Scanners:\n{ex.Plain()}", "Add Printer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenPrinterDriverProperties()
    {
        string? name = _printerCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(name) || name.Equals("Default Windows Printer", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Loading ", StringComparison.Ordinal))
        {
            MessageBox.Show(this, "Select an installed Windows printer first.", "Printer Properties", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var psi = new ProcessStartInfo("rundll32.exe") { UseShellExecute = false };
            psi.ArgumentList.Add("printui.dll,PrintUIEntry");
            psi.ArgumentList.Add("/e");
            psi.ArgumentList.Add("/n");
            psi.ArgumentList.Add(name);
            Outside.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open printer driver properties:\n{ex.Plain()}", "Printer Properties", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private PrintJobOptions BuildOptions(out string? error)
    {
        error = null;
        List<int> pages;
        try
        {
            if (_rbCurrent.IsChecked == true)
                pages = [_currentPage1Based - 1];
            else if (_rbCustom.IsChecked == true)
                pages = PdfOperations.ParsePageRanges(_customRangeBox.Text, _engine.PageCount);
            else
                pages = Enumerable.Range(0, _engine.PageCount).ToList();
        }
        catch (Exception ex)
        {
            error = ex.Plain();
            pages = [];
        }

        if (_subsetCombo.SelectedIndex == 1)
            pages = pages.Where(p => (p + 1) % 2 == 1).ToList();
        else if (_subsetCombo.SelectedIndex == 2)
            pages = pages.Where(p => (p + 1) % 2 == 0).ToList();

        if (_chkReverse.IsChecked == true)
            pages.Reverse();

        if (pages.Count == 0 && error is null)
            error = "No pages match the selected range and subset.";

        PrintLayoutMode layoutMode = _layoutModeCombo.SelectedIndex switch
        {
            1 => PrintLayoutMode.MultipleNUp,
            2 => PrintLayoutMode.Booklet,
            _ => PrintLayoutMode.Standard
        };

        int nUp = layoutMode switch
        {
            PrintLayoutMode.Booklet => 2,
            PrintLayoutMode.MultipleNUp => _nupCountCombo.SelectedIndex switch { 1 => 4, 2 => 6, 3 => 9, _ => 2 },
            _ => 1
        };

        PrintScalingMode scaling = _scalingCombo.SelectedIndex switch
        {
            1 => PrintScalingMode.ActualSize,
            2 => PrintScalingMode.ShrinkOversized,
            3 => PrintScalingMode.CustomPercent,
            _ => PrintScalingMode.FitToPrintable
        };

        PrintOrientationMode orient = _orientationIdx switch
        {
            1 => PrintOrientationMode.Portrait,
            2 => PrintOrientationMode.Landscape,
            _ => PrintOrientationMode.Auto
        };

        PrintPaperSize paper = _paperCombo.SelectedIndex switch
        {
            1 => PrintPaperSize.Letter,
            2 => PrintPaperSize.Legal,
            3 => PrintPaperSize.Folio,
            4 => PrintPaperSize.A3,
            5 => PrintPaperSize.A5,
            _ => PrintPaperSize.A4
        };

        PrintColorMode color = _colorModeIdx switch
        {
            1 => PrintColorMode.Grayscale,
            2 => PrintColorMode.TonerSaver,
            _ => PrintColorMode.Color
        };

        int copies = Entries.TryWhole(_copiesBox.Text, out int c) ? Math.Clamp(c, 1, 99) : 1;
        int effDuplex = layoutMode == PrintLayoutMode.Booklet ? 1 : _duplexMode;

        return new PrintJobOptions(
            PageIndices: pages,
            Scaling: scaling,
            PagesPerSheet: nUp,
            Orientation: orient,
            Copies: copies,
            DuplexMode: effDuplex,
            CustomScalePercent: (int)Math.Round(_customScaleSlider.Value),
            PaperSize: paper,
            LayoutMode: layoutMode,
            ColorMode: color,
            IncludeAnnotations: _chkAnnotations.IsChecked == true,
            DrawPageBorders: _chkBorders.IsChecked == true && layoutMode == PrintLayoutMode.MultipleNUp,
            DrawCropMarks: _chkCropMarks.IsChecked == true,
            StampPrintFooter: _chkPrintFooter.IsChecked == true,
            GutterMm: Math.Round(_gutterSlider.Value),
            GutterEdge: _gutterEdgeCombo.SelectedIndex,
            NUpVerticalOrder: _nupOrderCombo.SelectedIndex == 1,
            Collate: _chkCollate.IsChecked == true,
            ManualDuplex: _chkManualDuplex.IsChecked == true && effDuplex != 0,
            SourceFileName: _engine.FileName);
    }

    private void StepSheet(int delta)
    {
        if (_totalPhysicalSheets <= 1) return;
        _currentPhysicalSheet = Math.Clamp(_currentPhysicalSheet + delta, 0, _totalPhysicalSheets - 1);
        TriggerPreviewRefreshImmediate();
    }

    private void ScheduleDebouncedRefresh()
    {
        if (_suppressRefresh) return;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void TriggerPreviewRefreshImmediate()
    {
        if (_suppressRefresh) return;
        _debounceTimer.Stop();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        PrintJobOptions opts = BuildOptions(out string? err);
        if (err is not null || opts.PageIndices.Count == 0)
        {
            _totalPhysicalSheets = 0;
            _currentPhysicalSheet = 0;
            _sheetLabel.Text = "Sheet 0 / 0";
            _summaryText.Text = err ?? "No pages selected.";
            _prevSheetBtn.IsEnabled = false;
            _nextSheetBtn.IsEnabled = false;
            return;
        }

        int totalSides = Math.Max(1, PdfEngine.ComputeTotalPrintSides(opts));
        bool isDuplex = opts.DuplexMode is 1 or 2 || opts.LayoutMode == PrintLayoutMode.Booklet;
        _totalPhysicalSheets = isDuplex ? Math.Max(1, (totalSides + 1) / 2) : totalSides;
        _currentPhysicalSheet = Math.Clamp(_currentPhysicalSheet, 0, _totalPhysicalSheets - 1);

        _sheetLabel.Text = isDuplex
            ? $"Sheet {_currentPhysicalSheet + 1} of {_totalPhysicalSheets}, front and back"
            : $"Sheet {_currentPhysicalSheet + 1} / {_totalPhysicalSheets}";
        _prevSheetBtn.IsEnabled = _currentPhysicalSheet > 0;
        _nextSheetBtn.IsEnabled = _currentPhysicalSheet < _totalPhysicalSheets - 1;


        string dupStr = opts.LayoutMode == PrintLayoutMode.Booklet ? "Booklet"
                      : opts.DuplexMode == 1 ? "Both sides, long edge"
                      : opts.DuplexMode == 2 ? "Both sides, short edge" : "One-Sided";
        string colStr = opts.ColorMode == PrintColorMode.TonerSaver ? "Toner Saver"
                      : opts.ColorMode == PrintColorMode.Grayscale ? "Grayscale" : "Colour";
        _stageBadgeText.Text = $"{opts.PaperSize} • {dupStr}";
        _summaryText.Text = $"{opts.PageIndices.Count} page{(opts.PageIndices.Count == 1 ? "" : "s")} on {_totalPhysicalSheets} sheet{(_totalPhysicalSheets == 1 ? "" : "s")} • {opts.PagesPerSheet} on each side • {colStr}" +
                            (opts.GutterMm > 0 ? $" • {opts.GutterMm:0}mm for binding" : "");

        int physIdx = _currentPhysicalSheet;
        bool guides = _guidesToggle.IsChecked == true;
        // Default: physical print direction (Short-Edge back inverted 180°); Un-flip Back toggles upright reading view!
        bool showPhysicalExit = _readingViewToggle.IsChecked != true;
        bool isDark = Wpf.Ui.Appearance.ApplicationThemeManager.GetAppTheme() == Wpf.Ui.Appearance.ApplicationTheme.Dark;
        _activePreviewTask = RefreshPreviewAsync(opts, physIdx, guides, showPhysicalExit, isDark, ct);
    }

    private async Task RefreshPreviewAsync(PrintJobOptions opts, int physIdx, bool guides, bool showPhysicalExit, bool isDark, CancellationToken ct)
    {
        try
        {
            BitmapSource bmp = await Task.Run(() =>
                _engine.RenderPhysicalSheetStagePreview(
                    opts, physIdx, _viewRotationSteps, stageWidthPx: 1440,
                    showGuides: guides, showPhysicalExitOrientation: showPhysicalExit,
                    isDarkBackdrop: isDark, cachedPageProvider: GetCachedPageBitmap), ct);
            if (!_isClosed && !ct.IsCancellationRequested)
            {
                _previewImage.Source = bmp;
                ApplyPreviewZoomLayout();
            }
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested)
                _summaryText.Text = $"Preview unavailable: {ex.Plain()}";
        }
    }

    internal async Task WaitForPreviewAsync()
    {
        if (_activePreviewTask.IsCompleted && _previewImage.Source is null)
            TriggerPreviewRefreshImmediate();
        try { await _activePreviewTask; } catch (OperationCanceledException) { /* Expected cancellation during teardown */ } catch (Exception) { /* Superseded preview task */ }
    }

    private async Task ExportImposedPdfFromDialogAsync()
    {
        if (_isExportingPdf) return;
        PrintJobOptions opts = BuildOptions(out string? err);
        if (err is not null || opts.PageIndices.Count == 0)
        {
            MessageBox.Show(this, err ?? "Select at least one page.", "Save as PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string suffix = opts.LayoutMode == PrintLayoutMode.Booklet ? "_booklet"
                      : opts.PagesPerSheet > 1 ? $"_{opts.PagesPerSheet}up" : "_print_ready";
        var dlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(_engine.FileName) + suffix + ".pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(dlg, Path.GetDirectoryName(_engine.FilePath));
        if (dlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(dlg.FileName);

        string outPath = dlg.FileName;
        _isExportingPdf = true;
        try
        {
            DialogChrome.StudioShell shell = DialogChrome.ShellOf(this)!;
            Func<PdfEngine> copy = PrintService.CopyOf(_engine);
            Task<bool> SaveIt() => shell.RunInDialogAsync("Saving the Print as PDF...", (report, ct) => Task.Run(() =>
            {
                using PdfEngine own = copy();
                byte[] pdf = own.ExportImposedPrintPdf(opts, _viewRotationSteps, dpi: 200, (page, all) => report($"Page {page} of {all}", 100.0 * page / all), ct);
                PdfOperations.SaveAtomic(outPath, pdf);
                AppLogger.Action("Print", $"Saved imposed Print PDF '{outPath}' ({pdf.Length / 1024} KB)");
                return true;
            }, ct));
            SavedPdf = outPath;
            bool saved = await shell.Track(SaveIt());
            if (saved && !_isClosed)
                MessageBox.Show(this, $"Saved:\n{outPath}", "Save as PDF", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { if (!_isClosed) _summaryText.Text = "Stopped. No file was saved."; }
        catch (Exception ex)
        {
            AppLogger.Error("Print", "Save Print PDF failed", ex);
            MessageBox.Show(_isClosed ? Application.Current.MainWindow! : this, $"Could not save the PDF: {ex.Plain()}", "Save as PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _isExportingPdf = false; }
    }

    /// <summary>Where "Save as PDF" puts its file.</summary>
    internal string? SavedPdf { get; private set; }

    private void Confirm(bool useSystemDialog)
    {
        PrintJobOptions opts = BuildOptions(out string? err);
        if (err is not null || opts.PageIndices.Count == 0)
        {
            MessageBox.Show(this, err ?? "Select at least one page to print.", "Print", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Entries.TryWhole(_copiesBox.Text, out int copies) || copies < 1 || copies > 99)
        {
            MessageBox.Show(this, "Enter a valid number of copies (1 to 99).", "Print", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ResultOptions = opts with { Copies = copies };
        string? pr = _printerCombo.SelectedItem as string;
        SelectedPrinterName = pr is not null
            && !pr.StartsWith("Loading ", StringComparison.Ordinal)
            && !pr.Equals("Default Windows Printer", StringComparison.OrdinalIgnoreCase) ? pr : null;
        UseSystemPrintDialog = useSystemDialog;
        DialogResult = true;
    }
}
